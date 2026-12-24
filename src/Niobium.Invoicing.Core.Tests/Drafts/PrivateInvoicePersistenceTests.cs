using System.Text.Json;
using System.Security.Cryptography;
using Niobium.Invoicing.Billees;
using Niobium.Invoicing.Drafts;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Core.Tests.Drafts;

[TestClass]
public sealed class PrivateInvoicePersistenceTests
{
    private static readonly Guid BilleeId=Guid.Parse("87dbd22a-096c-4ec6-93cb-b4a67131aa99");
    private static readonly DateTimeOffset At=new(2026,12,24,0,0,0,TimeSpan.Zero);
    private static readonly InvoiceDraftItem[] Lines=[new("Synthetic",null,5000,2),new("Another", "描述", 99,3)];

    [TestMethod]
    public void Actual_old_draft_payload_reads_and_exact_retry_retains_original_bytes()
    {
        Guid biller=Guid.NewGuid(),group=Guid.NewGuid(),draft=Guid.NewGuid(),actor=Guid.NewGuid();
        InvoiceDraftContent canonical=new(BilleeId,Lines,At.AddDays(7).ToOffset(TimeSpan.FromHours(13)));
        string legacyJson=JsonSerializer.Serialize(new LegacyWireFixture.OldDraft(BilleeId,Lines,canonical.DueBy?.ToUniversalTime()),LegacyWireFixture.Codec);
        InvoiceDraft persisted=new();
        void Field(string name, object value)=>typeof(InvoiceDraft).GetProperty(name)!.SetValue(persisted,value);
        Field(nameof(InvoiceDraft.Biller),biller);Field(nameof(InvoiceDraft.ManagementGroup),group);
        Field(nameof(InvoiceDraft.DraftId),draft);Field(nameof(InvoiceDraft.CreatedBy),actor);
        Field(nameof(InvoiceDraft.CreatedAt),At);Field(nameof(InvoiceDraft.Version),1);
        Field(nameof(InvoiceDraft.DraftData),legacyJson);
        SavedInvoiceDraft saved=persisted.Read();
        Assert.AreEqual(draft,saved.DraftId);
        Assert.AreEqual(BilleeId,saved.Content.BilleeId);
        Assert.AreEqual(At.AddDays(7),saved.Content.DueBy);
        CollectionAssert.AreEqual(Lines,saved.Content.Lines.ToArray());
        InvoiceDraft retry=InvoiceDraft.Capture(biller,group,draft,actor,canonical,At.AddMinutes(1));
        Assert.AreEqual(legacyJson,retry.DraftData);
        Assert.IsTrue(persisted.Matches(retry));
        Assert.IsFalse(persisted.Matches(InvoiceDraft.Capture(biller,group,draft,actor,canonical with{BilleeId=Guid.NewGuid()},At)));
        Assert.AreEqual(legacyJson,persisted.DraftData);
    }

    [TestMethod]
    public void Canonical_public_json_has_only_billee_names_and_rejects_legacy_aliases()
    {
        InvoiceDraftContent draft=new(BilleeId,Lines,At);
        InvoiceIssueInput input=new(BilleeId,Lines,At);
        InvoiceIssueQuote quote=new(BilleeId,"Synthetic","NZD",100,15,115,At,null,"v1:"+new string('0',64));
        string draftJson=JsonSerializer.Serialize(draft,LegacyWireFixture.Codec);
        string inputJson=JsonSerializer.Serialize(input,LegacyWireFixture.Codec);
        string quoteJson=JsonSerializer.Serialize(quote,LegacyWireFixture.Codec);
        foreach(string payload in new[]{draftJson,inputJson,quoteJson})
        {
            Assert.IsTrue(payload.Contains("\"billeeId\""));
            Assert.IsFalse(payload.Contains("customer",StringComparison.OrdinalIgnoreCase));
        }
        Assert.IsTrue(quoteJson.Contains("\"billeeName\""));
        Assert.AreEqual(BilleeId,JsonSerializer.Deserialize<InvoiceDraftContent>(draftJson,LegacyWireFixture.Codec)!.BilleeId);
        Assert.AreEqual(BilleeId,JsonSerializer.Deserialize<InvoiceIssueInput>(inputJson,LegacyWireFixture.Codec)!.BilleeId);
        Assert.ThrowsExactly<JsonException>(()=>JsonSerializer.Deserialize<InvoiceDraftContent>(draftJson.Replace("billeeId","customerId"),LegacyWireFixture.Codec));
        Assert.ThrowsExactly<JsonException>(()=>JsonSerializer.Deserialize<InvoiceIssueInput>(inputJson.Replace("billeeId","customerId"),LegacyWireFixture.Codec));
        Assert.ThrowsExactly<JsonException>(()=>JsonSerializer.Deserialize<InvoiceIssueInput>(inputJson.Insert(1,"\"customerId\":\""+BilleeId+"\","),LegacyWireFixture.Codec));
        Assert.ThrowsExactly<JsonException>(()=>JsonSerializer.Deserialize<InvoiceIssueQuote>(quoteJson.Replace("billeeName","customerName"),LegacyWireFixture.Codec));
    }

    [TestMethod]
    public void Directory_creation_fingerprint_is_original_ordered_array_not_public_property_names()
    {
        BilleeDetails details=new("Synthetic","NZD","en-NZ","Pacific/Auckland",BusinessID:"ID",Email:"synthetic@example.invalid",
            Phone:"123",InstantMessaging:"Synthetic",AddressLine1:"A",AddressLine2:"B",Suburb:"C",City:"D",State:"E",Zipcode:"1234",Country:"NZ");
        string[] business=["Synthetic","NZD","en-NZ","Pacific/Auckland","ID","synthetic@example.invalid","123","Synthetic","A","B","C","D","E","1234","NZ"];
        string expected="v1:"+Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(business)));
        Assert.AreEqual(expected,details.CreationKey());
    }
}
