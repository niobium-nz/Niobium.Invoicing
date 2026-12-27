"""Compile the ordinary layout matrix with real Azd, PowerShell and Bicep in isolation."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
SETTING = "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES"
PARAMETER = "useBillerScopedItemsForNewInvoices"
PROJECT = (
    "azure.yaml", "src/Niobium.Invoicing.Server/profile-environments.json",
    "infra/scripts/SetAppSettings.ps1", "infra/main.bicepparam", "infra/abbreviations.json",
    *(str(path.relative_to(ROOT)) for path in (ROOT / "infra").glob("*.bicep")),
)


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def run(command, cwd, env):
    # Never print the generated parameters, environment or arbitrary tool output.
    return subprocess.run(command, cwd=cwd, env=env, timeout=180, text=True,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE)


def project(folder):
    for item in PROJECT:
        (folder / item).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / item, folder / item)


def verify_template(folder, env):
    project(folder)
    result = run(["bicep", "build", "infra/main.bicep", "--stdout"], folder, env)
    require(result.returncode == 0, "Bicep build or public module restore failed")
    layout = json.loads(result.stdout)["parameters"][PARAMETER]
    require(layout["type"] == "bool" and "defaultValue" not in layout,
            "The cloud template must require an explicit Boolean")


def verify_case(folder, clean, stage, value, scenario):
    project(folder)
    selected = folder / ".azure" / stage
    selected.mkdir(parents=True)
    (selected.parent / "config.json").write_text(json.dumps({"version": 1, "defaultEnvironment": stage}))
    entries = [f'AZURE_ENV_NAME="{stage}"']
    if scenario == "shadow":
        opposite = "false" if value == "true" else "true"
        entries.append(f'{SETTING}="{opposite}"')
    (selected / ".env").write_text("\n".join(entries) + "\n", encoding="ascii")
    env = clean | {"AZURE_ENV_NAME": stage, "APPSETTING_TEST_SAMPLE": "example",
                   "APPSETTING_KV_TEST_SAMPLE": "fictional-sentinel"}
    if scenario != "missing":
        env[SETTING] = value
    if scenario != "unbound":
        tier = ("prod" if stage == "test" else "test") if scenario == "crossed" else stage
        (folder / "infra/.reviewed-item-layout").write_text(f"{tier}:{value}", encoding="ascii")

    hook = run(["azd", "hooks", "run", "preprovision", "--environment", stage, "--no-prompt"], folder, env)
    require(hook.returncode == 0, "Synthetic preprovision hook failed")
    result = run(["azd", "exec", "--environment", stage, "--no-prompt",
                  "bicep build-params infra/main.bicepparam --no-restore --outfile result.json"], folder, env)
    output = folder / "result.json"
    if scenario != "normal":
        require(result.returncode != 0 and not output.exists(), "Expected compilation refusal")
        diagnostics = result.stdout + result.stderr
        if scenario == "missing":
            require("BCP" in diagnostics and SETTING in diagnostics, "Expected missing layout input")
        elif scenario == "unbound":
            require("BCP091" in diagnostics and ".reviewed-item-layout" in diagnostics, "Expected missing binding")
        else:
            require("BCP338" in diagnostics and "Ordinary invoice item placement differs" in diagnostics,
                    "Expected selection mismatch")
        return

    require(result.returncode == 0, "Expected successful parameter compilation")
    content = output.read_text()
    params = json.loads(content)["parameters"]
    require(params["environmentName"]["value"] == stage, "Incorrect target")
    require(params[PARAMETER]["value"] is (value == "true"), "Incorrect layout")
    settings = params["appSettings"]["value"]
    require(len(settings) == 2 and {item["name"]: item["value"] for item in settings}
            == {"TEST_SAMPLE": "example", "KV_TEST_SAMPLE": ""} and "fictional-sentinel" not in content,
            "Generated settings failed reference-only check")


def main():
    with tempfile.TemporaryDirectory() as temporary:
        base = Path(temporary)
        home = base / "home"
        home.mkdir()
        clean = {key: os.environ[key] for key in (
            "PATH", "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy",
            "SSL_CERT_FILE", "LANG") if key in os.environ}
        clean.update(HOME=str(home), AZD_CONFIG_DIR=str(home / "azd"), AZURE_CONFIG_DIR=str(home / "azure"),
                     DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(home / "bundle"), AZURE_DEV_COLLECT_TELEMETRY="no",
                     DOTNET_CLI_TELEMETRY_OPTOUT="1", POWERSHELL_TELEMETRY_OPTOUT="1")
        verify_template(base / "template", clean)
        for stage in ("test", "prod"):
            cases = [(flag, scenario) for flag in ("true", "false") for scenario in ("normal", "shadow")]
            cases += [("false", "missing"), ("true", "crossed"), ("false", "unbound"), ("TRUE", "invalid")]
            for value, scenario in cases:
                name = f"{stage}-{value}-{scenario}"
                print(f"Checking {name}", flush=True)
                verify_case(base / name, clean, stage, value, scenario)
        print("Required template input and all ordinary layout compiler cases passed.")


if __name__ == "__main__":
    main()
