"""Prospective fixed read-only native evidence acquisition for protected v2.

The owning public metadata is anonymous; only the same-repository artifact
API receives the scoped workflow token. No candidate executable, mailbox,
provider, arbitrary route, status write, deployment, or actual authority.
"""
from contextlib import contextmanager
from dataclasses import asdict, dataclass, field
from hashlib import sha1, sha256
from pathlib import PurePosixPath
import base64
import json
import os
import re
import signal
import ssl
import struct
import threading
import time
from urllib.error import HTTPError
from urllib.parse import quote, urlsplit, parse_qsl
from urllib.request import Request, HTTPSHandler, HTTPRedirectHandler, ProxyHandler, build_opener
from zipfile import BadZipFile

import identity_trigger_v2_artifact as artifact
import identity_trigger_v2_identity_bundle as bundle
import identity_trigger_v2_identity_native as identity
import identity_trigger_v2_native as native
import identity_trigger_v2_native_adapter as consumer
import identity_trigger_v2_upload_link as link
import identity_trigger_v2_composed as composed

OWN = "niobium-nz/Niobium.Invoicing"
PUBLIC = "niobium-nz/Niobium.Identity"
API = "https://api.github.com/repos/"
INVENTORY = "scripts/fixtures/identity-trigger-v2-inventory.json"
OWNING_DATA = "config/identity-v2-current-owning.json"
REFUSAL = "Identity trigger-only v2 native evidence acquisition refused."
MAX_META = 2 * 1024 * 1024
MAX_CALLS = 160
PAGE_SIZE = 100
MAX_DEPLOYMENT_PAGES = 32
REPOSITORY_IDS = {OWN: 1329624089, PUBLIC: 1286855126}
OUTER_SECONDS = 300
# GitHub's official Actions blob endpoint family, not an arbitrary Azure
# account or Location host. Unexpected provider dialect refuses, no retry.
STORAGE = re.compile(r"productionresultssa[0-9]{1,3}\.blob\.core\.windows\.net")
GUID = r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"
STORAGE_PATH = re.compile(r"/actions-results/"+GUID+r"/workflow-job-run-"+GUID+r"/artifacts/[0-9a-f]{64}\.zip")


def need(ok):
    if not ok:
        raise ValueError(REFUSAL)


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def storage_url(value):
    need(type(value) is str and 0 < len(value) <= 8192
         and all("!" <= x <= "~" for x in value))
    parsed = urlsplit(value)
    need(parsed.scheme == "https" and parsed.hostname is not None
         and parsed.netloc == parsed.hostname and STORAGE.fullmatch(parsed.hostname)
         and STORAGE_PATH.fullmatch(parsed.path) and 0 < len(parsed.query) <= 4096
         and not parsed.fragment and parsed.username is None and parsed.password is None)
    return value


def strict_json(raw):
    value=json.loads(raw.decode("utf-8",errors="strict"),
        object_pairs_hook=bundle.unique,parse_constant=bundle.reject_constant)
    need(type(value) in (dict,list))
    return value


def unique_header(headers,name):
    values=headers.get_all(name)
    need(values is None or (type(values) is list and len(values)==1))
    return None if values is None else values[0]


def body(response, maximum, deadline=None):
    need(response.status == 200 and type(maximum) is int and maximum>0)
    length=unique_header(response.headers,"Content-Length")
    encoding=unique_header(response.headers,"Content-Encoding")
    transport=unique_header(response.headers,"Transfer-Encoding")
    need(encoding is None or encoding=="identity")
    need(transport is None or (transport=="chunked" and length is None))
    if length is not None:
        need(re.fullmatch(r"[0-9]+",length) is not None and int(length)<=maximum)
    # One bounded underlying buffered read, not a read(n) that can
    # accumulate arbitrarily slow chunks while repeatedly resetting socket
    # timeouts. The actual outer signal deadline also spans every read.
    need(callable(getattr(response,"read1",None)))
    chunks=[];size=0
    while True:
        need(deadline is None or time.monotonic()<deadline)
        part=response.read1(min(65536,maximum+1-size))
        need(type(part) is bytes)
        if not part:break
        size+=len(part);need(size<=maximum);chunks.append(part)
    need(size>0 and (length is None or int(length)==size))
    return b"".join(chunks)


@contextmanager
def hard_deadline(seconds):
    # The prospective native publisher runs in its own ordinary Linux
    # Python process. Do not reset somebody else's timer or use an
    # unbounded alternate execution context.
    need(threading.current_thread() is threading.main_thread() and
         signal.getitimer(signal.ITIMER_REAL)==(0.0,0.0) and 0<seconds<=OUTER_SECONDS)
    previous=signal.getsignal(signal.SIGALRM)
    def expired(_signum,_frame):raise TimeoutError(REFUSAL)
    signal.signal(signal.SIGALRM,expired)
    signal.setitimer(signal.ITIMER_REAL,seconds)
    try:yield
    finally:
        signal.setitimer(signal.ITIMER_REAL,0)
        signal.signal(signal.SIGALRM,previous)


