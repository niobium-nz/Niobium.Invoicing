using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Server;
using Niobium.Platform.Identity;
using Niobium.Profile;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class InvoiceMcpHttpTests
{
    private const string ReadRole = "invoicing.mcp.read";
    private const string DraftRole = "invoicing.mcp.draft";
    private const string DirectoryRole = "invoicing.mcp.directory";
    private const string BilleeRole = "invoicing.mcp.billees";
    private const string IssueRole = "invoicing.mcp.issue";
    private static readonly string[] BaselineTools = ["get_invoice_status", "preview_invoice_draft", "get_invoice_draft"];
    private static readonly string[] DirectoryTools = ["list_billees", "get_billee", "list_invoices", "get_invoice", "preview_invoice_issue"];
    private static readonly string[] BilleeTools = ["create_billee", "update_billee", "disable_billee"];
    private static readonly Guid BillerID = Guid.NewGuid();
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid BilleeID = Guid.NewGuid();
    private const string Resource = "https://invoices.example.invalid/mcp";
    private const string Metadata = "https://invoices.example.invalid/.well-known/oauth-protected-resource/mcp";
    private static readonly Guid FormerDirectory = Guid.NewGuid();
    private static readonly Guid FormerResourceApp = Guid.NewGuid();
    private static readonly Guid FormerClient = Guid.NewGuid();
    private static readonly Guid FormerAccount = Guid.NewGuid();

    [TestMethod]
    [DataRow("anonymous", "POST", false, 401)]
    [DataRow("invalid-role", "POST", false, 403)]
    [DataRow("role", "POST", true, 403)]
    [DataRow("role", "GET", false, 405)]
    [DataRow("role", "DELETE", false, 405)]
    public async Task Transport_checks_identity_origin_and_http_method(string mode, string method, bool origin, int expected)
    {
        using IHost host = CreateHost();
        ClaimsPrincipal principal = await PrincipalAsync(mode);
        (int status, string _, IHeaderDictionary headers) = await SendAsync(host, principal, method, origin, "{}");

        Assert.AreEqual(expected, status);
        Assert.AreEqual("no-store", headers.CacheControl.ToString());
        if (expected == 401)
            Assert.AreEqual("Bearer", headers.WWWAuthenticate.ToString());
        if (expected == 405)
            Assert.AreEqual("POST", headers.Allow.ToString());
    }

    [TestMethod]
    public async Task Protocol_negotiation_and_tool_discovery_use_the_registered_sdk()
    {
        using IHost host = CreateHost();
        ClaimsPrincipal principal = await PrincipalAsync("role");
        (int status, string body, IHeaderDictionary headers) = await SendAsync(host, principal, "POST", false, """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25",
              "capabilities":{},"clientInfo":{"name":"test","version":"1.0.0"}}}
            """);
        Assert.AreEqual(200, status);
        Assert.IsFalse(headers.ContainsKey("Mcp-Session-Id"));
        using JsonDocument initialized = ParseMessage(body);
        JsonElement handshake = initialized.RootElement.GetProperty("result");
        Assert.AreEqual("2025-11-25", handshake.GetProperty("protocolVersion").GetString());
        Assert.AreEqual("Niobium.Invoicing", handshake.GetProperty("serverInfo").GetProperty("name").GetString());

        (status, body, _) = await SendAsync(host, principal, "POST", false, """
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            """);
        Assert.AreEqual(202, status);
        Assert.AreEqual("", body);

        (status, body, _) = await SendAsync(host, principal, "POST", false, """
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            """);
        Assert.AreEqual(200, status);
        using JsonDocument discovery = ParseMessage(body);
        JsonElement tools = discovery.RootElement.GetProperty("result").GetProperty("tools");
        CollectionAssert.AreEquivalent(new[] { "get_invoice_status", "preview_invoice_draft", "get_invoice_draft" },
            tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray());
        foreach (JsonElement tool in tools.EnumerateArray())
        {
            Assert.IsTrue(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            JsonElement arguments = tool.GetProperty("inputSchema").GetProperty("properties");
            Assert.IsFalse(arguments.TryGetProperty("billerId", out _) || arguments.TryGetProperty("tenant", out _));
        }
    }

    [TestMethod]
    [DataRow("NB-InvoicingExchangeResource")]
    [DataRow(Niobium.Identity.Constants.ApplicationExchangeResourceClaim)]
    public async Task An_exchanged_application_token_cannot_use_mcp_even_with_an_mcp_role(string marker)
    {
        using IHost host = CreateHost();
        string token = HttpBoundaryTests.Token([
            new(ClaimTypes.Sid, BillerID.ToString("D")), new(ClaimTypes.GroupSid, Tenant.ToString("D")),
            new(ClaimTypes.Role, ReadRole), new(marker, "https://invoices.example.invalid/api"),
        ]);
        (int status, string body, _) = await SendAsync(host, new ClaimsPrincipal(), "POST", false,
            """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", token);
        Assert.AreEqual(403, status);
        Assert.AreEqual("", body);
    }

    [TestMethod]
    public async Task Read_credentials_cannot_call_the_draft_creation_tool_directly()
    {
        using IHost host = CreateHost();
        (int status, string body, _) = await SendAsync(host, await PrincipalAsync("role"), "POST", false, """
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{
                "name":"create_invoice_draft","arguments":{"draftId":"f4b059a9-eb94-4154-9d4f-089f085d088a",
                "draft":{"billeeId":"745c0856-b953-4d51-8b71-e07a05721e7f","lines":[]}}}}
            """);
        Assert.AreEqual(200, status);
        using JsonDocument message = ParseMessage(body);
        Assert.IsTrue(message.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(DraftRole)]
    [DataRow(DirectoryRole)]
    [DataRow(BilleeRole)]
    [DataRow(IssueRole)]
    [DataRow(DraftRole + " " + DirectoryRole + " " + BilleeRole + " " + IssueRole)]
    public async Task Scoped_OAuth_discovery_lists_only_tools_granted_to_this_token(string additionalScopes)
    {
        using IHost host = CreateHost();
        InvoiceMcpOAuthTokenService tokens = new("https://invoices.example.invalid", Resource,
            RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Tenant]);
        string token = tokens.Issue(new OAuthRedeemedCode("synthetic", Resource,
            new OAuthBusinessGrant(BillerID, BillerID, Tenant, ReadRole + " " + additionalScopes))).AccessToken;
        (int status, string body, _) = await SendAsync(host, new ClaimsPrincipal(), "POST", false,
            """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""", token, tokens);

        Assert.AreEqual(200, status);
        using JsonDocument discovery = ParseMessage(body);
        List<string> tools = [.. BaselineTools];
        string[] granted = additionalScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (granted.Contains(DraftRole))
            tools.Add("create_invoice_draft");
        if (granted.Contains(DirectoryRole))
            tools.AddRange(DirectoryTools);
        if (granted.Contains(BilleeRole))
            tools.AddRange(BilleeTools);
        if (granted.Contains(IssueRole))
            tools.Add("issue_invoice");

        JsonElement[] available = discovery.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        CollectionAssert.AreEquivalent(tools, available.Select(tool => tool.GetProperty("name").GetString()).ToArray());
        foreach (JsonElement tool in available)
        {
            string name = tool.GetProperty("name").GetString()!;
            bool readOnly = BaselineTools.Contains(name) || DirectoryTools.Contains(name);
            Assert.AreEqual(readOnly, tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            // The domain language is Billee and the public tool schemas use it.
            // No old identifier is exposed by the new contract.
            if (name == "list_billees" || name is "get_billee" or "create_billee" or "update_billee" or "disable_billee")
                StringAssert.Contains(tool.GetProperty("description").GetString()!, "billee");
            if (name is "preview_invoice_issue" or "get_invoice")
            {
                JsonElement schema = tool.GetProperty("inputSchema");
                Assert.IsTrue(schema.GetProperty("properties").TryGetProperty("includeHtmlLink", out JsonElement link));
                Assert.AreEqual("boolean", link.GetProperty("type").GetString());
                if (schema.TryGetProperty("required", out JsonElement required))
                    Assert.IsFalse(required.EnumerateArray().Any(item => item.GetString() == "includeHtmlLink"));
            }
            if (name is "get_billee" or "create_billee" or "update_billee" or "disable_billee" or "list_invoices" or "preview_invoice_draft")
            {
                JsonElement arguments = tool.GetProperty("inputSchema").GetProperty("properties");
                Assert.IsTrue(arguments.TryGetProperty("billeeId", out _));
                Assert.IsFalse(arguments.TryGetProperty("customerId", out _));
            }
        }
    }

    [TestMethod]
    [DataRow("list_billees", DraftRole, "permission to browse")]
    [DataRow("get_billee", DraftRole, "permission to browse")]
    [DataRow("list_invoices", BilleeRole, "permission to browse")]
    [DataRow("get_invoice", IssueRole, "permission to browse")]
    [DataRow("preview_invoice_issue", IssueRole, "permission to browse")]
    [DataRow("create_billee", DirectoryRole, "permission to manage billees")]
    [DataRow("update_billee", DraftRole, "permission to manage billees")]
    [DataRow("disable_billee", IssueRole, "permission to manage billees")]
    [DataRow("issue_invoice", BilleeRole + " " + DirectoryRole, "permission to issue invoices")]
    public async Task A_direct_MCP_call_is_denied_before_argument_binding_without_its_own_permission(
        string name, string additionalScopes, string permission)
    {
        using IHost host = CreateHost();
        InvoiceMcpOAuthTokenService tokens = new("https://invoices.example.invalid", Resource,
            RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Tenant]);
        string token = tokens.Issue(new OAuthRedeemedCode("synthetic", Resource,
            new OAuthBusinessGrant(BillerID, BillerID, Tenant, ReadRole + " " + additionalScopes))).AccessToken;
        string request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 4,
            method = "tools/call",
            @params = new { name, arguments = new { } },
        });

        (int status, string body, _) = await SendAsync(host, new ClaimsPrincipal(), "POST", false, request, token, tokens);
        Assert.AreEqual(200, status);
        using JsonDocument message = ParseMessage(body);
        JsonElement result = message.RootElement.GetProperty("result");
        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        StringAssert.Contains(result.GetRawText(), permission);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(0, true)]
    public async Task Draft_tool_applies_the_authenticated_biller_and_shared_calculation(int quantity, bool emptyLines)
    {
        Mock<IProfileService<Biller>> profiles = new(MockBehavior.Strict);
        Mock<IRepository<Billee>> billees = new(MockBehavior.Strict);
        profiles.Setup(r => r.RetrieveAsync(Tenant, BillerID, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Biller
            {
                PartitionKey = Tenant, RowKey = BillerID, BusinessName = "Test business",
                Currency = "NZD", TaxRatePercentile = 1500, Country = "NZ",
                Culture = "en-NZ", TimeZone = "Pacific/Auckland"
            });
        billees.Setup(r => r.RetrieveAsync(Billee.BuildPartitionKey(BillerID), Billee.BuildRowKey(BilleeID),
            It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Billee
            {
                Biller = BillerID, ID = BilleeID, Name = "Test billee", Currency = "NZD", Country = "NZ",
                Culture = "en-NZ", TimeZone = "Pacific/Auckland"
            });
        using IHost host = CreateHost(services => services.AddSingleton(new InvoiceDraftPreviewFlow(
            profiles.Object, billees.Object, TimeProvider.System, new BilleeDisablementStore(Mock.Of<IRepository<BilleeDisablement>>()))));
        ClaimsPrincipal principal = await PrincipalAsync("role");
        object[] lines = emptyLines ? [] : [new { unitPriceCents = 10000, quantity }];
        string json = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/call",
            @params = new { name = "preview_invoice_draft", arguments = new { billeeId = BilleeID, lines } },
        });

        (int status, string body, _) = await SendAsync(host, principal, "POST", false, json);
        Assert.AreEqual(200, status);
        using JsonDocument response = ParseMessage(body);
        JsonElement result = response.RootElement.GetProperty("result");
        if (emptyLines)
        {
            Assert.IsTrue(result.GetProperty("isError").GetBoolean());
            profiles.VerifyNoOtherCalls();
            billees.VerifyNoOtherCalls();
            return;
        }
        JsonElement summary = result.GetProperty("structuredContent");
        Assert.AreEqual("NZD", summary.GetProperty("currency").GetString());
        Assert.AreEqual(11500L, summary.GetProperty("grandTotalCents").GetInt64());
    }

    private static IHost CreateHostWithRetiredSettings()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration["InvoiceMcpEntraConfiguration"] = JsonSerializer.Serialize(new
        {
            Enabled = true,
            TenantId = FormerDirectory,
            ResourceAppId = FormerResourceApp,
            ChatGptClientId = FormerClient,
            ResourceUrl = Resource,
            Billers = new[] { new { ObjectId = FormerAccount, BillerId = BillerID, ManagementGroupId = Tenant, MayCreateDrafts = true } },
        });
        builder.Services.AddAuthentication();
        builder.Services.AddInvoiceMcp();
        return builder.Build();
    }

    [TestMethod]
    public async Task Retired_billee_settings_cannot_enable_a_bearer_handler_or_discovery()
    {
        using IHost host = CreateHostWithRetiredSettings();
        IAuthenticationSchemeProvider schemes = host.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.IsNull(await schemes.GetSchemeAsync("InvoicingMcpEntra"));
        (int status, string _, IHeaderDictionary headers) = await SendAsync(host, new ClaimsPrincipal(), "POST", false, "{}");
        Assert.AreEqual(401, status);
        Assert.AreEqual("Bearer", headers.WWWAuthenticate.ToString());

        DefaultHttpContext context = new();
        Assert.IsInstanceOfType<NotFoundResult>(CreateFunction(host).InvoiceMcpProtectedResource(context.Request));
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Scoped_discovery_publishes_the_configured_issuer_resource_and_client_authentication(
        bool allClientsAllowDrafts, bool allowsWorkflow)
    {
        const string issuer = "https://auth.example.invalid";
        InvoiceMcpOAuthTokenService tokens = new(issuer, Resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Guid.NewGuid()]);
        OAuthTransactionDomain transactions = new(Mock.Of<IRepository<OAuthTransaction>>(MockBehavior.Strict), TimeProvider.System);
        OAuthAuthorizationCodeFlow codes = new(transactions, Resource,
        [
            new OAuthClientRegistration
            {
                ClientId = "public-synthetic",
                Type = OAuthClientType.Public,
                RedirectUris = ["https://client.example.invalid/callback"],
                AllowedScopes = allClientsAllowDrafts ? ReadRole + " " + DraftRole : ReadRole,
            },
            new OAuthClientRegistration
            {
                ClientId = "confidential-synthetic",
                Type = OAuthClientType.Confidential,
                RedirectUris = ["https://another-client.example.invalid/callback"],
                AllowedScopes = ReadRole + " " + DraftRole
                    + (allowsWorkflow ? " " + DirectoryRole + " " + IssueRole : ""),
                ClientSecretSha256 = new string('a', 64),
            },
        ], maximumStartsPerMinute: 10);
        InvoiceMcpOAuthMetadata scoped = new(codes, tokens);
        using IHost host = CreateHost();
        InvoiceMcp function = new(host.Services.GetRequiredService<InvoiceMcpEndpoint>(), tokens, scoped);
        DefaultHttpContext context = new();
        context.Request.Host = new HostString("untrusted.example.invalid");
        Assert.IsInstanceOfType<UnauthorizedResult>(await function.Run(context.Request));
        string challengeScopes = allClientsAllowDrafts ? ReadRole + " " + DraftRole : ReadRole;
        Assert.AreEqual($"Bearer resource_metadata=\"{Metadata}\", scope=\"{challengeScopes}\"", context.Response.Headers.WWWAuthenticate.ToString());
        IActionResult resourceResult = function.InvoiceMcpProtectedResource(context.Request);
        Assert.IsInstanceOfType<JsonResult>(resourceResult);
        JsonElement resource = JsonSerializer.SerializeToElement(((JsonResult)resourceResult).Value);
        Assert.AreEqual(Resource, resource.GetProperty("resource").GetString());
        Assert.AreEqual(issuer, resource.GetProperty("authorization_servers")[0].GetString());
        string[] supported = allowsWorkflow ? [ReadRole, DraftRole, DirectoryRole, IssueRole] : [ReadRole, DraftRole];
        CollectionAssert.AreEqual(supported,
            resource.GetProperty("scopes_supported").EnumerateArray().Select(scope => scope.GetString()).ToArray());

        IActionResult discovery = new InvoiceMcpOAuthDiscovery(scoped).InvoiceMcpOAuthAuthorizationServer(context.Request);
        Assert.IsInstanceOfType<JsonResult>(discovery);
        JsonElement server = JsonSerializer.SerializeToElement(((JsonResult)discovery).Value);
        Assert.AreEqual(issuer, server.GetProperty("issuer").GetString());
        CollectionAssert.AreEqual(supported, server.GetProperty("scopes_supported").EnumerateArray().Select(scope => scope.GetString()).ToArray());
        Assert.AreEqual(issuer + "/oauth/authorize", server.GetProperty("authorization_endpoint").GetString());
        Assert.AreEqual(issuer + "/oauth/token", server.GetProperty("token_endpoint").GetString());
        Assert.AreEqual(issuer + "/oauth/revoke", server.GetProperty("revocation_endpoint").GetString());
        CollectionAssert.AreEquivalent(new[] { "authorization_code", "refresh_token" }, server.GetProperty("grant_types_supported")
            .EnumerateArray().Select(method => method.GetString()).ToArray());
        CollectionAssert.AreEquivalent(new[] { "client_secret_basic", "client_secret_post" },
            server.GetProperty("revocation_endpoint_auth_methods_supported").EnumerateArray().Select(method => method.GetString()).ToArray());
        Assert.AreEqual("S256", server.GetProperty("code_challenge_methods_supported")[0].GetString());
        Assert.IsTrue(server.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        CollectionAssert.AreEquivalent(new[] { "none", "client_secret_basic", "client_secret_post" }, server.GetProperty("token_endpoint_auth_methods_supported")
            .EnumerateArray().Select(method => method.GetString()).ToArray());
        Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.IsInstanceOfType<NotFoundResult>(new InvoiceMcpOAuthDiscovery().InvoiceMcpOAuthAuthorizationServer(context.Request));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Former_billee_token_is_rejected_even_with_matching_retired_settings(bool enableOAuth)
    {
        using IHost host = CreateHostWithRetiredSettings();
        using RSA signing = RSA.Create(2048);
        string bearer = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = $"https://login.microsoftonline.com/{FormerDirectory:D}/v2.0",
            Audience = FormerResourceApp.ToString("D"),
            Claims = new Dictionary<string, object>
            {
                ["tid"] = FormerDirectory.ToString("D"),
                ["oid"] = FormerAccount.ToString("D"),
                ["azp"] = FormerClient.ToString("D"),
                ["scp"] = "Invoicing.Read Invoicing.Draft",
            },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(signing), SecurityAlgorithms.RsaSha256),
        });
        InvoiceMcpOAuthTokenService? tokens = enableOAuth
            ? new("https://invoices.example.invalid", Resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [Guid.NewGuid()])
            : null;
        (int status, string body, _) = await SendAsync(host, new ClaimsPrincipal(), "POST", false,
            """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""", bearer, tokens);
        Assert.AreEqual(401, status);
        Assert.AreEqual("", body);
    }

    private static IHost CreateHost(Action<IServiceCollection>? configure = null)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddInvoiceMcp();
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    private static async Task<ClaimsPrincipal> PrincipalAsync(string mode)
    {
        if (mode == "anonymous")
            return new ClaimsPrincipal();
        Claim[] claims = [new(ClaimTypes.Sid, BillerID.ToString()), new(ClaimTypes.GroupSid, Tenant.ToString()),
            new(ClaimTypes.Role, mode == "role" ? ReadRole : "other")];
        return await HttpBoundaryTests.Parser().ParseAsync(HttpBoundaryTests.Token(claims));
    }

    internal static async Task<(int, string, IHeaderDictionary)> SendAsync(IHost host, ClaimsPrincipal principal,
        string method, bool origin, string json, string? bearer = null, InvoiceMcpOAuthTokenService? scopedTokens = null)
    {
        using IServiceScope scope = host.Services.CreateScope();
        using MemoryStream input = new(Encoding.UTF8.GetBytes(json));
        using MemoryStream output = new();
        DefaultHttpContext context = new() { RequestServices = scope.ServiceProvider, User = principal };
        context.Request.Method = method;
        context.Request.Path = "/mcp";
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = input.Length;
        context.Request.Body = input;
        context.Request.Headers.Accept = "application/json, text/event-stream";
        context.Request.Headers["Mcp-Protocol-Version"] = "2025-11-25";
        if (bearer != null)
            context.Request.Headers.Authorization = $"Bearer {bearer}";
        if (origin)
            context.Request.Headers.Origin = "https://browser.example.invalid";
        context.Response.Body = output;
        InvoiceMcp function = CreateFunction(host, scopedTokens);
        // Exercise the installed platform middleware before the route handles a delegated token.
        Type type = typeof(PrincipalParser).Assembly.GetType("Niobium.Platform.Identity.BearerTokenMiddleware", throwOnError: true)!;
        IMiddleware bearerMiddleware = (IMiddleware)Activator.CreateInstance(type, HttpBoundaryTests.Parser())!;
        await bearerMiddleware.InvokeAsync(context, async requestContext =>
        {
            IActionResult result = await function.Run(requestContext.Request);
            await result.ExecuteResultAsync(ActionContextFor(requestContext));
        });
        return (context.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()), context.Response.Headers);
    }

    private static InvoiceMcp CreateFunction(IHost host, InvoiceMcpOAuthTokenService? scopedTokens = null) => new(
        host.Services.GetRequiredService<InvoiceMcpEndpoint>(), scopedTokens);

    private static ActionContext ActionContextFor(HttpContext context) => new(context,
        new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());

    internal static JsonDocument ParseMessage(string body)
    {
        if (body.TrimStart().StartsWith('{'))
            return JsonDocument.Parse(body);
        string data = body.Split('\n').Last(line => line.StartsWith("data: {", StringComparison.Ordinal));
        return JsonDocument.Parse(data[6..]);
    }
}
