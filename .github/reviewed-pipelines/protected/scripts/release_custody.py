"""Release ZIP custody metadata: exact bytes, no live acquisition or rollback by default."""
from dataclasses import dataclass, asdict
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import struct
import subprocess
import tempfile
from zipfile import ZipFile, BadZipFile
from uuid import UUID

CONTAINER = "release-custody"
MAX_PACKAGE = 512 * 1024 * 1024
MAX_EXPANDED = 1024 * 1024 * 1024
MAX_ENTRIES = 20000
SCHEMA = 2
LEGACY_SCHEMA = 1
APPLICATION_CONTRACT_SCHEMA = 1
APPLICATION_DESCRIPTOR = 'application-release-contract.json'
APPLICATION_FIELDS = {'applicationContractSchema', 'applicationContractSha256'}
# Explicit reviewed ABI: update on incompatible release contracts; never
# derive compatibility from release date or successful health alone.
CONFIGURATION_CONTRACT = 2  # optional typed signed TEST client registry
STORAGE_CONTRACT = 1  # historical writer; keep exact legacy manifest behavior
RESTORED_STORAGE_CONTRACT = 2  # immutable compiled global invoice-ID admission and original fresh item layout
SUPPORTED_STORAGE_CONTRACTS = (STORAGE_CONTRACT, RESTORED_STORAGE_CONTRACT)
OAUTH_CONTRACT = 2    # static plus signed TEST client and version-4 assertion replay rows; older binaries are not a rollback target
SOURCES = re.compile(r"[0-9a-f]{40}")
DIGESTS = re.compile(r"[0-9a-f]{64}")
VERSION = re.compile(r"[0-9][A-Za-z0-9.-]{0,80}")
WORKER = "Niobium.Invoicing.Server"
WORKER_DLL = WORKER + ".dll"
WORKER_JSON = {WORKER + ".runtimeconfig.json", WORKER + ".deps.json"}
REQUIRED = {"host.json", "functions.metadata", "worker.config.json", WORKER_DLL} | WORKER_JSON
FORBIDDEN_NAMES = {".env", ".azure", ".git", "local.settings.json", "secrets.json", "azureProfile.json".lower(),
                   "appsettings.development.json", "servicedependencies.local.json", "launchsettings.json", "testresults", "artifacts"}
FORBIDDEN_SUFFIXES = (".pfx", ".p12", ".pem", ".key", ".sqlite", ".sqlite3", ".trx", ".dmp")


class CustodyError(RuntimeError):
    """Fixed safe diagnostic only; no archive content, credentials or raw provider output."""


def require(condition, label):
    if not condition:
        raise CustodyError(label)


def _unique_application_fields(pairs):
    result={}
    for key,value in pairs:
        require(key not in result,"duplicate application metadata key")
        result[key]=value
    return result
def _reject_application_constant(_):
    raise CustodyError("invalid application metadata scalar")
