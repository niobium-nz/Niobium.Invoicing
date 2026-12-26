using System.Reflection;
using System.Security.Cryptography;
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
using Niobium.Invoicing.History;
using Niobium.Invoicing.Server;
using Niobium.Notification;
using Niobium.Messaging;
using Niobium.Messaging.ServiceBus;

namespace Niobium.Invoicing.Integration.Tests;

/// <summary>
/// Build evidence only. No Functions worker run, credential, fixture or network call.
/// The actual package's compiled function metadata is independently bound by custody.
/// </summary>
[TestClass]
public sealed class ApplicationReleaseContractTests
{
    private sealed record WireModel(string Id, string Serializer, JsonNode Options, JsonNode Shape);
    private sealed record ParameterBinding(string Name, string Type, string Binding, string? Alias, string Nullable, bool HasDefault);
    private sealed record Capability(string Name, string Classification, string Authority, int SemanticsVersion,
        string ManualContract, ParameterBinding[] ParameterBindings, string[] Request, string[] Response);
    private sealed record SerializerDependency(string Name, string Version, string InformationalVersion);
    private sealed record Outbound(string Name, string Authority, int SemanticsVersion, string Model, string Queue,
        string ContentType, string MessageType, string IdentityMapping, string DestinationPolicy, string Channel,
        JsonNode Envelope, string RepresentativeSha256);
    private sealed record Descriptor(int Schema, Capability[] Functions, WireModel[] Models, Outbound[] Outbound,
        SerializerDependency[] Dependencies);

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
        JsonSerializerOptions notify = ReadOptions(typeof(MessagingEntry<NotifyCommand>), "SerializationOptions");
        Type broker = typeof(Niobium.Messaging.ServiceBus.ServiceBusOptions).Assembly.GetType("Niobium.Messaging.ServiceBus.ServiceBusQueueBroker`1", throwOnError: true)!
            .MakeGenericType(typeof(NotifyCommand));

