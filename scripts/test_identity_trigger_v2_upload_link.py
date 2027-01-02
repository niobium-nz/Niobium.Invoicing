"""Invented categorical source output and original ZIP fixtures, no native use."""
from dataclasses import replace
from hashlib import sha256
import unittest
from unittest.mock import patch

import identity_trigger_v2_upload_link as link
from identity_trigger_v2_artifact import ArtifactPin
from test_identity_trigger_v2_identity_bundle import zip_member


def fixture(kind="local",raw_value=None):
    trusted="b"*40 if kind=="trusted" else None
    r=link.make_record(kind,"a"*40,"10","2","a"*40,trusted,"20","c"*64,
                       supplied_logical_job=link.logical_job(kind),supplied_upload_step=link.upload_step(kind))
    trx=ArtifactPin(link.REPO,kind,10,2,r.head,trusted,20,200,r.digest)
    body=link.record_bytes(r) if raw_value is None else raw_value
    raw=zip_member(link.LINK_MEMBER,body)
    a=link.LinkArchive(30,len(raw),sha256(raw).hexdigest(),sha256(body).hexdigest())
    steps=link.SourceSteps("d"*40,40,3,4,5,link.ACTION,link.ACTION,"e"*64)
    e=link.Expected(r,trx,a,steps)
    o=link.Observed(r,trx,a,steps,r.name(),False,link.stage_names(kind),(3,4,5),("completed",)*3,("success",)*3)
    return e,o,raw


class LinkTests(unittest.TestCase):
    def refuse(self,*args):
        with self.assertRaisesRegex(ValueError,link.REFUSAL):
            link.verify_link(*args)

    def test_all_three_exact_action_outputs_and_separate_link_artifact(self):
        for kind in link.KINDS:
            e,o,raw=fixture(kind)
            got=link.verify_link(e,o,raw)
            self.assertEqual((got.kind,got.job,got.number,got.artifact,got.size,got.digest),
                             (kind,40,3,20,200,e.trx.digest))
            self.assertRegex(got.source_output_pin,r"^[0-9a-f]{64}$")
            self.assertFalse(hasattr(got,"authority"));self.assertFalse(hasattr(got,"eligible"))

    def test_fixed_canonical_action_output_format_and_job_scope(self):
        for key,value in (("run","01"),("attempt","0"),("artifact_id","20\n"),
                          ("artifact_id","9007199254740992"),("artifact_digest","sha256:"+"a"*64),
                          ("artifact_digest","A"*64),("workflow_source","b"*40),
                          ("supplied_logical_job","other"),("supplied_upload_step","other"),
                          ("trusted","b"*40),("kind","manual")):
            args={"kind":"local","head":"a"*40,"run":"10","attempt":"2","workflow_source":"a"*40,
                  "trusted":None,"artifact_id":"20","artifact_digest":"c"*64,
                  "supplied_logical_job":"verify","supplied_upload_step":"v2-local-trx"}
            args[key]=value
            with self.assertRaisesRegex(ValueError,link.REFUSAL):link.make_record(**args)
        for trusted in (None,"a"*40,"b"*40+"\n"):
            with self.assertRaisesRegex(ValueError,link.REFUSAL):
                link.make_record("trusted","a"*40,"10","2","a"*40,trusted,"20","c"*64,
                                 supplied_logical_job="trusted-test",supplied_upload_step="v2-trusted-trx")

    def test_exact_source_positions_native_steps_and_original_artifact(self):
        e,o,raw=fixture()
        for change in ({"expired":True},{"native_step_numbers":(3,4,4)},
                       {"native_step_numbers":(3,4,6)},{"native_step_names":("other",*o.native_step_names[1:])},
                       {"native_step_statuses":("completed","in_progress","completed")},
                       {"native_step_conclusions":("success","skipped","success")},
                       {"link_name":"other"}):
            self.refuse(e,replace(o,**change),raw)
        for change in ({"upload_action":"actions/upload-artifact@v4"},{"link_action":"other"},
                       {"source_position_pin":"0"*64},{"writer_number":3},{"link_number":4}):
            steps=replace(e.steps,**change)
            self.refuse(replace(e,steps=steps),replace(o,steps=steps),raw)
        trx=replace(e.trx,artifact=30);self.refuse(replace(e,trx=trx),replace(o,trx=trx),raw)
        self.refuse(e,replace(o,steps=replace(o.steps,job=41)),raw)

    def test_repinned_wrong_or_extra_original_body_never_positive(self):
        e,o,raw=fixture()
        value=link.record_value(e.record)
        for change in ({"run":11},{"workflowSource":"b"*40},{"logicalJob":"test"},
                       {"uploadStep":"v2-candidate-trx"},{"artifactId":21},{"archiveDigest":"9"*64},
                       {"private":"invented"},{"schema":True}):
            wrong=link.canonical({**value,**change})
            altered=zip_member(link.LINK_MEMBER,wrong)
            a=replace(e.link,size=len(altered),digest=sha256(altered).hexdigest(),member_digest=sha256(wrong).hexdigest())
            self.refuse(replace(e,link=a),replace(o,link=a),altered)
        for wrong in (b" "+link.record_bytes(e.record),link.record_bytes(e.record).replace(b'"schema":1',b'"schema":1,"schema":1')):
            altered=zip_member(link.LINK_MEMBER,wrong)
            a=replace(e.link,size=len(altered),digest=sha256(altered).hexdigest(),member_digest=sha256(wrong).hexdigest())
            self.refuse(replace(e,link=a),replace(o,link=a),altered)

    def test_extra_member_wrong_member_and_changed_archive_refuse(self):
        e,o,raw=fixture()
        for altered in (zip_member(link.LINK_MEMBER,link.record_bytes(e.record),extra=b"extra"),
                        zip_member("other.json",link.record_bytes(e.record)),
                        raw+b"trailer"):
            a=replace(e.link,size=len(altered),digest=sha256(altered).hexdigest())
            self.refuse(replace(e,link=a),replace(o,link=a),altered)
        self.refuse(e,o,raw+b"trailer")
        # Cap is independently bound before the shared reader.
        a=replace(e.link,size=link.MAX_ZIP+1)
        with patch.object(link,"single_member",side_effect=AssertionError("must refuse before read")):
            self.refuse(replace(e,link=a),replace(o,link=a),b"x"*(link.MAX_ZIP+1))


if __name__=="__main__":
    unittest.main()