def canonical_surface(raw, worker="Niobium.Invoicing.Server.dll"):
    require(isinstance(raw,bytes) and 0<len(raw)<=8*1024*1024,"invalid application metadata size")
    try:
        meta=json.loads(raw,object_pairs_hook=_unique_application_fields,parse_constant=_reject_application_constant)
        require(isinstance(meta,list) and 0<len(meta)<=512,"invalid application function inventory")
        functions={}
        for row in meta:
            require(isinstance(row,dict),"invalid application declaration")
            name=row.get("name")
            require(isinstance(name,str) and re.fullmatch(r"[A-Za-z0-9_-]{1,127}",name),"invalid application function name")
            require(name.casefold() not in functions,"ambiguous application function declaration")
            require(row.get("scriptFile")==worker and isinstance(row.get("entryPoint"),str) and len(row["entryPoint"])<=512 and row["entryPoint"],"invalid application function implementation identity")
            bindings=row.get("bindings")
            require(isinstance(bindings,list) and 0<len(bindings)<=32 and all(isinstance(b,dict) and isinstance(b.get("type"),str) for b in bindings),"invalid application function bindings")
            triggers=[b for b in bindings if b["type"].casefold().endswith("trigger")]
            require(len(triggers)==1,"application function requires one known trigger")
            trigger=triggers[0]
            require(isinstance(trigger.get("name"),str) and re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]{0,127}",trigger["name"]),
                    "actual named trigger binding is missing or invalid")
            kind=trigger["type"].casefold()
            require(kind in ("httptrigger","servicebustrigger","timertrigger"),"unknown application trigger contract")
            # No hidden weakening: retain the entire original canonical binding
            # and declaration, including authorization, direction and settings.
            if kind=="httptrigger":
                methods=trigger.get("methods")
                require(isinstance(trigger.get("route"),str) and len(trigger["route"])<=512 and trigger["route"],"invalid HTTP route contract")
                require(isinstance(methods,list) and methods and all(isinstance(m,str) and re.fullmatch(r"[A-Za-z]{1,16}",m) for m in methods) and len({m.casefold() for m in methods})==len(methods),"invalid HTTP method contract")
                auth=trigger.get("authLevel")
                require(isinstance(auth,str) and auth.casefold() in ("anonymous","function","admin","system","user"),"unknown HTTP authorization contract")
            elif kind=="servicebustrigger":
                queue=trigger.get("queueName")
                require(isinstance(queue,str) and 0<len(queue)<=512 and not trigger.get("topicName") and not trigger.get("subscriptionName"),"unknown queue contract")
                require("connection" not in trigger or isinstance(trigger["connection"],str),"invalid queue connection contract")
            else:
                require(isinstance(trigger.get("schedule"),str) and 0<len(trigger["schedule"])<=128,"invalid timer contract")
            functions[name.casefold()]=row
        canonical=json.dumps([functions[k] for k in sorted(functions)],sort_keys=True,separators=(",",":"),ensure_ascii=True,allow_nan=False).encode("ascii")
        return hashlib.sha256(canonical).hexdigest()
    except CustodyError:
        raise
    except (ValueError,TypeError,KeyError,AttributeError,RecursionError,UnicodeError):
        raise CustodyError("invalid application metadata") from None