class NativeClient:
    """Private fixed routes only; constructing this class makes no requests."""
    def __init__(self, token, *, opener=None):
        need(type(token) is str and 0<len(token)<=4096 and re.fullmatch(r"[A-Za-z0-9_-]+",token))
        # The reviewed direct hosted route is not a workaround for a
        # required proxy or an ambient trust change. If either is present,
        # refuse rather than bypass that environment's network policy.
        blocked={"ssl_cert_file","ssl_cert_dir","sslkeylogfile","requests_ca_bundle","curl_ca_bundle",
                 "http_proxy","https_proxy","all_proxy"}
        need(not any(k.casefold() in blocked for k in os.environ))
        tls=ssl.create_default_context()
        tls.minimum_version=ssl.TLSVersion.TLSv1_2
        need(tls.verify_mode==ssl.CERT_REQUIRED and tls.check_hostname is True and tls.keylog_filename is None)
        self._token=token
        self._opener=opener if opener is not None else build_opener(ProxyHandler({}),NoRedirect(),HTTPSHandler(context=tls))
        self._calls=0
        self._deadline=time.monotonic()+OUTER_SECONDS

    def _open(self, request):
        self._calls+=1
        need(self._calls<=MAX_CALLS and time.monotonic()<self._deadline)
        return self._opener.open(request,timeout=min(20,self._deadline-time.monotonic()))

    def _api(self, role, path, *, page=False, deployment_page=False):
        need(role in (OWN,PUBLIC) and type(path) is str)
        decimal=r"[1-9][0-9]{0,15}"
        allowed=(r"/branches/main",r"/actions/workflows/"+(r"azure-deploy[.]yml" if role==OWN else r"(?:azure-deploy|request-test-email)[.]yml"),
          r"/actions/runs/"+decimal+r"(?:/attempts/"+decimal+r"(?:/jobs[?]per_page=100)?|/artifacts[?]per_page=100)?",
          r"/deployments[?]environment=test&per_page=100&page=[1-9][0-9]{0,2}",r"/deployments/"+decimal+r"/statuses[?]per_page=100&page=[1-9][0-9]{0,2}",
          r"/actions/artifacts/"+decimal,r"/git/(?:commits|trees)/[0-9a-f]{40}")
        files=(native.WORKFLOW_PATH,INVENTORY,OWNING_DATA) if role==OWN else identity.SOURCE_FILES
        if role==OWN:allowed+=(r"/branches/feature%2F(?:[A-Za-z0-9._-]|%2F){1,765}",)
        allowed+=tuple(r"/contents/"+re.escape(quote(f,safe="/"))+r"[?]ref=[0-9a-f]{40}" for f in files)
        need(any(re.fullmatch(pattern,path) is not None for pattern in allowed))
        headers={"Accept":"application/vnd.github+json","X-GitHub-Api-Version":"2022-11-28",
                 "User-Agent":"Niobium-v2-reviewed-native-evidence","Accept-Encoding":"identity"}
        if role==OWN:headers["Authorization"]="Bearer "+self._token
        request=Request(API+role+path,headers=headers,method="GET")
        with self._open(request) as response:
            links=response.headers.get_all("Link", [])
            need(len(links)<=1)
            if page:need(not links)
            value=strict_json(body(response,MAX_META,self._deadline))
            return (value,links[0] if links else None) if deployment_page else value

    @staticmethod
    def _id(value):
        need(artifact.positive(value));return str(value)

    @staticmethod
    def _sha(value):
        need(artifact.hex_id(value,40));return value

    def repo(self,role):
        # Fixed repository root (trailing slash is avoided for no redirect).
        need(role in (OWN,PUBLIC))
        headers={"Accept":"application/vnd.github+json","X-GitHub-Api-Version":"2022-11-28",
                 "User-Agent":"Niobium-v2-reviewed-native-evidence","Accept-Encoding":"identity"}
        if role==OWN:headers["Authorization"]="Bearer "+self._token
        with self._open(Request(API+role,headers=headers,method="GET")) as response:
            return strict_json(body(response,MAX_META,self._deadline))

    def main(self,role):return self._api(role,"/branches/main")
    def feature(self,branch):
        need(native.branch_valid(branch) and branch!=native.RESERVED_FEATURE)
        return self._api(OWN,"/branches/"+quote(branch,safe=""))
    def workflow(self,role,path):
        allowed=(native.WORKFLOW_PATH,) if role==OWN else (identity.DEPLOY_WORKFLOW,identity.HANDOFF_WORKFLOW)
        need(path in allowed)
        return self._api(role,"/actions/workflows/"+PurePosixPath(path).name)
    def run(self,role,run,attempt=None):
        path="/actions/runs/"+self._id(run)
        if attempt is not None:path+="/attempts/"+self._id(attempt)
        return self._api(role,path)
    def jobs(self,role,run,attempt):
        return self._api(role,"/actions/runs/"+self._id(run)+"/attempts/"+self._id(attempt)+"/jobs?per_page=100",page=True)
    def _deployment_pages(self,role,suffix,filters):
        # Complete fixed-route pagination, never follow an externally supplied URL.
        need(role in REPOSITORY_IDS)
        prefix=suffix+"?"+("environment=test&" if filters else "")+"per_page=100&page="
        rows=[]; last=None
        for page in range(1,MAX_DEPLOYMENT_PAGES+1):
            current,header=self._api(role,prefix+str(page),deployment_page=True)
            need(type(current) is list and 0<len(current)<=PAGE_SIZE)
            links={}
            if header is not None:
                need(type(header) is str and 0<len(header)<=4096)
                for part in header.split(","):
                    match=re.fullmatch(r'\s*<([^<>]+)>; rel="(first|prev|next|last)"\s*',part)
                    need(match is not None and match[2] not in links)
                    u=urlsplit(match[1]); params=parse_qsl(u.query,keep_blank_values=True,strict_parsing=True)
                    need(u.scheme=="https" and u.netloc=="api.github.com" and not u.fragment and
                         u.path in ("/repos/"+role+suffix,"/repositories/"+str(REPOSITORY_IDS[role])+suffix) and
                         len(params)==len(filters)+2 and len(dict(params))==len(params))
                    q=dict(params); raw=q.get("page")
                    need(q.get("per_page")==str(PAGE_SIZE) and all(q.get(k)==v for k,v in filters.items()) and
                         type(raw) is str and re.fullmatch(r"[1-9][0-9]{0,2}",raw) is not None and int(raw)<=MAX_DEPLOYMENT_PAGES)
                    links[match[2]]=int(raw)
            need((page==1 and "first" not in links and "prev" not in links) or
                 (page>1 and links.get("first")==1 and links.get("prev")==page-1))
            if "next" in links:
                need(len(current)==PAGE_SIZE and links["next"]==page+1 and links.get("last",0)>=page+1)
                if last is None:last=links["last"]
                else:need(last==links["last"])
            else:need("last" not in links and (page==1 if last is None else page==last))
            rows.extend(current)
            if "next" not in links:return consumer.bounded_native(rows)
        raise ValueError(REFUSAL)
    def deployments(self,role):
        return self._deployment_pages(role,"/deployments",{"environment":"test"})
    def statuses(self,role,deployment):
        return self._deployment_pages(role,"/deployments/"+self._id(deployment)+"/statuses",{})
    def artifacts(self,role,run):
        return self._api(role,"/actions/runs/"+self._id(run)+"/artifacts?per_page=100",page=True)
    def artifact(self,role,number):
        return self._api(role,"/actions/artifacts/"+self._id(number))
    def contents(self,role,source,path):
        allowed=(native.WORKFLOW_PATH,INVENTORY,OWNING_DATA) if role==OWN else identity.SOURCE_FILES
        need(path in allowed)
        return self._api(role,"/contents/"+quote(path,safe="/")+"?ref="+self._sha(source))
    def commit(self,role,source):
        return self._api(role,"/git/commits/"+self._sha(source))
    def tree(self,role,source):
        return self._api(role,"/git/trees/"+self._sha(source))
    def archive(self,number,size,digest):
        need(artifact.positive(number) and type(size) is int and 0<size<=artifact.MAX_ZIP and artifact.hex_id(digest,64))
        headers={"Accept":"application/vnd.github+json","X-GitHub-Api-Version":"2022-11-28",
                 "User-Agent":"Niobium-v2-reviewed-native-evidence","Authorization":"Bearer "+self._token,
                 "Accept-Encoding":"identity"}
        request=Request(API+OWN+"/actions/artifacts/"+str(number)+"/zip",headers=headers,method="GET")
        # Explicit single 302 native API hop, no automatic redirect or
        # bearer/token forwarding to the signed artifact storage URL.
        try:
            response=self._open(request)
        except HTTPError as response:
            with response:
                need(response.code==302)
                values=response.headers.get_all("Location")
                need(type(values) is list and len(values)==1)
                signed=storage_url(values[0])
        else:
            response.close()
            raise ValueError(REFUSAL)
        # No GitHub authentication, cookies, referer, or original headers.
        second=Request(signed,headers={"Accept-Encoding":"identity",
                       "User-Agent":"Niobium-v2-reviewed-native-evidence"},method="GET")
        with self._open(second) as response:
            raw=body(response,size,self._deadline)
            need(len(raw)==size and sha256(raw).hexdigest()==digest)
            return raw


