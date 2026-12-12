using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Niobium.Finance;
using Niobium.Invoicing.Core.Tests.Support;
using Niobium.Invoicing.Domains;
using Niobium.Invoicing.Flows;
using Niobium.Invoicing.Items;
using Niobium.Invoicing.Options;
using Niobium.Messaging;
using Niobium.Notification;
using System.Globalization;
using System.Text.Json;
using Niobium.Invoicing.Testing;

namespace Niobium.Invoicing.Core.Tests.Flows
{
    [TestClass]
    public class EmailFlowTests
    {
        [TestMethod]
        [DataRow("culture", false)]
        [DataRow("timezone", true)]
        public async Task Invalid_rendering_keeps_the_invoice_ready_for_a_corrected_notification(string setting, bool managed)
        {
            IssuanceScenario scenario = new();
            scenario.Options.ManagedRecipientLinksEnabled = managed;
            if (managed)
                scenario.Options.RecipientLinkSigningSecrets[1] = Convert.ToBase64String(new byte[32]);
            string culture = scenario.Billee.Culture;
            string timeZone = scenario.Billee.TimeZone;
            if (setting == "culture")
                scenario.Billee.Culture = "invalid/culture";
            else
                scenario.Billee.TimeZone = "Invalid/TimeZone";
            await scenario.RunAsync(scenario.Billee);
            Invoice ready = scenario.Stored!;
            int before = scenario.InvoiceWrites;

            scenario.Request.NotifyBillee = true;
            ApplicationException rejected = await Assert.ThrowsExactlyAsync<ApplicationException>(
                () => scenario.RunAsync(scenario.Billee));
            Assert.AreEqual(409, rejected.ErrorCode);
            Assert.AreEqual(before, scenario.InvoiceWrites);
            Assert.AreEqual(ready.ETag, scenario.Stored!.ETag);
            Assert.AreEqual(InvoicePreparationStage.Ready, scenario.Stored.GetPreparationStage());
            Assert.IsNull(scenario.Stored.Token);
            Assert.IsNull(scenario.Stored.ReadLifecycle()?.RecipientLink);
            Assert.IsEmpty(scenario.Messages);

            scenario.Billee.Culture = culture;
            scenario.Billee.TimeZone = timeZone;
            scenario.AfterEnqueue = () =>
            {
                Assert.AreEqual(InvoicePreparationStage.Frozen, scenario.Stored!.GetPreparationStage());
                Assert.AreEqual(managed, scenario.Stored.ReadLifecycle()?.FrozenRecipientLink != null);
                return Task.CompletedTask;
            };
            await scenario.RunAsync(scenario.Billee);
            string original = JsonMarshaller.Marshall(scenario.Messages.Single().Value!);
            await scenario.RunAsync(scenario.Billee);
            Assert.HasCount(2, scenario.Messages);
            Assert.AreEqual(scenario.Messages[0].ID, scenario.Messages[1].ID);
            Assert.AreEqual(original, JsonMarshaller.Marshall(scenario.Messages[1].Value!));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task Email_replay_uses_the_formatter_committed_at_freeze(bool previouslyFrozen)
        {
            const long cents = 9_007_199_254_740_993L;
            const string precise = "USD$90,071,992,547,409.93";
            string historical = Currency.USD.ToDisplayLocal(cents / 100d);
            Assert.AreNotEqual(precise, historical);
            Guid issuer = Guid.NewGuid();
            Invoice invoice = MakeInvoice(issuer, Guid.NewGuid(), "recipient@example.invalid");
            invoice.GrandTotalCents = cents;
            invoice.SubtotalCents = cents;
            InvoiceItem[] items = [MakeItem(invoice.GetID(), 1, "Synthetic line", "USD", cents, 1, cents)];
            string originalFingerprint = InvoiceContent.Fingerprint(invoice, items);
            if (previouslyFrozen)
            {
                invoice.Token = "synthetic-saved-recipient-link";
                invoice.IssuanceState = "frozen-v1";
                invoice.IssuanceFingerprint = originalFingerprint;
                invoice.IssuanceNotificationEndpoint = "https://billing.example.com/invoices";
            }

            var arranged = ArrangeEmailFlow(invoice, items);
            List<MessagingEntry<NotifyCommand>> captured = [];
            arranged.broker.Setup(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<MessagingEntry<NotifyCommand>>, CancellationToken>((entries, _) => captured.AddRange(entries))
                .Returns(Task.CompletedTask);
            await arranged.flow.RunAsync(issuer, invoice.GetID(), default);
            string? committedFingerprint = invoice.IssuanceFingerprint;
            await arranged.flow.RunAsync(issuer, invoice.GetID(), default);

            Assert.HasCount(2, captured);
            Assert.AreEqual(captured[0].ID, captured[1].ID);
            Assert.AreEqual(JsonMarshaller.Marshall(captured[0].Value!), JsonMarshaller.Marshall(captured[1].Value!));
            string expected = previouslyFrozen ? historical : precise;
            var parameters = captured[0].Value!.Parameters;
            Assert.AreEqual(expected, ((JsonElement)parameters["SUBTOTAL"]).GetString());
            Assert.AreEqual(expected, ((JsonElement)parameters["GRAND_TOTAL"]).GetString());
            JsonElement line = ((JsonElement)parameters["INVOICE_ITEM"]).EnumerateArray().Single();
            Assert.AreEqual(expected, line.GetProperty("UNIT_PRICE").GetString());
            Assert.AreEqual(expected, line.GetProperty("LINE_TOTAL").GetString());
            Assert.AreEqual(!previouslyFrozen, invoice.UsesExactNotificationFormat());
            Assert.AreEqual(previouslyFrozen, committedFingerprint == originalFingerprint);
            Assert.AreEqual(committedFingerprint, invoice.IssuanceFingerprint);
            Assert.IsTrue(invoice.MatchesIssuanceFingerprint(originalFingerprint));
        }

        // Helper: yield an async stream from params
        private static async IAsyncEnumerable<T> YieldAsync<T>(params T[] items)
        {
            foreach (T? i in items)
            {
                yield return i;
                await Task.Yield();
            }
        }

        // Factory to create a real domain with mocked infra and return all collaborators
        private static (EmailFlow flow, InvoiceDomain domain, Invoice entity,
            Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo,
            Mock<IRepository<Invoice>> invoiceRepo,
            Mock<IRepository<InvoiceItem>> itemRepo,
            Mock<IMessagingBroker<NotifyCommand>> broker,
            Mock<ILogger<EmailFlow>> logger) ArrangeEmailFlow(
                Invoice invoice,
                IEnumerable<InvoiceItem> items,
                BillingOptions? billingOptions = null)
        {
            IOptions<BillingOptions> options = Microsoft.Extensions.Options.Options.Create(billingOptions ?? new BillingOptions
            {
                InvoiceTokenSecretSalt = "super-secret-salt-1234567890",
                GetInvoiceEndpoint = "https://billing.example.com/invoices"
            });

            Mock<IRepository<Invoice>> invoiceRepo = new(MockBehavior.Strict);
            Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo = new(MockBehavior.Strict);
            Mock<IRepository<InvoiceItem>> itemRepo = new(MockBehavior.Strict);
            InvoiceItemStore itemStore = new(itemRepo.Object, Mock.Of<IRepository<BillerInvoiceItem>>(MockBehavior.Strict));
            Mock<IMessagingBroker<NotifyCommand>> broker = new(MockBehavior.Loose);
            Mock<ILogger<EmailFlow>> logger = new();

            // Model a prepared, persisted invoice. Legacy saved-token records remain unversioned.
            invoice.ETag ??= "fixture-initial";
            if (invoice.Token == null)
            {
                invoice.IssuanceState = "ready-v1";
                invoice.IssuanceFingerprint = InvoiceContent.Fingerprint(invoice, items);
            }
            int storageVersion = 0;
            IEnumerable<Invoice> Persist(IEnumerable<Invoice> models)
            {
                Invoice saved = models.Single();
                foreach (System.Reflection.PropertyInfo property in EntityMappingHelper.GetMapping(typeof(Invoice)).Values)
                {
                    property.SetValue(invoice, property.GetValue(saved));
                }
                invoice.ETag = $"fixture-{++storageVersion}";
                return [invoice];
            }

            // Real domain with mocked infra
            InvoiceDomain domain = new(options, new Lazy<IRepository<Invoice>>(() => invoiceRepo.Object), Enumerable.Empty<IDomainEventHandler<IDomain<Invoice>>>(),
                new HistoryScenario().Domains(), itemStore, TimeProvider.System, new PaymentScenario().Payments.Object, new PaymentScenario().Postings.Object, new PaymentScenario().Index.Object);

            // Initialize keys so GenericDomain can load using mocked repo
            string pk = Invoice.BuildPartitionKey(invoice.Biller);
            string rk = Invoice.BuildRowKey(invoice.GetID());
            domain.Initialize(pk, rk);

            // invoiceRepo is used by GenericDomain base for load/save
            invoiceRepo
                .Setup(r => r.ExistsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            invoiceRepo
                .Setup(r => r.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(invoice);
            invoiceRepo
                .Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<Invoice>>(), true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Invoice> e, bool _, bool __, CancellationToken ___) => Persist(e));
            invoiceRepo
                .Setup(r => r.CreateAsync(It.IsAny<IEnumerable<Invoice>>(), false, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Invoice> e, bool _, DateTimeOffset? __, CancellationToken ___) => e);

            // Domain repository returns the real domain for GetAsync and ensures it's initialized
            domainRepo
                .Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns((string p, string r, bool _, CancellationToken __) =>
                {
                    domain.Initialize(p, r);
                    return Task.FromResult(domain);
                });

            // Items repo returns provided items for the invoice
            itemRepo
                .Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>()))
                .Returns(YieldAsync(items.ToArray()));

            EmailFlow flow = new(domainRepo.Object, itemStore, broker.Object, options, logger.Object);
            return (flow, domain, invoice, domainRepo, invoiceRepo, itemRepo, broker, logger);
        }

