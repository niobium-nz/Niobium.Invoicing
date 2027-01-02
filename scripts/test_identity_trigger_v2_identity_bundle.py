"""Invented public-category receipt schema/ZIP fixtures only."""
import base64
from dataclasses import replace
from hashlib import sha256
from io import BytesIO
import json
import unittest
from unittest.mock import patch
from zipfile import ZipFile, ZIP_DEFLATED

import identity_trigger_v2_identity_bundle as bundle


def zip_member(name, data, *, extra=None):
    file=BytesIO()
    with ZipFile(file,"w",compression=ZIP_DEFLATED) as z:
        z.writestr(name,data)
        if extra is not None:z.writestr("extra",extra)
    return file.getvalue()


def digest(b):return sha256(b).hexdigest()


def marker(source,run,attempt):
    data={"contract":"identity-release-marker-v1","tier":"test","source":source,"run":run,
          "attempt":attempt,"job":"test","service":"niobiumidentity"}
    return digest(b"identity-release-marker-v1\0"+json.dumps(data,sort_keys=True,separators=(",",":")).encode())


def fixture(deployment_mutate=None,handoff_mutate=None):
    source="a"*40
    d={"contract":"identity-deployment-handoff-v1","tier":"test","source":source,"run":"100","attempt":"2",
       "job":"test","service":"niobiumidentity","packageSha256":"c"*64,"releaseMarker":marker(source,"100","2")}
    if deployment_mutate:deployment_mutate(d)
    d_member=bundle.canonical(d);dz=zip_member(bundle.DEPLOYMENT_MEMBER,d_member)
    dp=bundle.ArtifactPin("deployment",source,"100","2","200","300",len(dz),digest(dz))
    h={"contract":"identity-notification-handoff-v1","source":source,"requestRun":"110","requestAttempt":"1",
       "deploymentRun":"100","deploymentAttempt":"2","deploymentJob":"200","deployment":"400","deploymentStatus":"401",
       "deploymentArtifact":"300","deploymentArtifactSha256":digest(dz),"deploymentReceiptSha256":digest(d_member),
       "packageSha256":"c"*64,"releaseMarker":marker(source,"100","2"),"outcome":"handoff-accepted",
       "receiptVerified":False,"loginCompleted":False}
    if handoff_mutate:handoff_mutate(h)
    h_member=bundle.canonical(h);hz=zip_member(bundle.HANDOFF_MEMBER,h_member)
    hp=bundle.ArtifactPin("handoff",source,"110","1","210","310",len(hz),digest(hz))
    e=bundle.Expected(bundle.REPO,999,source,dp,hp,"400","401","c"*64,digest(d_member),digest(h_member),
                      "d"*64,"e"*64)
    o=bundle.Observed(bundle.REPO,999,source,dp,hp,dp.name(),hp.name(),False,False,"400","401","d"*64,"e"*64)
    return e,o,dz,hz


def request(pin):
    return {"schema":1,"repository":"niobium-nz/Niobium.Invoicing","repositoryId":1329624089,
            "contract":bundle.CONTRACT,"currentMain":"a"*40,"baseline":"b"*40,"candidate":"c"*40,
            "candidatePR":10,"candidateRun":20,"candidateAttempt":1,"candidateWorkflowBlob":"d"*40,
            "sourceContractPin":"a"*64,"consumerShapePin":"b"*64,"identityHandoffPin":pin,
            "candidateInventory":"d"*64,"trustedInventory":"e"*64,"nativeDeployment":40,"nativeDeploymentStatus":41}


def wrapper(r,d,h):
    return {"schema":2,"request":r,"identityReceipts":{"deploymentZip":base64.b64encode(d).decode(),
                                                       "handoffZip":base64.b64encode(h).decode()}}