def file_bytes(row,path):
    need(type(row) is dict and row.get("type")=="file" and row.get("path")==path
         and row.get("encoding")=="base64" and type(row.get("size")) is int and 0<row["size"]<=512*1024
         and type(row.get("content")) is str and len(row["content"])<=720000)
    text=row["content"].replace("\n","")
    decoded=base64.b64decode(text,validate=True)
    blob=sha1(f"blob {len(decoded)}\0".encode()+decoded).hexdigest()
    need(base64.b64encode(decoded).decode("ascii")==text and len(decoded)==row["size"] and row.get("sha")==blob)
    return decoded,identity.FilePin(blob,sha256(decoded).hexdigest())


def exact_files(api,role,source,paths):
    # Independently select ordinary Git tree paths, never executable content.
    commit=api.commit(role,source)
    need(commit.get("sha")==source and artifact.hex_id(commit.get("tree",{}).get("sha"),40))
    cache={};out={}
    def entries(tree):
        if tree not in cache:
            t=api.tree(role,tree)
            need(t.get("sha")==tree and t.get("truncated") is False and type(t.get("tree")) is list and len(t["tree"])<=1024
                 and all(type(x) is dict and type(x.get("path")) is str and "/" not in x["path"] and artifact.hex_id(x.get("sha"),40) for x in t["tree"])
                 and len({x["path"] for x in t["tree"]})==len(t["tree"]))
            cache[tree]=t["tree"]
        return cache[tree]
    for path in paths:
        current=commit["tree"]["sha"];parts=path.split("/")
        for i,part in enumerate(parts):
            same=[x for x in entries(current) if x["path"]==part]
            need(len(same)==1);entry=same[0]
            if i<len(parts)-1:
                need(entry.get("type")=="tree" and entry.get("mode")=="040000");current=entry["sha"]
            else:need(entry.get("type")=="blob" and entry.get("mode")=="100644")
        row=api.contents(role,source,path);raw,pin=file_bytes(row,path)
        need(pin.blob==entry["sha"]);out[path]=(row,raw,pin)
    return out


def selected(rows,key,value):
    need(type(rows) is list)
    found=[x for x in rows if type(x) is dict and x.get(key)==value]
    need(len(found)==1)
    return found[0]


def native_artifact(page,name,api,role,run):
    rows=consumer.unique_rows(page,"artifacts",64) if role==OWN else identity.rows(page,"artifacts",64)
    listing=selected(rows,"name",name)
    direct=api.artifact(role,listing["id"])
    need(direct.get("id")==listing["id"] and direct.get("name")==name
         and direct.get("size_in_bytes")==listing.get("size_in_bytes")
         and direct.get("digest")==listing.get("digest") and direct.get("expired") is False
         and listing.get("expired") is False and direct.get("workflow_run")==listing.get("workflow_run"))
    digest=direct.get("digest")
    need(type(digest) is str and digest.startswith("sha256:") and artifact.hex_id(digest[7:],64)
         and artifact.positive(direct.get("size_in_bytes")) and direct["workflow_run"]["id"]==run)
    return direct,digest[7:]


def source_section(workflow,job):
    marker="\n  "+job+":\n"
    need(workflow.count(marker)==1)
    tail=workflow.split(marker,1)[1]
    end=re.search(r"\n  [A-Za-z0-9_-]+:\n",tail)
    return tail if end is None else tail[:end.start()]


def source_anchor(workflow,job,step_name,source_id,action):
    section=source_section(workflow,job)
    exact="      - name: "+step_name+"\n        id: "+source_id+"\n        uses: "+action
    need(len(re.findall(re.escape(exact)+r"(?: #[^\n]+)?\n",section))==1)
    return section