        private static Invoice MakeInvoice(Guid biller, Guid billee, string? recipientEmail = null, string currency = "USD")
        {
            Invoice invoice = new()
            {
                Tenant = biller,
                Biller = biller,
                Created = Invoice.ParseID(20250101010101),
                BillerName = "Acme Ltd",
                Billee = billee,
                BilleeName = "John Customer",
                GrandTotalCurrency = currency,
                SubtotalCurrency = currency,
                TaxCurrency = currency,
                TimeZone = "Pacific/Auckland",
                Culture = "en-NZ",
                RecipientEmail = recipientEmail,
                TaxRatePercentile = 1500,
            };
            return invoice;
        }

        private static InvoiceItem MakeItem(long invoiceId, int id, string subject, string currency, long unitCents, int qty, long lineTotalCents)
        {
            return new InvoiceItem
            {
                Invoice = Invoice.ParseID(invoiceId),
                ID = id,
                Subject = subject,
                UnitPriceCurrency = currency,
                UnitPriceCents = unitCents,
                Quantity = qty,
                LineTotalCurrency = currency,
                LineTotalCents = lineTotalCents,
            };
        }

        [TestMethod]
        public async Task Customer_without_email_is_not_contacted()
        {
            // Given an invoice without recipient email
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: null);
            InvoiceItem[] items = [MakeItem(entity.GetID(), 1, "Service", entity.GrandTotalCurrency, 1000, 1, 1000)];
            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arranged = ArrangeEmailFlow(entity, items);

