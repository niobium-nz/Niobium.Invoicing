// Privileged entry point: only the controller loaded from the default branch may publish readiness status.
const { setTimeout: sleep } = require('node:timers/promises');

const WORKFLOW = 'azure-deploy.yml';
const WORKFLOW_PATH = `.github/workflows/${WORKFLOW}`;
const PIPELINE_FILES = [
  WORKFLOW_PATH,
  'azure.yaml',
  'scripts/check-coverage.py',
  'scripts/test-resources.py',
  'scripts/report-storage-recovery.py',
  'scripts/deployment_identity.py',
];
const REVIEWED_PIPELINE_BASE = Object.freeze({
  '.github/workflows/azure-deploy.yml': 'bdff93d02196acafdf8a5b38a4189dd1b88dc56b',
  'azure.yaml': '0fd9ff346f436cd831d8b07e1707e4f94fc70253',
  'scripts/check-coverage.py': '7c2b6a0502f26d7fd7ab9226a991000f2775cfe5',
  'scripts/test-resources.py': 'fff5459d87802f90683354893415857a51b62a32',
  'scripts/report-storage-recovery.py': '20b2714270420a13eab9ecb35063dedb73ebbe9e',
  'scripts/deployment_identity.py': 'ecc60939c7ffb5a6c76e70db9c00be7ba6b24abc',
});
const REVIEWED_PIPELINE_REPLACEMENTS = Object.freeze([
  Object.freeze({ path: '.github/workflows/azure-deploy.yml', staged: '.github/reviewed-pipelines/azure-deploy.yml',
    sha: '7e7eccd2aa654431ddd423b3d0e9dda47684ea40' }),
  Object.freeze({ path: 'scripts/deployment_identity.py', staged: '.github/reviewed-pipelines/deployment_identity.py',
    sha: '5e386aa2774f00996f5cb889a364f8b80d0cfa76' }),
]);
const REQUIRED_JOBS = ['Build and local tests', 'Deploy test and run integration'];
const REQUIRED_STEP = 'Run deployed integration tests';
const TRUSTED_TEST_JOB = 'Verify trusted deployed integration';
const TRUSTED_TEST_STEP = 'Run trusted deployed integration tests at ';
const TEST_EVIDENCE_DELAYS = [0, 15_000, 30_000, 60_000, 120_000, 180_000, 240_000];
const NO_DEPLOYMENT_EVIDENCE = 'This feature commit has no successful authenticated build, test deployment and deployed integration run.';

class SupersededWorkflowAttempt extends Error {}

function matchesFeatureRun(run, sha, repository) {
  return run != null && run.head_sha === sha && run.event === 'push' && run.head_branch !== 'main' &&
    run.head_repository?.full_name === repository && run.path === WORKFLOW_PATH;
}

function eligibleRun(run, sha, repository) {
  return matchesFeatureRun(run, sha, repository) && run.conclusion === 'success';
}

function approvedHead(reviews, head) {
  const decisions = new Map();
  for (const review of [...reviews].sort((a, b) => a.id - b.id)) {
    if (['APPROVED', 'CHANGES_REQUESTED', 'DISMISSED'].includes(review.state)) decisions.set(review.user.login, review);
  }
  const latest = [...decisions.values()];
  return !latest.some(review => review.state === 'CHANGES_REQUESTED') &&
    latest.some(review => review.state === 'APPROVED' && review.commit_id === head);
}

async function authenticatePipeline(github, owner, repo, featureSha, trustedSha) {
  if (!/^[0-9a-f]{40}$/.test(trustedSha ?? '')) throw new Error('An immutable trusted main commit is required.');
  const observed = new Map();
  for (const path of PIPELINE_FILES) {
    // Read Git blob identities through the API. Never download or execute feature policy code.
    const [feature, trusted] = await Promise.all([
      github.rest.repos.getContent({ owner, repo, path, ref: featureSha }),
      github.rest.repos.getContent({ owner, repo, path, ref: trustedSha }),
    ]);
    if (feature.data.type !== 'file' || trusted.data.type !== 'file' || !feature.data.sha || !trusted.data.sha) {
      throw new Error(`Untrusted pipeline definition: ${path}. Pipeline changes require reviewed activation on main before automatic certification.`);
    }
    observed.set(path, { feature: feature.data.sha, trusted: trusted.data.sha });
  }
  const changed = PIPELINE_FILES.filter(path => observed.get(path).feature !== observed.get(path).trusted);
  if (changed.length === 0) return;

  // Only the complete predecessor may activate both reviewed replacements as one transition.
  const matchesBase = PIPELINE_FILES.every(path => observed.get(path).trusted === REVIEWED_PIPELINE_BASE[path]);
  const matchesReplacement = changed.length === REVIEWED_PIPELINE_REPLACEMENTS.length &&
    REVIEWED_PIPELINE_REPLACEMENTS.every(({ path, sha }) => changed.includes(path) && observed.get(path).feature === sha);
  if (!matchesBase || !matchesReplacement) {
    throw new Error(`Untrusted pipeline definition: ${changed.join(', ')}. No exact reviewed replacement pair for this main pipeline.`);
  }
  for (const { staged, sha } of REVIEWED_PIPELINE_REPLACEMENTS) {
    const { data } = await github.rest.repos.getContent({ owner, repo, path: staged, ref: trustedSha });
    if (data.type !== 'file' || data.sha !== sha) {
      throw new Error(`Untrusted pipeline definition: staged main file ${staged} does not match its pinned revision.`);
    }
  }
}

