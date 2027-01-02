"""Pure composition of independently pinned consumer, link, and owning proofs.

No native acquisition, caller, eligibility, or effect. The controller must
still establish the actual reviewed source, scope, current native data and
immutable source positions before using any supplied declaration.
"""
from __future__ import annotations

from dataclasses import dataclass, field
from hashlib import sha256

import identity_trigger_v2_identity_bundle as bundle
import identity_trigger_v2_identity_native as identity
import identity_trigger_v2_native_adapter as consumer
import identity_trigger_v2_upload_link as link
from identity_trigger_v2_artifact import hex_id, positive

REFUSAL = "Identity trigger-only v2 composed proof refused."


def need(ok):
    if not ok:
        raise ValueError(REFUSAL)


@dataclass(frozen=True)
class Expected:
    request: dict
    request_sha256: str
    consumer: consumer.Expected
    links: tuple[link.Expected, ...]
    identity: identity.Expected
    identity_native_pin: str


@dataclass(frozen=True)
class Observed:
    raw_request: bytes = field(repr=False)
    consumer: consumer.Observed = field(repr=False)
    links: tuple[link.Observed, ...] = field(repr=False)
    link_raw: tuple[bytes, ...] = field(repr=False)
    link_artifacts: tuple[dict, ...] = field(repr=False)
    identity: identity.Observed = field(repr=False)


@dataclass(frozen=True)
class Composition:
    contract: str
    request_pin: str
    consumer_pin: str
    identity_bundle_pin: str
    identity_native_pin: str
    declaration_pin: str


def artifact_row(row, expected, run):
    archive = expected.link
    need(type(row) is dict and positive(row.get("id")) and row["id"] == archive.artifact
         and row.get("name") == expected.record.name()
         and positive(row.get("size_in_bytes")) and row["size_in_bytes"] == archive.size
         and row.get("digest") == "sha256:" + archive.digest and row.get("expired") is False)
    origin = row.get("workflow_run")
    need(type(origin) is dict and positive(origin.get("id")) and origin["id"] == run.run
         and type(origin.get("repository_id")) is int and origin["repository_id"] == consumer.RID
         and type(origin.get("head_repository_id")) is int and origin["head_repository_id"] == consumer.RID
         and origin.get("head_sha") == run.head and origin.get("head_branch") == run.branch)


def bind_links(expected_consumer, observed_consumer, expected_links, observed_links, link_raw, link_artifacts):
    need(type(expected_links) is tuple and type(observed_links) is tuple and type(link_raw) is tuple
         and type(link_artifacts) is tuple
         and len(expected_links) == len(observed_links) == len(link_raw) == len(link_artifacts) == 3)
    native_run = expected_consumer.run
    jobs = consumer.unique_rows(observed_consumer.jobs, "jobs", consumer.native.MAX_JOBS)
    artifact_rows = consumer.unique_rows(observed_consumer.artifact_list, "artifacts", 64)
    output = []
    ids = {p.artifact for p in expected_consumer.artifact_pins}
    need(len(ids) == 3)
    for kind, ex, ob, raw, artifact, trx in zip(link.KINDS, expected_links, observed_links, link_raw,
            link_artifacts, expected_consumer.artifact_pins, strict=True):
        need(type(ex) is link.Expected and type(ob) is link.Observed
             and ex.record.kind == kind and ex.trx == trx
             and ex.link.artifact not in ids)
        ids.add(ex.link.artifact)
        result = link.verify_link(ex, ob, raw)
        found = [r for r in artifact_rows if r.get("name") == ex.record.name()]
        need(len(found) == 1)
        artifact_row(found[0], ex, native_run)
        artifact_row(artifact, ex, native_run)
        selected = [j for j in jobs if j["id"] == result.job]
        need(len(selected) == 1 and type(selected[0].get("steps")) is list)
        # Match all three link steps from the exact same observed native job,
        # not an independent merely compatible invented step tuple.
        for i, name in enumerate(ob.native_step_names):
            steps = [s for s in selected[0]["steps"] if type(s) is dict and s.get("name") == name]
            need(len(steps) == 1 and steps[0].get("number") == ob.native_step_numbers[i]
                 and steps[0].get("status") == ob.native_step_statuses[i]
                 and steps[0].get("conclusion") == ob.native_step_conclusions[i])
        output.append(consumer.UploadAssociation(result.workflow_blob, result.kind, result.job, result.number,
            result.artifact, result.size, result.digest, result.source_output_pin))
    need(tuple(output) == expected_consumer.uploads == observed_consumer.uploads)