def canonical_contract(function_raw, descriptor_raw, host_raw):
    surface=canonical_surface(function_raw)
    require(isinstance(host_raw,bytes) and 0<len(host_raw)<=8*1024*1024,"invalid packaged host contract size")
    require(isinstance(descriptor_raw,bytes) and 0<len(descriptor_raw)<=4*1024*1024,"invalid descriptor size")
    def identifier(value):
        return isinstance(value,str) and re.fullmatch(r"[A-Za-z0-9_.:-]{1,200}",value)
    try:
        # Host binding configuration can alter dispatch or settlement without
        # a generated trigger change. Retain conservative exact canonical
        # host configuration (including future supported extension settings).
        host=json.loads(host_raw,object_pairs_hook=_unique_application_fields,parse_constant=_reject_application_constant)
        require(isinstance(host,dict) and host.get("version")=="2.0" and
                host.get("extensions",{}).get("http",{}).get("routePrefix")=="",
                "invalid packaged application host contract")
        host_digest=hashlib.sha256(json.dumps(host,sort_keys=True,separators=(",",":"),ensure_ascii=True,allow_nan=False).encode("ascii")).hexdigest()
        metadata=json.loads(function_raw,object_pairs_hook=_unique_application_fields,parse_constant=_reject_application_constant)
        triggers={row["name"]:next(b for b in row["bindings"] if b["type"].casefold().endswith("trigger")) for row in metadata}
        trigger_bindings={"httptrigger":"http-request","servicebustrigger":"servicebus-envelope","timertrigger":"timer-trigger"}
        doc=json.loads(descriptor_raw,object_pairs_hook=_unique_application_fields,parse_constant=_reject_application_constant)
        require(isinstance(doc,dict) and set(doc)=={"schema","functions","models","outbound","dependencies"} and type(doc["schema"]) is int and doc["schema"]==1,"unknown application descriptor schema")
        require(isinstance(doc["functions"],list) and 0<len(doc["functions"])<=512 and isinstance(doc["models"],list) and len(doc["models"])<=256 and
                isinstance(doc["outbound"],list) and 0<len(doc["outbound"])<=64 and
                isinstance(doc["dependencies"],list) and 0<len(doc["dependencies"])<=128,
                "invalid application descriptor inventory")
        def text_field(value,limit=512):
            return isinstance(value,str) and 0<len(value)<=limit and not any(ord(c)<32 for c in value)
        dependencies={}
        for dependency in doc["dependencies"]:
            require(isinstance(dependency,dict) and set(dependency)=={"name","version","informationalVersion"} and
                    identifier(dependency["name"]) and dependency["name"] not in dependencies and
                    text_field(dependency["version"],80) and text_field(dependency["informationalVersion"],256),
                    "unknown or duplicate serializer dependency identity")
            dependencies[dependency["name"]]=dependency
        models={}
        for model in doc["models"]:
            require(isinstance(model,dict) and set(model)=={"id","serializer","options","shape"} and identifier(model["id"]) and model["id"] not in models,"invalid or duplicate model descriptor")
            require(model["serializer"] in ("mvc-web","queue-shared","queue-published","registration","item-response","owned-query","owned-command","owned-response","operations") and
                    model["id"].startswith(model["serializer"]+":") and
                    re.fullmatch(r"[A-Za-z0-9_.-]{1,200}",model["id"][len(model["serializer"])+1:]),
                    "unknown or inconsistent application serializer/model identifier")
            require(isinstance(model["options"],dict) and model["options"],"serializer settings contract missing")
            require(isinstance(model["shape"],dict) and model["shape"],"unclassified serialized model shape")
            if model["serializer"]=="owned-command":
                options=model["options"]
                require(options.get("allowDuplicateProperties") is False and options.get("propertyNameCaseInsensitive") is False and
                        options.get("unmappedMemberHandling")=="Disallow" and type(options.get("maxDepth")) is int and options["maxDepth"]==8,
                        "invalid strict owned command serializer settings")
            models[model["id"]]=model
        functions={}
        used=set()
        for fn in doc["functions"]:
            require(isinstance(fn,dict) and set(fn)=={"name","classification","authority","semanticsVersion","manualContract","parameterBindings","request","response"},"invalid application capability declaration")
            name=fn["name"]
            require(isinstance(name,str) and name in triggers and name not in functions,"application descriptor does not match compiled function")
            require(type(fn["semanticsVersion"]) is int and 0<fn["semanticsVersion"]<=2147483647 and
                    identifier(fn["authority"]) and text_field(fn["manualContract"]),
                    "unclassified application authority or semantic contract")
            parameters=fn["parameterBindings"]
            require(isinstance(parameters,list) and 0<len(parameters)<=32,"invalid or absent compiled parameter inventory")
            parameter_names=set()
            for parameter in parameters:
                require(isinstance(parameter,dict) and set(parameter)=={"name","type","binding","alias","nullable","hasDefault"} and
                        identifier(parameter["name"]) and parameter["name"] not in parameter_names and
                        text_field(parameter["type"],2048) and
                        parameter["binding"] in ("from-body","from-query","http-request","servicebus-envelope","timer-trigger","context","cancellation","implicit-host") and
                        (parameter["alias"] is None or parameter["binding"]=="from-query" and text_field(parameter["alias"],128)) and
                        parameter["nullable"] in ("Unknown","NotNull","Nullable") and type(parameter["hasDefault"]) is bool,
                        "invalid or ambiguous compiled parameter binding")
                parameter_names.add(parameter["name"])
            for key in ("request","response"):
                refs=fn[key]
                require(isinstance(refs,list) and all(identifier(ref) and ref in models for ref in refs) and len(set(refs))==len(refs),"invalid application model reference")
                used.update(refs)
            kind=fn["classification"]
            binding=triggers[name]
            trigger=binding["type"].casefold()
            owned_commands=[ref for ref in fn["request"] if models[ref]["serializer"]=="owned-command"]
            require(not any(models[ref]["serializer"]=="owned-command" for ref in fn["response"]),
                    "owned command serializer is request-only")
            if owned_commands:
                require(trigger=="httptrigger" and kind=="application-json" and fn["authority"]=="registered-application-owned" and
                        len(owned_commands)==len(fn["request"])==1 and {method.casefold() for method in binding["methods"]}=={"post"} and
                        all(parameter["binding"]!="from-body" for parameter in parameters) and fn["response"] and
                        all(models[ref]["serializer"]=="owned-response" for ref in fn["response"]),
                        "inconsistent owned application command contract")
            declared_triggers=[parameter for parameter in parameters if parameter["binding"] in trigger_bindings.values()]
            require(len(declared_triggers)==1 and declared_triggers[0]["binding"]==trigger_bindings[trigger] and
                    declared_triggers[0]["name"]==binding["name"],"compiled trigger parameter does not match actual named binding")
            for parameter in parameters:
                if parameter["binding"]=="from-body":
                    model_id="mvc-web:"+parameter["type"]
                    require(model_id in fn["request"] and models[model_id]["serializer"]=="mvc-web",
                            "compiled FromBody type is missing its actual serializer model")
            if trigger=="servicebustrigger":
                require(kind=="queue" and fn["request"] and not fn["response"] and
                        all(models[model_id]["serializer"]=="queue-shared" for model_id in fn["request"]),
                        "queue payload/serializer contract missing")
            elif trigger=="timertrigger":
                require(kind=="timer" and not fn["request"] and not fn["response"],"timer contract mismatch")
            else:
                require(kind in ("application-json","document","oauth","mcp","health","operations-ui","shared-identity","manual-json","status-only"),"unknown HTTP classification")
                # The current compiled routes bind their placeholders as actual
                # ordinary method parameters. Reject unproven placeholder
                # syntax or route-to-parameter mismatches, rather than infer.
                route=binding["route"]
                placeholders=re.findall(r"\{([^{}]+)\}",route)
                implicit={parameter["name"].casefold() for parameter in parameters if parameter["binding"]=="implicit-host"}
                require(route.count("{")==route.count("}")==len(placeholders) and
                        all(re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*",placeholder.split(":",1)[0].rstrip("?")) and
                            placeholder.split(":",1)[0].rstrip("?").casefold() in implicit for placeholder in placeholders),
                        "compiled HTTP route parameter does not match actual binding")
                if kind=="application-json":
                    require(fn["request"] or fn["response"],"typed application payload contract missing")
            functions[name]=fn
        outbound={}
        for output in doc["outbound"]:
            require(isinstance(output,dict) and set(output)=={"name","authority","semanticsVersion","model","queue","contentType","messageType","identityMapping","destinationPolicy","channel","envelope","representativeSha256"} and
                    identifier(output["name"]) and output["name"] not in outbound and
                    identifier(output["authority"]) and type(output["semanticsVersion"]) is int and 0<output["semanticsVersion"]<=2147483647 and
                    identifier(output["model"]) and output["model"] in models and
                    all(text_field(output[key]) for key in ("queue","contentType","messageType","identityMapping","destinationPolicy","channel")) and
                    isinstance(output["envelope"],dict) and output["envelope"] and
                    isinstance(output["representativeSha256"],str) and DIGESTS.fullmatch(output["representativeSha256"]),
                    "missing or invalid outbound message compatibility contract")
            require(models[output["model"]]["serializer"]=="queue-published","outbound model serializer not classified")
            used.add(output["model"])
            outbound[output["name"]]=output
        require(set(functions)==set(triggers) and used==set(models),"incomplete compiled application or model coverage")
        canonical={"schema":1,"functionSurfaceSha256":surface,"hostConfigurationSha256":host_digest,
                   "functions":[functions[k] for k in sorted(functions)],"models":[models[k] for k in sorted(models)],
                   "outbound":[outbound[k] for k in sorted(outbound)],"dependencies":[dependencies[k] for k in sorted(dependencies)]}
        return hashlib.sha256(json.dumps(canonical,sort_keys=True,separators=(",",":"),ensure_ascii=True,allow_nan=False).encode("ascii")).hexdigest()
    except CustodyError:
        raise
    except (ValueError,TypeError,KeyError,AttributeError,StopIteration,RecursionError,UnicodeError):
        raise CustodyError("invalid application descriptor") from None

