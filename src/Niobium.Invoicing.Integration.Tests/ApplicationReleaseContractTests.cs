using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Niobium.Invoicing.Authentication;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Browsing;
using Niobium.Invoicing.Server;
using Niobium.Notification;

namespace Niobium.Invoicing.Integration.Tests;

/// <summary>
/// Build evidence only. No Functions worker run, credential, fixture or network call.
/// The actual package's compiled function metadata is independently bound by custody.
/// </summary>
[TestClass]
public sealed class ApplicationReleaseContractTests
{
    private sealed record WireModel(string Id, string Serializer, JsonNode Options, JsonNode Shape);
    private sealed record Capability(string Name, string Classification, int SemanticsVersion, string[] Request, string[] Response);
    private sealed record Descriptor(int Schema, Capability[] Functions, WireModel[] Models);

    [TestMethod]
    public void Export_actual_application_release_contract()
    {
        // MVC's registered serializer applies to normal IActionResult and
        // [FromBody] with the actual Functions ASP.NET integration.
        FunctionsApplicationBuilder host = FunctionsApplication.CreateBuilder([]);
        host.ConfigureFunctionsWebApplication();
        using ServiceProvider services = host.Services.BuildServiceProvider();
        JsonSerializerOptions mvc = services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        JsonSerializerOptions ownedQuery = ReadOptions(typeof(OwnedInvoicingQueries), "QueryJson");
        JsonSerializerOptions ownedResponse = ReadOptions(typeof(OwnedInvoicingQueries), "ResponseJson");
        JsonSerializerOptions registration = ReadOptions(typeof(BillerRegistrationApi), "RequestJson");
        JsonSerializerOptions itemResponse = ReadOptions(typeof(InvoiceLifecycleFunctions), "ItemJson");
        JsonSerializerOptions operations = ReadOptions(typeof(InvoiceOperationsPage), "InputJson");
        JsonSerializerOptions incident = ReadOptions(typeof(InvoiceOperationsApi), "RequestJson");
        Type queueSettings = typeof(JsonMarshaller).Assembly.GetType("Niobium.JsonMarshallingSettings", throwOnError: true)!;
        JsonSerializerOptions queue = ReadOptions(queueSettings, "CamelCase");

        Descriptor first = Build(mvc, ownedQuery, ownedResponse, registration, itemResponse, operations, incident, queue);
        Descriptor second = Build(mvc, ownedQuery, ownedResponse, registration, itemResponse, operations, incident, queue);
        string actual = JsonSerializer.Serialize(first, JsonSerializerOptions.Web);
        Assert.AreEqual(actual, JsonSerializer.Serialize(second, JsonSerializerOptions.Web),
            "The compiled wire descriptor must be deterministic.");
        Assert.IsTrue(Encoding.UTF8.GetByteCount(actual) < 4 * 1024 * 1024,
            "Application contract evidence is bounded.");

        string? path = Environment.GetEnvironmentVariable("APPLICATION_RELEASE_CONTRACT_OUTPUT");
        if (!String.IsNullOrWhiteSpace(path))
        {
            // This optional build artifact is generated only by the normal
            // credential-free packaging hook, never by deployed application code.
            // A stale file must not masquerade as the current compiled proof.
            using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(Encoding.UTF8.GetBytes(actual));
        }
    }

