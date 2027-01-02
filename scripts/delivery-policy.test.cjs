const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');
const { approvedHead, eligibleRun, testedRun, mergeEligibility, historicalReadinessShape, PIPELINE_FILES } = require('./delivery-policy.cjs');
const { contractsChanged } = require('./package-policy.cjs');
// Preserve the old native verification regressions as historical read-only
// invented shapes. The production helper cannot mint an actual status.
async function readiness(input){
  const old=input.github.rest.repos.createCommitStatus;
  input.github.rest.repos.createCommitStatus=()=>{throw Error("retired status writer invoked");};
  try{const result=await historicalReadinessShape(input);if(result){assert.equal(result.historical,true);assert.equal(result.current,false);input.state.statuses.push(result);}}
  catch(error){if(error.legacyShape){assert.equal(error.legacyShape.historical,true);assert.equal(error.legacyShape.current,false);input.state.statuses.push(error.legacyShape);}throw error;}
  finally{input.github.rest.repos.createCommitStatus=old;}
}
const trustedSha = 'a'.repeat(40);
const run = { id: 42, run_attempt: 1, head_sha: 'head', event: 'push', head_branch: 'feature/test', conclusion: 'success',
  head_repository: { full_name: 'owner/repo' }, path: '.github/workflows/azure-deploy.yml',
  updated_at: '2026-10-30T12:00:00Z', html_url: 'https://github.com/owner/repo/actions/runs/42' };

function fixture() {
  const state = {
    pr: { number: 7, state: 'open', draft: false, base: { ref: 'main' }, head: { sha: 'head', ref: 'feature/test', repo: { full_name: 'owner/repo' } }, user: { login: 'author', id: 42, type:'User' } },
    reviews: [{ id: 1, state: 'APPROVED', commit_id: 'head', user: { login: '5he11', id: 965517, type:'User' } }],
    runs: [{ ...run }],
    jobs: [{ name: 'Build and local tests', conclusion: 'success' },
      { name: 'Deploy test and run integration', conclusion: 'success',
        steps: [{ name: 'Run deployed integration tests', status: 'completed', conclusion: 'success' }] },
      { name: 'Verify trusted deployed integration', conclusion: 'success',
        steps: [{ name: `Run trusted deployed integration tests at ${trustedSha}`, status: 'completed', conclusion: 'success' }] }],
    jobSnapshots: [], jobReads: [], jobReadError: null, evidenceWaits: [], runReads: [], runSnapshots: [],
    comparison: { status: 'ahead' },
    created: [], statuses: [], notices: [], contentReads: [], tamperedPath: null, missingTrustedPath: null,
  };
  const github = {
    paginate: async (method, args) => {
      if (method === 'runs') assert.equal(args.head_sha, 'head');
      if (method === 'jobs') {
        state.jobReads.push(args);
        if (state.jobReadError) throw state.jobReadError;
        if (state.jobSnapshots.length) return state.jobSnapshots.shift();
      }
      return state[method];
    },
    rest: {
      actions: {
        listWorkflowRuns: 'runs', listJobsForWorkflowRunAttempt: 'jobs',
        getWorkflowRun: async ({ run_id }) => {
          state.runReads.push(run_id);
          const response = state.runSnapshots.length ? state.runSnapshots.shift() : state.runs.find(entry => entry.id === run_id);
          if (response instanceof Error) throw response;
          return { data: response };
        },
      },
      pulls: { get: async () => ({ data: state.pr }), listReviews: 'reviews',
        create: async args => { state.created.push(args); throw new Error('Readiness must never create a PR.'); } },
      repos: {
        getBranch: async () => ({ data: { commit: { sha: trustedSha } } }),
        getContent: async args => {
          state.contentReads.push(args);
          assert.ok(['head', trustedSha].includes(args.ref));
          if (args.ref === trustedSha && args.path === state.missingTrustedPath) throw new Error('Missing trusted file');
          return { data: { type: 'file', sha: args.ref === 'head' && args.path === state.tamperedPath ? 'no-op-pipeline' : `blob:${args.path}` } };
        },
        compareCommits: async () => ({ data: state.comparison }), createCommitStatus: async status => state.statuses.push(status),
      },
    },
  };
  return { state, github, pullNumber: 7, trustedSha,terminal:async()=>({baseline:trustedSha,run:run.id,attempt:run.run_attempt}), pause: async delay => state.evidenceWaits.push(delay),
    workflowRef: 'owner/repo/.github/workflows/pr-readiness.yml@refs/heads/main',
    context: { repo: { owner: 'owner', repo: 'repo' }, sha: trustedSha, ref: 'refs/heads/main', eventName: 'workflow_run', payload: { workflow_run: { ...run } } },
    core: { notice: message => state.notices.push(message) } };
}

