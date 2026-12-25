"""Prepare only the exact reviewed hosted TEST recovery admission credential.

Reuse the existing TEST credential helper's Azure command and masking/output
transport without changing the trusted Azure Deployment publisher path.
"""
import importlib.util
import os
from pathlib import Path

spec = importlib.util.spec_from_file_location("test_resources", Path(__file__).with_name("test-resources.py"))
resources = importlib.util.module_from_spec(spec)
spec.loader.exec_module(resources)
azure = resources.azure
export = resources.export


def main():
    group = "rg-niobium-invoicing-test"
    storage = "niobiuminvoicingstdtest"
    if (os.environ.get("GITHUB_ACTIONS") != "true" or
            os.environ.get("GITHUB_REPOSITORY") != "niobium-nz/Niobium.Invoicing" or
            os.environ.get("GITHUB_REF") != "refs/heads/main" or
            os.environ.get("AZURE_ENV_NAME") != "test" or
            os.environ.get("APP_SHORT_NAME") != "niobiuminvoicing" or
            os.environ.get("AZURE_RESOURCE_GROUP") != group):
        raise ValueError("Recovery admission requires exact reviewed hosted TEST storage")
    export("TEST_ENVIRONMENT", "test")
    export("TEST_STORAGE_ACCOUNT", storage)
    export("TEST_STORAGE_KEY", azure("storage", "account", "keys", "list",
           "--resource-group", group, "--account-name", storage, "--query", "[0].value"), secret=True)


if __name__ == "__main__":
    main()
