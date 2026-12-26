using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;
using Niobium.Platform.Identity;

namespace Niobium.Invoicing.Integration.Tests;

/// <summary>
/// Captures the actual server's SDK tool schemas and scope availability with a
/// fictional biller and client registrations. It never invokes a business tool.
/// </summary>
[TestClass]
public sealed class McpReleaseContractTests
{
    private const string Issuer = "https://release-contract.example.invalid";
    private const string Resource = Issuer + "/mcp";
    private const string Client = "review-contract-client";

    [TestMethod]
    public async Task Export_actual_MCP_release_contract()
    {
        string read = InvoiceMcpScopePolicy.Read;
        string[] scopes = typeof(InvoiceMcpScopePolicy).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Order(StringComparer.Ordinal).ToArray();
        CollectionAssert.AllItemsAreUnique(scopes);
        CollectionAssert.Contains(scopes, read);
        string[] optional = scopes.Where(scope => scope != read).ToArray();
        // Exhaust the scope combinations without allowing an unbounded diagnostic.
        Assert.IsTrue(optional.Length <= 8, "Update the bounded release contract harness for this scope expansion.");

        Guid group = Guid.NewGuid();
        Guid biller = Guid.NewGuid();
        InvoiceMcpOAuthTokenService tokens = new(Issuer, Resource,
            RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [group]);
        OAuthTransactionDomain transactions = new(Mock.Of<IRepository<OAuthTransaction>>(MockBehavior.Strict), TimeProvider.System);
        OAuthAuthorizationCodeFlow codes = new(transactions, Resource,
        [
            new OAuthClientRegistration
            {
                ClientId = Client,
                Type = OAuthClientType.Confidential,
                RedirectUris = ["https://review-client.example.invalid/callback"],
                AllowedScopes = String.Join(' ', scopes),
                ClientSecretSha256 = new string('a', 64),
            },
            new OAuthClientRegistration
            {
                ClientId = "review-public-client",
                Type = OAuthClientType.Public,
                RedirectUris = ["https://public-review-client.example.invalid/callback"],
                AllowedScopes = String.Join(' ', scopes),
            },
        ], maximumStartsPerMinute: 10);
        InvoiceMcpOAuthMetadata metadata = new(codes, tokens);

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddInvoiceMcp();
        using IHost host = builder.Build();
        DefaultHttpContext request = new();
        InvoiceMcp function = new(host.Services.GetRequiredService<InvoiceMcpEndpoint>(), tokens, metadata);
        JsonElement resource = ToJson(function.InvoiceMcpProtectedResource(request.Request));
        JsonElement authorization = ToJson(new InvoiceMcpOAuthDiscovery(metadata).InvoiceMcpOAuthAuthorizationServer(request.Request));
        HttpTriggerAttribute trigger = typeof(InvoiceMcp).GetMethod(nameof(InvoiceMcp.Run))!
            .GetParameters().Single(parameter => parameter.ParameterType == typeof(HttpRequest))
            .GetCustomAttribute<HttpTriggerAttribute>()!;
        Assert.IsNotNull(trigger);
        string route = trigger.Route ?? throw new InvalidOperationException("The declared MCP route is missing.");
        Assert.IsFalse(String.IsNullOrWhiteSpace(route));
        string declaredRoute = "/" + route.TrimStart('/');
        string[] declaredMethods = (trigger.Methods ?? throw new InvalidOperationException("The declared transport methods are missing."))
            .Order(StringComparer.OrdinalIgnoreCase).Select(method => method.ToLowerInvariant()).ToArray();

        CollectionAssert.AreEquivalent(scopes, Strings(resource, "scopes_supported"));
        CollectionAssert.AreEquivalent(scopes, Strings(authorization, "scopes_supported"));
        Assert.AreEqual(Resource, resource.GetProperty("resource").GetString());

        SortedDictionary<string, JsonElement> descriptions = new(StringComparer.Ordinal);
        SortedDictionary<string, List<string[]>> grants = new(StringComparer.Ordinal);
        for (int mask = 0; mask < (1 << optional.Length); mask++)
        {
            string[] selected = optional.Where((_, index) => (mask & (1 << index)) != 0)
                .Append(read).Order(StringComparer.Ordinal).ToArray();
            string bearer = tokens.Issue(new OAuthRedeemedCode(Client, Resource,
                new OAuthBusinessGrant(biller, biller, group, String.Join(' ', selected)))).AccessToken;
            (int status, string body) = await ListToolsAsync(host, function, declaredRoute, bearer);
            Assert.AreEqual(200, status);
            using JsonDocument reply = ParseReply(body);
            JsonElement list = reply.RootElement.GetProperty("result");
            Assert.IsTrue(!list.TryGetProperty("nextCursor", out JsonElement cursor) || cursor.ValueKind == JsonValueKind.Null,
                "Capture every tool before publishing a contract.");
            HashSet<string> unique = new(StringComparer.Ordinal);
            foreach (JsonElement tool in list.GetProperty("tools").EnumerateArray())
            {
                string name = tool.GetProperty("name").GetString()!;
                Assert.IsFalse(String.IsNullOrWhiteSpace(name));
                Assert.IsTrue(unique.Add(name), "Duplicate discovered tool.");
                _ = tool.GetProperty("inputSchema");
                if (descriptions.TryGetValue(name, out JsonElement previous))
                {
                    Assert.IsTrue(JsonElement.DeepEquals(previous, tool), $"Tool schema varies with consent: {name}.");
                }
                else
                {
                    descriptions.Add(name, tool.Clone());
                    grants.Add(name, []);
                }

                // Enumeration visits every proper subset before its superset.
                // Persist only minimal sufficient sets, not a redundant power set.
                if (!grants[name].Any(previousGrant => previousGrant.All(scope => selected.Contains(scope, StringComparer.Ordinal))))
                    grants[name].Add(selected);
            }
            // Minimal sufficient grant sets are sound only if discovery visibility
            // is monotone for every scope superset; a disappear/reappear must
            // fail export rather than become a falsely compatible contract.
            RequireMonotoneVisibility(grants, selected, unique);
            if (mask == (1 << optional.Length) - 1)
            {
                CollectionAssert.AreEquivalent(descriptions.Keys.ToArray(), unique.ToArray(),
                    "A full valid scope grant must expose every available tool.");
                CollectionAssert.AreEquivalent(InvoiceMcpToolPermissions.ClassifiedNames.ToArray(), unique.ToArray(),
                    "Every actual SDK tool must have an explicit capability.");
            }
        }

        Assert.IsTrue(descriptions.Count > 0);
        var contract = new
        {
            formatVersion = 1,
            scopes,
            resourcePath = new Uri(resource.GetProperty("resource").GetString()!).PathAndQuery,
            declaredMcpRoute = declaredRoute,
            declaredMcpMethods = declaredMethods,
            authorization = AuthorizationProfile(authorization, resource),
            registrationProfiles = CaptureOptionalRegistrationProfiles(transactions, group, scopes),
            tools = descriptions.Select(entry => new
            {
                name = entry.Key,
                grantOptions = grants[entry.Key].OrderBy(grant => String.Join(' ', grant), StringComparer.Ordinal),
                inputSchema = entry.Value.GetProperty("inputSchema"),
                outputSchema = Optional(entry.Value, "outputSchema"),
                annotations = Optional(entry.Value, "annotations"),
            }).ToArray(),
        };

        string? destination = Environment.GetEnvironmentVariable("TEST_MCP_RELEASE_CONTRACT");
        if (!String.IsNullOrWhiteSpace(destination))
        {
            Assert.IsTrue(Path.IsPathFullyQualified(destination), "Use an explicit diagnostic artifact path.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write);
            await JsonSerializer.SerializeAsync(output, contract, new JsonSerializerOptions { WriteIndented = true });
        }
    }

    private static void RequireMonotoneVisibility(IReadOnlyDictionary<string, List<string[]>> known,
        IReadOnlyCollection<string> selected, IReadOnlySet<string> visible)
    {
        foreach ((string tool, List<string[]> minima) in known)
        {
            if (minima.Any(grant => grant.All(scope => selected.Contains(scope, StringComparer.Ordinal))))
                Assert.IsTrue(visible.Contains(tool), $"Tool visibility disappears under a scope superset: {tool}.");
        }
    }

    [TestMethod]
    public void Minimal_grant_export_rejects_disappearing_intermediate_scope_superset()
    {
        IReadOnlyDictionary<string, List<string[]>> minima = new Dictionary<string, List<string[]>>
        {
            ["public-read"] = [["read"]],
            ["requires-write"] = [["read", "write"]],
        };
        RequireMonotoneVisibility(minima, ["read"], new HashSet<string> { "public-read" });
        RequireMonotoneVisibility(minima, ["read", "different"], new HashSet<string> { "public-read" });
        Assert.ThrowsExactly<AssertFailedException>(() =>
            RequireMonotoneVisibility(minima, ["read", "different"], new HashSet<string>()));
        RequireMonotoneVisibility(minima, ["read", "write", "different"], new HashSet<string> { "public-read", "requires-write" });
    }

    // The complete request construction, middleware invocation and JSON/SSE
    // extraction are part of the copied immutable comparison instrument.
    // Neither revision's unrelated test helpers own this interpretation.
    private static async Task<(int Status, string Body)> ListToolsAsync(IHost host, InvoiceMcp function,
        string route, string bearer)
    {
        using IServiceScope scope = host.Services.CreateScope();
        using MemoryStream input = new(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""));
        using MemoryStream output = new();
        DefaultHttpContext request = new()
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal()
        };
        request.Request.Method = HttpMethods.Post;
        request.Request.Path = route;
        request.Request.ContentType = "application/json";
        request.Request.ContentLength = input.Length;
        request.Request.Body = input;
        request.Request.Headers.Accept = "application/json, text/event-stream";
        request.Request.Headers["Mcp-Protocol-Version"] = "2025-11-25";
        request.Request.Headers.Authorization = $"Bearer {bearer}";
        request.Response.Body = output;
        PrincipalParser parser = new(Microsoft.Extensions.Options.Options.Create(new IdentityServiceOptions
        {
            AccessTokenSecret = "synthetic-release-contract-signing-key-never-used-in-production",
            AccessTokenIssuer = "synthetic-release-contract",
            AccessTokenAudience = "synthetic-release-contract-client",
        }));
        Type type = typeof(PrincipalParser).Assembly.GetType("Niobium.Platform.Identity.BearerTokenMiddleware", throwOnError: true)!;
        IMiddleware middleware = (IMiddleware)Activator.CreateInstance(type, parser)!;
        await middleware.InvokeAsync(request, async context =>
        {
            IActionResult result = await function.Run(context.Request);
            await result.ExecuteResultAsync(new ActionContext(context,
                new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
        });
        return (request.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()));
    }

