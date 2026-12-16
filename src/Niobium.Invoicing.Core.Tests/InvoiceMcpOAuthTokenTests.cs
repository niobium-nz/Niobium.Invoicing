using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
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
        Assert.IsTrue(principal.IsInRole(ReadScope));
        Assert.AreEqual(canDraft, principal.IsInRole(DraftScope));
        Assert.AreEqual(scope, issued.Scope);
        Assert.AreEqual(300, issued.ExpiresIn);
    }

    [TestMethod]
    [DataRow("?region=test")]
    [DataRow("#metadata")]
    public void OAuth_issuer_rejects_a_query_or_fragment(string suffix)
        => Assert.ThrowsExactly<ArgumentException>(() => new InvoiceMcpOAuthTokenService(Issuer + suffix, Resource,
            RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Application]));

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
