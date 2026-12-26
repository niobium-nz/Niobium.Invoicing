async function selectRecovery({github, context, readHealth, testedRun = require('./delivery-policy.cjs').testedRun}) {
  const repo = context.repo;
  const repository = `${repo.owner}/${repo.repo}`;
  if (repository !== 'niobium-nz/Niobium.Invoicing' || context.ref !== 'refs/heads/main' || !['push','workflow_dispatch','schedule'].includes(context.eventName))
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
  if (context.eventName !== 'push') {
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
  
  if (context.eventName !== 'push') {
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
    workflow_id:"invoice-recovery-rehearsal.yml",branch:"main",status:"completed",per_page:10});
  const runs=data.workflow_runs.filter(run=>run.id!==context.runId && run.status==="completed" &&
      ["success","failure"].includes(run.conclusion) && run.path===".github/workflows/invoice-recovery-rehearsal.yml" &&
      run.head_repository?.full_name===full && run.head_branch==="main" &&
      ["push","workflow_dispatch","schedule"].includes(run.event) && Number.isSafeInteger(run.id) &&
      Number.isSafeInteger(run.run_attempt) && /^[0-9a-f]{40}$/.test(run.head_sha))
    .sort((a,b)=>Date.parse(b.run_started_at??b.created_at)-Date.parse(a.run_started_at??a.created_at));
  for (const run of runs) {
    const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
      {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
    const passed=name=>jobs.filter(job=>job.name===name && job.conclusion==="success").length===1;
    if (!passed("Capture the owned TEST invoice") || !passed("Restore and verify the aged TEST copy") ||
        !(passed("Reconcile and remove only the proven owned rehearsal fixture") || passed("Remove the published rehearsal fixture"))) continue;
    if(run.conclusion==="failure"){
      // A report-only failure (for example a download layout mismatch) cannot
      // erase an independently successful aged restore + verified cleanup.
      // Require the exact reviewed job chain and no failed operational job.
      const summary="Report recovery evidence status";
      const failures=jobs.filter(job=>job.conclusion==="failure");
      const required=["Verify recovery selection and report contract without Azure",
        "Locate a bounded uncleaned original synthetic capture","Verify the TEST deployment record",
        "Capture the owned TEST invoice","Age the private TEST capture without Azure access",
        "Restore and verify the aged TEST copy","Reconcile and remove only the proven owned rehearsal fixture"];
      if(failures.length!==1 || failures[0].name!==summary || failures[0].status!=="completed" ||
         jobs.filter(job=>job.name===summary).length!==1 ||
         !required.every(name=>jobs.filter(job=>job.name===name&&job.status==="completed"&&job.conclusion==="success").length===1) ||
         jobs.some(job=>job.status!=="completed"||!["success","skipped","failure"].includes(job.conclusion))) continue;
    }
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
const recoveryRepo="niobium-nz/Niobium.Invoicing";
const recoveryPath=".github/workflows/invoice-recovery-rehearsal.yml";
const sha=/^[a-f0-9]{40}$/;
const receiptDigest=/^sha256:[a-f0-9]{64}$/;
const positive=value=>Number.isSafeInteger(value)&&value>0;
function trustedRecoveryRun(run,full) {
  return run.status==="completed" && run.head_repository?.full_name===full &&
    run.head_branch==="main" && run.path===recoveryPath &&
    ["push","workflow_dispatch","schedule"].includes(run.event) && sha.test(run.head_sha) &&
    positive(run.id) && positive(run.run_attempt);
}
function exactReceipt(artifact,max) {
  return artifact.expired===false && positive(artifact.id) && positive(artifact.size_in_bytes) &&
     artifact.size_in_bytes<=max && receiptDigest.test(artifact.digest);
}
function completedJob(jobs,name,success=true) {
  const matching=jobs.filter(job=>job.name===name&&job.status==="completed"&&(!success||job.conclusion==="success"));
  return matching.length===1?matching[0]:null;
}
function completedStep(job,name) {
  return job?.steps?.filter(step=>step.name===name&&step.status==="completed"&&step.conclusion==="success").length===1;
}
// Bounded inspection of authenticated historical main-run/attempt evidence.
// Only a dedicated synthetic capture with its actual receipt may be reconciled.
// Cancellation before a verified handoff remains unresolved, never guessed.
async function pendingRecovery({github,context,knownCapture='',knownSealed=false,currentAttempt=1,isComplete=async()=>false}) {
  const repo=context.repo,full=repo.owner+"/"+repo.repo;
  if(full!==recoveryRepo || context.ref!=="refs/heads/main" || !sha.test(context.sha)||!positive(context.runId))
    throw new Error("Recovery reconciliation requires reviewed main.");
  const {data:main}=await github.rest.repos.getBranch({...repo,branch:"main"});
  if(main.commit.sha!==context.sha)throw new Error("Reviewed main changed during recovery admission.");
  const override=context.eventName==="workflow_dispatch"?context.payload.inputs?.capture_run||"":"";
  const format= /^([1-9][0-9]{0,15})(?:-([1-9][0-9]{0,5}))?$/;
  const requested=format.exec(override);
  if(override&&(!requested||!positive(Number(requested[1]))||context.payload.inputs?.mode!=="reconcile"))
    throw new Error("The optional exact historical capture run or run-attempt is only for cleanup reconciliation.");
  const known=format.exec(knownCapture);
  if(knownSealed!==true&&knownSealed!==false)throw new Error("Invalid private capture receipt indicator.");
  if(knownSealed&&!knownCapture)throw new Error("A sealed private receipt requires its exact active original.");
  if(knownCapture&&(!known?.[2]||!positive(Number(known?.[1]))))
    throw new Error("Invalid durable original recovery admission.");
  if(known&&requested&&(requested[1]!==known[1]||requested[2]&&requested[2]!==known[2]))
    throw new Error("Resolve the existing durable original capture before selecting another run.");
  const coordinates=known??requested;
  const originalRun=coordinates?Number(coordinates[1]):null;
  const originalAttempt=coordinates?.[2]?Number(coordinates[2]):null;
  const {data}=await github.rest.actions.listWorkflowRuns({...repo,workflow_id:"invoice-recovery-rehearsal.yml",branch:"main",status:"completed",per_page:30});
  const runs=data.workflow_runs.filter(run=>run.id!==context.runId&&trustedRecoveryRun(run,full))
    .sort((a,b)=>Date.parse(b.run_started_at??b.created_at)-Date.parse(a.run_started_at??a.created_at));
  if(originalRun&&!runs.some(run=>run.id===originalRun)) {
    // A rerun can retain a prior completed attempt of its own run ID.
    // Never inspect or treat the current active attempt as historical.
    let run;
    try {
      if(originalRun===context.runId&&positive(originalAttempt)&&originalAttempt<currentAttempt)
        ({data:run}=await github.rest.actions.getWorkflowRunAttempt({...repo,run_id:originalRun,attempt_number:originalAttempt}));
      else if(originalRun!==context.runId)
        ({data:run}=await github.rest.actions.getWorkflowRun({...repo,run_id:originalRun}));
    }catch(error){
      if(!knownCapture)throw error;
    }
    if(!run||!trustedRecoveryRun(run,full)||run.id!==originalRun) {
      if(knownCapture)return {status:"unverified_capture",run:knownCapture,original:knownCapture};
      throw new Error("The historical capture must be a completed reviewed-main recovery run.");
    }
    runs.push(run);
  }
  // A fully sealed exact active original is independent of GitHub's public
  // artifact retention. Require the same authenticated reviewed-main attempt,
  // successful capture/cutoff, and an actually attempted exact seal step.
  // A lost seal acknowledgement is recoverable via the atomic private seal;
  // missing, canceled-before-start or ambiguous original evidence is not.
  if(knownSealed) {
    const unverified={status:"unverified_capture",run:knownCapture,original:knownCapture};
    const run=runs.find(item=>item.id===originalRun);
    if(!run||originalAttempt>run.run_attempt)return unverified;
    const {data:comparison}=await github.rest.repos.compareCommits({...repo,base:run.head_sha,head:context.sha});
    if(!["ahead","identical"].includes(comparison.status))return unverified;
    const {data:historical}=await github.rest.actions.getWorkflowRunAttempt({...repo,run_id:run.id,attempt_number:originalAttempt});
    if(!trustedRecoveryRun(historical,full)||historical.id!==run.id||historical.run_attempt!==originalAttempt||historical.head_sha!==run.head_sha)
      return unverified;
    if(await isComplete(knownCapture))return {status:"closed",original:knownCapture};
    const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
      {...repo,run_id:run.id,attempt_number:originalAttempt,per_page:100});
    if(completedJob(jobs,"Reconcile and remove only the proven owned rehearsal fixture")||completedJob(jobs,"Remove the published rehearsal fixture"))
      return {status:"closed",original:knownCapture};
    const capture=completedJob(jobs,"Capture the owned TEST invoice",false);
    const seals=capture?.steps?.filter(step=>step.name==="Seal exact private capture receipt")??[];
    const seal=seals.length===1?seals[0]:null;
    if(!completedStep(capture,"Capture a private recovery copy and handoff")||
       !completedStep(capture,"Record the verified cutoff time")||
       !seal?.started_at||!["success","failure","cancelled"].includes(seal.conclusion)||seal.status!=="completed")
      return unverified;
    return {status:"pending",runId:run.id,attempt:originalAttempt,receiptSource:"private",harness:run.head_sha,original:knownCapture};
  }
  const items=[];
  const reconciled=new Set();
  for (const run of runs) {
    const {data:comparison}=await github.rest.repos.compareCommits({...repo,base:run.head_sha,head:context.sha});
    if(!["ahead","identical"].includes(comparison.status))continue;
    const artifacts=await github.paginate(github.rest.actions.listWorkflowRunArtifacts,{...repo,run_id:run.id,per_page:100});
    // A successful later cleanup recorded from reviewed main makes the
    // original captured attempt complete even if its own run stayed failed.
    const cleanupReceipts=artifacts.flatMap(item=>{
      const match=/^test-recovery-reconciled-([1-9][0-9]{0,15}-[1-9][0-9]{0,5})-([1-9][0-9]{0,5})$/.exec(item.name);
      return match&&exactReceipt(item,4096)&&Number(match[2])<=run.run_attempt?[{original:match[1],attempt:Number(match[2])}]:[];
    });
    for(const receipt of cleanupReceipts) {
      const {data:attempt}=await github.rest.actions.getWorkflowRunAttempt({...repo,run_id:run.id,attempt_number:receipt.attempt});
      if(!trustedRecoveryRun(attempt,full)||attempt.head_sha!==run.head_sha||attempt.id!==run.id||attempt.run_attempt!==receipt.attempt)continue;
      const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,{...repo,run_id:run.id,attempt_number:receipt.attempt,per_page:100});
      const cleanup=completedJob(jobs,"Reconcile retained TEST rehearsal fixture");
      if(completedStep(cleanup,"Authenticate the exact original capture receipt")&&
         completedStep(cleanup,"Verify and clean only the exact original owned TEST fixture")&&
         completedStep(cleanup,"Record exact successful reconciliation")) reconciled.add(receipt.original);
    }
    // Artifact names include original run and attempt; older attempts may
    // have retained fixtures even after a newer rerun completed.
    const all=artifacts.flatMap(item=>{
      const pattern=new RegExp("^test-recovery-capture-"+run.id+"-([1-9][0-9]{0,5})$");
      const match=pattern.exec(item.name);
      if(!match)return [];
      const attempt=Number(match[1]);
      return positive(attempt)&&attempt<=run.run_attempt?[{attempt,artifact:item}]:[];
    });
    const candidates=all.filter(({artifact})=>exactReceipt(artifact,16384));
    // Also surface retained/unknown captures whose public proof was expired
    // or lost. Cannot safely resume without exact original coordinates.
    items.push({run,candidates,all});
  }
  const unresolved=[];
  for(const {run,candidates,all} of items) {
    if(originalRun&&run.id!==originalRun)continue;
    // Scan up to three most recent original attempts even without a receipt,
    // so a canceled/failed capture cannot silently disappear from admission.
    const recent=Array.from({length:Math.min(3,run.run_attempt)},(_,index)=>run.run_attempt-index);
    if(originalAttempt&&originalAttempt>run.run_attempt)throw new Error("The requested capture attempt does not exist.");
    const attempts=originalAttempt?[originalAttempt]:[...new Set([...all.map(x=>x.attempt),...recent])].sort((a,b)=>b-a);
    for(const attempt of attempts) {
      const key=run.id+"-"+attempt;
      if((knownCapture===key&&await isComplete(key))||reconciled.has(key)) {
        if(knownCapture===key)return {status:"closed",original:key};
        continue;
      }
      const {data:historical}=await github.rest.actions.getWorkflowRunAttempt({...repo,run_id:run.id,attempt_number:attempt});
      if(!trustedRecoveryRun(historical,full)||historical.id!==run.id||historical.run_attempt!==attempt||historical.head_sha!==run.head_sha)continue;
      const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,{...repo,run_id:run.id,attempt_number:attempt,per_page:100});
      if(completedJob(jobs,"Reconcile and remove only the proven owned rehearsal fixture")||completedJob(jobs,"Remove the published rehearsal fixture")) {
        if(knownCapture===key)return {status:"closed",original:key};
        continue;
      }
      const capture=completedJob(jobs,"Capture the owned TEST invoice",false);
      const attempted=capture?.steps?.some(step=>step.name==="Capture a private recovery copy and handoff"&&step.conclusion!=="skipped"&&
        (step.started_at||["failure","cancelled","success"].includes(step.conclusion)));
      if(!attempted) {
        // An established capture admission can be closed without data access
        // only when the reviewed original capture step was explicitly skipped.
        // Absence of job/steps is not evidence after runner loss.
        if(knownCapture===key) {
          const step=capture?.steps?.find(s=>s.name==="Capture a private recovery copy and handoff");
          if(step?.status==="completed"&&step.conclusion==="skipped")
            return {status:"closed",original:key};
          unresolved.push(key);
        }
        continue;
      }
      if(knownCapture!==key&&await isComplete(key))continue;
      if(!completedStep(capture,"Capture a private recovery copy and handoff")||!completedStep(capture,"Record the verified cutoff time")) {
        unresolved.push(key);continue;
      }
      const matches=candidates.filter(item=>item.attempt===attempt);
      if(matches.length!==1||all.filter(item=>item.attempt===attempt).length!==1) {
        unresolved.push(key);continue;
      }
      const {artifact}=matches[0];
      return {status:"pending",runId:run.id,attempt,artifactId:artifact.id,digest:artifact.digest.slice(7),receiptSource:"public",harness:run.head_sha,original:key};
    }
  }
  // Runs failing before upload may retain an unverified partial fixture;
  // explicitly distinguish this from a claimed clean reconciliation.
  if(unresolved.length)return {status:"unverified_capture",run:unresolved[0],original:unresolved[0]};
  if(knownCapture)return {status:"unverified_capture",run:knownCapture,original:knownCapture};
  return {status:"none"};
}
module.exports={selectRecovery,previousRecovery,pendingRecovery};

