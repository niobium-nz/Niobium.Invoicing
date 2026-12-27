"""Synthetic ZIPs and mocked login-only Azure operations; no live service."""
from dataclasses import replace
from pathlib import Path
import json
import subprocess
import tempfile
import unittest
from zipfile import ZipFile, ZipInfo
from unittest.mock import Mock,patch
from uuid import uuid4
import stat
import struct

import release_custody as c


def make_archive(path,extra=(),required=True,include_application=True):
    with ZipFile(path,"w") as archive:
        if required:
            archive.writestr("host.json",json.dumps({"version":"2.0","extensions":{"http":{"routePrefix":""}}}))
            archive.writestr("functions.metadata",json.dumps([{"name":"DeploymentInfo","scriptFile":c.WORKER_DLL,
                "entryPoint":c.WORKER+".DeploymentInfo.Run","bindings":[{"type":"httpTrigger","name":"request","route":"health","methods":["get"],"authLevel":"Anonymous","direction":"In"}]}]))
            if include_application:
                archive.writestr("application-release-contract.json",json.dumps({"schema":1,"functions":[{
                    "name":"DeploymentInfo","classification":"health","authority":"public-health","semanticsVersion":1,"manualContract":"fictional health","parameterBindings":[{"name":"request","type":"Synthetic.HttpRequest","binding":"http-request","alias":None,"nullable":"NotNull","hasDefault":False}],"request":[],"response":[]}],
                    "models":[{"id":"queue-published:Fictional","serializer":"queue-published","options":{"caseInsensitive":True},"shape":{"type":"object"}}],
                    "outbound":[{"name":"FictionalNotification","authority":"synthetic","semanticsVersion":1,"model":"queue-published:Fictional","queue":"fictional","contentType":"application/json","messageType":"Fictional, Synthetic","identityMapping":"fictional ID","destinationPolicy":"fictional destination","channel":"fictional","envelope":{"body":"fictional JSON"},"representativeSha256":"a"*64}],
                    "dependencies":[{"name":"Synthetic.Shared","version":"1.0","informationalVersion":"1.0"}]}))
            archive.writestr("worker.config.json",json.dumps({"description":{"language":"dotnet-isolated","defaultExecutablePath":"dotnet","defaultWorkerPath":c.WORKER_DLL}}))
            archive.writestr(c.WORKER+".runtimeconfig.json",json.dumps({"runtimeOptions":{"tfm":"net10.0"}}))
            archive.writestr(c.WORKER+".deps.json",json.dumps({"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/linux-x64"}}))
            fake=bytearray(128); fake[:2]=b"MZ"; struct.pack_into("<I",fake,0x3c,64); fake[64:68]=b"PE\0\0"; struct.pack_into("<H",fake,68,0xfd1d)
            archive.writestr(c.WORKER_DLL,bytes(fake))
        for name,contents in extra:
            archive.writestr(name,contents)


SUBSCRIPTION=str(uuid4())
TENANT=str(uuid4())
FUNCTION=f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-invoicing-test/providers/Microsoft.Web/sites/niobiuminvoicing-func-test"


def env(stage="test", layout="true"):
    return {"AZURE_ENV_NAME":stage,"AZURE_RESOURCE_GROUP":"rg-niobium-invoicing-"+stage,"AZURE_SUBSCRIPTION_ID":SUBSCRIPTION,"AZURE_TENANT_ID":TENANT,
            "USE_BILLER_SCOPED_ITEMS_FOR_NEW_INVOICES":layout,
            "SourceRevisionId":"a"*40,"REVIEWED_RELEASE_PUBLISHER_SHA":"b"*40,"APPSETTING_SERVICE_VERSION":"5.0.1","GITHUB_RUN_ID":"123","GITHUB_RUN_ATTEMPT":"2",
            "AZURE_STORAGE_KEY":"not-a-real-key","MCP_OAUTH_CLIENT_SECRET":"synthetic-never-forward",
            "HOME":"/tmp/synthetic"}


def immutable_metadata(module, source, publisher, run, attempt, storage="1"):
    identity=(source,publisher,run,attempt)
    return identity+(storage,) if hasattr(module,"RESTORED_STORAGE_CONTRACT") else identity


