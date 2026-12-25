// Reviewed-main promotion controller. The GitHub App is only used to invoke
// the normal protected squash merge; it must not have ruleset bypass rights.
const {testedRun, approvedHead}=require('./delivery-policy.cjs');
const FULL='niobium-nz/Niobium.Invoicing';
const SHA=/^[a-f0-9]{40}$/;
const positive=n=>Number.isSafeInteger(n)&&n>0;
const deploymentPath='.github/workflows/azure-deploy.yml';
const candidateWorkflow='azure-deploy.yml';

const exactOwner=(repo)=>repo.owner+'/'+repo.repo===FULL;
function verifyPr(pr,sha,repo) {
  if(!pr||pr.state!=='open'||pr.draft||!positive(pr.number)||pr.base.ref!=='main'||
     pr.base.repo?.full_name!==FULL||pr.head.repo?.full_name!==FULL||
     !pr.head.ref?.startsWith('feature/')||!SHA.test(pr.head.sha)||pr.head.sha!==sha||
     !exactOwner(repo)) throw new Error('Promotion requires one exact ready repository-owned feature PR to main.');
}
async function exactCurrentPr({github,repo,prNumber,sha,main}) {
  if(!positive(prNumber)||!SHA.test(sha)||!SHA.test(main)||!exactOwner(repo))
    throw new Error('Invalid exact promotion coordinates.');
  const {data:pr}=await github.rest.pulls.get({...repo,pull_number:prNumber});
  verifyPr(pr,sha,repo);
  const [currentMain,currentFeature,comparison]=await Promise.all([
    github.rest.repos.getBranch({...repo,branch:'main'}),
    github.rest.repos.getBranch({...repo,branch:pr.head.ref}),
    github.rest.repos.compareCommits({...repo,base:main,head:sha})
  ]);
  if(currentMain.data.commit.sha!==main||currentFeature.data.commit.sha!==sha||
     !['ahead','identical'].includes(comparison.data.status))
    throw new Error('Promotion candidate or current main has changed.');
  return pr;
}

async function independentApproval(github,repo,pr) {
  const raw=await github.paginate(github.rest.pulls.listReviews,
    {...repo,pull_number:pr.number,per_page:100});
  // Native GitHub rules are still the final authority. Require a distinct
  // eligible reviewer, never use the author or promotion app as approval.
  const reviews=raw.filter(r=>r.user?.login&&r.user.login!==pr.user?.login&&r.user.type==='User');
  if(!approvedHead(reviews,pr.head.sha))return false;
  const last=new Map();
  for(const review of [...reviews].sort((a,b)=>a.id-b.id))
    if(['APPROVED','CHANGES_REQUESTED','DISMISSED'].includes(review.state))last.set(review.user.login,review);
  for(const review of last.values()) {
    if(review.state!=='APPROVED'||review.commit_id!==pr.head.sha)continue;
    const {data:permission}=await github.rest.repos.getCollaboratorPermissionLevel({...repo,username:review.user.login});
    if(['write','maintain','admin'].includes(permission.role_name)||['write','maintain','admin'].includes(permission.permission))return true;
  }
  return false;
}
async function noUnresolvedThreads(github,repo,prNumber) {
  let cursor=null;
  for(let page=0;page<5;page++) {
    const data=await github.graphql(`query($owner:String!,$repo:String!,$number:Int!,$cursor:String){
      repository(owner:$owner,name:$repo){pullRequest(number:$number){
        reviewThreads(first:100,after:$cursor){nodes{isResolved} pageInfo{hasNextPage endCursor}}
      }}
    }`,{...repo,number:prNumber,cursor});
    const threads=data.repository?.pullRequest?.reviewThreads;
    if(!Array.isArray(threads?.nodes)||threads.nodes.some(n=>n.isResolved!==true))return false;
    if(!threads.pageInfo?.hasNextPage)return true;
    if(!threads.pageInfo.endCursor||threads.pageInfo.endCursor===cursor)return false;
    cursor=threads.pageInfo.endCursor;
  }
  return false;
}
async function findCandidatePr(github,repo,sha) {
  if(!exactOwner(repo)||!SHA.test(sha))throw new Error('Invalid exact promotion SHA.');
  const associated=await github.paginate(github.rest.repos.listPullRequestsAssociatedWithCommit,
    {...repo,commit_sha:sha,per_page:100});
  const matches=[];
  for(const row of associated.filter(p=>p.head?.sha===sha&&p.state==='open'&&!p.draft&&
    p.base?.ref==='main'&&p.head.repo?.full_name===FULL&&positive(p.number))) {
    const {data:pr}=await github.rest.pulls.get({...repo,pull_number:row.number});
    try{verifyPr(pr,sha,repo);matches.push(pr);}catch{ /* Not the exact owner or current reviewed branch. */ }
  }
  if(matches.length>1)throw new Error('Multiple exact promotion PRs require explicit resolution.');
  return matches[0]??null;
}

