"""Invented native metadata and original fixture archives only."""
from copy import deepcopy
from dataclasses import replace
import unittest

import identity_trigger_v2_native_adapter as adapter
import identity_trigger_v2_native as native
from test_identity_trigger_v2_native import fixture as base_fixture


def deployment_row(id,head,clock):
    return {"id":id,"environment":"test","sha":head,"created_at":clock,
            "url":adapter.deployment_url(id),"repository_url":adapter.REPO_URL}


def status_row(deployment,id,state,clock,**extra):
    return {"id":id,"environment":"test","state":state,"created_at":clock,
            "deployment_url":adapter.deployment_url(deployment),"url":adapter.status_url(deployment,id),
            "repository_url":adapter.REPO_URL,**extra}


def fixture():
    pin, _, old_jobs, deployment, old_artifacts, candidate_inventory, trusted_inventory = base_fixture()
    repo = {"id": adapter.RID, "full_name": adapter.REPO}
    run = {"id": pin.run, "workflow_id": 91, "run_attempt": pin.attempt,
           "repository": repo, "head_repository": repo, "head_branch": pin.branch,
           "head_sha": pin.head, "path": native.WORKFLOW_PATH, "event": "push",
           "status": "completed", "conclusion": "success"}
    jobs, source_steps = [], []
    for j in old_jobs:
        steps = []
        for number, s in enumerate(j.steps, 1):
            steps.append({"number": number, "name": s.name, "status": s.status, "conclusion": s.conclusion})
            if s.source_id is not None:
                source_steps.append(adapter.SourceStep(pin.candidate_workflow_blob, j.id, number, s.source_id, s.source_action, s.name))
        jobs.append({"id": j.id, "run_id": pin.run, "run_attempt": pin.attempt, "head_sha": pin.head,
                     "head_branch": pin.branch, "html_url": adapter.native_job_url(pin.run,j.id)[0],
                     "name": j.name, "status": j.status, "conclusion": j.conclusion, "steps": steps})
    publish = jobs[native.JOBS.index(native.PUBLISH)]
    deployments = [deployment_row(deployment.id, pin.head, "2027-01-02T00:00:00Z")]
    statuses = [status_row(deployment.id,deployment.status_id,"success","2027-01-02T00:01:00Z",
                          log_url=publish["html_url"],target_url=publish["html_url"])]
    artifacts, uploads, archive_pins, archives = [], [], [], []
    for k, old, name, step_name in zip(adapter.KINDS, old_artifacts, adapter.UPLOAD_JOBS, adapter.UPLOAD_STEPS, strict=True):
        p = old.expected
        archive_pins.append(p)
        archives.append(old.archive)
        row={"id":p.artifact,"name":p.name(),"size_in_bytes":p.size,"digest":"sha256:"+p.digest,"expired":False,
             "workflow_run":{"id":pin.run,"repository_id":adapter.RID,"head_repository_id":adapter.RID,
                             "head_sha":pin.head,"head_branch":pin.branch}}
        artifacts.append(row)
        job=jobs[native.JOBS.index(name)]
        pos=next(s["number"] for s in job["steps"] if s["name"]==step_name)
        uploads.append(adapter.UploadAssociation(pin.candidate_workflow_blob,k,job["id"],pos,p.artifact,p.size,p.digest,
                                                 str(len(uploads)+1)*64))
    e=adapter.Expected(pin,91,tuple(source_steps),tuple(archive_pins),tuple(uploads))
    o=adapter.Observed(deepcopy(run),deepcopy(run),deepcopy(run),pin.candidate_workflow_blob,pin.trusted_workflow_blob,
                       pin.trusted,{"total_count":len(jobs),"jobs":jobs},tuple(source_steps),deployments,statuses,
                       {"total_count":len(artifacts),"artifacts":deepcopy(artifacts)},tuple(artifacts),tuple(uploads),
                       tuple(archives),candidate_inventory,trusted_inventory)
    return e,o


