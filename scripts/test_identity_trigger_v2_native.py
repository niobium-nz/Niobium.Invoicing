"""Invented native declarations; no GitHub or deployed service access."""
from dataclasses import replace
from hashlib import sha256
import unittest

import identity_trigger_v2_native as native
import identity_trigger_v2_artifact as artifact
from test_identity_trigger_v2_artifact import HEAD, TRUSTED, manifest, rows, zip_rows


def fixture(branch="feature/fixture"):
    candidate = manifest()
    trusted = candidate.replace(b"invented separate", b"trusted invented separate")
    pin = native.RunPin(artifact.REPOSITORY, 123, 2, branch, HEAD, TRUSTED,
        "c"*40, "d"*40, sha256(candidate).hexdigest(), sha256(trusted).hexdigest(),
        (10, 11, 12, 13, 14, 15, 16), 50, 51)
    run = native.ObservedRun(pin.repository, pin.repository, pin.run, pin.attempt,
        pin.branch, pin.head, "push", native.WORKFLOW_PATH, "completed", "success",
        pin.candidate_workflow_blob, pin.trusted, pin.trusted_workflow_blob)
    jobs = tuple(native.Job(job_id, pin.run, pin.attempt, pin.head, name, "completed", "success",
        tuple(native.Step(step, "completed", "success") for step in native.required_steps(pin)[name])
        + ((native.Step(native.SOURCE_NAMES[name] if branch == native.RESERVED_FEATURE else "invented native default name", "completed", "success",
                        native.SOURCE_IDS[name], native.SOURCE_ACTION),)
           if name in native.SOURCE_IDS else ()))
        for job_id, name in zip(pin.jobs, native.JOBS, strict=True))
    deployment = native.ActiveDeployment(pin.repository, "test", pin.deployment,
        pin.deployment_status, pin.head, pin.run, pin.attempt, pin.jobs[native.JOBS.index(native.PUBLISH)], "success", True)
    artifacts = []
    for index, kind in enumerate(("local", "candidate", "trusted")):
        raw = zip_rows(rows(kind))
        expected = artifact.ArtifactPin(pin.repository, kind, pin.run, pin.attempt,
            pin.head, pin.trusted if kind == "trusted" else None, 80+index, len(raw), sha256(raw).hexdigest())
        artifacts.append(native.ArtifactInput(tuple(pin.jobs[native.JOBS.index(job)] for job in (native.BUILD, native.CANDIDATE, native.TRUSTED))[index], expected, artifact.ObservedArtifact(expected, expected.name(), False), raw))
    return pin, run, jobs, deployment, tuple(artifacts), candidate, trusted


