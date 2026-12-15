const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { createHash } = require('node:crypto');
const { execFileSync } = require('node:child_process');
const { approvedHead, eligibleRun, testedRun, mergeEligibility, readiness, PIPELINE_FILES,
  REVIEWED_WORKFLOW_PATH, REVIEWED_WORKFLOW_SHA, REVIEWED_PIPELINE_BASE } = require('./delivery-policy.cjs');
const { contractsChanged } = require('./package-policy.cjs');
const trustedSha = 'a'.repeat(40);
const run = { id: 42, run_attempt: 1, head_sha: 'head', event: 'push', head_branch: 'feature/test', conclusion: 'success',
  head_repository: { full_name: 'owner/repo' }, path: '.github/workflows/azure-deploy.yml',
  updated_at: '2026-10-30T12:00:00Z', html_url: 'https://github.com/owner/repo/actions/runs/42' };

function fixture() {
  const state = {
    pr: { number: 7, state: 'open', draft: false, base: { ref: 'main' }, head: { sha: 'head', ref: 'feature/test', repo: { full_name: 'owner/repo' } }, user: { login: 'author' } },
    reviews: [{ id: 1, state: 'APPROVED', commit_id: 'head', user: { login: 'author' } }],
    runs: [{ ...run }],
    jobs: [{ name: 'Build and local tests', conclusion: 'success' },
      { name: 'Deploy test and run integration', conclusion: 'success',
        steps: [{ name: 'Run deployed integration tests', status: 'completed', conclusion: 'success' }] },
      { name: 'Verify trusted deployed integration', conclusion: 'success',
        steps: [{ name: `Run trusted deployed integration tests at ${trustedSha}`, status: 'completed', conclusion: 'success' }] }],
    jobSnapshots: [], jobReads: [], jobReadError: null, evidenceWaits: [], runReads: [], runSnapshots: [],
    comparison: { status: 'ahead' },
    created: [], statuses: [], notices: [], contentReads: [], tamperedPath: null, missingTrustedPath: null,
    mainPipeline: { ...REVIEWED_PIPELINE_BASE }, featureWorkflow: null, stagedWorkflow: null, stageError: null,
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
          if (args.path === REVIEWED_WORKFLOW_PATH) {
            assert.equal(args.ref, trustedSha);
            if (state.stageError) throw state.stageError;
            if (state.stagedWorkflow === null) throw new Error('Missing staged workflow');
            return { data: state.stagedWorkflow };
          }
          let sha = state.mainPipeline[args.path];
          if (args.ref === 'head' && args.path === PIPELINE_FILES[0] && state.featureWorkflow) sha = state.featureWorkflow;
          if (args.ref === 'head' && args.path === state.tamperedPath) sha = 'no-op-pipeline';
          return { data: { type: 'file', sha } };
        },
        compareCommits: async () => ({ data: state.comparison }), createCommitStatus: async status => state.statuses.push(status),
      },
    },
  };
  return { state, github, pullNumber: 7, trustedSha, pause: async delay => state.evidenceWaits.push(delay),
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

test('one permitted approval suffices, with no restriction on the PR author', () => {
  const approval = fixture().state.reviews[0];
  assert.equal(approvedHead([approval], 'head'), true);
  assert.equal(approvedHead([{ ...approval, user: { login: 'other' } }], 'head'), true);
  assert.equal(approvedHead([approval], 'new-head'), false);
  assert.equal(approvedHead([approval, { ...approval, id: 2, state: 'DISMISSED' }], 'head'), false);
  assert.equal(approvedHead([approval, { ...approval, id: 2, state: 'CHANGES_REQUESTED', user: { login: 'other' } }], 'head'), false);
  assert.equal(approvedHead([approval, { ...approval, id: 2, state: 'COMMENTED' }], 'head'), true);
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
  await assert.rejects(readiness(input), /Untrusted pipeline definition/);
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

function stagedActivation() {
  const input = fixture();
  input.state.featureWorkflow = REVIEWED_WORKFLOW_SHA;
  input.state.stagedWorkflow = { type: 'file', sha: REVIEWED_WORKFLOW_SHA };
  return input;
}

test('the exact staged workflow is read only from the immutable main revision', async () => {
  const input = stagedActivation();
  await readiness(input);
  assert.equal(input.state.statuses.at(-1).state, 'success');
  assert.deepEqual(input.state.contentReads.filter(read => read.path === REVIEWED_WORKFLOW_PATH),
    [{ owner: 'owner', repo: 'repo', path: REVIEWED_WORKFLOW_PATH, ref: trustedSha }]);
});

test('the staged workflow cannot activate with a modified storage recovery reporter', async () => {
  const input = stagedActivation();
  input.state.tamperedPath = 'scripts/report-storage-recovery.py';
  await assert.rejects(readiness(input), /Untrusted pipeline definition/);
  assert.deepEqual(input.state.statuses.map(status => status.state), ['failure']);
});

test('any change to the reviewed predecessor or feature pipeline expires the staged proof', async () => {
  for (const pipeline of PIPELINE_FILES) {
    const predecessor = stagedActivation();
    predecessor.state.mainPipeline[pipeline] = 'different-base-blob';
    await assert.rejects(readiness(predecessor), /Untrusted pipeline definition/);
    assert.equal(predecessor.state.statuses.at(-1).state, 'failure');

    const feature = stagedActivation();
    feature.state.tamperedPath = pipeline;
    await assert.rejects(readiness(feature), /Untrusted pipeline definition/);
    assert.equal(feature.state.statuses.at(-1).state, 'failure');
  }
});

test('missing or mismatched staged main evidence fails closed', async () => {
  for (const staged of [null, { type: 'file', sha: 'wrong' }, { type: 'symlink', sha: REVIEWED_WORKFLOW_SHA }]) {
    const input = stagedActivation();
    input.state.stagedWorkflow = staged;
    await assert.rejects(readiness(input), /Missing staged workflow|Untrusted pipeline definition/);
    assert.deepEqual(input.state.statuses.map(status => status.state), ['failure']);
  }
  const dependencyFailure = stagedActivation();
  dependencyFailure.state.stageError = new Error('GitHub contents unavailable');
  await assert.rejects(readiness(dependencyFailure), /GitHub contents unavailable/);
  assert.equal(dependencyFailure.state.statuses.at(-1).state, 'failure');
});

test('a staged workflow still needs successful candidate and immutable-main verification', async () => {
  for (const job of [0, 1, 2]) {
    const input = stagedActivation();
    input.state.jobs[job].conclusion = 'skipped';
    await assert.rejects(readiness(input), /no successful authenticated/);
    assert.equal(input.state.statuses.at(-1).state, 'failure');
  }
  const staleHarness = stagedActivation();
  staleHarness.state.jobs[2].steps[0].name = 'Run trusted deployed integration tests at feature';
  await assert.rejects(readiness(staleHarness), /no successful authenticated/);
  assert.equal(staleHarness.state.statuses.at(-1).state, 'failure');
});

test('ordinary exact-main authentication takes over once the reviewed workflow is installed', async () => {
  const input = fixture();
  input.state.mainPipeline[PIPELINE_FILES[0]] = REVIEWED_WORKFLOW_SHA;
  await readiness(input);
  assert.equal(input.state.statuses.at(-1).state, 'success');
  assert.equal(input.state.contentReads.length, PIPELINE_FILES.length * 2);
});

test('the reviewed data file matches the pinned Git blob and the predecessor pins every protected path', () => {
  const staged = fs.readFileSync(path.resolve(__dirname, '..', REVIEWED_WORKFLOW_PATH));
  const sha = createHash('sha1').update(`blob ${staged.length}\0`).update(staged).digest('hex');
  assert.equal(sha, REVIEWED_WORKFLOW_SHA);
  assert.deepEqual(Object.keys(REVIEWED_PIPELINE_BASE).sort(), [...PIPELINE_FILES].sort());
  for (const predecessor of Object.values(REVIEWED_PIPELINE_BASE)) assert.match(predecessor, /^[0-9a-f]{40}$/);
  assert.ok(!REVIEWED_WORKFLOW_PATH.startsWith('.github/workflows/'));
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

test('successful workflow completion publishes verification without creating a PR', async () => {
  const input = fixture(); await readiness(input);
  assert.equal(input.state.created.length, 0);
  assert.equal(input.state.statuses.length, 1);
  assert.equal(input.state.statuses[0].state, 'success');
  assert.equal(input.state.statuses[0].target_url, run.html_url);
  assert.equal(input.state.statuses[0].sha, 'head'); assert.equal(input.state.statuses[0].context, 'Test deployment verified');
});

test('workflow verification works with no pull-request or branch-management API access', async () => {
  const input = fixture(); delete input.github.rest.pulls;
  await readiness(input);
  assert.equal(input.state.statuses[0].state, 'success');
  assert.equal(input.state.created.length, 0);
});

test('PR events update readiness without opening another PR', async () => {
  const input = fixture(); input.context.eventName = 'pull_request_target';
  input.context.payload = { pull_request: input.state.pr }; await readiness(input);
  assert.equal(input.state.statuses[0].state, 'success'); assert.equal(input.state.created.length, 0);
});

test('a PR refresh with an empty run list cannot overwrite readiness', async () => {
  const input = fixture();
  input.context.eventName = 'pull_request_target';
  input.context.payload = { pull_request: input.state.pr };
  input.state.runs = [];

  await assert.rejects(readiness(input), /no successful authenticated/);

  assert.equal(input.state.runReads.length, 0);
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
  const existing = github.rest.repos.getContent;
  github.rest.repos.getContent = async args => args.path === 'scripts/deployment_identity.py'
    ? { data: { type: 'file', sha: args.ref === 'head' && state.changeSettings ? 'different' : 'reviewed' } }
    : existing(args);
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
    input => input.state.changeSettings = true,
  ]) {
    const input = publisher();
    change(input);
    await assert.rejects(authorizePublisher(input));
    assert.equal(input.state.statuses.length, 0);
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

const { requireDeploymentReview } = require('./test-publisher.cjs');

function reviewedDeployment() {
  const input = publisher();
  input.mode = 'read';
  input.context.runId = 101;
  input.env = { name: 'test', id: 71, protection_rules: [{ type: 'required_reviewers', prevent_self_review: true }] };
  input.run = { id: 101, head_sha: 'head', event: 'push', head_branch: 'feature/test',
    head_repository: { full_name: 'owner/repo' }, path: '.github/workflows/azure-deploy.yml' };
  input.decisions = [{ user: { login: 'reviewer' }, state: 'approved', environments: [{ name: 'test', id: 71 }] }];
  input.github.rest.repos.getEnvironment = async args => {
    assert.equal(args.environment_name, 'test');
    return { data: input.env };
  };
  input.github.rest.actions.getWorkflowRun = async args => {
    assert.equal(args.run_id, input.context.runId);
    return { data: input.run };
  };
  input.github.request = async (route, args) => {
    assert.equal(route, 'GET /repos/{owner}/{repo}/actions/runs/{run_id}/approvals');
    assert.equal(args.run_id, input.context.runId);
    return { data: input.decisions };
  };
  return input;
}

test('TEST deployment requires GitHub review regardless of the selected OAuth policy', async () => {
  for (const mode of ['', 'disabled', 'read', 'read-draft']) {
    await requireDeploymentReview({ ...reviewedDeployment(), mode });
    for (const change of [
      i => i.env.protection_rules = [],
      i => i.env.protection_rules[0].prevent_self_review = false,
      i => i.decisions = [],
      i => i.decisions[0].state = 'rejected',
      i => i.decisions[0].user.login = 'OWNER',
      i => i.decisions[0].user.login = 'maintainer',
    ]) {
      const input = reviewedDeployment();
      input.mode = mode;
      change(input);
      await assert.rejects(requireDeploymentReview(input));
    }
  }
});

test('publishing rechecks the exact run and environment even after preparation succeeded', async () => {
  for (const change of [
    i => i.mode = 'yes',
    i => i.env.protection_rules = [],
    i => i.env.name = 'prod',
    i => i.run.id = 77,
    i => i.run.head_sha = 'prior',
    i => i.run.head_branch = 'feature/other',
    i => i.run.event = 'pull_request',
    i => i.run.head_repository.full_name = 'copy/repo',
    i => i.run.path = '.github/workflows/other.yml',
    i => i.decisions = [],
    i => i.decisions[0].state = 'rejected',
    i => i.decisions[0].environments[0].id = 9,
    i => i.decisions[0].user.login = 'OWNER',
    i => i.decisions[0].user.login = 'maintainer',
    i => i.state.branches.main = 'changed',
  ]) {
    const input = reviewedDeployment();
    await requireDeploymentReview(input);
    change(input);
    await assert.rejects(requireDeploymentReview(input));
  }
});
