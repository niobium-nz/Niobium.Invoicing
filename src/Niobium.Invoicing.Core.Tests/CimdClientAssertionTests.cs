using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Core.Tests;

[TestClass]
public sealed class CimdClientAssertionTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026,1,1,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        internal void Advance(TimeSpan amount) => now += amount;
    }

    private sealed class Replay : ICimdAssertionReplayStore
    {
        internal ConcurrentDictionary<string,DateTimeOffset> Seen {get;} = new();
        internal bool Unavailable {get;set;}
        internal int Calls;
        public Task<CimdReplayResult> ConsumeAsync(string clientId,string jti,DateTimeOffset until,CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref Calls);
            Assert.AreEqual(ChatGptCimd.ClientId,clientId);
            return Task.FromResult(Unavailable ? CimdReplayResult.Unavailable :
                Seen.TryAdd(jti,until) ? CimdReplayResult.Consumed : CimdReplayResult.Repeated);
        }
    }

    private sealed class Documents(RSA initial) : HttpMessageHandler
    {
        internal RSA Key = initial;
        internal string Kid = "synthetic-key-1";
        internal string MetadataClient = ChatGptCimd.ClientId;
        internal string MetadataJwks = ChatGptCimd.KeySet;
        internal string Callback = ChatGptCimd.Callback;
        internal string[] Methods = ["none","private_key_jwt"];
        internal bool DuplicateKid;
        internal bool Redirect;
        internal bool NetworkFailure;
        internal bool NoStore;
        internal List<string> Requests {get;} = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string uri=request.RequestUri!.AbsoluteUri;
            Requests.Add(uri);
            Assert.IsTrue(uri==ChatGptCimd.ClientId || uri==ChatGptCimd.KeySet);
            if(NetworkFailure) throw new HttpRequestException("Synthetic outage.");
            if(Redirect) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                RequestMessage=request,
                Headers={Location=new Uri("https://private.example.invalid/")},
            });
            RSAParameters parameters=Key.ExportParameters(false);
            var jwk=new {kty="RSA",kid=Kid,use="sig",alg="RS256",n=Base64(parameters.Modulus!),e=Base64(parameters.Exponent!)};
            object document=uri==ChatGptCimd.ClientId ? new {
                client_id=MetadataClient,redirect_uris=new[]{Callback},jwks_uri=MetadataJwks,
                token_endpoint_auth_method="private_key_jwt",token_endpoint_auth_methods_supported=Methods,
                token_endpoint_auth_signing_alg="RS256",grant_types=new[]{"authorization_code","refresh_token"},
                response_types=new[]{"code"},
            } : new {keys=DuplicateKid?new[]{jwk,jwk}:new[]{jwk}};
            HttpResponseMessage response=new(HttpStatusCode.OK)
            {
                RequestMessage=request,
                Content=new StringContent(JsonSerializer.Serialize(document),Encoding.UTF8,"application/json"),
            };
            if(NoStore) response.Headers.CacheControl=new(){NoStore=true};
            return Task.FromResult(response);
        }
    }

    private static string Base64(byte[] input)
        => Convert.ToBase64String(input).TrimEnd('=').Replace('+','-').Replace('/','_');

    private static string Signed(RSA key,Clock clock,string jti,string kid="synthetic-key-1",
                                 Action<Dictionary<string,object?>>? changeClaims=null,Action<Dictionary<string,object?>>? changeHeader=null)
    {
        long now=clock.GetUtcNow().ToUnixTimeSeconds();
        Dictionary<string,object?> claims=new()
        {
            ["iss"]=ChatGptCimd.ClientId,["sub"]=ChatGptCimd.ClientId,["aud"]=CimdClientAssertionValidator.TestIssuer,
            ["iat"]=now,["exp"]=now+120,["jti"]=jti,
        };
        Dictionary<string,object?> header=new() {["alg"]="RS256",["kid"]=kid,["typ"]="JWT"};
        changeClaims?.Invoke(claims);
        changeHeader?.Invoke(header);
        string input=Base64(JsonSerializer.SerializeToUtf8Bytes(header))+"."+Base64(JsonSerializer.SerializeToUtf8Bytes(claims));
        return input+"."+Base64(key.SignData(Encoding.ASCII.GetBytes(input),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
    }

    [TestMethod]
    public async Task Verified_signed_assertion_is_single_use_and_never_replaced_by_public_auth()
    {
        using RSA rsa=RSA.Create(2048);
        Clock clock=new();
        using HttpClient http=new(new Documents(rsa));
        using CimdPublicKeyCache keys=new(http,clock);
        Replay replay=new();
        CimdClientAssertionValidator validator=new(keys,replay,clock);
        string assertion=Signed(rsa,clock,"one");
        Assert.AreEqual(CimdAssertionResult.Valid,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            assertion,CimdAssertionEndpoint.Token,default));
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            assertion,CimdAssertionEndpoint.Revoke,default));
        Assert.HasCount(1,replay.Seen);
        Assert.AreEqual(clock.GetUtcNow().AddSeconds(240),replay.Seen["one"]);
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await validator.ValidateAsync(ChatGptCimd.ClientId,null,null,CimdAssertionEndpoint.Token,default));
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await validator.ValidateAsync("https://private.example.invalid",ChatGptCimd.AssertionType,
            assertion,CimdAssertionEndpoint.Token,default));
        replay.Unavailable=true;
        Assert.AreEqual(CimdAssertionResult.TemporarilyUnavailable,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            Signed(rsa,clock,"outage"),CimdAssertionEndpoint.Token,default));
        Assert.HasCount(1,replay.Seen);
    }

    [TestMethod]
    public async Task Reject_untrusted_claims_signature_header_and_exact_endpoint_mismatch_without_consumption()
    {
        using RSA key=RSA.Create(2048);
        using RSA other=RSA.Create(2048);
        Clock clock=new();
        Documents documents=new(key);
        using HttpClient http=new(documents);
        using CimdPublicKeyCache keys=new(http,clock);
        Replay replay=new();
        CimdClientAssertionValidator validator=new(keys,replay,clock);
        long now=clock.GetUtcNow().ToUnixTimeSeconds();
        Action<Dictionary<string,object?>>[] invalidClaims =
        [
            x=>x["iss"]="https://other.invalid",
            x=>x["sub"]="someone",
            x=>x["aud"]="https://other.invalid",
            x=>x["aud"]=new[]{CimdClientAssertionValidator.TestIssuer,"https://other.invalid"},
            x=>x["exp"]=now-31,
            x=>x["exp"]=now+301,
            x=>x["iat"]=now+31,
            x=>x["iat"]=now-181,
            x=>x["nbf"]=now+31,
            x=>x.Remove("jti"),
            x=>x["jti"]="space not accepted",
        ];
        foreach(var change in invalidClaims)
            Assert.AreEqual(CimdAssertionResult.InvalidClient,await Validate(Signed(key,clock,"negative",changeClaims:change)));
        foreach(var change in new Action<Dictionary<string,object?>>[] {
            x=>x["alg"]="HS256",x=>x["typ"]="at+jwt",x=>x["jku"]="https://private.invalid",x=>x["crit"]=new[]{"unknown"},
        })
            Assert.AreEqual(CimdAssertionResult.InvalidClient,await Validate(Signed(key,clock,"header",changeHeader:change)));
        Assert.IsEmpty(documents.Requests,"Invalid claims or token-provided metadata must not cause network retrieval.");
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await Validate(Signed(other,clock,"bad-signature")));
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            Signed(key,clock,"wrong-endpoint",changeClaims:x=>x["aud"]=CimdClientAssertionValidator.TestIssuer+"/oauth/token"),
            CimdAssertionEndpoint.Revoke,default));
        Assert.AreEqual(0,replay.Calls);
        Assert.AreEqual(CimdAssertionResult.Valid,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            Signed(key,clock,"right-endpoint",changeClaims:x=>x["aud"]=CimdClientAssertionValidator.TestIssuer+"/oauth/revoke"),
            CimdAssertionEndpoint.Revoke,default));
        async Task<CimdAssertionResult> Validate(string assertion)
            => await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,assertion,CimdAssertionEndpoint.Token,default);
    }

    [TestMethod]
    public async Task Published_key_rollover_is_single_flight_bounded_and_never_uses_expired_metadata()
    {
        using RSA first=RSA.Create(2048);
        using RSA second=RSA.Create(2048);
        Clock clock=new();
        Documents documents=new(first);
        using HttpClient http=new(documents);
        using CimdPublicKeyCache keys=new(http,clock);
        Replay replay=new();
        CimdClientAssertionValidator validator=new(keys,replay,clock);
        Assert.AreEqual(CimdAssertionResult.Valid,await Validate(Signed(first,clock,"before")));
        Assert.HasCount(2,documents.Requests);
        documents.Key=second;documents.Kid="synthetic-key-2";
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await Validate(Signed(second,clock,"too-soon",documents.Kid)));
        Assert.HasCount(2,documents.Requests,"Unknown kid cannot trigger fetch storms.");
        clock.Advance(TimeSpan.FromSeconds(11));
        CimdAssertionResult[] accepted=await Task.WhenAll(
            Validate(Signed(second,clock,"after-one",documents.Kid)),
            Validate(Signed(second,clock,"after-two",documents.Kid)));
        CollectionAssert.AreEqual(new[]{CimdAssertionResult.Valid,CimdAssertionResult.Valid},accepted);
        Assert.HasCount(4,documents.Requests);
        Assert.AreEqual(CimdAssertionResult.InvalidClient,await Validate(Signed(first,clock,"retired")));
        clock.Advance(TimeSpan.FromMinutes(6));documents.NetworkFailure=true;
        Assert.AreEqual(CimdAssertionResult.TemporarilyUnavailable,await Validate(Signed(second,clock,"expired-cache",documents.Kid)));
        Assert.HasCount(3,replay.Seen);
        async Task<CimdAssertionResult> Validate(string assertion)
            => await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,assertion,CimdAssertionEndpoint.Token,default);
    }

    [TestMethod]
    public async Task Untrusted_metadata_callback_auth_methods_keys_or_redirect_cannot_authenticate()
    {
        using RSA key=RSA.Create(2048);
        foreach (Action<Documents> mutation in new Action<Documents>[] {
            d=>d.MetadataClient="https://other.invalid",d=>d.MetadataJwks="https://169.254.169.254/",
            d=>d.Callback="https://other.invalid",d=>d.Methods=["none"],d=>d.DuplicateKid=true,d=>d.Redirect=true,
        })
        {
            Clock clock=new();
            Documents documents=new(key);mutation(documents);
            using HttpClient http=new(documents);
            using CimdPublicKeyCache keys=new(http,clock);
            Replay replay=new();
            CimdClientAssertionValidator validator=new(keys,replay,clock);
            Assert.AreEqual(CimdAssertionResult.InvalidClient,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
                Signed(key,clock,"bad-metadata"),CimdAssertionEndpoint.Token,default));
            Assert.IsTrue(documents.Requests.All(uri=>uri==ChatGptCimd.ClientId || uri==ChatGptCimd.KeySet));
            Assert.AreEqual(0,replay.Calls);
        }
    }

    [TestMethod]
    public void Reject_local_and_special_use_addresses_and_accept_ordinary_public_dns_results()
    {
        foreach(string invalid in new[]{"0.0.0.0","127.0.0.1","10.0.0.1","172.16.1.1","192.168.0.1",
            "169.254.169.254","168.63.129.16","100.64.0.1","192.0.2.2","198.18.0.1","198.51.100.1","203.0.113.1","224.0.0.1",
            "::","::1","::ffff:127.0.0.1","fc00::1","fe80::1","ff02::1","2001:db8::1","2002::1"})
            Assert.IsFalse(ChatGptCimd.IsPublicAddress(IPAddress.Parse(invalid)),invalid);
        foreach(string valid in new[]{"1.1.1.1","8.8.8.8","2606:4700:4700::1111"})
            Assert.IsTrue(ChatGptCimd.IsPublicAddress(IPAddress.Parse(valid)),valid);
    }

    [TestMethod]
    public async Task Provider_no_store_does_not_leave_an_admissible_cached_key()
    {
        using RSA key=RSA.Create(2048);
        Clock clock=new();
        Documents documents=new(key){NoStore=true};
        using HttpClient http=new(documents);
        using CimdPublicKeyCache keys=new(http,clock);
        Replay replay=new();
        CimdClientAssertionValidator validator=new(keys,replay,clock);
        Assert.AreEqual(CimdAssertionResult.Valid,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            Signed(key,clock,"no-store-one"),CimdAssertionEndpoint.Token,default));
        Assert.AreEqual(CimdAssertionResult.TemporarilyUnavailable,await validator.ValidateAsync(ChatGptCimd.ClientId,ChatGptCimd.AssertionType,
            Signed(key,clock,"no-store-two"),CimdAssertionEndpoint.Token,default));
        Assert.HasCount(2,documents.Requests);
        Assert.HasCount(1,replay.Seen);
    }

    [TestMethod]
    public void Reject_duplicate_json_claim_and_noncanonical_encoding()
    {
        Assert.ThrowsExactly<InvalidDataException>(()=>CimdJson.Parse("{\"jti\":\"one\",\"jti\":\"two\"}"u8.ToArray()).Dispose());
        Assert.ThrowsExactly<InvalidDataException>(()=>CimdJson.DecodeBase64Url("AB",64));
        Assert.ThrowsExactly<InvalidDataException>(()=>CimdJson.DecodeBase64Url("AQ==",64));
        CollectionAssert.AreEqual(new byte[]{1},CimdJson.DecodeBase64Url("AQ",64));
        CollectionAssert.AreEqual(CimdClientAssertionValidator.StableRefreshBinding(),CimdClientAssertionValidator.StableRefreshBinding());
    }
}