function packageRepository(t) {
  const cwd = fs.mkdtempSync(path.join(os.tmpdir(), 'invoicing-package-'));
  t.after(() => fs.rmSync(cwd, { recursive: true, force: true }));
  const git = (...args) => execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git('init', '--quiet'); git('config', 'user.name', 'Package test'); git('config', 'user.email', 'test@example.invalid');
  const write = (file, content = 'example\n') => {
    fs.mkdirSync(path.dirname(path.join(cwd, file)), { recursive: true });
    fs.writeFileSync(path.join(cwd, file), content);
  };
  const commit = () => { git('add', '.'); git('-c', 'core.hooksPath=/dev/null', 'commit', '--quiet', '--no-gpg-sign', '-m', 'Test tree'); return git('rev-parse', 'HEAD'); };
  write('README.md'); commit();
  return { cwd, git, write, commit };
}

test('package tree comparison includes additions, deletions and renames in either direction', t => {
  const repo = packageRepository(t);
  const contract = 'src/Niobium.Invoicing.Contracts/Invoice.cs';
  repo.write(contract); assert.equal(contractsChanged(repo.commit(), repo.cwd), true);
  repo.git('mv', contract, 'Invoice.cs'); assert.equal(contractsChanged(repo.commit(), repo.cwd), true);
  repo.git('mv', 'Invoice.cs', contract); assert.equal(contractsChanged(repo.commit(), repo.cwd), true);
  repo.git('rm', contract); assert.equal(contractsChanged(repo.commit(), repo.cwd), true);
});

test('unrelated tree changes do not publish Contracts', t => {
  const repo = packageRepository(t);
  repo.write('docs/product.md'); repo.write('src/Niobium.Invoicing.Contracts.Tests/InvoiceTests.cs');
  assert.equal(contractsChanged(repo.commit(), repo.cwd), false);
});

test('Contracts detection is complete beyond the 3000-file REST cap', t => {
  const repo = packageRepository(t);
  for (let i = 0; i < 3001; i++) repo.write(`docs/change-${i}.md`);
  repo.write('src/Niobium.Invoicing.Contracts/Invoice.cs');
  assert.equal(contractsChanged(repo.commit(), repo.cwd), true);
});

test('missing merge history and invalid revisions fail instead of skipping publication', t => {
  const repo = packageRepository(t);
  assert.throws(() => contractsChanged(repo.git('rev-parse', 'HEAD'), repo.cwd), /Cannot compare/);
  assert.throws(() => contractsChanged('b'.repeat(40), repo.cwd), /Cannot compare/);
  for (const value of [undefined, 'main', '--quiet']) assert.throws(() => contractsChanged(value, repo.cwd), /immutable merged commit/);
});

test('only a successful exact-repository feature run of the expected workflow qualifies', () => {
  assert.equal(eligibleRun(run, 'head', 'owner/repo'), true);
  for (const patch of [{ head_sha: 'old' }, { event: 'pull_request' }, { head_branch: 'main' }, { conclusion: 'skipped' },
    { head_repository: { full_name: 'fork/repo' } }, { path: '.github/workflows/forged.yml' }]) {
    assert.equal(eligibleRun({ ...run, ...patch }, 'head', 'owner/repo'), false);
  }
});

test('only the designated distinct reviewer on the exact head qualifies; changes requested remain blocking', () => {
  const {pr,reviews:[approval]} = fixture().state;
  const other={login:'other',id:9876,type:'User'};
  const check=(items, head='head', author=pr.user)=>approvedHead(items,head,author);
  assert.equal(check([approval]), true);
  assert.equal(check([{ ...approval, user: other }]), false);
  assert.equal(check([{ ...approval, user: {...approval.user,id:other.id} }]), false);
  assert.equal(check([{ ...approval, user: {...approval.user,type:'Bot'} }]), false);
  assert.equal(check([approval],'head',approval.user), false);
  assert.equal(check([approval], 'new-head'), false);
  assert.equal(check([approval, {...approval, id: 2, state:'DISMISSED'}]), false);
  assert.equal(check([approval, {...approval, id: 2, state:'CHANGES_REQUESTED',user:other}]), false);
  assert.equal(check([approval, {...approval, id: 2, state:'COMMENTED'}]), true);
});

