"""Pure normalized consumer native evidence closure; no acquisition or issuer.

All pins and observations require independent authenticated native origins
in a future reviewed controller. This module does not authorize a merge.
"""
from dataclasses import dataclass
import re

from identity_trigger_v2_artifact import (
    ArtifactPin, ArtifactShape, ObservedArtifact, REPOSITORY,
    CONTRACT, hex_id, positive, require, verify_artifact,
)

WORKFLOW_PATH = ".github/workflows/azure-deploy.yml"
RESERVED_FEATURE = "feature/reviewed-release-identity-v2-cutover"
ADMIT = "Admit current repository feature push"
BUILD = "Build and local tests"
PUBLISHER = "Verify deployment source on reviewed main"
PREPARE = "Prepare TEST OAuth on reviewed main"
PUBLISH = "Publish the approved TEST revision"
CANDIDATE = "Deploy test and run integration"
TRUSTED = "Verify trusted deployed integration"
JOBS = (ADMIT, BUILD, PUBLISHER, PREPARE, PUBLISH, CANDIDATE, TRUSTED)
MAX_JOBS = 64
MAX_STEPS = 128
REFUSAL = "Identity trigger-only v2 native declaration refused."


@dataclass(frozen=True)
class RunPin:
    repository: str
    run: int
    attempt: int
    branch: str
    head: str
    trusted: str
    candidate_workflow_blob: str
    trusted_workflow_blob: str
    candidate_inventory: str
    trusted_inventory: str
    jobs: tuple[int, ...]
    deployment: int
    deployment_status: int


@dataclass(frozen=True)
class ObservedRun:
    repository: str
    head_repository: str
    run: int
    attempt: int
    branch: str
    head: str
    event: str
    path: str
    status: str
    conclusion: str
    candidate_workflow_blob: str
    trusted: str
    trusted_workflow_blob: str


@dataclass(frozen=True)
class Step:
    name: str
    status: str
    conclusion: str
    # Native API does not expose source step IDs. A future independent
    # adapter must authenticate this normalization by immutable definition
    # and exact native step position; missing association is not enough.
    source_id: str | None = None
    source_action: str | None = None


@dataclass(frozen=True)
class Job:
    id: int
    run: int
    attempt: int
    head: str
    name: str
    status: str
    conclusion: str
    steps: tuple[Step, ...]


@dataclass(frozen=True)
class ActiveDeployment:
    repository: str
    environment: str
    id: int
    status_id: int
    source: str
    run: int
    attempt: int
    job: int
    state: str
    current: bool


@dataclass(frozen=True)
class ArtifactInput:
    upload_job: int
    expected: ArtifactPin
    observed: ObservedArtifact
    archive: bytes


@dataclass(frozen=True)
class ConsumerShape:
    contract: str
    local: ArtifactShape
    candidate: ArtifactShape
    trusted: ArtifactShape


def text(value, limit):
    return type(value) is str and 0 < len(value) <= limit and all(" " <= c <= "~" for c in value)


def branch_valid(value):
    return (type(value) is str and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._/-]{0,255}", value) is not None
            and value.startswith("feature/") and len(value) > len("feature/") and ".." not in value
            and all(part and not part.startswith(".") and not part.endswith((".", ".lock"))
                    for part in value.split("/")))


def pin_valid(pin):
    require(type(pin) is RunPin and type(pin.repository) is str and pin.repository == REPOSITORY
            and positive(pin.run) and positive(pin.attempt) and branch_valid(pin.branch)
            and hex_id(pin.head, 40) and hex_id(pin.trusted, 40) and pin.head != pin.trusted
            and hex_id(pin.candidate_workflow_blob, 40) and hex_id(pin.trusted_workflow_blob, 40)
            and hex_id(pin.candidate_inventory, 64) and hex_id(pin.trusted_inventory, 64)
            and type(pin.jobs) is tuple and len(pin.jobs) == len(JOBS)
            and all(positive(job) for job in pin.jobs) and len(set(pin.jobs)) == len(JOBS)
            and positive(pin.deployment) and positive(pin.deployment_status))


