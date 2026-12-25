using System.Globalization;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;

const string repository = "niobium-nz/Niobium.Invoicing";
const string account = "niobiuminvoicingstdtest";
const string group = "rg-niobium-invoicing-test";
const string table = "TestRecoveryAdmission";

try
{
    if (args is ["--self-test", var endpoint])
    {
        // Published Azurite development key. No actual credential or account is accepted.
        Uri uri = new(endpoint);
        Require(uri.IsLoopback && uri.Scheme == "http" && String.IsNullOrEmpty(uri.Query) &&
            String.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath == "/devstoreaccount1", "Only the isolated Azurite table endpoint is accepted.");
        const string emulatorKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";
        TableClient synthetic = new(uri, "InvRecoveryAdmission" + Guid.NewGuid().ToString("N"),
            new TableSharedKeyCredential("devstoreaccount1", emulatorKey));
        await Verify(synthetic);
        Console.WriteLine("Synthetic recovery admission: read/claim/duplicate/conflict/stale-version/seal/immutable proof/malformed/release checks passed.");
        return 0;
    }
    Require(args.Length == 1 && (args[0] is "read" or "claim" or "seal" or "read-receipt" or "release") ||
        args.Length == 2 && args[0] == "completed", "Select a reviewed workflow operation.");
    Require(Env("GITHUB_ACTIONS") == "true" && Env("GITHUB_REPOSITORY") == repository &&
        Env("GITHUB_REF") == "refs/heads/main" && Env("AZURE_ENV_NAME") == "test" &&
        Env("TEST_ENVIRONMENT") == "test" && Env("AZURE_RESOURCE_GROUP") == group &&
        Env("TEST_STORAGE_ACCOUNT") == account && !String.IsNullOrEmpty(Env("TEST_STORAGE_KEY")),
        "Only the exact reviewed hosted TEST admission state is allowed.");
    TableClient client = new(new Uri($"https://{account}.table.core.windows.net"), table,
        new TableSharedKeyCredential(account, Env("TEST_STORAGE_KEY")!));
    RecoveryAdmission store = new(client);
    if (args[0] == "completed")
    {
        Console.WriteLine(await store.Completed(args[1]) ? "complete" : "incomplete");
    }
    else if (args[0] == "read")
    {
        Admission? active = await store.Read();
        string? original = active?.Original;
        string output = Env("GITHUB_OUTPUT") ?? throw new AdmissionException("The reviewed workflow output is required.");
        await File.AppendAllTextAsync(output, $"original={original}\nsealed={(active?.Receipt is not null ? "true" : "false")}\n");
        Console.WriteLine(original is null ? "No active synthetic recovery admission." : "An earlier synthetic recovery admission is still active.");
    }
    else if (args[0] == "read-receipt")
    {
        string original = Env("RECOVERY_ADMISSION_ORIGINAL") ?? "";
        Admission? active = await store.Read();
        if (active is null || active.Original != original || active.Receipt is not CaptureReceipt receipt)
            throw new AdmissionException("No exact sealed original capture receipt is available.");
        string output = Env("GITHUB_OUTPUT") ?? throw new AdmissionException("The reviewed workflow output is required.");
        await File.AppendAllTextAsync(output, $"run={original}\ncommit={receipt.Commit}\ndigest={receipt.Digest}\ninvoice={receipt.Invoice.ToString(CultureInfo.InvariantCulture)}\n");
        Console.WriteLine("Exact sealed original synthetic capture receipt authenticated.");
    }
    else if (args[0] == "seal")
    {
        string original = Env("RECOVERY_ADMISSION_ORIGINAL") ?? "";
        Require(original == $"{Env("GITHUB_RUN_ID")}-{Env("GITHUB_RUN_ATTEMPT")}", "Only the original hosted capture may seal its receipt.");
        Require(long.TryParse(Env("RECOVERY_CAPTURE_INVOICE"), NumberStyles.None, CultureInfo.InvariantCulture, out long invoice),
            "The exact captured synthetic invoice identifier is required.");
        await store.Seal(original, new(Env("RECOVERY_CAPTURE_COMMIT") ?? "", Env("RECOVERY_CAPTURE_DIGEST") ?? "", invoice,
            Env("RECOVERY_CAPTURE_CUTOFF") ?? ""));
        Console.WriteLine("Exact synthetic capture receipt durably sealed.");
    }
    else
    {
        string original = Env("RECOVERY_ADMISSION_ORIGINAL") ?? "";
        if (args[0] == "claim")
            await store.Claim(original);
        else
            await store.Release(original);
        Console.WriteLine(args[0] == "claim" ? "Exact synthetic recovery admission is held." : "Exact completed synthetic recovery admission is cleared.");
    }
    return 0;
}
catch (AdmissionException error)
{
    // These are fixed labels from this reviewed helper, not provider responses.
    Console.Error.WriteLine(error.Message);
    return 1;
}
catch (Exception)
{
    // Never emit cloud credentials, table payload, raw request/response or unexpected exception.
    Console.Error.WriteLine("Recovery admission could not be verified. No new capture is permitted; retry the exact workflow.");
    return 1;
}

