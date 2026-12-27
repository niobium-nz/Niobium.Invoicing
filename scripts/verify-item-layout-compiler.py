"""Exercise the reviewed compiler with the real local Azd/PowerShell hook and fictional settings only.

Supply independently checked-out predecessor and rejected historical explicit-runtime source, checksum-pinned Linux
azd, the staged workflow's public-module compiler, and a PowerShell directory. No login, cloud
operation, postprovision hook, Azure storage, service invocation or real settings are used.
"""
import argparse
import json
import os
from pathlib import Path
import runpy
import shlex
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
INPUT = "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES"


def add_competing_contributor(work, contributor, alias, layout):
    # Only a disposable source copy is changed; compilation itself must detect this.
    path=work/"infra/main.bicep"
    original=path.read_text()
    anchor=f"var {contributor} = "
    assert original.count(anchor)==1
    preserved="syntheticOriginal"+contributor
    assert preserved not in original
    different="false" if layout=="true" else "true"
    injected=(f"var {contributor} = concat({preserved}, "
              f"[{{ name: '{alias}', value: '{different}' }}])\n"
              f"var {preserved} = ")
    path.write_text(original.replace(anchor,injected))


def check_case(policy, source, explicit, stage, value, compiler, azd, pwsh, *, conflict=None):
    with tempfile.TemporaryDirectory(prefix="iv-proof-") as name:
        outer = Path(name)
        work = outer/"project"
        work.mkdir()
        # Deliberately malformed external configuration must never enter either
        # compiler path through Bicep's normal parent-directory discovery.
        (outer/"bicepconfig.json").write_text("invalid, fictional ancestor")
        shutil.copytree(source/"infra", work/"infra")
        if explicit:
            # Make the obsolete historical explicit template genuinely compile
            # in a disposable fixture without supplying any new environment flag.
            # Its mere presence must be rejected even for a matching value.
            path=work/"infra/main.bicepparam"
            content=path.read_text()
            old="readEnvironmentVariable('USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES')"
            assert content.count(old)==1
            path.write_text(content.replace(old,"'"+value+"'"))
        # The synthetic project has only the real local preprovision hook and no service,
        # signin, cloud endpoints, postprovision hooks or provision action.
        (work/"azure.yaml").write_text(
            "name: niobiuminvoicing\nhooks:\n  preprovision:\n    shell: pwsh\n"
            "    run: ./infra/scripts/SetAppSettings.ps1\n")
        fixture = Path("src/Niobium.Invoicing.Server/profile-environments.json")
        (work/fixture.parent).mkdir(parents=True)
        shutil.copyfile(source/fixture, work/fixture)
        home = work/"home"
        home.mkdir()
        target = work/".azure"/stage
        target.mkdir(parents=True)
        (target.parent/"config.json").write_text('{"version":1,"defaultEnvironment":"dev"}')
        (target/".env").write_text(f'AZURE_ENV_NAME="{stage}"\n')
        (target/"config.json").write_text("{}")
        env = {"HOME":str(home), "PATH":os.pathsep.join((str(pwsh), os.defpath)),
               "AZURE_CONFIG_DIR":str(home/"azure"), "AZD_CONFIG_DIR":str(home/"azd"),
               "AZURE_DEV_COLLECT_TELEMETRY":"no","AZD_CHECK_UPDATE":"false","POWERSHELL_TELEMETRY_OPTOUT":"1",
               "DOTNET_CLI_TELEMETRY_OPTOUT":"1","AZURE_ENV_NAME":stage,
               "APPSETTING_NOTIFICATIONQUEUEOPTIONS__FULLYQUALIFIEDNAMESPACE":"fictional-queue.servicebus.windows.net",
               "APPSETTING_PUBLIC_SAMPLE":"fictional-ordinary","APPSETTING_KV_SECRET":"must-not-compile-kv-fixture",
               "ACTIONS_ID_TOKEN_REQUEST_TOKEN":"must-not-compile-oidc-fixture","CUSTOM_DOMAIN_NAME":"example.invalid"}
        def run(args, selected=env):
            return subprocess.run([str(azd),*args], env=selected, cwd=work, capture_output=True, timeout=90)
        old = Path.cwd()
        try:
            os.chdir(work)
            selected = {"REVIEWED_LAYOUT_COMPILER":str(compiler)}
            with policy["bind_item_layout"](stage,value):
                if conflict and conflict[2]=="before-hook":
                    add_competing_contributor(work,conflict[0],conflict[1],value)
                try:
                    policy["require_compiled_item_layout"](stage,value,selected)
                except SystemExit as exc:
                    if conflict and conflict[2]=="before-hook":
                        assert "reviewed compiled Function App settings contributors" in str(exc)
                        assert not (work/"infra/main.bicepparam.backup").exists()
                        return "competing placement source refused before hook"
                    if not explicit or "predecessor layout contract" not in str(exc):
                        raise
                    assert not (work/"infra/main.bicepparam.backup").exists()
                    return "rejected historical explicit layout refused before hook"
                assert not explicit, "Obsolete selectable layout unexpectedly passed."
                assert not conflict or conflict[2]=="inside-compiler"
                if conflict and conflict[2]=="inside-compiler":
                    # The same source that passed credential-free preflight is changed only
                    # after the real preprovision hook. Prove the actual adapter emits no bytes.
                    try:
                        with policy["provision_layout_compiler"](stage,value,selected) as shim:
                            hook=run(["hooks","run","preprovision","--environment",stage,"--no-prompt"])
                            assert hook.returncode==0
                            add_competing_contributor(work,conflict[0],conflict[1],value)
                            command=shlex.join([shim,"build-params",str(work/"infra/main.bicepparam"),"--stdout"])
                            result=run(["exec","--environment",stage,"--no-prompt","--shell","sh",
                                        command+" > competing-output.json"])
                            assert result.returncode != 0
                            assert b"reviewed compiled Function App settings contributors" in result.stderr
                            assert (work/"competing-output.json").stat().st_size==0
                    except SystemExit as exc:
                        assert "actual verified Azd parameter compilation" in str(exc)
                        return "competing placement source refused by actual compiler, no bytes"
                    raise AssertionError("Unverified actual compiler was accepted.")
                with policy["provision_layout_compiler"](stage,value,selected) as shim:
                    hook = run(["hooks","run","preprovision","--environment",stage,"--no-prompt"])
                    assert hook.returncode == 0, hook.stderr.decode(errors="replace")[-500:]
                    assert (work/"infra/main.bicepparam.backup").is_file()
                    # Azd's exec command applies its selected env to the same exact compiler
                    # protocol as the pinned Azd BuildBicepParam provider. No azd provision is run.
                    args = [shim,"build-params",str(work/"infra/main.bicepparam"),"--stdout"]
                    shell = shlex.join(args)
                    cmd = ["exec","--environment",stage,"--no-prompt","--shell","sh"]
                    result=run([*cmd,shell+" > synthetic-output.json"])
                    assert result.returncode == 0, result.stderr.decode(errors="replace")[-500:]
                    raw=(work/"synthetic-output.json").read_bytes()
                    assert b"must-not-compile" not in raw
                    envelope=json.loads(raw)
                    params=json.loads(envelope["parametersJson"])["parameters"]
                    assert params["environmentName"] == {"value":stage}
                    assert params["customDomainName"] == {"value":"example.invalid"}
                    rows={r["name"]:r["value"] for r in params["appSettings"]["value"]}
                    assert rows == {"PUBLIC_SAMPLE":"fictional-ordinary","KV_SECRET":"",
                                    "NOTIFICATIONQUEUEOPTIONS__FULLYQUALIFIEDNAMESPACE":"fictional-queue.servicebus.windows.net"}, sorted(rows)
                    assert "useBillerScopedItemsForNewInvoices" not in params
                    # Azd normally requests a native local deployment-validation snapshot
                    # and reads/removes its output. Exercise that operation, without an Azure call.
                    argv=[shim,"snapshot",str(work/"infra/main.bicepparam"),"--subscription-id",
                          "11111111-1111-4111-8111-111111111111","--resource-group",
                          "rg-niobium-invoicing-"+stage,"--location","westus2"]
                    validation=run([*cmd,shlex.join(argv)])
                    assert validation.returncode == 0, validation.stderr.decode(errors="replace")[-500:]
                    snapshot=work/"infra/main.snapshot.json"
                    assert snapshot.is_file() and snapshot.stat().st_mode & 0o077 == 0
                    raw_snapshot=snapshot.read_bytes()
                    assert b"must-not-compile" not in raw_snapshot
                    assert isinstance(json.loads(raw_snapshot),dict)
                    snapshot.unlink()
                    crossed=env|{INPUT:"false" if value=="true" else "true"}
                    result=run([*cmd,shell+" > refused-output.json"],crossed)
                    assert result.returncode != 0 and (work/"refused-output.json").stat().st_size==0
            assert not (work/"infra/.reviewed-item-layout").exists()
            return "real hook / compiler output / native snapshot / crossed input refused"
        finally:
            os.chdir(old)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ("predecessor-source","explicit-source","azd","compiler","pwsh-directory"):
        parser.add_argument("--"+name,type=Path,required=True)
    args=parser.parse_args()
    if not __debug__:
        raise SystemExit("Run the proof without Python optimization.")
    staged=ROOT/".github/reviewed-pipelines/deployment_identity.py"
    helper=staged if staged.is_file() else ROOT/"scripts/deployment_identity.py"
    policy=runpy.run_path(str(helper),run_name="_bound_release_compiler")
    azd=args.azd.resolve()
    assert policy["verified_layout_azd"]({"REVIEWED_LAYOUT_AZD":str(azd)}) == str(azd)
    paths=[(args.predecessor_source.resolve(), False), (args.explicit_source.resolve(),True)]
    for source,explicit in paths:
        for stage,value in (("test","true"),("prod","false")):
            result=check_case(policy,source,explicit,stage,value,args.compiler.resolve(),azd,args.pwsh_directory.resolve())
            print("rejected explicit" if explicit else "predecessor",stage,value,result,flush=True)
    # All five unresolved contributors are exercised using actual modified Bicep:
    # one predecessor preflight and that same predecessor's actual adapter after hook.
    for contributor in sorted(policy["LAYOUT_CONTRIBUTOR_SHA256"]):
        for source,explicit,mode,alias,stage in (
            (paths[0][0],False,"before-hook","BillingOptions__UseBillerScopedItemsForNewInvoices","test"),
            (paths[0][0],False,"inside-compiler","kv_billingoptions:USEBILLERSCOPEDITEMSFORNEWINVOICES","prod")):
            result=check_case(policy,source,explicit,stage,"true" if stage=="test" else "false",args.compiler.resolve(),azd,
                              args.pwsh_directory.resolve(),conflict=(contributor,alias,mode))
            print(contributor,mode,result,flush=True)


if __name__=="__main__":
    main()
