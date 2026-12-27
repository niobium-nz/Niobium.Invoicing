using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Sas;

namespace Niobium.Invoicing.Deployment.Tests;

public sealed partial class DeployedInvoiceTests
{
    private const string ItemIsolationFixture = "ItemIsolationFixture";

    [TestMethod]
    [DataRow("missing", 401)]
    [DataRow("invalid", 401)]
    [DataRow("other-biller", 403)]
    [DataRow("no-partition", 403)]
    [DataRow("missing-invoice", 403)]
    public async Task Deployed_item_resource_token_rejects_unauthorized_or_unbounded_access(string mode, int status)
    {
        long id = await SeedInvoice();
        string? partition = mode == "no-partition" ? null : mode == "missing-invoice"
            ? "missing-" + Guid.NewGuid().ToString("N") : InvoiceItem.BuildPartitionKey(id);
        string? token = mode == "missing" ? null : mode == "invalid" ? "invalid-test-token"
            : Token(mode == "other-biller" ? Guid.NewGuid() : biller, tenant);
        using HttpResponseMessage response = await ItemResourceToken(partition, token);
        Assert.AreEqual(status, (int)response.StatusCode);
    }

    [TestMethod]
    public async Task Deployed_item_SAS_reads_only_the_owned_partition_and_rejects_writes()
    {
        long id = await SeedInvoice();
        long otherID = await SeedInvoice();
        foreach (long invoiceID in new[] { id, otherID })
        {
            using HttpResponseMessage issued = await Post(Request(invoiceID), Token(biller, tenant));
            Assert.AreEqual(HttpStatusCode.OK, issued.StatusCode);
        }
        string partition = InvoiceItem.BuildPartitionKey(id);
        string otherPartition = InvoiceItem.BuildPartitionKey(otherID);
        string row = InvoiceItem.BuildRowKey(1);
        TableClient privileged = tables.GetTableClient(nameof(InvoiceItem));
        TableEntity before = (await privileged.GetEntityAsync<TableEntity>(partition, row)).Value;
        TableEntity otherBefore = (await privileged.GetEntityAsync<TableEntity>(otherPartition, row)).Value;

        using HttpResponseMessage response = await ItemResourceToken(partition, Token(biller, tenant));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StorageSignature signature = await ReadStorageSignature(response);
        Assert.IsFalse(string.IsNullOrWhiteSpace(signature.Signature), "A signed resource credential is required.");
        Assert.AreEqual(nameof(InvoiceItem), signature.Control.Resource);
        Assert.AreEqual((int)DatabasePermissions.Query, signature.Control.Permission);
        Assert.AreEqual(partition, signature.Control.StartPartitionKey);
        Assert.AreEqual(partition, signature.Control.EndPartitionKey);
        Assert.IsTrue(signature.Expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        TableClientOptions options = new();
        options.Retry.MaxRetries = 0;
        TableClient scoped = new(new Uri(tables.Uri, nameof(InvoiceItem)), new AzureSasCredential(signature.Signature), options);
        (int readStatus, TableEntity? item) = await SasRead(scoped, partition, row);
        Assert.AreEqual(200, readStatus, "The signed credential must read its owned item from real test storage.");
        Assert.IsNotNull(item);
        Assert.AreEqual(itemSubject, item.GetString(nameof(InvoiceItem.Subject)));
        // Azure filters Table queries to the SAS range, so an out-of-range point read appears missing.
        (int otherStatus, TableEntity? otherItem) = await SasRead(scoped, otherPartition, row);
        Assert.AreEqual(404, otherStatus, "The credential must not expose another existing invoice partition.");
        Assert.IsNull(otherItem);
        Assert.AreEqual(otherBefore.ETag, (await privileged.GetEntityAsync<TableEntity>(otherPartition, row)).Value.ETag,
            "The denied item must still exist unchanged; missing fixture data is not proof of SAS isolation.");

        // Any unexpected successful insert is still this run's marked data and is removed by existing cleanup.
        TableEntity attempted = new(partition, "readonly-probe-" + Guid.NewGuid().ToString("N"))
        {
            [nameof(InvoiceItem.Subject)] = itemSubject
        };
        RememberRawCleanup(privileged.Name,partition,attempted.RowKey,"readonly-probe",false);
        Assert.AreEqual(403, await SasInsert(scoped, attempted), "A query-only item credential must reject writes.");
        Assert.IsFalse((await privileged.GetEntityIfExistsAsync<TableEntity>(partition,attempted.RowKey)).HasValue);
        ForgetRawCleanup(privileged.Name,partition,attempted.RowKey,"readonly-probe");
        Assert.AreEqual(before.ETag, (await privileged.GetEntityAsync<TableEntity>(partition, row)).Value.ETag);
    }

    [TestMethod]
    public async Task Deployed_proposed_item_partitions_isolate_matching_invoice_and_line_ids()
    {
        await VerifiedTestFunctionApp();
        long invoiceID = Invoice.ParseID(DateTimeOffset.UtcNow);
        string invoiceKey = Invoice.BuildRowKey(invoiceID);
        string[] partitions = [
            $"{Invoice.BuildPartitionKey(biller)}_{invoiceKey}",
            $"{Invoice.BuildPartitionKey(Guid.NewGuid())}_{invoiceKey}",
        ];
        string[] lines = new[] { Int64.MinValue, -1L, 1L, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Int64.MaxValue }
            .Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
        Guid fixture = Guid.NewGuid();
        string insertProbe = $"isolation-insert-{fixture:N}";
        TableClient privileged = tables.GetTableClient(nameof(InvoiceItem));
        List<(string Partition, string Row)> attemptedRows = [];
        HashSet<(string Partition,string Row)> terminalRows = [];
        try
        {
            foreach (string partition in partitions)
            {
                foreach (string line in lines)
                {
                    await RequireRetainedTestReleaseAsync();
                    Attempt(partition,line);
                    await privileged.AddEntityAsync(new TableEntity(partition, line) { [ItemIsolationFixture] = fixture });
                    terminalRows.Add((partition,line));
                    RememberRawCleanup(privileged.Name,partition,line,"item-grant-probe",true);
                }
            }

            await VerifyProposedItemGrant(privileged, partitions[0], partitions[1], lines, fixture, insertProbe,
                () => Attempt(partitions[0],insertProbe), status => TerminalProbe(partitions[0],status));
            await VerifyProposedItemGrant(privileged, partitions[1], partitions[0], lines, fixture, insertProbe,
                () => Attempt(partitions[1],insertProbe), status => TerminalProbe(partitions[1],status));
        }
        finally
        {
            int cleanupFailures = 0;
            foreach ((string partition, string row) in attemptedRows)
            {
                try
                {
                    NullableResponse<TableEntity> existing = await privileged.GetEntityIfExistsAsync<TableEntity>(partition, row);
                    if (existing.HasValue)
                    {
                        // Never discharge an uncertain attempt just because some
                        // unrelated row appeared at its exact coordinate.
                        if (existing.Value!.GetGuid(ItemIsolationFixture) != fixture)
                        {
                            cleanupFailures++;
                            continue;
                        }
                        ETag version = existing.Value.ETag;
                        if (version == ETag.All || String.IsNullOrWhiteSpace(version.ToString()))
                        {
                            cleanupFailures++;
                            continue;
                        }
                        RememberRawCleanup(privileged.Name,partition,row,"item-grant-probe",true);
                        await RequireRetainedTestReleaseAsync();
                        await privileged.DeleteEntityAsync(partition, row, version);
                        Assert.IsFalse((await privileged.GetEntityIfExistsAsync<TableEntity>(partition,row)).HasValue);
                        ForgetRawCleanup(privileged.Name,partition,row,"item-grant-probe");
                    }
                    else
                        DischargeAbsentSyntheticAttempt(terminalRows.Contains((partition,row)),
                            ()=>ForgetRawCleanup(privileged.Name,partition,row,"item-grant-probe"));
                }
                catch (Exception error) when (error is not TestReleaseDriftException) { cleanupFailures++; }
            }
            Assert.AreEqual(0, cleanupFailures, "The test must clean its marked invoice-item probe rows or retain uncertain custody.");
        }

        void Attempt(string partition,string row)
        {
            attemptedRows.Add((partition,row));
            RememberRawCleanup(privileged.Name,partition,row,"item-grant-probe",false);
        }
        void TerminalProbe(string partition,int status)
        {
            // Scoped client disables retries. Explicit 403 is a terminal
            // denial; acknowledged success likewise ends transport ambiguity.
            if (status==403 || status is >=200 and <300)
                terminalRows.Add((partition,insertProbe));
        }
    }

    private static async Task VerifyProposedItemGrant(TableClient privileged, string partition, string otherPartition,
        string[] lines, Guid fixture, string insertProbe, Action attemptedInsert, Action<int> completedInsert)
    {
        TableSasBuilder grant = new()
        {
            TableName = privileged.Name,
            PartitionKeyStart = partition,
            PartitionKeyEnd = partition,
            Protocol = TableSasProtocol.Https,
            ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        grant.SetPermissions(TableSasPermissions.Read);
        TableClientOptions options = new();
        options.Retry.MaxRetries = 0;
        TableClient scoped = new(privileged.GenerateSasUri(grant), options);

        string filter = TableClient.CreateQueryFilter($"PartitionKey eq {partition} or PartitionKey eq {otherPartition}");
        List<TableEntity> results = [];
        int pages = 0;
        try
        {
            await foreach (Page<TableEntity> page in scoped.QueryAsync<TableEntity>(filter, maxPerPage: 1,
                select: [nameof(TableEntity.PartitionKey), nameof(TableEntity.RowKey)]).AsPages())
            {
                pages++;
                results.AddRange(page.Values);
            }
        }
        catch (RequestFailedException error) { Assert.Fail($"The scoped item query returned storage status {error.Status}."); }
        catch (Exception) { Assert.Fail("The scoped item query failed before a storage status was available."); }
        Assert.IsTrue(pages >= lines.Length, "The exact-range grant must support continuation pages.");
        Assert.IsTrue(results.All(item => item.PartitionKey == partition), "The grant exposed another probe partition.");
        CollectionAssert.AreEquivalent(lines, results.Select(item => item.RowKey).ToArray());

        foreach (string line in lines)
        {
            (int status, TableEntity? item) = await SasRead(scoped, partition, line);
            Assert.AreEqual(200, status, "The grant must read every owned line key.");
            Assert.AreEqual(fixture, item?.GetGuid(ItemIsolationFixture));
            (int foreignStatus, _) = await SasRead(scoped, otherPartition, line);
            Assert.AreEqual(404, foreignStatus, "The grant must exclude the same line key in another partition.");
            TableEntity foreign = (await privileged.GetEntityAsync<TableEntity>(otherPartition, line)).Value;
            Assert.AreEqual(fixture, foreign.GetGuid(ItemIsolationFixture), "The excluded probe row must exist.");
        }

        TableEntity attempted = new(partition, insertProbe) { [ItemIsolationFixture] = fixture };
        attemptedInsert();
        int outcome = await SasInsert(scoped, attempted);
        completedInsert(outcome);
        Assert.AreEqual(403, outcome, "The range grant must be read-only.");
    }

    private static async Task<HttpResponseMessage> ItemResourceToken(string? partition, string? token,
        string resource = nameof(InvoiceItem))
    {
        string path = $"/{Niobium.Identity.Constants.DefaultResourceTokenEndpoint}?type={(int)ResourceType.AzureStorageTable}&resource={Uri.EscapeDataString(resource)}";
        if (partition != null)
            path += "&partition=" + Uri.EscapeDataString(partition);
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request);
    }

    private static async Task<StorageSignature> ReadStorageSignature(HttpResponseMessage response)
    {
        StorageSignature? signature = null;
        try
        {
            signature = JsonSerializer.Deserialize<StorageSignature>(await response.Content.ReadAsStringAsync(), JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            Assert.Fail("The resource-token response was not valid credential JSON; its content is intentionally omitted.");
        }
        Assert.IsNotNull(signature);
        return signature;
    }

    private static async Task<(int Status, TableEntity? Entity)> SasRead(TableClient client, string partition, string row)
    {
        try
        {
            Response<TableEntity> response = await client.GetEntityAsync<TableEntity>(partition, row);
            return (response.GetRawResponse().Status, response.Value);
        }
        catch (RequestFailedException error) { return (error.Status, null); }
        catch (Exception)
        {
            Assert.Fail("The SAS read failed before a storage status was available; credential details are omitted.");
            return (0, null);
        }
    }

    private static async Task<int> SasInsert(TableClient client, TableEntity entity)
    {
        await RequireRetainedTestReleaseAsync();
        try { return (await client.AddEntityAsync(entity)).Status; }
        catch (RequestFailedException error) { return error.Status; }
        catch (Exception)
        {
            Assert.Fail("The SAS write probe failed before a storage status was available; credential details are omitted.");
            return 0;
        }
    }
}