def link_source(workflow,kind,workflow_blob,job,steps):
    logical=link.logical_job(kind);names=link.stage_names(kind);upload_id=link.upload_step(kind)
    section=source_anchor(workflow,logical,names[0],upload_id,link.ACTION)
    writer="      - name: "+names[1]+"\n        env:"
    upload="      - name: "+names[2]+"\n        uses: "+link.ACTION
    need(section.count(writer)==1 and len(re.findall(re.escape(upload)+r"(?: #[^\n]+)?\n",section))==1
         and section.index("      - name: "+names[0]+"\n")<section.index(writer)<section.index(upload))
    positions=tuple(s["number"] for s in steps)
    pin=sha256(b"identity-v2-reviewed-upload-source-position\0"+bundle.canonical({
        "workflowBlob":workflow_blob,"logicalJob":logical,"sourceId":upload_id,
        "action":link.ACTION,"names":names,"job":job,"positions":positions})).hexdigest()
    return link.SourceSteps(workflow_blob,job,*positions,link.ACTION,link.ACTION,pin)


def artifact_name(kind,run,attempt,head,trusted=None):
    suffix="-"+trusted if trusted is not None else ""
    return f"identity-v2-{kind}-{run}-{attempt}-{head}{suffix}"


@dataclass(frozen=True)
class ConsumerInput:
    expected: consumer.Expected
    observed: consumer.Observed = field(repr=False)
    links: tuple[link.Expected,...]
    observed_links: tuple[link.Observed,...] = field(repr=False)
    raw_links: tuple[bytes,...] = field(repr=False)
    link_artifacts: tuple[dict,...] = field(repr=False)


def acquire_consumer(api,r,*,branch=native.RESERVED_FEATURE):
    need(native.branch_valid(branch))
    head,baseline,run,attempt=r["candidate"],r["baseline"],r["candidateRun"],r["candidateAttempt"]
    candidate=exact_files(api,OWN,head,(native.WORKFLOW_PATH,INVENTORY))
    trusted=exact_files(api,OWN,baseline,(native.WORKFLOW_PATH,INVENTORY))
    workflow=candidate[native.WORKFLOW_PATH][1].decode("utf-8",errors="strict")
    need(candidate[native.WORKFLOW_PATH][2].blob==r["candidateWorkflowBlob"]
         and trusted[native.WORKFLOW_PATH][2].blob==r["candidateWorkflowBlob"]
         and candidate[INVENTORY][2].sha256==r["candidateInventory"]
         and trusted[INVENTORY][2].sha256==r["trustedInventory"])
    wf=api.workflow(OWN,native.WORKFLOW_PATH)
    need(wf.get("path")==native.WORKFLOW_PATH and wf.get("state")=="active" and artifact.positive(wf.get("id")))
    before=api.run(OWN,run);attempt_row=api.run(OWN,run,attempt);jobs_page=api.jobs(OWN,run,attempt)
    rows=consumer.unique_rows(jobs_page,"jobs",native.MAX_JOBS)
    jobs=[selected(rows,"name",name) for name in native.JOBS]
    source_steps=[]
    for name,logical in ((native.ADMIT,"admit"),(native.PUBLISHER,"publisher")):
        source_id=native.SOURCE_IDS[name];native_name=native.SOURCE_NAMES[name]
        source_anchor(workflow,logical,native_name,source_id,native.SOURCE_ACTION)
        job=jobs[native.JOBS.index(name)];step=selected(job["steps"],"name",native_name)
        source_steps.append(consumer.SourceStep(r["candidateWorkflowBlob"],job["id"],step["number"],source_id,native.SOURCE_ACTION,native_name))
    p=native.RunPin(OWN,run,attempt,branch,head,baseline,r["candidateWorkflowBlob"],
        trusted[native.WORKFLOW_PATH][2].blob,r["candidateInventory"],r["trustedInventory"],
        tuple(j["id"] for j in jobs),r["nativeDeployment"],r["nativeDeploymentStatus"])
    # Establish exact current run, successful native source/job gates and
    # active TEST deployment BEFORE reading any original archive bytes.
    preliminary=consumer.Expected(p,wf["id"],tuple(source_steps),(),())
    consumer.exact_run(preliminary,before);consumer.exact_run(preliminary,attempt_row)
    bindings={(x.job,x.number):x for x in source_steps};normalized=[];raw_jobs={}
    for row in rows:
        need(row["run_id"]==run and row["run_attempt"]==attempt and row["head_sha"]==head
             and row["head_branch"]==p.branch and row["html_url"] in consumer.native_job_url(run,row["id"])
             and type(row["steps"]) is list and len(row["steps"])<=native.MAX_STEPS)
        previous=0;steps=[]
        for step in row["steps"]:
            n=step.get("number");need(artifact.positive(n) and n>previous);previous=n
            binding=bindings.get((row["id"],n))
            if binding is not None:need(step["name"]==binding.name)
            steps.append(native.Step(step["name"],step["status"],step["conclusion"],
                binding.source_id if binding is not None else None,binding.action if binding is not None else None))
        normalized.append(native.Job(row["id"],run,attempt,head,row["name"],row["status"],row["conclusion"],tuple(steps)))
        raw_jobs[row["id"]]=row
    native.require_jobs(p,tuple(normalized))
    deployments=api.deployments(OWN);statuses=api.statuses(OWN,p.deployment)
    pre_observed=consumer.Observed(before,attempt_row,before,p.candidate_workflow_blob,p.trusted_workflow_blob,baseline,
        jobs_page,tuple(source_steps),deployments,statuses,{},(),(),(),b"",b"")
    consumer.normalize_deployment(preliminary,pre_observed,raw_jobs)
    page=api.artifacts(OWN,run)
    pins=[];artifact_rows=[];archives=[];links=[];observed_links=[];raw_links=[];link_rows=[];associations=[]
    for kind,job_name in zip(link.KINDS,consumer.UPLOAD_JOBS,strict=True):
        source=baseline if kind=="trusted" else None
        row,digest=native_artifact(page,artifact_name(kind,run,attempt,head,source),api,OWN,run)
        trx=artifact.ArtifactPin(OWN,kind,run,attempt,head,source,row["id"],row["size_in_bytes"],digest);trx.name()
        consumer.artifact_coords(row,trx,p)
        job=jobs[native.JOBS.index(job_name)]
        steps=tuple(selected(job["steps"],"name",name) for name in link.stage_names(kind))
        need(all(s["status"]=="completed" and s["conclusion"]=="success" for s in steps)
             and steps[0]["number"]<steps[1]["number"]<steps[2]["number"])
        step_pin=link_source(workflow,kind,r["candidateWorkflowBlob"],job["id"],steps)
        record=link.make_record(kind,head,str(run),str(attempt),head,source,str(trx.artifact),trx.digest,
            supplied_logical_job=link.logical_job(kind),supplied_upload_step=link.upload_step(kind))
        linkrow,linkdigest=native_artifact(page,record.name(),api,OWN,run)
        linkpin=link.LinkArchive(linkrow["id"],linkrow["size_in_bytes"],linkdigest,sha256(link.record_bytes(record)).hexdigest())
        link.valid_archive(linkpin)
        le=link.Expected(record,trx,linkpin,step_pin)
        composed.artifact_row(linkrow,le,p)
        lo=link.Observed(record,trx,linkpin,step_pin,record.name(),False,
             tuple(s["name"] for s in steps),tuple(s["number"] for s in steps),
             tuple(s["status"] for s in steps),tuple(s["conclusion"] for s in steps))
        # Each exact original archive is downloaded once only, never unpacked to disk.
        raw=api.archive(linkpin.artifact,linkpin.size,linkpin.digest)
        result=link.verify_link(le,lo,raw)
        associations.append(consumer.UploadAssociation(result.workflow_blob,result.kind,result.job,result.number,
            result.artifact,result.size,result.digest,result.source_output_pin))
        pins.append(trx);artifact_rows.append(row);archives.append(api.archive(trx.artifact,trx.size,trx.digest))
        links.append(le);observed_links.append(lo);raw_links.append(raw);link_rows.append(linkrow)
    need(api.deployments(OWN)==deployments and api.statuses(OWN,p.deployment)==statuses
         and api.artifacts(OWN,run)==page)
    after=api.run(OWN,run)
    e=consumer.Expected(p,wf["id"],tuple(source_steps),tuple(pins),tuple(associations))
    o=consumer.Observed(before,attempt_row,after,p.candidate_workflow_blob,p.trusted_workflow_blob,baseline,
         jobs_page,tuple(source_steps),deployments,statuses,page,tuple(artifact_rows),tuple(associations),
         tuple(archives),candidate[INVENTORY][1],trusted[INVENTORY][1])
    consumer.verify_native_consumer(e,o)
    return ConsumerInput(e,o,tuple(links),tuple(observed_links),tuple(raw_links),tuple(link_rows))