def read_application_contract(path):
    """Verify the actual compiled surface and generated build-time wire descriptor.

    No application code or old package is executed in custody/rollback. Only
    package bytes are inspected; original exact reviewed build/acceptance
    provenance establishes the descriptor's generation.
    """
    try:
        with ZipFile(path) as package:
            metadata = package.getinfo("functions.metadata")
            descriptor = package.getinfo(APPLICATION_DESCRIPTOR)
            host = package.getinfo("host.json")
            require(0 < metadata.file_size <= 8*1024*1024 and
                    0 < host.file_size <= 8*1024*1024 and
                    0 < descriptor.file_size <= 4*1024*1024,
                    "application contract descriptor missing or outside release limit")
            return canonical_contract(package.read(metadata), package.read(descriptor), package.read(host))
    except CustodyError:
        raise
    except (BadZipFile, OSError, KeyError, ValueError, RuntimeError, NotImplementedError):
        raise CustodyError("application contract descriptor missing or unreadable") from None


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
            manifests={}
            for name in REQUIRED-{WORKER_DLL}:
                item = package.getinfo(name)
                require(0 < item.file_size <= 8 * 1024 * 1024, "invalid Functions manifest size")
                manifests[name]=json.loads(package.read(name))
            host,worker,functions=manifests["host.json"],manifests["worker.config.json"],manifests["functions.metadata"]
            require(host.get("version")=="2.0" and host.get("extensions",{}).get("http",{}).get("routePrefix")=="",
                    "invalid Functions host routing manifest")
            description=worker.get("description",{})
            require(description.get("language")=="dotnet-isolated" and description.get("defaultExecutablePath")=="dotnet" and
                    description.get("defaultWorkerPath")==WORKER_DLL,"invalid isolated worker configuration")
            require(isinstance(functions,list) and len(functions)>0 and
                    all(isinstance(row,dict) and row.get("scriptFile")==WORKER_DLL for row in functions),"missing actual worker function metadata")
            health=[row for row in functions if row.get("name")=="DeploymentInfo" and row.get("entryPoint")==WORKER+".DeploymentInfo.Run" and
                    any(binding.get("type")=="httpTrigger" and binding.get("route")=="health" and binding.get("methods")==["get"] for binding in row.get("bindings",[]))]
            require(len(health)==1,"missing exact release health entrypoint")
            require(manifests[WORKER+".runtimeconfig.json"].get("runtimeOptions",{}).get("tfm")=="net10.0" and
                    manifests[WORKER+".deps.json"].get("runtimeTarget",{}).get("name")==".NETCoreApp,Version=v10.0/linux-x64",
                    "worker release does not target net10.0 Linux x64")
            dll=package.getinfo(WORKER_DLL)
            require(128<=dll.file_size<=32*1024*1024,"invalid bounded worker binary size")
            with package.open(dll) as binary:
                header=binary.read(min(dll.file_size,65536))
            require(header.startswith(b"MZ") and len(header)>=64,"worker is not an actual PE image")
            offset=struct.unpack_from("<I",header,0x3c)[0]
            require(64<=offset<=len(header)-6 and header[offset:offset+4]==b"PE\0\0" and
                    struct.unpack_from("<H",header,offset+4)[0]==0xfd1d,"worker is not the expected Linux x64 ReadyToRun image")
            require(package.testzip() is None, "ZIP CRC validation failed")
        digest = sha_file(path)
        after = path.stat()
        require((before.st_dev,before.st_ino,before.st_size,before.st_mtime_ns) ==
                (after.st_dev,after.st_ino,after.st_size,after.st_mtime_ns), "ZIP changed during custody verification")
        return digest,before.st_size
    except CustodyError:
        raise
    except (BadZipFile,OSError,ValueError,RuntimeError,NotImplementedError,AttributeError,TypeError,struct.error):
        raise CustodyError("invalid or unreadable release ZIP") from None


