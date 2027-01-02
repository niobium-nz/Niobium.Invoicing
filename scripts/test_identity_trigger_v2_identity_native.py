"""Invented owning native current metadata and original categorical ZIPs only."""
import base64
from copy import deepcopy
from dataclasses import replace
from hashlib import sha1,sha256
import unittest

import identity_trigger_v2_identity_native as native
from test_identity_trigger_v2_identity_bundle import fixture as bundle_fixture


def file(path):
    raw=("invented reviewed source "+path).encode()
    blob=sha1(f"blob {len(raw)}\0".encode()+raw).hexdigest()
    return native.FilePin(blob,sha256(raw).hexdigest()),{"type":"file","path":path,"sha":blob,
        "encoding":"base64","size":len(raw),"content":base64.b64encode(raw).decode()}


def fixture():
    b,_,dz,hz=bundle_fixture()
    pairs=[file(path) for path in native.SOURCE_FILES]
    pins,source=zip(*pairs)
    dep=native.source_pin(b.source,71,native.DEPLOY_FILES,tuple(pins[native.SOURCE_FILES.index(p)] for p in native.DEPLOY_FILES))
    hr=native.source_pin(b.source,72,native.HANDOFF_FILES,tuple(pins[native.SOURCE_FILES.index(p)] for p in native.HANDOFF_FILES))
    b=replace(b,deployment_source_pin=dep,handoff_source_pin=hr)
    e=native.Expected(b,71,72,pins)
    repo={"id":b.repository_id,"full_name":native.REPO,"default_branch":"main","private":False}
    main={"name":"main","protected":True,"commit":{"sha":b.source}}
    def run(pin,path,id,event,start,end):
        return {"id":int(pin.run),"run_attempt":int(pin.attempt),"workflow_id":id,
            "repository":repo,"head_repository":repo,"path":path,"head_branch":"main","head_sha":b.source,
            "event":event,"status":"completed","conclusion":"success","run_started_at":start,"updated_at":end}
    d=run(b.deployment,native.DEPLOY_WORKFLOW,71,"push","2027-01-02T00:00:00Z","2027-01-02T00:10:00Z")
    h=run(b.handoff,native.HANDOFF_WORKFLOW,72,"workflow_dispatch","2027-01-02T00:11:00Z","2027-01-02T00:12:00Z")
    def job(pin,steps):
        return {"id":int(pin.job),"run_id":int(pin.run),"run_attempt":int(pin.attempt),
            "head_sha":b.source,"head_branch":"main","status":"completed","conclusion":"success",
            "html_url":f"https://github.com/{native.REPO}/actions/runs/{pin.run}/job/{pin.job}",
            "steps":[{"number":i,"name":s,"status":"completed","conclusion":"success"} for i,s in enumerate(steps,1)]}
    dj,hj=job(b.deployment,native.DEPLOY_STEPS),job(b.handoff,native.HANDOFF_STEPS)
    parent=f"{native.API}/deployments/{b.deployment_id}"
    deployments=[{"id":int(b.deployment_id),"sha":b.source,"environment":"test","created_at":"2027-01-02T00:03:00Z",
                  "repository_url":native.API,"url":parent}]
    statuses=[{"id":int(b.deployment_status),"state":"success","environment":"test","created_at":"2027-01-02T00:09:00Z",
               "deployment_url":parent,"repository_url":native.API,"url":f"{parent}/statuses/{b.deployment_status}",
               "log_url":dj["html_url"],"target_url":dj["html_url"]}]
    def artifact(p):
        return {"id":int(p.artifact),"name":p.name(),"size_in_bytes":p.size,"digest":"sha256:"+p.digest,"expired":False,
                "workflow_run":{"id":int(p.run),"repository_id":b.repository_id,"head_repository_id":b.repository_id,
                                "head_branch":"main","head_sha":b.source}}
    da,ha=artifact(b.deployment),artifact(b.handoff)
    o=native.Observed(repo,main,deepcopy(main),{"id":71,"path":native.DEPLOY_WORKFLOW,"state":"active"},
        {"id":72,"path":native.HANDOFF_WORKFLOW,"state":"active"},source,
        d,deepcopy(d),deepcopy(d),h,deepcopy(h),deepcopy(h),{"total_count":1,"jobs":[dj]},
        {"total_count":1,"jobs":[hj]},deployments,statuses,{"total_count":1,"artifacts":[deepcopy(da)]},
        {"total_count":1,"artifacts":[deepcopy(ha)]},da,ha,dz,hz)
    return e,o


