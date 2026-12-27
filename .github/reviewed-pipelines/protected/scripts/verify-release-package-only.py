"""Credential-free, hosted proof of the actual staged Azd package command.

This does not invoke publish(), Azure login/provision/deploy, read cloud data,
or upload a worker. All environment and receipt identifiers are fictional or
the current public CI run and immutable source SHA.
"""
import importlib.util
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

from release_custody import CustodyError, create_manifest

SOURCE = re.compile(r"[a-f0-9]{40}")
FORBIDDEN = ("USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES", "MCP_OAUTH_CLIENT_SECRET", "APPSETTING_SYNTHETIC_SENTINEL", "AZURE_SUBSCRIPTION_ID",
             "AZURE_CLIENT_SECRET", "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "GITHUB_TOKEN")
SENTINEL = "fictional-release-package-must-not-inherit"
DEV_GROUP = "rg-fictional-azd-package-dev"
DEV_SUB = "11111111-1111-4111-8111-111111111111"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def make_wrapper(real_dotnet, evidence):
    # Only record command class and boolean presence/mismatch. Neither
    # raw environment values nor actual credential-like input are logged.
    return f"""#!{sys.executable}
import json,os,sys
from pathlib import Path
command=sys.argv[1] if len(sys.argv)>1 and sys.argv[1] in ("test","publish") else "other"
pipe=os.environ.get("TESTINGPLATFORM_PIPE_DIRECTORY")
pipe_private=bool(pipe and Path(pipe).is_dir() and len(os.fsencode(Path(pipe)/("0"*32)))<=103
                  and (os.stat(pipe).st_mode & 0o077)==0)
record={{"command":command,
  "shortPrivatePipe":pipe_private,
  "forbidden":any(name in os.environ for name in {FORBIDDEN!r}),
  "fictionalDevEnvironment":os.environ.get("AZURE_ENV_NAME")=="dev",
  "fictionalDevGroup":os.environ.get("AZURE_RESOURCE_GROUP")=={DEV_GROUP!r},
  "fictionalDevSubscription":os.environ.get("AZURE_SUBSCRIPTION_ID")=={DEV_SUB!r},
  "fictionalSecret":any({SENTINEL!r}==value for value in os.environ.values())}}
with Path({str(evidence)!r}).open("a",encoding="utf-8") as f: f.write(json.dumps(record)+"\\n")
os.execv({real_dotnet!r},[{real_dotnet!r},*sys.argv[1:]])
"""


def validate_observed(observed, require_pipe=False):
    require(any(row["command"] == "test" for row in observed) and any(row["command"] == "publish" for row in observed),
            "Actual prepackage test and package publisher were not observed")
    require(not any(row["forbidden"] or row["fictionalDevEnvironment"] or row["fictionalDevGroup"] or row["fictionalDevSubscription"] or row["fictionalSecret"]
                    for row in observed), "Azd child process inherited a forbidden credential or tracked dev environment")
    if require_pipe:
        require(all(row["shortPrivatePipe"] for row in observed if row["command"] in ("test", "publish")),
                "Actual test/package child did not inherit its short private testing-platform pipe directory")


def main():
    env = os.environ.copy()
    source = env.get("GITHUB_SHA", "")
    require(env.get("GITHUB_ACTIONS") == "true" and env.get("GITHUB_REPOSITORY") == "niobium-nz/Niobium.Invoicing"
            and bool(SOURCE.fullmatch(source)), "This proof requires an exact public hosted source revision")
    require(Path(env["GITHUB_WORKSPACE"]).resolve() == Path.cwd().resolve(),
            "Run only inside the disposable exact GitHub hosted checkout")
    actual = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    require(actual == source, "Checked-out package source differs from the exact workflow head")
    real_dotnet = shutil.which("dotnet")
    real_azd = shutil.which("azd")
    require(real_dotnet and real_azd, "Public hosted .NET and Azd tools are required")
    # Source checkout is disposable. Preserve the pattern of a tracked dev
    # environment but replace it completely with fictional metadata before
    # invoking Azd. No actual local developer or cloud values are accessed.
    configuration = Path(".azure")
    require(not configuration.is_symlink(), "Unexpected Azd configuration path")
    if configuration.exists():
        shutil.rmtree(configuration)
    (configuration / "dev").mkdir(parents=True)
    (configuration / "config.json").write_text(json.dumps({"version": 1, "defaultEnvironment": "dev"}))
    (configuration / "dev" / "config.json").write_text("{}")
    (configuration / "dev" / ".env").write_text(
        f'AZURE_ENV_NAME="dev"\nAZURE_RESOURCE_GROUP="{DEV_GROUP}"\nAZURE_SUBSCRIPTION_ID="{DEV_SUB}"\n')
    publisher_path = Path(".github/reviewed-pipelines/deployment_identity.py")
    if not publisher_path.is_file():
        publisher_path = Path("scripts/deployment_identity.py")
    require(publisher_path.is_file(), "Missing exact reviewed publisher source")
    spec = importlib.util.spec_from_file_location("reviewed_publisher", publisher_path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    proof_root = Path(env["RUNNER_TEMP"])
    report = Path("artifacts/release-package-only-proof.json")
    with tempfile.TemporaryDirectory(prefix="synthetic-package-contract-", dir=proof_root) as directory:
        root = Path(directory)
        wrapper_dir = root / "wrapper"
        wrapper_dir.mkdir()
        evidence = root / "dotnet-child-evidence.jsonl"
        wrapper = wrapper_dir / "dotnet"
        wrapper.write_text(make_wrapper(real_dotnet, evidence))
        wrapper.chmod(0o700)
        coordinates = dict(env, PATH=str(wrapper_dir) + os.pathsep + env["PATH"],
                           AZURE_ENV_NAME="test", SourceRevisionId=source,
                           REVIEWED_RELEASE_PUBLISHER_SHA="d"*40,
                           BUILD_BUILDNUMBER="2.0.123", APPSETTING_SERVICE_VERSION="2.0.123",
                           USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES="true", MCP_OAUTH_CLIENT_SECRET=SENTINEL, APPSETTING_SYNTHETIC_SENTINEL=SENTINEL,
                           AZURE_CLIENT_SECRET=SENTINEL, ACTIONS_ID_TOKEN_REQUEST_TOKEN=SENTINEL,
                           GITHUB_TOKEN=SENTINEL,
                           AZURE_SUBSCRIPTION_ID="22222222-2222-4222-8222-222222222222")
        # A package needs no Azure credential, OIDC or actual service setting.
        with module.clean_build_environment(coordinates, root) as clean:
            require(all(key not in clean for key in FORBIDDEN), "Build environment inherited prohibited credential/settings")
            require(all(value != SENTINEL for value in clean.values()), "Fictional secret entered the clean environment")
            package = root / "niobiuminvoicing.zip"
            subprocess.run([real_azd, "package", "niobiuminvoicing", "--environment", "test", "--output-path", str(package), "--no-prompt"],
                           check=True, env=clean, timeout=1200)
            require(evidence.is_file() and evidence.stat().st_size <= 256*1024, "Missing bounded actual child proof")
            observed = [json.loads(row) for row in evidence.read_text().splitlines()]
            validate_observed(observed, require_pipe=True)
            wire = module.manifest_version()
            manifest = create_manifest(package, coordinates, wire)
            wrong = coordinates | {"GITHUB_RUN_ATTEMPT": str(int(coordinates["GITHUB_RUN_ATTEMPT"])+1)}
            try:
                create_manifest(package, wrong, wire)
            except CustodyError as error:
                require(str(error) == "worker immutable assembly metadata differs from selected release",
                        "Wrong-attempt test failed for an unrelated reason")
            else:
                raise ValueError("Actual ZIP unexpectedly accepted a mismatched attempt")
            manifest.verify_file(package)
            # Both old and restored artifacts are independently classified by
            # immutable PE metadata, not by runner layout input.
            require(manifest.storageContract in (1,2),"Unknown compiled invoice storage contract")
            require(manifest.itemLayout==("legacy-write" if manifest.storageContract==2 else "biller-scoped-write"),
                    "TEST package does not match its compiled storage contract")
            version = subprocess.check_output([real_azd, "version"], env=clean, text=True, timeout=30).strip()
            require(len(version) <= 512, "Unexpected Azd version response")
            sdk = subprocess.check_output([real_dotnet, "--version"], env=clean, text=True, timeout=30).strip()
            require(bool(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?", sdk)), "Unexpected .NET SDK version response")
            report.parent.mkdir(parents=True, exist_ok=True)
            report.write_text(json.dumps({"source": source, "publisherPath": str(publisher_path), "azdVersion": version, "dotnetVersion": sdk,
                                          "syntheticManifest": json.loads(manifest.serialized()),
                                          "observedLocalTestAndPublish": True,
                                          "fictionalSecretsOrDeveloperSettingsInherited": False,
                                          "wrongAttemptRejected": True, "privateShortTestPipeVerified": True}, indent=2))
            print("Actual synthetic Azd package, immutable metadata and wrong-attempt rejection verified.")


if __name__ == "__main__":
    main()