def receipt_member(raw,name):
    # Same exact one-member bounds before any inflate as the reviewed
    # supplied-byte verifier. Values select only fixed public native routes;
    # no receipt value can become a credential, URL or executable input.
    need(type(raw) is bytes and 22<=len(raw)<=bundle.MAX_ZIP)
    end=len(raw)-22
    sig,disk,directory_disk,entries_disk,entries,central_size,offset,comment=struct.unpack_from("<4s4H2IH",raw,end)
    need(sig==b"PK\x05\x06" and disk==directory_disk==comment==0 and entries_disk==entries==1
         and 46<=central_size<=1024 and 0<offset<end and offset+central_size==end
         and raw[offset:offset+4]==b"PK\x01\x02")
    compressed,size=struct.unpack_from("<2I",raw,offset+20)
    need(0<compressed<=bundle.MAX_ZIP and 0<size<=bundle.MAX_MEMBER)
    value=artifact.verified_members(raw,(name,))[name]
    need(len(value)==size)
    return bundle.parse_canonical(value,bundle.MAX_MEMBER),sha256(value).hexdigest()


def native_number(value):
    need(bundle.decimal(value))
    number=int(value);need(artifact.positive(number));return number


@dataclass(frozen=True)
class IdentityInput:
    expected: identity.Expected
    observed: identity.Observed = field(repr=False)
    native_pin: str