    private static Descriptor Build(JsonSerializerOptions mvc, JsonSerializerOptions ownedQuery,
        JsonSerializerOptions ownedResponse, JsonSerializerOptions registration, JsonSerializerOptions itemResponse,
        JsonSerializerOptions operations, JsonSerializerOptions incident, JsonSerializerOptions queue)
    {
        Dictionary<string, WireModel> models = new(StringComparer.Ordinal);
        Dictionary<string, Capability> functions = new(StringComparer.Ordinal);
        string Model(Type type, string serializer, JsonSerializerOptions original)
        {
            string id = serializer + ":" + TypeId(type);
            // Clone exact options so extracting schemas cannot mutate the
            // actual host's static serializer or subsequent integration tests.
            JsonSerializerOptions options = new(original);
            options.TypeInfoResolver ??= new DefaultJsonTypeInfoResolver();
            JsonNode settings = OptionsContract(options);
            if (models.TryGetValue(id, out WireModel? prior))
            {
                Assert.AreEqual(prior.Options.ToJsonString(), settings.ToJsonString(),
                    "One model identifier must not refer to different serializers.");
                return id;
            }
            JsonNode shape = options.GetJsonSchemaAsNode(type);
            Assert.IsTrue(shape is JsonObject obj && obj.Count > 0,
                "Typed payload needs a classified serializer shape: " + id);
            models.Add(id, new(id, serializer, settings, shape));
            return id;
        }
        string M<T>() => Model(typeof(T), "mvc-web", mvc);
        string Q<T>() => Model(typeof(T), "queue-shared", queue);
        string Request<T>() => Model(typeof(T), "owned-query", ownedQuery);
        string Response<T>() => Model(typeof(T), "owned-response", ownedResponse);
        string Ops<T>() => Model(typeof(T), "operations", operations);
        void Add(string name, string kind, string[]? request = null, string[]? response = null, int semantics = 1)
        {
            Assert.IsTrue(functions.TryAdd(name, new(name, kind, semantics, request ?? [], response ?? [])),
                "Duplicate application capability: " + name);
        }

        // These declare payload/semantic ownership, not a second route table.
        // Route names, methods, trigger kinds and host auth are taken from
        // the actual compiled functions.metadata in release custody.
        Add("RegisterBiller", "application-json", [Model(typeof(BillerRegistration), "registration", registration)]);
        Add("DebugInvoice", "document");
        Add("DeploymentInfo", "health");
        Add("EmailInvoice", "status-only");
        Add("GetHTMLInvoice", "document");
        Add("GetInvoiceItems", "application-json", response: [Model(typeof(InvoiceItem[]), "item-response", itemResponse)]);
        Add("GetInvoiceHistory", "application-json", response: [M<InvoiceHistoryPage>()]);
        Add("GetInvoiceStatus", "application-json", response: [M<InvoiceLifecycleStatus>()]);
        Add("SoftDeleteInvoice", "application-json", [M<SoftDeleteInvoiceRequest>()], [M<InvoiceSoftDeletion>()]);
        Add("CancelInvoice", "application-json", [M<CancelInvoiceRequest>()], [M<InvoiceLifecycleStatus>()]);
        Add("ReconcileInvoicePaymentHistory", "application-json", [M<ReconcileInvoicePaymentHistoryRequest>()], [M<InvoiceLifecycleStatus>()]);
        Add("InvoiceMcp", "mcp");
        Add("InvoiceMcpProtectedResource", "oauth");
        Add("InvoiceMcpOAuthAuthorize", "oauth");
        Add("InvoiceMcpOAuthSignIn", "oauth");
        Add("InvoiceMcpOAuthCleanup", "timer");
        Add("InvoiceMcpOAuthAuthorizationServer", "oauth");
        Add("InvoiceMcpOAuthToken", "oauth");
        Add("InvoiceMcpOAuthRevoke", "oauth");
        Add("InvoiceMcpRegisterBiller", "oauth");
        Add("InvoiceNotificationDeliveryConsumer", "queue", [Q<NotificationDeliveryEvent>()]);
        Add("InvoiceNotificationFailureConsumer", "queue", [Q<NotificationSubmissionFailureEvent>()]);
        Add("InvoiceOperationsAccess", "status-only");
        Type incidentRequest = typeof(InvoiceOperationsApi).GetNestedType("IncidentRequest", BindingFlags.NonPublic)
            ?? throw new AssertFailedException("Missing inspected incident request type.");
        Add("InspectInvoiceIncident", "manual-json", [Model(incidentRequest, "operations", incident)]);
        Add("InvoiceOperationsPageHtml", "operations-ui");
        Add("InvoiceOperationsPageScript", "operations-ui");
        Add("InvoiceOperationsPageStyle", "operations-ui");
        Add("InvoiceOperationsPageConfiguration", "manual-json");
        Add("InvoiceOperationsPageChallenge", "manual-json", [Ops<OperationsChallenge>()]);
        Add("InvoiceOperationsPageSession", "manual-json", [Ops<OperationsVerification>()]);
        Add("GetInvoicePaymentBalance", "application-json", response: [M<InvoicePaymentBalance>()]);
        Add("GetInvoicePayment", "application-json", response: [M<InvoicePaymentEntry>()]);
        Add("RecordInvoicePayment", "application-json", [M<RecordInvoicePaymentRequest>()], [M<InvoicePaymentBalance>()]);
        Add("ReverseInvoicePayment", "application-json", [M<ReverseInvoicePaymentRequest>()], [M<InvoicePaymentBalance>()]);
        Add("GetInvoiceRecipientLink", "application-json", response: [M<InvoiceRecipientLinkDetails>()]);
        Add("RevokeInvoiceRecipientLink", "application-json", [M<ChangeInvoiceRecipientLinkRequest>()], [M<InvoiceRecipientLinkResult>()]);
        Add("ReplaceInvoiceRecipientLink", "application-json", [M<ChangeInvoiceRecipientLinkRequest>()], [M<InvoiceRecipientLinkResult>()]);
        Add("IssueInvoiceCommandConsumer", "queue", [Q<IssueInvoiceCommand>()]);
        Add("NewInvoice", "application-json", [M<IssueInvoiceRequest>()]);
        Add("QueryOwnedBillees", "application-json", [Request<BilleeDirectoryQuery>()], [Response<BilleeApplicationPage>()]);
        Add("LookupOwnedBillee", "application-json", [Request<BilleeLookupQuery>()], [Response<BilleeRecord>()]);
        Add("QueryOwnedInvoices", "application-json", [Request<InvoiceDirectoryQuery>()], [Response<InvoiceApplicationPage>()]);
        Add("LookupOwnedInvoice", "application-json", [Request<InvoiceLookupQuery>()], [Response<InvoiceApplicationDetails>()]);
        Add("Auth", "shared-identity");
        Add("RSAS", "shared-identity");
        Add("InvoiceVisualLinkCleanup", "timer");
        Add("InvoiceVisualLinkView", "document");

        var compiled = typeof(NewInvoice).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Select(m => (Method: m, Function: m.GetCustomAttribute<FunctionAttribute>(inherit: false)))
            .Where(x => x.Function != null).ToArray();
        CollectionAssert.AreEquivalent(functions.Keys.ToArray(), compiled.Select(x => x.Function!.Name).ToArray(),
            "Every actual worker function must declare one application capability.");
        foreach (var x in compiled)
        {
            Capability c = functions[x.Function!.Name];
            foreach (ParameterInfo p in x.Method.GetParameters())
            {
                if (p.GetCustomAttributes(inherit: false).Any(a => a.GetType().Name == "FromBodyAttribute"))
                    Assert.IsTrue(c.Request.Contains(MvcId(p.ParameterType)),
                        "Actual bound HTTP body is missing from capability: " + c.Name);
            }
        }
        return new(1, [.. functions.Values.OrderBy(x => x.Name, StringComparer.Ordinal)],
            [.. models.Values.OrderBy(x => x.Id, StringComparer.Ordinal)]);
    }

