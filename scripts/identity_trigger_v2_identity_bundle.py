"""Pure exact public categorical Identity receipt bundle. No native acquisition.

Independently authenticated owning source, native metadata, actual request
step and receipt bytes remain mandatory. Never infer HTTP status, inbox,
login completion, deployed eligibility or authority from this declaration.
"""
import base64
from dataclasses import asdict, dataclass
from hashlib import sha256
import json
import re
import struct
import zlib
from zipfile import BadZipFile

from identity_trigger_v2_artifact import verified_members, hex_id

REPO = "niobium-nz/Niobium.Identity"
DEPLOYMENT_MEMBER = "identity-v2-deployment-receipt.json"
HANDOFF_MEMBER = "identity-v2-handoff-receipt.json"
MAX_ZIP = 16384
MAX_MEMBER = 4096
MAX_REQUEST = 65536
REFUSAL = "Identity trigger-only v2 owning receipt bundle refused."
CONTRACT = "identity-trigger-only-v2"


def need(ok):
    if not ok:
        raise ValueError(REFUSAL)


def decimal(value):
    return type(value) is str and re.fullmatch(r"[1-9][0-9]{0,14}", value) is not None


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True,
                      allow_nan=False).encode("ascii")


def unique(pairs):
    out = {}
    for key, value in pairs:
        need(key not in out)
        out[key] = value
    return out


def reject_constant(_):
    raise ValueError(REFUSAL)


def parse_canonical(raw, limit, *, newline=False):
    need(type(raw) is bytes and 0 < len(raw) <= limit)
    value = json.loads(raw.decode("utf-8", errors="strict"),
                       object_pairs_hook=unique, parse_constant=reject_constant)
    need(canonical(value) + (b"\n" if newline else b"") == raw)
    return value


@dataclass(frozen=True)
class ArtifactPin:
    kind: str
    source: str
    run: str
    attempt: str
    job: str
    artifact: str
    size: int
    digest: str

    def name(self):
        need(type(self.kind) is str and self.kind in ("deployment", "handoff")
             and hex_id(self.source, 40) and all(decimal(x) for x in (self.run,self.attempt,self.job,self.artifact))
             and type(self.size) is int and 0 < self.size <= MAX_ZIP and hex_id(self.digest, 64))
        return f"identity-v2-{self.kind}-{self.run}-{self.attempt}-{self.source}"


@dataclass(frozen=True)
class Expected:
    repository: str
    repository_id: int
    source: str
    deployment: ArtifactPin
    handoff: ArtifactPin
    deployment_id: str
    deployment_status: str
    package_digest: str
    deployment_member_digest: str
    handoff_member_digest: str
    # Independently pinned owning workflow/writer source declarations,
    # not self-selected by either artifact.
    deployment_source_pin: str
    handoff_source_pin: str


@dataclass(frozen=True)
class Observed:
    repository: str
    repository_id: int
    source: str
    deployment: ArtifactPin
    handoff: ArtifactPin
    deployment_name: str
    handoff_name: str
    deployment_expired: bool
    handoff_expired: bool
    deployment_id: str
    deployment_status: str
    deployment_source_pin: str
    handoff_source_pin: str


@dataclass(frozen=True)
class BundleShape:
    contract: str
    outcome: str
    declaration_pin: str


def valid_expected(e):
    need(type(e) is Expected and e.repository == REPO
         and type(e.repository_id) is int and 0 < e.repository_id < 2**53
         and hex_id(e.source,40) and type(e.deployment) is ArtifactPin and type(e.handoff) is ArtifactPin
         and e.deployment.kind == "deployment" and e.handoff.kind == "handoff"
         and e.deployment.source == e.handoff.source == e.source
         and e.handoff.attempt == "1"
         and e.deployment.run != e.handoff.run and e.deployment.job != e.handoff.job
         and e.deployment.artifact != e.handoff.artifact
         and all(decimal(x) for x in (e.deployment_id,e.deployment_status))
         and all(hex_id(x,64) for x in (e.package_digest,e.deployment_member_digest,e.handoff_member_digest,
                                        e.deployment_source_pin,e.handoff_source_pin))
         and e.deployment_source_pin != e.handoff_source_pin
         and e.deployment_member_digest != e.handoff_member_digest
         and e.deployment_source_pin != "0" * 64 and e.handoff_source_pin != "0" * 64)
    e.deployment.name();e.handoff.name()