            // When the email flow runs
            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            // Then a warning is logged and nothing is sent or persisted
            arranged.logger.Verify(
                x => x.Log(
                    It.Is<LogLevel>(l => l == LogLevel.Warning),
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("has no recipient email")),
                    It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.AtLeastOnce);
            arranged.invoiceRepo.Verify(r => r.UpdateAsync(It.IsAny<IEnumerable<Invoice>>(), true, false, It.IsAny<CancellationToken>()), Times.Never);
            entity.Token.Should().BeNull();
            entity.Delivered.Should().BeNull();
        }

        [TestMethod]
        public async Task Unsupported_line_layout_returns_conflict_before_reading_lines_or_sending()
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "owner@example.invalid");
            var arranged = ArrangeEmailFlow(entity, []);
            entity.IssuanceState = "unsupported-test-checkpoint";

            Func<Task> send = () => arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            (await send.Should().ThrowAsync<ApplicationException>()).Which.ErrorCode.Should().Be(InternalError.Conflict);
            arranged.itemRepo.Verify(r => r.GetAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>()), Times.Never);
            arranged.broker.VerifyNoOtherCalls();
            entity.Token.Should().BeNull();
        }

        [TestMethod]
        public async Task Customer_receives_secure_invoice_link_and_invoice_marked_delivered()
        {
            // Given a normal invoice with a contact email and items
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "john@example.com");
            entity.GrandTotalCents = 2500; // $25.00
            InvoiceItem[] items =
            [
                MakeItem(entity.GetID(), 1, "Consulting", entity.GrandTotalCurrency, 2500, 1, 2500)
            ];

            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arranged = ArrangeEmailFlow(entity, items);

            // When
            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            // Then invoice is persisted with token and delivered set (create or update depending on entity state)
            arranged.invoiceRepo.Verify(r => r.UpdateAsync(It.Is<IEnumerable<Invoice>>(e => e.Any(x => x.Token != null && x.Delivered != null)), true, false, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        }

        [TestMethod]
        public async Task Secure_link_token_is_present_and_well_formed()
        {
            // Given
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "alice@example.com");
            entity.GrandTotalCents = 12345;
            InvoiceItem[] items =
            [
                MakeItem(entity.GetID(), 1, "Hosting", entity.GrandTotalCurrency, 1000, 2, 2000),
                MakeItem(entity.GetID(), 2, "Support", entity.GrandTotalCurrency, 500, 1, 500),
            ];

            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arranged = ArrangeEmailFlow(entity, items);

            // When
            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            // New links have an explicit version and a full SHA-256 HMAC.
            entity.Token.Should().NotBeNullOrWhiteSpace();
            entity.Token.Should().MatchRegex(@"^v2\.[0-9a-f]{64}$");
        }

        [TestMethod]
        public async Task Notification_includes_key_business_facts()
        {
            // Given
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "biz@example.com");
            entity.BillerBusinessID = "NZBN-123";
            entity.DueBy = DateTimeOffset.UtcNow.AddDays(5);
            entity.GrandTotalCents = 5050; // $50.50
            InvoiceItem[] items = [MakeItem(entity.GetID(), 1, "Service", entity.GrandTotalCurrency, 5050, 1, 5050)];

            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arranged = ArrangeEmailFlow(entity, items);

            // When
            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            // Then business fields exist in parameters from the real domain
            IReadOnlyDictionary<string, string> p = await arranged.domain.BuildNotificationParametersAsync(entity.Token!, CancellationToken.None);
            p.Should().ContainKeys("BILL_DATE", "BILLER_NAME", "BILLEE_NAME", "GRAND_TOTAL", "DUE", "INVOICE_URL");
            p["BILLER_NAME"].Should().Be(entity.BillerName);
            p["BILLEE_NAME"].Should().Be(entity.BilleeName);
            p["GRAND_TOTAL"].Should().NotBeNullOrEmpty();
            p["INVOICE_URL"].Should().StartWith("https://billing.example.com/invoices/");
        }

        [TestMethod]
        public async Task Localization_respects_culture_and_timezone()
        {
            // Given two invoices differing by culture/timezone
            Guid issuer = Guid.NewGuid();
            Invoice enNz = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "a@example.com");
            enNz.Culture = "en-NZ";
            enNz.TimeZone = "Pacific/Auckland";
            enNz.GrandTotalCents = 1000;
            Invoice frFr = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "b@example.com");
            frFr.GrandTotalCurrency = "CNY";
            frFr.SubtotalCurrency = "CNY";
            frFr.TaxCurrency = "CNY";
            frFr.Culture = "zh-CN";
            frFr.TimeZone = "Asia/Shanghai";
            frFr.GrandTotalCents = 1000;

            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) = ArrangeEmailFlow(enNz, new[] { MakeItem(enNz.GetID(), 1, "One", enNz.GrandTotalCurrency, 1000, 1, 1000) });
            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arrB = ArrangeEmailFlow(frFr, new[] { MakeItem(frFr.GetID(), 1, "Un", frFr.GrandTotalCurrency, 1000, 1, 1000) });

            // When
            await flow.RunAsync(issuer, enNz.GetID(), CancellationToken.None);
            await arrB.flow.RunAsync(issuer, frFr.GetID(), CancellationToken.None);

            // Then: formatted dates differ by culture/timezone
            IReadOnlyDictionary<string, string> pA = await domain.BuildNotificationParametersAsync(enNz.Token!, CancellationToken.None);
            IReadOnlyDictionary<string, string> pB = await arrB.domain.BuildNotificationParametersAsync(frFr.Token!, CancellationToken.None);
            pA["GRAND_TOTAL"].Should().NotBe(pB["GRAND_TOTAL"]);
            pA["BILL_DATE"].Should().NotBe(pB["BILL_DATE"]);
        }

        [TestMethod]
        public async Task Simple_invoice_still_notifies_cleanly()
        {
            // Given a single low-value item and zero tax
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "simple@example.com");
            entity.SubtotalCents = 50;
            entity.TaxCents = 0;
            entity.GrandTotalCents = 50;
            InvoiceItem[] items = [MakeItem(entity.GetID(), 1, "Sticker", entity.GrandTotalCurrency, 50, 1, 50)];

            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arranged = ArrangeEmailFlow(entity, items);

            // When
            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            // Then
            IReadOnlyDictionary<string, string> p = await arranged.domain.BuildNotificationParametersAsync(entity.Token!, CancellationToken.None);
            p["GRAND_TOTAL"].Should().NotBeNullOrEmpty();
            p.Should().ContainKey("INVOICE_URL");
        }

        [TestMethod]
        public async Task Changed_frozen_items_reject_resend_and_preserve_existing_link_token()
        {
            // Given an invoice sent once, then items change
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), recipientEmail: "again@example.com");
            entity.GrandTotalCents = 2000;
            InvoiceItem[] items1 = [MakeItem(entity.GetID(), 1, "A", entity.GrandTotalCurrency, 1000, 2, 2000)];
            InvoiceItem[] items2 = [MakeItem(entity.GetID(), 1, "A", entity.GrandTotalCurrency, 1500, 1, 1500)];

            (EmailFlow flow, InvoiceDomain domain, Invoice entity, Mock<IDomainRepository<InvoiceDomain, Invoice>> domainRepo, Mock<IRepository<Invoice>> invoiceRepo, Mock<IRepository<InvoiceItem>> itemRepo, Mock<IMessagingBroker<NotifyCommand>> broker, Mock<ILogger<EmailFlow>> logger) arranged = ArrangeEmailFlow(entity, items1);

            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);
            string firstToken = entity.Token!;

            // Rewire items repo to return changed items
            arranged.itemRepo
                .Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>()))
                .Returns(YieldAsync(items2.ToArray()));

            Func<Task> resend = () => arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);
            (await resend.Should().ThrowAsync<ApplicationException>()).Which.ErrorCode.Should().Be(409);
            entity.Token.Should().Be(firstToken);
        }

        [TestMethod]
        public async Task Legacy_token_is_reused_and_resends_publish_the_same_message()
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), "customer@example.invalid");
            entity.Token = "0123456789ABCDEF";
            entity.Delivered = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var arranged = ArrangeEmailFlow(entity, [], new BillingOptions
            {
                InvoiceTokenSecretSalt = string.Empty,
                GetInvoiceEndpoint = "https://invoice.example.invalid"
            });
            List<MessagingEntry<NotifyCommand>> published = [];
            arranged.broker
                .Setup(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<MessagingEntry<NotifyCommand>>, CancellationToken>((messages, _) => published.AddRange(messages))
                .Returns(Task.CompletedTask);

            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);
            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            entity.Token.Should().Be("0123456789ABCDEF");
            published.Should().HaveCount(2);
            published[0].ID.Should().Be(entity.GetFullID());
            published[1].ID.Should().Be(published[0].ID);
            JsonSerializer.Serialize(published[1].Value).Should().Be(JsonSerializer.Serialize(published[0].Value));
            published[0].Value!.Parameters["INVOICE_URL"].ToString().Should().Be($"https://invoice.example.invalid/{issuer}/invoices/{entity.GetID()}?token=0123456789ABCDEF");
            (await arranged.domain.BuildHTMLAsync("0123456789abcdef", CancellationToken.None)).Should().Contain(entity.BillerName);
        }

        private static IEnumerable<Invoice> SavedReadback(Mock<IRepository<Invoice>> repository, IEnumerable<Invoice> models)
        {
            Invoice persisted = InvoiceContent.Copy(models.Single());
            repository.Setup(r => r.RetrieveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IList<string>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => InvoiceContent.Copy(persisted));
            return [persisted];
        }

        [TestMethod]
        public async Task New_token_is_saved_before_enqueue_and_delivery_status_afterwards()
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), "customer@example.invalid");
            var arranged = ArrangeEmailFlow(entity, []);
            List<string> steps = [];
            string? savedToken = null;
            arranged.invoiceRepo
                .Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<Invoice>>(), true, false, It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<Invoice>, bool, bool, CancellationToken>((models, _, _, _) =>
                {
                    Invoice saved = models.Single();
                    savedToken = saved.Token;
                    steps.Add(saved.Delivered == null ? "token saved" : "status saved");
                })
                .ReturnsAsync((IEnumerable<Invoice> models, bool _, bool _, CancellationToken _) => SavedReadback(arranged.invoiceRepo, models));
            arranged.broker
                .Setup(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<MessagingEntry<NotifyCommand>>, CancellationToken>((messages, _) =>
                {
                    savedToken.Should().NotBeNullOrWhiteSpace();
                    messages.Single().Value!.Parameters["INVOICE_URL"].ToString().Should().EndWith($"?token={savedToken}");
                    entity.Delivered.Should().BeNull();
                    steps.Add("enqueued");
                })
                .Returns(Task.CompletedTask);

            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            steps.Should().Equal("token saved", "enqueued", "status saved");
        }

        [TestMethod]
        public async Task Token_save_failure_prevents_enqueue_and_same_domain_can_retry()
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), "customer@example.invalid");
            var arranged = ArrangeEmailFlow(entity, []);
            arranged.invoiceRepo
                .Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<Invoice>>(), true, false, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Synthetic persistence failure."));

            Func<Task> act = () => arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>();

            entity.Token.Should().BeNull();
            entity.Delivered.Should().BeNull();
            arranged.broker.Verify(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()), Times.Never);
            arranged.invoiceRepo
                .Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<Invoice>>(), true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Invoice> models, bool _, bool _, CancellationToken _) => SavedReadback(arranged.invoiceRepo, models));

            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            arranged.broker.Verify(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task Status_save_uses_the_entity_returned_after_token_persistence()
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), "customer@example.invalid");
            entity.ETag = "initial-version";
            var arranged = ArrangeEmailFlow(entity, []);
            List<string?> versions = [];
            arranged.invoiceRepo
                .Setup(r => r.UpdateAsync(It.IsAny<IEnumerable<Invoice>>(), true, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync((IEnumerable<Invoice> models, bool _, bool _, CancellationToken _) =>
                {
                    Invoice pending = models.Single();
                    versions.Add(pending.ETag);
                    Invoice saved = InvoiceContent.Copy(pending);
                    saved.ETag = $"saved-version-{versions.Count}";
                    return SavedReadback(arranged.invoiceRepo, [saved]);
                });

            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            versions.Should().Equal("initial-version", "saved-version-1");
            Invoice latest = await arranged.domain.GetEntityAsync();
            latest.ETag.Should().Be("saved-version-2");
            latest.Token.Should().StartWith("v2.");
            latest.Delivered.Should().NotBeNull();
            arranged.invoiceRepo.Verify(r => r.CreateAsync(It.IsAny<IEnumerable<Invoice>>(), It.IsAny<bool>(), It.IsAny<DateTimeOffset?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task Enqueue_failure_keeps_saved_token_for_retry_after_secret_change()
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), "customer@example.invalid");
            BillingOptions options = new()
            {
                InvoiceTokenSecretSalt = "synthetic-secret-before-retry",
                GetInvoiceEndpoint = "https://invoice.example.invalid"
            };
            var arranged = ArrangeEmailFlow(entity, [], options);
            arranged.broker
                .Setup(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Synthetic enqueue failure."));

            Func<Task> act = () => arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);
            await act.Should().ThrowAsync<InvalidOperationException>();
            string token = entity.Token!;
            token.Should().StartWith("v2.");
            entity.Delivered.Should().BeNull();
            options.InvoiceTokenSecretSalt = string.Empty;
            arranged.broker
                .Setup(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);

            await arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            entity.Token.Should().Be(token);
            entity.Delivered.Should().NotBeNull();
        }

        [TestMethod]
        [DataRow("secret")]
        [DataRow("biller")]
        [DataRow("tenant")]
        [DataRow("invoice")]
        public async Task New_tokens_depend_on_the_full_secret_and_invoice_identity(string changedField)
        {
            Guid issuer = Guid.Parse("11111111-2222-3333-4444-555555555555");
            Invoice first = MakeInvoice(issuer, Guid.NewGuid());
            Invoice second = MakeInvoice(issuer, first.Billee);
            string firstSecret = "same-prefix-synthetic-secret-A";
            string secondSecret = firstSecret;
            switch (changedField)
            {
                case "secret": secondSecret = "same-prefix-synthetic-secret-B"; break;
                case "biller": second.Biller = Guid.Parse("aaaaaaaa-2222-3333-4444-555555555555"); break;
                case "tenant": second.Tenant = Guid.NewGuid(); break;
                case "invoice": second.Created = first.Created.AddMilliseconds(1); break;
            }
            var a = ArrangeEmailFlow(first, []);
            var b = ArrangeEmailFlow(second, []);

            string tokenA = await a.domain.EnsureAccessTokenAsync(firstSecret, CancellationToken.None);
            string tokenB = await b.domain.EnsureAccessTokenAsync(secondSecret, CancellationToken.None);

            tokenA.Should().NotBe(tokenB);
        }

        [TestMethod]
        public async Task Same_identity_and_secret_generate_stable_tokens_across_cultures()
        {
            Guid issuer = Guid.NewGuid();
            Invoice first = MakeInvoice(issuer, Guid.NewGuid());
            Invoice second = MakeInvoice(issuer, first.Billee);
            var a = ArrangeEmailFlow(first, []);
            var b = ArrangeEmailFlow(second, []);
            CultureInfo original = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-NZ");
                string tokenA = await a.domain.EnsureAccessTokenAsync("synthetic-repeatable-secret", CancellationToken.None);
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
                string tokenB = await b.domain.EnsureAccessTokenAsync("synthetic-repeatable-secret", CancellationToken.None);
                tokenA.Should().Be(tokenB);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("   ")]
        public async Task New_notification_requires_a_nonblank_secret(string secret)
        {
            Guid issuer = Guid.NewGuid();
            Invoice entity = MakeInvoice(issuer, Guid.NewGuid(), "customer@example.invalid");
            var arranged = ArrangeEmailFlow(entity, [], new BillingOptions
            {
                InvoiceTokenSecretSalt = secret,
                GetInvoiceEndpoint = "https://invoice.example.invalid"
            });

            Func<Task> act = () => arranged.flow.RunAsync(issuer, entity.GetID(), CancellationToken.None);

            await act.Should().ThrowAsync<ArgumentException>();
            arranged.broker.Verify(b => b.EnqueueAsync(It.IsAny<IEnumerable<MessagingEntry<NotifyCommand>>>(), It.IsAny<CancellationToken>()), Times.Never);
            entity.Token.Should().BeNull();
        }
    }
}
