"""Invented intercepts for actual native acquisition; no live network."""
import base64
from copy import deepcopy
from dataclasses import replace
from email.message import Message
from hashlib import sha1,sha256
from io import BytesIO
from pathlib import Path
import os,signal,ssl,time
import unittest
from unittest.mock import patch
from urllib.error import HTTPError

import identity_trigger_v2_evidence_acquisition as acq
import identity_trigger_v2_native as native
import identity_trigger_v2_native_adapter as consumer
import identity_trigger_v2_identity_native as identity
import identity_trigger_v2_identity_bundle as bundle
import identity_trigger_v2_upload_link as link
from test_identity_trigger_v2_native_adapter import fixture as consumer_fixture
from test_identity_trigger_v2_identity_native import fixture as identity_fixture
from test_identity_trigger_v2_identity_bundle import request,wrapper,zip_member

ROOT=Path(__file__).resolve().parents[1]


def digest(b):return sha256(b).hexdigest()


def file(path,raw):
    return {"type":"file","path":path,"size":len(raw),"encoding":"base64",
        "sha":sha1(f"blob {len(raw)}\0".encode()+raw).hexdigest(),"content":base64.b64encode(raw).decode()}


class FixtureAPI:
    def __init__(self,branch=native.RESERVED_FEATURE):
        ce,co=consumer_fixture();co=deepcopy(co)
        ie,io=identity_fixture();self.identity_expected=ie;self.identity_observed=io
        actual=(ROOT/native.WORKFLOW_PATH).read_bytes()
        path=native.WORKFLOW_PATH;workflow=file(path,actual)
        p=replace(ce.run,branch=branch,candidate_workflow_blob=workflow["sha"],
            trusted_workflow_blob=workflow["sha"])
        self.consumer_pin=p
        for row in (co.latest_before,co.attempt,co.latest_after):
            row["head_branch"]=p.branch
        for job in co.jobs["jobs"]:
            job["head_branch"]=p.branch
            if job["name"] in native.SOURCE_IDS:
                actual_steps=native.required_steps(p)[job["name"]]+(native.SOURCE_NAMES[job["name"]],)
                job["steps"]=[{"number":i,"name":name,"status":"completed","conclusion":"success"}
                    for i,name in enumerate(actual_steps,1)]
        for row in (*co.artifact_list["artifacts"],*co.artifacts):
            row["workflow_run"]["head_branch"]=p.branch
        self.consumer_observed=co
        self.archives={x.artifact:raw for x,raw in zip(ce.artifact_pins,co.archives,strict=True)}
        for i,(kind,trx,job_name) in enumerate(zip(link.KINDS,ce.artifact_pins,consumer.UPLOAD_JOBS,strict=True)):
            job=next(j for j in co.jobs["jobs"] if j["name"]==job_name)
            n=next(s["number"] for s in job["steps"] if s["name"]==link.stage_names(kind)[0])
            for step in job["steps"]:
                if step["number"]>n:step["number"]+=2
            for offset,name in enumerate(link.stage_names(kind)[1:],1):
                job["steps"].append({"name":name,"number":n+offset,"status":"completed","conclusion":"success"})
            job["steps"].sort(key=lambda s:s["number"])
            record=link.make_record(kind,p.head,str(p.run),str(p.attempt),p.head,trx.trusted,
               str(trx.artifact),trx.digest,supplied_logical_job=link.logical_job(kind),supplied_upload_step=link.upload_step(kind))
            raw=zip_member(link.LINK_MEMBER,link.record_bytes(record))
            row={"id":1000+i,"name":record.name(),"size_in_bytes":len(raw),"digest":"sha256:"+digest(raw),
                 "expired":False,"workflow_run":{"id":p.run,"repository_id":consumer.RID,
                    "head_repository_id":consumer.RID,"head_sha":p.head,"head_branch":p.branch}}
            co.artifact_list["artifacts"].append(row);co.artifact_list["total_count"]+=1
            self.archives[row["id"]]=raw
        self.files={(acq.OWN,p.head):{path:workflow,acq.INVENTORY:file(acq.INVENTORY,co.candidate_inventory)},
            (acq.OWN,p.trusted):{path:workflow,acq.INVENTORY:file(acq.INVENTORY,co.trusted_inventory)},
            (acq.PUBLIC,ie.bundle.source):dict(zip(identity.SOURCE_FILES,io.source_files,strict=True))}
        self.owning_raw=bundle.canonical({"schema":1,"identityReceipts":{
            "deploymentZip":base64.b64encode(io.deployment_zip).decode("ascii"),
            "handoffZip":base64.b64encode(io.handoff_zip).decode("ascii")}})+b"\n"
        self.files[(acq.OWN,p.head)][acq.OWNING_DATA]=file(acq.OWNING_DATA,self.owning_raw)
        self.own_main={"name":"main","protected":True,"commit":{"sha":p.trusted}}
        self.own_branch={"name":p.branch,"protected":False,"commit":{"sha":p.head}}
        self.trees={};self.commits={};counter=0
        for key,files in self.files.items():
            root={}
            for name,row in files.items():
                directory=root;parts=name.split("/")
                for part in parts[:-1]:directory=directory.setdefault(part,{})
                directory[parts[-1]]={"blob":row["sha"]}
            def emit(directory):
                nonlocal counter
                counter+=1;treeid=sha1(f"invented tree {counter}".encode()).hexdigest()
                tree=[]
                for name,val in directory.items():
                    tree.append({"path":name,"type":"blob","mode":"100644","sha":val["blob"]}
                        if "blob" in val else {"path":name,"type":"tree","mode":"040000","sha":emit(val)})
                self.trees[(key[0],treeid)]={"sha":treeid,"truncated":False,"tree":tree}
                return treeid
            self.commits[key]={"sha":key[1],"tree":{"sha":emit(root)}}
        self.downloads=[]

    def repo(self,role):
        return deepcopy(self.identity_observed.repo if role==acq.PUBLIC else {"id":consumer.RID,"full_name":acq.OWN,"private":False,"default_branch":"main"})
    def main(self,role):
        return deepcopy(self.identity_observed.main_before if role==acq.PUBLIC else self.own_main)
    def feature(self,branch):
        return deepcopy(self.own_branch)
    def workflow(self,role,path):
        if role==acq.OWN:return {"id":91,"path":path,"state":"active"}
        return deepcopy(self.identity_observed.deployment_workflow if path==identity.DEPLOY_WORKFLOW else self.identity_observed.handoff_workflow)
    def run(self,role,run,attempt=None):
        if role==acq.OWN:
            return deepcopy(self.consumer_observed.attempt if attempt is not None else self.consumer_observed.latest_before)
        o=self.identity_observed
        is_deploy=run==int(self.identity_expected.bundle.deployment.run)
        return deepcopy((o.deployment_attempt if attempt is not None else o.deployment_before) if is_deploy
                        else (o.handoff_attempt if attempt is not None else o.handoff_before))
    def jobs(self,role,run,attempt):
        if role==acq.OWN:return deepcopy(self.consumer_observed.jobs)
        return deepcopy(self.identity_observed.deployment_jobs if run==int(self.identity_expected.bundle.deployment.run)
                        else self.identity_observed.handoff_jobs)
    def deployments(self,role):return deepcopy(self.consumer_observed.deployments if role==acq.OWN else self.identity_observed.deployments)
    def statuses(self,role,deployment):return deepcopy(self.consumer_observed.statuses if role==acq.OWN else self.identity_observed.statuses)
    def artifacts(self,role,run):
        if role==acq.OWN:return deepcopy(self.consumer_observed.artifact_list)
        return deepcopy(self.identity_observed.deployment_artifacts if run==int(self.identity_expected.bundle.deployment.run)
                        else self.identity_observed.handoff_artifacts)
    def artifact(self,role,number):
        if role==acq.OWN:return deepcopy(next(r for r in self.consumer_observed.artifact_list["artifacts"] if r["id"]==number))
        return deepcopy(self.identity_observed.deployment_artifact if number==int(self.identity_expected.bundle.deployment.artifact)
                        else self.identity_observed.handoff_artifact)
    def contents(self,role,source,path):return deepcopy(self.files[(role,source)][path])
    def commit(self,role,source):return deepcopy(self.commits[(role,source)])
    def tree(self,role,source):return deepcopy(self.trees[(role,source)])
    def archive(self,number,size,pin):
        raw=self.archives[number];assert len(raw)==size and digest(raw)==pin
        self.downloads.append(number);return raw


