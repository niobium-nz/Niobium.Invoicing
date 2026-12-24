using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Niobium.Invoicing.Authentication;

namespace Niobium.Invoicing.Core.Tests;

[TestClass]
public sealed class InvoiceMcpOAuthTokenTests
{
    private static readonly Guid Application = Guid.NewGuid();
    private const string Issuer = "https://invoicing.example.invalid";
    private const string Resource = Issuer + "/mcp";
    private const string ReadScope = "invoicing.mcp.read";
    private const string DraftScope = "invoicing.mcp.draft";
    private const string DirectoryScope = "invoicing.mcp.directory";
    private const string BilleeScope = "invoicing.mcp.billees";
    private const string IssueScope = "invoicing.mcp.issue";
    private const string Client = "registered-synthetic-client";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_valid_scoped_token_projects_only_its_granted_roles_and_business_identity(bool canDraft)
    {
        InvoiceMcpOAuthTokenService service = new(Issuer, Resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Application]);
        string scope = canDraft ? ReadScope + " " + DraftScope : ReadScope;
        Guid user = Guid.NewGuid();
        OAuthBusinessGrant grant = new(user, user, Application, scope);
        InvoiceMcpAccessToken issued = service.Issue(new OAuthRedeemedCode(Client, Resource, grant));
        Assert.AreEqual(Client, new JsonWebToken(issued.AccessToken).GetPayloadValue<string>("client_id"));
        ClaimsPrincipal? principal = await service.AuthenticateAsync(issued.AccessToken);
        Assert.IsNotNull(principal);
        Assert.AreEqual(InvoiceMcpOAuthTokenService.AuthenticationScheme, principal.Identity?.AuthenticationType);
        Assert.AreEqual(grant.Subject.ToString("D"), principal.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.AreEqual(grant.Biller.ToString("D"), principal.FindFirst(ClaimTypes.Sid)?.Value);
        Assert.AreEqual(grant.ManagementGroup.ToString("D"), principal.FindFirst(ClaimTypes.GroupSid)?.Value);
        Assert.AreEqual(Client, principal.FindFirst(InvoiceMcpOAuthTokenService.ClientClaim)?.Value);
        Assert.AreEqual(scope, principal.FindFirst(InvoiceMcpOAuthTokenService.ScopeClaim)?.Value);
        Assert.IsTrue(principal.IsInRole(ReadScope));
        Assert.AreEqual(canDraft, principal.IsInRole(DraftScope));
        Assert.AreEqual(scope, issued.Scope);
        Assert.AreEqual(300, issued.ExpiresIn);
    }

