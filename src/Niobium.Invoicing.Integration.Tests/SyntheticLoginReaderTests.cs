using System.Security.Cryptography;
using System.Text.Json;
using Azure.Data.Tables;
using Azure.Data.Tables.Sas;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class SyntheticLoginReaderTests
{
    [TestMethod]
    [DataRow("discovery", "ivc-")]
    [DataRow("interactive", "ivt-")]
    public void Only_accept_a_read_only_table_SAS_for_this_suite_and_application(string suite, string tag)
    {
        string prefix = "synthetic|" + tag;
        Guid app = Guid.NewGuid();
        var key = new TableSharedKeyCredential("emulator", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        string partition = $"60|{app:D}";
        string Settings(Action<TableSasBuilder>? change = null, string extra = "")
        {
            TableSasBuilder builder = new("Login", TableSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1))
            {
                PartitionKeyStart = partition, PartitionKeyEnd = partition, RowKeyStart = prefix,
                RowKeyEnd = prefix + "~", Protocol = TableSasProtocol.Https,
            };
            change?.Invoke(builder);
            return JsonSerializer.Serialize(new Dictionary<Guid, string> { [app] = builder.ToSasQueryParameters(key).ToString() + extra });
        }

        string bundle = Settings();
        var reader = new SyntheticLoginReader(app, suite, bundle);
        StringAssert.StartsWith(reader.Email, tag);
        Assert.AreEqual("synthetic|" + reader.Email, reader.RowKey);
        StringAssert.StartsWith(reader.RowKey, prefix);
        Assert.IsFalse(reader.Email.Contains('|'));
        Assert.AreEqual(49, reader.Email.Length);
        Assert.IsTrue(Guid.TryParseExact(reader.Email.AsSpan(4, 32), "N", out _));
        StringAssert.EndsWith(reader.Email, "@test.invalid");
        Assert.IsTrue(reader.Email.Length <= 50);
        Assert.AreNotEqual(reader.Email, new SyntheticLoginReader(app, suite, bundle).Email);
        string other = suite == "discovery" ? "interactive" : "discovery";
        Assert.ThrowsExactly<InvalidOperationException>(() => new SyntheticLoginReader(Guid.NewGuid(), suite, bundle));
        Assert.ThrowsExactly<InvalidOperationException>(() => new SyntheticLoginReader(app, other, bundle));
        Assert.ThrowsExactly<InvalidOperationException>(() => new SyntheticLoginReader(app, "prod", bundle));

        foreach (string invalid in new[]
        {
            "malformed", "{}", Settings(extra: "&sp=r"), Settings(extra: "&si=policy"),
            Settings(b => { b.RowKeyStart = tag; b.RowKeyEnd = tag + "~"; }),
            Settings(b => b.SetPermissions("raud")), Settings(b => b.Protocol = TableSasProtocol.HttpsAndHttp),
            Settings(b => b.ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(-1)),
            Settings(b => b.TableName = "User"), Settings(b => b.PartitionKeyEnd = partition + "1"),
            Settings(b => b.RowKeyStart = ""), Settings(b => b.RowKeyEnd = "z"),
        })
        {
            var error = Assert.ThrowsExactly<InvalidOperationException>(() => new SyntheticLoginReader(app, suite, invalid));
            Assert.IsFalse(error.Message.Contains("sig="));
            Assert.IsFalse(error.Message.Contains(invalid));
        }
    }
}
