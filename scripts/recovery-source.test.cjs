const test=require("node:test");
const assert=require("node:assert/strict");
const {selectRecovery,previousRecovery}=require("./recovery-source.cjs");
const main="a".repeat(40), deployed="b".repeat(40), trusted="c".repeat(40);
const full="niobium-nz/Niobium.Invoicing", base="https://github.com/"+full+"/actions/runs/";
function fixture(changes={}){
  const data=value=>async()=>({data:value});
  const calls=[];
  const github={rest:{
    repos:{getBranch:data({commit:{sha:changes.main??main}}),
      getCombinedStatusForRef:data({statuses:changes.statuses??[{context:"Test deployment verified",state:"success",target_url:base+"123"}]}),
      compareCommits:data({status:changes.ancestry??"ahead"}),
      listPullRequestsAssociatedWithCommit:data([{merge_commit_sha:main,merged_at:"2026-12-25T00:00:00Z",base:{ref:"main"},head:{sha:deployed,repo:{full_name:full}}}]),
      getCommit:data({parents:[{sha:trusted}]})},
    actions:{getWorkflowRun:async args=>{calls.push(["run",args.run_id]);return {data:{head_sha:changes.overrideHead??deployed}};},
      listJobsForWorkflowRun:async()=>changes.jobs??[{name:"Verify trusted deployed integration",conclusion:"success",
        steps:[{name:"Run trusted deployed integration tests at "+trusted,conclusion:"success"}]}]}
  },paginate:async(fn,args)=>fn(args)};
  return {calls,github,context:{repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},ref:changes.ref??"refs/heads/main",sha:main,
    eventName:changes.event??"workflow_dispatch",payload:{inputs:{deployment_run:changes.input??""}}},
    readHealth:async()=>changes.health??deployed,
    testedRun:async(...args)=>{calls.push(["tested",...args.slice(3)]);}};
}
test("blank input selects running TEST commit and exact verified harness",async()=>{
  const f=fixture();
  assert.deepEqual(await selectRecovery(f),{commit:deployed,harness:main,runId:123});
  assert.deepEqual(f.calls,[["tested",deployed,trusted,123]]);
});
test("explicit override remains supported but mismatched head/run rejected",async()=>{
  const f=fixture({input:"123"});
  assert.equal((await selectRecovery(f)).runId,123);
  assert.deepEqual(f.calls[0],["run",123]);
  await assert.rejects(selectRecovery(fixture({input:"124"})),/protected TEST/);
  await assert.rejects(selectRecovery(fixture({input:"123",overrideHead:main})),/running TEST release/);
  await assert.rejects(selectRecovery(fixture({input:"bad"})),/valid Azure Deployment/);
});
test("wrong/unhealthy/stale or unverified target does not run a drill",async()=>{
  for(const changes of [{main:trusted},{ref:"refs/heads/branch"},{health:""},{statuses:[]},{jobs:[]},{ancestry:"diverged"}]){
    const f=fixture(changes);await assert.rejects(selectRecovery(f));
    assert.ok(!f.calls.some(c=>c[0]==="tested"));
  }
});
test("reviewed install push keeps exact parent harness and running release",async()=>{
  const f=fixture({event:"push"});
  assert.deepEqual(await selectRecovery(f),{commit:deployed,harness:main,runId:123});
  assert.deepEqual(f.calls,[["tested",deployed,trusted,123]]);
  await assert.rejects(selectRecovery(fixture({event:"push",health:trusted})),/eligible running TEST/);
});

function past(opts={}){
  const run={id:234,status:"completed",conclusion:"success",path:".github/workflows/invoice-recovery-rehearsal.yml",
    head_repository:{full_name:full},head_branch:"main",event:"workflow_dispatch",run_attempt:2,head_sha:main,
    created_at:"2026-12-23T01:00:00Z",...opts.run};
  const artifact={id:98,name:"test-aged-invoice-recovery-"+deployed+"-2",expired:false,size_in_bytes:480,
    digest:"sha256:"+"d".repeat(64),...opts.artifact};
  const jobs=(opts.jobs??["Capture the owned TEST invoice","Restore and verify the aged TEST copy",
    "Remove the published rehearsal fixture"]).map(name=>({name,conclusion:"success"}));
  const github={rest:{actions:{
    listWorkflowRuns:async()=>({data:{workflow_runs:[run]}}),
    listJobsForWorkflowRunAttempt:async()=>jobs,listWorkflowRunArtifacts:async()=>[artifact]
  }},paginate:async(fn,args)=>fn(args)};
  return {github,context:{repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},ref:"refs/heads/main",runId:123}};
}
test("previous report must belong to a successful exact main attempt that cleaned its synthetic fixture",async()=>{
  assert.deepEqual(await previousRecovery(past()),{runId:234,artifactId:98,commit:deployed});
  for(const options of [{run:{id:123}},{run:{head_branch:"feature"}},{run:{head_repository:{full_name:"other/repo"}}},
    {run:{conclusion:"failure"}},{artifact:{expired:true}},{artifact:{digest:"bad"}},{artifact:{size_in_bytes:999999}},
    {artifact:{name:"test-aged-invoice-recovery-"+deployed+"-1"}},{jobs:["Capture the owned TEST invoice","Restore and verify the aged TEST copy"]}])
    assert.equal(await previousRecovery(past(options)),null);
});
