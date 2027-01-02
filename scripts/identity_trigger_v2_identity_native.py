"""Pure supplied owning Identity current native metadata and original bundle.

No native/public API, cross-repo credential, acquisition or publication.
Independent authenticated source/currentness and actual operation remain
outside this shape. Native successful owning request is distinct from
categorical receipt and does not prove mail delivery or login.
"""
import base64
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from hashlib import sha1, sha256
import re

from identity_trigger_v2_identity_bundle import (
    Expected as BundleExpected, Observed as BundleObserved, verify_bundle,
    canonical, decimal, REPO, MAX_ZIP, CONTRACT,
)
from identity_trigger_v2_artifact import hex_id, positive

DEPLOY_WORKFLOW = ".github/workflows/azure-deploy.yml"
HANDOFF_WORKFLOW = ".github/workflows/request-test-email.yml"
DEPLOY_FILES = (DEPLOY_WORKFLOW,"scripts/identity_selected_package.py","scripts/identity_release_receipt.py",
                "scripts/verify_identity_publish.py")
HANDOFF_FILES = (HANDOFF_WORKFLOW,"scripts/request_test_email.py","scripts/identity_handoff_native.cjs",
                 "scripts/identity_handoff_receipt.py","scripts/identity_selected_package.py",
                 "scripts/identity_release_receipt.py","scripts/verify_identity_publish.py")
SOURCE_FILES = tuple(dict.fromkeys((*DEPLOY_FILES,*HANDOFF_FILES)))
DEPLOY_STEPS=("Publish","Upload exact successful TEST deployment receipt")
HANDOFF_STEPS=("Select exact successful current TEST native deployment",
               "Materialize only the exact bounded deployment receipt archive",
               "Reconfirm exact native deployment selection before notification",
               "Request notification handoff once; no receipt or code retrieval",
               "Upload exact accepted handoff receipt (not mailbox receipt)")
API="https://api.github.com/repos/"+REPO
REFUSAL="Identity trigger-only v2 owning native declaration refused."


def need(ok):
    if not ok:
        raise ValueError(REFUSAL)


@dataclass(frozen=True)
class FilePin:
    blob: str
    sha256: str


@dataclass(frozen=True)
class Expected:
    bundle: BundleExpected
    deployment_workflow_id: int
    handoff_workflow_id: int
    source_files: tuple[FilePin, ...]


@dataclass(frozen=True)
class Observed:
    repo: dict
    main_before: dict
    main_after: dict
    deployment_workflow: dict
    handoff_workflow: dict
    source_files: tuple[dict, ...] = field(repr=False)
    deployment_before: dict = field(repr=False)
    deployment_attempt: dict = field(repr=False)
    deployment_after: dict = field(repr=False)
    handoff_before: dict = field(repr=False)
    handoff_attempt: dict = field(repr=False)
    handoff_after: dict = field(repr=False)
    deployment_jobs: dict = field(repr=False)
    handoff_jobs: dict = field(repr=False)
    deployments: list = field(repr=False)
    statuses: list = field(repr=False)
    deployment_artifacts: dict = field(repr=False)
    handoff_artifacts: dict = field(repr=False)
    deployment_artifact: dict = field(repr=False)
    handoff_artifact: dict = field(repr=False)
    deployment_zip: bytes = field(repr=False)
    handoff_zip: bytes = field(repr=False)


@dataclass(frozen=True)
class IdentityDeclaration:
    contract: str
    outcome: str
    bundle_pin: str
    native_shape_pin: str