// The newest native TEST environment deployment must be successful AND match
// the exact candidate. Historical green workflow/active older status is not
// sufficient; GitHub's native merge independently enforces the active rule.
async function latestTestDeployment(github,repo) {
  if(!exactOwner(repo))throw new Error('Invalid TEST deployment repository.');
  const {data:deployments}=await github.rest.repos.listDeployments({...repo,environment:'test',per_page:20});
  if(!Array.isArray(deployments)||!deployments.length)return null;
  const recent=deployments.filter(d=>d.environment==='test'&&positive(d.id)&&SHA.test(d.sha))
    .sort((a,b)=>b.id-a.id);
  for(const deployment of recent) {
    const {data:statuses}=await github.rest.repos.listDeploymentStatuses({...repo,deployment_id:deployment.id,per_page:20});
    if(!Array.isArray(statuses)||!statuses.length)return null;
    const status=statuses.filter(s=>positive(s.id)).sort((a,b)=>b.id-a.id)[0];
    if(!status||status.environment&&status.environment!=='test')return null;
    if(status.state==='success')return {deployment:deployment.id,status:status.id,sha:deployment.sha};
    // A later failed or inactive metadata record is not a successful
    // replacement. A still-pending/in-progress deployment is ambiguous and
    // must not let a previous candidate merge mid-publication.
    if(!['failure','error','inactive'].includes(status.state))return null;
  }
  return null;
}
async function activeTestDeployment(github,repo,sha) {
  if(!SHA.test(sha))throw new Error('Invalid TEST deployment coordinates.');
  const latest=await latestTestDeployment(github,repo);
  return latest?.sha===sha?latest:null;
}

async function protectedRun(github,repo,sha,expectedRun) {
  const {data:status}=await github.rest.repos.getCombinedStatusForRef({...repo,ref:sha});
  const checks=status.statuses.filter(s=>s.context==='Test deployment verified');
  const expected='https://github.com/'+FULL+'/actions/runs/'+expectedRun;
  if(checks.length!==1||checks[0].state!=='success'||checks[0].target_url!==expected)
    throw new Error('The exact protected TEST certification is required.');
}

function controllerContext(context,workflowRef,trustedSha) {
  if(!exactOwner(context.repo)||context.ref!=='refs/heads/main'||context.sha!==trustedSha||
     !SHA.test(trustedSha)||!['workflow_run','workflow_dispatch'].includes(context.eventName)||
     workflowRef!==FULL+'/.github/workflows/pr-promotion.yml@refs/heads/main')
    throw new Error('Only the immutable reviewed main promotion controller can act.');
}

async function verifyPromotion({github,context,workflowRef,trustedSha,sha,runId,readHealth,tested=testedRun}) {
  controllerContext(context,workflowRef,trustedSha);
  if(!SHA.test(sha)||!positive(runId))throw new Error('Exact tested candidate and workflow run required.');
  const repo=context.repo;
  const found=await findCandidatePr(github,repo,sha);
  if(!found)return {status:'no-ready-pr'};
  const pr=await exactCurrentPr({github,repo,prNumber:found.number,sha,main:trustedSha});
  if(!await independentApproval(github,repo,pr))return {status:'no-independent-approval'};
  if(!await noUnresolvedThreads(github,repo,pr.number))return {status:'unresolved-review'};
  await tested(github,repo.owner,repo.repo,sha,trustedSha,runId);
  await protectedRun(github,repo,sha,runId);
  const active=await activeTestDeployment(github,repo,sha);
  if(!active||await readHealth()!==sha)return {status:'not-active-test'};
  return {status:'eligible',pr:pr.number,sha,main:trustedSha,runId,active};
}

