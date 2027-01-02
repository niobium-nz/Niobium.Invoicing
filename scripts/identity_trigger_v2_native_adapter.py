"""Pure supplied native consumer metadata/byte adapter, not acquisition.

Expected source positions and upload job associations must be separately
authenticated by the future reviewed source/caller. Native artifact
metadata does not expose upload job identity. No client or status writer.
"""
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from hashlib import sha256
import json
import re

import identity_trigger_v2_native as native
from identity_trigger_v2_artifact import ArtifactPin, ObservedArtifact, hex_id, positive

REPO = native.REPOSITORY
RID = 1329624089
REPO_URL = "https://api.github.com/repos/" + REPO
MAX_LIST = 3200
UPLOAD_JOBS = (native.BUILD, native.CANDIDATE, native.TRUSTED)
UPLOAD_STEPS = ("Upload exact local v2 TRX evidence",
                "Upload exact candidate v2 TRX evidence",
                "Upload exact trusted v2 TRX evidence")
KINDS = ("local", "candidate", "trusted")
REFUSAL = "Identity trigger-only v2 native consumer adapter refused."


def need(ok):
    if not ok:
        raise ValueError(REFUSAL)


@dataclass(frozen=True)
class SourceStep:
    workflow_blob: str
    job: int
    number: int
    source_id: str
    action: str
    name: str


@dataclass(frozen=True)
class UploadAssociation:
    workflow_blob: str
    kind: str
    job: int
    number: int
    artifact: int
    size: int
    digest: str
    # Independent source output receipt binding. Native getArtifact supplies
    # no job ID. Do not infer this digest or job from artifact name.
    source_output_pin: str


@dataclass(frozen=True)
class Expected:
    run: native.RunPin
    workflow_id: int
    source_steps: tuple[SourceStep, ...]
    artifact_pins: tuple[ArtifactPin, ...]
    uploads: tuple[UploadAssociation, ...]


@dataclass(frozen=True)
class Observed:
    latest_before: dict
    attempt: dict
    latest_after: dict
    candidate_workflow_blob: str
    trusted_workflow_blob: str
    trusted_source: str
    jobs: dict
    source_steps: tuple[SourceStep, ...]
    deployments: list
    statuses: list
    artifact_list: dict
    artifacts: tuple[dict, ...]
    uploads: tuple[UploadAssociation, ...]
    archives: tuple[bytes, ...] = field(repr=False)
    candidate_inventory: bytes = field(repr=False)
    trusted_inventory: bytes = field(repr=False)


@dataclass(frozen=True)
class ConsumerDeclaration:
    contract: str
    shape: native.ConsumerShape
    declaration_pin: str


def repo(row):
    return type(row) is dict and row.get("id") == RID and type(row.get("id")) is int and row.get("full_name") == REPO


def unique_rows(value, field, maximum):
    need(type(value) is dict and type(value.get("total_count")) is int
         and type(value.get(field)) is list and value["total_count"] == len(value[field])
         and 0 < len(value[field]) <= maximum)
    rows = value[field]
    need(all(type(r) is dict and positive(r.get("id")) for r in rows)
         and len({r["id"] for r in rows}) == len(rows))
    return rows


