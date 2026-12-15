// Executed in an isolated checkout of main before any job can update the shared TEST host.
const { authenticatePipeline } = require('./delivery-policy.cjs');

async function authorizePublisher({ github, context, trustedSha, triggeringActor }) {
  const { owner, repo } = context.repo;
  const branch = context.ref?.replace(/^refs\/heads\//, '');
  const push = context.payload;
  if (context.eventName !== 'push' || !context.ref?.startsWith('refs/heads/feature/') ||
      push.deleted || push.after !== context.sha || push.repository?.full_name !== owner + '/' + repo ||
      push.repository.fork !== false || !context.actor || !triggeringActor || !/^[a-f0-9]{40}$/.test(trustedSha)) {
    throw new Error('A current feature push in the deployment repository is required.');
  }
  for (const username of new Set([context.actor, triggeringActor])) {
    const { data } = await github.rest.repos.getCollaboratorPermissionLevel({ owner, repo, username });
    if (!['admin', 'maintain'].includes(data.role_name)) {
      throw new Error('A repository maintainer must publish or rerun a TEST deployment.');
    }
  }
  const ref = async branch => (await github.rest.repos.getBranch({ owner, repo, branch })).data.commit.sha;
  const [mainSha, candidateSha] = await Promise.all([ref('main'), ref(branch)]);
  if (mainSha !== trustedSha || candidateSha !== context.sha) {
    throw new Error('The deployment or main revision has been superseded.');
  }
  const { data } = await github.rest.repos.compareCommits({ owner, repo, base: trustedSha, head: context.sha });
  if (!['ahead', 'identical'].includes(data.status)) throw new Error('Update the deployment branch from main.');
  await authenticatePipeline(github, owner, repo, context.sha, trustedSha);
  // This additional helper controls settings only after the staged workflow has been installed.
  const settings = async ref => (await github.rest.repos.getContent({
    owner, repo, ref, path: 'scripts/deployment_identity.py',
  })).data;
  const [candidate, reviewed] = await Promise.all([settings(context.sha), settings(trustedSha)]);
  if (candidate.type !== 'file' || reviewed.type !== 'file' || !candidate.sha || candidate.sha !== reviewed.sha)
    throw new Error('Identity deployment settings must match reviewed main.');
}

// GitHub protects the TEST environment, including the Azure OIDC trust. A push
// permission check cannot stand in for independent review of the deployed code.
async function requireDeploymentReview({ github, context, triggeringActor, mode, trustedSha }) {
  await authorizePublisher({ github, context, trustedSha, triggeringActor });
  // The host and its Azure publisher are shared even when the OAuth endpoints are off.
  if (!['', 'disabled', 'read', 'read-draft'].includes(mode)) throw new Error('Invalid TEST OAuth access policy.');
  const target = { ...context.repo, run_id: context.runId };
  const [environment, run, reviews] = await Promise.all([
    github.rest.repos.getEnvironment({ ...context.repo, environment_name: 'test' }),
    github.rest.actions.getWorkflowRun(target),
    github.request('GET /repos/{owner}/{repo}/actions/runs/{run_id}/approvals', target),
  ]);
  const rules = environment.data.protection_rules;
  const locked = rules?.some(rule => rule.type === 'required_reviewers' && rule.prevent_self_review === true);
  if (!locked || !Number.isSafeInteger(environment.data.id) || environment.data.name !== 'test' ||
      run.data.id !== context.runId || run.data.head_sha !== context.sha || run.data.event !== 'push' ||
      run.data.path !== '.github/workflows/azure-deploy.yml' || run.data.head_repository?.full_name !== context.payload.repository.full_name ||
      run.data.head_branch !== context.ref.slice('refs/heads/'.length) || !Array.isArray(reviews.data)) {
    throw new Error('Publishing to TEST requires an independently protected deployment for this exact revision.');
  }
  const actors = new Set([context.actor.toLowerCase(), triggeringActor.toLowerCase()]);
  const decisions = reviews.data.filter(review => review.environments?.some(
    env => env.id === environment.data.id && env.name === 'test'));
  if (decisions.length === 0 || decisions.some(review =>
    review.state !== 'approved' || !review.user?.login || actors.has(review.user.login.toLowerCase()))) {
    throw new Error('No independent approval for this TEST deployment.');
  }
}

module.exports = { authorizePublisher, requireDeploymentReview };
