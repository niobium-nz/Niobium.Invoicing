using FluentAssertions;
using Moq;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Flows;

namespace Niobium.Invoicing.Core.Tests.Flows;

[TestClass]
public sealed class InvoiceDraftPreviewTests
{
    private static readonly DateTimeOffset IssuedAt = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Preview_calculates_existing_tax_and_due_date_rules_without_persistence(bool overrideDueDate)
    {
        IssuanceScenario scenario = new();
        DateTimeOffset? dueBy = overrideDueDate ? IssuedAt.AddDays(14) : null;

        InvoiceDraftPreview preview = await Preview(scenario, [new(4000, 2), new(2000, 1)], dueBy);

        preview.Should().Be(new InvoiceDraftPreview("NZD", 10000, 1500, 11500, dueBy ?? IssuedAt.AddDays(7)));
        scenario.InvoiceRepo.VerifyNoOtherCalls();
        scenario.ItemRepo.VerifyNoOtherCalls();
        scenario.Messages.Should().BeEmpty();
    }

    [TestMethod]
    [DataRow("missing-biller", 404)]
    [DataRow("missing-customer", 404)]
    [DataRow("wrong-owner", 400)]
    [DataRow("currency", 400)]
    [DataRow("due-date", 400)]
    [DataRow("overflow", 400)]
    [DataRow("no-lines", 400)]
    [DataRow("too-many-lines", 400)]
    [DataRow("null-line", 400)]
    public async Task Invalid_drafts_do_not_return_a_preview(string invalid, int expected)
    {
        IssuanceScenario scenario = new();
        IReadOnlyList<InvoiceDraftLine> lines = [new(10000, 1)];
        DateTimeOffset? dueBy = null;
        switch (invalid)
        {
            case "missing-biller": scenario.MissingBiller = true; break;
            case "missing-customer": scenario.MissingBillee = true; break;
            case "wrong-owner": scenario.Billee.Biller = Guid.NewGuid(); break;
            case "currency": scenario.Billee.Currency = "AUD"; break;
            case "due-date": dueBy = IssuedAt.AddMilliseconds(-1); break;
            case "overflow": lines = [new(long.MaxValue, 2)]; break;
            case "no-lines": lines = []; break;
            case "too-many-lines": lines = Enumerable.Repeat(new InvoiceDraftLine(100, 1), 101).ToArray(); break;
            case "null-line": lines = [null!]; break;
        }

        Func<Task> action = () => Preview(scenario, lines, dueBy);

        (await action.Should().ThrowAsync<ApplicationException>()).Which.ErrorCode.Should().Be(expected);
        scenario.InvoiceRepo.VerifyNoOtherCalls();
        scenario.ItemRepo.VerifyNoOtherCalls();
    }

    private static Task<InvoiceDraftPreview> Preview(IssuanceScenario scenario, IReadOnlyList<InvoiceDraftLine> lines,
        DateTimeOffset? dueBy)
    {
        Mock<TimeProvider> clock = new();
        clock.Setup(c => c.GetUtcNow()).Returns(IssuedAt);
        InvoiceDraftPreviewFlow flow = new(scenario.Profiles.Object, scenario.BilleeRepo.Object, clock.Object, scenario.Disablements);
        return flow.RunAsync(scenario.Request.BillerID, scenario.Request.Tenant, scenario.Request.BilleeID, lines, dueBy,
            CancellationToken.None);
    }
}
