const test = require("node:test");
const assert = require("node:assert/strict");
const {selectReadiness} = require("./readiness-source.cjs");
const full = "niobium-nz/Niobium.Invoicing";
const main = "a".repeat(40), head = "b".repeat(40), merge = "c".repeat(40);
const data = value => async () => ({data:value});
function fixture(eventName, input = {}) {
  const run = {path:".github/workflows/azure-deploy.yml",conclusion:"success",
    head_repository:{full_name:full},head_sha:head,id:123,run_attempt:2,event:"push",...input.run};
  const repo = {owner:"niobium-nz",repo:"Niobium.Invoicing"};
  const pull = {number:1,head:{sha:head,repo:{full_name:full}},base:{ref:"main",repo:{full_name:full}}};
  const jobs = input.jobs ?? [{name:"Deploy test and run integration",conclusion:"success"},
    {name:"Verify trusted deployed integration",conclusion:"success",steps:[{name:"Run trusted deployed integration tests at "+main,status:"completed",conclusion:"success"}]}];
  const status = {context:"Test deployment verified",state:"success",target_url:"https://github.com/"+full+"/actions/runs/123"};
  const calls = [];
  const api = {
    repos:{
      getBranch:data({commit:{sha:input.main ?? main}}),
      getCombinedStatusForRef:async args => {calls.push(["status",args]);return {data:{statuses:input.statuses ?? [status]}};},
      listPullRequestsAssociatedWithCommit:async () => input.pulls ?? [pull],
      compareCommits:data({status:input.ancestry ?? "ahead"}),
    },
    actions:{listJobsForWorkflowRunAttempt:async args => {calls.push(["jobs",args]);return jobs;},getWorkflowRun:data({...run,...input.current})},
    pulls:{get:data({...pull,merged:true,merge_commit_sha:merge,...input.pull})},
  };
  return {calls, github:{rest:api,paginate:async (fn,args)=>fn(args)},
    signalReader:async args=>{assert.equal(args.currentMain,main);assert.equal(args.mode,"historical");if(input.noop)return null;
      const rows=input.statuses??[{context:"Identity trigger-only TEST deployment verified",state:"success",target_url:"publisher"}];
      if(rows.length!==1||rows[0].context!=="Identity trigger-only TEST deployment verified"||rows[0].state!=="success"||rows[0].target_url!=="publisher")throw Error("No exact protected TEST v2 terminal receipt.");
      return {candidate:head,baseline:main,run:123,attempt:2};},
    testedRun:async (...args)=>{calls.push(["tested",...args.slice(3)]);return {run_attempt:input.verifiedAttempt??2};},
    context:{repo,sha:main,ref:input.ref??"refs/heads/main",eventName,
      payload:{workflow_run:run,inputs:{environment:input.environment??"test"}}},
    pause:async()=>{}};
}
test("manual only exact current main and explicit known tier",async()=>{
  for(const tier of ["test","prod"]) assert.deepEqual(await selectReadiness(fixture("workflow_dispatch",{environment:tier})),{tier,commit:""});
  await assert.rejects(selectReadiness(fixture("workflow_dispatch",{environment:"other"})),/Select TEST or PROD/);
  await assert.rejects(selectReadiness(fixture("workflow_dispatch",{main:head})),/current main/);
  await assert.rejects(selectReadiness(fixture("workflow_dispatch",{ref:"refs/heads/unsafe"})),/current main/);
});
test("TEST uses terminal publisher completion, not earlier Azure candidate completion",async()=>{
  const pub={path:".github/workflows/pr-readiness.yml",event:"workflow_run",head_sha:main,run_attempt:1,id:456};
  const f=fixture("workflow_run",{run:pub});
  assert.deepEqual(await selectReadiness(f),{tier:"test",commit:head});
  assert.deepEqual(f.calls,[["tested",head,main,123]]);
  await assert.rejects(selectReadiness(fixture("workflow_run",{run:pub,verifiedAttempt:1})),/superseded/);
  assert.equal(await selectReadiness(fixture("workflow_run")),null);
  assert.equal(await selectReadiness(fixture("workflow_run",{run:pub,noop:true})),null);
  await assert.rejects(selectReadiness(fixture("workflow_run",{run:pub,statuses:[{context:"Test deployment verified",state:"success",target_url:"other"}]})),/No exact protected TEST/);
});
test("PROD exact merged squash commit, not feature head", async()=>{
  const step={name:"Run production read-only integration tests",status:"completed",conclusion:"success"};
  const prodJob={name:"Deploy production and run read-only integration",conclusion:"success",steps:[step]};
  const opts={run:{event:"pull_request"},jobs:[prodJob]};
  for(const steps of [[], [{...step,status:"in_progress"}], [{...step,conclusion:"skipped"}], [step,step]])
    assert.equal(await selectReadiness(fixture("workflow_run",{...opts,jobs:[{...prodJob,steps}]})),null);
  assert.deepEqual(await selectReadiness(fixture("workflow_run",opts)),{tier:"prod",commit:merge});
  assert.deepEqual(await selectReadiness(fixture("workflow_run",{...opts,run:{event:"pull_request",head_sha:merge}})),{tier:"prod",commit:merge});
  await assert.rejects(selectReadiness(fixture("workflow_run",{...opts,current:{run_attempt:3}})),/attempt changed/);
  await assert.rejects(selectReadiness(fixture("workflow_run",{...opts,pull:{merged:false}})),/exact merged/);
  await assert.rejects(selectReadiness(fixture("workflow_run",{...opts,ancestry:"diverged"})),/reviewed main/);
});
test("fork, wrong workflow, failed and no-op signals never authorize Azure inspection",async()=>{
  for(const run of [{head_repository:{full_name:"foreign/repo"}},{path:"other.yml"},{conclusion:"failure"},{event:"schedule"},{run_attempt:0}]){
    assert.equal(await selectReadiness(fixture("workflow_run",{run})),null);
  }
});

test("current-main manual redeploy needs exact successful tier acceptance and immutable source",async()=>{
 for(const [tier,job,step] of [
  ["test","Redeploy reviewed TEST and verify before optional OAuth invalidation","Run verified current-main TEST integration"],
  ["prod","Redeploy reviewed PROD and verify before optional OAuth invalidation","Run production read-only integration tests"],
 ]){
  const opts={run:{event:"workflow_dispatch",head_branch:"main"},jobs:[
    {name:"Validate reviewed current-main redeployment source",conclusion:"success"},
    {name:job,conclusion:"success",steps:[{name:step,status:"completed",conclusion:"success"}]}
  ]};
  assert.deepEqual(await selectReadiness(fixture("workflow_run",opts)),{tier,commit:head});
  await assert.rejects(selectReadiness(fixture("workflow_run",{...opts,current:{run_attempt:3}})),/Manual deployment attempt changed/);
  await assert.rejects(selectReadiness(fixture("workflow_run",{...opts,ancestry:"diverged"})),/reviewed main/);
  assert.equal(await selectReadiness(fixture("workflow_run",{...opts,jobs:[opts.jobs[0]]})),null);
  assert.equal(await selectReadiness(fixture("workflow_run",{...opts,run:{event:"workflow_dispatch",head_branch:"feature/other"}})),null);
 }
});