def request_fixture():
    api=FixtureAPI();p=api.consumer_pin
    r=request("9"*64)
    r.update(candidate=p.head,baseline=p.trusted,candidateRun=p.run,candidateAttempt=p.attempt,
        candidateWorkflowBlob=p.candidate_workflow_blob,candidateInventory=p.candidate_inventory,
        trustedInventory=p.trusted_inventory,nativeDeployment=p.deployment,nativeDeploymentStatus=p.deployment_status)
    r["currentMain"]="f"*40
    ci=acq.acquire_consumer(api,r)
    r["consumerShapePin"]=consumer.verify_native_consumer(ci.expected,ci.observed).declaration_pin
    dz,hz=api.identity_observed.deployment_zip,api.identity_observed.handoff_zip
    ii=acq.acquire_identity(api,dz,hz)
    r["identityHandoffPin"]=identity.verify_identity_native(ii.expected,ii.observed).bundle_pin
    api.downloads.clear()
    return bundle.canonical(wrapper(r,dz,hz))+b"\n",api


class ActualAcquisitionTests(unittest.TestCase):
    def test_exact_native_combined_current_metadata_and_original_download_once(self):
        raw,api=request_fixture()
        got=acq._acquire(api,raw,digest(raw))
        self.assertEqual(got.request_pin,digest(raw));self.assertEqual(got.contract,bundle.CONTRACT)
        self.assertEqual(len(api.downloads),6);self.assertEqual(len(set(api.downloads)),6)
        self.assertFalse(hasattr(got,"authority"))

    def test_source_or_native_drift_refuses_no_second_download(self):
        raw,original=request_fixture()
        for mutate in (lambda x:x.consumer_observed.jobs["jobs"][0]["steps"].pop(0),
                       lambda x:x.consumer_observed.latest_before.update(run_attempt=99),
                       lambda x:x.consumer_observed.artifact_list["artifacts"][0].update(expired=True),
                       lambda x:x.identity_observed.main_before.update(protected=False)):
            api=deepcopy(original);mutate(api)
            with self.assertRaisesRegex(ValueError,acq.REFUSAL):acq._acquire(api,raw,digest(raw))
            self.assertEqual(api.downloads,[])
        api=deepcopy(original)
        with self.assertRaisesRegex(ValueError,acq.REFUSAL):acq._acquire(api,raw,"9"*64)
        self.assertEqual(api.downloads,[])


