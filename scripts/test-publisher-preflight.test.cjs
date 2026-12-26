const { test } = require('node:test');
const assert = require('node:assert/strict');
const { authorizePublisher, preflightFeaturePush } = require('./test-publisher.cjs');
const { PIPELINE_FILES, testedRun } = require('./delivery-policy.cjs');
const trustedSha = 'a'.repeat(40);
const candidateSha = 'b'.repeat(40);

function fixture() {
  const state = { main: trustedSha, feature: candidateSha, role: 'maintain',
    rerunRole: 'admin', compare: 'ahead', tamper: null, branchError: null, calls: [] };
  const run = { id: 10, event: 'push', path: '.github/workflows/azure-deploy.yml',
    head_sha: candidateSha, head_branch: 'feature/test', run_attempt: 1,
    head_repository: { full_name: 'owner/repo' }, conclusion: 'success' };
  const github = {
    paginate: async () => [
      { name: 'Admit current repository feature push', conclusion: 'success' },
      { name: 'Build and local tests', conclusion: 'skipped' },
      { name: 'Deploy test and run integration', conclusion: 'skipped' },
      { name: 'Verify trusted deployed integration', conclusion: 'skipped' }
    ],
    rest: { actions: { listJobsForWorkflowRunAttempt: Symbol('jobs'), getWorkflowRun: async () => ({ data: run }) },
      repos: {
        getCollaboratorPermissionLevel: async ({ username }) => {
          state.calls.push('role:' + username);
          return { data: { role_name: username === 'rerun' ? state.rerunRole : state.role } };
        },
        getBranch: async ({ branch }) => {
          state.calls.push('branch:' + branch);
          if (branch !== 'main' && state.branchError) throw state.branchError;
          return { data: { commit: { sha: branch === 'main' ? state.main : state.feature } } };
        },
        compareCommits: async () => {
          state.calls.push('compare');
          return { data: { status: state.compare } };
        },
        getContent: async ({ path, ref }) => {
          state.calls.push('blob:' + ref + ':' + path);
          return { data: { type: 'file', sha: ref === candidateSha && path === state.tamper ? 'bad' : 'blob:' + path } };
        },
      }
    }
  };
  return { state, trustedSha, triggeringActor: 'rerun', github, context: {
    repo: { owner: 'owner', repo: 'repo' }, eventName: 'push', actor: 'operator',
    ref: 'refs/heads/feature/test', sha: candidateSha,
    payload: { after: candidateSha, repository: { full_name: 'owner/repo', fork: false } }
  }};
}

test('only the exact maintainer push with immutable main pipeline passes early admission', async () => {
  const input = fixture();
  assert.deepEqual(await preflightFeaturePush(input), { admitted: true, reason: 'exact-current-feature' });
  assert.equal(input.state.calls.filter(call => call.startsWith('blob:')).length, PIPELINE_FILES.length * 2);
  assert.ok(input.state.calls.includes('compare'));
});

test('moved or missing feature skips the build without candidate content reads', async () => {
  for (const missing of [false, true]) {
    const input = fixture();
    if (missing) input.state.branchError = Object.assign(new Error('Not found'), { status: 404 });
    else input.state.feature = 'c'.repeat(40);
    assert.deepEqual(await preflightFeaturePush(input), { admitted: false, reason: 'superseded-feature' });
    assert.ok(!input.state.calls.includes('compare'));
    assert.equal(input.state.calls.filter(call => call.startsWith('blob:')).length, 0);
    await assert.rejects(authorizePublisher(input), /superseded|no longer present/);
  }
});

test('ordinary non-feature pushes decline without content, permissions or Azure access', async () => {
  const input = fixture();
  input.context.ref = 'refs/heads/wip/note';
  assert.deepEqual(await preflightFeaturePush(input), { admitted: false, reason: 'not-feature' });
  assert.deepEqual(input.state.calls, []);
});

test('invalid event, foreign repository, deleted push and untrusted maintainer fail', async () => {
  for (const mutate of [
    i => i.context.eventName = 'pull_request',
    i => i.context.payload.repository.fork = true,
    i => i.context.payload.repository.full_name = 'other/repo',
    i => i.context.payload.deleted = true,
    i => i.context.payload.after = 'd'.repeat(40),
    i => i.state.role = 'write',
    i => i.state.rerunRole = 'write',
    i => i.context.ref = 'refs/tags/feature/test',
  ]) {
    const input = fixture();
    mutate(input);
    await assert.rejects(preflightFeaturePush(input));
  }
});

test('main mismatch, diverged history, protected blob mismatch and API faults remain failures', async () => {
  for (const mutate of [
    i => i.state.main = 'd'.repeat(40),
    i => { i.state.main = 'd'.repeat(40); i.state.branchError = Object.assign(new Error('Not found'), { status: 404 }); },
    i => i.state.compare = 'diverged',
    i => i.state.tamper = PIPELINE_FILES[0],
    i => i.state.branchError = Object.assign(new Error('Forbidden'), { status: 403 }),
    i => i.state.branchError = Object.assign(new Error('Temporary failure'), { status: 503 }),
  ]) {
    const input = fixture();
    mutate(input);
    await assert.rejects(preflightFeaturePush(input));
  }
});

test('the real publisher rechecks after admission and refuses a newly superseded head', async () => {
  const input = fixture();
  assert.equal((await preflightFeaturePush(input)).admitted, true);
  input.state.feature = 'e'.repeat(40);
  await assert.rejects(authorizePublisher(input), /superseded/);
});

test('successful admission with all expensive jobs skipped never certifies a commit', async () => {
  const input = fixture();
  await assert.rejects(testedRun(input.github, 'owner', 'repo', candidateSha, trustedSha, 10, async () => {}), /no successful authenticated/);
});

test('staged publisher workflow does not enqueue non-feature push refs', () => {
  const fs=require('node:fs'),path=require('node:path');
  const staged=path.join(__dirname,'../.github/reviewed-pipelines/azure-deploy.yml');
  const active=path.join(__dirname,'../.github/workflows/azure-deploy.yml');
  const source=fs.readFileSync(fs.existsSync(staged)?staged:active,'utf8');
  const push=source.split('\n  push:\n')[1]?.split('\n  pull_request:')[0];
  assert.ok(push);
  assert.match(push,/branches: \['feature\/\*\*'\]/);
  assert.doesNotMatch(push,/branches-ignore:/);
  assert.match(source,/pull_request:\n    branches: \[main\]\n    types: \[closed\]/);
  assert.match(source,/workflow_dispatch:/);
});