def read_worker_metadata(path):
    # Inspect a single bounded DLL in a private temporary file. PEReader reads
    # assembly metadata only; never load/execute the application binary.
    tool=Path(__file__).with_name("release-package-metadata.cs")
    names={"PATH","HOME","USERPROFILE","DOTNET_ROOT","DOTNET_ROOT_X64","DOTNET_CLI_HOME","NUGET_PACKAGES",
           "LANG","LC_ALL","LC_CTYPE","TMPDIR","SYSTEMROOT","SSL_CERT_FILE","REQUESTS_CA_BUNDLE"}
    clean={key:value for key,value in os.environ.items() if key in names}
    clean.update(DOTNET_CLI_TELEMETRY_OPTOUT="1",DOTNET_NOLOGO="1",MSBUILDDISABLENODEREUSE="1")
    try:
        with tempfile.TemporaryDirectory(prefix="release-worker-metadata-") as root:
            target=Path(root)/WORKER_DLL
            with ZipFile(path) as archive:
                entry=archive.getinfo(WORKER_DLL)
                require(128<=entry.file_size<=32*1024*1024,"invalid bounded worker binary size")
                with target.open("xb") as output,archive.open(entry) as content:
                    for chunk in iter(lambda:content.read(1024*1024),b""): output.write(chunk)
            process=subprocess.run(["dotnet","run","--file",str(tool),"--",str(target)],env=clean,capture_output=True,timeout=120)
            require(process.returncode==0 and len(process.stdout)<=65536,"worker immutable assembly metadata could not be verified")
            # dotnet may emit first-run/compiler diagnostics before the trusted
            # reader's one bounded marker. Never print those streams.
            marker="NIOBIUM_RELEASE_METADATA_V2\t"
            records=[row[len(marker):] for row in process.stdout.decode("utf-8").splitlines() if row.startswith(marker)]
            require(len(records)==1,"missing unique worker immutable assembly metadata receipt")
            result=records[0].split("\t")
            require(len(result)==5 and all(SOURCES.fullmatch(item) for item in result[:2]) and
                    all(re.fullmatch(r"[1-9][0-9]{0,15}",item) for item in result[2:4]) and
                    result[4] in ("1","2"),"invalid worker immutable assembly metadata")
            return tuple(result)
    except CustodyError:
        raise
    except (BadZipFile,OSError,subprocess.TimeoutExpired,ValueError,KeyError):
        raise CustodyError("worker immutable assembly metadata could not be verified") from None


