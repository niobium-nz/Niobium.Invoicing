using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Integration.Tests;

[TestClass]
public sealed class SyntheticLoginReaderTests
{
    [TestMethod]
    [DataRow("discovery", "ivc-")]
    [DataRow("interactive", "ivt-")]
    public void Allocate_a_fresh_synthetic_login_for_this_suite_and_application(string suite, string tag)
    {
        string prefix = "synthetic|" + tag;
        Guid app = Guid.NewGuid();
        var reader = new SyntheticLoginReader(app, suite);
        Assert.AreEqual($"60|{app:D}", reader.Partition);
        StringAssert.StartsWith(reader.Email, tag);
        Assert.AreEqual("synthetic|" + reader.Email, reader.RowKey);
        StringAssert.StartsWith(reader.RowKey, prefix);
        Assert.IsFalse(reader.Email.Contains('|'));
        Assert.AreEqual(49, reader.Email.Length);
        Assert.IsTrue(Guid.TryParseExact(reader.Email.AsSpan(4, 32), "N", out _));
        StringAssert.EndsWith(reader.Email, "@test.invalid");
        Assert.IsTrue(reader.Email.Length <= 50);
        Assert.AreNotEqual(reader.Email, new SyntheticLoginReader(app, suite).Email);
        Assert.ThrowsExactly<InvalidOperationException>(() => new SyntheticLoginReader(Guid.Empty, suite));
        Assert.ThrowsExactly<InvalidOperationException>(() => new SyntheticLoginReader(app, "prod"));
    }
}