test('green job names cannot authenticate a modified workflow or pipeline helper', async () => {
  for (const path of PIPELINE_FILES) {
    const input = fixture(); input.state.tamperedPath = path;
    await assert.rejects(readiness(input), /Untrusted pipeline definition/);
    assert.equal(input.state.statuses.at(-1).state, 'failure');
    assert.equal(input.state.created.length, 0);
  }
});

test('a modified storage recovery reporter makes deployment ineligible', async () => {
  const input = fixture();
  input.state.tamperedPath = 'scripts/report-storage-recovery.py';
  await assert.rejects(readiness(input), /Untrusted pipeline definition: scripts\/report-storage-recovery\.py/);
  assert.deepEqual(input.state.statuses.map(status => status.state), ['failure']);
});

test('a missing trusted file fails closed without bootstrapping from feature code', async () => {
  const input = fixture(); input.state.missingTrustedPath = PIPELINE_FILES[0];
  await assert.rejects(readiness(input), /Missing trusted file/);
  assert.deepEqual(input.state.statuses.map(status => status.state), ['failure']);
  assert.equal(input.state.created.length, 0);
});

test('pipeline proof pins both API reads to exact immutable commits', async () => {
  const input = fixture(); await readiness(input);
  assert.equal(input.state.contentReads.length, PIPELINE_FILES.length * 2);
  assert.ok(input.state.contentReads.every(read => ['head', trustedSha].includes(read.ref)));
});

test('feature contexts cannot invoke privileged repository writes', async () => {
  for (const mutate of [x => { x.context.eventName = 'push'; }, x => { x.context.ref = 'refs/heads/feature/test'; },
    x => { x.workflowRef = 'owner/repo/.github/workflows/pr-readiness.yml@refs/heads/feature/test'; },
    x => { x.context.sha = 'head'; }, x => { x.trustedSha = 'main'; }]) {
    const input = fixture(); mutate(input);
    await assert.rejects(readiness(input), /Repository writes require/);
    assert.equal(input.state.statuses.length, 0); assert.equal(input.state.created.length, 0);
  }
});

test('skipped deployed tests and failed required jobs cannot qualify', async () => {
  const skipped = fixture(); skipped.state.jobs[1].steps[0].conclusion = 'skipped';
  await assert.rejects(testedRun(skipped.github, 'owner', 'repo', 'head', trustedSha));
  for (const job of [0, 1, 2]) for (const conclusion of ['failure', 'cancelled', 'skipped', null]) {
    const input = fixture(); input.state.jobs[job].conclusion = conclusion;
    await assert.rejects(testedRun(input.github, 'owner', 'repo', 'head', trustedSha));
  }
});

test('green candidate tests cannot substitute for the trusted main harness', async () => {
  for (const mutate of [s => { s.jobs.pop(); }, s => { s.jobs[2].steps = []; },
    s => { s.jobs[2].steps[0].conclusion = 'skipped'; },
    s => { s.jobs[2].steps[0].name = 'Run trusted deployed integration tests at feature'; },
    s => { s.jobs[2].steps[0].name = `Run trusted deployed integration tests at ${'b'.repeat(40)}`; }]) {
    const input = fixture(); mutate(input.state);
    await assert.rejects(readiness(input), /no successful authenticated/);
    assert.deepEqual(input.state.statuses.map(status => status.state), ['failure']);
    assert.equal(input.state.created.length, 0);
  }
});

test('incomplete exact step metadata is re-read until both tests are verified', async () => {
  const input = fixture();
  const missing = structuredClone(input.state.jobs);
  missing[1].steps = [{ name: 'Azure login', status: 'completed', conclusion: 'success' }];
  const stale = structuredClone(input.state.jobs);
  Object.assign(stale[2].steps[0], { status: 'in_progress', conclusion: null });
  input.state.jobSnapshots.push(missing, stale);

  await readiness(input);

  assert.deepEqual(input.state.evidenceWaits, [15_000, 30_000]);
  assert.deepEqual(input.state.jobReads.map(({ run_id, attempt_number }) => [run_id, attempt_number]),
    [[42, 1], [42, 1], [42, 1]]);
  assert.deepEqual(input.state.statuses.map(status => status.state), ['success']);
});