class NativeClosureTests(unittest.TestCase):
    def refuse(self, index, value):
        args = list(fixture())
        args[index] = value
        with self.assertRaisesRegex(ValueError, native.REFUSAL):
            native.verify_consumer_shape(*args)

    def test_complete_declaration_and_exact_distinct_inventories_shape_only(self):
        args = fixture()
        out = native.verify_consumer_shape(*args)
        self.assertEqual(2, len(out.local.members))
        self.assertEqual("candidate", out.candidate.kind)
        self.assertEqual("trusted", out.trusted.kind)
        self.assertNotEqual(out.candidate.inventory_digest, out.trusted.inventory_digest)
        self.assertNotIn(HEAD, repr(out))
        self.assertFalse(hasattr(out, "eligible"))

    def test_run_source_attempt_and_repo_conflicts_refuse(self):
        pin, run, *_ = fixture()
        for changes in ({"head_repository": "other/repo"}, {"event":"pull_request"}, {"attempt":1},
                        {"branch":"main"}, {"path":"other.yml"}, {"status":"in_progress"},
                        {"conclusion":"failure"}, {"head": "e"*40}, {"trusted":"e"*40},
                        {"candidate_workflow_blob":"e"*40}, {"trusted_workflow_blob":"e"*40}):
            with self.subTest(changes=changes):
                self.refuse(1, replace(run, **changes))
        for branch in ("main", "refs/heads/feature", "invalid branch", "a//b", "x.lock", "a/.."):
            self.refuse(0, replace(pin, branch=branch))

    def test_jointly_repinned_non_feature_branch_refuses(self):
        args = fixture()
        for branch in ("bugfix/foo", "FEATURE/foo", "feature/", "feature//foo", "feature/.hidden"):
            data=list(args)
            data[0]=replace(args[0],branch=branch)
            data[1]=replace(args[1],branch=branch)
            with self.subTest(branch=branch), self.assertRaisesRegex(ValueError,native.REFUSAL):
                native.verify_consumer_shape(*data)

    def test_exact_job_and_step_status_order_no_missing_or_duplicate(self):
        _, _, jobs, *_ = fixture()
        i = native.JOBS.index(native.BUILD)
        build = jobs[i]
        for job in (replace(build, attempt=1), replace(build, id=99),
                    replace(build, conclusion="skipped"),
                    replace(build, steps=build.steps[:-1]),
                    replace(build, steps=build.steps+(build.steps[-1],)),
                    replace(build, steps=tuple(reversed(build.steps))),
                    replace(build, steps=build.steps[:-1]+(replace(build.steps[-1],conclusion="failure"),))):
            self.refuse(2, jobs[:i]+(job,)+jobs[i+1:])
        self.refuse(2, jobs[:-1])
        self.refuse(2, jobs+(replace(build,id=99),))

    def test_admission_publisher_normalized_source_and_candidate_gates_are_mandatory(self):
        args = fixture()
        jobs=args[2]
        def check(rows):
            data=list(args);data[2]=rows
            with self.assertRaisesRegex(ValueError,native.REFUSAL):
                native.verify_consumer_shape(*data)
        check(jobs[1:])
        for name in (native.ADMIT,native.PUBLISHER):
            i=native.JOBS.index(name); job=jobs[i]
            for bad in (job.steps[:-1], job.steps[:-1]+(replace(job.steps[-1],conclusion="failure"),),
                        job.steps[:-1]+(replace(job.steps[-1],source_id=None,source_action=None),),
                        job.steps[:-1]+(replace(job.steps[-1],source_action="invented/other"),)):
                check(jobs[:i]+(replace(job,steps=bad),)+jobs[i+1:])
        i=native.JOBS.index(native.CANDIDATE); job=jobs[i]
        for idx in (0,1):
            check(jobs[:i]+(replace(job,steps=job.steps[:idx]+job.steps[idx+1:]),)+jobs[i+1:])
            failed=replace(job.steps[idx],conclusion="failure")
            check(jobs[:i]+(replace(job,steps=job.steps[:idx]+(failed,)+job.steps[idx+1:]),)+jobs[i+1:])

    def test_deployment_must_be_current_exact_job_and_native_status(self):
        _, _, _, deployment, *_ = fixture()
        for changes in ({"current":False}, {"source":"e"*40}, {"run":124}, {"attempt":1},
                        {"environment":"prod"}, {"job":15}, {"state":"inactive"}, {"id":52}, {"status_id":53}):
            self.refuse(3, replace(deployment, **changes))

    def test_missing_wrong_or_duplicate_artifacts_and_trusted_inventory_refuse(self):
        args = fixture()
        artifacts=args[4]
        def check(value):
            data=list(args);data[4]=value
            with self.assertRaisesRegex(ValueError,native.REFUSAL):
                native.verify_consumer_shape(*data)
        check(artifacts[:-1])
        check(tuple(reversed(artifacts)))
        check(artifacts[:2]+(replace(artifacts[2],upload_job=artifacts[0].upload_job),))
        for change in ({"artifact":artifacts[0].expected.artifact}, {"attempt":1}, {"trusted":"e"*40}):
            wrong=replace(artifacts[2].expected,**change)
            check(artifacts[:2]+(replace(artifacts[2],expected=wrong,observed=artifact.ObservedArtifact(wrong,wrong.name(),False)),))
        data=list(args);data[6]=args[5]
        with self.assertRaisesRegex(ValueError,native.REFUSAL):
            native.verify_consumer_shape(*data)



class ReservedNativeBootstrapTests(unittest.TestCase):
    def test_exact_actual_reserved_bootstrap_and_source_names_required(self):
        args=fixture(native.RESERVED_FEATURE)
        self.assertEqual(native.verify_consumer_shape(*args).contract,native.CONTRACT)
        jobs=args[2]
        for name in (native.ADMIT,native.PUBLISHER):
            i=native.JOBS.index(name);job=jobs[i]
            for steps in (job.steps[1:],job.steps[:-1]+(replace(job.steps[-1],name="invented default"),),
                          (replace(job.steps[0],conclusion="failure"),)+job.steps[1:]):
                modified=list(args);modified[2]=jobs[:i]+(replace(job,steps=steps),)+jobs[i+1:]
                with self.assertRaisesRegex(ValueError,native.REFUSAL):
                    native.verify_consumer_shape(*modified)

if __name__ == "__main__":
    unittest.main()
