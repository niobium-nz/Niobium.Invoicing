"""Environment readiness uses simulated Azure responses only."""
from contextlib import redirect_stdout, ExitStack
from io import StringIO
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch
from uuid import uuid4

import registration_readiness as audit

APP = str(uuid4())
OTHER = str(uuid4())
PRINCIPAL = str(uuid4())
CLIENT = str(uuid4())
SUBSCRIPTION = str(uuid4())
TENANT = str(uuid4())
IDENTITY = (f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-identity-prod/providers/"
            "Microsoft.ManagedIdentity/userAssignedIdentities/niobiumidentity-id-prod")
NAMESPACE = f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-notify-prod/providers/Microsoft.ServiceBus/namespaces/niobiumnotify-sb-prod"
QUEUE = NAMESPACE + "/queues/notifycommand"
SENDER = "/roleDefinitions/69a216fc-b8fb-44d8-bc22-1f3c2cd27a39"
ROW = dict(sender="sender@example.invalid", name="Example", subject="Verify your email", blob="mail/verify.html")
BODY = "{{VERIFICATIONCODE}} expires in {{VALIDITYMINUTES}} minutes."


def flags(stage="prod", exchange=False, additional=False):
    return dict(READINESS_ENVIRONMENT=stage, READINESS_FIXTURE_CONFIGURED="true",
                READINESS_APPLICATION_CONFIGURED="true", READINESS_ISSUER_CONFIGURED="true",
                READINESS_PUBLIC_KEY_CONFIGURED="true", READINESS_ADDITIONAL_CONFIGURED=str(additional).lower(),
                READINESS_EXCHANGE_CLIENT_CONFIGURED=str(exchange).lower(),
                READINESS_EXCHANGE_RESOURCE_CONFIGURED=str(exchange).lower())