test('persistent incomplete step metadata fails after the bounded recheck', async () => {
  const input = fixture();
  input.state.jobs[2].steps = [];

  await assert.rejects(readiness(input), /no successful authenticated/);

  assert.equal(input.state.jobReads.length, 7);
  assert.equal(input.state.evidenceWaits.reduce((total, delay) => total + delay, 0), 645_000);
  assert.deepEqual(input.state.statuses.map(status => status.state), ['failure']);
});

test('a superseded run attempt leaves readiness for the newer attempt', async () => {
  const input = fixture();
  input.state.runSnapshots.push(run, { ...run, run_attempt: 2 });

  await readiness(input);

  assert.equal(input.state.jobReads[0].attempt_number, 1);
  assert.equal(input.state.statuses.length, 0);
  assert.deepEqual(input.state.notices, ['A newer test run attempt is available.']);
});

test('a delayed notification cannot paint a newer in-progress attempt as failed', async () => {
  const input = fixture();
  input.state.runs[0] = { ...run, run_attempt: 2, status: 'in_progress', conclusion: null };

  await readiness(input);

  assert.deepEqual(input.state.runReads, [42]);
  assert.equal(input.state.jobReads.length, 0);
  assert.equal(input.state.statuses.length, 0);
});

test('a job evidence request failure cannot publish after its attempt was superseded', async () => {
  const input = fixture();
  input.state.jobReadError = new Error('Job read unavailable');
  input.state.runSnapshots.push(run, { ...run, run_attempt: 2 });

  await readiness(input);

  assert.deepEqual(input.state.runReads, [42, 42]);
  assert.equal(input.state.statuses.length, 0);
});

test('a failure status requires a fresh read of the same attempt', async () => {
  const confirmed = fixture();
  confirmed.state.jobReadError = new Error('Job read unavailable');
  await assert.rejects(readiness(confirmed), /Job read unavailable/);
  assert.deepEqual(confirmed.state.runReads, [42, 42]);
  assert.deepEqual(confirmed.state.statuses.map(status => status.state), ['failure']);

  const unconfirmed = fixture();
  unconfirmed.state.jobReadError = new Error('Job read unavailable');
  unconfirmed.state.runSnapshots.push(run, new Error('Current attempt unreadable'));
  await assert.rejects(readiness(unconfirmed), /Current attempt unreadable/);
  assert.equal(unconfirmed.state.statuses.length, 0);
});

test('a failed triggering run cannot reuse an older successful run for the same head', async () => {
  const input = fixture(); input.state.runs[0].conclusion = 'failure';
  input.state.runs.push({ ...run, id: 41, updated_at: '2026-10-29T12:00:00Z' });
  await assert.rejects(readiness(input));
  assert.equal(input.state.statuses.at(-1).state, 'failure');
  await assert.rejects(testedRun(input.github, 'owner', 'repo', 'head', trustedSha));
});

test('pre-merge validation accepts an approved, authenticated current head', async () => {
  assert.equal((await mergeEligibility(fixture())).run.id, 42);
});

test('pre-merge validation rejects stale approval, missing proof, and a newer main', async () => {
  for (const mutate of [s => { s.reviews[0].commit_id = 'old'; }, s => { s.runs = []; }, s => { s.comparison.status = 'diverged'; }]) {
    const input = fixture(); mutate(input.state); await assert.rejects(mergeEligibility(input));
  }
});

test('pre-merge validation rejects closed, draft, foreign, and wrong-base PRs', async () => {
  for (const mutate of [s => { s.pr.state = 'closed'; }, s => { s.pr.draft = true; }, s => { s.pr.head.repo.full_name = 'fork/repo'; }, s => { s.pr.base.ref = 'other'; }]) {
    const input = fixture(); mutate(input.state); await assert.rejects(mergeEligibility(input));
  }
});

