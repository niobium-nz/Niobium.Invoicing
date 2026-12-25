"""Release ZIP custody metadata: exact bytes, no live acquisition or rollback by default."""
from dataclasses import dataclass, asdict
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import subprocess
import tempfile
from zipfile import ZipFile, BadZipFile
from uuid import UUID

CONTAINER = "release-custody"
MAX_PACKAGE = 512 * 1024 * 1024
MAX_EXPANDED = 1024 * 1024 * 1024
MAX_ENTRIES = 20000
SCHEMA = 1
# Explicit reviewed ABI: update on incompatible release contracts; never
# derive compatibility from release date or successful health alone.
CONFIGURATION_CONTRACT = 1
SOURCES = re.compile(r"[0-9a-f]{40}")
DIGESTS = re.compile(r"[0-9a-f]{64}")
VERSION = re.compile(r"[0-9][A-Za-z0-9.-]{0,80}")
REQUIRED = {"host.json", "functions.metadata", "worker.config.json"}
FORBIDDEN_NAMES = {".env", ".azure", ".git", "local.settings.json", "secrets.json", "azureProfile.json".lower(),
                   "appsettings.development.json", "testresults", "artifacts"}
FORBIDDEN_SUFFIXES = (".pfx", ".p12", ".pem", ".key", ".sqlite", ".sqlite3", ".trx", ".dmp")


class CustodyError(RuntimeError):
    """Fixed safe diagnostic only; no archive content, credentials or raw provider output."""


def require(condition, label):
    if not condition:
        raise CustodyError(label)


def sha_file(path):
    digest = hashlib.sha256()
    with path.open("rb") as f:
        for block in iter(lambda:f.read(1024*1024), b""):
            digest.update(block)
    return digest.hexdigest()


def inspect_package(path):
    path = Path(path)
    require(path.is_file() and not path.is_symlink(), "expected regular ZIP file")
    before = path.stat()
    require(0 < before.st_size <= MAX_PACKAGE, "ZIP size outside release custody limit")
    try:
        with ZipFile(path) as package:
            entries = package.infolist()
            require(0 < len(entries) <= MAX_ENTRIES, "ZIP entry limit")
            require(sum(e.file_size for e in entries) <= MAX_EXPANDED, "expanded ZIP limit")
            names = set()
            files = set()
            for entry in entries:
                name = entry.filename
                parts = PurePosixPath(name).parts
                folded = name.rstrip("/").casefold()
                require(parts and not name.startswith(("/", "\\")) and "\\" not in name and
                        not re.search(r"[\x00-\x1f:]",name) and all(part not in (".","..") for part in name.rstrip("/").split("/")),
                        "unsafe ZIP entry path")
                require(folded not in names, "duplicate ZIP entry")
                names.add(folded)
                mode = entry.external_attr >> 16
                require(not stat.S_ISLNK(mode) and not entry.flag_bits & 1, "unsupported ZIP link or encrypted entry")
                require(not any(part.casefold() in FORBIDDEN_NAMES or part.casefold().startswith((".env.","appsettings.")) or
                                part.casefold()=="appsettings.json" or part.casefold().endswith(FORBIDDEN_SUFFIXES) for part in parts),
                        "ZIP contains developer configuration, credential-like or test-evidence file")
                if not entry.is_dir():
                    files.add(name)
            require(REQUIRED <= files, "ZIP does not contain the Functions runtime contract")
            for name in REQUIRED:
                item = package.getinfo(name)
                require(0 < item.file_size <= 8 * 1024 * 1024, "invalid Functions manifest size")
                require(isinstance(json.loads(package.read(name)), (dict,list)), "invalid Functions manifest")
            require(package.testzip() is None, "ZIP CRC validation failed")
        digest = sha_file(path)
        after = path.stat()
        require((before.st_dev,before.st_ino,before.st_size,before.st_mtime_ns) ==
                (after.st_dev,after.st_ino,after.st_size,after.st_mtime_ns), "ZIP changed during custody verification")
        return digest,before.st_size
    except CustodyError:
        raise
    except (BadZipFile,OSError,ValueError,RuntimeError,NotImplementedError):
        raise CustodyError("invalid or unreadable release ZIP") from None