def verify_observed(e, o):
    need(type(o) is Observed and type(o.repository_id) is int
         and type(o.deployment) is ArtifactPin and type(o.handoff) is ArtifactPin)
    o.deployment.name();o.handoff.name()
    need((o.repository,o.repository_id,o.source,o.deployment,o.handoff,o.deployment_id,o.deployment_status,
          o.deployment_source_pin,o.handoff_source_pin)
         ==(e.repository,e.repository_id,e.source,e.deployment,e.handoff,e.deployment_id,e.deployment_status,
            e.deployment_source_pin,e.handoff_source_pin)
         and o.deployment_name == e.deployment.name() and o.handoff_name == e.handoff.name()
         and o.deployment_expired is False and o.handoff_expired is False)


def single_member(raw, pin, name, expected_digest):
    need(type(raw) is bytes and 22 <= len(raw) <= MAX_ZIP and len(raw) == pin.size
         and sha256(raw).hexdigest() == pin.digest)
    end = len(raw) - 22
    sig,disk,directory_disk,entries_disk,entries,central_size,offset,comment = struct.unpack_from("<4s4H2IH",raw,end)
    # Bound actual central bytes and uncompressed size before calling the
    # already reviewed shared exact layout/deflate/CRC member reader.
    need(sig == b"PK\x05\x06" and disk == directory_disk == comment == 0
         and entries_disk == entries == 1 and 46 <= central_size <= 1024
         and 0 < offset < end and offset + central_size == end
         and raw[offset:offset+4] == b"PK\x01\x02")
    compressed, size = struct.unpack_from("<2I", raw, offset + 20)
    need(0 < compressed <= MAX_ZIP and 0 < size <= MAX_MEMBER)
    members = verified_members(raw,(name,))
    value = members[name]
    need(len(value) == size and sha256(value).hexdigest() == expected_digest)
    return parse_canonical(value,MAX_MEMBER)


def marker(e):
    # Exact reviewed owning Identity identity_release_receipt.marker
    # domain/fields; no key, authentication or deployed source claim.
    material = canonical({"contract":"identity-release-marker-v1","tier":"test",
        "source":e.source,"run":e.deployment.run,"attempt":e.deployment.attempt,
        "job":"test","service":"niobiumidentity"})
    return sha256(b"identity-release-marker-v1\0"+material).hexdigest()


def verify_bundle(expected, observed, deployment_raw, handoff_raw):
    try:
        e = expected
        valid_expected(e);verify_observed(e,observed)
        deployment = single_member(deployment_raw,e.deployment,DEPLOYMENT_MEMBER,e.deployment_member_digest)
        need(type(deployment) is dict and deployment == {
            "contract":"identity-deployment-handoff-v1","tier":"test","source":e.source,
            "run":e.deployment.run,"attempt":e.deployment.attempt,"job":"test","service":"niobiumidentity",
            "packageSha256":e.package_digest,"releaseMarker":marker(e)})
        handoff = single_member(handoff_raw,e.handoff,HANDOFF_MEMBER,e.handoff_member_digest)
        need(type(handoff) is dict and handoff.get("receiptVerified") is False and handoff.get("loginCompleted") is False
             and handoff == {
                "contract":"identity-notification-handoff-v1","source":e.source,
                "requestRun":e.handoff.run,"requestAttempt":"1",
                "deploymentRun":e.deployment.run,"deploymentAttempt":e.deployment.attempt,
                "deploymentJob":e.deployment.job,"deployment":e.deployment_id,"deploymentStatus":e.deployment_status,
                "deploymentArtifact":e.deployment.artifact,"deploymentArtifactSha256":e.deployment.digest,
                "deploymentReceiptSha256":e.deployment_member_digest,"packageSha256":e.package_digest,
                "releaseMarker":marker(e),"outcome":"handoff-accepted","receiptVerified":False,"loginCompleted":False})
        # Existing categorical ZIP does not carry HTTP response status.
        # Later native caller must establish exact owning successful 202
        # request step/writer, ordering and current deployment independently.
        pin=sha256(b"identity-v2-owning-receipt-bundle\0"+canonical(asdict(e))).hexdigest()
        return BundleShape(CONTRACT,"handoff-accepted",pin)
    except (BadZipFile,ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,
            UnicodeError,struct.error,zlib.error,RuntimeError,OSError,NotImplementedError):
        raise ValueError(REFUSAL) from None


