// Select only a trusted, completed deployment signal or an explicit main dispatch.
// Never download artifacts or execute a triggering feature branch's code.
const SHA = /^[a-f0-9]{40}$/;
const names = {
  test: ["Deploy test and run integration", "Verify trusted deployed integration"],
  prod: ["Deploy production and run read-only integration"],
};
const trustedPath = ".github/workflows/azure-deploy.yml";
const statusContext = "Test deployment verified";

async function selectReadiness({github, context, pause = ms => new Promise(resolve => setTimeout(resolve, ms))}) {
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
  const tier = run.event === "push" ? "test" : run.event === "pull_request" ? "prod" : null;
  if (!tier) return null;
  const jobs = await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt, {...repo, run_id:run.id, attempt_number:run.run_attempt, per_page:100});
  if (names[tier].some(name => jobs.filter(job => job.name === name && job.conclusion === "success").length !== 1))
    return null; // successful no-op or unrelated workflow is not deployment evidence
  if (tier === "test") {
    const target = "https://github.com/" + full + "/actions/runs/" + run.id;
    // The independent protected status controller may complete just after the
    // deployment's completion event. Only an exact success receipt admits.
    for (let attempt = 0; attempt !== 6; ++attempt) {
      const {data} = await github.rest.repos.getCombinedStatusForRef({...repo, ref:run.head_sha});
      if (data.statuses.some(s => s.context === statusContext && s.state === "success" && s.target_url === target))
        return {tier, commit:run.head_sha};
      if (attempt !== 5) await pause(10000);
    }
    throw new Error("No exact protected TEST deployment receipt; use the manual check when ready.");
  }
  // The PR-closed workflow's head SHA is the branch tip, not the squash merge
  // deployed to PROD. Identify the exact merged PR; the health proof uses its
  // verified merge_commit_sha, never the feature head or guessed current main.
  const pulls = await github.paginate(github.rest.repos.listPullRequestsAssociatedWithCommit,
      {...repo, commit_sha:run.head_sha, per_page:100});
  const merged = [];
  for (const pull of pulls.filter(p => p.head?.sha === run.head_sha && p.base?.ref === "main" &&
                                    p.base?.repo?.full_name === full && p.head?.repo?.full_name === full)) {
    const {data} = await github.rest.pulls.get({...repo, pull_number:pull.number});
    if (data.merged && data.head.sha === run.head_sha && data.base.ref === "main" &&
        SHA.test(data.merge_commit_sha)) merged.push(data.merge_commit_sha);
  }
  if (merged.length !== 1) throw new Error("Cannot identify the exact merged PROD revision.");
  const {data: ancestry} = await github.rest.repos.compareCommits({...repo, base:merged[0], head:context.sha});
  if (!["identical","ahead"].includes(ancestry.status))
    throw new Error("Production deployment is not on reviewed main.");
  return {tier, commit:merged[0]};
}
module.exports = {selectReadiness};
