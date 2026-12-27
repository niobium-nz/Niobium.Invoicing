"""Credential-free source-site regressions for the deployed fixture mutation fence.

These intentionally verify the actual call paths separately from the compiled
injectable admission/cleanup tests. They are not proof of live isolation or
atomic exclusion of an external writer during a provider/domain operation.
"""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[1] / 'src/Niobium.Invoicing.Deployment.Tests'

class FixtureMutationAdmissionTests(unittest.TestCase):
    def source(self, name):
        return (ROOT / name).read_text()

    def test_direct_setup_mutations_are_admitted_after_earlier_reads(self):
        sites = {
            'BillerInvoiceItemDeploymentTests.cs': ['await history.RecordAsync(baseline);','await invoices.UpdateAsync([draft], preconditionCheck: true);'],
            'InvoiceRecipientLinkTests.cs': ['await history.RecordAsync(prepared);','await invoiceRows.UpdateAsync([invoice], preconditionCheck: true, mergeIfExists: false);'],
            'InvoiceHistoryTests.cs': ['await items.UpdateAsync(persisted);'],
            'InvoiceLifecycleTests.cs': ['await repository.UpdateAsync([owned]);'],
            'DeployedMcpOAuthTests.cs': ['using HttpResponseMessage refusedSigned = await oauth.PostAsync("/oauth/token", invalidSigned);',
                'using HttpResponseMessage unregistered = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", query));',
                'using HttpResponseMessage refusal = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", workflowQuery));',
                'using HttpResponseMessage refusal = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", excessive));',
                'using HttpResponseMessage pending = await oauth.GetAsync(QueryHelpers.AddQueryString("/oauth/authorize", authorization));'],
        }
        for filename, calls in sites.items():
            lines = [line.strip() for line in self.source(filename).splitlines()]
            for call in calls:
                with self.subTest(file=filename,call=call):
                    self.assertEqual('await RequireRetainedTestReleaseAsync();', lines[lines.index(call)-1])
        operations=self.source('DeployedOperationsPageTests.cs').split('async Task<HttpResponseMessage> SendJson',1)[1].split('async Task<HttpResponseMessage> Access',1)[0]
        self.assertIn('await RequireRetainedTestReleaseAsync();\n            return await browser.SendAsync(request);',operations)
        exchange=self.source('DeployedIdentityExchangeTests.cs').split('private static async Task<HttpResponseMessage> Exchange(',1)[1]
        self.assertIn('await RequireRetainedTestReleaseAsync();\n        return await http.SendAsync(request);',exchange)

    def test_all_known_create_sites_record_attempt_before_provider_and_ack_after(self):
        sites={
            'DeployedInvoiceTests.cs': ('"invoice-create",false','CreateAsync([invoice])','invoices.Add((owningBiller,id))'),
            'BillerInvoiceItemDeploymentTests.cs': ('"pilot-billee",false','CreateAsync([fixtureBillee]','"pilot-billee",true'),
            'DeployedIdentityExchangeTests.cs': ('"registration-billee",false','CreateAsync([target]','"registration-billee",true'),
            'DeployedMcpWorkflowTests.cs': ('"MCP-billee",false','await Mutate(management, McpBilleeWire.Selected.Create, request)','"MCP-billee",true'),
            'ResourceTokenTests.cs': ('"readonly-probe",false','await SasInsert(scoped, attempted)','"readonly-probe");'),
            'RetainedInvoiceBlob.cs': ('Remember(container,blob,false)','container.CreateIfNotExistsAsync','Remember(container,blob,true)'),
        }
        for filename,(attempt,transport,ack) in sites.items():
            source=self.source(filename)
            with self.subTest(file=filename):
                before=source.index(attempt); send=source.index(transport,before); confirmed=source.index(ack,send)
                self.assertLess(before,send); self.assertLess(send,confirmed)
        mcp=self.source('DeployedMcpWorkflowTests.cs')
        self.assertLess(mcp.index('"MCP-visual-link",false'),mcp.index('cache.GetEntityAsync<TableEntity>(shard, digest + ".h")'))
        self.assertLess(mcp.index('"MCP-visual-preview-request",false'),mcp.index('await Call(directory, "preview_invoice_issue", new { input, includeHtmlLink = true })'))
        self.assertLess(mcp.index('"MCP-visual-invoice-request",false'),mcp.index('await Call(directory, "get_invoice", new { invoiceId = issuedId, includeHtmlLink = true })'))

    def test_missing_visual_header_uses_bounded_digest_range_before_forgetting(self):
        source=self.source('DeployedMcpWorkflowTests.cs')
        missing=source.split('if (!headerResponse.HasValue)',1)[1].split('TableEntity header = headerResponse.Value!',1)[0]
        self.assertIn('RowKey ge {prefix} and RowKey lt {exclusiveEnd}',missing)
        self.assertIn('digest + ".", exclusiveEnd = digest + "/"',missing)
        self.assertIn('TimeSpan.FromSeconds(15)',missing)
        self.assertIn('select:["PartitionKey","RowKey"]',missing)
        self.assertIn('maxPerPage:1',missing)
        self.assertLess(missing.index('ConfirmEmptyVisualLinkRangeAsync'),missing.index('ForgetRawCleanup'))
        self.assertNotIn('DeleteEntityAsync',missing)

    def test_role_and_probe_finalizers_hold_absence_after_unacknowledged_create(self):
        role=self.source('DeployedOperationsPageTests.cs')
        self.assertLess(role.index('await roles.AddEntityAsync('),role.index('terminalCreate = true;'))
        self.assertIn('DischargeAbsentSyntheticAttempt(terminalCreate,()=>ForgetRawCleanup',role)
        grant=self.source('ResourceTokenTests.cs')
        self.assertLess(grant.index('Attempt(partition,line);'),grant.index('await privileged.AddEntityAsync('))
        self.assertLess(grant.index('await privileged.AddEntityAsync('),grant.index('terminalRows.Add((partition,line));'))
        self.assertIn('DischargeAbsentSyntheticAttempt(terminalRows.Contains((partition,row))',grant)
        self.assertIn('if (existing.Value!.GetGuid(ItemIsolationFixture) != fixture)',grant)
        self.assertLess(grant.index('attemptedInsert();'),grant.index('int outcome = await SasInsert(scoped, attempted);'))
        self.assertLess(grant.index('int outcome = await SasInsert(scoped, attempted);'),grant.index('completedInsert(outcome);'))

    def test_initialization_failure_and_final_observation_both_preserve_pending_evidence(self):
        source=self.source('DeployedInvoiceTests.cs')
        init=source.split('public static async Task Initialize',1)[1].split('internal static bool AllowRecoveryReconciliation',1)[0]
        cleanup=source.split('public static async Task Cleanup',1)[1].split('[TestMethod]',1)[0]
        self.assertIn('catch (Exception setupError)',init)
        self.assertIn('await PreserveFixtureCustodyAsync();',init)
        self.assertLess(cleanup.rindex('await RequireRetainedTestReleaseAsync();'),cleanup.index('if (HasPendingFixtureCustody())'))
        self.assertIn('await PreserveFixtureCustodyAsync();',cleanup)
        self.assertIn('finally',cleanup)

if __name__=='__main__': unittest.main()