    private static JsonDocument ParseReply(string body)
    {
        if (body.TrimStart().StartsWith('{'))
            return JsonDocument.Parse(body);
        string[] events = body.Split('\n').Where(line => line.StartsWith("data: {", StringComparison.Ordinal)).ToArray();
        Assert.HasCount(1, events, "Expected one unambiguous JSON-RPC tools/list response.");
        return JsonDocument.Parse(events[0][6..]);
    }

    private static object AuthorizationProfile(JsonElement authorization, JsonElement resource) => new
    {
        issuer = Endpoint(authorization, "issuer"),
        resourceIdentifier = Endpoint(resource, "resource"),
        authorizationServers = Strings(resource, "authorization_servers"),
        bearerMethods = Strings(resource, "bearer_methods_supported"),
        authorizationEndpoint = Endpoint(authorization, "authorization_endpoint"),
        tokenEndpoint = Endpoint(authorization, "token_endpoint"),
        revocationEndpoint = Endpoint(authorization, "revocation_endpoint"),
        registrationEndpoint = Endpoint(authorization, "registration_endpoint"),
        grantTypes = Strings(authorization, "grant_types_supported"),
        responseTypes = Strings(authorization, "response_types_supported"),
        challengeMethods = Strings(authorization, "code_challenge_methods_supported"),
        tokenAuthenticationMethods = Strings(authorization, "token_endpoint_auth_methods_supported"),
        revocationAuthenticationMethods = Strings(authorization, "revocation_endpoint_auth_methods_supported"),
        tokenAuthenticationSigningAlgorithms = Strings(authorization, "token_endpoint_auth_signing_alg_values_supported"),
        revocationAuthenticationSigningAlgorithms = Strings(authorization, "revocation_endpoint_auth_signing_alg_values_supported"),
        authorizationResponseIssuer = Flag(authorization, "authorization_response_iss_parameter_supported"),
        clientIdMetadataDocumentSupported = Flag(authorization, "client_id_metadata_document_supported"),
    };