def acquire_identity(api,deployment_zip,handoff_zip):
    d,d_member=receipt_member(deployment_zip,bundle.DEPLOYMENT_MEMBER)
    h,h_member=receipt_member(handoff_zip,bundle.HANDOFF_MEMBER)
    need(type(d) is dict and type(h) is dict and artifact.hex_id(d.get("source"),40)
         and d.get("contract")=="identity-deployment-handoff-v1" and d.get("tier")=="test"
         and d.get("job")=="test" and d.get("service")=="niobiumidentity"
         and h.get("contract")=="identity-notification-handoff-v1" and h.get("outcome")=="handoff-accepted"
         and h.get("receiptVerified") is False and h.get("loginCompleted") is False
         and d["source"]==h.get("source") and h.get("requestAttempt")=="1"
         and d.get("run")==h.get("deploymentRun") and d.get("attempt")==h.get("deploymentAttempt")
         and artifact.hex_id(d.get("packageSha256"),64))
    source=d["source"];dr=native_number(d["run"]);da=native_number(d["attempt"])
    hr=native_number(h["requestRun"]);ha=1;dj=native_number(h["deploymentJob"])
    did=native_number(h["deployment"]);ds=native_number(h["deploymentStatus"])
    dart=native_number(h["deploymentArtifact"])
    need(dr!=hr)
    repo=api.repo(PUBLIC)
    need(repo.get("full_name")==PUBLIC and artifact.positive(repo.get("id"))
         and repo.get("private") is False and repo.get("default_branch")=="main")
    rid=repo["id"]
    initial_main=api.main(PUBLIC);identity.protected_main(initial_main,source)
    files=exact_files(api,PUBLIC,source,identity.SOURCE_FILES)
    source_rows=tuple(files[path][0] for path in identity.SOURCE_FILES)
    source_pins=tuple(files[path][2] for path in identity.SOURCE_FILES)
    dw=api.workflow(PUBLIC,identity.DEPLOY_WORKFLOW);hw=api.workflow(PUBLIC,identity.HANDOFF_WORKFLOW)
    dwid,hwid=dw.get("id"),hw.get("id")
    need(artifact.positive(dwid) and artifact.positive(hwid) and dwid!=hwid)
    dep_pin=identity.source_pin(source,dwid,identity.DEPLOY_FILES,
         tuple(files[path][2] for path in identity.DEPLOY_FILES))
    handoff_pin=identity.source_pin(source,hwid,identity.HANDOFF_FILES,
         tuple(files[path][2] for path in identity.HANDOFF_FILES))
    def snapshot(main_before=None):
        if main_before is None:main_before=api.main(PUBLIC)
        db=api.run(PUBLIC,dr);dt=api.run(PUBLIC,dr,da)
        hb=api.run(PUBLIC,hr);ht=api.run(PUBLIC,hr,ha)
        d_jobs=api.jobs(PUBLIC,dr,da);h_jobs=api.jobs(PUBLIC,hr,ha)
        deployment_jobs=identity.rows(d_jobs,"jobs",64)
        selected(deployment_jobs,"id",dj)
        handoff_jobs=identity.rows(h_jobs,"jobs",64)
        h_matches=[j for j in handoff_jobs if type(j.get("steps")) is list and
                   sum(1 for step in j["steps"] if step.get("name")==identity.HANDOFF_STEPS[-1])==1]
        need(len(h_matches)==1 and artifact.positive(h_matches[0].get("id")))
        hj=h_matches[0]["id"]
        deployments=api.deployments(PUBLIC);statuses=api.statuses(PUBLIC,did)
        d_page=api.artifacts(PUBLIC,dr);h_page=api.artifacts(PUBLIC,hr)
        d_name=artifact_name("deployment",dr,da,source)
        h_name=artifact_name("handoff",hr,ha,source)
        d_row,d_digest=native_artifact(d_page,d_name,api,PUBLIC,dr)
        h_row,h_digest=native_artifact(h_page,h_name,api,PUBLIC,hr)
        need(d_row["id"]==dart and d_row["size_in_bytes"]==len(deployment_zip)
             and h_row["size_in_bytes"]==len(handoff_zip)
             and d_digest==sha256(deployment_zip).hexdigest()
             and h_digest==sha256(handoff_zip).hexdigest())
        # The original owning bytes already came from the independently
        # reviewed bounded request. No cross-repo token or owning download.
        dp=bundle.ArtifactPin("deployment",source,str(dr),str(da),str(dj),str(dart),len(deployment_zip),d_digest)
        hp=bundle.ArtifactPin("handoff",source,str(hr),str(ha),str(hj),str(h_row["id"]),len(handoff_zip),h_digest)
        b=bundle.Expected(PUBLIC,rid,source,dp,hp,str(did),str(ds),d["packageSha256"],d_member,h_member,dep_pin,handoff_pin)
        e=identity.Expected(b,dwid,hwid,source_pins)
        de=api.run(PUBLIC,dr);he=api.run(PUBLIC,hr);main_after=api.main(PUBLIC)
        o=identity.Observed(repo,main_before,main_after,dw,hw,source_rows,db,dt,de,hb,ht,he,
             d_jobs,h_jobs,deployments,statuses,d_page,h_page,d_row,h_row,deployment_zip,handoff_zip)
        result=identity.verify_identity_native(e,o)
        return e,o,result
    # Independently authenticated native currentness is not self-declared by
    # the raw request. Reopen mutable exact native metadata twice, reuse only
    # immutable exact source bytes and original already supplied ZIPs.
    first,first_observed,first_result=snapshot(initial_main)
    second,observed,result=snapshot()
    need(first==second and first_result==result and first_observed.deployments==observed.deployments
         and first_observed.statuses==observed.statuses)
    return IdentityInput(first,observed,first_result.native_shape_pin)


def _acquire(api,raw_request,expected_request_pin):
    try:
        need(artifact.hex_id(expected_request_pin,64) and type(raw_request) is bytes
             and 0<len(raw_request)<=bundle.MAX_REQUEST and sha256(raw_request).hexdigest()==expected_request_pin)
        envelope=bundle.parse_canonical(raw_request,bundle.MAX_REQUEST,newline=True)
        need(type(envelope) is dict and set(envelope)=={"schema","request","identityReceipts"}
             and type(envelope["schema"]) is int and envelope["schema"]==2)
        r=envelope["request"];bundle.valid_request(r)
        receipts=envelope["identityReceipts"]
        need(type(receipts) is dict and set(receipts)=={"deploymentZip","handoffZip"})
        dz=bundle.decode_zip(receipts["deploymentZip"]);hz=bundle.decode_zip(receipts["handoffZip"])
        # Qualify owning handoff and independent receipt pin before own
        # original consumer archives are requested.
        i=acquire_identity(api,dz,hz)
        need(identity.verify_identity_native(i.expected,i.observed).bundle_pin==r["identityHandoffPin"])
        c=acquire_consumer(api,r)
        expected=composed.Expected(r,expected_request_pin,c.expected,c.links,i.expected,i.native_pin)
        observed=composed.Observed(raw_request,c.observed,c.observed_links,c.raw_links,c.link_artifacts,i.observed)
        return composed.verify_composed(expected,observed)
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError,
            OSError,HTTPError,RuntimeError,BadZipFile,struct.error):
        raise ValueError(REFUSAL) from None


def acquire_evidence(token,raw_request,expected_request_pin):
    """Only prospective trusted publisher entry; categorical digest result."""
    try:
        with hard_deadline(OUTER_SECONDS):
            return _acquire(NativeClient(token),raw_request,expected_request_pin)
    except (ValueError,TypeError,AttributeError,OSError,RuntimeError):
        raise ValueError(REFUSAL) from None

def owning_coordinates(raw_request,expected_request_pin):
    """Reparse original immutable owning ZIPs without any native acquisition."""
    need(type(raw_request) is bytes and 0<len(raw_request)<=bundle.MAX_REQUEST
         and sha256(raw_request).hexdigest()==expected_request_pin)
    envelope=bundle.parse_canonical(raw_request,bundle.MAX_REQUEST,newline=True)
    need(type(envelope) is dict and set(envelope)=={"schema","request","identityReceipts"}
         and type(envelope["schema"]) is int and envelope["schema"]==2)
    bundle.valid_request(envelope["request"])
    receipts=envelope["identityReceipts"]
    need(type(receipts) is dict and set(receipts)=={"deploymentZip","handoffZip"})
    dz=bundle.decode_zip(receipts["deploymentZip"]);hz=bundle.decode_zip(receipts["handoffZip"])
    return owning_from_zips(dz,hz)

