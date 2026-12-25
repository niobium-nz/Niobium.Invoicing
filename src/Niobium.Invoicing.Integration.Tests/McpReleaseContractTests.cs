using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Server;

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
            (int status, string body, _) = await InvoiceMcpHttpTests.SendAsync(host, new ClaimsPrincipal(),
                "POST", false, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", bearer, tokens, metadata);
            Assert.AreEqual(200, status);
            using JsonDocument reply = InvoiceMcpHttpTests.ParseMessage(body);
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
            if (mask == (1 << optional.Length) - 1)
                CollectionAssert.AreEquivalent(descriptions.Keys.ToArray(), unique.ToArray(),
                    "A full valid scope grant must expose every available tool.");
        }

        Assert.IsTrue(descriptions.Count > 0);
        var contract = new
        {
            formatVersion = 1,
            scopes,
            resourcePath = new Uri(resource.GetProperty("resource").GetString()!).PathAndQuery,
            authorization = new
            {
                issuer = Endpoint(authorization, "issuer"),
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
            },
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

    private static JsonElement ToJson(IActionResult result)
    {
        Assert.IsInstanceOfType<JsonResult>(result);
        return JsonSerializer.SerializeToElement(((JsonResult)result).Value);
    }

    private static string[] Strings(JsonElement data, string name) => data.TryGetProperty(name, out JsonElement value)
        ? value.EnumerateArray().Select(item => item.GetString()!).Order(StringComparer.Ordinal).ToArray()
        : [];

    private static string? Endpoint(JsonElement data, string name) => data.TryGetProperty(name, out JsonElement value)
        ? new Uri(value.GetString()!, UriKind.Absolute).AbsoluteUri
        : null;

    private static bool Flag(JsonElement data, string name)
        => data.TryGetProperty(name, out JsonElement value) && value.GetBoolean();

    private static JsonElement? Optional(JsonElement data, string name)
        => data.TryGetProperty(name, out JsonElement value) ? value : null;
}