class ReleaseCustodyTests(unittest.TestCase):
    def setUp(self):
        # Mock only the trusted metadata-reader boundary for fake transport
        # ZIP fixtures. Separate negative and actual published artifact proofs
        # exercise the actual non-executing reader.
        self.real_reader=c.read_worker_metadata
        self.patch=patch.object(c,"read_worker_metadata",return_value=immutable_metadata(c,"a"*40,"b"*40,"123","2"))
        self.reader=self.patch.start()
        self.addCleanup(self.patch.stop)

    def test_structural_decoy_and_wrong_assembly_provenance_are_rejected(self):
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"decoy.zip"; make_archive(path)
            self.reader.return_value=immutable_metadata(c,"a"*40,"b"*40,"123","3")
            with self.assertRaisesRegex(c.CustodyError,"assembly metadata differs"):
                c.create_manifest(path,env(),2)
            # Even when all manifests and PE header look plausible, a real
            # metadata reader cannot certify this deliberately fake DLL.
            self.reader.side_effect=self.real_reader
            with self.assertRaisesRegex(c.CustodyError,"assembly metadata could not be verified"):
                c.create_manifest(path,env(),2)

    def test_manifest_roundtrips_exact_archive_and_coordinates(self):
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip"
            make_archive(path)
            saved=c.create_manifest(path,env(),2)
            self.assertEqual(saved,c.PackageManifest.read(saved.serialized()))
            self.assertEqual(saved.blob,f"packages/{'a'*40}/{saved.sha256}.zip")
            self.assertEqual(saved.manifest_blob,f"manifests/{'a'*40}/123-2.json")
            saved.verify_file(path)
            make_archive(path,[("changed.dll",b"changed")])
            with self.assertRaises(c.CustodyError):
                saved.verify_file(path)

    def test_reject_unsafe_or_non_runtime_zip(self):
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip"
            for bad in ("../escape","absolute/../escape","/absolute","C:/escape","name\\other","local.settings.json",
                        ".azure/config.json","keys/a.pfx","appsettings.json","testresults/fixture.json",".env.local",
                        "HOST.JSON","ignored/notes.pem"):
                with self.subTest(bad=bad):
                    make_archive(path,[(bad,b"fictional")])
                    with self.assertRaises(c.CustodyError):
                        c.inspect_package(path)
            link=ZipInfo("link")
            link.create_system=3
            link.external_attr=stat.S_IFLNK<<16
            make_archive(path,[(link,b"file")])
            with self.assertRaises(c.CustodyError):
                c.inspect_package(path)
            make_archive(path,required=False,extra=[("arbitrary",b"fictional")])
            with self.assertRaises(c.CustodyError):
                c.inspect_package(path)

    def test_manifest_never_treats_compatible_as_authorized(self):
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip";make_archive(path)
            current=c.create_manifest(path,env(),2)
            self.assertTrue(c.compatible(current,replace(current,source="b"*40)))
            for target in (replace(current,wire=1),replace(current,environment="prod",itemLayout="legacy-write"),
                           replace(current,configurationContract=c.CONFIGURATION_CONTRACT+1),replace(current,storageContract=2,itemLayout="legacy-write"),
                           replace(current,oauthContract=c.OAUTH_CONTRACT+1)):
                self.assertFalse(c.compatible(current,target))
            if hasattr(c,"RESTORED_STORAGE_CONTRACT"):
                with self.assertRaises(c.CustodyError): c.compatible(current,replace(current,itemLayout="legacy-write"))
            else:
                self.assertFalse(c.compatible(current,replace(current,itemLayout="legacy-write")))
            for bad in (replace(current,source="../index"),replace(current,sha256="x"*64),
                        replace(current,bytes=-1),replace(current,schema=True)):
                with self.assertRaises(c.CustodyError):
                    bad.validate()
            with self.assertRaises(c.CustodyError):
                c.PackageManifest.read(current.serialized().replace(b'"wire":2',b'"wire":1,"wire":2'))

    def test_private_custody_reuses_only_exact_byte_identical_object(self):
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip";make_archive(path);saved=c.create_manifest(path,env(),2)
            blobs={}
            commands=[]
            def run(command,**kwargs):
                commands.append(command)
                self.assertNotIn("AZURE_STORAGE_KEY",kwargs["env"])
                self.assertNotIn("MCP_OAUTH_CLIENT_SECRET",kwargs["env"])
                self.assertNotIn("--account-key",command)
                if command[1:3]==["account","show"]:
                    return subprocess.CompletedProcess(command,0,json.dumps({"id":SUBSCRIPTION,"tenant":TENANT}).encode())
                if command[1:3]==["resource","show"]:
                    return subprocess.CompletedProcess(command,0,json.dumps({"id":FUNCTION,"package":"https://niobiuminvoicingststest.blob.core.windows.net/app-package-synthetic"}).encode())
                if command[1:4]==["storage","account","show"]:
                    return subprocess.CompletedProcess(command,0,json.dumps(f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-invoicing-test/providers/Microsoft.Storage/storageAccounts/niobiuminvoicingststest").encode())
                self.assertEqual("login",command[command.index("--auth-mode")+1])
                self.assertEqual("niobiuminvoicingststest",command[command.index("--account-name")+1])
                if command[1:4]==["storage","container","show"]:
                    return subprocess.CompletedProcess(command,0,b'{"publicAccess":null}')
                name=command[command.index("--name")+1]
                if command[1:4]==["storage","blob","upload"]:
                    self.assertEqual("false",command[command.index("--overwrite")+1])
                    self.assertEqual("block",command[command.index("--type")+1])
                    self.assertEqual("*",command[command.index("--if-none-match")+1])
                    if name in blobs:
                        return subprocess.CompletedProcess(command,1,b"",b"synthetic duplicate")
                    blobs[name]=Path(command[command.index("--file")+1]).read_bytes()
                    return subprocess.CompletedProcess(command,0,b"{}")
                if command[1:4]==["storage","blob","show"]:
                    return subprocess.CompletedProcess(command,0,json.dumps(dict(size=len(blobs[name]),etag='"v1"')).encode())
                if command[1:4]==["storage","blob","download"]:
                    self.assertEqual('"v1"',command[command.index("--if-match")+1])
                    self.assertEqual(str(len(blobs[name])-1),command[command.index("--end-range")+1])
                    Path(command[command.index("--file")+1]).write_bytes(blobs[name])
                    return subprocess.CompletedProcess(command,0,b"{}")
                self.fail("unexpected Azure operation")
            custody=c.AzureCustody("test",env(),run=run)
            intent_path=Path(root)/"intent.json";intent_path.write_bytes(b'{"status":"intent"}')
            intent_name="synthetic/intent.json"
            intent_digest=c.sha_file(intent_path)
            custody.create_once(intent_name,intent_path,intent_path.stat().st_size,intent_digest,"application/json")
            with self.assertRaisesRegex(c.CustodyError,"operation failed"):
                custody.create_once(intent_name,intent_path,intent_path.stat().st_size,intent_digest,"application/json")
            self.assertEqual(blobs.pop(intent_name),intent_path.read_bytes())
            custody.retain(saved,path)
            custody.retain(saved,path)
            self.assertEqual({saved.blob,saved.manifest_blob},blobs.keys())
            loaded=custody.load_manifest(saved.source,saved.run,saved.attempt,c.hashlib.sha256(saved.serialized()).hexdigest())
            self.assertEqual(saved,loaded)
            restored=Path(root)/"restore.zip";custody.restore_bytes(loaded,restored)
            self.assertEqual(path.read_bytes(),restored.read_bytes())
            blobs[saved.blob]=b"X"*saved.bytes
            with self.assertRaisesRegex(c.CustodyError,"readback"):
                custody.retain(saved,path)
            self.assertFalse(any("delete" in command or "set" in command for command in commands))

    def test_receipt_is_digest_only_and_cannot_be_overwritten(self):
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip"
            make_archive(path)
            manifest=c.create_manifest(path,env(),2)
            receipt=c.write_receipt(manifest,env() | {"RUNNER_TEMP":root})
            data=json.loads(receipt.read_text())
            self.assertEqual(manifest.sha256,data["packageSha256"])
            self.assertEqual(c.hashlib.sha256(manifest.serialized()).hexdigest(),data["manifestSha256"])
            self.assertEqual(manifest.source,data["source"])
            self.assertNotIn("synthetic runtime",receipt.read_text())
            self.assertNotIn("capturedUtc",data)
            self.assertNotIn("AZURE_STORAGE_KEY",receipt.read_text())
            with self.assertRaises(FileExistsError):
                c.write_receipt(manifest,env() | {"RUNNER_TEMP":root})

    def test_active_container_collision_refused_without_blob_write(self):
        result=lambda value: subprocess.CompletedProcess([],0,json.dumps(value).encode(),b"")
        run=Mock(side_effect=[
            result({"id":SUBSCRIPTION,"tenant":TENANT}),
            result(f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-invoicing-test/providers/Microsoft.Storage/storageAccounts/niobiuminvoicingststest"),
            result({"publicAccess":None}),
            result({"id":FUNCTION,"package":"https://niobiuminvoicingststest.blob.core.windows.net/release-custody"}),
        ])
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip"
            make_archive(path)
            manifest=c.create_manifest(path,env(),2)
            with self.assertRaisesRegex(c.CustodyError,"not independently distinct"):
                c.AzureCustody("test",env(),run=run).retain(manifest,path)
            self.assertEqual(4,run.call_count)

    def test_unknown_or_public_container_and_wrong_tier_refuse_before_upload(self):
        run=Mock(side_effect=[subprocess.CompletedProcess([],0,json.dumps({"id":SUBSCRIPTION,"tenant":TENANT}).encode()),
                              subprocess.CompletedProcess([],0,json.dumps(f"/subscriptions/{SUBSCRIPTION}/resourceGroups/rg-niobium-invoicing-test/providers/Microsoft.Storage/storageAccounts/niobiuminvoicingststest").encode()),
                              subprocess.CompletedProcess([],0,b'{"publicAccess":"Blob"}')])
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"package.zip";make_archive(path);saved=c.create_manifest(path,env(),2)
            custody=c.AzureCustody("test",env(),run=run)
            with self.assertRaises(c.CustodyError):
                custody.retain(saved,path)
            self.assertEqual(3,run.call_count)
            with self.assertRaises(c.CustodyError):
                c.AzureCustody("prod",env(),run=run)
            with self.assertRaises(c.CustodyError):
                custody.retain(replace(saved,environment="prod"),path)
            self.assertEqual(3,run.call_count)

class OwnedCommandCustodyTests(unittest.TestCase):
    """Pure canonical descriptor regression, including the reviewed inert successor."""

    def exact_parser(self):
        import hashlib
        import importlib.util
        import sys
        root = Path(__file__).resolve().parents[1]
        relative = ".github/reviewed-pipelines/protected/scripts/release_custody.py"
        staged = root / relative
        if not staged.exists():
            # After exact one-use activation, the same test exercises the active helper.
            return c, None
        raw = staged.read_bytes()
        def blob(data):
            return hashlib.sha1(b"blob "+str(len(data)).encode("ascii")+b"\0"+data).hexdigest()
        manifest = json.loads((root / ".github/reviewed-pipelines/activation.json").read_text(encoding="utf-8"))
        self.assertEqual(manifest["schema"],1)
        self.assertIn({"path":"scripts/release_custody.py","staged":relative,"sha":blob(raw)},manifest["replacements"])
        self.assertEqual(manifest["base"]["scripts/release_custody.py"],blob((root/"scripts/release_custody.py").read_bytes()))
        # The exact reviewed staging file is imported within this existing
        # credential-free test. No Azure methods or CLI are invoked.
        name = "_exact_staged_owned_command_custody"
        spec = importlib.util.spec_from_file_location(name,staged)
        self.assertIsNotNone(spec)
        module = importlib.util.module_from_spec(spec)
        sys.modules[name] = module
        self.addCleanup(sys.modules.pop,name,None)
        spec.loader.exec_module(module)
        return module,c

    def test_owned_command_codec_is_explicit_strict_and_request_only(self):
        import copy
        module,previous = self.exact_parser()
        with tempfile.TemporaryDirectory() as root:
            path=Path(root)/"fictional.zip"
            make_archive(path)
            with ZipFile(path) as artifact:
                host=json.loads(artifact.read("host.json"))
                metadata=json.loads(artifact.read("functions.metadata"))
                descriptor=json.loads(artifact.read("application-release-contract.json"))
        def digest(parser,meta,desc):
            return parser.canonical_contract(json.dumps(meta).encode(),json.dumps(desc).encode(),json.dumps(host).encode())
        original=digest(module,metadata,descriptor)
        if previous is not None:
            self.assertEqual(original,digest(previous,metadata,descriptor))
        meta=copy.deepcopy(metadata)
        meta.append({"name":"FictionalOwnedCommand","scriptFile":module.WORKER_DLL,
                     "entryPoint":"Fictional.Command.Run","bindings":[{"type":"httpTrigger","name":"request",
                     "route":"fictional/command","methods":["post"],"authLevel":"Anonymous","direction":"In"}]})
        desc=copy.deepcopy(descriptor)
        cmd="owned-command:Fictional.Command"
        receipt="owned-response:Fictional.Receipt"
        desc["models"] += [
            {"id":cmd,"serializer":"owned-command","options":{"allowDuplicateProperties":False,"propertyNameCaseInsensitive":False,
             "unmappedMemberHandling":"Disallow","maxDepth":8},"shape":{"type":"object","properties":{"details":{"type":"object"}}}},
            {"id":receipt,"serializer":"owned-response","options":{"caseInsensitive":True},"shape":{"type":"object"}}]
        desc["functions"].append({"name":"FictionalOwnedCommand","classification":"application-json",
            "authority":"registered-application-owned","semanticsVersion":1,"manualContract":"fictional owned command",
            "parameterBindings":[{"name":"request","type":"Synthetic.HttpRequest","binding":"http-request","alias":None,
            "nullable":"NotNull","hasDefault":False}],"request":[cmd],"response":[receipt]})
        actual=digest(module,meta,desc)
        self.assertNotEqual(original,actual)
        self.assertEqual(actual,digest(module,meta,desc))
        if previous is not None:
            # Owned-command is already part of the active reviewed contract.
            # An unrelated staged custody helper must preserve that codec
            # and its exact canonical digest, not reassert its old upgrade.
            self.assertEqual(actual,digest(previous,meta,desc))
        bad=[]
        copy_doc=copy.deepcopy(desc); copy_doc["models"][1]["serializer"]="unknown-command"; bad.append((meta,copy_doc))
        for key,value in (("allowDuplicateProperties",True),("propertyNameCaseInsensitive",True),
                          ("maxDepth",64),("unmappedMemberHandling","Skip")):
            copy_doc=copy.deepcopy(desc); copy_doc["models"][1]["options"][key]=value; bad.append((meta,copy_doc))
        copy_doc=copy.deepcopy(desc); copy_doc["functions"][1]["request"]=[receipt]; copy_doc["functions"][1]["response"]=[cmd]; bad.append((meta,copy_doc))
        copy_doc=copy.deepcopy(desc); copy_doc["functions"][1]["authority"]="public-health"; bad.append((meta,copy_doc))
        copy_doc=copy.deepcopy(desc); copy_doc["functions"][1]["response"]=[]; bad.append((meta,copy_doc))
        copy_meta=copy.deepcopy(meta); copy_meta[1]["bindings"][0]["methods"]=["get"]; bad.append((copy_meta,desc))
        copy_doc=copy.deepcopy(desc); copy_doc["functions"][1]["request"]=[cmd,receipt]; bad.append((meta,copy_doc))
        parsers=[("selected",module)]
        if previous is not None:
            parsers.append(("active-predecessor",previous))
        for label,parser in parsers:
            for index,(candidate_metadata,candidate_descriptor) in enumerate(bad):
                with self.subTest(parser=label,case=index),self.assertRaises(parser.CustodyError):
                    digest(parser,candidate_metadata,candidate_descriptor)