    private static IReadOnlyDictionary<string, object> CaptureOptionalRegistrationProfiles(
        OAuthTransactionDomain transactions, Guid group, string[] scopes)
    {
        // The baseline-reviewed instrument runs against old and new source
        // revisions. Reflection detects the additive opt-in client mode
        // without requiring the old source to implement future types or
        // contacting the real provider. Discovery is metadata only.
        SortedDictionary<string, object> result = new(StringComparer.Ordinal);
        if (!Enum.TryParse("ChatGptClientMetadataDocument", out OAuthClientType signedType))
            return result;
        Type type = typeof(OAuthAuthorizationCodeFlow).Assembly.GetType(
            "Niobium.Invoicing.Authentication.OAuthChatGptSignedClient", throwOnError: true)!;
        const string issuer = "https://test.api.invoicing.niobium.co.nz";
        const string resource = issuer + "/mcp";
        using IDisposable signed = (IDisposable)Activator.CreateInstance(type, issuer, transactions, TimeProvider.System)!;
        OAuthClientRegistration[] registrations =
        [
            new OAuthClientRegistration
            {
                ClientId = "https://chatgpt.com/oauth/client.json",
                Type = signedType,
                RedirectUris = ["https://chatgpt.com/connector_platform_oauth_redirect"],
                AllowedScopes = String.Join(' ', scopes),
            },
        ];
        OAuthAuthorizationCodeFlow codes = (OAuthAuthorizationCodeFlow)Activator.CreateInstance(
            typeof(OAuthAuthorizationCodeFlow), transactions, resource, registrations, 10, signed)!;
        InvoiceMcpOAuthTokenService tokens = new(issuer, resource, RandomNumberGenerator.GetBytes(32), 300, TimeProvider.System, [group]);
        InvoiceMcpOAuthMetadata metadata = new(codes, tokens);
        var context = new DefaultHttpContext();
        JsonElement auth = ToJson(new InvoiceMcpOAuthDiscovery(metadata).InvoiceMcpOAuthAuthorizationServer(context.Request));
        // The protected-resource representation comes from the same actual
        // configured metadata. No business tool or provider is invoked.
        JsonElement protectedResource = JsonSerializer.SerializeToElement(metadata.ProtectedResource());
        result.Add("chatgpt-cimd", AuthorizationProfile(auth, protectedResource));
        return result;
    }

    private static JsonElement ToJson(IActionResult result)
    {
        Assert.IsInstanceOfType<JsonResult>(result);
        return JsonSerializer.SerializeToElement(((JsonResult)result).Value);
    }

    private static string[] Strings(JsonElement data, string name) => data.TryGetProperty(name, out JsonElement value)
        ? value.EnumerateArray().Select(item => item.GetString()!).Order(StringComparer.Ordinal).ToArray()
        : [];

    private static string? Endpoint(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out JsonElement value))
            return null;
        string? endpoint = value.GetString();
        Assert.IsTrue(Uri.TryCreate(endpoint, UriKind.Absolute, out _));
        // The OAuth issuer/target is compared as an exact identifier, rather
        // than normalizing away a trailing slash or other textual change.
        return endpoint;
    }

    private static bool Flag(JsonElement data, string name)
        => data.TryGetProperty(name, out JsonElement value) && value.GetBoolean();

    private static JsonElement? Optional(JsonElement data, string name)
        => data.TryGetProperty(name, out JsonElement value) ? value : null;
}