test('historical read-only workflow completion shape cannot publish or create a PR', async () => {
  const input = fixture(); await readiness(input);
  assert.equal(input.state.created.length, 0);
  assert.equal(input.state.statuses.length, 1);
  assert.equal(input.state.statuses[0].state, 'success');
  assert.equal(input.state.statuses[0].target_url, run.html_url);
  assert.equal(input.state.statuses[0].sha, 'head'); assert.equal(input.state.statuses[0].context, 'Test deployment verified');
});

test('historical read-only verification shape works without PR or branch-management API access', async () => {
  const input = fixture(); delete input.github.rest.pulls;
  await readiness(input);
  assert.equal(input.state.statuses[0].state, 'success');
  assert.equal(input.state.created.length, 0);
});

test('PR-open or ready events cannot publish privileged readiness', async () => {
  const input = fixture();
  input.context.eventName = 'pull_request_target';
  input.context.payload = { pull_request: input.state.pr };
  await assert.rejects(readiness(input), /Repository writes require/);
  assert.equal(input.state.runReads.length, 0);
  assert.equal(input.state.statuses.length, 0);
  assert.equal(input.state.created.length, 0);
});

test('completion with missing exact run cannot overwrite readiness', async () => {
  const input = fixture();
  input.state.runs = [];
  await assert.rejects(readiness(input), /deployment run could not be verified/);
  assert.deepEqual(input.state.runReads, [run.id]);
  assert.equal(input.state.statuses.length, 0);
});

test('untrusted repository and non-feature events cannot mint status', async () => {
  for (const payload of [
    { workflow_run: { ...run, head_repository: { full_name: 'fork/repo' } } },
    { workflow_run: { ...run, event: 'pull_request' } },
    { workflow_run: { ...run, head_branch: 'main' } },
    { pull_request: { head: { repo: { full_name: 'fork/repo' } } } },
  ]) {
    const input = fixture(); input.context.payload = payload; await readiness(input);
    assert.equal(input.state.statuses.length, 0); assert.equal(input.state.created.length, 0);
  }
});

const { authorizePublisher } = require('./test-publisher.cjs');

function publisher() {
  const input = fixture();
  const { state, context, github } = input;
  context.payload = { after: 'head', repository: { full_name: 'owner/repo', fork: false } };
  context.ref = 'refs/heads/feature/test';
  context.eventName = 'push';
  context.sha = 'head';
  context.actor = 'maintainer';
  input.triggeringActor = 'owner';
  state.branches = { main: trustedSha, 'feature/test': 'head' };
  state.roles = { owner: 'admin', maintainer: 'maintain', other: 'write' };
  github.rest.repos.getBranch = async ({ branch }) => ({ data: { commit: { sha: state.branches[branch] } } });
  github.rest.repos.getCollaboratorPermissionLevel = async ({ username }) => ({ data: { role_name: state.roles[username] } });
  return input;
}

test('only current, trusted feature pushes can publish to shared TEST', async () => {
  await authorizePublisher(publisher());
  for (const change of [
    input => input.context.payload.repository.fork = true,
    input => input.context.payload.repository.full_name = 'other/repo',
    input => input.context.payload.deleted = true,
    input => input.context.payload.after = 'older',
    input => input.context.eventName = 'pull_request',
    input => input.context.actor = 'other',
    input => input.triggeringActor = 'other',
    input => input.context.ref = 'refs/tags/feature/test',
    input => input.state.branches.main = 'newer',
    input => input.state.branches['feature/test'] = 'newer',
    input => input.state.comparison.status = 'diverged',
    input => input.state.tamperedPath = 'azure.yaml',
    input => input.state.tamperedPath = 'scripts/deployment_identity.py',
  ]) {
    const input = publisher();
    change(input);
    await assert.rejects(authorizePublisher(input));
    assert.equal(input.state.statuses.length, 0);
  }
});

test('installed publisher files require exact main equality for TEST and readiness', async () => {
  for (const path of ['.github/workflows/azure-deploy.yml', 'scripts/deployment_identity.py']) {
    const publish = publisher();
    await authorizePublisher(publish);
    publish.state.contentReads.length = 0;
    publish.state.tamperedPath = path;
    await assert.rejects(authorizePublisher(publish), /Untrusted pipeline definition/);
    assert.ok(publish.state.contentReads.every(read => !read.path.startsWith('.github/reviewed-pipelines/')));
    assert.equal(publish.state.statuses.length, 0);

    const check = fixture();
    check.state.tamperedPath = path;
    await assert.rejects(readiness(check), /Untrusted pipeline definition/);
    assert.deepEqual(check.state.statuses.map(status => status.state), ['failure']);
    assert.ok(check.state.contentReads.every(read => !read.path.startsWith('.github/reviewed-pipelines/')));
  }
});

