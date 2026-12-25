async function selectRecovery({github, context, readHealth, testedRun = require('./delivery-policy.cjs').testedRun}) {
  const repo = context.repo;
  const repository = `${repo.owner}/${repo.repo}`;
  if (repository !== 'niobium-nz/Niobium.Invoicing' || context.ref !== 'refs/heads/main' || !['push','workflow_dispatch'].includes(context.eventName))
    throw new Error('An authorized current-main recovery event is required.');
  const shaFormat = /^[0-9a-f]{40}$/;
  const idFormat = /^[1-9][0-9]{0,15}$/;
  const harness = context.sha;
  const {data: main} = await github.rest.repos.getBranch({...repo,branch:'main'});
  if (!shaFormat.test(harness) || main.commit.sha !== harness)
    throw new Error('The current reviewed main harness is required.');
  // Query only the existing canonical TEST health endpoint via the reviewed
  // bounded no-redirect public-response helper. Never infer from branch age.
  const health = await readHealth();
  if (!shaFormat.test(health)) throw new Error('The exact running TEST revision is not available.');
  
  let runId;
  let commit;
  let trustedMain;
  if (context.eventName === 'workflow_dispatch') {
    runId = context.payload.inputs?.deployment_run || '';
    commit = health;
    if (runId) {
      if (!idFormat.test(runId) || !Number.isSafeInteger(Number(runId)))
        throw new Error('Enter a valid Azure Deployment run ID or leave it blank.');
      const { data: run } = await github.rest.actions.getWorkflowRun({ ...repo, run_id: Number(runId) });
      if (run.head_sha !== health)
        throw new Error('The override does not identify the running TEST release.');
    }
  } else {
    const { data: pulls } = await github.rest.repos.listPullRequestsAssociatedWithCommit({ ...repo, commit_sha: harness });
    const merged = pulls.find(pr => pr.merge_commit_sha === harness && pr.merged_at &&
      pr.base.ref === 'main' && pr.head.repo?.full_name === repository);
    if (!merged) throw new Error('The rehearsal workflow must be installed through a reviewed merge.');
    commit = merged.head.sha;
    const { data: merge } = await github.rest.repos.getCommit({ ...repo, ref: harness });
    if (merge.parents.length !== 1) throw new Error('The reviewed deployment needs a squash merge.');
    trustedMain = merge.parents[0].sha;
  }
  if (!shaFormat.test(commit) || commit !== health) throw new Error('The exact eligible running TEST deployment is required.');
  
  const result = await github.rest.repos.getCombinedStatusForRef({ ...repo, ref: commit });
  const verification = result.data.statuses.find(status => status.context === 'Test deployment verified' && status.state === 'success');
  const prefix = `https://github.com/${repository}/actions/runs/`;
  const certified = verification?.target_url?.startsWith(prefix) ? verification.target_url.slice(prefix.length) : '';
  if (!idFormat.test(certified) || !Number.isSafeInteger(Number(certified)) || (runId && certified !== runId))
    throw new Error('The selected deployment needs the protected TEST verification result.');
  
  if (context.eventName === 'workflow_dispatch') {
    const jobs = await github.paginate(github.rest.actions.listJobsForWorkflowRun, {
      ...repo, run_id: Number(certified), filter: 'latest', per_page: 100,
    });
    const trusted = jobs.find(job => job.name === 'Verify trusted deployed integration' && job.conclusion === 'success');
    const verifiedSteps = trusted?.steps?.flatMap(step => {
      const match = /^Run trusted deployed integration tests at ([0-9a-f]{40})$/.exec(step.name);
      return match && step.conclusion === 'success' ? [match[1]] : [];
    });
    if (verifiedSteps?.length !== 1) throw new Error('The deployment needs one exact reviewed TEST harness.');
    trustedMain = verifiedSteps[0];
    const comparison = await github.rest.repos.compareCommits({ ...repo, base: trustedMain, head: harness });
    if (!['ahead', 'identical'].includes(comparison.data.status))
      throw new Error('The tested harness must be a reviewed main revision.');
  }
  await testedRun(github, repo.owner, repo.repo, commit, trustedMain, Number(certified));
  return {commit, harness, runId:Number(certified)};
}

async function previousRecovery({github,context}) {
  const repo=context.repo, full=repo.owner+"/"+repo.repo;
  if(full!=="niobium-nz/Niobium.Invoicing" || context.ref!=="refs/heads/main" ||
     !Number.isSafeInteger(context.runId)) throw new Error("Use reviewed main for recovery report history.");
  // Bounded scan only; the current run is not yet a completed recovery.
  const {data}=await github.rest.actions.listWorkflowRuns({...repo,
    workflow_id:"invoice-recovery-rehearsal.yml",branch:"main",status:"success",per_page:10});
  const runs=data.workflow_runs.filter(run=>run.id!==context.runId && run.status==="completed" &&
      run.conclusion==="success" && run.path===".github/workflows/invoice-recovery-rehearsal.yml" &&
      run.head_repository?.full_name===full && run.head_branch==="main" &&
      ["push","workflow_dispatch"].includes(run.event) && Number.isSafeInteger(run.id) &&
      Number.isSafeInteger(run.run_attempt) && /^[0-9a-f]{40}$/.test(run.head_sha))
    .sort((a,b)=>Date.parse(b.run_started_at??b.created_at)-Date.parse(a.run_started_at??a.created_at));
  for (const run of runs) {
    const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
      {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
    const passed=name=>jobs.filter(job=>job.name===name && job.conclusion==="success").length===1;
    if (!passed("Capture the owned TEST invoice") || !passed("Restore and verify the aged TEST copy") ||
        !(passed("Reconcile and remove only the proven owned rehearsal fixture") || passed("Remove the published rehearsal fixture"))) continue;
    // Do not silently select an older report when the newest accepted proof expired.
    const artifacts=await github.paginate(github.rest.actions.listWorkflowRunArtifacts,{...repo,run_id:run.id,per_page:100});
    const pattern=new RegExp("^test-aged-invoice-recovery-([a-f0-9]{40})-"+run.run_attempt+"$");
    const matches=artifacts.filter(item=>pattern.test(item.name));
    if(matches.length!==1 || matches[0].expired || !Number.isSafeInteger(matches[0].id) ||
       !Number.isSafeInteger(matches[0].size_in_bytes) || matches[0].size_in_bytes<=0 ||
       matches[0].size_in_bytes>16384 || !/^sha256:[0-9a-f]{64}$/.test(matches[0].digest??"")) return null;
    return {runId:run.id,artifactId:matches[0].id,commit:pattern.exec(matches[0].name)[1]};
  }
  return null;
}
module.exports={selectRecovery,previousRecovery};

