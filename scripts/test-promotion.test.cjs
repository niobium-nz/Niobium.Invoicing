const test=require('node:test');
const assert=require('node:assert/strict');
const {verifyPromotion,mergePromotion,reviewReadyCandidate,exactLatestFeatureRun,activeTestDeployment,
       priorPromotionReservation,independentApproval,noUnresolvedThreads,selectSignalPr,planPromotion,rerunPromotion,authorizedPromotionRerun}=require('./test-promotion.cjs');
const full='niobium-nz/Niobium.Invoicing',repo={owner:'niobium-nz',repo:'Niobium.Invoicing'};
const base='a'.repeat(40),sha='b'.repeat(40),other='c'.repeat(40),merged='d'.repeat(40),tree='e'.repeat(40);
function fixture(options={}){
  let calls=[],mergedState=false;
  const pr={number:143,state:'open',draft:false,user:{login:'author',id:42,type:'User'},
    head:{sha,ref:'feature/candidate',repo:{full_name:full}},
    base:{ref:'main',repo:{full_name:full}},...options.pr};
  const approved={id:1,user:{login:'5he11',id:965517,type:'User'},state:'APPROVED',commit_id:sha};
  const run={id:123,run_attempt:1,status:'completed',conclusion:'success',actor:{login:'maintainer',type:'User'},head_sha:sha,head_branch:pr.head.ref,
    head_repository:{full_name:full},path:'.github/workflows/azure-deploy.yml',event:'push'};
  const github={rest:{
    pulls:{get:async()=>({data:{...pr,...(mergedState?{merged:true,merge_commit_sha:merged,state:'closed'}:{})}}),
      listReviews:async()=>options.reviews??[approved],list:async()=>({data:options.openPrs??[pr]})},
    repos:{getBranch:async({branch})=>({data:{commit:{sha:branch==='main'?(options.main??base):(options.feature??sha)}}}),
      compareCommits:async()=>({data:{status:options.ancestry??'ahead'}}),
      getContent:async({path})=>({data:{type:'file',sha:'fictional-blob:'+path}}),
      getCollaboratorPermissionLevel:async({username})=>{options.permissionCheck?.(username);return {data:{role_name:options.role??'maintain'}};},
      listPullRequestsAssociatedWithCommit:async()=>options.assoc??[pr],
      getCombinedStatusForRef:async()=>({data:{statuses:options.statuses??[{context:'Test deployment verified',state:'success',target_url:'https://github.com/'+full+'/actions/runs/123'}]}}),
      listDeployments:async()=>({data:options.deployments??[{id:12,environment:'test',sha}]}),
      listDeploymentStatuses:async({deployment_id})=>({data:options.byDeployment?.[deployment_id]??options.deploymentStatuses??[{id:17,state:'success',environment:'test'}]}),
      getCommit:async({ref})=>({data:{commit:{tree:{sha:ref===merged?(options.mergedTree??tree):tree}},parents:[{sha:base}]}})},
    actions:{listWorkflowRuns:async()=>({data:{workflow_runs:options.runs??[run]}}),
      getWorkflowRun:async()=>({data:options.eventRun??run}),
      getWorkflowRunAttempt:async({attempt_number})=>({data:options.previousAttempt??{...run,run_attempt:attempt_number}}),
      listJobsForWorkflowRunAttempt:async({run_id})=>options.eventRun?.id===run_id&&options.eventRun.path==='.github/workflows/pr-promotion-signal.yml'?[{name:'Report repository feature PR lifecycle signal',conclusion:'success'}]:(options.jobs??[])}
  },paginate:async(fn,args)=>fn(args),
    graphql:async()=>({repository:{pullRequest:{reviewThreads:{nodes:options.threads??[],pageInfo:{hasNextPage:false}}}}})};
  const appGithub={rest:{actions:{reRunJobForWorkflowRun:async args=>calls.push(['rerun',args])},pulls:{merge:async args=>{calls.push(['native-merge',args]);if(options.mergeRefused)throw new Error('native rule refused');
    mergedState=true;if(options.lostAck)throw new Error('response lost');return {data:{merged:true,sha:merged}};}}}};
  const context={repo,ref:'refs/heads/main',sha:base,eventName:'workflow_run',payload:{workflow_run:options.eventRun??run}};
  return {github,appGithub,context,workflowRef:full+'/.github/workflows/pr-promotion.yml@refs/heads/main',
    trustedSha:base,sha,runId:123,readHealth:async()=>options.health??sha,tested:async(...args)=>{calls.push(['tested',...args.slice(3)]);return {run_attempt:options.testedAttempt??1};},
    terminal:async input=>{const statuses=options.statuses??[{context:'Identity trigger-only TEST deployment verified',state:'success',target_url:'publisher'}];
      if(statuses.length!==1||statuses[0].context!=='Identity trigger-only TEST deployment verified'||statuses[0].state!=='success'||statuses[0].target_url!=='publisher')throw Error('Missing exact protected TEST v2 terminal receipt.');
      return {baseline:base,run:input.expectedRun,attempt:1,deployment:12,deploymentStatus:17};},
    signalReader:async input=>({candidate:sha,run:123,attempt:1,baseline:base}),
    calls,pr,run};
}
test('exact approved head, current main, protected certification, native TEST active and actual health required',async()=>{
  const checks=[];const f=fixture({permissionCheck:username=>checks.push(username)});
  const result=await verifyPromotion(f);
  assert.deepEqual(checks,['5he11']);
  assert.deepEqual(result,{status:'eligible',pr:143,sha,main:base,runId:123,active:{deployment:12,status:17,sha}});
  assert.deepEqual(f.calls,[['tested',sha,base,123]]);
});
test('native historical success cannot replace exact active deployment or healthy running build',async()=>{
  for(const options of [{deployments:[{id:12,environment:'test',sha},{id:13,environment:'test',sha:other}]},
      {deploymentStatuses:[{id:17,state:'success'},{id:18,state:'inactive'}]},{health:other}]){
    const f=fixture(options);assert.equal((await verifyPromotion(f)).status,'not-active-test');
    assert.equal(f.calls.filter(x=>x[0]==='native-merge').length,0);
  }
});
test('missing, author or app approval, dismissed/current-head review, permission and thread rules',async()=>{
  const approval=(login,type='User',commit_id=sha,state='APPROVED',id=login==='5he11'?965517:login==='author'?42:8765)=>({id:1,user:{login,type,id},commit_id,state});
  for(const options of [{reviews:[]},{reviews:[approval('author')]},{reviews:[approval('app[bot]','Bot')]},
    {reviews:[approval('other-writer')]},{reviews:[approval('5he11','User',sha,'APPROVED',8765)]},
    {reviews:[approval('5he11','User',other)]},{role:'read'},
    {pr:{user:{login:'5he11',id:965517,type:'User'}}},
    {reviews:[approval('5he11'),{...approval('5he11','User',sha,'DISMISSED'),id:2}]},
    {reviews:[approval('5he11'),{...approval('other-writer','User',sha,'CHANGES_REQUESTED'),id:2}]}]){
    assert.equal((await verifyPromotion(fixture(options))).status,'no-independent-approval');
  }
  assert.equal((await verifyPromotion(fixture({threads:[{isResolved:false}]}))).status,'unresolved-review');
});
test('nonmain, stale feature/main, diverged source, failed status or wrong run rejected',async()=>{
  for(const options of [{main:other},{feature:other},{ancestry:'diverged'},
    {statuses:[{context:'Test deployment verified',state:'failure'}]},
    {statuses:[{context:'Test deployment verified',state:'success',target_url:'https://github.com/'+full+'/actions/runs/999'}]}]){
    await assert.rejects(verifyPromotion(fixture(options)));
  }
  const f=fixture();f.context.ref='refs/heads/feature';
  await assert.rejects(verifyPromotion(f),/reviewed main/);
});
test('normal exact native squash, no protection bypass, lost acknowledgement verifies same merge',async()=>{
  for(const lostAck of [false,true]){
    const f=fixture({lostAck});
    assert.deepEqual(await mergePromotion(f),{status:'merged',pr:143,sha,commit:merged,runId:123});
    assert.deepEqual(f.calls.find(x=>x[0]==='native-merge')[1],{...repo,pull_number:143,sha,merge_method:'squash'});
  }
  await assert.rejects(mergePromotion(fixture({mergeRefused:true})),/native rule refused/);
  await assert.rejects(mergePromotion(fixture({mergedTree:other})),/exact tested source/);
});
test('public feature push admission refuses missing PR/review and selects current real run',async()=>{
  const f=fixture();f.context.eventName='push';f.context.sha=sha;f.context.ref='refs/heads/feature/candidate';
  assert.deepEqual(await reviewReadyCandidate(f),{admitted:true,reason:'review-ready-exact-candidate',pr:143});
  const rejected=fixture({reviews:[]});rejected.context=f.context;
  assert.deepEqual(await reviewReadyCandidate(rejected),{admitted:false,reason:'independent-review-required'});
  const stale=fixture({assoc:[]});stale.context=f.context;
  assert.equal((await reviewReadyCandidate(stale)).reason,'ready-pr-required');
  assert.equal((await exactLatestFeatureRun(f.github,repo,f.pr)).id,123);
  const wrong=fixture({runs:[{...f.run,id:999,head_sha:other},{...f.run,id:998,path:'other.yml'}]});
  assert.equal(await exactLatestFeatureRun(wrong.github,repo,wrong.pr),null);
});
test('prior exact approved active candidate reserves slot before committing new environment',async()=>{
  const f=fixture();
  f.context.sha=other;f.context.eventName='push';f.context.ref='refs/heads/feature/new';
  assert.deepEqual(await priorPromotionReservation(f),{pr:143,sha,runId:123,deployment:12});
  const unapproved=fixture({reviews:[]});unapproved.context=f.context;
  assert.equal(await priorPromotionReservation(unapproved),null);
  const failed=fixture({runs:[{...f.run,conclusion:'failure'}]});failed.context=f.context;
  assert.equal(await priorPromotionReservation(failed),null);
});