class Response(BytesIO):
    def __init__(self,raw,status=200,**headers):
        super().__init__(raw);self.status=status;self.headers=Message()
        for k,v in headers.items():self.headers[k.replace("_","-")]=v


class TransportTests(unittest.TestCase):
    def test_fixed_complete_native_deployment_pages_for_both_roles(self):
        import datetime,json
        for role,count in ((acq.OWN,708),(acq.PUBLIC,154)):
            rows=[{"id":i+1,"created_at":(datetime.datetime(2027,1,2,0,30)-datetime.timedelta(seconds=i)).isoformat()+"Z"} for i in range(count)]
            for invalid in (None,"host","duplicate","missing"):
                requests=[]
                class Opener:
                    def open(self,request,timeout):
                        requests.append(request);page=int(request.full_url.rsplit("=",1)[1]);last=(count+99)//100
                        def link(n,rel):
                            url=f'https://api.github.com/repositories/{acq.REPOSITORY_IDS[role]}/deployments?environment=test&per_page=100&page={n}'
                            return f'<{url}>; rel="{rel}"'
                        links=[]
                        if page>1:links.extend((link(page-1,"prev"),link(1,"first")))
                        if page<last:links.extend((link(page+1,"next"),link(last,"last")))
                        data=list(rows[(page-1)*100:page*100])
                        if invalid=="host" and page==1:links=[v.replace("api.github.com","example.invalid") for v in links]
                        if invalid=="duplicate" and page==2:data[0]=rows[99]
                        if invalid=="missing" and page==last:links=[]
                        return Response(json.dumps(data).encode(),**({"Link":", ".join(links)} if links else {}))
                with patch.dict(os.environ,{},clear=True):client=acq.NativeClient("invented",opener=Opener())
                if invalid is None:self.assertEqual(client.deployments(role),rows)
                else:
                    with self.assertRaises(ValueError):client.deployments(role)
                self.assertTrue(all(r.full_url.startswith(acq.API+role+"/deployments?environment=test&per_page=100&page=") for r in requests))
                self.assertTrue(all((r.get_header("Authorization") is not None)==(role==acq.OWN) for r in requests))

    def test_exact_302_signed_blob_no_bearer_and_fixed_public_routes(self):
        signed=("https://productionresultssa30.blob.core.windows.net/actions-results/"
                "11111111-1111-1111-1111-111111111111/workflow-job-run-22222222-2222-2222-2222-222222222222/artifacts/"
                +"a"*64+".zip?sig=invented")
        raw=b"fictional original bytes";requests=[]
        class Opener:
            def open(self,request,timeout):
                requests.append(request)
                if request.full_url.endswith("/zip"):
                    h=Message();h["Location"]=signed
                    raise HTTPError(request.full_url,302,"invented",h,BytesIO())
                if request.full_url==signed:return Response(raw,Content_Length=str(len(raw)))
                return Response(b"{}")
        with patch.dict(os.environ,{},clear=True):
            client=acq.NativeClient("invented_scoped_token",opener=Opener())
        self.assertEqual(client.archive(1,len(raw),digest(raw)),raw)
        self.assertEqual(len(requests),2)
        self.assertEqual(requests[0].get_header("Authorization"),"Bearer invented_scoped_token")
        self.assertIsNone(requests[1].get_header("Authorization"))
        client.repo(acq.PUBLIC);self.assertIsNone(requests[-1].get_header("Authorization"))
        with self.assertRaises(ValueError):client._api(acq.PUBLIC,"/actions/artifacts/1/zip")
        with self.assertRaises(ValueError):client._api(acq.OWN,"/user")
        self.assertEqual(len(requests),3)

    def test_unexpected_redirect_refuses_before_second_request(self):
        for url in ("https://evil.invalid/path?sig=invented",
                    "https://productionresultssa30.blob.core.windows.net/other?sig=invented",
                    "http://productionresultssa30.blob.core.windows.net/path?sig=invented"):
            requests=[]
            class Opener:
                def open(self,request,timeout):
                    requests.append(request);h=Message();h["Location"]=url
                    raise HTTPError(request.full_url,302,"invented",h,BytesIO())
            with patch.dict(os.environ,{},clear=True):
                c=acq.NativeClient("invented_token",opener=Opener())
            with self.assertRaises(ValueError):c.archive(3,10,"a"*64)
            self.assertEqual(len(requests),1)

    def test_explicit_direct_tls_and_ambient_proxy_or_ca_refusal(self):
        for key in ("HTTPS_PROXY","http_proxy","all_proxy","SSL_CERT_FILE","SSL_CERT_DIR","SSLKEYLOGFILE","REQUESTS_CA_BUNDLE"):
            with (patch.dict(os.environ,{key:"invented"},clear=True),patch.object(acq,"build_opener") as build,
                    patch.object(acq.ssl,"create_default_context") as tls):
                with self.assertRaises(ValueError):acq.NativeClient("invented")
                build.assert_not_called();tls.assert_not_called()
        with patch.dict(os.environ,{},clear=True),patch.object(acq,"build_opener") as build:
            acq.NativeClient("invented")
            proxy,redirect,https=build.call_args.args
            self.assertEqual(proxy.proxies,{})
            self.assertIsInstance(redirect,acq.NoRedirect)
            self.assertTrue(https._context.check_hostname)
            self.assertEqual(https._context.verify_mode,ssl.CERT_REQUIRED)
            self.assertIsNone(https._context.keylog_filename)

    def test_duplicate_and_conflicting_body_headers_refuse(self):
        for key in ("Content-Length","Content-Encoding","Transfer-Encoding"):
            r=Response(b"{}")
            values={"Content-Length":"2","Content-Encoding":"identity","Transfer-Encoding":"chunked"}
            r.headers[key]=values[key];r.headers[key]=values[key]
            with self.assertRaises(ValueError):acq.body(r,100)
        r=Response(b"{}",Content_Length="2",Transfer_Encoding="chunked")
        with self.assertRaises(ValueError):acq.body(r,100)

    def test_actual_outer_deadline_interrupts_slow_invented_read_and_restores_timer(self):
        previous=signal.getsignal(signal.SIGALRM)
        class Slow(Response):
            def read1(self,maximum):
                time.sleep(0.2)
                return b"fictional"
        start=time.monotonic()
        with self.assertRaises(TimeoutError):
            with acq.hard_deadline(0.02):acq.body(Slow(b""),100)
        self.assertLess(time.monotonic()-start,0.18)
        self.assertEqual(signal.getitimer(signal.ITIMER_REAL),(0.0,0.0))
        self.assertEqual(signal.getsignal(signal.SIGALRM),previous)