@dataclass(frozen=True)
class PackageManifest:
    schema: int
    environment: str
    source: str
    build: str
    wire: int
    privatePersistence: int
    configurationContract: int
    sha256: str
    bytes: int
    run: int
    attempt: int
    capturedUtc: str

    def validate(self):
        require(type(self.schema) is int and self.schema==SCHEMA, "unknown release manifest schema")
        require(self.environment in ("test","prod"), "unknown release tier")
        require(isinstance(self.source,str) and SOURCES.fullmatch(self.source), "invalid release source")
        require(isinstance(self.build,str) and VERSION.fullmatch(self.build), "invalid build version")
        require(type(self.wire) is int and self.wire in (1,2) and type(self.privatePersistence) is int and
                self.privatePersistence==1 and type(self.configurationContract) is int and
                self.configurationContract>0, "invalid wire or configuration ABI")
        require(isinstance(self.sha256,str) and DIGESTS.fullmatch(self.sha256), "invalid release ZIP digest")
        require(type(self.bytes) is int and 0 < self.bytes <= MAX_PACKAGE, "invalid ZIP size")
        require(type(self.run) is int and 0 < self.run < 2**53 and type(self.attempt) is int and
                0 < self.attempt < 10000, "invalid workflow receipt coordinates")
        try:
            parsed=datetime.fromisoformat(self.capturedUtc)
            require(parsed.tzinfo is not None and parsed.utcoffset().total_seconds()==0,"invalid custody timestamp")
        except (TypeError,ValueError,AttributeError):
            raise CustodyError("invalid custody timestamp") from None
        return self

    @property
    def blob(self):
        self.validate()
        return f"packages/{self.source}/{self.sha256}.zip"

    @property
    def manifest_blob(self):
        self.validate()
        return f"manifests/{self.source}/{self.run}-{self.attempt}.json"

    def serialized(self):
        return (json.dumps(asdict(self.validate()),sort_keys=True,separators=(",",":"))+"\n").encode()

    @classmethod
    def read(cls,content):
        try:
            require(isinstance(content,bytes) and 0 < len(content) <= 4096, "invalid release manifest size")
            def unique(pairs):
                result={}
                for key,value in pairs:
                    require(key not in result,"duplicate release manifest field")
                    result[key]=value
                return result
            raw=json.loads(content,object_pairs_hook=unique)
            return cls(**raw).validate()
        except CustodyError:
            raise
        except (TypeError,ValueError,OverflowError):
            raise CustodyError("invalid release manifest") from None

    def verify_file(self,path):
        require(inspect_package(path)==(self.sha256,self.bytes),"release ZIP differs from the verified manifest")


def create_manifest(path,env,wire,configuration=CONFIGURATION_CONTRACT):
    sha,size=inspect_package(path)
    try:
        run,attempt=int(env["GITHUB_RUN_ID"]),int(env["GITHUB_RUN_ATTEMPT"])
        return PackageManifest(SCHEMA,env["AZURE_ENV_NAME"],env["SourceRevisionId"].lower(),env["buildVersion"],
                               wire,1,configuration,sha,size,run,attempt,
                               datetime.now(timezone.utc).isoformat()).validate()
    except (KeyError,ValueError,AttributeError):
        raise CustodyError("missing exact release workflow coordinates") from None


def compatible(current,target):
    current.validate()
    target.validate()
    # Neither this classification nor a manifest is a deployment grant. The
    # trusted GitHub workflow must independently prove both release receipts.
    return (current.environment==target.environment and current.wire==target.wire and
            current.privatePersistence==target.privatePersistence and current.configurationContract==target.configurationContract)


def clean_cli_environment(env):
    # Existing azure/login OIDC session in AZURE_CONFIG_DIR or HOME. No storage
    # connection string, key, SAS, application settings or OAuth secrets passed.
    names={"PATH","HOME","USERPROFILE","AZURE_CONFIG_DIR","LANG","LC_ALL","LC_CTYPE","SYSTEMROOT",
           "SSL_CERT_FILE","REQUESTS_CA_BUNDLE","HTTPS_PROXY","HTTP_PROXY","NO_PROXY"}
    return {name:value for name,value in env.items() if name in names}


