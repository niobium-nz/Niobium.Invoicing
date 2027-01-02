// Privileged entry point: only the controller loaded from the default branch may publish readiness status.
const { setTimeout: sleep } = require('node:timers/promises');
const { activatedPipeline, verifyReleasePackageProof } = require('./reviewed-pipeline-activation.cjs');

const WORKFLOW = 'azure-deploy.yml';
const WORKFLOW_PATH = `.github/workflows/${WORKFLOW}`;
const PIPELINE_FILES = [
  WORKFLOW_PATH,
  'azure.yaml',
  'scripts/check-coverage.py',
  'scripts/test-resources.py',
  'scripts/report-storage-recovery.py',
  'scripts/deployment_identity.py',
  'scripts/test-publisher.cjs',
  'scripts/test-promotion.cjs',
  'scripts/reviewed-pipeline-activation.cjs',
  'scripts/release_custody.py',
  'scripts/release-package-metadata.cs',
  'scripts/read-only-fixture.py',
  'scripts/oauth-release-reconciliation.py',
  'scripts/reviewed-manual-release.cjs',
  '.github/workflows/release-package-only-contract.yml',
  'scripts/verify-release-package-only.py',
];
const REQUIRED_JOBS = ['Build and local tests', 'Deploy test and run integration'];
const REQUIRED_STEP = 'Run deployed integration tests';
const TRUSTED_TEST_JOB = 'Verify trusted deployed integration';
const TRUSTED_TEST_STEP = 'Run trusted deployed integration tests at ';
const TEST_EVIDENCE_DELAYS = [0, 15_000, 30_000, 60_000, 120_000, 180_000, 240_000];
const NO_DEPLOYMENT_EVIDENCE = 'This feature commit has no successful authenticated build, test deployment and deployed integration run.';

class SupersededWorkflowAttempt extends Error {}
class DeferredPromotionRun extends Error {}

function matchesFeatureRun(run, sha, repository) {
  return run != null && run.head_sha === sha && run.event === 'push' && run.head_branch !== 'main' &&
    run.head_repository?.full_name === repository && run.path === WORKFLOW_PATH;
}

function eligibleRun(run, sha, repository) {
  return matchesFeatureRun(run, sha, repository) && run.conclusion === 'success';
}

// Repository-owner designated independent reviewer. GitHub's own protected
// branch rules remain required; this is a stricter admission requirement for
// our reviewed release controllers and does not claim authors' model metadata
// can be established from a GitHub username alone.
const DESIGNATED_REVIEWER = { login: '5he11', id: 965517, type: 'User' };
function approvedHead(reviews, head, author) {
  if (!author?.login || !Number.isSafeInteger(author.id) ||
      author.login.toLowerCase() === DESIGNATED_REVIEWER.login ||
      author.id === DESIGNATED_REVIEWER.id || !Array.isArray(reviews)) return false;
  const decisions = new Map();
  for (const review of [...reviews].sort((a, b) => a.id - b.id)) {
    if (!['APPROVED', 'CHANGES_REQUESTED', 'DISMISSED'].includes(review.state)) continue;
    if (!Number.isSafeInteger(review.id) || !review.user?.login || !Number.isSafeInteger(review.user.id)) return false;
    // Preserve blocking decisions from every reviewer even though only the
    // designated independent account can provide positive approval.
    decisions.set(review.user.id, review);
  }
  const latest = [...decisions.values()];
  const approval = decisions.get(DESIGNATED_REVIEWER.id);
  return !latest.some(review => review.state === 'CHANGES_REQUESTED') &&
    approval?.user.login.toLowerCase() === DESIGNATED_REVIEWER.login &&
    approval.user.type === DESIGNATED_REVIEWER.type &&
    approval.state === 'APPROVED' && approval.commit_id === head;
}

