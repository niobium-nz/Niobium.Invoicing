"""Invented cross-validator coherence fixtures only."""
from copy import deepcopy
from dataclasses import replace
from hashlib import sha256
import unittest

import identity_trigger_v2_composed as composed
import identity_trigger_v2_identity_bundle as bundle
import identity_trigger_v2_identity_native as identity
import identity_trigger_v2_native_adapter as consumer
import identity_trigger_v2_upload_link as link
from test_identity_trigger_v2_native_adapter import fixture as consumer_fixture
from test_identity_trigger_v2_identity_native import fixture as identity_fixture
from test_identity_trigger_v2_identity_bundle import zip_member, request, wrapper as wrapper_value


def wrapper(r,d,h):
    return bundle.canonical(wrapper_value(r,d,h))+b"\n"


def digest(raw):
    return sha256(raw).hexdigest()


def fixture():
    ce, co = consumer_fixture()
    co = deepcopy(co)
    ie, io = identity_fixture()
    p = ce.run
    links, observed_links, raw_links, artifacts, associations = [], [], [], [], []
    for kind, trx, assoc in zip(link.KINDS, ce.artifact_pins, ce.uploads, strict=True):
        r = link.make_record(kind,p.head,str(p.run),str(p.attempt),p.head,trx.trusted,
            str(trx.artifact),trx.digest,supplied_logical_job=link.logical_job(kind),
            supplied_upload_step=link.upload_step(kind))
        body = link.record_bytes(r)
        raw = zip_member(link.LINK_MEMBER,body)
        index = len(links)
        a = link.LinkArchive(1000+index,len(raw),digest(raw),digest(body))
        job = next(j for j in co.jobs["jobs"] if j["id"] == assoc.job)
        # Append the two new steps immediately after the reviewed TRX upload;
        # move subsequent benign steps to keep exact native numbering.
        for row in job["steps"]:
            if row["number"] > assoc.number:
                row["number"] += 2
        names = link.stage_names(kind)
        for i in (1,2):
            job["steps"].append({"name":names[i],"number":assoc.number+i,
                "status":"completed","conclusion":"success"})
        job["steps"].sort(key=lambda s:s["number"])
        s=link.SourceSteps(p.candidate_workflow_blob,assoc.job,assoc.number,assoc.number+1,assoc.number+2,
            link.ACTION,link.ACTION,str(index+4)*64)
        le=link.Expected(r,trx,a,s)
        lo=link.Observed(r,trx,a,s,r.name(),False,names,(s.upload_number,s.writer_number,s.link_number),
            ("completed",)*3,("success",)*3)
        got=link.verify_link(le,lo,raw)
        associations.append(consumer.UploadAssociation(got.workflow_blob,got.kind,got.job,got.number,
            got.artifact,got.size,got.digest,got.source_output_pin))
        art={"id":a.artifact,"name":r.name(),"size_in_bytes":a.size,"digest":"sha256:"+a.digest,"expired":False,
             "workflow_run":{"id":p.run,"repository_id":consumer.RID,"head_repository_id":consumer.RID,
                             "head_sha":p.head,"head_branch":p.branch}}
        co.artifact_list["artifacts"].append(deepcopy(art));co.artifact_list["total_count"]+=1
        links.append(le);observed_links.append(lo);raw_links.append(raw);artifacts.append(art)
    ce=replace(ce,uploads=tuple(associations));co=replace(co,uploads=tuple(associations))
    cd=consumer.verify_native_consumer(ce,co)
    id=identity.verify_identity_native(ie,io)
    req=request(id.bundle_pin)
    req.update(candidate=p.head,baseline=p.trusted,candidateRun=p.run,candidateAttempt=p.attempt,
        candidateWorkflowBlob=p.candidate_workflow_blob,candidateInventory=p.candidate_inventory,
        trustedInventory=p.trusted_inventory,nativeDeployment=p.deployment,nativeDeploymentStatus=p.deployment_status,
        consumerShapePin=cd.declaration_pin)
    # Fixture source and current main distinct from candidate/baseline.
    req["currentMain"]="f"*40
    raw=wrapper(req,io.deployment_zip,io.handoff_zip)
    return composed.Expected(req,digest(raw),ce,tuple(links),ie,id.native_shape_pin),composed.Observed(
        raw,co,tuple(observed_links),tuple(raw_links),tuple(artifacts),io)


class CompositionTests(unittest.TestCase):
    def refuse(self,e,o):
        with self.assertRaisesRegex(ValueError,composed.REFUSAL):
            composed.verify_composed(e,o)

    def test_exact_coherent_original_native_receipts_and_links_only(self):
        e,o=fixture()
        got=composed.verify_composed(e,o)
        self.assertEqual(got.request_pin,e.request_sha256)
        self.assertEqual(got.consumer_pin,e.request["consumerShapePin"])
        self.assertEqual(got.identity_bundle_pin,e.request["identityHandoffPin"])
        self.assertEqual(got.identity_native_pin,e.identity_native_pin)
        self.assertRegex(got.declaration_pin,r"^[0-9a-f]{64}$")
        self.assertFalse(hasattr(got,"eligible"));self.assertFalse(hasattr(got,"authority"))

    def test_exact_same_native_job_and_link_artifact_required(self):
        e,o=fixture()
        for mutation in ("artifact","run","duplicate","step","missing","failed"):
            n=deepcopy(o)
            if mutation=="artifact": n.link_artifacts[0]["size_in_bytes"]+=1
            elif mutation=="run": n.link_artifacts[0]["workflow_run"]["id"]+=1
            elif mutation=="duplicate":
                n.consumer.artifact_list["artifacts"].append(deepcopy(n.link_artifacts[0]))
                n.consumer.artifact_list["total_count"]+=1
            else:
                job=next(j for j in n.consumer.jobs["jobs"] if j["id"]==e.links[0].steps.job)
                step=next(s for s in job["steps"] if s["name"]==link.stage_names("local")[1])
                if mutation=="step":step["number"]+=10
                elif mutation=="missing":job["steps"].remove(step)
                else:step["conclusion"]="failure"
            self.refuse(e,n)
        self.refuse(e,replace(o,link_raw=(o.link_raw[1],o.link_raw[0],o.link_raw[2])))

    def test_repin_independent_coordinates_does_not_enable_mixed_proof(self):
        e,o=fixture()
        for key,value in (("candidateRun",e.request["candidateRun"]+1),
                          ("candidate","9"*40),("baseline","9"*40),
                          ("consumerShapePin","9"*64),("identityHandoffPin","9"*64),
                          ("nativeDeploymentStatus",e.request["nativeDeploymentStatus"]+1)):
            r={**e.request,key:value};raw=wrapper(r,o.identity.deployment_zip,o.identity.handoff_zip)
            self.refuse(replace(e,request=r,request_sha256=digest(raw)),replace(o,raw_request=raw))
        self.refuse(replace(e,identity_native_pin="9"*64),o)
        raw=bundle.canonical(e.request)+b"\n"
        self.refuse(replace(e,request_sha256=digest(raw)),replace(o,raw_request=raw))
        raw=wrapper(e.request,o.identity.handoff_zip,o.identity.deployment_zip)
        self.refuse(replace(e,request_sha256=digest(raw)),replace(o,raw_request=raw))


if __name__=="__main__":
    unittest.main()