def verify_worker_identity(path,manifest):
    require(read_worker_metadata(path)==(manifest.source,manifest.publisher,str(manifest.run),str(manifest.attempt),
                                         str(manifest.storageContract)),
            "worker immutable assembly metadata differs from selected release")


@dataclass(frozen=True)
class PackageManifest:
    schema: int
    environment: str
    source: str
    publisher: str
    build: str
    wire: int
    privatePersistence: int
    storageContract: int
    oauthContract: int
    configurationContract: int
    itemLayout: str
    sha256: str
    bytes: int
    run: int
    attempt: int
    capturedUtc: str
    applicationContractSchema: int | None = None
    applicationContractSha256: str | None = None

    def validate(self):
        require(type(self.schema) is int and self.schema in (LEGACY_SCHEMA,SCHEMA), "unknown release manifest schema")
        if self.schema == LEGACY_SCHEMA:
            require(self.applicationContractSchema is None and self.applicationContractSha256 is None,
                    "legacy custody cannot assert an unverified application contract")
        else:
            require(type(self.applicationContractSchema) is int and
                    self.applicationContractSchema == APPLICATION_CONTRACT_SCHEMA and
                    isinstance(self.applicationContractSha256,str) and DIGESTS.fullmatch(self.applicationContractSha256),
                    "unknown or missing application release contract")
        require(self.environment in ("test","prod"), "unknown release tier")
        require(isinstance(self.source,str) and SOURCES.fullmatch(self.source) and
                isinstance(self.publisher,str) and SOURCES.fullmatch(self.publisher), "invalid release source or publisher")
        require(isinstance(self.build,str) and VERSION.fullmatch(self.build), "invalid build version")
        require(type(self.wire) is int and self.wire in (1,2) and type(self.privatePersistence) is int and
                self.privatePersistence==1 and all(type(value) is int and value>0 for value in
                (self.storageContract,self.oauthContract,self.configurationContract)), "invalid wire or configuration ABI")
        require(self.storageContract in SUPPORTED_STORAGE_CONTRACTS,"unknown invoice storage writer contract")
        expected_layout = "legacy-write" if self.storageContract==RESTORED_STORAGE_CONTRACT else (
            "biller-scoped-write" if self.environment=="test" else "legacy-write")
        require(self.itemLayout==expected_layout, "invalid logical item writer mode")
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
        fields=asdict(self.validate())
        if self.schema==LEGACY_SCHEMA:
            # Preserve the historical exact canonical bytes, not a synthetic
            # enrichment of a v1 package with unverified application evidence.
            for name in APPLICATION_FIELDS:
                fields.pop(name)
        return (json.dumps(fields,sort_keys=True,separators=(",",":"))+"\n").encode()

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
            raw=json.loads(content,object_pairs_hook=unique,parse_constant=_reject_application_constant)
            require(isinstance(raw,dict) and type(raw.get("schema")) is int and raw["schema"] in (LEGACY_SCHEMA,SCHEMA),
                    "unknown release manifest schema")
            expected=set(cls.__dataclass_fields__)
            if raw["schema"]==LEGACY_SCHEMA:
                expected-=APPLICATION_FIELDS
            require(set(raw)==expected,"release manifest fields do not match its schema")
            return cls(**raw).validate()
        except CustodyError:
            raise
        except (TypeError,ValueError,OverflowError):
            raise CustodyError("invalid release manifest") from None

    def verify_file(self,path):
        self.validate()
        require(inspect_package(path)==(self.sha256,self.bytes),"release ZIP differs from the verified manifest")
        verify_worker_identity(path,self)
        if self.schema==SCHEMA:
            require(read_application_contract(path)==self.applicationContractSha256,
                    "release ZIP differs from its authenticated application contract")
        require(sha_file(Path(path))==self.sha256,"release ZIP changed during assembly metadata inspection")


