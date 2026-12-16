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

// GitHub applies any environment rules before starting the job. Verify the
// actual run and publisher on every runner, including reruns without a review.
async function verifyTestRun({ github, context, triggeringActor, mode, trustedSha }) {
  await authorizePublisher({ github, context, trustedSha, triggeringActor });
  if (!['', 'disabled', 'read', 'read-draft'].includes(mode)) throw new Error('Invalid TEST OAuth access policy.');
  const { data: run } = await github.rest.actions.getWorkflowRun({ ...context.repo, run_id: context.runId });
  if (!Number.isSafeInteger(context.runId) || run.id !== context.runId || run.head_sha !== context.sha ||
      run.event !== 'push' || run.path !== '.github/workflows/azure-deploy.yml' ||
      run.head_repository?.full_name !== context.payload.repository.full_name ||
      run.head_branch !== context.ref.slice('refs/heads/'.length)) {
    throw new Error('The TEST run must match the current feature push and deployment workflow.');
  }
}

module.exports = { authorizePublisher, verifyTestRun };
