using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Niobium.Invoicing.Items;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    // This intentionally independent raw verifier belongs to the pinned main
    // suite, not to the candidate's application codec or configuration.
    private const string AdmissionPartition = "invoice-id-admission-v1";
    private const string AdmissionTable = "InvoiceIssueOperation";
    private const string AdmissionSchema = "niobium:invoice-id-admission:1";

    internal sealed record TestReleaseIdentity(string Commit, string Publisher, string Run, string Attempt, bool Restored);
    private static TestReleaseIdentity? verifiedTestRelease;
    internal sealed class TestReleaseDriftException() : InvalidOperationException("The exact TEST release is no longer proven; fixture mutation is held.");
    private static volatile bool releaseDriftHeld;
    private static bool releaseDriftReceiptAttempted;
    // Internal only. The public report never contains any of these coords.
    private sealed record SyntheticCleanupIdentity(Guid Owner, long? Invoice, Guid? Customer, Guid? Operation, string Scope, bool Acknowledged);
    private static readonly List<SyntheticCleanupIdentity> retainedCleanupIdentities = [];
    private sealed record SyntheticRawCleanupIdentity(string Table, string Partition, string Row, string Scope, bool Acknowledged);
    private static readonly List<SyntheticRawCleanupIdentity> retainedRawCleanupIdentities = [];
    internal static void RememberRawCleanup(string table, string partition, string row, string scope, bool acknowledged)
    {
        acknowledged |= retainedRawCleanupIdentities.Any(i=>i.Table==table && i.Partition==partition && i.Row==row && i.Scope==scope && i.Acknowledged);
        retainedRawCleanupIdentities.RemoveAll(i=>i.Table==table && i.Partition==partition && i.Row==row && i.Scope==scope);
        retainedRawCleanupIdentities.Add(new(table,partition,row,scope,acknowledged));
    }
    internal static void ForgetRawCleanup(string table, string partition, string row, string scope)
        => retainedRawCleanupIdentities.RemoveAll(i=>i.Table==table && i.Partition==partition && i.Row==row && i.Scope==scope);
    private static void RememberSyntheticCleanup(Guid owner, long? invoice, Guid? customer, Guid? operation, string scope, bool acknowledged)
    {
        acknowledged |= retainedCleanupIdentities.Any(i=>i.Owner==owner && i.Invoice==invoice && i.Customer==customer && i.Operation==operation && i.Scope==scope && i.Acknowledged);
        retainedCleanupIdentities.RemoveAll(i=>i.Owner==owner && i.Invoice==invoice && i.Customer==customer && i.Operation==operation && i.Scope==scope);
        retainedCleanupIdentities.Add(new(owner,invoice,customer,operation,scope,acknowledged));
    }
    private static void ForgetSyntheticCleanup(Guid owner, long? invoice, Guid? customer, Guid? operation, string scope)
        => retainedCleanupIdentities.RemoveAll(i=>i.Owner==owner && i.Invoice==invoice && i.Customer==customer && i.Operation==operation && i.Scope==scope);

    internal static TestReleaseIdentity ReadTestRelease(JsonElement health)
    {
        if (health.ValueKind != JsonValueKind.Object || health.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1))
            throw new InvalidOperationException("Ambiguous TEST release health response.");
        string commit = Text("commit"), publisher = Text("releasePublisher"), run = Text("releaseRun"), attempt = Text("releaseAttempt");
        string[] critical = ["status", "commit", "releasePublisher", "releaseRun", "releaseAttempt", "billeeWireVersion", "privatePersistenceVersion", "mcpOAuthChallengeVersion", "invoiceIdAdmissionContract"];
        if (health.EnumerateObject().Any(property => critical.Any(name => property.Name != name &&
            String.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("Unknown release health property spelling.");
        if (Text("status") != "ready" || !Sha(commit) || !Sha(publisher) || !PositiveWireInteger(run) || !PositiveWireInteger(attempt) || attempt.Length > 4 ||
            !Wire("billeeWireVersion", 2) || !Wire("privatePersistenceVersion", 1) || !Wire("mcpOAuthChallengeVersion", 1))
            throw new InvalidOperationException("Unknown exact TEST release provenance.");
        bool restored = health.TryGetProperty("invoiceIdAdmissionContract", out JsonElement marker);
        if (restored && (marker.ValueKind != JsonValueKind.String || marker.GetString() != "2"))
            throw new InvalidOperationException("Unknown immutable invoice admission contract.");
        return new(commit, publisher, run, attempt, restored);

        string Text(string name) => health.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new InvalidOperationException("Missing exact TEST release provenance.");
        bool Wire(string name, int expected) => health.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int actual) && actual == expected;
        static bool Sha(string value) => value.Length == 40 && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
        static bool PositiveWireInteger(string value) => value.Length is > 0 and <= 16 && value[0] is >= '1' and <= '9' && value.All(Char.IsAsciiDigit);
    }

    private static async Task<JsonDocument?> ReadReleaseHealthAsync()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        using HttpResponseMessage response = await http.GetAsync("/health", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
            return null;
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException("Unknown TEST release response content type.");
        using Stream stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        byte[] bytes = new byte[4097];
        int used = 0;
        while (used < bytes.Length)
        {
            int length = await stream.ReadAsync(bytes.AsMemory(used), deadline.Token);
            if (length == 0) break;
            used += length;
        }
        if (used == bytes.Length)
            throw new InvalidOperationException("Oversized TEST release response.");
        return JsonDocument.Parse(bytes.AsMemory(0, used), new JsonDocumentOptions { MaxDepth = 16 });
    }

    private static void RequireExpectedOrdinaryPublication(TestReleaseIdentity release)
    {
        // Existing active workflow supplies public GitHub run/attempt even
        // before the new protected publisher projects the independent pin.
        // Historical rollback and recovery drills have distinct provenance.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            recoveryDrill != RecoveryDrillPhase.Inline || rollbackOnly)
            return;
        Assert.IsTrue(release.Run == Required("GITHUB_RUN_ID") && release.Attempt == Required("GITHUB_RUN_ATTEMPT"),
            "The active TEST release does not belong to this publication attempt.");
        string? contract = Environment.GetEnvironmentVariable("TEST_EXPECTED_STORAGE_CONTRACT");
        // Old active prerequisite workflow has no new expected-contract input;
        // it may exercise only the historical unmarked release. A future ABI2
        // controller must independently prove the exact native retained package
        // and explicitly supply its verified contract to this pinned suite.
        Assert.IsTrue((contract is null or "1") && !release.Restored || contract == "2" && release.Restored,
            "The exact TEST writer does not match its independently admitted storage contract.");
        string? publisher = Environment.GetEnvironmentVariable("TEST_EXPECTED_RELEASE_PUBLISHER");
        if (publisher is not null)
            Assert.IsTrue(release.Publisher == publisher, "The active TEST release does not match the independently pinned publisher.");
    }

    internal static async Task RequireRetainedTestReleaseAsync()
    {
        if (releaseDriftHeld) throw new TestReleaseDriftException();
        try
        {
            if (verifiedTestRelease is null) throw new TestReleaseDriftException();
            using JsonDocument? health = await ReadReleaseHealthAsync();
            if (releaseDriftHeld || health is null || ReadTestRelease(health.RootElement) != verifiedTestRelease)
                throw new TestReleaseDriftException();
        }
        catch (Exception)
        {
            // Latch once: a later identical tuple does not retroactively prove
            // nothing happened while the originally authorized release was absent.
            releaseDriftHeld = true;
            throw new TestReleaseDriftException();
        }
    }

    // Verify before starting any destructive cleanup and again before each
    // exact fixture. A changed release stops remaining work instead of assuming
    // the previously observed writer contract still applies. Existing per-row
    // ownership/ETag fences remain independently mandatory.
    internal static async Task GuardedFixtureCleanupAsync<T>(IReadOnlyList<T> pending,
        Func<Task> verify, Func<T, Task> remove, Action<T> completed, ICollection<Exception> failures)
    {
        await verify();
        foreach (T fixture in pending)
        {
            await verify();
            try { await remove(fixture); completed(fixture); }
            catch (Exception error) when (error is not TestReleaseDriftException) { failures.Add(error); }
        }
        await verify();
    }

    // Callers provide only run-created, exact known coordinates. Register after
    // the last release guard and before sending the create; acknowledgement is
    // a separate event. A lost result leaves an unconfirmed identity, never an
    // authorization to clean any row that happens to exist at that identity.
    internal static async Task AdmitSyntheticCreateAsync(Func<Task> verify, Action attempted,
        Func<Task> create, Action acknowledged)
    {
        await verify();
        attempted();
        await create();
        acknowledged();
    }

    internal static void DischargeAbsentSyntheticAttempt(bool terminalTransport,Action discharge)
    {
        // An absent read cannot establish the outcome of a write whose
        // acknowledgement was lost (the provider may still commit it).
        if (!terminalTransport)
            throw new InvalidOperationException("The exact synthetic mutation has no terminal acknowledgement; retain private custody.");
        discharge();
    }

    private static bool HasPendingFixtureCustody() => invoices.Count != 0 || retainedCleanupIdentities.Count != 0 || retainedRawCleanupIdentities.Count != 0;

    private static async Task PreserveFixtureCustodyAsync()
    {
        if (releaseDriftReceiptAttempted || !HasPendingFixtureCustody()) return;
        releaseDriftReceiptAttempted = true;
        string status = releaseDriftHeld ? "release_drift_retained" : "fixture_cleanup_unconfirmed";
        // Exactly known synthetic identities, with unconfirmed attempts
        // separately labelled. The configured reference biller can be stable;
        // never publish any owner or invoice ID in the public CI artifact.
        SyntheticCleanupIdentity[] identities = [.. invoices.Select(i=>new SyntheticCleanupIdentity(i.Biller,i.ID,null,null,"owned-invoice",true)).Concat(retainedCleanupIdentities).Distinct()];
        SyntheticRawCleanupIdentity[] rawIdentities = [.. retainedRawCleanupIdentities.Distinct()];
        if (identities.Length == 0 && rawIdentities.Length == 0) return;
        Guid correlation = Guid.NewGuid();
        bool privateCustodyVerified = false;
        try
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                Environment.GetEnvironmentVariable("AZURE_ENV_NAME") != "test" || Required("TEST_ENVIRONMENT") != "test" ||
                Required("AZURE_RESOURCE_GROUP") != "rg-niobium-invoicing-test" || Required("TEST_STORAGE_ACCOUNT") != "niobiuminvoicingstdtest")
                throw new InvalidOperationException("Missing exact private TEST drift custody target.");
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(new { schema=1, environment="test", status,
                correlation, run=Required("GITHUB_RUN_ID"), attempt=Required("GITHUB_RUN_ATTEMPT"), expectedRelease=verifiedTestRelease, syntheticIdentities=identities, syntheticRawIdentities=rawIdentities });
            if (data.Length > 65536) throw new InvalidOperationException("Synthetic drift custody evidence exceeds its admitted size.");
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(45));
            // Existing TEST private dedicated recovery Blob; preservation-only
            // create/readback, never delete on failure and never touch invoice rows.
            RetainedInvoiceBlob saved = await RetainedInvoiceBlob.Store(RecoveryBlobStorage(), data, DateTimeOffset.UtcNow,
                correlation, preservationOnly:true, cancellationToken:deadline.Token);
            saved.TransferOwnership();
            privateCustodyVerified = true;
        }
        catch (Exception)
        {
            throw new InvalidOperationException("Private synthetic drift custody could not be verified.");
        }
        finally
        {
            string root = Required("GITHUB_WORKSPACE");
            string folder = Path.Combine(root,"artifacts",rollbackOnly ? "rollback-test" : "deployed");
            Directory.CreateDirectory(folder);
            using FileStream receipt = new(Path.Combine(folder,"test-release-drift-retained.json"), FileMode.CreateNew, FileAccess.Write);
            byte[] publicReceipt = PublicDriftReceipt(correlation, identities.Length+rawIdentities.Length,
                identities.Count(i=>i.Acknowledged)+rawIdentities.Count(i=>i.Acknowledged), privateCustodyVerified, releaseDriftHeld);
            await receipt.WriteAsync(publicReceipt);
        }
    }

    internal static byte[] PublicDriftReceipt(Guid correlation, int count, int acknowledged, bool privateCustodyVerified, bool releaseDrift = true)
        => JsonSerializer.SerializeToUtf8Bytes(new { schema=1, environment="test", status=releaseDrift ? "release_drift_retained" : "fixture_cleanup_unconfirmed", correlation,
            count, acknowledged, privateCustodyVerified });

    private static async Task RequireNoAdmissionClaim(long id)
    {
        if (!restoredAdmission)
            return;
        var claim = await tables.GetTableClient(AdmissionTable).GetEntityIfExistsAsync<TableEntity>(
            AdmissionPartition, Invoice.BuildRowKey(id));
        Assert.IsFalse(claim.HasValue, "Generated TEST invoice already has an admission reservation.");
    }

    private static async Task<TableEntity> VerifyFreshAdmission(Guid owner, Guid group, long id, string operation)
    {
        TableEntity? claim = await ReadOwnedAdmissionClaim(owner, group, id, operation);
        Assert.IsNotNull(claim, "Fresh restored invoice must have its durable admission reservation.");
        Assert.IsTrue(IsAdmissionFingerprint(claim.GetString("InitialFingerprint")));
        return claim;
    }

    private static async Task VerifyCrossOwnerCollision(Guid foreignOwner, long id, Guid owner, Guid group, Guid recipient, string token)
    {
        Assert.AreNotEqual(foreignOwner, owner);
        string ownerKey = Invoice.BuildPartitionKey(owner), foreignKey = Invoice.BuildPartitionKey(foreignOwner), invoiceKey = Invoice.BuildRowKey(id);
        DateTimeOffset created = Invoice.ParseID(id);
        TableClient parents = tables.GetTableClient(nameof(Invoice));
        TableClient revisions = tables.GetTableClient(Niobium.Invoicing.Testing.InvoiceHistoryFixture.RevisionsTable);
        TableClient parts = tables.GetTableClient(Niobium.Invoicing.Testing.InvoiceHistoryFixture.PartsTable);
        TableClient scoped = tables.GetTableClient(nameof(BillerInvoiceItem));
        TableClient original = tables.GetTableClient(nameof(InvoiceItem));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(75));
        TableEntity foreign = (await parents.GetEntityAsync<TableEntity>(foreignKey, invoiceKey, cancellationToken: deadline.Token)).Value;
        Assert.IsTrue(ValidETag(foreign));
        await RequireUnsharedFixtureParent(foreignOwner, id, foreign.ETag);
        string losingHistory = TableClient.CreateQueryFilter($"PartitionKey eq {ownerKey} and InvoiceCreated eq {created}");
        string owningHistory = TableClient.CreateQueryFilter($"PartitionKey eq {foreignKey} and InvoiceCreated eq {created}");
        string losingScoped = BillerInvoiceItem.BuildPartitionKey(owner, id), owningScoped = BillerInvoiceItem.BuildPartitionKey(foreignOwner,id);
        string originalFilter = TableClient.CreateQueryFilter($"PartitionKey eq {invoiceKey}");
        var checks = new (TableClient Table, string Filter, string Partition)[] {
            (revisions,losingHistory,ownerKey),(parts,losingHistory,ownerKey),
            (revisions,owningHistory,foreignKey),(parts,owningHistory,foreignKey),
            (original,originalFilter,invoiceKey),
            (scoped,TableClient.CreateQueryFilter($"PartitionKey eq {losingScoped}"),losingScoped),
            (scoped,TableClient.CreateQueryFilter($"PartitionKey eq {owningScoped}"),owningScoped)
        };
        List<string[]> before = [];
        foreach (var check in checks) before.Add(await Versions(check));
        Assert.IsTrue(before[0].Length == 0 && before[1].Length == 0 && before[4].Length == 0 && before[5].Length == 0,
            "The exact synthetic losing/history/original partitions must be empty initially.");
        var claims = tables.GetTableClient(AdmissionTable);
        var claimBefore = await claims.GetEntityIfExistsAsync<TableEntity>(AdmissionPartition, invoiceKey, cancellationToken: deadline.Token);

        IssueInvoiceRequest candidate = Request(id);
        candidate.BillerID = owner;
        candidate.Tenant = group;
        candidate.BilleeID = recipient;
        candidate.NotifyBillee = false;
        using HttpResponseMessage denied = await Post(candidate, token);
        Assert.AreEqual(System.Net.HttpStatusCode.Conflict, denied.StatusCode);
        Assert.IsFalse((await parents.GetEntityIfExistsAsync<TableEntity>(ownerKey, invoiceKey, cancellationToken: deadline.Token)).HasValue);
        await RequireUnsharedFixtureParent(foreignOwner, id, foreign.ETag);
        Assert.IsTrue(foreign.ETag == (await parents.GetEntityAsync<TableEntity>(foreignKey, invoiceKey, cancellationToken: deadline.Token)).Value.ETag,
            "The owning synthetic invoice changed during a rejected collision.");
        for (int index = 0; index < checks.Length; index++)
        {
            string[] after = await Versions(checks[index]);
            Assert.IsTrue(before[index].SequenceEqual(after, StringComparer.Ordinal),
                "The exact synthetic invoice history or item partition changed during a rejected collision.");
        }
        var claimAfter = await claims.GetEntityIfExistsAsync<TableEntity>(AdmissionPartition, invoiceKey, cancellationToken: deadline.Token);
        Assert.IsTrue(claimBefore.HasValue == claimAfter.HasValue && (!claimBefore.HasValue || claimBefore.Value!.ETag == claimAfter.Value!.ETag),
            "The rejected collision changed the exact synthetic admission receipt.");

        async Task<string[]> Versions((TableClient Table, string Filter, string Partition) check)
        {
            List<string> observed = [];
            await foreach (TableEntity row in check.Table.QueryAsync<TableEntity>(check.Filter, maxPerPage: 64,
                select: ["PartitionKey","RowKey"], cancellationToken: deadline.Token))
            {
                Assert.IsTrue(row.PartitionKey == check.Partition && ValidETag(row));
                Assert.IsTrue(observed.Count < 256, "Unexpected synthetic history or item volume.");
                observed.Add(row.RowKey + ":" + row.ETag);
            }
            return observed.Order(StringComparer.Ordinal).ToArray();
        }
    }

    private static bool IsAdmissionFingerprint(string? fingerprint) =>
        fingerprint is { Length: 67 } && fingerprint.StartsWith("v1:", StringComparison.Ordinal)
        && fingerprint[3..].All(ch => ch is >= '0' and <= '9' or >= 'A' and <= 'F');

    private static async Task<TableEntity?> ReadOwnedAdmissionClaim(Guid owner, Guid group, long id, string operation)
    {
        var result = await tables.GetTableClient(AdmissionTable).GetEntityIfExistsAsync<TableEntity>(
            AdmissionPartition, Invoice.BuildRowKey(id));
        if (!result.HasValue)
            return null;
        TableEntity claim = result.Value ?? throw new InvalidOperationException("Missing exact TEST admission receipt.");
        string? fingerprint = claim.GetString("InitialFingerprint");
        Assert.IsTrue(owner != Guid.Empty && group != Guid.Empty &&
            claim.PartitionKey == AdmissionPartition && claim.RowKey == Invoice.BuildRowKey(id) &&
            claim.GetString("Schema") == AdmissionSchema && claim.GetGuid("Owner") == owner &&
            claim.GetGuid("Group") == group && claim.GetString("McpOperation") == operation &&
            (fingerprint == "historical" || IsAdmissionFingerprint(fingerprint)) && ValidETag(claim),
            "Refusing to use an unrecognized TEST-owned reservation.");
        return claim;
    }

    private static async Task VerifyRetainedAdmissionClaim(TableEntity captured, Guid owner, Guid group, long id)
    {
        // Acknowledge only this isolated TEST run's exact cleanup. Deliberately
        // retain the permanent synthetic reservation; the application never
        // releases claims, including when a delayed command could still exist.
        Assert.AreEqual("test", Required("TEST_ENVIRONMENT"));
        await RequireUnsharedFixtureParent(owner, id, observedVersion: null);
        await AssertEmptyItemPartition(nameof(InvoiceItem), InvoiceItem.BuildPartitionKey(id));
        await AssertEmptyItemPartition(nameof(BillerInvoiceItem), BillerInvoiceItem.BuildPartitionKey(owner, id));
        TableEntity? reread = await ReadOwnedAdmissionClaim(owner, group, id, captured.GetString("McpOperation")!);
        Assert.IsNotNull(reread);
        Assert.AreEqual(captured.ETag, reread.ETag);
        Assert.AreEqual(captured.GetString("InitialFingerprint"), reread.GetString("InitialFingerprint"));
    }
}