class NativeAdapterTests(unittest.TestCase):
    def refuse(self,e,o):
        with self.assertRaisesRegex(ValueError,adapter.REFUSAL):
            adapter.verify_native_consumer(e,o)

    def test_exact_complete_supplied_native_declaration_and_original_archives(self):
        e,o=fixture()
        value=adapter.verify_native_consumer(e,o)
        self.assertEqual(value.contract,native.CONTRACT)
        self.assertEqual(value.shape.local.kind,"local")
        self.assertEqual(len(value.shape.local.members),2)
        self.assertEqual(value.shape.trusted.kind,"trusted")
        self.assertRegex(value.declaration_pin,r"^[0-9a-f]{64}$")
        self.assertFalse(hasattr(value,"authority"))
        self.assertNotIn(e.run.head,repr(value))

    def test_latest_attempt_current_run_and_immutable_workflow_sources(self):
        for field,key,value in (("latest_before","run_attempt",1),("latest_after","run_attempt",3),
                                ("attempt","head_branch","main"),("attempt","workflow_id",92),
                                ("latest_after","conclusion","failure"),("latest_before","head_sha","9"*40)):
            e,o=fixture();getattr(o,field)[key]=value;self.refuse(e,o)
        e,o=fixture();self.refuse(e,replace(o,trusted_source=e.run.head))
        self.refuse(e,replace(o,candidate_workflow_blob="9"*40))

    def test_native_unique_job_steps_and_source_position_association(self):
        e,o=fixture();o.jobs["jobs"][1]["steps"][1]["number"]=o.jobs["jobs"][1]["steps"][0]["number"];self.refuse(e,o)
        e,o=fixture();o.jobs["jobs"][0]["run_attempt"]=1;self.refuse(e,o)
        e,o=fixture();o.jobs["total_count"]+=1;self.refuse(e,o)
        e,o=fixture();self.refuse(e,replace(o,source_steps=()))
        e,o=fixture();wrong=replace(o.source_steps[0],number=o.source_steps[0].number+1)
        self.refuse(replace(e,source_steps=(wrong,o.source_steps[1])),replace(o,source_steps=(wrong,o.source_steps[1])))
        e,o=fixture();job=o.jobs["jobs"][native.JOBS.index(native.CANDIDATE)]
        job["steps"][-1]["conclusion"]="failure";self.refuse(e,o)

    def test_native_deployment_latest_status_same_exact_job(self):
        e,o=fixture();o.deployments.insert(0,deployment_row(e.run.deployment+1,e.run.head,"2027-01-02T00:02:00Z"));self.refuse(e,o)
        e,o=fixture();o.statuses.insert(0,status_row(e.run.deployment,e.run.deployment_status+1,"inactive","2027-01-02T00:02:00Z"));self.refuse(e,o)
        e,o=fixture();o.statuses[0]["target_url"]=adapter.native_job_url(e.run.run,e.run.jobs[0])[0];self.refuse(e,o)
        e,o=fixture();o.statuses[0]["environment"]="prod";self.refuse(e,o)

    def test_native_order_and_creation_time_not_opaque_id(self):
        e,o=fixture()
        # Lower numeric IDs can still be newest, and must supersede.
        o.deployments.insert(0,deployment_row(e.run.deployment-1,e.run.head,"2027-01-02T00:02:00Z"))
        self.refuse(e,o)
        e,o=fixture()
        o.statuses.insert(0,status_row(e.run.deployment,e.run.deployment_status-1,"inactive","2027-01-02T00:02:00Z"))
        self.refuse(e,o)
        for key,time in (("deployments","2027-01-02T00:02:00Z"),("statuses","2027-01-02T00:02:00Z"),
                         ("deployments","2027-01-02T00:00:00Z"),("statuses","2027-01-02T00:01:00Z")):
            e,o=fixture();rows=getattr(o,key);id=rows[0]["id"]-1
            rows.append(deployment_row(id,e.run.head,time) if key=="deployments" else status_row(e.run.deployment,id,"inactive",time));self.refuse(e,o)
        for clock in ("2027-02-30T00:00:00Z","2027-01-02T00:00:00Z\n",None):
            e,o=fixture();o.deployments[0]["created_at"]=clock;self.refuse(e,o)
        e,o=fixture()
        # A genuinely older record may have a greater ID.
        o.statuses.append(status_row(e.run.deployment,e.run.deployment_status+1,"inactive","2027-01-02T00:00:00Z"))
        self.assertEqual(adapter.verify_native_consumer(e,o).contract,native.CONTRACT)

    def test_native_status_parent_repository_and_creation_before_deployment_refuse(self):
        for mutate in (
            lambda e,o:o.deployments[0].update(repository_url="https://api.github.com/repos/other/repo"),
            lambda e,o:o.deployments[0].pop("url"),
            lambda e,o:o.statuses[0].update(deployment_url=adapter.deployment_url(e.run.deployment+1)),
            lambda e,o:o.statuses[0].pop("deployment_url"),
            lambda e,o:o.statuses[0].update(repository_url="https://api.github.com/repos/other/repo"),
            lambda e,o:o.statuses[0].update(url=adapter.status_url(e.run.deployment+1,e.run.deployment_status)),
            lambda e,o:o.statuses[0].update(created_at="2027-01-01T23:59:59Z"),
            lambda e,o:o.statuses.append(status_row(e.run.deployment+1,e.run.deployment_status-1,"inactive","2027-01-02T00:00:00Z"))):
            e,o=fixture();mutate(e,o);self.refuse(e,o)

    def test_independent_upload_link_not_invented_from_artifact_name_or_native_id(self):
        e,o=fixture();self.refuse(e,replace(o,uploads=()))
        e,o=fixture();wrong=replace(o.uploads[0],job=e.run.jobs[native.JOBS.index(native.CANDIDATE)])
        self.refuse(replace(e,uploads=(wrong,*e.uploads[1:])),replace(o,uploads=(wrong,*o.uploads[1:])))
        e,o=fixture();wrong=replace(o.uploads[0],number=o.uploads[0].number+1)
        self.refuse(replace(e,uploads=(wrong,*e.uploads[1:])),replace(o,uploads=(wrong,*o.uploads[1:])))
        e,o=fixture();wrong=replace(o.uploads[0],source_output_pin="9"*64)
        self.refuse(e,replace(o,uploads=(wrong,*o.uploads[1:])))
        e,o=fixture();wrong=replace(o.uploads[0],source_output_pin="0"*64)
        self.refuse(replace(e,uploads=(wrong,*e.uploads[1:])),replace(o,uploads=(wrong,*o.uploads[1:])))

    def test_native_unique_artifact_selection_original_bytes_and_inventory(self):
        for mutate in (lambda o:o.artifacts[0].update(expired=True),lambda o:o.artifacts[0].update(digest="sha256:"+"1"*64),
                       lambda o:o.artifacts[0]["workflow_run"].update(head_repository_id=1),
                       lambda o:o.artifact_list["artifacts"][0].update(size_in_bytes=1),
                       lambda o:o.artifact_list["artifacts"].append({**o.artifact_list["artifacts"][0],"id":999})):
            e,o=fixture();mutate(o);self.refuse(e,o)
        e,o=fixture();self.refuse(e,replace(o,archives=(b"invalid",*o.archives[1:])))
        e,o=fixture();self.refuse(e,replace(o,trusted_inventory=o.candidate_inventory))


if __name__=="__main__":
    unittest.main()
