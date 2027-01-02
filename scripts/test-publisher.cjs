// Executed in an isolated checkout of main before any job can update the shared TEST host.
const { authenticatePipeline } = require('./delivery-policy.cjs');
const { authorizedPromotionRerun } = require('./test-promotion.cjs');
const { verifyReleasePackageProof } = require('./reviewed-pipeline-activation.cjs');
const { readFileSync, lstatSync } = require('node:fs');
const { resolve } = require('node:path');
const { verifyFeatureAdmission, FEATURE, ADMISSION } = require('./identity-v2-transition-acquire-source.cjs');


// Only a confirmed absent or moved feature ref is skippable; trusted-main drift is an error.
class SupersededFeaturePush extends Error {}

async function authorizePublisher({ github, context, trustedSha, triggeringActor, promotionEnabled=false, promotionActor }) {
  const { owner, repo } = context.repo;
  const branch = context.ref?.replace(/^refs\/heads\//, '');
  const push = context.payload;
  if (context.eventName !== 'push' || !context.ref?.startsWith('refs/heads/feature/') ||
      push.deleted || push.after !== context.sha || push.repository?.full_name !== owner + '/' + repo ||
      push.repository.fork !== false || !context.actor || !triggeringActor || !/^[a-f0-9]{40}$/.test(trustedSha)) {
    throw new Error('A current feature push in the deployment repository is required.');
  }
  // Only the fixed, pre-reviewed transition feature can use the separately
  // protected baseline. No other feature or environment can select it.
  const transition = branch === FEATURE;
  let reviewedMain = trustedSha;
  if (transition) {
    const admissionPath = resolve(__dirname, '..', ADMISSION);
    const stat = lstatSync(admissionPath);
    if (!stat.isFile() || stat.isSymbolicLink() || stat.size <= 0 || stat.size > 8192)
      throw new Error('Exact protected v2 admission is unavailable.');
    const admissionBytes = readFileSync(admissionPath);
    const admitted = await verifyFeatureAdmission({github, context, baseline:trustedSha,
      workflowSha:process.env.GITHUB_WORKFLOW_SHA, workflowRef:process.env.GITHUB_WORKFLOW_REF,
      admissionBytes});
    reviewedMain = admitted.currentMain;
    if (admitted.baseline !== trustedSha || admitted.candidate !== context.sha)
      throw new Error('Exact protected v2 admission changed.');
  }
  for (const username of new Set([context.actor, triggeringActor])) {
    if (!transition && username === triggeringActor && username !== context.actor &&
        await authorizedPromotionRerun({github,context,trustedSha,triggeringActor,promotionEnabled,promotionActor})) continue;
    const { data } = await github.rest.repos.getCollaboratorPermissionLevel({ owner, repo, username });
    if (!['admin', 'maintain'].includes(data.role_name)) {
      throw new Error('A repository maintainer must publish or rerun a TEST deployment.');
    }
  }
  const ref = async branch => (await github.rest.repos.getBranch({ owner, repo, branch })).data.commit.sha;
  const [mainSha, candidate] = await Promise.all([
    ref('main'),
    ref(branch).then(sha => ({ sha }), error => ({ error }))
  ]);
  if (mainSha !== reviewedMain) throw new Error('The reviewed main revision has been superseded.');
  if (candidate.error) {
    if (candidate.error.status !== 404) throw candidate.error;
    throw new SupersededFeaturePush('The feature branch is no longer present.');
  }
  if (candidate.sha !== context.sha) {
    throw new SupersededFeaturePush('The deployment feature revision has been superseded.');
  }
  const { data } = await github.rest.repos.compareCommits({ owner, repo, base: reviewedMain, head: context.sha });
  if (!['ahead', 'identical'].includes(data.status)) throw new Error('Update the deployment branch from main.');
  // The workflow, settings helper and reviewed pipeline files must all match
  // the independently authorized immutable baseline (ordinary main otherwise).
  const mode=await authenticatePipeline(github, owner, repo, context.sha, trustedSha);
  if(mode!=='active'&&!context.ref.startsWith('refs/heads/feature/reviewed-release-'))
    throw new Error('Exact reviewed release activation requires the dedicated candidate branch.');
  return mode;
}

// A cheap, read-only preflight before checkout of candidate code or the expensive
// local build. The final publisher independently re-authenticates everything.
async function preflightFeaturePush(input) {
  const { context, trustedSha, triggeringActor } = input;
  const { owner, repo } = context.repo;
  const push = context.payload;
  if (context.eventName !== 'push' || !context.ref?.startsWith('refs/heads/') ||
      push.deleted || push.after !== context.sha || push.repository?.full_name !== owner + '/' + repo ||
      push.repository.fork !== false || !context.actor || !triggeringActor || !/^[a-f0-9]{40}$/.test(trustedSha)) {
    throw new Error('A current repository branch push is required.');
  }
  if (!context.ref.startsWith('refs/heads/feature/')) return { admitted: false, reason: 'not-feature' };
  try {
    const mode=await authorizePublisher(input);
    if(mode!=='active'||context.ref.startsWith('refs/heads/feature/reviewed-release-')) {
      await verifyReleasePackageProof({...input,wait:true});
      if(await authorizePublisher(input)!==mode)throw new Error('The reviewed activation changed during package proof.');
    }
    return { admitted: true, reason: 'exact-current-feature' };
  } catch (error) {
    if (error instanceof SupersededFeaturePush) return { admitted: false, reason: 'superseded-feature' };
    throw error;
  }
}

// GitHub applies any environment rules before starting the job. Verify the
// actual run and publisher on every runner, including reruns without a review.
async function verifyTestRun({ github, context, triggeringActor, mode, trustedSha, promotionEnabled=false, promotionActor }) {
  const policy=await authorizePublisher({ github, context, trustedSha, triggeringActor, promotionEnabled, promotionActor });
  if(policy!=='active'||context.ref.startsWith('refs/heads/feature/reviewed-release-')) {
    await verifyReleasePackageProof({github,context,wait:false});
    if(await authorizePublisher({github,context, trustedSha, triggeringActor, promotionEnabled, promotionActor})!==policy)
      throw new Error('The reviewed activation changed during package recheck.');
  }
  if (!['', 'disabled', 'read', 'read-draft'].includes(mode)) throw new Error('Invalid TEST OAuth access policy.');
  const { data: run } = await github.rest.actions.getWorkflowRun({ ...context.repo, run_id: context.runId });
  if (!Number.isSafeInteger(context.runId) || run.id !== context.runId || run.head_sha !== context.sha ||
      run.event !== 'push' || run.path !== '.github/workflows/azure-deploy.yml' ||
      run.head_repository?.full_name !== context.payload.repository.full_name ||
      run.head_branch !== context.ref.slice('refs/heads/'.length)) {
    throw new Error('The TEST run must match the current feature push and deployment workflow.');
  }
  return policy;
}

module.exports = { authorizePublisher, verifyTestRun, preflightFeaturePush };