def clock(value):
    need(type(value) is str and re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z",value) is not None)
    return datetime.strptime(value,"%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)


def repo(value,rid):
    return type(value) is dict and type(value.get("id")) is int and value["id"]==rid and value.get("full_name")==REPO


def protected_main(value,source):
    need(type(value) is dict and value.get("name")=="main" and value.get("protected") is True
         and type(value.get("commit")) is dict and value["commit"].get("sha")==source)


def verify_file(path,pin,row):
    need(type(pin) is FilePin and hex_id(pin.blob,40) and hex_id(pin.sha256,64)
         and type(row) is dict and row.get("type")=="file" and row.get("path")==path
         and row.get("sha")==pin.blob and row.get("encoding")=="base64"
         and positive(row.get("size")) and row["size"]<=512*1024
         and type(row.get("content")) is str and len(row["content"])<=720000)
    value=row["content"].replace("\n","")
    raw=base64.b64decode(value,validate=True)
    need(base64.b64encode(raw).decode("ascii")==value and len(raw)==row["size"]
         and sha1(f"blob {len(raw)}\0".encode("ascii")+raw).hexdigest()==pin.blob
         and sha256(raw).hexdigest()==pin.sha256)


def source_pin(source,workflow_id,paths,pins):
    need(hex_id(source,40) and positive(workflow_id)
         and type(paths) is tuple and type(pins) is tuple and len(paths)==len(pins))
    material={"source":source,"workflowId":workflow_id,
        "files":[[path,p.blob,p.sha256] for path,p in zip(paths,pins,strict=True)]}
    return sha256(b"identity-v2-owning-source\0"+canonical(material)).hexdigest()


def source_checks(e,o):
    b=e.bundle
    need(type(e.source_files) is tuple and type(o.source_files) is tuple and len(e.source_files)==len(o.source_files)==len(SOURCE_FILES)
         and len({p.blob for p in e.source_files})==len(e.source_files))
    for path,pin,row in zip(SOURCE_FILES,e.source_files,o.source_files,strict=True):
        verify_file(path,pin,row)
    refs=((DEPLOY_WORKFLOW,e.deployment_workflow_id,o.deployment_workflow,DEPLOY_FILES,b.deployment_source_pin),
          (HANDOFF_WORKFLOW,e.handoff_workflow_id,o.handoff_workflow,HANDOFF_FILES,b.handoff_source_pin))
    for path,id,row,paths,pin in refs:
        need(type(row) is dict and positive(row.get("id")) and row["id"]==id
             and row.get("path")==path and row.get("state")=="active")
        matched=tuple(e.source_files[SOURCE_FILES.index(p)] for p in paths)
        need(source_pin(b.source,id,paths,matched)==pin)


def run_row(row,e,artifact,path,workflow_id,events):
    b=e.bundle
    need(type(row) is dict and positive(row.get("id")) and str(row["id"])==artifact.run
         and positive(row.get("run_attempt")) and str(row["run_attempt"])==artifact.attempt
         and positive(row.get("workflow_id")) and row["workflow_id"]==workflow_id
         and repo(row.get("repository"),b.repository_id) and repo(row.get("head_repository"),b.repository_id)
         and row.get("path")==path and row.get("head_branch")=="main" and row.get("head_sha")==b.source
         and row.get("event") in events and row.get("status")=="completed" and row.get("conclusion")=="success")
    start=clock(row.get("run_started_at"));end=clock(row.get("updated_at"))
    need(start<=end)
    return row["event"],row["run_started_at"],row["updated_at"]


def rows(value,name,max_rows):
    need(type(value) is dict and type(value.get("total_count")) is int and type(value.get(name)) is list
         and 0<len(value[name])==value["total_count"]<=max_rows
         and all(type(x) is dict and positive(x.get("id")) for x in value[name])
         and len({x["id"] for x in value[name]})==len(value[name]))
    return value[name]


def exact_jobs(e,artifact,page,steps):
    all_jobs=rows(page,"jobs",64)
    need(all(positive(j.get("run_id")) and str(j["run_id"])==artifact.run
             and positive(j.get("run_attempt")) and str(j["run_attempt"])==artifact.attempt
             and j.get("head_sha")==e.bundle.source and j.get("head_branch")=="main"
             and type(j.get("steps")) is list and len(j["steps"])<=128 for j in all_jobs))
    matches=[j for j in all_jobs if str(j["id"])==artifact.job]
    need(len(matches)==1)
    job=matches[0]
    need(positive(job.get("run_id")) and str(job["run_id"])==artifact.run
         and positive(job.get("run_attempt")) and str(job["run_attempt"])==artifact.attempt
         and job.get("head_sha")==e.bundle.source and job.get("head_branch")=="main"
         and job.get("status")=="completed" and job.get("conclusion")=="success"
         and job.get("html_url") in (
             f"https://github.com/{REPO}/actions/runs/{artifact.run}/job/{artifact.job}",
             f"https://github.com/{REPO}/runs/{artifact.run}/jobs/{artifact.job}")
         and type(job.get("steps")) is list and 0<len(job["steps"])<=128)
    previous=0
    for s in job["steps"]:
        need(type(s) is dict and positive(s.get("number")) and s["number"]>previous
             and type(s.get("name")) is str and 0<len(s["name"])<=256)
        previous=s["number"]
    selected=[]
    for name in steps:
        # The owning exact step must occur only in this selected native job.
        found=[(j,s) for j in all_jobs if type(j.get("steps")) is list for s in j["steps"]
               if type(s) is dict and s.get("name")==name]
        # Publish can exist in the separate PROD job; only exact TEST receipt
        # upload uniquely selects its job. Other required names unique there.
        if name=="Publish":
            found=[pair for pair in found if pair[0]["id"]==job["id"]]
        need(len(found)==1 and found[0][0]["id"]==job["id"])
        s=found[0][1]
        need(s.get("status")=="completed" and s.get("conclusion")=="success"
             and (not selected or selected[-1]["number"]<s["number"]))
        selected.append(s)
    return job,tuple(s["number"] for s in selected)


def chronological(value):
    need(type(value) is list and 0<len(value)<=3200
         and all(type(x) is dict and positive(x.get("id")) for x in value)
         and len({x["id"] for x in value})==len(value))
    times=[clock(x.get("created_at")) for x in value]
    need(all(a>b for a,b in zip(times,times[1:])))
    return value


def deployment(e,o,job):
    b=e.bundle
    candidates=chronological(o.deployments)
    need(all(x.get("environment")=="test" and x.get("repository_url")==API
             and x.get("url")==f"{API}/deployments/{x['id']}" for x in candidates))
    d=candidates[0]
    need(str(d["id"])==b.deployment_id and d.get("sha")==b.source)
    parent=f"{API}/deployments/{d['id']}"
    statuses=chronological(o.statuses)
    need(all(s.get("deployment_url")==parent and s.get("repository_url")==API
             and s.get("url")==f"{parent}/statuses/{s['id']}"
             and clock(s["created_at"])>=clock(d["created_at"]) for s in statuses))
    s=statuses[0]
    links=[s[key] for key in ("log_url","target_url") if s.get(key) not in ("",None)]
    need(str(s["id"])==b.deployment_status and s.get("environment")=="test" and s.get("state")=="success"
         and bool(links) and all(x==job["html_url"] for x in links))
    return d,s


def verify_artifact(e,pin,page,actual):
    b=e.bundle
    records=rows(page,"artifacts",64)
    matches=[x for x in records if x.get("name")==pin.name()]
    need(len(matches)==1)
    for item in (matches[0],actual):
        need(type(item) is dict and positive(item.get("id")) and str(item["id"])==pin.artifact
             and item.get("name")==pin.name() and positive(item.get("size_in_bytes"))
             and item["size_in_bytes"]==pin.size<=MAX_ZIP and item.get("digest")=="sha256:"+pin.digest
             and item.get("expired") is False)
        run=item.get("workflow_run")
        need(type(run) is dict and positive(run.get("id")) and str(run["id"])==pin.run
             and type(run.get("repository_id")) is int and run["repository_id"]==b.repository_id
             and type(run.get("head_repository_id")) is int and run["head_repository_id"]==b.repository_id
             and run.get("head_branch")=="main" and run.get("head_sha")==b.source)


def verify_identity_native(e,o):
    try:
        need(type(e) is Expected and type(o) is Observed and type(e.bundle) is BundleExpected)
        b=e.bundle
        need(positive(e.deployment_workflow_id) and positive(e.handoff_workflow_id)
             and e.deployment_workflow_id!=e.handoff_workflow_id and repo(o.repo,b.repository_id)
             and o.repo.get("default_branch")=="main" and o.repo.get("private") is False)
        protected_main(o.main_before,b.source);protected_main(o.main_after,b.source)
        source_checks(e,o)
        deps=[run_row(r,e,b.deployment,DEPLOY_WORKFLOW,e.deployment_workflow_id,("push","workflow_dispatch"))
              for r in (o.deployment_before,o.deployment_attempt,o.deployment_after)]
        hrs=[run_row(r,e,b.handoff,HANDOFF_WORKFLOW,e.handoff_workflow_id,("workflow_dispatch",))
             for r in (o.handoff_before,o.handoff_attempt,o.handoff_after)]
        need(deps[0]==deps[1]==deps[2] and hrs[0]==hrs[1]==hrs[2]
             and clock(hrs[0][1])>=clock(deps[0][2]))
        depjob,depsteps=exact_jobs(e,b.deployment,o.deployment_jobs,DEPLOY_STEPS)
        handoffjob,handoffsteps=exact_jobs(e,b.handoff,o.handoff_jobs,HANDOFF_STEPS)
        d,s=deployment(e,o,depjob)
        # Native selected deployment and success state must originate
        # within the exact owning deploy run interval, not merely precede
        # a later handoff. IDs do not imply temporal association.
        need(clock(deps[0][1])<=clock(d["created_at"])<=clock(s["created_at"])
             <=clock(deps[0][2])<=clock(hrs[0][1]))
        verify_artifact(e,b.deployment,o.deployment_artifacts,o.deployment_artifact)
        verify_artifact(e,b.handoff,o.handoff_artifacts,o.handoff_artifact)
        shape=verify_bundle(b,BundleObserved(REPO,b.repository_id,b.source,b.deployment,b.handoff,
            b.deployment.name(),b.handoff.name(),False,False,b.deployment_id,b.deployment_status,
            b.deployment_source_pin,b.handoff_source_pin),o.deployment_zip,o.handoff_zip)
        material={"expected":asdict(e),"bundlePin":shape.declaration_pin,"runs":[deps[0],hrs[0]],
            "steps":[depsteps,handoffsteps],
            "deployments":[[x["id"],x["created_at"]] for x in o.deployments],
            "statuses":[[x["id"],x["created_at"]] for x in o.statuses]}
        pin=sha256(b"identity-v2-owning-native-declaration\0"+canonical(material)).hexdigest()
        return IdentityDeclaration(CONTRACT,shape.outcome,shape.declaration_pin,pin)
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError):
        raise ValueError(REFUSAL) from None