function deferredJobs(){
 return [{id:10,name:'Admit current repository feature push',conclusion:'success'},
   {id:11,name:'Build and local tests',conclusion:'success'},
   {name:'Defer non-ready TEST promotion',conclusion:'success'},
   ...['Prepare TEST OAuth on reviewed main','Publish the approved TEST revision','Deploy test and run integration','Verify trusted deployed integration'].map(name=>({name,conclusion:'skipped'}))];
}
test('actual successful exact deployment event selects active candidate, never requeues completion indefinitely',async()=>{
  const f=fixture();assert.equal((await planPromotion(f)).status,'candidate-active');
  const stale=fixture({deployments:[{id:13,environment:'test',sha:other}]});
  assert.equal((await planPromotion(stale)).status,'completed-but-test-not-active');
  const deferred=fixture({jobs:deferredJobs()});
  assert.equal((await planPromotion(deferred)).status,'deferred-awaiting-slot-release');
});
test('review approval signal re-runs exact completed deferred entry job once',async()=>{
  const eventRun={id:999,run_attempt:1,status:'completed',conclusion:'success',head_repository:{full_name:full},
    path:'.github/workflows/pr-promotion-signal.yml',event:'pull_request_review',head_branch:'feature/candidate',
    pull_requests:[{number:143,head:{sha}}]};
  const f=fixture({eventRun,jobs:deferredJobs()});
  const result=await planPromotion(f);
  assert.deepEqual(result,{status:'rerun-eligible',pr:143,sha,runId:123,attempt:1,jobId:10,ordinaryTest:true});
  assert.equal((await rerunPromotion({...f,expected:result})).status,'rerun-requested');
  assert.deepEqual(f.calls.find(x=>x[0]==='rerun'),['rerun',{...repo,job_id:10}]);
  const changed=await rerunPromotion({...f,expected:{...result,attempt:2}});
  assert.equal(changed.status,'promotion-plan-changed');
  const future=fixture({eventRun,runs:[{...f.run,status:'in_progress',conclusion:null}]});
  assert.equal((await planPromotion(future)).status,'exact-candidate-already-in-flight');
});
test('fork or superseded review signal cannot select unrelated candidate',async()=>{
  const invalid={id:999,run_attempt:1,status:'completed',conclusion:'success',head_repository:{full_name:'other/repo'},
    path:'.github/workflows/pr-promotion-signal.yml',event:'pull_request_review'};
  assert.equal(await selectSignalPr(fixture({eventRun:invalid})),null);
  const stale={...invalid,head_repository:{full_name:full},head_branch:'feature/candidate',pull_requests:[{number:143,head:{sha:other}}]};
  assert.equal(await selectSignalPr(fixture({eventRun:stale})),null);
});
test('explicit current PR resume rejects actual failed tests rather than blind loop',async()=>{
  const f=fixture({runs:[{...fixture().run,conclusion:'failure'}]});
  f.context.eventName='workflow_dispatch';f.context.payload={inputs:{pull_request:'143'}};
  assert.equal((await planPromotion(f)).status,'candidate-tests-or-delivery-failed');
});
test('only exact configured App actor on actual maintainer-initiated approved rerun may bypass maintainer actor lookup',async()=>{
  const actor='niobium-promotion[bot]';
  const run={...fixture().run,run_attempt:2,actor:{login:'maintainer'},triggering_actor:{login:actor}};
  const f=fixture({eventRun:run});f.context.eventName='push';f.context.sha=sha;f.context.ref='refs/heads/feature/candidate';f.context.runId=123;f.context.actor='maintainer';
  assert.equal(await authorizedPromotionRerun({...f,triggeringActor:actor,promotionActor:actor,promotionEnabled:true}),true);
  for(const options of [{promotionEnabled:false},{promotionActor:'other[bot]'},{triggeringActor:'other[bot]'}]){
    assert.equal(await authorizedPromotionRerun({...f,triggeringActor:actor,promotionActor:actor,promotionEnabled:true,...options}),false);
  }
  const bad=fixture({eventRun:{...run,run_attempt:1}});bad.context=f.context;
  assert.equal(await authorizedPromotionRerun({...bad,triggeringActor:actor,promotionActor:actor,promotionEnabled:true}),false);
});