async function authenticatePipeline(github, owner, repo, featureSha, trustedSha) {
  if (!/^[0-9a-f]{40}$/.test(trustedSha ?? '')) throw new Error('An immutable trusted main commit is required.');
  const observed=new Map();
  for (const path of PIPELINE_FILES) {
    // Read Git blob identities through the API. Never download or execute feature policy code.
    const [feature, trusted] = await Promise.all([
      github.rest.repos.getContent({ owner, repo, path, ref: featureSha }),
      github.rest.repos.getContent({ owner, repo, path, ref: trustedSha }),
    ]);
    if (feature.data.type !== 'file' || trusted.data.type !== 'file' || !feature.data.sha || !trusted.data.sha)
      throw new Error('Untrusted pipeline definition: '+path+'. Pipeline changes require reviewed activation on main before automatic certification.');
    observed.set(path,{feature:feature.data.sha,trusted:trusted.data.sha});
  }
  const changed=PIPELINE_FILES.filter(path=>observed.get(path).feature!==observed.get(path).trusted);
  if(!changed.length)return "active";
  return activatedPipeline({github,owner,repo,featureSha,trustedSha,paths:PIPELINE_FILES,observed,changed});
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

// A reviewed intentional source-only review deferral is not failed code
// or successful deployment. Inspect the same exact-attempt job response.
function isDeferredPromotion(jobs) {
  const exact = (name, conclusion) => { const matching=jobs.filter(job=>job.name===name); return matching.length===1&&matching[0].conclusion===conclusion; };
  return exact('Defer non-ready TEST promotion', 'success') && exact('Build and local tests', 'success') &&
    ['Prepare TEST OAuth on reviewed main', 'Publish the approved TEST revision', 'Deploy test and run integration',
      'Verify trusted deployed integration'].every(name => exact(name, 'skipped'));
}
async function hasDeploymentEvidence(github, owner, repo, run, trustedSha, pause) {
  for (const delay of TEST_EVIDENCE_DELAYS) {
    if (delay) await pause(delay);
    const jobs = await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt, {
      owner, repo, run_id: run.id, attempt_number: run.run_attempt, per_page: 100,
    });
    if (isDeferredPromotion(jobs)) throw new DeferredPromotionRun("The public build passed; TEST promotion is deferred.");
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

async function verifyRun(github, owner, repo, sha, trustedSha, run, pause = sleep, requireCurrentPackage=false) {
  if (!eligibleRun(run, sha, `${owner}/${repo}`) || !Number.isSafeInteger(run.run_attempt) || run.run_attempt < 1) {
    throw new Error(NO_DEPLOYMENT_EVIDENCE);
  }
  const mode=await authenticatePipeline(github, owner, repo, sha, trustedSha);
  const verified = await hasDeploymentEvidence(github, owner, repo, run, trustedSha, pause);
  if (!verified) throw new Error(NO_DEPLOYMENT_EVIDENCE);
  // Current certification/merge gates recheck the exact package attempt. A
  // historic acceptance reader retains the actual prior deployed evidence.
  if(requireCurrentPackage&&(mode!=='active'||run.head_branch?.startsWith('feature/reviewed-release-'))) {
    await verifyReleasePackageProof({github,context:{repo:{owner,repo},sha,ref:'refs/heads/'+run.head_branch},wait:false});
  }
}

async function testedRun(github, owner, repo, sha, trustedSha, runId, pause = sleep, requireCurrentPackage=false) {
  const run = await selectRun(github, owner, repo, sha, runId);
  await verifyRun(github, owner, repo, sha, trustedSha, run, pause, requireCurrentPackage);
  const current = await currentAttempt(github, owner, repo, sha, run);
  if (!eligibleRun(current, sha, `${owner}/${repo}`)) throw new Error(NO_DEPLOYMENT_EVIDENCE);
  return current;
}

async function currentTestedRun(github, owner, repo, sha, trustedSha, runId, pause=sleep) {
  return testedRun(github,owner,repo,sha,trustedSha,runId,pause,true);
}

// This is a pre-merge agent check, never a gate between a merged PR and production.
async function mergeEligibility({ github, context, pullNumber,token=process.env.GH_TOKEN,
  terminal=require("./identity-v2-transition-acquire-source.cjs").readNativeV2Terminal }) {
  const { owner, repo } = context.repo;
  const { data: pr } = await github.rest.pulls.get({ owner, repo, pull_number: pullNumber });
  if (pr.state !== 'open' || pr.draft || pr.base.ref !== 'main' || pr.head.repo?.full_name !== `${owner}/${repo}`) {
    throw new Error('Merge requires an open, ready, repository-owned PR to main.');
  }
  const reviews = await github.paginate(github.rest.pulls.listReviews, { owner, repo, pull_number: pullNumber, per_page: 100 });
  if (!approvedHead(reviews, pr.head.sha, pr.user)) throw new Error('Independent designated 5he11 approval of the current PR head is required.');
  const { data: main } = await github.rest.repos.getBranch({ owner, repo, branch: 'main' });
  const receipt=await terminal({github,token,currentMain:main.commit.sha,candidate:pr.head.sha,mode:"current",expectedMain:main.commit.sha});
  const run = await currentTestedRun(github, owner, repo, pr.head.sha, receipt.baseline,receipt.run);
  if(run.run_attempt!==receipt.attempt)throw new Error("TEST attempt was superseded.");
  const { data: comparison } = await github.rest.repos.compareCommits({ owner, repo, base: main.commit.sha, head: pr.head.sha });
  if (!['ahead', 'identical'].includes(comparison.status)) throw new Error('Update the feature branch from main and repeat deployment/tests.');
  return { pr, run };
}

// Read-only historical v1 shape for old evidence diagnosis; no current certification or status writer.
function legacyShape(value){return Object.freeze({...value,contract:"identity-interactive-v1",historical:true,current:false});}
async function historicalReadinessShape({ github, context, core, trustedSha, workflowRef, pause }) {
  const { owner, repo } = context.repo;
  const mainRef = 'refs/heads/main';
  if (context.eventName !== 'workflow_run' || context.ref !== mainRef ||
      context.sha !== trustedSha || !/^[0-9a-f]{40}$/.test(trustedSha ?? '') ||
      workflowRef !== `${owner}/${repo}/.github/workflows/pr-readiness.yml@${mainRef}`) {
    throw new Error('Repository writes require the controller defined by the immutable main workflow commit.');
  }
  // Only the actual deployment-completion event can publish the immutable
  // feature SHA's status. Opening/reopening a PR cannot mint or refresh it.
  const eventRun = context.payload.workflow_run;
  // Only the authenticated deployment-completion event publishes the immutable
  // feature SHA status. Opening/reopening a PR cannot mint or refresh it.
  if (!eventRun || eventRun.head_repository?.full_name !== `${owner}/${repo}` ||
      eventRun.event !== 'push' || eventRun.head_branch === 'main') return;
  const sha = eventRun.head_sha;
  if (!sha) throw new Error('Missing feature commit.');
  if (!Number.isSafeInteger(eventRun.id) || eventRun.id < 1) throw new Error('Missing deployment run ID.');
  const run = await selectRun(github, owner, repo, sha, eventRun.id);
  if (!run) throw new Error(NO_DEPLOYMENT_EVIDENCE);
  const expected = eventRun;
  let failure;
  let current;
  try {
    assertCurrentAttempt(run, expected, sha, `${owner}/${repo}`);
    try {
      await verifyRun(github, owner, repo, sha, trustedSha, run, pause, true);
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
  if (failure instanceof DeferredPromotionRun && eligibleRun(current, sha, `${owner}/${repo}`)) {
    core.notice('Historical TEST deployment was deferred; no current success claimed.');
    return legacyShape({owner,repo,sha,state:'pending',context:'Test deployment verified',
      description:'Public build passed; prior approved active TEST deployment retains its slot.',target_url:current.html_url});
  }
  if (failure) {
    failure.legacyShape=legacyShape({owner,repo,sha,state:'failure',context:'Test deployment verified',
      description:'A successful run with the trusted main pipeline definition is required.'});
    throw failure;
  }
  core.notice('Historical v1 evaluation only; no current eligibility or status publication.');
  return legacyShape({owner,repo,sha,state:'success',context:'Test deployment verified',
    description:'Historical authenticated deployed integration shape only.',target_url:current.html_url});
}

module.exports = { isDeferredPromotion, mergeEligibility, historicalReadinessShape, testedRun, currentTestedRun, eligibleRun, approvedHead, DESIGNATED_REVIEWER, authenticatePipeline, PIPELINE_FILES };