def verify_composed(e, o):
    try:
        need(type(e) is Expected and type(o) is Observed
             and type(e.consumer) is consumer.Expected and type(o.consumer) is consumer.Observed
             and type(e.identity) is identity.Expected and type(o.identity) is identity.Observed
             and hex_id(e.request_sha256, 64) and hex_id(e.identity_native_pin, 64))
        r = e.request
        bundle.valid_request(r)
        need(type(o.raw_request) is bytes and 0 < len(o.raw_request) <= bundle.MAX_REQUEST
             and sha256(o.raw_request).hexdigest() == e.request_sha256)
        raw = bundle.parse_canonical(o.raw_request, bundle.MAX_REQUEST, newline=True)
        need(type(raw) is dict and set(raw) == {"schema","request","identityReceipts"}
             and type(raw["schema"]) is int and raw["schema"] == 2
             and type(raw["identityReceipts"]) is dict
             and set(raw["identityReceipts"]) == {"deploymentZip","handoffZip"}
             and bundle.canonical(raw["request"]) == bundle.canonical(r))
        receipts = raw["identityReceipts"]
        # The owning native check consumes precisely the same original bytes
        # as the reviewed bounded schema2 envelope; no independently swapped
        # ZIP or reserialized receipt accepted.
        need(bundle.decode_zip(receipts["deploymentZip"]) == o.identity.deployment_zip
             and bundle.decode_zip(receipts["handoffZip"]) == o.identity.handoff_zip)
        run = e.consumer.run
        need((r["candidate"],r["baseline"],r["candidateRun"],r["candidateAttempt"],
              r["candidateWorkflowBlob"],r["candidateInventory"],r["trustedInventory"],
              r["nativeDeployment"],r["nativeDeploymentStatus"])
             == (run.head,run.trusted,run.run,run.attempt,run.candidate_workflow_blob,
                 run.candidate_inventory,run.trusted_inventory,run.deployment,run.deployment_status))
        bind_links(e.consumer,o.consumer,e.links,o.links,o.link_raw,o.link_artifacts)
        c = consumer.verify_native_consumer(e.consumer, o.consumer)
        i = identity.verify_identity_native(e.identity, o.identity)
        b = e.identity.bundle
        wrapped = bundle.verify_request_bundle(o.raw_request, r, b,
            bundle.Observed(bundle.REPO,b.repository_id,b.source,b.deployment,b.handoff,
                b.deployment.name(),b.handoff.name(),False,False,b.deployment_id,b.deployment_status,
                b.deployment_source_pin,b.handoff_source_pin))
        need(c.declaration_pin == r["consumerShapePin"]
             and i.bundle_pin == wrapped.declaration_pin == r["identityHandoffPin"]
             and i.native_shape_pin == e.identity_native_pin
             and c.contract == i.contract == wrapped.contract == bundle.CONTRACT
             and i.outcome == wrapped.outcome == "handoff-accepted")
        material = {"contract":bundle.CONTRACT,"request":e.request_sha256,
                    "consumer":c.declaration_pin,"identityBundle":i.bundle_pin,
                    "identityNative":i.native_shape_pin}
        return Composition(bundle.CONTRACT,e.request_sha256,c.declaration_pin,i.bundle_pin,
            i.native_shape_pin,sha256(b"identity-v2-composed-declaration\0"+bundle.canonical(material)).hexdigest())
    except (ValueError,TypeError,KeyError,AttributeError,OverflowError,RecursionError,UnicodeError):
        raise ValueError(REFUSAL) from None