class BundleTests(unittest.TestCase):
    def refuse(self,*args):
        with self.assertRaisesRegex(ValueError,bundle.REFUSAL):bundle.verify_bundle(*args)

    def test_exact_two_original_owner_categorical_receipts_no_authority(self):
        e,o,d,h=fixture()
        got=bundle.verify_bundle(e,o,d,h)
        self.assertEqual(got.contract,bundle.CONTRACT);self.assertEqual(got.outcome,"handoff-accepted")
        self.assertRegex(got.declaration_pin,r"^[0-9a-f]{64}$")
        self.assertFalse(hasattr(got,"http_status"));self.assertFalse(hasattr(got,"eligible"))
        self.assertNotIn(e.source,repr(got))

    def test_native_exact_expected_coordinates_and_unexpired_artifacts(self):
        e,o,d,h=fixture()
        for changes in ({"repository_id":3},{"source":"b"*40},{"deployment_expired":True},
                        {"handoff_expired":True},{"deployment_status":"402"},
                        {"handoff_name":"other"},{"handoff_source_pin":"9"*64}):
            self.refuse(e,replace(o,**changes),d,h)
        wrong=replace(e.handoff,attempt="2")
        self.refuse(replace(e,handoff=wrong),replace(o,handoff=wrong,handoff_name=wrong.name()),d,h)
        wrong=replace(e.handoff,run=e.deployment.run)
        self.refuse(replace(e,handoff=wrong),replace(o,handoff=wrong,handoff_name=wrong.name()),d,h)

    def test_repinned_original_wrong_package_marker_deployment_handoff_or_false_claim(self):
        for field,value in (("tier","prod"),("releaseMarker","0"*64),("packageSha256","b"*64),("job","prod")):
            self.refuse(*fixture(deployment_mutate=lambda d:d.update({field:value})))
        for field,value in (("receiptVerified",True),("receiptVerified",0),("loginCompleted",True),
                            ("outcome","delivered"),("requestAttempt","2"),("source","b"*40),
                            ("deploymentRun","101"),("deploymentArtifact","301"),("deploymentStatus","402"),
                            ("deploymentReceiptSha256","9"*64),("packageSha256","9"*64),
                            ("releaseMarker","9"*64),("httpStatus",202),("recipient","invented")):
            self.refuse(*fixture(handoff_mutate=lambda h:h.update({field:value})))

    def test_closed_original_member_predecompression_bound_and_no_extra_or_alias(self):
        e,o,d,h=fixture()
        for raw in (zip_member(bundle.DEPLOYMENT_MEMBER,b"{}",extra=b"fiction"),
                    zip_member("other.json",b"{}"),d+b"trailer"):
            pin=replace(e.deployment,size=len(raw),digest=digest(raw))
            self.refuse(replace(e,deployment=pin),replace(o,deployment=pin),raw,h)
        raw=zip_member(bundle.DEPLOYMENT_MEMBER,b"x"*(bundle.MAX_MEMBER+1))
        pin=replace(e.deployment,size=len(raw),digest=digest(raw))
        with patch.object(bundle,"verified_members",side_effect=AssertionError("must refuse before inflate")):
            self.refuse(replace(e,deployment=pin),replace(o,deployment=pin),raw,h)
        for raw in (b'{"x":1,"x":1}',b'{"x":1.0}',b' {"x":1}'):
            archive=zip_member(bundle.DEPLOYMENT_MEMBER,raw)
            pin=replace(e.deployment,size=len(archive),digest=digest(archive))
            self.refuse(replace(e,deployment=pin,deployment_member_digest=digest(raw)),
                        replace(o,deployment=pin),archive,h)

    def test_schema2_exact_canonical_wrapper_only_and_fixed_base64(self):
        e,o,d,h=fixture()
        shape=bundle.verify_bundle(e,o,d,h)
        r=request(shape.declaration_pin)
        value=wrapper(r,d,h)
        raw=bundle.canonical(value)+b"\n"
        self.assertEqual(bundle.verify_request_bundle(raw,r,e,o),shape)
        def fail(v,expected=r):
            with self.assertRaisesRegex(ValueError,bundle.REFUSAL):
                bundle.verify_request_bundle(bundle.canonical(v)+b"\n",expected,e,o)
        fail(r)
        fail({**value,"schema":1})
        fail({**value,"extra":True})
        fail({**value,"identityReceipts":{**value["identityReceipts"],"deploymentZip":value["identityReceipts"]["deploymentZip"]+"\n"}})
        fail({**value,"identityReceipts":{"deploymentZip":value["identityReceipts"]["handoffZip"],"handoffZip":value["identityReceipts"]["deploymentZip"]}})
        bad={**r,"identityHandoffPin":"0"*64};fail(wrapper(bad,d,h),bad)
        bad={**r,"extra":True};fail(wrapper(bad,d,h),bad)
        for malformed in (raw[:-1],b" "+raw,raw.replace(b'"schema":2',b'"schema":2,"schema":2'),b"x"*(bundle.MAX_REQUEST+1)):
            with self.assertRaisesRegex(ValueError,bundle.REFUSAL):bundle.verify_request_bundle(malformed,r,e,o)


if __name__=="__main__":
    unittest.main()