class AzureCustody:
    def __init__(self,stage,env,run=subprocess.run):
        require(stage in ("test","prod") and env.get("AZURE_ENV_NAME")==stage and
                env.get("AZURE_RESOURCE_GROUP")==f"rg-niobium-invoicing-{stage}", "wrong release custody target")
        try:
            self.subscription=str(UUID(env.get("AZURE_SUBSCRIPTION_ID","")))
            require(UUID(self.subscription).int,"invalid release subscription")
        except (ValueError,TypeError,AttributeError):
            raise CustodyError("missing or invalid release subscription") from None
        self.account=f"niobiuminvoicingsts{stage}"
        self.stage=stage
        self.env=clean_cli_environment(env)
        self.run=run

    def call(self,*args,allow_failure=False):
        try:
            result=self.run(["az",*args,"--only-show-errors","--output","json"],env=self.env,
                            capture_output=True,timeout=300)
            if result.returncode:
                if allow_failure: return None
                raise CustodyError("Azure custody operation failed")
            return json.loads(result.stdout) if result.stdout else None
        except (OSError,subprocess.TimeoutExpired,ValueError):
            raise CustodyError("Azure custody operation unavailable") from None

    def private_container(self):
        group=f"rg-niobium-invoicing-{self.stage}"
        expected=f"/subscriptions/{self.subscription}/resourceGroups/{group}/providers/Microsoft.Storage/storageAccounts/{self.account}"
        account=self.call("storage","account","show","--resource-group",group,"--name",self.account,"--subscription",self.subscription,"--query","id")
        require(isinstance(account,str) and account.lower()==expected.lower(),"wrong release custody ARM account")
        info=self.call("storage","container","show","--account-name",self.account,
                       "--name",CONTAINER,"--auth-mode","login","--query","{publicAccess:properties.publicAccess}")
        require(isinstance(info,dict) and "publicAccess" in info and info["publicAccess"] in (None,"None"),
                "release custody container is not verified private")

    def blob_args(self,name):
        return ("--account-name",self.account,"--container-name",CONTAINER,"--name",name,"--auth-mode","login")

    def readback(self,name,path,expected_size,expected_digest):
        args=self.blob_args(name)
        metadata=self.call("storage","blob","show",*args,
                           "--query","{size:properties.contentLength,etag:properties.etag}")
        require(isinstance(metadata,dict) and metadata.get("size")==expected_size and
                isinstance(metadata.get("etag"),str) and 0 < expected_size <= MAX_PACKAGE,
                "custody blob metadata differs")
        self.call("storage","blob","download",*args,"--file",str(path),"--no-progress",
                  "--if-match",metadata["etag"],"--start-range","0","--end-range",str(expected_size-1))
        require(path.is_file() and path.stat().st_size==expected_size and sha_file(path)==expected_digest,
                "custody blob byte readback differs")

    def write_once(self,name,path,size,digest,content_type):
        require(path.is_file() and path.stat().st_size==size and sha_file(path)==digest,
                "custody source changed before upload")
        args=self.blob_args(name)
        # A retry is allowed to reuse an already present byte-identical object,
        # never overwrite it. Even ambiguous upload failure requires real readback.
        self.call("storage","blob","upload",*args,"--file",str(path),"--overwrite","false",
                  "--content-type",content_type,allow_failure=True)
        with tempfile.TemporaryDirectory() as directory:
            self.readback(name,Path(directory)/"proof",size,digest)

    def retain(self,manifest,path):
        manifest.validate()
        require(manifest.environment==self.stage,"wrong package manifest tier")
        self.private_container()
        manifest.verify_file(path)
        self.write_once(manifest.blob,Path(path),manifest.bytes,manifest.sha256,"application/zip")
        raw=manifest.serialized()
        with tempfile.TemporaryDirectory() as directory:
            metadata=Path(directory)/"manifest.json"
            metadata.write_bytes(raw)
            self.write_once(manifest.manifest_blob,metadata,len(raw),hashlib.sha256(raw).hexdigest(),"application/json")

    def restore_bytes(self,manifest,target):
        # Caller must first authenticate the selected release receipt and
        # metadata digest against the exact trusted GitHub run/attempt.
        manifest.validate()
        require(manifest.environment==self.stage,"wrong rollback artifact tier")
        self.private_container()
        target=Path(target)
        require(not target.exists(),"rollback download target already exists")
        self.readback(manifest.blob,target,manifest.bytes,manifest.sha256)
        manifest.verify_file(target)

    def load_manifest(self,source,run,attempt,expected_digest):
        require(isinstance(source,str) and SOURCES.fullmatch(source) and type(run) is int and
                0 < run < 2**53 and type(attempt) is int and 0 < attempt < 10000 and
                isinstance(expected_digest,str) and DIGESTS.fullmatch(expected_digest),
                "invalid independently recorded release receipt")
        self.private_container()
        name=f"manifests/{source}/{run}-{attempt}.json"
        meta=self.call("storage","blob","show",*self.blob_args(name),"--query","{size:properties.contentLength}")
        require(isinstance(meta,dict) and type(meta.get("size")) is int and 0<meta["size"]<=4096,
                "invalid custody manifest size")
        with tempfile.TemporaryDirectory() as directory:
            target=Path(directory)/"manifest.json"
            self.readback(name,target,meta["size"],expected_digest)
            result=PackageManifest.read(target.read_bytes())
        require((result.environment,result.source,result.run,result.attempt)==(self.stage,source,run,attempt),
                "custody manifest does not match trusted release coordinates")
        return result