    private static string MvcId(Type type) => "mvc-web:" + TypeId(type);
    private static string TypeId(Type type) => type.IsArray
        ? TypeId(type.GetElementType()!) + ".Array"
        : (type.FullName ?? throw new AssertFailedException("Unnamed contract type.")).Replace('+', '.');

    private static JsonSerializerOptions ReadOptions(Type type, string name)
        => type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
            as JsonSerializerOptions ?? throw new AssertFailedException("Actual serializer settings missing: " + type.Name + "." + name);

    private static JsonNode OptionsContract(JsonSerializerOptions options)
        => JsonSerializer.SerializeToNode(new
        {
            namingPolicy = options.PropertyNamingPolicy?.GetType().FullName,
            dictionaryPolicy = options.DictionaryKeyPolicy?.GetType().FullName,
            options.PropertyNameCaseInsensitive,
            options.AllowDuplicateProperties,
            unmappedMemberHandling = options.UnmappedMemberHandling.ToString(),
            defaultIgnoreCondition = options.DefaultIgnoreCondition.ToString(),
            numberHandling = options.NumberHandling.ToString(),
            options.MaxDepth,
            options.RespectNullableAnnotations,
            options.RespectRequiredConstructorParameters,
            options.AllowTrailingCommas,
            readCommentHandling = options.ReadCommentHandling.ToString(),
            unknownTypeHandling = options.UnknownTypeHandling.ToString(),
            options.IgnoreReadOnlyFields,
            options.IgnoreReadOnlyProperties,
            options.IncludeFields,
            referenceHandler = options.ReferenceHandler?.GetType().FullName,
            resolver = options.TypeInfoResolver?.GetType().FullName,
            converters = options.Converters.Select(c => c.GetType().FullName).ToArray(),
        }, JsonSerializerOptions.Web)!;
}