// Call only using the specifically scoped GitHub App token after the exact
// built-in-read-token admission. Repeat all checks immediately before normal
// native merge. No direct ref changes, review writes, or status fabrication.
async function mergePromotion({github,appGithub,context,workflowRef,trustedSha,sha,runId,readHealth,tested=testedRun}) {
  const selected=await verifyPromotion({github,context,workflowRef,trustedSha,sha,runId,readHealth,tested});
  if(selected.status!=='eligible')return selected;
  const repo=context.repo;
  const {pr,main}=selected;
  let result, failure;
  try {
    ({data:result}=await appGithub.rest.pulls.merge({...repo,pull_number:pr,sha,merge_method:'squash'}));
  }catch(error){failure=error;}
  const {data:observed}=await github.rest.pulls.get({...repo,pull_number:pr});
  if(!observed.merged||observed.head.sha!==sha||!SHA.test(observed.merge_commit_sha)||
     result?.merged===true&&result.sha!==observed.merge_commit_sha) {
    if(failure)throw failure;
    throw new Error('Native protected merge was not verified.');
  }
  const [merge,candidate]=await Promise.all([
    github.rest.repos.getCommit({...repo,ref:observed.merge_commit_sha}),
    github.rest.repos.getCommit({...repo,ref:sha})
  ]);
  if(merge.data.parents?.length!==1||merge.data.parents[0].sha!==main||
     !merge.data.commit.tree.sha||merge.data.commit.tree.sha!==candidate.data.commit.tree.sha)
    throw new Error('The native squash merge did not match the exact tested source and main.');
  return {status:'merged',pr,sha,commit:observed.merge_commit_sha,runId};
}

async function reviewReadyCandidate({github,context,trustedSha}) {
  const repo=context.repo;
  if(!exactOwner(repo)||context.eventName!=='push'||!SHA.test(context.sha)||!SHA.test(trustedSha))
    throw new Error('Promotion admission requires exact ordinary feature push.');
  const pr=await findCandidatePr(github,repo,context.sha);
  if(!pr)return {admitted:false,reason:'ready-pr-required'};
  await exactCurrentPr({github,repo,prNumber:pr.number,sha:context.sha,main:trustedSha});
  if(!await independentApproval(github,repo,pr))return {admitted:false,reason:'independent-review-required'};
  if(!await noUnresolvedThreads(github,repo,pr.number))return {admitted:false,reason:'unresolved-review'};
  return {admitted:true,reason:'review-ready-exact-candidate',pr:pr.number};
}