def owning_from_zips(dz,hz):
    d,_=receipt_member(dz,bundle.DEPLOYMENT_MEMBER);h,_=receipt_member(hz,bundle.HANDOFF_MEMBER)
    need(artifact.hex_id(d["source"],40) and h["source"]==d["source"]
         and h["deploymentRun"]==d["run"] and h["deploymentAttempt"]==d["attempt"])
    return {"source":d["source"],"deploymentRun":native_number(d["run"]),
        "deploymentAttempt":native_number(d["attempt"]),"handoffRun":native_number(h["requestRun"]),
        "deployment":native_number(h["deployment"]),"deploymentStatus":native_number(h["deploymentStatus"])}


def publication_evidence(token,raw_request,expected_request_pin):
    """Exact categorical output for the separate protected status step."""
    try:
        composition=acquire_evidence(token,raw_request,expected_request_pin)
        owning=owning_coordinates(raw_request,expected_request_pin)
        result={"schema":1,"contract":bundle.CONTRACT,"composition":asdict(composition),"owning":owning}
        result["publicationPin"]=sha256(b"identity-v2-protected-publication-proof\0"+bundle.canonical(result)).hexdigest()
        return result
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError,
            OSError,RuntimeError,BadZipFile,struct.error):
        raise ValueError(REFUSAL) from None


_STEADY_FIELDS=frozenset({"source","candidate","branch","candidateRun","candidateAttempt","candidateWorkflowBlob",
    "candidateInventory","trustedInventory","sourceContractPin","owningDataPin"})


def steady_fence(api,expected):
    repo=api.repo(OWN);m=api.main(OWN);head=api.feature(expected["branch"])
    need(consumer.repo(repo) and repo.get("private") is False and repo.get("default_branch")=="main"
         and m.get("name")=="main" and m.get("protected") is True and m.get("commit",{}).get("sha")==expected["source"]
         and head.get("name")==expected["branch"] and head.get("commit",{}).get("sha")==expected["candidate"])


def steady_data(raw,pin):
    need(type(raw) is bytes and 0<len(raw)<=bundle.MAX_REQUEST and sha256(raw).hexdigest()==pin)
    value=bundle.parse_canonical(raw,bundle.MAX_REQUEST,newline=True)
    need(type(value) is dict and set(value)=={"schema","identityReceipts"} and type(value["schema"]) is int and value["schema"]==1
         and type(value["identityReceipts"]) is dict and set(value["identityReceipts"])=={"deploymentZip","handoffZip"})
    return (bundle.decode_zip(value["identityReceipts"]["deploymentZip"]),bundle.decode_zip(value["identityReceipts"]["handoffZip"]))


def steady_owning_coordinates(raw,pin):
    return owning_from_zips(*steady_data(raw,pin))


def _acquire_steady(api,expected):
    """Ordinary protected-main caller only, after independent exact source/registry admission.

    Candidate data is fixed original bounded receipts, not executable; the owning
    native verifier authenticates both before any consumer archive acquisition.
    Initial cutover stays on the separate reserved reviewed request path.
    """
    try:
        need(type(expected) is dict and set(expected)==_STEADY_FIELDS
             and all(artifact.hex_id(expected[k],40) for k in ("source","candidate","candidateWorkflowBlob"))
             and expected["source"]!=expected["candidate"] and native.branch_valid(expected["branch"])
             and expected["branch"]!=native.RESERVED_FEATURE
             and all(artifact.positive(expected[k]) for k in ("candidateRun","candidateAttempt"))
             and all(artifact.hex_id(expected[k],64) for k in ("candidateInventory","trustedInventory","sourceContractPin","owningDataPin")))
        steady_fence(api,expected)
        files=exact_files(api,OWN,expected["candidate"],(OWNING_DATA,))
        dz,hz=steady_data(files[OWNING_DATA][1],expected["owningDataPin"])
        i=acquire_identity(api,dz,hz)
        own=identity.verify_identity_native(i.expected,i.observed)
        deployments=consumer.bounded_native(api.deployments(OWN));d=deployments[0]
        need(d.get("sha")==expected["candidate"])
        statuses=consumer.bounded_native(api.statuses(OWN,d["id"]));status=statuses[0]
        # Existing strict normalizer establishes exact native job/parent,
        # active current TEST and chronological identity before archive access.
        r={**expected,"baseline":expected["source"],"nativeDeployment":d["id"],"nativeDeploymentStatus":status["id"]}
        c=acquire_consumer(api,r,branch=expected["branch"])
        composed.bind_links(c.expected,c.observed,c.links,c.observed_links,c.raw_links,c.link_artifacts)
        actual=consumer.verify_native_consumer(c.expected,c.observed)
        need(actual.contract==own.contract==bundle.CONTRACT and own.outcome=="handoff-accepted"
             and api.deployments(OWN)==deployments and api.statuses(OWN,d["id"])==statuses)
        steady_fence(api,expected)
        # The owning proof already obtained two full native snapshots. Recheck
        # only the exact current immutable run/source and deployment metadata
        # after consumer capture, without a second full anonymous acquisition.
        b=i.expected.bundle
        identity.protected_main(api.main(PUBLIC),b.source)
        need(api.deployments(PUBLIC)==i.observed.deployments
             and api.statuses(PUBLIC,int(b.deployment_id))==i.observed.statuses
             and api.run(PUBLIC,int(b.deployment.run))==i.observed.deployment_after
             and api.run(PUBLIC,int(b.handoff.run))==i.observed.handoff_after)
        identity.protected_main(api.main(PUBLIC),b.source)
        need(api.run(OWN,expected["candidateRun"])==c.observed.latest_after)
        steady_fence(api,expected)
        result={"schema":1,"contract":bundle.CONTRACT,"source":expected["source"],"candidate":expected["candidate"],
            "branch":expected["branch"],"run":expected["candidateRun"],"attempt":expected["candidateAttempt"],
            "sourceContractPin":expected["sourceContractPin"],"owningDataPin":expected["owningDataPin"],
            "consumerPin":actual.declaration_pin,"identityBundlePin":own.bundle_pin,"identityNativePin":own.native_shape_pin,
            "deployment":d["id"],"deploymentStatus":status["id"],
            "owning":{"source":b.source,"deploymentRun":int(b.deployment.run),"deploymentAttempt":int(b.deployment.attempt),
                      "handoffRun":int(b.handoff.run),"deployment":int(b.deployment_id),"deploymentStatus":int(b.deployment_status)}}
        result["declarationPin"]=sha256(b"identity-v2-steady-native-proof\0"+bundle.canonical(result)).hexdigest()
        return result
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError,
            OSError,HTTPError,RuntimeError,BadZipFile,struct.error):
        raise ValueError(REFUSAL) from None


