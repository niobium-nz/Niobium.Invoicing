// Select only a trusted, completed deployment signal or an explicit main dispatch.
// Never download artifacts or execute a triggering feature branch's code.
const SHA = /^[a-f0-9]{40}$/;
const names = {
  test: ["Deploy test and run integration", "Verify trusted deployed integration"],
  prod: ["Deploy production and run read-only integration"],
};
const trustedPath = ".github/workflows/azure-deploy.yml";
const statusContext = "Test deployment verified";

async function selectReadiness({github, context, testedRun = require('./delivery-policy.cjs').testedRun, pause = ms => new Promise(resolve => setTimeout(resolve, ms))}) {
  const repo = context.repo;
  const full = repo.owner + "/" + repo.repo;
  if (full !== "niobium-nz/Niobium.Invoicing")
    throw new Error("Wrong readiness repository.");
  const {data: main} = await github.rest.repos.getBranch({...repo, branch: "main"});
  if (context.ref !== "refs/heads/main" || main.commit.sha !== context.sha || !SHA.test(context.sha))
    throw new Error("Run this check on the current main revision.");
  if (context.eventName === "workflow_dispatch") {
    const tier = context.payload.inputs?.environment;
    if (tier !== "test" && tier !== "prod") throw new Error("Select TEST or PROD.");
    return {tier, commit: ""};
  }
  if (context.eventName !== "workflow_run") throw new Error("Unexpected readiness event.");
  const run = context.payload.workflow_run;
  if (!run || run.conclusion !== "success" || run.path !== trustedPath ||
      run.head_repository?.full_name !== full || !SHA.test(run.head_sha) ||
      !Number.isSafeInteger(run.id) || run.id <= 0 || !Number.isSafeInteger(run.run_attempt) || run.run_attempt <= 0)
    return null;
  const jobs = await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt, {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
  if (run.event === "workflow_dispatch") {
    // Current-reviewed-main manual redeploy (#134) has its own immutable
    // source verification and tier-specific acceptance job.
    if (run.head_branch !== "main") return null;
    const source = jobs.filter(job => job.name === "Validate reviewed current-main redeployment source" && job.conclusion === "success");
    const manual = {
      test: ["Redeploy reviewed TEST and verify before optional OAuth invalidation", "Run verified current-main TEST integration"],
      prod: ["Redeploy reviewed PROD and verify before optional OAuth invalidation", "Run production read-only integration tests"],
    };
    const completed = Object.entries(manual).filter(([, [job, step]]) =>
      jobs.filter(candidate => candidate.name === job && candidate.conclusion === "success" &&
        candidate.steps?.filter(s => s.name === step && s.status === "completed" && s.conclusion === "success").length === 1).length === 1);
    if (source.length !== 1 || completed.length !== 1) return null;
    const {data:current} = await github.rest.actions.getWorkflowRun({...repo,run_id:run.id});
    if (current.id !== run.id || current.run_attempt !== run.run_attempt || current.head_sha !== run.head_sha ||
        current.path !== trustedPath || current.event !== "workflow_dispatch" || current.conclusion !== "success" ||
        current.head_repository?.full_name !== full) throw new Error("Manual deployment attempt changed.");
    const {data:ancestry} = await github.rest.repos.compareCommits({...repo,base:run.head_sha,head:context.sha});
    if (!["identical","ahead"].includes(ancestry.status)) throw new Error("Manual deployment was not on reviewed main.");
    return {tier:completed[0][0],commit:run.head_sha};
  }
  const tier = run.event === "push" ? "test" : run.event === "pull_request" ? "prod" : null;
  if (!tier) return null;
  if (names[tier].some(name => jobs.filter(job => job.name === name && job.conclusion === "success").length !== 1))
    return null; // successful no-op or unrelated workflow is not deployment evidence
  if (tier === "test") {
    const target = "https://github.com/" + full + "/actions/runs/" + run.id;
    // The independent protected status controller may complete just after the
    // deployment's completion event. Only an exact success receipt admits.
    const trusted = jobs.filter(job => job.name === "Verify trusted deployed integration" && job.conclusion === "success");
    const steps = trusted[0]?.steps?.flatMap(step => {
      const match = /^Run trusted deployed integration tests at ([0-9a-f]{40})$/.exec(step.name);
      return match && step.status === "completed" && step.conclusion === "success" ? [match[1]] : [];
    });
    if (steps?.length !== 1) throw new Error("Missing exact trusted TEST harness.");
    const {data: ancestry} = await github.rest.repos.compareCommits({...repo, base:steps[0], head:context.sha});
    if (!["identical","ahead"].includes(ancestry.status))
      throw new Error("TEST harness is not a reviewed main revision.");
    for (let attempt = 0; attempt !== 6; ++attempt) {
      const {data} = await github.rest.repos.getCombinedStatusForRef({...repo, ref:run.head_sha});
      if (data.statuses.some(s => s.context === statusContext && s.state === "success" && s.target_url === target)) {
        // Use the existing exact-pipeline verifier, not the status's writable label
        // as authentication. It checks the current eligible workflow attempt and
        // every required independently pinned test/publisher job.
        const verified = await testedRun(github,repo.owner,repo.repo,run.head_sha,steps[0],run.id);
        if (verified.run_attempt !== run.run_attempt)
          throw new Error("TEST attempt was superseded.");
        return {tier, commit:run.head_sha};
      }
      if (attempt !== 5) await pause(10000);
    }
    throw new Error("No exact protected TEST deployment receipt; use the manual check when ready.");
  }
  // The PR-closed workflow's head SHA is the branch tip, not the squash merge
  // deployed to PROD. Identify the exact merged PR; the health proof uses its
  // verified merge_commit_sha, never the feature head or guessed current main.
  const prodJob = jobs.find(job => job.name === names.prod[0] && job.conclusion === "success");
  const prodSteps = prodJob?.steps?.filter(step => step.name === "Run production read-only integration tests") ?? [];
  if (prodSteps.length !== 1 || prodSteps[0].status !== "completed" || prodSteps[0].conclusion !== "success")
    return null;
  const {data: current} = await github.rest.actions.getWorkflowRun({...repo,run_id:run.id});
  if (current.id !== run.id || current.run_attempt !== run.run_attempt || current.head_sha !== run.head_sha ||
      current.path !== trustedPath || current.event !== "pull_request" || current.conclusion !== "success" ||
      current.head_repository?.full_name !== full)
    throw new Error("Production deployment attempt changed or is not trusted.");
  const pulls = await github.paginate(github.rest.repos.listPullRequestsAssociatedWithCommit,
      {...repo, commit_sha:run.head_sha, per_page:100});
  const numbers = [...new Set([...pulls,...(run.pull_requests ?? [])].map(p=>p.number))];
  const merged = [];
  for (const number of numbers) {
    const {data} = await github.rest.pulls.get({...repo, pull_number:number});
    if (data.merged && (data.head.sha === run.head_sha || data.merge_commit_sha === run.head_sha) &&
        data.base.ref === "main" && data.base.repo?.full_name === full && data.head.repo?.full_name === full &&
        SHA.test(data.merge_commit_sha)) merged.push(data.merge_commit_sha);
  }
  if (merged.length !== 1) throw new Error("Cannot identify the exact merged PROD revision.");
  const {data: ancestry} = await github.rest.repos.compareCommits({...repo, base:merged[0], head:context.sha});
  if (!["identical","ahead"].includes(ancestry.status))
    throw new Error("Production deployment is not on reviewed main.");
  return {tier, commit:merged[0]};
}
module.exports = {selectReadiness};