test('confirmed old active PR or old pinned-main proof is not a reservation for a viable next candidate',async()=>{
  for(const options of [{ancestry:'diverged'},{ancestry:'behind'},{feature:other},
    {jobs:[{name:'Verify trusted deployed integration',conclusion:'success',
      steps:[{name:'Run trusted deployed integration tests at '+other,status:'completed',conclusion:'success'}]}]}]){
    const f=fixture(options);f.context.sha=other;f.context.eventName='push';f.context.ref='refs/heads/feature/new';
    assert.equal(await priorPromotionReservation(f),null);
  }
  const unverifiable=fixture();unverifiable.context.sha=other;
  unverifiable.github.rest.repos.compareCommits=async()=>{throw new Error('API unreachable');};
  await assert.rejects(priorPromotionReservation(unverifiable),/API unreachable/);
});

test('a failed later deployment does not displace still-native-active exact success, but in-progress does',async()=>{
  const deployments=[{id:12,environment:'test',sha},{id:13,environment:'test',sha:other}];
  const good=fixture({deployments,byDeployment:{13:[{id:19,state:'failure'}],12:[{id:17,state:'success'}]}});
  assert.deepEqual(await activeTestDeployment(good.github,repo,sha),{deployment:12,status:17,sha});
  const writing=fixture({deployments,byDeployment:{13:[{id:19,state:'in_progress'}],12:[{id:17,state:'success'}]}});
  assert.equal(await activeTestDeployment(writing.github,repo,sha),null);
});