def create_manifest(path,env,wire,configuration=CONFIGURATION_CONTRACT):
    sha,size=inspect_package(path)
    try:
        run,attempt=int(env["GITHUB_RUN_ID"]),int(env["GITHUB_RUN_ATTEMPT"])
        stage=env["AZURE_ENV_NAME"]
        compiled=read_worker_metadata(path)
        require(len(compiled)==5 and compiled[:4]==(env["SourceRevisionId"].lower(),
                    env["REVIEWED_RELEASE_PUBLISHER_SHA"].lower(),str(run),str(attempt)),
                "worker immutable assembly metadata differs from selected release")
        storage=int(compiled[4])
        require(storage in SUPPORTED_STORAGE_CONTRACTS,"unknown invoice storage writer contract")
        layout="legacy-write" if storage==RESTORED_STORAGE_CONTRACT else (
            "biller-scoped-write" if stage=="test" else "legacy-write")
        manifest=PackageManifest(SCHEMA,stage,env["SourceRevisionId"].lower(),
                               env["REVIEWED_RELEASE_PUBLISHER_SHA"].lower(),env["APPSETTING_SERVICE_VERSION"],
                               wire,1,storage,OAUTH_CONTRACT,configuration,layout,sha,size,run,attempt,
                               datetime.now(timezone.utc).isoformat(),APPLICATION_CONTRACT_SCHEMA,
                               read_application_contract(path)).validate()
        verify_worker_identity(path,manifest)
        require(sha_file(Path(path))==manifest.sha256,"release ZIP changed during assembly metadata inspection")
        return manifest
    except (KeyError,ValueError,AttributeError):
        raise CustodyError("missing exact release workflow coordinates") from None


def application_compatible(current,target):
    current.validate()
    target.validate()
    # Legacy custody remains inspectable but cannot prove current application
    # or queue acceptance. Do not retroactively attach a descriptor to v1.
    return (current.schema==target.schema==SCHEMA and
            current.applicationContractSchema==target.applicationContractSchema==APPLICATION_CONTRACT_SCHEMA and
            current.applicationContractSha256==target.applicationContractSha256)