static string? Env(string key) => Environment.GetEnvironmentVariable(key);
static void Require(bool condition, string reason)
{
    if (!condition)
        throw new AdmissionException(reason);
}
static async Task Verify(TableClient client)
{
    RecoveryAdmission store = new(client);
    bool created = false;
    try
    {
        Require(await store.Read() is null, "missing table is empty");
        await store.Claim("234-1");
        created = true;
        await store.Claim("234-1");
        Require((await store.Read())?.Original == "234-1", "same-run retry");
        await Refused(() => store.Claim("345-2"));
        await Refused(() => store.Release("345-2"));
        Require((await store.Read())?.Original == "234-1", "conflicting claims/releases preserve original");
        TableEntity current = (await client.GetEntityAsync<TableEntity>("rehearsal", "active")).Value;
        ETag old = current.ETag;
        current["Probe"] = "synthetic-version-change";
        await client.UpdateEntityAsync(current, old, TableUpdateMode.Replace);
        try
        {
            await client.DeleteEntityAsync("rehearsal", "active", old);
            throw new AdmissionException("stale version deleted the active receipt");
        }
        catch (RequestFailedException e) when (e.Status == 412) { }
        Require((await store.Read())?.Original == "234-1", "stale version preserves original");
        CaptureReceipt seal = new(new string('a', 40), new string('A', 64), 42, "2020-01-01T00:00:00+00:00");
        Require((await store.Read())?.Receipt is null, "legacy active admission has no sealed capture");
        await Refused(() => store.Seal("345-2", seal));
        await Refused(() => store.Seal("234-1", seal with { Digest = "bad" }));
        await store.Seal("234-1", seal);
        await store.Seal("234-1", seal);
        Require((await store.Read())?.Receipt == seal, "same-run sealed capture readback");
        await Refused(() => store.Seal("234-1", seal with { Invoice = 43 }));
        Require((await store.Read())?.Receipt == seal, "different captured proof cannot overwrite original");
        // A mismatched or partially modified durable copy is never accepted.
        TableEntity originalAttempt = (await client.GetEntityAsync<TableEntity>("rehearsal", "attempt-234-1")).Value;
        TableEntity divergent = new("rehearsal", "attempt-234-1") {
            ["Schema"] = 1, ["Original"] = "234-1", ["State"] = "active",
            ["CaptureCommit"] = seal.Commit, ["HandoffDigest"] = seal.Digest,
            ["CaptureInvoice"] = 43L, ["CaptureCutoffUtc"] = seal.CutoffUtc
        };
        await client.UpdateEntityAsync(divergent, originalAttempt.ETag, TableUpdateMode.Replace);
        await Refused(async () => { _ = await store.Read(); });
        await Refused(() => store.Release("234-1"));
        originalAttempt.ETag = (await client.GetEntityAsync<TableEntity>("rehearsal", "attempt-234-1")).Value.ETag;
        await client.UpdateEntityAsync(originalAttempt, originalAttempt.ETag, TableUpdateMode.Replace);
        await store.Release("234-1");
        await store.Release("234-1");
        await Refused(() => store.Seal("234-1", seal));
        Require(await store.Read() is null && await store.Completed("234-1"), "exact release is idempotent and terminal proof persists");
        await Refused(() => store.Claim("234-1"));
        await store.Claim("345-2");
        await store.Release("234-1");
        await Refused(() => store.Seal("234-1", seal));
        Require((await store.Read())?.Original == "345-2", "old completed release cannot delete newer owner");
        await store.Release("345-2");
        await client.AddEntityAsync(new TableEntity("rehearsal", "active") { ["Schema"] = 0, ["Original"] = "invalid" });
        await Refused(async () => { _ = await store.Read(); });
        await Refused(() => store.Claim("456-1"));
        await Refused(() => store.Release("456-1"));
    }
    finally
    {
        // This is only the randomly named table on the exact loopback emulator.
        if (created)
            await client.DeleteAsync();
    }

    static async Task Refused(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new AdmissionException("unverified admission was accepted");
    }
}