class RegistrationReadinessTests(unittest.TestCase):
    def sender(self, grants, status="Active", stage="prod"):
        queue = QUEUE.replace("-prod", "-" + stage)
        replies = [dict(type="SystemAssigned, UserAssigned", systemPrincipal=OTHER, assigned={IDENTITY.replace("-prod", "-" + stage): {"principalId": PRINCIPAL, "clientId": CLIENT}}),
                   {"id": queue, "status": status}, grants]
        with patch.object(audit, "azure", side_effect=replies) as run:
            audit.sender_access(stage,SUBSCRIPTION,{"AZUREWEBJOBSSTORAGE__CLIENTID": CLIENT})
            self.assertEqual([args.args[:3] for args in run.call_args_list],
                             [("functionapp", "identity", "show"), ("servicebus", "queue", "show"), ("role", "assignment", "list")])
            args = run.call_args.args
            self.assertEqual(queue, args[args.index("--scope") + 1])
            self.assertEqual(PRINCIPAL, args[args.index("--assignee-object-id") + 1])
            self.assertIn("--include-inherited", args)

    def test_sender_requires_the_attached_production_identity_and_a_sendable_queue(self):
        self.sender([{"role": SENDER}])
        with patch.object(audit, "azure") as azure, self.assertRaises(audit.Unverified):
            audit.sender_access("test", SUBSCRIPTION, {"AZUREWEBJOBSSTORAGE__CLIENTID": CLIENT})
        azure.assert_not_called()
        with patch.object(audit, "azure", return_value=dict(type="SystemAssigned, UserAssigned", systemPrincipal=OTHER,
                          assigned={IDENTITY: {"principalId": PRINCIPAL, "clientId": CLIENT}})) as azure:
            with self.assertRaisesRegex(audit.Unverified, "client selector"):
                audit.sender_access("prod", SUBSCRIPTION, {"AZUREWEBJOBSSTORAGE__CLIENTID": OTHER})
            self.assertEqual(1, azure.call_count)
        for grants in ([], [{"role": SENDER, "condition": "restricted"}], [{"role": "Reader"}]):
            with self.assertRaises(audit.Unverified):
                self.sender(grants)
        with self.assertRaises(audit.Unverified):
            self.sender([{"role": SENDER}], "SendDisabled")
        with patch.object(audit, "azure", return_value=dict(type="SystemAssigned, UserAssigned",systemPrincipal=OTHER,assigned={IDENTITY.replace("prod", "test"): {"principalId": PRINCIPAL}})):
            with self.assertRaises(audit.Unverified):
                audit.sender_access("prod",SUBSCRIPTION, {"AZUREWEBJOBSSTORAGE__CLIENTID": CLIENT})

    def template(self, row=ROW, body=BODY, stage="prod"):
        def run(*args):
            self.assertEqual("login", args[args.index("--auth-mode") + 1])
            self.assertEqual("niobiumnotifystd"+stage, args[args.index("--account-name") + 1])
            if args[:3] == ("storage", "entity", "show"):
                self.assertEqual("Template", args[args.index("--table-name") + 1])
                self.assertEqual(APP, args[args.index("--partition-key") + 1])
                self.assertEqual("EmailVerification", args[args.index("--row-key") + 1])
                return row
            self.assertEqual(("storage", "blob", "download"), args[:3])
            self.assertEqual("templates", args[args.index("--container-name") + 1])
            self.assertEqual(APP + "/mail/verify.html", args[args.index("--name") + 1])
            Path(args[args.index("--file") + 1]).write_text(body, encoding="utf-8")
        with patch.object(audit, "azure", side_effect=run):
            audit.template(APP, stage)

    def test_only_the_matching_template_with_both_placeholders_passes(self):
        self.template()
        with patch.object(audit, "azure") as azure, self.assertRaises(audit.Unverified):
            audit.template(APP, "test")
        azure.assert_not_called()
        for fields in (dict(subject="{{VERIFICATIONCODE}}"), dict(sender="invalid"), dict(name=""),
                       dict(blob="../other"), dict(blob="mail/%2fdata"), dict(blob="/absolute")):
            with self.assertRaises(audit.Unverified):
                self.template(ROW | fields)
        for body in ("{{VERIFICATIONCODE}}", "{{VALIDITYMINUTES}}", "{{verificationcode}}"):
            with self.assertRaises(audit.Unverified):
                self.template(body=body)

    def test_configuration_errors_do_not_hide_independent_checks_or_leak_input(self):
        output = StringIO()
        failed = subprocess.CompletedProcess([], 1, b"", b"AuthorizationPermissionMismatch private detail")
        with patch.object(audit.subprocess, "run", return_value=failed), patch.object(audit, "template") as inspect, \
                patch.object(audit.deployment_identity, "deployed_identity", return_value=(2, "a"*40)), \
                patch.object(audit, "selected_subscription", return_value=SUBSCRIPTION), redirect_stdout(output):
            result = audit.main({"READINESS_ENVIRONMENT": "prod", "IDENTITY_APPLICATION_ID": APP.upper(), "IDENTITY_ADDITIONAL_APPLICATION_IDS": OTHER})
        self.assertEqual(1, result)
        self.assertIn("registration input presence", output.getvalue())
        self.assertIn("permission denied", output.getvalue())
        self.assertNotIn("private detail", output.getvalue())
        self.assertNotIn(APP, output.getvalue())
        inspect.assert_not_called()  # no template read after the ARM account fence fails

    def test_template_errors_distinguish_row_from_blob_without_disclosing_azure_details(self):
        cases = [
            ("entity", "You do not have the required permissions needed to perform this operation.",
             "template row, read permission denied"),
            ("entity", "The specified resource does not exist.", "template row, resource not found"),
            ("entity", "unrecognized arguments: --select", "template row, unsupported CLI arguments"),
            ("blob", "The request may be blocked by network rules of storage account.",
             "template body, access denied, check storage network rules"),
            ("blob", "AuthorizationPermissionMismatch", "template body, read permission denied"),
            ("blob", "BlobNotFound", "template body, resource not found"),
            ("blob", "private Azure failure", "template body, Azure read failed"),
        ]
        for kind, message, expected in cases:
            with self.subTest(message=message), redirect_stdout(StringIO()) as output:
                failed = subprocess.CompletedProcess([], 1, b"private body", (message + " private detail").encode())
                results = [failed]
                if kind == "blob":
                    results.insert(0, subprocess.CompletedProcess([], 0, json.dumps(ROW).encode()))
                with patch.object(audit.subprocess, "run", side_effect=results):
                    self.assertFalse(audit.check("EmailVerification", lambda: audit.template(APP, "prod")))
                self.assertEqual(f"UNVERIFIED EmailVerification ({expected})", output.getvalue().strip())
        with patch.object(audit, "azure", return_value=None):
            with self.assertRaisesRegex(audit.Unverified, "template row not returned"):
                audit.template(APP, "prod")

    def test_presence_flags_and_actual_settings_are_distinct_from_exact_ci_values(self):
        for stage in ("prod", "test"):
            audit.ci_registration_flags(flags(stage, exchange=stage=="test"), stage)
            with self.assertRaises(audit.Unverified):
                audit.ci_registration_flags(flags(stage) | dict(READINESS_EXCHANGE_CLIENT_CONFIGURED="true"), stage)
            with self.assertRaises(audit.Unverified):
                audit.ci_registration_flags(flags(stage, exchange=stage=="test") | dict(READINESS_PUBLIC_KEY_CONFIGURED="false"), stage)
        with self.assertRaises(audit.Unverified):
            audit.ci_registration_flags(flags("test"), "test")

    def test_test_never_reads_notification_and_prod_requires_verified_storage(self):
        for stage, store_ok in (("test", True), ("prod", False), ("prod", True)):
            with ExitStack() as stack:
                mocks = {name: stack.enter_context(patch.object(audit, name)) for name in (
                    "template", "sender_access", "provider_profile", "provider_assertion", "key_vault_references", "arm_site_and_store")}
                store = stack.enter_context(patch.object(audit, "notification_store"))
                if not store_ok:
                    store.side_effect = audit.Unverified("wrong account")
                stack.enter_context(patch.object(audit, "actual_registration", return_value={"IDENTITY_APPLICATION_ID": APP,
                                             "IDENTITY_ADDITIONAL_APPLICATION_IDS": OTHER}))
                stack.enter_context(patch.object(audit, "app_settings", return_value={"INVOICEMCPOAUTHOPTIONS__ENABLED":"false"}))
                stack.enter_context(patch.object(audit, "one_identity", return_value=PRINCIPAL))
                stack.enter_context(patch.object(audit, "selected_subscription", return_value=SUBSCRIPTION))
                stack.enter_context(patch.object(audit.deployment_identity, "deployed_identity", return_value=(2,"a"*40)))
                output = stack.enter_context(redirect_stdout(StringIO()))
                self.assertEqual(0 if store_ok else 1, audit.main(flags(stage, exchange=stage=="test", additional=True)))
                self.assertNotIn(APP, output.getvalue())
                identity_calls = [call for call in mocks["key_vault_references"].call_args_list
                                  if call.args[0] == "identity"]
                self.assertEqual(1, len(identity_calls))
                self.assertEqual((stage, {"IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEY",
                                          "IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEYPASSCODE"}, SUBSCRIPTION),
                                 identity_calls[0].args[1:])
                if stage=="test":
                    mocks["sender_access"].assert_not_called()
                    mocks["template"].assert_not_called()
                    store.assert_not_called()
                    self.assertIn("N/A TEST Identity", output.getvalue())
                elif store_ok:
                    self.assertEqual([APP, OTHER], [call.args[0] for call in mocks["template"].call_args_list])
                else:
                    mocks["template"].assert_not_called()

    def test_notification_account_checks_exact_subscription_and_both_endpoints(self):
        account = "niobiumnotifystdprod"
        correct = dict(id=f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-notify-prod/providers/Microsoft.Storage/storageAccounts/{account}",
                       table=f"https://{account}.table.core.windows.net/", blob=f"https://{account}.blob.core.windows.net/")
        with patch.object(audit,"azure",return_value=correct) as azure:
            audit.notification_store("prod", SUBSCRIPTION)
            self.assertEqual(azure.call_args.args[:3],("storage","account","show"))
        for bad in (dict(id=correct["id"].replace(SUBSCRIPTION,OTHER)),dict(table="https://wrong.table.core.windows.net"),
                    dict(blob="https://wrong.blob.core.windows.net")):
            with patch.object(audit,"azure",return_value=correct|bad), self.assertRaises(audit.Unverified):
                audit.notification_store("prod",SUBSCRIPTION)

    def test_job_uses_current_main_only_and_never_projects_billee_or_fixture_values(self):
        workflow = Path(__file__).resolve().parents[1] / ".github/workflows/registration-readiness.yml"
        text = workflow.read_text()
        self.assertIn("github.ref == 'refs/heads/main'", text)
        self.assertIn("    environment:\n      name: ${{ needs.select.outputs.tier }}\n      deployment: false\n", text)
        self.assertIn("ref: ${{ github.sha }}", text)
        self.assertLess(text.index("data.commit.sha !== context.sha"), text.index("uses: azure/login@"))
        self.assertIn('workflow_run:', text)
        self.assertIn("github.event_name != 'push'", text)
        for forbidden in ("MCP_OAUTH_CLIENT_SECRET", "MCP_OAUTH_SIGNING_KEY", "TEST_INVOICE_TOKEN",
                          "secrets.IDENTITY_", "pull_request_target", "azd ", "upload-artifact"):
            self.assertNotIn(forbidden, text)
        import re
        self.assertIsNone(re.search(r"\$\{\{\s*vars\.(?:TEST_INVOICE_BILLER|TEST_INVOICE_ID|IDENTITY_[A-Z_]+)\s*\}\}", text))
        presence = "          READINESS_FIXTURE_CONFIGURED: ${{ (secrets.TEST_INVOICE_BILLER != '' && secrets.TEST_INVOICE_ID != '') || (vars.TEST_INVOICE_BILLER != '' && vars.TEST_INVOICE_ID != '') }}"
        self.assertEqual(1, text.count(presence))
        remaining = text.replace(presence, "")
        for key in ("secrets.TEST_INVOICE_BILLER", "secrets.TEST_INVOICE_ID"):
            self.assertNotIn(key, remaining)

    def test_tier_is_required_before_any_live_operation(self):
        for env in ({}, dict(READINESS_ENVIRONMENT="wrong"), dict(READINESS_ENVIRONMENT="test", READINESS_EXPECTED_COMMIT="notsha")):
            with patch.object(audit, "azure") as azure, patch.object(audit.deployment_identity, "deployed_identity") as health, redirect_stdout(StringIO()):
                self.assertEqual(1, audit.main(env))
                azure.assert_not_called()
                health.assert_not_called()

    def test_app_settings_values_are_projected_to_nonsensitive_allowlist(self):
        names = ["ProfileOptions__ProfileServiceHost", "IdentityServiceOptions__AccessTokenSecret",
                 "INVOICEIDENTITYOPTIONS__APPLICATIONS__0", "INVOICEMCPOAUTHOPTIONS__CLIENTS__0__CLIENTSECRETSHA256"]
        rows = [dict(name=names[0], value="https://test.api.identity.niobium.co.nz"), dict(name=names[2], value=APP)]
        with patch.object(audit, "azure", side_effect=[names, rows]) as azure:
            self.assertEqual(audit.app_settings("invoicing", "test"),
                             {"PROFILEOPTIONS__PROFILESERVICEHOST": rows[0]["value"], names[2]: APP})
            values_query = azure.call_args.args[-1]
            for name in (names[1], names[3]):
                self.assertNotIn(name, values_query)
            self.assertIn("niobiuminvoicing-func-test", azure.call_args.args)
        with patch.object(audit, "azure", return_value=[names[0], "ProfileOptions:ProfileServiceHost"]):
            with self.assertRaisesRegex(audit.Unverified, "ambiguous"):
                audit.app_settings("invoicing", "test")
        for stale in ("INVOICEIDENTITYBINDINGOPTIONS__BINDINGS__0__BILLERID",
                      "INVOICEIDENTITYOPTIONS__APPLICATIONS__oops",
                      "IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__oops",
                      "INVOICEMCPOAUTHOPTIONS__CLIENTS__0__SECRET"):
            with patch.object(audit, "azure", return_value=[stale]) as azure:
                with self.assertRaisesRegex(audit.Unverified, "unknown owned"):
                    audit.app_settings("invoicing", "test")
                self.assertEqual(1, azure.call_count)

    def test_provider_routes_and_explicit_grants_are_correct_in_both_tiers(self):
        for stage, other in (("test", "prod"), ("prod", "test")):
            provider = dict(AZUREWEBJOBSSTORAGE__TABLESERVICEURI=f"https://niobiumidentitystd{stage}.table.core.windows.net/",
                            IDENTITYAPIOPTIONS__APPLICATIONID=audit.PROFILE_RESOURCE,
                            IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__0__CLIENTID=PRINCIPAL,
                            IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__0__CANREAD="true",
                            IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__0__CANWRITE="true")
            selected={"AZURE_CLIENT_ID":PRINCIPAL} if stage=="test" else {}
            audit.provider_profile(stage, PRINCIPAL, provider, selected)
            for bad in (dict(AZUREWEBJOBSSTORAGE__TABLESERVICEURI=f"https://niobiumidentitystd{other}.table.core.windows.net"),
                        dict(STORAGETABLEOPTIONS__FULLYQUALIFIEDDOMAINNAME=f"niobiumidentitystd{other}.table.core.windows.net"),
                        dict(IDENTITYAPIOPTIONS__APPLICATIONID=OTHER),
                        dict(IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__0__CLIENTID=OTHER),
                        dict(IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__0__CANWRITE="false"),
                        dict(IDENTITYAPIOPTIONS__TRUSTEDPROFILECLIENTS__0__REQUIREDROLE="additional")):
                with self.assertRaises(audit.Unverified):
                    audit.provider_profile(stage, PRINCIPAL, provider | bad, selected)
            with self.assertRaisesRegex(audit.Unverified,"selected"):
                audit.provider_profile(stage, PRINCIPAL, provider, {"AZURE_CLIENT_ID":OTHER})

    def test_issuer_and_matching_direct_public_key_are_distinct_from_private_key_proof(self):
        name="IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY"
        key="-----BEGIN PUBLIC KEY-----\nAQ==\n-----END PUBLIC KEY-----"
        config={"IDENTITY_ASSERTION_ISSUER":"niobium.platform"}
        audit.provider_assertion(config,{name:key.replace("\n","")},{name:key})
        for state in ({name:key,"IDENTITYSERVICEOPTIONS__ACCESSTOKENISSUER":"wrong"},
                      {name:key.replace("AQ==","Ag==")},{name:"invalid"}):
            with self.assertRaises(audit.Unverified):
                audit.provider_assertion(config,state,{name:key})
        reference = {name:"@Microsoft.KeyVault(reference)"}
        for provider, consumer in ((reference, {name:key}), ({name:key}, reference),
                                   (reference, reference)):
            with self.assertRaisesRegex(audit.Unverified, "configured inline"):
                audit.provider_assertion(config, provider, consumer)

    def test_identity_private_key_and_passcode_references_are_required_in_both_tiers(self):
        required = {"IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEY",
                    "IDENTITYSERVICEOPTIONS__IDTOKENPRIVATEKEYPASSCODE"}
        for stage in ("test", "prod"):
            prefix = (f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-identity-{stage}/providers/"
                      f"Microsoft.Web/sites/niobiumidentity-func-{stage}/config/configreferences/appsettings/")
            rows = [dict(id=prefix+name, vault=f"niobiumidentity-kv-{stage}", status="Resolved")
                    for name in sorted(required)]
            with patch.object(audit, "azure", return_value=dict(rows=rows, next=None)):
                audit.key_vault_references("identity", stage, required, SUBSCRIPTION)
            for missing in rows:
                with patch.object(audit, "azure", return_value=dict(rows=[row for row in rows if row != missing], next=None)):
                    with self.assertRaisesRegex(audit.Unverified, "missing required Key Vault reference"):
                        audit.key_vault_references("identity", stage, required, SUBSCRIPTION)

    def test_reference_checks_are_ARM_metadata_only_and_require_resolved_same_tier(self):
        sub=str(uuid4())
        for stage in ("test","prod"):
            key=audit.SIGNING_REFERENCE
            path=f"/subscriptions/{sub}/resourceGroups/rg-niobium-invoicing-{stage}/providers/Microsoft.Web/sites/niobiuminvoicing-func-{stage}/config/configreferences/appsettings/{key}"
            row=dict(id=path,vault=f"niobiuminvoicing-kv-{stage}",status="Resolved")
            with patch.object(audit,"azure",return_value=dict(rows=[row],next=None)) as azure:
                audit.key_vault_references("invoicing",stage,{key},sub)
                self.assertEqual(azure.call_args.args[:3],("rest","--method","GET"))
                self.assertIn("config/configreferences/appsettings",azure.call_args.args[4])
                self.assertNotIn("secretName",azure.call_args.args[-1])
            for response in (dict(rows=[],next=None),dict(rows=[row|dict(status="AccessToKeyVaultDenied")],next=None),
                             dict(rows=[row|dict(vault="wrong")],next=None),dict(rows=[row|dict(id=path.replace(sub,str(uuid4())))],next=None),dict(rows=[row],next="other")):
                with patch.object(audit,"azure",return_value=response), self.assertRaises(audit.Unverified):
                    audit.key_vault_references("invoicing",stage,{key},sub)

    def test_fixture_configuration_does_not_read_invoice(self):
        with patch.object(audit,"azure") as azure:
            audit.fixture_settings({"READINESS_FIXTURE_CONFIGURED":"true"})
            for bad in ("false", "", "raw-private-id", "1"):
                with self.assertRaises(audit.Unverified):
                    audit.fixture_settings({"READINESS_FIXTURE_CONFIGURED":bad})
            azure.assert_not_called()

    def test_effective_invoicing_registration_and_exchange_are_verified_not_inferred(self):
        for stage in ("test","prod"):
            key="-----BEGIN PUBLIC KEY-----\nAQ==\n-----END PUBLIC KEY-----"
            config={"AZURE_ENV_NAME":stage,"CUSTOM_DOMAIN_NAME":audit.deployment_identity.HOSTS[stage],
                    "MCP_OAUTH_ACCESS":"disabled","IDENTITY_APPLICATION_ID":APP,
                    "IDENTITY_ASSERTION_ISSUER":"niobium.platform","IDENTITY_ASSERTION_PUBLIC_KEY":key,
                    "IDENTITY_EXCHANGE_CLIENT_ID":"client","IDENTITY_EXCHANGE_RESOURCE":"https://example.invalid/api"}
            with patch.object(audit.subprocess,"run",return_value=subprocess.CompletedProcess([],0)):
                expected=audit.deployment_identity.user_settings(config)
                settings={name.removeprefix("APPSETTING_"):value for name,value in expected.items()
                          if not name.endswith("GETINVOICEENDPOINT")}
                settings.update(INVOICING_DEPLOYMENT_ENVIRONMENT=stage, PROFILEOPTIONS__PROFILEAPPID=audit.PROFILE_RESOURCE,
                                PROFILEOPTIONS__PROFILESERVICEHOST="https://"+("test.api.identity.niobium.co.nz" if stage=="test" else "api.identity.niobium.co.nz"),
                                AZUREWEBJOBSSTORAGE__TABLESERVICEURI=f"https://niobiuminvoicingstd{stage}.table.core.windows.net",
                                IDENTITYSERVICEOPTIONS__ACCESSTOKENAUDIENCE=f"Niobium.Invoicing.Client.{stage.title()}",
                                IDENTITYSERVICEOPTIONS__ACCESSTOKENISSUER=f"Niobium.Invoicing.Server.{stage.title()}",
                                NOTIFICATIONQUEUEOPTIONS__FULLYQUALIFIEDNAMESPACE=f"niobiumnotify-sb-{stage}.servicebus.windows.net")
                audit.deployed_settings(config,stage,settings)
                derived = audit.actual_registration(stage, settings, flags(stage, exchange=True))
                self.assertEqual(derived["IDENTITY_APPLICATION_ID"], APP)
                self.assertEqual(derived["IDENTITY_EXCHANGE_CLIENT_ID"], "client")
                for bad in (dict(INVOICEIDENTITYOPTIONS__APPLICATIONS__2=OTHER), dict(INVOICEIDENTITYOPTIONS__APPLICATIONS__1=APP),
                            dict(IDENTITYSERVICEOPTIONS__TOKENEXCHANGECLIENTIDS__1="duplicate"),
                            dict(IDENTITYSERVICEOPTIONS__IDTOKENPUBLICKEY="bad")):
                    with self.assertRaises(audit.Unverified):
                        audit.actual_registration(stage, settings|bad, flags(stage, exchange=True))
                with self.assertRaises(audit.Unverified):
                    audit.actual_registration(stage,settings,flags(stage,exchange=False))
                for bad in (dict(IDENTITYSERVICEOPTIONS__IDTOKENISSUER="wrong"),dict(PROFILEOPTIONS__PROFILEAPPID=OTHER),
                            dict(INVOICEIDENTITYOPTIONS__EXCHANGERESOURCE="https://other.invalid"),dict(INVOICEIDENTITYOPTIONS__APPLICATIONS__1=OTHER),
                            dict(PROFILEOPTIONS__PROFILESERVICEHOST="https://other.invalid")):
                    with self.assertRaises(audit.Unverified):
                        audit.deployed_settings(config,stage,settings|bad)

    def test_exact_deployed_revision_and_no_stale_health_pass(self):
        head="a"*40
        env=flags() | dict(READINESS_EXPECTED_COMMIT=head)
        for observed,final,expected in (((2,head),(2,head),0),((2,"b"*40),(2,"b"*40),1),((2,head),(2,"b"*40),1)):
            with ExitStack() as stack:
                for name in ("template","sender_access","deployed_settings","provider_profile","provider_assertion",
                             "key_vault_references", "arm_site_and_store", "notification_store"):
                    stack.enter_context(patch.object(audit,name))
                stack.enter_context(patch.object(audit,"actual_registration",return_value={"IDENTITY_APPLICATION_ID":APP,"IDENTITY_ADDITIONAL_APPLICATION_IDS":""}))
                stack.enter_context(patch.object(audit,"app_settings",return_value={"INVOICEMCPOAUTHOPTIONS__ENABLED":"false"}))
                stack.enter_context(patch.object(audit,"one_identity",return_value=PRINCIPAL))
                stack.enter_context(patch.object(audit,"selected_subscription",return_value=SUBSCRIPTION))
                stack.enter_context(patch.object(audit.deployment_identity,"deployed_identity",side_effect=[observed,final]))
                stack.enter_context(patch.object(audit.subprocess,"run",return_value=subprocess.CompletedProcess([],0)))
                output=stack.enter_context(redirect_stdout(StringIO()))
                self.assertEqual(expected,audit.main(env))
                self.assertNotIn(APP,output.getvalue())
                self.assertIn(observed[1],output.getvalue())

    def test_selection_binds_exact_subscription_and_tenant_before_inspection(self):
        env={"READINESS_SUBSCRIPTION_ID":SUBSCRIPTION,"READINESS_TENANT_ID":TENANT}
        with patch.object(audit,"azure",return_value={"id":SUBSCRIPTION,"tenant":TENANT}):
            self.assertEqual(SUBSCRIPTION,audit.selected_subscription(env))
            with self.assertRaises(audit.Unverified):
                audit.selected_subscription(env|{"READINESS_SUBSCRIPTION_ID":APP})
        with patch.object(audit,"azure") as azure:
            with self.assertRaises(audit.Unverified):
                audit.selected_subscription({})
            azure.assert_not_called()

    def test_canonical_hostname_and_actual_ARM_table_endpoint(self):
        for service in ("identity","invoicing"):
            for stage in ("test","prod"):
                group=f"rg-niobium-{service}-{stage}"
                site=f"/subscriptions/{SUBSCRIPTION}/resourceGroups/{group}/providers/Microsoft.Web/sites/niobium{service}-func-{stage}"
                store=f"/subscriptions/{SUBSCRIPTION}/resourceGroups/{group}/providers/Microsoft.Storage/storageAccounts/niobium{service}std{stage}"
                current=("test." if stage=="test" else "")+f"api.{service}.niobium.co.nz"
                other=("test." if stage=="prod" else "")+f"api.{service}.niobium.co.nz"
                correct=[dict(id=site,hosts=[current]),dict(id=store,table=f"https://niobium{service}std{stage}.table.core.windows.net/")]
                with patch.object(audit,"azure",side_effect=correct) as azure:
                    audit.arm_site_and_store(service,stage,SUBSCRIPTION)
                    self.assertEqual(azure.call_args_list[0].args, ("resource","show","--ids",site,
                                     "--api-version","2024-11-01","--query","{id:id,hosts:properties.hostNames}"))
                for responses in ([correct[0]|dict(hosts=[current,other]),correct[1]],
                                  [correct[0]|dict(hosts=None),correct[1]],
                                  [correct[0]|dict(hosts=current),correct[1]],
                                  [correct[0]|dict(hosts=[current,None]),correct[1]],
                                  [correct[0]|dict(id=None),correct[1]],
                                  [correct[0],correct[1]|dict(table=None)],
                                  [correct[0],correct[1]|dict(id=None)],
                                  [correct[0],correct[1]|dict(table="https://wrong.table.core.windows.net/")]):
                    with patch.object(audit,"azure",side_effect=responses), self.assertRaises(audit.Unverified):
                        audit.arm_site_and_store(service,stage,SUBSCRIPTION)

    def test_managed_identity_metadata_must_match_reviewed_dual_attachment(self):
        self.assertTrue(audit.expected_identity_types({"type":"SystemAssigned, UserAssigned","systemPrincipal":OTHER}))
        self.assertFalse(audit.expected_identity_types({"type":"UserAssigned","systemPrincipal":OTHER}))
        self.assertFalse(audit.expected_identity_types({"type":"SystemAssigned","systemPrincipal":OTHER}))