def acquire_steady_evidence(token,expected):
    # The fixed protected-main controller establishes source admission. This
    # bounded read-only adapter grants no publisher or downstream authority.
    try:
        with hard_deadline(OUTER_SECONDS):
            return _acquire_steady(NativeClient(token),expected)
    except (ValueError,TypeError,AttributeError,OSError,RuntimeError):
        raise ValueError(REFUSAL) from None

_TERMINAL_FIELDS=frozenset({"schema","contract","issuer","source","main","baseline","candidate","branch","run","attempt",
    "sourceContractPin","owningInputPin","consumerPin","identityBundlePin","identityNativePin","owning","deployment",
    "deploymentStatus","publisherRun","publisherAttempt","publisherJob","workflowBlob","issuerSourcePin","phasePin",
    "proofPin","statusId","receiptPin"})


def terminal_shape(row,expected):
    """Exact categorical original receipt; native source/issuer admission is separate."""
    need(type(expected) is dict and set(expected)=={"candidate","publisherRun","source","branch","statusId"}
         and type(row) is dict and set(row)==_TERMINAL_FIELDS and type(row["schema"]) is int and row["schema"]==1
         and row["contract"]==bundle.CONTRACT and row["issuer"] in ("steady","transition")
         and all(artifact.hex_id(row[k],40) for k in ("source","main","baseline","candidate","workflowBlob"))
         and all(artifact.hex_id(row[k],64) for k in ("sourceContractPin","owningInputPin","consumerPin","identityBundlePin",
             "identityNativePin","issuerSourcePin","phasePin","proofPin","receiptPin"))
         and all(artifact.positive(row[k]) for k in ("run","attempt","deployment","deploymentStatus","publisherRun","publisherAttempt","publisherJob","statusId"))
         and row["publisherAttempt"]==1 and row["run"]!=row["publisherRun"] and row["candidate"]!=row["main"]
         and row["candidate"]==expected["candidate"] and row["publisherRun"]==expected["publisherRun"]
         and row["source"]==expected["source"] and row["statusId"]==expected["statusId"])
    if row["issuer"]=="steady":
        need(expected["branch"]=="main" and row["source"]==row["main"]==row["baseline"]
             and native.branch_valid(row["branch"]) and row["branch"]!=native.RESERVED_FEATURE)
    else:
        need(expected["branch"]=="identity-v2-transition" and len({row[k] for k in ("source","main","baseline","candidate")})==4
             and row["branch"]==native.RESERVED_FEATURE)
    owning=row["owning"]
    need(type(owning) is dict and set(owning)=={"source","deploymentRun","deploymentAttempt","handoffRun","deployment","deploymentStatus"}
         and artifact.hex_id(owning["source"],40) and all(artifact.positive(owning[k]) for k in owning if k!="source")
         and owning["deploymentRun"]!=owning["handoffRun"])
    unsigned={k:v for k,v in row.items() if k!="receiptPin"}
    need(row["receiptPin"]==sha256(b"identity-v2-native-terminal-receipt\0"+bundle.canonical(unsigned)).hexdigest())
    return row


def _read_terminal_archive(api,expected):
    try:
        need(type(expected) is dict and set(expected)=={"candidate","publisherRun","source","branch","statusId"}
             and all(artifact.hex_id(expected[k],40) for k in ("candidate","source"))
             and all(artifact.positive(expected[k]) for k in ("publisherRun","statusId"))
             and expected["branch"] in ("main","identity-v2-transition"))
        run=expected["publisherRun"]
        name=f"identity-v2-publisher-{run}-1-{expected['candidate']}"
        page=api.artifacts(OWN,run);item,digest=native_artifact(page,name,api,OWN,run)
        origin=item["workflow_run"]
        need(origin.get("repository_id")==consumer.RID and type(origin.get("repository_id")) is int
             and origin.get("head_repository_id")==consumer.RID and type(origin.get("head_repository_id")) is int
             and origin.get("head_sha")==expected["source"] and origin.get("head_branch")==expected["branch"]
             and 22<=item["size_in_bytes"]<=bundle.MAX_ZIP)
        raw=api.archive(item["id"],item["size_in_bytes"],digest)
        need(sha256(raw).hexdigest()==digest and len(raw)==item["size_in_bytes"])
        value,member=receipt_member(raw,"receipt.json")
        identity.clock(item.get("created_at"))
        need(api.artifacts(OWN,run)==page)
        return {"receipt":terminal_shape(value,expected),"artifact":item["id"],"size":len(raw),"digest":digest,"memberDigest":member,"createdAt":item["created_at"]}
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError,
            OSError,HTTPError,RuntimeError,BadZipFile,struct.error):
        raise ValueError(REFUSAL) from None


def read_terminal_archive(token,expected):
    """Fixed same-repository original categorical ZIP only; no source/operation authority."""
    try:
        with hard_deadline(OUTER_SECONDS):
            return _read_terminal_archive(NativeClient(token),expected)
    except (ValueError,TypeError,AttributeError,OSError,RuntimeError):
        raise ValueError(REFUSAL) from None
