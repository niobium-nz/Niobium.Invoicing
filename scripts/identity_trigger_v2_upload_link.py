"""Pure categorical v2 upload-link record/receipt declaration.

Pinned upload-artifact v4.6.2 provides ID and lowercase digest outputs.
The later writer and native acquisition must establish actual source
position/job and output attribution. No filesystem, client, or status
operation in this module.
"""
from dataclasses import asdict, dataclass, field
from hashlib import sha256
import re
import struct
import zlib
from zipfile import BadZipFile

from identity_trigger_v2_artifact import ArtifactPin, hex_id, positive
from identity_trigger_v2_identity_bundle import canonical, single_member, MAX_ZIP, MAX_MEMBER

REPO = "niobium-nz/Niobium.Invoicing"
RID = 1329624089
ACTION = "actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02"
LINK_MEMBER = "identity-v2-upload-link.json"
CONTRACT = "identity-trigger-only-v2"
REFUSAL = "Identity trigger-only v2 upload link refused."
KINDS = ("local", "candidate", "trusted")


def need(ok):
    if not ok:
        raise ValueError(REFUSAL)


def logical_job(kind):
    need(type(kind) is str and kind in KINDS)
    return {"local":"verify","candidate":"test","trusted":"trusted-test"}[kind]


def upload_step(kind):
    logical_job(kind)
    return f"v2-{kind}-trx"


def stage_names(kind):
    logical_job(kind)
    return (f"Upload exact {kind} v2 TRX evidence",
            f"Write exact {kind} v2 upload link",
            f"Upload exact {kind} v2 upload link")


def decimal(value):
    need(type(value) is str and re.fullmatch(r"[1-9][0-9]{0,15}",value) is not None)
    number = int(value)
    need(positive(number))
    return number


@dataclass(frozen=True)
class LinkRecord:
    kind: str
    head: str
    run: int
    attempt: int
    workflow_source: str
    trusted: str | None
    artifact: int
    digest: str

    def name(self):
        valid_record(self)
        suffix = "-" + self.trusted if self.trusted is not None else ""
        return f"identity-v2-upload-link-{self.kind}-{self.run}-{self.attempt}-{self.head}{suffix}"


def valid_record(record):
    need(type(record) is LinkRecord and type(record.kind) is str and record.kind in KINDS
         and hex_id(record.head,40) and hex_id(record.workflow_source,40)
         and record.workflow_source == record.head
         and all(positive(x) for x in (record.run,record.attempt,record.artifact))
         and hex_id(record.digest,64))
    need((hex_id(record.trusted,40) and record.trusted != record.head)
         if record.kind == "trusted" else record.trusted is None)


def make_record(kind, head, run, attempt, workflow_source, trusted, artifact_id, artifact_digest,
                *, supplied_logical_job, supplied_upload_step):
    """Pure fixed output formatting. Actual env/context verified by later source writer."""
    try:
        need(supplied_logical_job == logical_job(kind) and supplied_upload_step == upload_step(kind))
        record = LinkRecord(kind,head,decimal(run),decimal(attempt),workflow_source,trusted,
                            decimal(artifact_id),artifact_digest)
        valid_record(record)
        return record
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError):
        raise ValueError(REFUSAL) from None


def record_value(record):
    valid_record(record)
    return {"schema":1,"repository":REPO,"repositoryId":RID,"contract":CONTRACT,
        "kind":record.kind,"head":record.head,"run":record.run,"attempt":record.attempt,
        "workflowSource":record.workflow_source,"trusted":record.trusted,
        "logicalJob":logical_job(record.kind),"uploadStep":upload_step(record.kind),
        "artifactId":record.artifact,"archiveDigest":record.digest}


def record_bytes(record):
    raw = canonical(record_value(record))
    need(0 < len(raw) <= MAX_MEMBER)
    return raw


@dataclass(frozen=True)
class LinkArchive:
    artifact: int
    size: int
    digest: str
    member_digest: str