function testStepEvidence(job, name) {
  const step = job.steps?.find(step => step.name === name);
  if (!step) {
    const wrongBaseline = name.startsWith(TRUSTED_TEST_STEP) && job.steps?.some(candidate =>
      candidate.status === 'completed' && /^Run trusted deployed integration tests at [a-f0-9]{40}$/.test(candidate.name));
    return wrongBaseline ? 'rejected' : 'incomplete';
  }
  if (step.conclusion && step.conclusion !== 'success') return 'rejected';
  return step.conclusion === 'success' && step.status === 'completed' ? 'verified' : 'incomplete';
}

async function hasDeploymentEvidence(github, owner, repo, run, trustedSha, pause) {
  for (const delay of TEST_EVIDENCE_DELAYS) {
    if (delay) await pause(delay);
    const jobs = await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt, {
      owner, repo, run_id: run.id, attempt_number: run.run_attempt, per_page: 100,
    });
    const [build, deployment] = REQUIRED_JOBS.map(name => jobs.find(job => job.name === name));
    const trusted = jobs.find(job => job.name === TRUSTED_TEST_JOB);
    if (![build, deployment, trusted].every(job => job?.conclusion === 'success')) return false;

    // GitHub can publish completed jobs before it supplies their final step conclusions.
    // Re-read only the selected attempt and require success from both exact test steps.
    const candidate = testStepEvidence(deployment, REQUIRED_STEP);
    const baseline = testStepEvidence(trusted, TRUSTED_TEST_STEP + trustedSha);
    if (candidate === 'verified' && baseline === 'verified') return true;
    if (candidate === 'rejected' || baseline === 'rejected') return false;
  }
  return false;
}

async function selectRun(github, owner, repo, sha, runId) {
  // A workflow_run notification addresses one run. Read its current attempt by ID.
  if (runId) {
    const { data: run } = await github.rest.actions.getWorkflowRun({ owner, repo, run_id: runId });
    if (run?.id !== runId) throw new Error('The deployment run could not be verified.');
    return run;
  }
  const runs = await github.paginate(github.rest.actions.listWorkflowRuns, {
    owner, repo, workflow_id: WORKFLOW, event: 'push', head_sha: sha, per_page: 100,
  });
  return [...runs].sort((a, b) => Date.parse(b.updated_at) - Date.parse(a.updated_at))[0];
}

function assertCurrentAttempt(observed, expected, sha, repository) {
  if (observed?.id !== expected.id || !matchesFeatureRun(observed, sha, repository) ||
      !Number.isSafeInteger(observed.run_attempt) || !Number.isSafeInteger(expected.run_attempt) ||
      observed.run_attempt < 1 || expected.run_attempt < 1) {
    throw new Error('The current deployment run attempt could not be verified.');
  }
  if (observed.run_attempt > expected.run_attempt) {
    throw new SupersededWorkflowAttempt('A newer test run attempt is available.');
  }
  if (observed.run_attempt !== expected.run_attempt) {
    throw new Error('The current deployment run attempt could not be verified.');
  }
}

async function currentAttempt(github, owner, repo, sha, expected) {
  const { data } = await github.rest.actions.getWorkflowRun({ owner, repo, run_id: expected.id });
  assertCurrentAttempt(data, expected, sha, `${owner}/${repo}`);
  return data;
}

async function verifyRun(github, owner, repo, sha, trustedSha, run, pause = sleep) {
  if (!eligibleRun(run, sha, `${owner}/${repo}`) || !Number.isSafeInteger(run.run_attempt) || run.run_attempt < 1) {
    throw new Error(NO_DEPLOYMENT_EVIDENCE);
  }
  await authenticatePipeline(github, owner, repo, sha, trustedSha);
  const verified = await hasDeploymentEvidence(github, owner, repo, run, trustedSha, pause);
  if (!verified) throw new Error(NO_DEPLOYMENT_EVIDENCE);
}

