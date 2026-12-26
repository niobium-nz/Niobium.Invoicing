"""Synthetic tests over the exact reviewed inactive publisher, or active after adoption."""
import importlib.util
from pathlib import Path
import unittest
from tempfile import TemporaryDirectory

source=Path(__file__).resolve().parents[1]/".github/reviewed-pipelines/deployment_identity.py"
if not source.is_file():
    source=Path(__file__).with_name("deployment_identity.py")
spec=importlib.util.spec_from_file_location("candidate_delivery",source)
delivery=importlib.util.module_from_spec(spec)
spec.loader.exec_module(delivery)

TEST=dict(AZURE_ENV_NAME="test",AZURE_RESOURCE_GROUP="rg-niobium-invoicing-test",
          CUSTOM_DOMAIN_NAME=delivery.HOSTS["test"],REVIEWED_MCP_WIRE_VERSION="2",
          MCP_OAUTH_ACCESS="read-draft",MCP_OAUTH_WORKFLOW_PERMISSIONS="directory,billees,issue",
          MCP_OAUTH_CLIENT_ID="existing-static-client",MCP_OAUTH_CALLBACK="https://chatgpt.com/synthetic")
DIGEST="a"*64
REFERENCE="https://niobiuminvoicing-kv-test.vault.azure.net/secrets/INVOICEMCPOAUTHOPTIONS--SIGNINGKEY/"+"b"*32
PREFIX="APPSETTING_INVOICEMCPOAUTHOPTIONS__CLIENTS__"


class ReviewedSignedPublisherTests(unittest.TestCase):
    def test_build_environment_never_contains_credentials_or_ambient_session(self):
        with TemporaryDirectory() as directory:
            original={"PATH":"/synthetic/toolchain","HOME":"/synthetic/authorized-home","AZURE_CONFIG_DIR":"/synthetic/authorized-azure",
                      "AZD_CONFIG_DIR":"/synthetic/authorized-azd","SourceRevisionId":"a"*40,"GITHUB_RUN_ID":"123","GITHUB_RUN_ATTEMPT":"2",
                      "REVIEWED_RELEASE_PUBLISHER_SHA":"b"*40,"MCP_OAUTH_CLIENT_SECRET":"fake","APPSETTING_KV_STORAGETABLEOPTIONS__KEY":"fake",
                      "ACTIONS_ID_TOKEN_REQUEST_TOKEN":"fake","ACTIONS_ID_TOKEN_REQUEST_URL":"fake","AZURE_CLIENT_SECRET":"fake","TEST_STORAGE_KEY":"fake",
                      "GITHUB_TOKEN":"fake","GITHUB_ENV":"fake","AZURE_ENV_NAME":"test"}
            original["TESTINGPLATFORM_PIPE_DIRECTORY"]="/synthetic/ambient-pipe"
            with delivery.clean_build_environment(original,directory) as result:
                self.assertNotIn("fake",result.values())
                self.assertEqual(original["PATH"],result["PATH"])
                self.assertEqual(original["SourceRevisionId"],result["SourceRevisionId"])
                self.assertEqual(original["REVIEWED_RELEASE_PUBLISHER_SHA"],result["RELEASE_PUBLISHER_SHA"])
                self.assertNotEqual(original["HOME"],result["HOME"])
                self.assertTrue(result["AZURE_CONFIG_DIR"].startswith(directory))
                self.assertTrue(result["AZD_CONFIG_DIR"].startswith(directory))
                self.assertFalse(any(key.startswith(("APPSETTING_","ACTIONS_ID_TOKEN_","MCP_OAUTH_","TEST_")) for key in result))
                pipe=Path(result["TESTINGPLATFORM_PIPE_DIRECTORY"])
                self.assertNotEqual(str(pipe),original["TESTINGPLATFORM_PIPE_DIRECTORY"])
                self.assertTrue(pipe.is_dir())
            self.assertFalse(pipe.exists())

    def test_default_off_keeps_static_client_policy_exact(self):
        before=delivery.oauth_settings(TEST,DIGEST,REFERENCE)
        self.assertEqual(before,delivery.oauth_settings(TEST|{"MCP_OAUTH_TEST_SIGNED_CHATGPT":"false"},DIGEST,REFERENCE))
        self.assertEqual(before[PREFIX+"0__CLIENTSECRETSHA256"],DIGEST)
        self.assertFalse(any(key.startswith(PREFIX+"1__") for key in before))

    def test_explicit_test_signed_client_is_separate_read_only_without_secret(self):
        base=delivery.oauth_settings(TEST,DIGEST,REFERENCE)
        enabled=delivery.oauth_settings(TEST|{"MCP_OAUTH_TEST_SIGNED_CHATGPT":"true"},DIGEST,REFERENCE)
        self.assertEqual({k:v for k,v in enabled.items() if not k.startswith(PREFIX+"1__")},base)
        self.assertEqual({k.removeprefix(PREFIX+"1__"):v for k,v in enabled.items() if k.startswith(PREFIX+"1__")},
                         {"CLIENTID":"https://chatgpt.com/oauth/client.json","TYPE":"ChatGptClientMetadataDocument",
                          "REDIRECTURIS__0":"https://chatgpt.com/connector_platform_oauth_redirect","ALLOWEDSCOPES":"invoicing.mcp.read"})

    def test_other_tier_disabled_or_bad_value_are_rejected(self):
        for changes in ({"MCP_OAUTH_TEST_SIGNED_CHATGPT":"TRUE"},{"MCP_OAUTH_TEST_SIGNED_CHATGPT":"true","MCP_OAUTH_ACCESS":"disabled"},
                        {"MCP_OAUTH_TEST_SIGNED_CHATGPT":"true","AZURE_ENV_NAME":"prod"},
                        {"MCP_OAUTH_TEST_SIGNED_CHATGPT":"true","REVIEWED_MCP_WIRE_VERSION":"1"}):
            with self.assertRaises(SystemExit):
                delivery.signed_client_enabled(TEST|changes)