class NativeIdentityTests(unittest.TestCase):
    def refuse(self,e,o):
        with self.assertRaisesRegex(ValueError,native.REFUSAL):native.verify_identity_native(e,o)

    def test_exact_current_native_source_deployment_handoff_and_original_bytes(self):
        e,o=fixture();got=native.verify_identity_native(e,o)
        self.assertEqual(got.contract,native.CONTRACT);self.assertEqual(got.outcome,"handoff-accepted")
        self.assertRegex(got.native_shape_pin,r"^[0-9a-f]{64}$")
        self.assertFalse(hasattr(got,"http_status"));self.assertFalse(hasattr(got,"authority"))
        self.assertNotIn(e.bundle.source,repr(got))

    def test_source_protected_current_and_exact_owning_workflows_refuse(self):
        for mutate in (lambda o:o.repo.update(private=True),lambda o:o.main_after.update(protected=False),lambda o:o.main_before["commit"].update(sha="9"*40),
                       lambda o:o.handoff_workflow.update(state="disabled"),lambda o:o.deployment_workflow.update(id=73),
                       lambda o:o.source_files[0].update(content="YQ=="),lambda o:o.source_files[1].update(path="other")):
            e,o=fixture();mutate(o);self.refuse(e,o)

    def test_latest_attempt_and_later_native_handoff_order(self):
        for mutate in (lambda o:o.handoff_after.update(run_attempt=2),lambda o:o.deployment_after.update(run_attempt=3),
                       lambda o:o.handoff_attempt.update(event="push"),lambda o:o.handoff_before.update(conclusion="failure"),
                       lambda o:o.deployment_attempt.update(head_sha="9"*40)):
            e,o=fixture();mutate(o);self.refuse(e,o)
        e,o=fixture()
        for r in (o.handoff_before,o.handoff_attempt,o.handoff_after):
            r["run_started_at"]="2027-01-02T00:09:59Z"
        self.refuse(e,o)

    def test_owning_native_exact_steps_and_current_deployment_no_stale_or_wrong_parent(self):
        for mutate in (lambda o:o.handoff_jobs["jobs"][0]["steps"][3].update(conclusion="failure"),
                       lambda o:o.handoff_jobs["jobs"][0]["steps"][4].update(number=4),
                       lambda o:o.handoff_jobs["jobs"][0]["steps"].pop(),
                       lambda o:o.deployment_jobs["jobs"][0]["steps"][1].update(conclusion="skipped"),
                       lambda o:o.statuses[0].update(deployment_url="https://api.github.com/repos/other/repo/deployments/400"),
                       lambda o:o.statuses[0].update(created_at="2027-01-02T00:11:01Z"),
                       lambda o:o.statuses[0].update(log_url="https://github.com/other/repo/actions/runs/100/job/200")):
            e,o=fixture();mutate(o);self.refuse(e,o)
        e,o=fixture()
        o.statuses.insert(0,{**o.statuses[0],"id":399,"url":f"{native.API}/deployments/400/statuses/399",
            "created_at":"2027-01-02T00:10:00Z","state":"inactive"})
        self.refuse(e,o)

    def test_selected_deployment_and_status_must_be_in_owning_run_interval(self):
        for dtime,stime in (("2026-12-31T00:00:00Z","2026-12-31T00:01:00Z"),
                            ("2027-01-01T23:59:59Z","2027-01-02T00:09:00Z"),
                            ("2027-01-02T00:03:00Z","2027-01-02T00:10:01Z"),
                            ("2027-01-02T00:10:01Z","2027-01-02T00:10:02Z")):
            e,o=fixture();o.deployments[0]["created_at"]=dtime;o.statuses[0]["created_at"]=stime
            self.refuse(e,o)

    def test_exact_native_artifacts_and_original_bundle_no_inbox_or_login(self):
        for mutate in (lambda o:o.deployment_artifact.update(expired=True),lambda o:o.handoff_artifact.update(digest="sha256:"+"9"*64),
                       lambda o:o.handoff_artifact["workflow_run"].update(head_repository_id=7),
                       lambda o:o.deployment_artifacts["artifacts"][0].update(size_in_bytes=1)):
            e,o=fixture();mutate(o);self.refuse(e,o)
        e,o=fixture();self.refuse(e,replace(o,handoff_zip=b"invalid"))


if __name__=="__main__":
    unittest.main()