test('unapproved draft deferred ordinary TEST can resume by exact manual request, without permission to merge',async()=>{
  const f=fixture({pr:{draft:true},reviews:[],jobs:deferredJobs(),deployments:[{id:13,environment:'test',sha:other}]});
  f.context.eventName='workflow_dispatch';f.context.payload={inputs:{pull_request:'143'}};
  const plan=await planPromotion(f);
  assert.equal(plan.status,'rerun-eligible');
  assert.equal(plan.ordinaryTest,true);
  assert.equal((await rerunPromotion({...f,expected:plan})).status,'rerun-requested');
  assert.equal((await verifyPromotion(f)).status,'no-ready-pr');
});
test('closed prior PR lifecycle signal wakes exact current unapproved deferred ordinary queue',async()=>{
  const eventRun={id:999,run_attempt:1,status:'completed',conclusion:'success',head_repository:{full_name:full},
    path:'.github/workflows/pr-promotion-signal.yml',event:'pull_request',head_branch:'feature/closed',
    pull_requests:[{number:142,head:{sha:other}}]};
  const f=fixture({eventRun,pr:{draft:true},reviews:[],jobs:deferredJobs(),deployments:[{id:13,environment:'test',sha:other}]});
  const b=f.pr,a={...b,number:142,state:'closed',draft:false,head:{sha:other,ref:'feature/closed',repo:{full_name:full}}};
  f.github.rest.pulls.get=async({pull_number})=>({data:pull_number===142?a:b});
  f.github.rest.pulls.list=async()=>({data:[b]});
  const result=await planPromotion(f);
  assert.equal(result.status,'rerun-eligible');assert.equal(result.pr,143);assert.equal(result.ordinaryTest,true);
});
test('ordinary App rerun authenticates exact immediately prior deferred attempt, without formal review',async()=>{
  const actor='niobium-promotion[bot]';
  const original=fixture().run;
  const current={...original,run_attempt:2,actor:{login:'maintainer',type:'User'},triggering_actor:{login:actor}};
  const f=fixture({eventRun:current,previousAttempt:original,pr:{draft:true},reviews:[],jobs:deferredJobs()});
  f.context.eventName='push';f.context.sha=sha;f.context.ref='refs/heads/feature/candidate';f.context.runId=123;f.context.actor='maintainer';
  assert.equal(await authorizedPromotionRerun({...f,triggeringActor:actor,promotionActor:actor,promotionEnabled:true}),true);
  const bad=fixture({eventRun:current,previousAttempt:original,pr:{draft:true},reviews:[],jobs:[{name:'Build and local tests',conclusion:'failure'}]});
  bad.context=f.context;
  assert.equal(await authorizedPromotionRerun({...bad,triggeringActor:actor,promotionActor:actor,promotionEnabled:true}),false);
});