@dataclass(frozen=True)
class SourceSteps:
    workflow_blob: str
    job: int
    upload_number: int
    writer_number: int
    link_number: int
    upload_action: str
    link_action: str
    # Independently selected reviewed exact immutable source step positions.
    # Native artifact metadata contains no job ID.
    source_position_pin: str


@dataclass(frozen=True)
class Expected:
    record: LinkRecord
    trx: ArtifactPin
    link: LinkArchive
    steps: SourceSteps


@dataclass(frozen=True)
class Observed:
    record: LinkRecord
    trx: ArtifactPin
    link: LinkArchive
    steps: SourceSteps
    link_name: str
    expired: bool
    native_step_names: tuple[str, ...]
    native_step_numbers: tuple[int, ...]
    native_step_statuses: tuple[str, ...]
    native_step_conclusions: tuple[str, ...]


@dataclass(frozen=True)
class LinkShape:
    workflow_blob: str
    kind: str
    job: int
    number: int
    artifact: int
    size: int
    digest: str
    source_output_pin: str


def valid_archive(link):
    need(type(link) is LinkArchive and positive(link.artifact) and positive(link.size)
         and link.size <= MAX_ZIP and hex_id(link.digest,64) and hex_id(link.member_digest,64))


def valid_steps(steps):
    need(type(steps) is SourceSteps and hex_id(steps.workflow_blob,40)
         and all(positive(x) for x in (steps.job,steps.upload_number,steps.writer_number,steps.link_number))
         and steps.upload_number < steps.writer_number < steps.link_number
         and steps.upload_action == steps.link_action == ACTION
         and hex_id(steps.source_position_pin,64) and steps.source_position_pin != "0"*64)


def valid_expected(e):
    need(type(e) is Expected and type(e.trx) is ArtifactPin)
    valid_record(e.record);valid_archive(e.link);valid_steps(e.steps)
    e.trx.name()
    r=e.record
    need((e.trx.repository,e.trx.kind,e.trx.head,e.trx.run,e.trx.attempt,e.trx.trusted,e.trx.artifact,e.trx.digest)
         ==(REPO,r.kind,r.head,r.run,r.attempt,r.trusted,r.artifact,r.digest)
         and e.link.artifact != e.trx.artifact
         and e.link.member_digest == sha256(record_bytes(r)).hexdigest())


def verify_link(expected, observed, raw):
    try:
        e,o=expected,observed
        valid_expected(e)
        need(type(o) is Observed and type(o.trx) is ArtifactPin)
        valid_record(o.record);valid_archive(o.link);valid_steps(o.steps)
        o.trx.name()
        need((o.record,o.trx,o.link,o.steps)==(e.record,e.trx,e.link,e.steps)
             and o.link_name==e.record.name() and o.expired is False
             and type(o.native_step_names) is tuple and o.native_step_names==stage_names(e.record.kind)
             and type(o.native_step_numbers) is tuple and all(positive(x) for x in o.native_step_numbers)
             and o.native_step_numbers==(e.steps.upload_number,e.steps.writer_number,e.steps.link_number)
             and type(o.native_step_statuses) is tuple and o.native_step_statuses==("completed",)*3
             and type(o.native_step_conclusions) is tuple and o.native_step_conclusions==("success",)*3)
        # Shared independently reviewed single-member original ZIP verifier
        # caps central directory/member expansion before exact layout/CRC.
        value=single_member(raw,e.link,LINK_MEMBER,e.link.member_digest)
        need(type(value) is dict and canonical(value)==record_bytes(e.record))
        pin=sha256(b"identity-v2-upload-link-declaration\0"+canonical({
            "expected":asdict(e),"nativeNames":o.native_step_names,
            "nativeNumbers":o.native_step_numbers,"nativeStatus":o.native_step_statuses,
            "nativeConclusion":o.native_step_conclusions})).hexdigest()
        return LinkShape(e.steps.workflow_blob,e.record.kind,e.steps.job,e.steps.upload_number,
                         e.trx.artifact,e.trx.size,e.trx.digest,pin)
    except (BadZipFile,ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,
            UnicodeError,struct.error,zlib.error,RuntimeError,OSError,NotImplementedError):
        raise ValueError(REFUSAL) from None
