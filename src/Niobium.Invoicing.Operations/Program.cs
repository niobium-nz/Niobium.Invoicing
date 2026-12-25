using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Niobium.Database.StorageTable;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Operations;

/// <summary>
/// Internal hosted deployment helper. It is not an HTTP endpoint or a
/// general-purpose table tool. The exact policy arrives through standard
/// input after the trusted deployment workflow verifies its settings.
/// Authenticated Azure CLI credentials, not a storage key, are used.
/// </summary>
internal static class Program
{
    private const int MaximumPolicyBytes = 64 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() },
    };

    private static async Task<int> Main(string[] args)
    {
        if (args is ["diagnose-invoice"]) return await InvoiceIncidentCommand.RunAsync();
        if (args is not ["inspect"] && args is not ["revoke"])
        {
            Console.WriteLine("{\"status\":\"invalid_operation\"}");
            return 2;
        }
        bool revoke = args[0] == "revoke";
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(10));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        OAuthRefreshReconciliationReport? report = null;
        string stage = "unknown";
        try
        {
            Policy policy = await ReadInputAsync<Policy>(stop.Token);
            policy.Validate();
            stage = policy.Stage;
            // This is an additional release-identity fence. The trusted workflow
            // separately verifies the complete effective client and signing-key
            // reference policy. A health result alone is not permission to revoke.
            await RequireDeployedRevision(policy.Issuer, policy.ExpectedCommit, stop.Token);
            byte[] signingKey = Convert.FromBase64String(policy.SigningKey);
            InvoiceMcpOAuthTokenService tokens;
            try
            {
                tokens = new(policy.Issuer, policy.Resource, signingKey, policy.AccessTokenLifetimeSeconds,
                    TimeProvider.System, policy.Applications);
            }
            finally { CryptographicOperations.ZeroMemory(signingKey); }

            TableClientOptions options = new();
            options.Diagnostics.IsLoggingContentEnabled = false;
            options.Retry.MaxRetries = 2;
            AzureCliCredential credential = new(new AzureCliCredentialOptions { TenantId = policy.TenantId.ToString("D") });
            TableServiceClient table = new(new Uri($"https://niobiuminvoicingstd{policy.Stage}.table.core.windows.net"), credential, options);
            ScopedFactory factory = new(table, revoke);
            CloudTableRepository<OAuthTransaction> repository = new(factory,
                NullLogger<CloudTableRepository<OAuthTransaction>>.Instance) { TableName = nameof(OAuthTransaction) };
            OAuthTransactionDomain domain = new(repository, TimeProvider.System);
            using OAuthChatGptSignedClient? signed = policy.Clients.Any(client => client.Type == OAuthClientType.ChatGptClientMetadataDocument)
                ? new OAuthChatGptSignedClient(policy.Issuer, domain, TimeProvider.System) : null;
            OAuthAuthorizationCodeFlow flow = new(domain, policy.Resource, policy.Clients, policy.MaximumStartsPerMinute, signed);
            report = await flow.ReconcileRefreshFamiliesAsync(new OAuthRefreshFamilyTableInventory(factory), tokens, revoke, stop.Token);
            // A concurrent non-workflow settings or deployment edit invalidates
            // the overall result; any already committed conditional revocations
            // are reflected by the aggregate report instead of hidden.
            await RequireDeployedRevision(policy.Issuer, policy.ExpectedCommit, stop.Token);
            bool complete = report.Complete && report.Failed == 0;
            Console.WriteLine(JsonSerializer.Serialize(new {
                status = complete ? "completed" : "incomplete", stage, operation = args[0], report,
            }, Json));
            return complete ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new {status="interrupted",stage,operation=args[0],report},Json));
        }
        catch (RequestFailedException e)
        {
            Console.WriteLine(JsonSerializer.Serialize(new {
                status = e.Status is 401 or 403 ? "storage_permission_denied" : "storage_unavailable",
                stage, operation = args[0], report,
            }, Json));
        }
        catch (AuthenticationFailedException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new {status="azure_login_unavailable",stage,operation=args[0],report},Json));
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or FormatException or
                                   IOException or HttpRequestException or InvalidOperationException or KeyNotFoundException or NullReferenceException)
        {
            // Never serialize an exception, policy, token, key, URI, row or
            // provider response; only the aggregate if a partial run occurred.
            Console.WriteLine(JsonSerializer.Serialize(new {status="policy_or_release_unverified",stage,operation=args[0],report},Json));
        }
        return 1;
    }

    internal static async Task<T> ReadInputAsync<T>(CancellationToken cancellationToken) where T : class
    {
        using Stream source = Console.OpenStandardInput();
        byte[] buffer = new byte[MaximumPolicyBytes + 1];
        int count = 0;
        try
        {
            while (count < buffer.Length)
            {
                int read = await source.ReadAsync(buffer.AsMemory(count), cancellationToken);
                if (read == 0) break;
                count += read;
            }
            return ParseInput<T>(buffer.AsMemory(0,count));
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal static Policy ParsePolicy(ReadOnlyMemory<byte> input) => ParseInput<Policy>(input);

    internal static T ParseInput<T>(ReadOnlyMemory<byte> input) where T : class
    {
        if (input.Length == 0 || input.Length > MaximumPolicyBytes)
            throw new InvalidDataException("Invalid policy size.");
        // Duplicate object properties are not accepted, even if generated by
        // the trusted helper. The caller clears the input buffer after use.
        using JsonDocument document = JsonDocument.Parse(input);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            HasDuplicateProperties(document.RootElement))
            throw new InvalidDataException("Invalid policy shape.");
        return document.RootElement.Deserialize<T>(Json) ?? throw new InvalidDataException("Missing policy.");
    }

    private static bool HasDuplicateProperties(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (JsonProperty value in item.EnumerateObject())
                if (!names.Add(value.Name) || HasDuplicateProperties(value.Value))
                    return true;
        }
        else if (item.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement value in item.EnumerateArray())
                if (HasDuplicateProperties(value))
                    return true;
        }
        return false;
    }

    internal static async Task RequireDeployedRevision(string issuer, string expectedCommit, CancellationToken cancellationToken)
    {
        using CancellationTokenSource readBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        readBudget.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken bounded = readBudget.Token;
        using HttpClient http = new(new HttpClientHandler {AllowAutoRedirect=false})
            {Timeout=TimeSpan.FromSeconds(15)};
        using HttpRequestMessage request = new(HttpMethod.Get,issuer+"/health");
        request.Headers.CacheControl = new() { NoCache=true };
        using HttpResponseMessage response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,bounded);
        if (response.StatusCode!=HttpStatusCode.OK)
            throw new InvalidDataException("The selected deployment health is unverified.");
        using Stream stream=await response.Content.ReadAsStreamAsync(bounded);
        byte[] body=new byte[4097];
        int count=0;
        while(count<body.Length)
        {
            int read=await stream.ReadAsync(body.AsMemory(count),bounded);
            if(read==0) break;
            count+=read;
        }
        if(count>4096) throw new InvalidDataException("Invalid health receipt.");
        using JsonDocument document=JsonDocument.Parse(body.AsMemory(0,count));
        JsonElement root=document.RootElement;
        if(root.GetProperty("status").GetString()!="ready" ||
           root.GetProperty("commit").GetString()!=expectedCommit ||
           root.GetProperty("billeeWireVersion").GetInt32()!=2 ||
           root.GetProperty("privatePersistenceVersion").GetInt32()!=1)
            throw new InvalidDataException("The selected deployment revision is unverified.");
    }

    internal sealed class Policy
    {
        public required string Stage {get;init;}
        public required string ExpectedCommit {get;init;}
        public required Guid TenantId {get;init;}
        public required string Issuer {get;init;}
        public required string Resource {get;init;}
        public required string SigningKey {get;init;}
        public required int AccessTokenLifetimeSeconds {get;init;}
        public required int MaximumStartsPerMinute {get;init;}
        public required Guid[] Applications {get;init;}
        public required OAuthClientRegistration[] Clients {get;init;}

        public void Validate()
        {
            string expected=Stage switch
            {
                "test"=>"https://test.api.invoicing.niobium.co.nz",
                "prod"=>"https://api.invoicing.niobium.co.nz",
                _=>throw new InvalidDataException("Unknown environment."),
            };
            bool signed = Clients?.Any(client => client.Type == OAuthClientType.ChatGptClientMetadataDocument) == true;
            if (signed && Stage != "test")
                throw new InvalidDataException("Signed client policy is not enabled in this deployment tier.");
            if (!Regex.IsMatch(ExpectedCommit,"^[0-9a-f]{40}$",RegexOptions.CultureInvariant) ||
                TenantId==Guid.Empty || Issuer!=expected || Resource!=expected+"/mcp" ||
                Clients is not {Length:>0 and <=100} || Applications is not {Length:>0 and <=100} ||
                Applications.Any(a=>a==Guid.Empty) || Applications.Distinct().Count()!=Applications.Length ||
                AccessTokenLifetimeSeconds is <1 or >3600 || MaximumStartsPerMinute<=0 ||
                (long)Clients.Length*MaximumStartsPerMinute+(signed?OAuthChatGptSignedClient.MaximumAssertionsPerMinute:0)>OAuthTransactionRetention.MaximumSupportedAdmissionsPerMinute)
                throw new InvalidDataException("Invalid deployed OAuth policy.");
        }
    }

    internal sealed class ScopedFactory(TableServiceClient service,bool allowWrite) : IAzureTableClientFactory
    {
        public Task<TableServiceClient> CreateClientAsync(IEnumerable<DatabasePermissions> permissions, string table,
            string? partition=null,CancellationToken cancellationToken=default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DatabasePermissions[] requested=permissions.ToArray();
            if(table!=nameof(OAuthTransaction) || requested.Length!=1 ||
               (requested[0]!=DatabasePermissions.Query && !(allowWrite && requested[0]==DatabasePermissions.Update)) ||
               (partition is not null && !Regex.IsMatch(partition,"^[0-9A-F]{2}$",RegexOptions.CultureInvariant)) ||
               requested[0]==DatabasePermissions.Query && partition is null)
                throw new InvalidOperationException("Unapproved table operation.");
            return Task.FromResult(service);
        }
    }
}