class PublicationEvidenceTests(unittest.TestCase):
    def test_only_fixed_categorical_publication_proof_and_public_currentness_coordinates(self):
        raw,fixture_api=request_fixture()
        with patch.object(acq,"acquire_evidence",side_effect=lambda _token,request,pin:acq._acquire(fixture_api,request,pin)):
            value=acq.publication_evidence("invented",raw,digest(raw))
        self.assertEqual(set(value),{"schema","contract","composition","owning","publicationPin"})
        self.assertEqual(value["composition"]["request_pin"],digest(raw))
        owning=value["owning"];expected=fixture_api.identity_expected.bundle
        self.assertEqual(owning,{"source":expected.source,"deploymentRun":int(expected.deployment.run),
            "deploymentAttempt":int(expected.deployment.attempt),"handoffRun":int(expected.handoff.run),
            "deployment":int(expected.deployment_id),"deploymentStatus":int(expected.deployment_status)})
        pin=value.pop("publicationPin")
        self.assertEqual(pin,digest(b"identity-v2-protected-publication-proof\0"+bundle.canonical(value)))
        self.assertNotIn("invented",repr(value))


class SteadyReadOnlyTests(unittest.TestCase):
    def fixture(self):
        api=FixtureAPI("feature/ordinary-reviewed-work");p=api.consumer_pin
        e={"source":p.trusted,"candidate":p.head,"branch":p.branch,"candidateRun":p.run,"candidateAttempt":p.attempt,
            "candidateWorkflowBlob":p.candidate_workflow_blob,"candidateInventory":p.candidate_inventory,
            "trustedInventory":p.trusted_inventory,"sourceContractPin":"9"*64,"owningDataPin":digest(api.owning_raw)}
        return e,api

    def test_ordinary_exact_original_owning_and_candidate_evidence(self):
        e,api=self.fixture();proof=acq._acquire_steady(api,e)
        self.assertEqual(proof["candidate"],e["candidate"]);self.assertEqual(proof["source"],e["source"])
        self.assertEqual(proof["owningDataPin"],e["owningDataPin"]);self.assertEqual(len(set(api.downloads)),6)
        self.assertEqual(proof["owning"],acq.steady_owning_coordinates(api.owning_raw,e["owningDataPin"]))
        self.assertEqual(len(api.downloads),6);self.assertNotIn("authority",proof)
        pin=proof.pop("declarationPin")
        self.assertEqual(pin,digest(b"identity-v2-steady-native-proof\0"+bundle.canonical(proof)))

    def test_ordinary_wrong_source_owning_or_reserved_branch_refuses_before_archives(self):
        for mutate in (lambda e,a:e.update(branch=native.RESERVED_FEATURE),
                lambda e,a:a.own_main.update(protected=False),
                lambda e,a:a.own_branch["commit"].update(sha="8"*40),
                lambda e,a:e.update(owningDataPin="8"*64),
                lambda e,a:a.identity_observed.main_before.update(protected=False),
                lambda e,a:a.consumer_observed.latest_before.update(run_attempt=99)):
            e,api=self.fixture();mutate(e,api)
            with self.assertRaisesRegex(ValueError,acq.REFUSAL):acq._acquire_steady(api,e)
            self.assertEqual(api.downloads,[])

    def test_final_owning_or_main_drift_refuses_without_repeat(self):
        for mode in ("main","owning"):
            e,api=self.fixture();original=api.archive
            def archive(*args):
                raw=original(*args)
                if len(api.downloads)==6:
                    if mode=="main":api.own_main["commit"]["sha"]="8"*40
                    else:api.identity_observed.main_before["commit"]["sha"]="8"*40
                return raw
            api.archive=archive
            with self.assertRaisesRegex(ValueError,acq.REFUSAL):acq._acquire_steady(api,e)
            self.assertEqual(len(api.downloads),6)