def require_run(pin, run):
    require(type(run) is ObservedRun and positive(run.run) and positive(run.attempt)
            and all(text(value, 256) for value in (run.repository, run.head_repository, run.branch,
                run.head, run.event, run.path, run.status, run.conclusion,
                run.candidate_workflow_blob, run.trusted, run.trusted_workflow_blob)))
    require((run.repository, run.head_repository, run.run, run.attempt, run.branch,
             run.head, run.event, run.path, run.status, run.conclusion,
             run.candidate_workflow_blob, run.trusted, run.trusted_workflow_blob)
            == (REPOSITORY, REPOSITORY, pin.run, pin.attempt, pin.branch,
                pin.head, "push", WORKFLOW_PATH, "completed", "success",
                pin.candidate_workflow_blob, pin.trusted, pin.trusted_workflow_blob))


def required_steps(pin):
    return {
        ADMIT: ("Select exact protected v2 baseline before checkout",
                "Require exact selected v2 baseline SHA") if pin.branch == RESERVED_FEATURE else (),
        BUILD: ("Restore", "Build", "Delivery policy tests", "Unit tests with coverage",
                "Local integration tests with coverage", "Validate exact local v2 test inventories",
                "Check application coverage", "Upload exact local v2 TRX evidence"),
        PUBLISHER: (("Require exact admitted v2 baseline SHA",) if pin.branch == RESERVED_FEATURE else ()) +
                   ("Require the reviewed trigger-only v2 fixture before protected verification",),
        PREPARE: ("Verify the TEST deployment run and publisher", "Record the shared TEST Azure identity",
                  "Validate the client and resolve the versioned signing key"),
        PUBLISH: ("Recheck the TEST run and publisher before loading candidate code or signing in to Azure",
                  "Check the protected TEST publisher before Azure login", "Publish",
                  "Upload package custody digest receipt (test)"),
        CANDIDATE: ("Recheck the TEST run and publisher before loading candidate code or signing in to Azure",
                    "Check the protected TEST publisher before Azure login",
                    "Prepare deployed integration credentials", "Run deployed integration tests",
                    "Upload exact candidate v2 TRX evidence"),
        TRUSTED: ("Require the reviewed trigger-only v2 fixture before protected verification",
                  "Recheck the TEST run and publisher before trusted verification",
                  "Check the protected TEST publisher before Azure login",
                  "Prepare trusted integration credentials",
                  "Run trusted deployed integration tests at " + pin.trusted,
                  "Upload exact trusted v2 TRX evidence"),
    }


SOURCE_IDS = {ADMIT: "admission", PUBLISHER: "source"}
SOURCE_ACTION = "actions/github-script@v8"
SOURCE_NAMES = {ADMIT: "Authorize exact current feature source",
                PUBLISHER: "Authorize exact reviewed deployment source"}