function twoCandidateFixture(approved){
  const eventRun={id:999,run_attempt:1,status:'completed',conclusion:'success',head_repository:{full_name:full},
    path:'.github/workflows/pr-promotion-signal.yml',event:'pull_request_review',head_branch:'feature/earlier',
    pull_requests:[{number:142,head:{sha:other}}]};
  const f=fixture({eventRun,pr:{draft:true},reviews:[],jobs:deferredJobs(),deployments:[{id:13,environment:'test',sha:other}]});
  const b=f.pr,a={...b,number:142,draft:false,head:{sha:other,ref:'feature/earlier',repo:{full_name:full}}};
  f.readHealth=async()=>other;
  f.github.rest.pulls.get=async({pull_number})=>({data:pull_number===142?a:b});
  f.github.rest.pulls.list=async()=>({data:[b]});
  f.github.rest.pulls.listReviews=async({pull_number})=>approved&&pull_number===142?[{id:1,user:{login:'5he11',id:965517,type:'User'},state:'APPROVED',commit_id:other}]:[];
  f.github.rest.repos.getBranch=async({branch})=>({data:{commit:{sha:branch==='main'?base:branch==='feature/earlier'?other:sha}}});
  f.github.rest.repos.listPullRequestsAssociatedWithCommit=async({commit_sha})=>commit_sha===other?[a]:[b];
  f.github.rest.actions.listWorkflowRuns=async({head_sha})=>({data:{workflow_runs:head_sha===other?
    [{...f.run,id:124,head_sha:other,head_branch:'feature/earlier'}]:[f.run]}});
  f.github.rest.actions.listJobsForWorkflowRunAttempt=async({run_id})=>run_id===999?[{name:'Report repository feature PR lifecycle signal',conclusion:'success'}]:
    run_id===124?[{name:'Verify trusted deployed integration',conclusion:'success',steps:[{name:'Run trusted deployed integration tests at '+base,status:'completed',conclusion:'success'}]}]:deferredJobs();
  return f;
}
test('dismissal/relinquished prior approval wakes ordinary deferred draft B without requiring impossible prior review',async()=>{
  const f=twoCandidateFixture(false);
  const plan=await planPromotion(f);
  assert.equal(plan.status,'rerun-eligible');assert.equal(plan.pr,143);assert.equal(plan.ordinaryTest,true);
});
test('manual resume of unapproved deferred draft cannot displace the still-current approved active A',async()=>{
  const f=twoCandidateFixture(true);
  f.context.eventName='workflow_dispatch';f.context.payload={inputs:{pull_request:'143'}};
  assert.deepEqual(await planPromotion(f),{status:'prior-approved-slot-reserved'});
});