test('read both branch revisions before rejecting a superseded main commit', async () => {
  const input = publisher();
  const lookups = [];
  input.state.branches.main = 'newer';
  const getBranch = input.github.rest.repos.getBranch;
  input.github.rest.repos.getBranch = async args => {
    lookups.push(args.branch);
    return getBranch(args);
  };
  await assert.rejects(authorizePublisher(input), /superseded/);
  assert.deepEqual(lookups, ['main', 'feature/test']);
});

const { verifyTestRun } = require('./test-publisher.cjs');

function deployment() {
  const input = publisher();
  input.mode = 'read';
  input.context.runId = 101;
  input.run = { id: 101, head_sha: 'head', event: 'push', head_branch: 'feature/test',
    head_repository: { full_name: 'owner/repo' }, path: '.github/workflows/azure-deploy.yml' };
  input.github.rest.actions.getWorkflowRun = async args => {
    assert.deepEqual(args, { owner: 'owner', repo: 'repo', run_id: input.context.runId });
    return { data: input.run };
  };
  return input;
}

test('TEST runs without deployment reviewer configuration, including maintainer reruns', async () => {
  for (const mode of ['', 'disabled', 'read', 'read-draft']) {
    const input = deployment();
    input.mode = mode;
    input.triggeringActor = input.context.actor;
    input.github.rest.repos.getEnvironment = async () => assert.fail('Environment rules belong to GitHub');
    input.github.request = async () => assert.fail('No deployment approval lookup');
    await verifyTestRun(input);
  }
});

test('publishing rechecks the exact run and publisher even after preparation succeeded', async () => {
  for (const change of [
    i => i.mode = 'yes',
    i => i.run.id = 77,
    i => i.run.head_sha = 'prior',
    i => i.run.head_branch = 'feature/other',
    i => i.run.event = 'pull_request',
    i => i.run.head_repository.full_name = 'copy/repo',
    i => i.run.path = '.github/workflows/other.yml',
    i => i.state.branches.main = 'changed',
    i => i.triggeringActor = 'other',
  ]) {
    const input = deployment();
    await verifyTestRun(input);
    change(input);
    await assert.rejects(verifyTestRun(input));
  }
});

test('exact source-only reviewed promotion deferral is pending, never success', async () => {
  const input=fixture();
  input.state.jobs=[
    {name:'Build and local tests',conclusion:'success'},
    {name:'Defer non-ready TEST promotion',conclusion:'success'},
    ...['Prepare TEST OAuth on reviewed main','Publish the approved TEST revision','Deploy test and run integration',
       'Verify trusted deployed integration'].map(name=>({name,conclusion:'skipped'}))];
  await readiness(input);
  assert.deepEqual(input.state.statuses.map(s=>s.state),['pending']);
  await assert.rejects(testedRun(input.github,'owner','repo','head',trustedSha),/promotion is deferred/);
  const superseded=fixture();superseded.state.jobs=input.state.jobs;
  superseded.state.runSnapshots.push(run,{...run,run_attempt:2});
  await readiness(superseded);
  assert.deepEqual(superseded.state.statuses,[]);
  const wrong=fixture();wrong.state.jobs=input.state.jobs.map(j=>j.name==='Deploy test and run integration'?{...j,conclusion:'failure'}:j);
  await assert.rejects(readiness(wrong));
  assert.deepEqual(wrong.state.statuses.map(s=>s.state),['failure']);
});

// Also run the exact release-controller activation contract under the existing
// active Azure Deployment local test entry point during preparation.
require('./reviewed-pipeline-activation.test.cjs');

 test('pre-merge cannot combine a terminal receipt with a new TEST attempt',async()=>{
  const input=fixture(); input.terminal=async()=>{input.state.runs[0].run_attempt=2;return {baseline:trustedSha,run:42,attempt:1};};
  await assert.rejects(mergeEligibility(input),/TEST attempt was superseded/);
 });