async function exactLatestFeatureRun(github,repo,pr) {
  const {data}=await github.rest.actions.listWorkflowRuns({...repo,workflow_id:candidateWorkflow,
    event:'push',head_sha:pr.head.sha,branch:pr.head.ref,per_page:20});
  const eligible=data.workflow_runs.filter(r=>positive(r.id)&&positive(r.run_attempt)&&r.head_sha===pr.head.sha&&
    r.head_branch===pr.head.ref&&r.head_repository?.full_name===FULL&&r.path===deploymentPath&&r.event==='push');
  return eligible.sort((a,b)=>b.id-a.id)[0]??null;
}
// Before the next publisher can displace TEST, preserve a distinct exact
// approved successful prior candidate while the trusted completion controller
// finishes. No indefinite lock: the caller rechecks/defers and reports.
async function priorPromotionReservation({github,context,trustedSha,readHealth,tested=testedRun}) {
  const repo=context.repo;
  if(!exactOwner(repo)||!SHA.test(context.sha)||!SHA.test(trustedSha))
    throw new Error('Invalid candidate promotion reservation.');
  const active=await latestTestDeployment(github,repo);
  if(!active||active.sha===context.sha)return null;
  const prior=await findCandidatePr(github,repo,active.sha);
  if(!prior)return null;
  // A confirmed moved/deleted/behind prior PR is not a reservation.
  // Main moving during this candidate's admission remains a failure.
  const {data:main}=await github.rest.repos.getBranch({...repo,branch:'main'});
  if(main.commit.sha!==trustedSha)throw new Error('Current main changed during TEST admission.');
  let previousBranch;
  try {({data:previousBranch}=await github.rest.repos.getBranch({...repo,branch:prior.head.ref}));}
  catch(error){if(error.status===404)return null;throw error;}
  if(previousBranch.commit.sha!==active.sha)return null;
  const {data:comparison}=await github.rest.repos.compareCommits({...repo,base:trustedSha,head:active.sha});
  if(['behind','diverged'].includes(comparison.status))return null;
  if(!['ahead','identical'].includes(comparison.status))throw new Error('Prior candidate ancestry unavailable.');
  if(!await independentApproval(github,repo,prior)||!await noUnresolvedThreads(github,repo,prior.number))
    return null;
  const run=await exactLatestFeatureRun(github,repo,prior);
  if(!run||run.status!=='completed'||run.conclusion!=='success')return null;
  // Distinguish a confirmed old baseline from missing API/step evidence.
  const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
    {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
  const trusted=jobs.filter(j=>j.name==='Verify trusted deployed integration'&&j.conclusion==='success');
  const pins=trusted.length===1?(trusted[0].steps??[]).flatMap(step=>{
    const match=/^Run trusted deployed integration tests at ([a-f0-9]{40})$/.exec(step.name);
    return match&&step.status==='completed'&&step.conclusion==='success'?[match[1]]:[];
  }):[];
  if(pins.length===1&&pins[0]!==trustedSha)return null;
  // Certifier may not have written protected status yet. Independently check
  // exact full deployment proof on current main instead of yielding the slot.
  await tested(github,repo.owner,repo.repo,active.sha,trustedSha,run.id);
  if(await readHealth()!==active.sha)return null;
  return {pr:prior.number,sha:active.sha,runId:run.id,deployment:active.deployment};
}


// The non-privileged approval signal supplies no executable artifact; fetch the
// actual immutable signal run and repository-owned current PR from GitHub.
async function selectSignalPr({github,context,workflowRef,trustedSha}) {
  controllerContext(context,workflowRef,trustedSha);
  const repo=context.repo;
  if(context.eventName==='workflow_dispatch') {
    const raw=context.payload.inputs?.pull_request;
    if(!/^[1-9][0-9]{0,9}$/.test(raw)||!positive(Number(raw)))
      throw new Error('Provide one exact repository PR number.');
    const {data:pr}=await github.rest.pulls.get({...repo,pull_number:Number(raw)});
    verifyPr(pr,pr.head.sha,repo);
    return {pr,signal:'manual'};
  }
  const event=context.payload.workflow_run;
  if(!event||!positive(event.id)||!positive(event.run_attempt)||event.status!=='completed'||
     event.conclusion!=='success'||event.head_repository?.full_name!==FULL)
    return null;
  const {data:run}=await github.rest.actions.getWorkflowRun({...repo,run_id:event.id});
  if(run.id!==event.id||run.run_attempt!==event.run_attempt||run.path!==event.path||
     run.conclusion!=='success'||run.status!=='completed'||run.head_repository?.full_name!==FULL)
    throw new Error('The immutable completed promotion signal has changed.');
  if(run.path===deploymentPath&&run.event==='push'&&SHA.test(run.head_sha)) {
    const pr=await findCandidatePr(github,repo,run.head_sha);
    return pr?{pr,signal:'deployment',runId:run.id}:null;
  }
  if(run.path!=='.github/workflows/pr-promotion-signal.yml'||run.event!=='pull_request_review')return null;
  const numbers=[...new Set((run.pull_requests??[]).map(pr=>pr.number).filter(positive))];
  let options=[];
  if(numbers.length===1) {
    const {data:pr}=await github.rest.pulls.get({...repo,pull_number:numbers[0]});
    options=[pr];
  } else if(numbers.length===0&&run.head_branch?.startsWith('feature/')) {
    options=await github.paginate(github.rest.pulls.list,{...repo,state:'open',base:'main',
      head:repo.owner+':'+run.head_branch,per_page:100});
  }
  const candidates=options.filter(pr=>{
    try{verifyPr(pr,pr.head.sha,repo);return pr.head.ref===run.head_branch||numbers.length===1;}catch{return false;}
  });
  if(candidates.length!==1)return null;
  const pr=candidates[0];
  if(numbers.length===1) {
    const linked=run.pull_requests.find(row=>row.number===pr.number);
    if(linked?.head?.sha&&linked.head.sha!==pr.head.sha)return null;
  }
  return {pr,signal:'review'};
}

async function planPromotion({github,context,workflowRef,trustedSha,readHealth,tested=testedRun}) {
  const selected=await selectSignalPr({github,context,workflowRef,trustedSha});
  if(!selected)return {status:'no-signal'};
  const repo=context.repo,sha=selected.pr.head.sha;
  const pr=await exactCurrentPr({github,repo,prNumber:selected.pr.number,sha,main:trustedSha});
  if(!await independentApproval(github,repo,pr))return {status:'no-independent-approval'};
  if(!await noUnresolvedThreads(github,repo,pr.number))return {status:'unresolved-review'};
  const run=await exactLatestFeatureRun(github,repo,pr);
  if(!run)return {status:'no-exact-push'};
  if(run.status!=='completed')return {status:'exact-candidate-already-in-flight'};
  if(selected.signal==='deployment'&&run.id!==selected.runId)return {status:'superseded-completion'};
  const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
    {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
  const unique=(name)=>{const matches=jobs.filter(j=>j.name===name);return matches.length===1?matches[0]:null;};
  const deferred=unique('Defer non-ready TEST promotion');
  if(run.conclusion==='success'&&deferred?.conclusion==='success'&&
     unique('Build and local tests')?.conclusion==='success'&&
     ['Prepare TEST OAuth on reviewed main','Publish the approved TEST revision',
      'Deploy test and run integration','Verify trusted deployed integration']
       .every(name=>unique(name)?.conclusion==='skipped')) {
    // The completion of a deferred run cannot rerun itself forever; only an
    // actual independent review signal or explicit checked manual resume can.
    if(selected.signal==='deployment')return {status:'deferred-awaiting-review-or-resume'};
    return rerunPlan(jobs,pr,run);
  }
  if(run.conclusion!=='success')return {status:'candidate-tests-or-delivery-failed'};
  const active=await activeTestDeployment(github,repo,sha);
  if(active&&await readHealth()===sha) {
    // First verify all real tests on the currently reviewed main. Protected
    // status may still be in flight from the separate trusted certifier.
    await tested(github,repo.owner,repo.repo,sha,trustedSha,run.id);
    return {status:'candidate-active',pr:pr.number,sha,runId:run.id,attempt:run.run_attempt};
  }
  // Never let deployment-completion notifications create a re-run loop for
  // a displaced candidate. Review or manual resume may select it again.
  if(selected.signal==='deployment')return {status:'completed-but-test-not-active'};
  await tested(github,repo.owner,repo.repo,sha,trustedSha,run.id);
  return rerunPlan(jobs,pr,run);
}
function rerunPlan(jobs,pr,run) {
  const candidates=jobs.filter(j=>j.name==='Admit current repository feature push'&&j.conclusion==='success');
  if(candidates.length!==1||!positive(candidates[0].id))
    throw new Error('The exact complete reviewed publisher entry job is required to resume.');
  return {status:'rerun-eligible',pr:pr.number,sha:pr.head.sha,runId:run.id,attempt:run.run_attempt,jobId:candidates[0].id};
}
async function rerunPromotion({github,appGithub,context,workflowRef,trustedSha,readHealth,tested=testedRun,expected}) {
  const fresh=await planPromotion({github,context,workflowRef,trustedSha,readHealth,tested});
  if(fresh.status!=='rerun-eligible'||!expected||fresh.pr!==expected.pr||fresh.sha!==expected.sha||
     fresh.runId!==expected.runId||fresh.attempt!==expected.attempt||fresh.jobId!==expected.jobId)
    return {status:'promotion-plan-changed'};
  await appGithub.rest.actions.reRunJobForWorkflowRun({...context.repo,job_id:fresh.jobId});
  return {status:'rerun-requested',pr:fresh.pr,sha:fresh.sha,runId:fresh.runId,attempt:fresh.attempt};
}
async function authorizedPromotionRerun({github,context,trustedSha,triggeringActor,promotionEnabled,promotionActor}) {
  if(!promotionEnabled||!/^[a-z0-9-]+\[bot\]$/.test(promotionActor??'')||
     triggeringActor!==promotionActor||context.actor===promotionActor||context.eventName!=='push'||
     !positive(context.runId)||!exactOwner(context.repo))return false;
  const {data:run}=await github.rest.actions.getWorkflowRun({...context.repo,run_id:context.runId});
  if(run.id!==context.runId||!positive(run.run_attempt)||run.run_attempt<2||run.event!=='push'||run.path!==deploymentPath||
     run.head_sha!==context.sha||run.head_branch!==context.ref.slice('refs/heads/'.length)||
     run.head_repository?.full_name!==FULL||run.actor?.login!==context.actor||run.triggering_actor?.login!==promotionActor)
    return false;
  return (await reviewReadyCandidate({github,context,trustedSha})).admitted;
}
module.exports={verifyPromotion,mergePromotion,reviewReadyCandidate,exactLatestFeatureRun,activeTestDeployment,
  latestTestDeployment,priorPromotionReservation,selectSignalPr,planPromotion,rerunPromotion,authorizedPromotionRerun,
  independentApproval,noUnresolvedThreads,findCandidatePr,exactCurrentPr,controllerContext};