test('successful nondeferred ordinary TEST completion wakes next unapproved deferred candidate; no retry loop',async()=>{
  const f=twoCandidateFixture(false);
  const prior={...f.run,id:124,head_sha:other,head_branch:'feature/earlier'};
  f.github.rest.actions.getWorkflowRun=async()=>({data:prior});
  f.context.payload={workflow_run:prior};
  const result=await planPromotion(f);
  assert.equal(result.status,'rerun-eligible');assert.equal(result.pr,143);assert.equal(result.ordinaryTest,true);
  const deferred=fixture({pr:{draft:true},reviews:[],jobs:deferredJobs()});
  assert.equal((await planPromotion(deferred)).status,'deferred-awaiting-slot-release');
});

 test('different downstream attempt cannot merge or resume a terminal candidate',async()=>{
  const f=fixture({testedAttempt:2});
  await assert.rejects(verifyPromotion(f),/TEST attempt was superseded/);
  await assert.rejects(mergePromotion(f),/TEST attempt was superseded/);
  await assert.rejects(planPromotion(f),/TEST attempt was superseded/);
  assert.equal(f.calls.some(x=>['native-merge','rerun'].includes(x[0])),false);
  const expected=fixture();await assert.rejects(mergePromotion({...expected,expectedAttempt:2}),/TEST attempt was superseded/);
  const noPr=fixture({assoc:[],openPrs:[],testedAttempt:2});
  await assert.rejects(planPromotion(noPr),/TEST attempt was superseded/);
 });

 test('native final read clients remain built-in and distinct from the scoped App writes',()=>{
  const src=require('node:fs').readFileSync(require('node:path').join(__dirname,'../.github/workflows/pr-promotion.yml'),'utf8');
  const blocks=src.split(/(?=^      - name: )/m).filter(s=>s.startsWith('      - name: Resume only the exact verified original feature push')||s.startsWith('      - name: Merge only while exact independent TEST certification is active'));
  assert.equal(blocks.length,2);
  for(const block of blocks){
    assert.match(block,/uses: actions\/github-script@3a2844b7e9c422d3c10d287c895573f7108da1b3/);
    assert.ok(block.includes('GH_TOKEN: ${{ github.token }}'));
    assert.ok(block.includes('PROMOTION_APP_TOKEN: ${{ steps.app.outputs.token }}'));
    assert.match(block,/const appGithub=getOctokit\(process\.env\.PROMOTION_APP_TOKEN\);\s*delete process\.env\.PROMOTION_APP_TOKEN;\s*const readHealth=/);
    assert.match(block,/github,appGithub,context/);
    assert.doesNotMatch(block,/github-token:|appGithub:github/);
  }
 });