        Descriptor first = Build(mvc, ownedQuery, ownedResponse, registration, itemResponse, operations, incident, queue, notify, broker);
        Descriptor second = Build(mvc, ownedQuery, ownedResponse, registration, itemResponse, operations, incident, queue, notify, broker);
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
        JsonSerializerOptions operations, JsonSerializerOptions incident, JsonSerializerOptions queue,
        JsonSerializerOptions notify, Type broker)
    {
        Dictionary<string, WireModel> models = new(StringComparer.Ordinal);
        Dictionary<string, Capability> functions = new(StringComparer.Ordinal);
        Dictionary<string, SerializerDependency> dependencies = new(StringComparer.Ordinal);
        void BindDependency(Assembly assembly)
        {
            string name = assembly.GetName().Name ?? throw new AssertFailedException("Missing serializer assembly name.");
            // Invoicing's own run-specific assembly version is not an external
            // serializer dependency. Its shape and explicit semantic revision
            // are classified independently.
            if (name.StartsWith("Niobium.Invoicing.", StringComparison.Ordinal)) return;
            string version = assembly.GetName().Version?.ToString() ?? throw new AssertFailedException("Missing serializer assembly version.");
            string info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? version;
            SerializerDependency dependency = new(name, version, info);
            if (dependencies.TryGetValue(name, out SerializerDependency? prior))
                Assert.AreEqual(prior, dependency, "Ambiguous serializer dependency identity.");
            else dependencies.Add(name, dependency);
        }
        foreach (Assembly assembly in new[] { typeof(JsonSerializer).Assembly, typeof(JsonOptions).Assembly,
            typeof(FunctionAttribute).Assembly, typeof(FunctionsApplicationBuilder).Assembly, typeof(JsonMarshaller).Assembly,
            typeof(MessagingEntry<NotifyCommand>).Assembly, broker.Assembly, typeof(NotifyCommand).Assembly }) BindDependency(assembly);
        string Model(Type type, string serializer, JsonSerializerOptions original)
        {
            string id = serializer + ":" + TypeId(type);
            // Clone exact options so extracting schemas cannot mutate the
            // actual host's static serializer or subsequent integration tests.
            JsonSerializerOptions options = new(original);
            options.TypeInfoResolver ??= new DefaultJsonTypeInfoResolver();
            JsonNode settings = OptionsContract(options);
            foreach (var converter in options.Converters) BindDependency(converter.GetType().Assembly);
            if (options.TypeInfoResolver != null) BindDependency(options.TypeInfoResolver.GetType().Assembly);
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
        void Add(string name, string kind, string authority, int semantics, string manualContract,
            string[]? request = null, string[]? response = null)
        {
            Assert.IsTrue(functions.TryAdd(name, new(name, kind, authority, semantics, manualContract, [], request ?? [], response ?? [])),
                "Duplicate application capability: " + name);
        }

        // These declare payload/semantic ownership, not a second route table.
        // Route names, methods, trigger kinds and host auth are taken from
        // the actual compiled functions.metadata in release custody.
        Add("RegisterBiller", "application-json", "registered-application-biller", 1, "Verified application/subject and registration group; bounded strict JSON, validation or registration outcome.", [Model(typeof(BillerRegistration), "registration", registration)]);
        Add("DebugInvoice", "document", "function-key-operator", 1, "Function-key invoice debug document, bound issuer and invoice, no-store HTML.");
        Add("DeploymentInfo", "health", "public-health", 1, "Public sanitized immutable release identity/status, no business response.");
        Add("EmailInvoice", "status-only", "function-key-operator", 1, "Function-key bound issuer and invoice; explicit legacy email operation, created status.");
        Add("GetHTMLInvoice", "document", "recipient-link", 1, "Recipient capability in token query, bound issuer and invoice, frozen HTML or concealed absence.");
        Add("GetInvoiceItems", "application-json", "application-biller-owned", 1, "Normal owner/group logical items, committed layout, no-store typed response and concealed foreign data.", response: [Model(typeof(InvoiceItem[]), "item-response", itemResponse)]);
        Add("GetInvoiceHistory", "application-json", "application-biller-owned", 1, "Normal owner/group history, bound issuer and invoice; optional single cursor query.", response: [M<InvoiceHistoryPage>()]);
        Add("GetInvoiceStatus", "application-json", "application-biller-owned", 1, "Normal owner/group lifecycle status, bound issuer and invoice.", response: [M<InvoiceLifecycleStatus>()]);
        Add("SoftDeleteInvoice", "application-json", "application-biller-owned", 1, "Normal owner/group conditional soft-delete operation; bound identifiers and typed body.", [M<SoftDeleteInvoiceRequest>()], [M<InvoiceSoftDeletion>()]);
        Add("CancelInvoice", "application-json", "application-biller-owned", 1, "Normal owner/group conditional cancellation, bound identifiers and typed body.", [M<CancelInvoiceRequest>()], [M<InvoiceLifecycleStatus>()]);
        Add("ReconcileInvoicePaymentHistory", "application-json", "application-biller-owned", 1, "Normal owner/group payment-history reconciliation, typed operations and bound identifiers.", [M<ReconcileInvoicePaymentHistoryRequest>()], [M<InvoiceLifecycleStatus>()]);
        Add("InvoiceMcp", "mcp", "mcp-scoped-oauth", 1, "Existing MCP SDK tools and scopes contract; bearer admission, origin restriction, HTTP transport.");
        Add("InvoiceMcpProtectedResource", "oauth", "public-protocol-metadata", 1, "Existing versioned OAuth protected-resource discovery metadata.");
        Add("InvoiceMcpOAuthAuthorize", "oauth", "mcp-oauth-browser-client", 1, "Existing OAuth authorize query, exact configured client/callback, state/PKCE and browser flow.");
        Add("InvoiceMcpOAuthSignIn", "oauth", "mcp-oauth-browser-client", 1, "Existing browser sign-in form and exact OAuth transaction; shared identity authority.");
        Add("InvoiceMcpOAuthCleanup", "timer", "internal-timer", 1, "Existing OAuth expiry/retention cleanup; typed timer, no public data transfer.");
        Add("InvoiceMcpOAuthAuthorizationServer", "oauth", "public-protocol-metadata", 1, "Existing versioned OAuth authorization-server discovery contract.");
        Add("InvoiceMcpOAuthToken", "oauth", "mcp-oauth-client", 1, "Existing OAuth form and client authentication, token grants and refresh binding.");
        Add("InvoiceMcpOAuthRevoke", "oauth", "mcp-oauth-client", 1, "Existing OAuth authenticated revocation form and exact current client scope.");
        Add("InvoiceMcpRegisterBiller", "oauth", "mcp-oauth-browser-client", 1, "Existing OAuth-flow registration form and same verified application/biller binding.");
        Add("InvoiceNotificationDeliveryConsumer", "queue", "notification-receipt-queue", 1, "Trusted receipt queue, direct JSON envelope and exact message identity, bounded receipt.", [Q<NotificationDeliveryEvent>()]);
        Add("InvoiceNotificationFailureConsumer", "queue", "notification-receipt-queue", 1, "Trusted failure queue, direct JSON envelope and exact message identity, bounded receipt.", [Q<NotificationSubmissionFailureEvent>()]);
        Add("InvoiceOperationsAccess", "status-only", "operator-entitlement", 1, "Normal verified application operator entitlement, status only.");
        Type incidentRequest = typeof(InvoiceOperationsApi).GetNestedType("IncidentRequest", BindingFlags.NonPublic)
            ?? throw new AssertFailedException("Missing inspected incident request type.");
        Add("InspectInvoiceIncident", "manual-json", "operator-entitlement", 1, "Normal operator entitlement, bounded strict JSON, no query, sanitized incident observations.", [Model(incidentRequest, "operations", incident)]);
        Add("InvoiceOperationsPageHtml", "operations-ui", "public-operations-ui", 1, "Same-host static operations HTML asset and protective response headers.");
        Add("InvoiceOperationsPageScript", "operations-ui", "public-operations-ui", 1, "Same-host static operations script asset and protective response headers.");
        Add("InvoiceOperationsPageStyle", "operations-ui", "public-operations-ui", 1, "Same-host static operations stylesheet asset and protective response headers.");
        Add("InvoiceOperationsPageConfiguration", "manual-json", "public-operations-ui", 1, "Bound public operations login configuration only; no credential or private data.");
        Add("InvoiceOperationsPageChallenge", "manual-json", "operations-identity-exchange", 1, "Same-origin strict bounded JSON, registered application email challenge; no arbitrary authority.", [Ops<OperationsChallenge>()]);
        Add("InvoiceOperationsPageSession", "manual-json", "operations-identity-exchange", 1, "Same-origin strict bounded JSON and shared registered application token exchange.", [Ops<OperationsVerification>()], [M<OperationsSessionReceipt>()]);
        Type OperatorRequest(string name) => typeof(InvoiceOperationsEntitlementApi).GetNestedType(name, BindingFlags.NonPublic)
            ?? throw new AssertFailedException("Missing inspected operator-administration request type.");
        Add("ReadInvoiceOperatorEntitlement", "manual-json", "operator-authority-administration", 1, "Explicitly configured capability; disabled before authority access, otherwise exact same-group active actor/target and current stored admin role, bounded lookup.", [Model(OperatorRequest("Lookup"), "operations", operations)], [M<InvoiceOperatorEntitlementReceipt>()]);
        Add("ChangeInvoiceOperatorEntitlement", "manual-json", "operator-authority-administration", 1, "Explicitly configured capability; same authority policy, exact operation and expected version; only the separate read role.", [Model(OperatorRequest("Mutation"), "operations", operations)], [M<InvoiceOperatorEntitlementReceipt>()]);
        Add("ReconcileInvoiceOperatorEntitlement", "manual-json", "operator-authority-administration", 1, "Explicitly configured capability; same authority policy, exact existing receipt lookup only.", [Model(OperatorRequest("Reconciliation"), "operations", operations)], [M<InvoiceOperatorEntitlementReceipt>()]);
        Add("InvoiceEntitlementsPageHtml", "operations-ui", "public-operator-administration-ui", 1, "Explicitly configured capability; disabled before resource read, same-host static page and protective headers.");
        Add("InvoiceEntitlementsPageSession", "manual-json", "operator-administration-identity-exchange", 1, "Explicitly configured capability; disabled before credential exchange; otherwise same-origin and distinct role claim with shared application exchange.", [Ops<OperationsVerification>()], [M<OperationsSessionReceipt>()]);
        Add("GetInvoicePaymentBalance", "application-json", "application-biller-owned", 1, "Normal owner/group payment balance; bound issuer and invoice.", response: [M<InvoicePaymentBalance>()]);
        Add("GetInvoicePayment", "application-json", "application-biller-owned", 1, "Normal owner/group payment detail; bound issuer, invoice and operation.", response: [M<InvoicePaymentEntry>()]);
        Add("RecordInvoicePayment", "application-json", "application-biller-owned", 1, "Normal owner/group typed record operation; bound issuer and invoice, exact replay.", [M<RecordInvoicePaymentRequest>()], [M<InvoicePaymentBalance>()]);
        Add("ReverseInvoicePayment", "application-json", "application-biller-owned", 1, "Normal owner/group typed reversal; bound issuer and invoice, exact replay.", [M<ReverseInvoicePaymentRequest>()], [M<InvoicePaymentBalance>()]);
        Add("GetInvoiceRecipientLink", "application-json", "application-biller-owned", 1, "Normal owner/group recipient-link details, bound issuer and invoice; private response.", response: [M<InvoiceRecipientLinkDetails>()]);
        Add("RevokeInvoiceRecipientLink", "application-json", "application-biller-owned", 1, "Normal owner/group typed generation-bound recipient-link revocation.", [M<ChangeInvoiceRecipientLinkRequest>()], [M<InvoiceRecipientLinkResult>()]);
        Add("ReplaceInvoiceRecipientLink", "application-json", "application-biller-owned", 1, "Normal owner/group typed generation-bound recipient-link replacement.", [M<ChangeInvoiceRecipientLinkRequest>()], [M<InvoiceRecipientLinkResult>()]);
        Add("IssueInvoiceCommandConsumer", "queue", "trusted-invoice-command-queue", 1, "Private trusted issue command, direct JSON with embedded Billee and existing notification policy.", [Q<IssueInvoiceCommand>()]);
        Add("NewInvoice", "application-json", "application-biller-owned", 1, "Normal authenticated Biller/group issuance and typed body; existing ordinary notification policy.", [M<IssueInvoiceRequest>()]);
        Add("QueryOwnedBillees", "application-json", "registered-application-owned", 1, "Verified registered application/group owner; bounded exact JSON, no query, owner-scoped page.", [Request<BilleeDirectoryQuery>()], [Response<BilleeApplicationPage>()]);
        Add("LookupOwnedBillee", "application-json", "registered-application-owned", 1, "Verified registered application/group owner; bounded exact JSON, no query, owned record.", [Request<BilleeLookupQuery>()], [Response<BilleeRecord>()]);
        Add("QueryOwnedInvoices", "application-json", "registered-application-owned", 1, "Verified registered application/group owner; bounded exact JSON, no query, owned invoice page.", [Request<InvoiceDirectoryQuery>()], [Response<InvoiceApplicationPage>()]);
        Add("LookupOwnedInvoice", "application-json", "registered-application-owned", 1, "Verified registered application/group owner; bounded exact JSON, no query, logical owned detail.", [Request<InvoiceLookupQuery>()], [Response<InvoiceApplicationDetails>()]);
        Add("Auth", "shared-identity", "shared-identity-exchange", 1, "Existing shared application exchange path and placeholder transport; separate identity/OAuth ABI.");
        Add("RSAS", "shared-identity", "shared-resource-signature", 1, "Existing shared resource-signature path and transport; separate identity ABI.");
        Add("InvoiceVisualLinkCleanup", "timer", "internal-timer", 1, "Existing visual-link expiry cleanup; no client operation.");
        Add("InvoiceVisualLinkView", "document", "owned-short-lived-visual-link", 1, "Opaque short-lived capability, GET bootstrap and bounded form POST, no query, no-store HTML.");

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
            ParameterBinding[] parameters = x.Method.GetParameters().Select(BindingContract).ToArray();
            functions[x.Function!.Name] = c with { ParameterBindings = parameters };
            foreach (ParameterInfo p in x.Method.GetParameters())
            {
                if (p.GetCustomAttributes(inherit: false).Any(a => a.GetType().Name == "FromBodyAttribute"))
                    Assert.IsTrue(c.Request.Contains(MvcId(p.ParameterType)),
                        "Actual bound HTTP body is missing from capability: " + c.Name);
            }
        }
        string notifyModel = Model(typeof(NotifyCommand), "queue-published", notify);
        // Pure representative payload+envelope from the actual shared message
        // abstraction. No message is sent and there are no real addresses/IDs.
        MessagingEntry<NotifyCommand> sample = new()
        {
            ID = "fictional-invoice-identity",
            Value = new NotifyCommand
            {
                ID = "fictional-invoice-identity",
                Tenant = Guid.Parse("11111111-1111-4111-8111-111111111111"),
                Channel = Niobium.Invoicing.Constants.InvoiceNotificationChannel,
                Destination = "nobody@example.invalid",
                DestinationDisplayName = "Fictional",
                Parameters = new() { ["fictional"] = "sample" },
            }
        };
        string queueName = broker.GetProperty("QueueName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?
            .GetValue(null) as string ?? throw new AssertFailedException("Shared published queue identity missing.");
        string contentType = broker.GetField("MessageContentType", BindingFlags.Public | BindingFlags.Static)?
            .GetRawConstantValue() as string ?? throw new AssertFailedException("Shared published envelope content type missing.");
        string messageType = sample.Type ?? throw new AssertFailedException("Shared published envelope type missing.");
        JsonNode envelope = JsonSerializer.SerializeToNode(new
        {
            body = "direct serialized NotifyCommand",
            messageId = "exact invoice full identity",
            typeProperty = "Content-Type",
            authorizationProperty = "optional existing broker authenticator",
            schedule = "none for invoice notification",
        }, JsonSerializerOptions.Web)!;
        string exampleHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sample.Body)));
        Outbound published = new("InvoiceNotification", "committed-invoice-notification-policy", 1, notifyModel,
            queueName, contentType, messageType, "invoice full identity binds command ID and envelope ID",
            "configured NotificationQueueOptions namespace, frozen invoice recipient and Billee display name",
            Niobium.Invoicing.Constants.InvoiceNotificationChannel, envelope, exampleHash);

        return new(1, [.. functions.Values.OrderBy(x => x.Name, StringComparer.Ordinal)],
            [.. models.Values.OrderBy(x => x.Id, StringComparer.Ordinal)], [published],
            [.. dependencies.Values.OrderBy(x => x.Name, StringComparer.Ordinal)]);
    }

    private static ParameterBinding BindingContract(ParameterInfo parameter)
    {
        object[] attributes = parameter.GetCustomAttributes(inherit: false);
        object? query = attributes.SingleOrDefault(a => a.GetType().Name == "FromQueryAttribute");
        string binding = attributes.Any(a => a.GetType().Name == "FromBodyAttribute") ? "from-body"
            : query != null ? "from-query"
            : attributes.Any(a => a.GetType().Name == "HttpTriggerAttribute") ? "http-request"
            : attributes.Any(a => a.GetType().Name == "ServiceBusTriggerAttribute") ? "servicebus-envelope"
            : attributes.Any(a => a.GetType().Name == "TimerTriggerAttribute") ? "timer-trigger"
            : parameter.ParameterType == typeof(CancellationToken) ? "cancellation"
            : parameter.ParameterType == typeof(FunctionContext) ? "context"
            : "implicit-host";
        string? alias = query?.GetType().GetProperty("Name")?.GetValue(query) as string;
        return new(parameter.Name ?? throw new AssertFailedException("Unnamed compiled binding."),
            TypeId(parameter.ParameterType), binding, alias,
            new NullabilityInfoContext().Create(parameter).ReadState.ToString(), parameter.HasDefaultValue);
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