def native_time(clock):
    need(type(clock) is str and re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", clock) is not None)
    return datetime.strptime(clock, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)


def deployment_url(deployment_id):
    return f"{REPO_URL}/deployments/{deployment_id}"


def status_url(deployment_id, status_id):
    return f"{deployment_url(deployment_id)}/statuses/{status_id}"


def bounded_native(value):
    # Caller establishes fixed-route complete native pagination independently.
    need(type(value) is list and 0 < len(value) <= MAX_LIST
         and all(type(r) is dict and positive(r.get("id")) for r in value)
         and len({r["id"] for r in value}) == len(value))
    # IDs are opaque coordinates, not chronology. Require separately
    # authenticated native newest-first order, exact UTC created_at and
    # strictly decreasing times. Ambiguous equal timestamp or conflicting
    # order cannot establish which record is current.
    times = [native_time(row.get("created_at")) for row in value]
    need(all(a > b for a, b in zip(times, times[1:])))
    return value


def exact_run(expected, observed):
    pin = expected.run
    need(type(observed) is dict and positive(observed.get("id"))
         and positive(observed.get("workflow_id")) and positive(observed.get("run_attempt"))
         and repo(observed.get("repository")) and repo(observed.get("head_repository"))
         and (observed["id"], observed["workflow_id"], observed["run_attempt"],
              observed.get("head_branch"), observed.get("head_sha"), observed.get("path"),
              observed.get("event"), observed.get("status"), observed.get("conclusion"))
         == (pin.run, expected.workflow_id, pin.attempt, pin.branch, pin.head,
             native.WORKFLOW_PATH, "push", "completed", "success"))


def expected_valid(expected):
    need(type(expected) is Expected)
    pin = expected.run
    native.pin_valid(pin)
    need(positive(expected.workflow_id) and type(expected.source_steps) is tuple
         and len(expected.source_steps) == len(native.SOURCE_IDS)
         and type(expected.artifact_pins) is tuple and len(expected.artifact_pins) == 3
         and type(expected.uploads) is tuple and len(expected.uploads) == 3)
    for binding, name in zip(expected.source_steps, (native.ADMIT, native.PUBLISHER), strict=True):
        need(type(binding) is SourceStep and binding.workflow_blob == pin.candidate_workflow_blob
             and positive(binding.job) and binding.job == pin.jobs[native.JOBS.index(name)]
             and positive(binding.number) and binding.source_id == native.SOURCE_IDS[name]
             and binding.action == native.SOURCE_ACTION and native.text(binding.name, 256))
    for item, upload, kind, job_name in zip(expected.artifact_pins, expected.uploads, KINDS, UPLOAD_JOBS, strict=True):
        need(type(item) is ArtifactPin and type(upload) is UploadAssociation)
        item.name()
        need(item.kind == kind and item.repository == REPO and item.run == pin.run
             and item.attempt == pin.attempt and item.head == pin.head
             and item.trusted == (pin.trusted if kind == "trusted" else None)
             and upload.workflow_blob == pin.candidate_workflow_blob
             and upload.kind == kind and positive(upload.job)
             and upload.job == pin.jobs[native.JOBS.index(job_name)]
             and positive(upload.number) and positive(upload.artifact) and positive(upload.size)
             and (upload.artifact, upload.size, upload.digest) == (item.artifact, item.size, item.digest)
             and hex_id(upload.source_output_pin, 64) and upload.source_output_pin != "0" * 64)
    need(len({p.artifact for p in expected.artifact_pins}) == 3
         and len({u.source_output_pin for u in expected.uploads}) == 3)


def native_job_url(run, job):
    return (f"https://github.com/{REPO}/actions/runs/{run}/job/{job}",
            f"https://github.com/{REPO}/runs/{run}/jobs/{job}")


def normalize_jobs(expected, observed):
    pin = expected.run
    need(type(observed.source_steps) is tuple and observed.source_steps == expected.source_steps
         and all(type(s) is SourceStep and positive(s.job) and positive(s.number) for s in observed.source_steps))
    rows = unique_rows(observed.jobs, "jobs", native.MAX_JOBS)
    source_steps = {(s.job, s.number): s for s in expected.source_steps}
    found_steps, normalized, raw_by_id = set(), [], {}
    for row in rows:
        need(positive(row.get("run_id")) and row["run_id"] == pin.run
             and positive(row.get("run_attempt")) and row["run_attempt"] == pin.attempt
             and row.get("head_sha") == pin.head and row.get("head_branch") == pin.branch
             and row.get("html_url") in native_job_url(pin.run, row["id"])
             and native.text(row.get("name"), 256) and native.text(row.get("status"), 32)
             and native.text(row.get("conclusion"), 32)
             and type(row.get("steps")) is list and len(row["steps"]) <= native.MAX_STEPS)
        steps, previous = [], 0
        for step in row["steps"]:
            need(type(step) is dict and positive(step.get("number")) and step["number"] > previous
                 and native.text(step.get("name"), 256) and native.text(step.get("status"), 32)
                 and native.text(step.get("conclusion"), 32))
            previous = step["number"]
            key = (row["id"], previous)
            binding = source_steps.get(key)
            if binding is not None:
                need(step["name"] == binding.name)
                found_steps.add(key)
            steps.append(native.Step(step["name"], step["status"], step["conclusion"],
                binding.source_id if binding else None, binding.action if binding else None))
        normalized.append(native.Job(row["id"], pin.run, pin.attempt, pin.head,
            row["name"], row["status"], row["conclusion"], tuple(steps)))
        raw_by_id[row["id"]] = row
    need(found_steps == set(source_steps))
    native.require_jobs(pin, tuple(normalized))
    for binding, name in zip(expected.uploads, UPLOAD_STEPS, strict=True):
        step = [s for s in raw_by_id[binding.job]["steps"] if s["name"] == name]
        need(len(step) == 1 and step[0]["number"] == binding.number
             and step[0]["status"] == "completed" and step[0]["conclusion"] == "success")
    return tuple(normalized), raw_by_id


def normalize_deployment(expected, observed, jobs):
    pin = expected.run
    deployments = bounded_native(observed.deployments)
    need(all(row.get("environment") == "test" and row.get("url") == deployment_url(row["id"])
             and row.get("repository_url") == REPO_URL for row in deployments))
    row = deployments[0]
    need(row["id"] == pin.deployment and row.get("sha") == pin.head)
    statuses = bounded_native(observed.statuses)
    need(all(s.get("deployment_url") == deployment_url(row["id"])
             and s.get("url") == status_url(row["id"], s["id"])
             and s.get("repository_url") == REPO_URL
             and native_time(s["created_at"]) >= native_time(row["created_at"])
             for s in statuses))
    status = statuses[0]
    links = [status[key] for key in ("log_url", "target_url") if status.get(key) not in (None, "")]
    publish = pin.jobs[native.JOBS.index(native.PUBLISH)]
    need(status["id"] == pin.deployment_status and status.get("state") == "success"
         and status.get("environment") == "test" and bool(links)
         and all(link == jobs[publish]["html_url"] for link in links))
    return native.ActiveDeployment(REPO, "test", row["id"], status["id"], pin.head,
                                   pin.run, pin.attempt, publish, "success", True)


def artifact_coords(row, expected, run):
    need(type(row) is dict and positive(row.get("id")) and row["id"] == expected.artifact
         and row.get("name") == expected.name() and positive(row.get("size_in_bytes"))
         and row["size_in_bytes"] == expected.size and row.get("digest") == "sha256:" + expected.digest
         and row.get("expired") is False)
    origin = row.get("workflow_run")
    need(type(origin) is dict and positive(origin.get("id")) and origin["id"] == run.run
         and type(origin.get("repository_id")) is int and origin["repository_id"] == RID
         and type(origin.get("head_repository_id")) is int and origin["head_repository_id"] == RID
         and origin.get("head_sha") == run.head and origin.get("head_branch") == run.branch)


def normalize_artifacts(expected, observed):
    need(type(observed.uploads) is tuple and observed.uploads == expected.uploads
         and all(type(u) is UploadAssociation and positive(u.job) and positive(u.number)
                 and positive(u.artifact) and positive(u.size) for u in observed.uploads)
         and type(observed.artifacts) is tuple and len(observed.artifacts) == 3
         and type(observed.archives) is tuple and len(observed.archives) == 3)
    records = unique_rows(observed.artifact_list, "artifacts", 64)
    selected = []
    for pin, artifact, association, raw in zip(expected.artifact_pins, observed.artifacts,
            observed.uploads, observed.archives, strict=True):
        matches = [r for r in records if r.get("name") == pin.name()]
        need(len(matches) == 1)
        artifact_coords(matches[0], pin, expected.run)
        artifact_coords(artifact, pin, expected.run)
        selected.append(native.ArtifactInput(association.job, pin,
            ObservedArtifact(pin, artifact["name"], False), raw))
    return tuple(selected)


def verify_native_consumer(expected, observed):
    """Return supplied declaration only, never actual authority or acceptance."""
    try:
        expected_valid(expected)
        need(type(observed) is Observed)
        pin = expected.run
        for run in (observed.latest_before, observed.attempt, observed.latest_after):
            exact_run(expected, run)
        need((observed.candidate_workflow_blob, observed.trusted_workflow_blob, observed.trusted_source)
             == (pin.candidate_workflow_blob, pin.trusted_workflow_blob, pin.trusted))
        jobs, raw_jobs = normalize_jobs(expected, observed)
        deployment = normalize_deployment(expected, observed, raw_jobs)
        artifacts = normalize_artifacts(expected, observed)
        run = native.ObservedRun(REPO, REPO, pin.run, pin.attempt, pin.branch, pin.head,
            "push", native.WORKFLOW_PATH, "completed", "success", pin.candidate_workflow_blob,
            pin.trusted, pin.trusted_workflow_blob)
        shape = native.verify_consumer_shape(pin, run, jobs, deployment, artifacts,
                                             observed.candidate_inventory, observed.trusted_inventory)
        # Bind the complete normalized ordered native observation and fixed
        # source/output pins, not only the independently expected IDs.
        receipt = {"expected": asdict(expected), "jobs": [asdict(job) for job in jobs],
                   "job_step_numbers": [[row["id"], [step["number"] for step in row["steps"]]]
                                        for row in raw_jobs.values()],
                   "deployment": asdict(deployment),
                   "native_deployment_order": [[row["id"], row["created_at"]] for row in observed.deployments],
                   "native_status_order": [[row["id"], row["created_at"]] for row in observed.statuses],
                   "shape": asdict(shape)}
        material = json.dumps(receipt, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii")
        declaration_pin = sha256(b"identity-v2-native-consumer-declaration\0" + material).hexdigest()
        return ConsumerDeclaration(native.CONTRACT, shape, declaration_pin)
    except (ValueError, TypeError, KeyError, AttributeError, OverflowError, RecursionError):
        raise ValueError(REFUSAL) from None