internal sealed class AdmissionException(string message) : InvalidOperationException(message);

internal sealed partial record CaptureReceipt(string Commit, string Digest, long Invoice, string CutoffUtc)
{
    [GeneratedRegex(@"\A[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourceSha();
    [GeneratedRegex(@"\A[0-9A-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HandoffDigest();
    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?\+00:00\z", RegexOptions.CultureInvariant)]
    private static partial Regex UtcShape();

    public void Validate()
    {
        if (!SourceSha().IsMatch(Commit) || !HandoffDigest().IsMatch(Digest) || Invoice <= 0 ||
            !UtcShape().IsMatch(CutoffUtc) ||
            !DateTimeOffset.TryParse(CutoffUtc, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset cutoff) ||
            cutoff.Offset != TimeSpan.Zero || cutoff > DateTimeOffset.UtcNow)
            throw new AdmissionException("Invalid exact synthetic capture receipt.");
    }
}

internal sealed record Admission(string Original, string State, ETag ETag, CaptureReceipt? Receipt);
internal sealed partial class RecoveryAdmission(TableClient table)
{
    private const string Partition = "rehearsal";
    private const string Key = "active";
    private static string AttemptKey(string original) => "attempt-" + original;

    [GeneratedRegex(@"\A[1-9][0-9]{0,15}-[1-9][0-9]{0,5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RunId();
    private static void Check(string original)
    {
        if (!RunId().IsMatch(original))
            throw new AdmissionException("Exact original synthetic run/attempt required.");
    }

    public async Task<Admission?> Read()
    {
        Admission? current = await ReadEntity(Key);
        if (current is null)
            return null;
        Admission? attempt = await ReadEntity(AttemptKey(current.Original));
        if (current.State != "active" || attempt is not { State: "active" } || attempt.Original != current.Original || attempt.Receipt != current.Receipt)
            throw new AdmissionException("Incomplete or inconsistent durable recovery admission.");
        return current;
    }

    public async Task<bool> Completed(string original)
    {
        Check(original);
        Admission? receipt = await ReadEntity(AttemptKey(original));
        if (receipt is not null && receipt.Original != original)
            throw new AdmissionException("Unexpected synthetic recovery attempt identity.");
        return receipt?.State == "complete";
    }

    private async Task<Admission?> ReadEntity(string row)
    {
        NullableResponse<TableEntity> result;
        try
        {
            result = await table.GetEntityIfExistsAsync<TableEntity>(Partition, row);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            // Exact dedicated table or row not created yet. No other failure is absence.
            return null;
        }
        if (!result.HasValue)
            return null;
        TableEntity value = result.Value ?? throw new AdmissionException("Missing durable recovery row after a successful read.");
        string? original = value.GetString("Original");
        string? state = value.GetString("State");
        if (value.GetInt32("Schema") != 1 || original is null || state is not ("active" or "complete") ||
            value.PartitionKey != Partition || value.RowKey != row ||
            String.IsNullOrEmpty(value.ETag.ToString()) || value.ETag == ETag.All)
            throw new AdmissionException("Malformed or unversioned durable recovery admission.");
        Check(original);
        string[] receiptFields = ["CaptureCommit", "HandoffDigest", "CaptureInvoice", "CaptureCutoffUtc"];
        int present = receiptFields.Count(value.ContainsKey);
        CaptureReceipt? receipt = null;
        if (present != 0)
        {
            if (present != receiptFields.Length || state != "active")
                throw new AdmissionException("Incomplete or unexpected sealed recovery receipt.");
            receipt = new(value.GetString("CaptureCommit") ?? "", value.GetString("HandoffDigest") ?? "",
                value.GetInt64("CaptureInvoice") ?? 0, value.GetString("CaptureCutoffUtc") ?? "");
            receipt.Validate();
        }
        return new(original, state, value.ETag, receipt);
    }

    private static TableEntity Entity(string row, string original, string state, CaptureReceipt? receipt = null)
    {
        TableEntity entity = new(Partition, row)
        {
            ["Schema"] = 1,
            ["Original"] = original,
            ["State"] = state,
        };
        if (receipt is not null)
        {
            entity["CaptureCommit"] = receipt.Commit;
            entity["HandoffDigest"] = receipt.Digest;
            entity["CaptureInvoice"] = receipt.Invoice;
            entity["CaptureCutoffUtc"] = receipt.CutoffUtc;
        }
        return entity;
    }

    public async Task Seal(string original, CaptureReceipt receipt)
    {
        Check(original);
        receipt.Validate();
        Admission? current = await Read();
        Admission? attempt = await ReadEntity(AttemptKey(original));
        if (current is null || current.Original != original || attempt is not { State: "active" } || attempt.Original != original ||
            current.Receipt != attempt.Receipt)
            throw new AdmissionException("Only the exact active original may seal its captured receipt.");
        if (current.Receipt is not null)
        {
            if (current.Receipt != receipt)
                throw new AdmissionException("The exact captured receipt is immutable.");
            return;
        }
        // One conditional transaction persists the proof beside both original
        // admission records. No overwrite of different proof or newer owner.
        try
        {
            await table.SubmitTransactionAsync([
                new(TableTransactionActionType.UpdateReplace, Entity(Key, original, "active", receipt), current.ETag),
                new(TableTransactionActionType.UpdateReplace, Entity(AttemptKey(original), original, "active", receipt), attempt.ETag)
            ]);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            // Accept only the exact read-back after a lost acknowledgement.
        }
        Admission? observed = await Read();
        if (observed is null || observed.Original != original || observed.Receipt != receipt)
            throw new AdmissionException("Exact immutable synthetic capture receipt was not durably established.");
    }

    public async Task Claim(string original)
    {
        Check(original);
        Admission? current = await Read();
        if (current is not null)
        {
            if (current.Original != original)
                throw new AdmissionException("Prior original recovery admission remains active.");
            return;
        }
        // A terminal attempt cannot be admitted again. Both create-only rows
        // are committed in one partition transaction, including concurrent callers.
        if (await ReadEntity(AttemptKey(original)) is not null)
            throw new AdmissionException("This exact original synthetic capture was already admitted or cleaned.");
        await table.CreateIfNotExistsAsync();
        try
        {
            await table.SubmitTransactionAsync([
                new(TableTransactionActionType.Add, Entity(Key, original, "active")),
                new(TableTransactionActionType.Add, Entity(AttemptKey(original), original, "active"))
            ]);
        }
        catch (RequestFailedException e) when (e.Status == 409)
        {
            // Another write may have completed. Accept only the exact same owner.
        }
        if ((await Read())?.Original != original)
            throw new AdmissionException("Exact durable synthetic recovery admission was not established.");
    }

    public async Task Release(string original)
    {
        Check(original);
        // Completion and release are committed as one conditional, same-partition transaction.
        // A lost acknowledgement cannot make the original disappear without a durable receipt.
        Admission? attempt = await ReadEntity(AttemptKey(original));
        if (attempt is { State: "complete" } && attempt.Original == original)
        {
            if ((await Read())?.Original == original)
                throw new AdmissionException("A completed attempt unexpectedly remains active.");
            return;
        }
        Admission? current = await Read();
        if (current is null || current.Original != original || attempt is not { State: "active" } || attempt.Original != original)
            throw new AdmissionException("Only the exact original durable admission may be completed.");
        try
        {
            await table.SubmitTransactionAsync([
                new(TableTransactionActionType.UpdateReplace, Entity(AttemptKey(original), original, "complete"), attempt.ETag),
                new(TableTransactionActionType.Delete, new TableEntity(Partition, Key), current.ETag)
            ]);
        }
        catch (RequestFailedException e) when (e.Status is 404 or 409 or 412)
        {
            if (!await Completed(original))
                throw;
        }
        Admission? observed = await Read();
        if (!await Completed(original) || observed?.Original == original)
            throw new AdmissionException("Exact synthetic recovery completion was not durably established.");
    }
}