async function testedRun(github, owner, repo, sha, trustedSha, runId, pause = sleep) {
  const run = await selectRun(github, owner, repo, sha, runId);
  await verifyRun(github, owner, repo, sha, trustedSha, run, pause);
  const current = await currentAttempt(github, owner, repo, sha, run);
  if (!eligibleRun(current, sha, `${owner}/${repo}`)) throw new Error(NO_DEPLOYMENT_EVIDENCE);
  return current;
}

// This is a pre-merge agent check, never a gate between a merged PR and production.
async function mergeEligibility({ github, context, pullNumber }) {
  const { owner, repo } = context.repo;
  const { data: pr } = await github.rest.pulls.get({ owner, repo, pull_number: pullNumber });
  if (pr.state !== 'open' || pr.draft || pr.base.ref !== 'main' || pr.head.repo?.full_name !== `${owner}/${repo}`) {
    throw new Error('Merge requires an open, ready, repository-owned PR to main.');
  }
  const reviews = await github.paginate(github.rest.pulls.listReviews, { owner, repo, pull_number: pullNumber, per_page: 100 });
  if (!approvedHead(reviews, pr.head.sha)) throw new Error('Approval of the current PR head is required.');
  const { data: main } = await github.rest.repos.getBranch({ owner, repo, branch: 'main' });
  const run = await testedRun(github, owner, repo, pr.head.sha, main.commit.sha);
  const { data: comparison } = await github.rest.repos.compareCommits({ owner, repo, base: main.commit.sha, head: pr.head.sha });
  if (!['ahead', 'identical'].includes(comparison.status)) throw new Error('Update the feature branch from main and repeat deployment/tests.');
  return { pr, run };
}

async function readiness({ github, context, core, trustedSha, workflowRef, pause }) {
  const { owner, repo } = context.repo;
  const mainRef = 'refs/heads/main';
  if (!['workflow_run', 'pull_request_target'].includes(context.eventName) || context.ref !== mainRef ||
      context.sha !== trustedSha || !/^[0-9a-f]{40}$/.test(trustedSha ?? '') ||
      workflowRef !== `${owner}/${repo}/.github/workflows/pr-readiness.yml@${mainRef}`) {
    throw new Error('Repository writes require the controller defined by the immutable main workflow commit.');
  }
  const pr = context.payload.pull_request;
  const eventRun = context.payload.workflow_run;
  if (pr && pr.head.repo?.full_name !== `${owner}/${repo}`) return;
  if (eventRun && (eventRun.head_repository?.full_name !== `${owner}/${repo}` || eventRun.event !== 'push' || eventRun.head_branch === 'main')) return;
  const sha = pr?.head.sha ?? eventRun?.head_sha;
  if (!sha) throw new Error('Missing feature commit.');
  if (eventRun && (!Number.isSafeInteger(eventRun.id) || eventRun.id < 1)) throw new Error('Missing deployment run ID.');
  const run = await selectRun(github, owner, repo, sha, eventRun?.id);
  if (!run) throw new Error(NO_DEPLOYMENT_EVIDENCE);
  const expected = eventRun ?? run;
  let failure;
  let current;
  try {
    assertCurrentAttempt(run, expected, sha, `${owner}/${repo}`);
    try {
      await verifyRun(github, owner, repo, sha, trustedSha, run, pause);
    } catch (error) {
      failure = error;
    }
    // Confirm attempt identity even when job or pipeline evidence could not be read.
    current = await currentAttempt(github, owner, repo, sha, expected);
    if (!failure && !eligibleRun(current, sha, `${owner}/${repo}`)) failure = new Error(NO_DEPLOYMENT_EVIDENCE);
  } catch (error) {
    if (error instanceof SupersededWorkflowAttempt) {
      core.notice(error.message);
      return;
    }
    throw error;
  }
  if (failure) {
    await github.rest.repos.createCommitStatus({ owner, repo, sha, state: 'failure', context: 'Test deployment verified',
      description: 'A successful run with the trusted main pipeline definition is required.' });
    throw failure;
  }
  await github.rest.repos.createCommitStatus({ owner, repo, sha, state: 'success', context: 'Test deployment verified',
    description: 'This commit passed the authenticated deployed integration workflow.', target_url: current.html_url });
  core.notice(`Feature commit is eligible for review: ${current.html_url}`);
}

module.exports = { mergeEligibility, readiness, testedRun, eligibleRun, approvedHead, authenticatePipeline, PIPELINE_FILES,
  REVIEWED_PIPELINE_BASE, REVIEWED_PIPELINE_REPLACEMENTS };