def compatible(current,target):
    current.validate()
    target.validate()
    # Neither this classification nor a manifest is a deployment grant. The
    # trusted GitHub workflow must independently prove both release receipts.
    return (application_compatible(current,target) and current.environment==target.environment and current.wire==target.wire and
            current.privatePersistence==target.privatePersistence and current.storageContract==target.storageContract and
            current.oauthContract==target.oauthContract and current.configurationContract==target.configurationContract and
            current.itemLayout==target.itemLayout)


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
            self.tenant=str(UUID(env.get("AZURE_TENANT_ID","")))
            require(UUID(self.subscription).int and UUID(self.tenant).int,"invalid release subscription or tenant")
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
        active=self.call("account","show","--query","{id:id,tenant:tenantId}")
        try:
            require(UUID(active["id"])==UUID(self.subscription) and UUID(active["tenant"])==UUID(self.tenant),
                    "wrong release custody Azure login")
        except (TypeError,KeyError,ValueError,AttributeError):
            raise CustodyError("invalid release custody Azure login") from None
        expected=f"/subscriptions/{self.subscription}/resourceGroups/{group}/providers/Microsoft.Storage/storageAccounts/{self.account}"
        account=self.call("storage","account","show","--resource-group",group,"--name",self.account,"--subscription",self.subscription,"--query","id")
        require(isinstance(account,str) and account.lower()==expected.lower(),"wrong release custody ARM account")
        info=self.call("storage","container","show","--account-name",self.account,
                       "--name",CONTAINER,"--auth-mode","login","--query","{publicAccess:properties.publicAccess}")
        require(isinstance(info,dict) and "publicAccess" in info and info["publicAccess"] in (None,"None"),
                "release custody container is not verified private")
        function=f"/subscriptions/{self.subscription}/resourceGroups/{group}/providers/Microsoft.Web/sites/niobiuminvoicing-func-{self.stage}"
        site=self.call("resource","show","--ids",function,"--api-version","2024-11-01",
                       "--query","{id:id,package:properties.functionAppConfig.deployment.storage.value}")
        require(isinstance(site,dict) and site.get("id","").lower()==function.lower() and
                isinstance(site.get("package"),str) and re.fullmatch(
                    rf"https://{self.account}\.blob\.core\.windows\.net/app-package-[a-z0-9-]+/?",site["package"]),
                "active deployment container is not independently distinct from custody")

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
                  "--type","block","--if-none-match","*","--content-type",content_type,allow_failure=True)
        with tempfile.TemporaryDirectory() as directory:
            self.readback(name,Path(directory)/"proof",size,digest)

    def create_once(self,name,path,size,digest,content_type):
        # A mutation intent must be a freshly acknowledged conditional create,
        # not a prior byte-identical intent: a previous attempt may have
        # started an operation and lost its terminal outcome.
        require(path.is_file() and path.stat().st_size==size and sha_file(path)==digest,
                "custody source changed before intent upload")
        self.call("storage","blob","upload",*self.blob_args(name),"--file",str(path),"--overwrite","false",
                  "--type","block","--if-none-match","*","--content-type",content_type)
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

def sanitized_receipt(manifest):
    """Public digest-only provenance; the ZIP and manifest stay in Azure."""
    manifest.validate()
    public = {
        "schema": manifest.schema,
        "environment": manifest.environment,
        "source": manifest.source,
        "publisher": manifest.publisher,
        "run": manifest.run,
        "attempt": manifest.attempt,
        "manifestSha256": hashlib.sha256(manifest.serialized()).hexdigest(),
        "packageSha256": manifest.sha256,
        "packageBytes": manifest.bytes,
        "wire": manifest.wire,
        "privatePersistence": manifest.privatePersistence,
        "storageContract": manifest.storageContract,
        "oauthContract": manifest.oauthContract,
        "configurationContract": manifest.configurationContract,
        "itemLayout": manifest.itemLayout,
    }
    if manifest.schema==SCHEMA:
        public.update(applicationContractSchema=manifest.applicationContractSchema,
                      applicationContractSha256=manifest.applicationContractSha256)
    return public


def write_receipt(manifest,env):
    directory=Path(env["RUNNER_TEMP"])
    require(directory.is_dir() and not directory.is_symlink(),"invalid hosted custody receipt directory")
    target=directory/"release-package-receipt.json"
    with target.open("x",encoding="utf-8") as output:
        output.write(json.dumps(sanitized_receipt(manifest),sort_keys=True,separators=(",",":"))+"\n")
    return target