    [TestMethod]
    [DataRow(ReadScope)]
    [DataRow(ReadScope + " " + DraftScope)]
    [DataRow(ReadScope + " " + DirectoryScope)]
    [DataRow(ReadScope + " " + BilleeScope)]
    [DataRow(ReadScope + " " + IssueScope)]
    [DataRow(ReadScope + " " + DraftScope + " " + DirectoryScope + " " + BilleeScope + " " + IssueScope)]
    public async Task Workflow_token_never_projects_permissions_beyond_the_exact_grant(string grant)
    {
        InvoiceMcpOAuthTokenService service = new(Issuer, Resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Application]);
        Guid user = Guid.NewGuid();
        string nonCanonicalGrant = "  " + String.Join(' ', grant.Split(' ').Reverse()) + " " + ReadScope;
        InvoiceMcpAccessToken issued = service.Issue(new OAuthRedeemedCode(Client, Resource,
            new OAuthBusinessGrant(user, user, Application, nonCanonicalGrant)));
        Assert.AreEqual(grant, issued.Scope);
        ClaimsPrincipal? principal = await service.AuthenticateAsync(issued.AccessToken);
        Assert.IsNotNull(principal);
        CollectionAssert.AreEquivalent(grant.Split(' '), principal.FindAll(ClaimTypes.Role).Select(role => role.Value).ToArray());
    }

    [TestMethod]
    [DataRow(DirectoryScope)]
    [DataRow(BilleeScope)]
    [DataRow(IssueScope)]
    [DataRow(ReadScope + " invoicing.mcp.unknown")]
    public void Workflow_grant_must_explicitly_include_read_and_no_unknown_scopes(string scope)
    {
        InvoiceMcpOAuthTokenService service = new(Issuer, Resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Application]);
        Guid user = Guid.NewGuid();
        Assert.ThrowsExactly<ArgumentException>(() => service.Issue(new OAuthRedeemedCode(Client, Resource,
            new OAuthBusinessGrant(user, user, Application, scope))));
    }

    [TestMethod]
    [DataRow("?region=test")]
    [DataRow("#metadata")]
    public void OAuth_issuer_rejects_a_query_or_fragment(string suffix)
        => Assert.ThrowsExactly<ArgumentException>(() => new InvoiceMcpOAuthTokenService(Issuer + suffix, Resource,
            RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Application]));

    [TestMethod]
    public async Task Superseded_customer_scope_is_not_a_billee_scope_alias_or_a_valid_signed_access_token()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        FixedClock clock = new();
        InvoiceMcpOAuthTokenService service = new(Issuer, Resource, key, 300, clock, [Application]);
        Guid user = Guid.NewGuid();
        OAuthBusinessGrant grant = new(user, user, Application, ReadScope + " invoicing.mcp.customers");
        Assert.ThrowsExactly<ArgumentException>(() => service.Issue(new OAuthRedeemedCode(Client, Resource, grant)));
        Assert.ThrowsExactly<ArgumentException>(() => service.Issue(new OAuthRedeemedCode(Client, Resource, grant with
        {
            Scope = grant.Scope + " " + BilleeScope,
        })));

        // A still-unexpired access JWT from the previous wire carries the same
        // issuer, audience, key and claims. Only its retired scope differs.
        string Signed(string scope) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = Resource, TokenType = "at+jwt",
            IssuedAt = clock.Now.UtcDateTime, NotBefore = clock.Now.UtcDateTime,
            Expires = clock.Now.AddMinutes(5).UtcDateTime,
            SigningCredentials = new(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = user.ToString("D"), [JwtRegisteredClaimNames.Jti] = Guid.NewGuid().ToString("N"),
                ["biller"] = user.ToString("D"), ["management_group"] = Application.ToString("D"),
                ["scope"] = scope, ["client_id"] = Client,
            },
        });
        Assert.IsNotNull(await service.AuthenticateAsync(Signed(ReadScope + " " + BilleeScope)));
        Assert.IsNull(await service.AuthenticateAsync(Signed(grant.Scope)));
        Assert.IsNull(await service.AuthenticateAsync(Signed(grant.Scope + " " + BilleeScope)));
    }

    [TestMethod]
    public async Task Resource_issuer_signing_key_and_lifetime_are_checked_by_the_scoped_validator()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        FixedClock clock = new();
        InvoiceMcpOAuthTokenService correct = new(Issuer, Resource, key, 300, clock, [Application]);
        InvoiceMcpOAuthTokenService wrongResource = new(Issuer, Resource + "/", key, 300, clock, [Application]);
        InvoiceMcpOAuthTokenService wrongIssuer = new("https://other.example.invalid", Resource, key, 300, clock, [Application]);
        InvoiceMcpOAuthTokenService wrongKey = new(Issuer, Resource, RandomNumberGenerator.GetBytes(32), 300, clock, [Application]);
        Guid user = Guid.NewGuid();
        OAuthBusinessGrant grant = new(user, user, Application, ReadScope);
        OAuthRedeemedCode redemption = new(Client, Resource, grant);
        InvoiceMcpAccessToken issued = correct.Issue(redemption);

        InvoiceMcpOAuthTokenService removed = new(Issuer, Resource, key, 300, clock, [Guid.NewGuid()]);
        Assert.IsNull(await removed.AuthenticateAsync(issued.AccessToken));
        Assert.ThrowsExactly<ArgumentException>(() => removed.Issue(redemption));
        Assert.ThrowsExactly<ArgumentException>(() => correct.Issue(new OAuthRedeemedCode(Client, Resource,
            grant with { Biller = Guid.NewGuid() })));
        Assert.ThrowsExactly<ArgumentException>(() => wrongResource.Issue(redemption));
        Assert.IsNull(await wrongResource.AuthenticateAsync(issued.AccessToken));
        Assert.IsNull(await wrongIssuer.AuthenticateAsync(issued.AccessToken));
        Assert.IsNull(await wrongKey.AuthenticateAsync(issued.AccessToken));
        Assert.IsNotNull(await correct.AuthenticateAsync(issued.AccessToken));
        clock.Now = clock.Now.AddSeconds(300);
        Assert.IsNull(await correct.AuthenticateAsync(issued.AccessToken));
        Assert.ThrowsExactly<ArgumentException>(() => correct.Issue(new OAuthRedeemedCode(Client, Resource, grant with
        {
            Scope = DraftScope,
        })));
    }

    private sealed class FixedClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