class TerminalReceiptArchiveTests(unittest.TestCase):
    def fixture(self,issuer="steady"):
        main="a"*40;candidate="c"*40;source=main if issuer=="steady" else "d"*40
        baseline=main if issuer=="steady" else "b"*40;publisher_branch="main" if issuer=="steady" else "identity-v2-transition"
        expected={"candidate":candidate,"publisherRun":123,"source":source,"branch":publisher_branch,"statusId":345}
        row={"schema":1,"contract":bundle.CONTRACT,"issuer":issuer,"source":source,"main":main,"baseline":baseline,"candidate":candidate,
            "branch":"feature/ordinary-reviewed" if issuer=="steady" else native.RESERVED_FEATURE,"run":100,"attempt":2,
            "sourceContractPin":"1"*64,"owningInputPin":"2"*64,"consumerPin":"3"*64,"identityBundlePin":"4"*64,
            "identityNativePin":"5"*64,"owning":{"source":"9"*40,"deploymentRun":10,"deploymentAttempt":1,"handoffRun":11,"deployment":12,"deploymentStatus":13},
            "deployment":101,"deploymentStatus":102,"publisherRun":123,"publisherAttempt":1,"publisherJob":124,
            "workflowBlob":"8"*40,"issuerSourcePin":"6"*64,"phasePin":"7"*64,"proofPin":"8"*64,"statusId":345}
        row["receiptPin"]=digest(b"identity-v2-native-terminal-receipt\0"+bundle.canonical(row))
        return row,expected

    def api(self,row,expected):
        raw=zip_member("receipt.json",bundle.canonical(row));name=f"identity-v2-publisher-{expected['publisherRun']}-1-{expected['candidate']}"
        item={"id":500,"name":name,"size_in_bytes":len(raw),"digest":"sha256:"+digest(raw),"expired":False,"created_at":"2027-01-02T00:02:00Z",
            "workflow_run":{"id":expected["publisherRun"],"repository_id":consumer.RID,"head_repository_id":consumer.RID,
                            "head_sha":expected["source"],"head_branch":expected["branch"]}}
        class API:
            downloads=0
            def artifacts(self,role,run):return {"total_count":1,"artifacts":[deepcopy(item)]}
            def artifact(self,role,id):return deepcopy(item)
            def archive(self,id,size,pin):
                self.downloads+=1;return raw
        return API(),item

    def test_both_exact_issuer_original_receipt_archives(self):
        for issuer in ("steady","transition"):
            row,expected=self.fixture(issuer);api,_=self.api(row,expected)
            proof=acq._read_terminal_archive(api,expected)
            self.assertEqual(proof["receipt"],row);self.assertEqual(proof["artifact"],500);self.assertEqual(api.downloads,1)
            self.assertNotIn("authority",proof)

    def test_jointly_repinned_receipt_mixed_issuer_and_foreign_artifact_refuse(self):
        for mutate in (lambda x:x.update(issuer="transition"),lambda x:x.update(statusId=999),lambda x:x.update(source="f"*40),
                       lambda x:x.update(branch=native.RESERVED_FEATURE),lambda x:x.update(publisherAttempt=2),
                       lambda x:x.update(unknown=True)):
            row,expected=self.fixture();mutate(row);row.pop("receiptPin");row["receiptPin"]=digest(b"identity-v2-native-terminal-receipt\0"+bundle.canonical(row))
            api,_=self.api(row,expected)
            with self.assertRaisesRegex(ValueError,acq.REFUSAL):acq._read_terminal_archive(api,expected)
        row,expected=self.fixture();api,item=self.api(row,expected);item["workflow_run"]["head_sha"]="f"*40
        with self.assertRaisesRegex(ValueError,acq.REFUSAL):acq._read_terminal_archive(api,expected)
        self.assertEqual(api.downloads,0)