def require_jobs(pin, jobs):
    require(type(jobs) is tuple and len(JOBS) <= len(jobs) <= MAX_JOBS)
    found = {}
    ids = set()
    required = required_steps(pin)
    for job in jobs:
        require(type(job) is Job and positive(job.id) and job.id not in ids
                and positive(job.run) and job.run == pin.run
                and positive(job.attempt) and job.attempt == pin.attempt
                and type(job.head) is str and job.head == pin.head
                and text(job.name, 256) and text(job.status, 32) and text(job.conclusion, 32)
                and type(job.steps) is tuple and len(job.steps) <= MAX_STEPS)
        ids.add(job.id)
        steps = {}
        for step in job.steps:
            require(type(step) is Step and text(step.name, 256)
                    and text(step.status, 32) and text(step.conclusion, 32)
                    and ((step.source_id is None and step.source_action is None)
                         or (text(step.source_id, 64) and text(step.source_action, 128))))
            # Only the exact gate steps must be unique; unrelated platform
            # steps may use common names (e.g. post actions cleanup).
            steps.setdefault(step.name, []).append(step)
        if job.name not in required:
            continue
        require(job.name not in found and job.id == pin.jobs[JOBS.index(job.name)]
                and job.status == "completed" and job.conclusion == "success")
        found[job.name] = job.id
        last = -1
        for name in required[job.name]:
            matches = steps.get(name, ())
            require(len(matches) == 1 and matches[0].status == "completed" and matches[0].conclusion == "success")
            position = job.steps.index(matches[0])
            require(position > last)
            last = position
        if job.name in SOURCE_IDS:
            # Historical generic fixture source may have unnamed actions.
            # The exact reserved prospective workflow has explicit fixed
            # names as well as independently reviewed source IDs/actions.
            matches = [(index, step) for index, step in enumerate(job.steps)
                       if step.source_id == SOURCE_IDS[job.name]]
            require(len(matches) == 1)
            position, step = matches[0]
            require(position > last and step.source_action == SOURCE_ACTION
                    and (pin.branch != RESERVED_FEATURE or step.name == SOURCE_NAMES[job.name])
                    and step.status == "completed" and step.conclusion == "success")
    require(set(found) == set(JOBS))


def require_deployment(pin, deployment):
    require(type(deployment) is ActiveDeployment
            and all(positive(value) for value in (deployment.id, deployment.status_id,
                    deployment.run, deployment.attempt, deployment.job))
            and type(deployment.repository) is str and type(deployment.environment) is str
            and type(deployment.source) is str and type(deployment.state) is str
            and deployment.current is True)
    require((deployment.repository, deployment.environment, deployment.id, deployment.status_id,
             deployment.source, deployment.run, deployment.attempt, deployment.job, deployment.state)
            == (REPOSITORY, "test", pin.deployment, pin.deployment_status,
                pin.head, pin.run, pin.attempt, pin.jobs[JOBS.index(PUBLISH)], "success"))


def verify_consumer_shape(pin, run, jobs, deployment, artifacts, candidate_inventory, trusted_inventory):
    """Refuse mixed source/attempt/deployment and exact artifact declarations.

    Even a positive result is only a supplied declaration/byte match;
    authenticated acquisition, Identity handoff and native enforcement are
    separate mandatory steps. No authorization or completeness flag.
    """
    try:
        pin_valid(pin)
        require_run(pin, run)
        require_jobs(pin, jobs)
        require_deployment(pin, deployment)
        require(type(artifacts) is tuple and len(artifacts) == 3)
        shapes = {}
        ids = set()
        for kind, upload_job, item in zip(("local", "candidate", "trusted"),
                tuple(pin.jobs[JOBS.index(job)] for job in (BUILD, CANDIDATE, TRUSTED)), artifacts, strict=True):
            require(type(item) is ArtifactInput and positive(item.upload_job)
                    and item.upload_job == upload_job and type(item.expected) is ArtifactPin
                    and item.expected.kind == kind and item.expected.repository == REPOSITORY
                    and item.expected.run == pin.run and item.expected.attempt == pin.attempt
                    and item.expected.head == pin.head and item.expected.artifact not in ids
                    and item.expected.trusted == (pin.trusted if kind == "trusted" else None))
            ids.add(item.expected.artifact)
            shapes[kind] = verify_artifact(item.expected, item.observed, item.archive,
                trusted_inventory if kind == "trusted" else candidate_inventory,
                pin.trusted_inventory if kind == "trusted" else pin.candidate_inventory)
        return ConsumerShape(CONTRACT, shapes["local"], shapes["candidate"], shapes["trusted"])
    except (ValueError, TypeError, KeyError, AttributeError, OverflowError, RecursionError):
        raise ValueError(REFUSAL) from None