def decode_zip(encoded):
    need(type(encoded) is str and 0 < len(encoded) <= 4*((MAX_ZIP+2)//3)
         and re.fullmatch(r"[A-Za-z0-9+/]+={0,2}",encoded) is not None)
    raw=base64.b64decode(encoded,validate=True)
    need(22 <= len(raw) <= MAX_ZIP and base64.b64encode(raw).decode("ascii")==encoded)
    return raw


def valid_request(r):
    fields = {"schema","repository","repositoryId","contract","currentMain","baseline","candidate",
              "candidatePR","candidateRun","candidateAttempt","candidateWorkflowBlob","sourceContractPin",
              "consumerShapePin","identityHandoffPin","candidateInventory","trustedInventory",
              "nativeDeployment","nativeDeploymentStatus"}
    need(type(r) is dict and set(r) == fields and type(r["schema"]) is int and r["schema"] == 1
         and r["repository"] == "niobium-nz/Niobium.Invoicing"
         and type(r["repositoryId"]) is int and r["repositoryId"] == 1329624089
         and r["contract"] == CONTRACT and all(hex_id(r[k],40) for k in
            ("currentMain","baseline","candidate","candidateWorkflowBlob"))
         and len({r["currentMain"],r["baseline"],r["candidate"]}) == 3
         and all(type(r[k]) is int and 0 < r[k] < 2**53 for k in
            ("candidatePR","candidateRun","candidateAttempt","nativeDeployment","nativeDeploymentStatus"))
         and all(hex_id(r[k],64) for k in ("sourceContractPin","consumerShapePin","identityHandoffPin",
            "candidateInventory","trustedInventory")))


def verify_request_bundle(raw, expected_request, expected, observed):
    """Schema2 wrapper only; no schema1 fallback, source authority or write.

    The nested request coordinates must independently pass the separate
    exact source/request validator in the later integration. This seam binds
    their exact expected canonical bytes and the public categorical bundle.
    """
    try:
        valid_request(expected_request)
        value=parse_canonical(raw,MAX_REQUEST,newline=True)
        need(type(value) is dict and set(value)=={"schema","request","identityReceipts"}
             and type(value["schema"]) is int and value["schema"]==2
             and type(expected_request) is dict and type(value["request"]) is dict
             and canonical(value["request"])==canonical(expected_request)
             and value["request"].get("contract")==CONTRACT
             and type(value["identityReceipts"]) is dict
             and set(value["identityReceipts"])=={"deploymentZip","handoffZip"})
        valid_request(value["request"])
        bundle=value["identityReceipts"]
        shape=verify_bundle(expected,observed,decode_zip(bundle["deploymentZip"]),decode_zip(bundle["handoffZip"]))
        need(value["request"].get("identityHandoffPin")==shape.declaration_pin)
        return shape
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError):
        raise ValueError(REFUSAL) from None
