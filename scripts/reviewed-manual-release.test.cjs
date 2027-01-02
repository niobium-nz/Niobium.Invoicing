const test=require("node:test");
const assert=require("node:assert/strict");
const {verifyManualRelease}=require("./reviewed-manual-release.cjs");
const full="niobium-nz/Niobium.Invoicing";
const sha="a".repeat(40),head="b".repeat(40),old="c".repeat(40),tree="d".repeat(40);
const data=x=>async()=>({data:x});
function fixture(opts={}){
  const pr={merged:true,number:1,merge_commit_sha:sha,base:{ref:"main",repo:{full_name:full}},
    head:{sha:head,repo:{full_name:full}},user:{login:'author',id:42,type:'User'},...opts.pr};
  const jobs=["Build and local tests","Verify deployment source on reviewed main",
    "Publish the approved TEST revision","Deploy test and run integration","Verify trusted deployed integration"]
    .map(name=>({name,conclusion:"success",steps:name.startsWith("Deploy test")?
      [{name:"Run deployed integration tests",status:"completed",conclusion:"success"}]:
      name.startsWith("Verify trusted")?[{name:"Run trusted deployed integration tests at "+old,status:"completed",conclusion:"success"}]:[]}));
  const rest={repos:{getBranch:data({commit:{sha:opts.main??sha}}),
      getCommit:async({ref})=>({data:{parents:[{sha:old}],commit:{tree:{sha:ref===head?(opts.tree??tree):tree}}}}),
      listPullRequestsAssociatedWithCommit:async()=>[pr],
      getCombinedStatusForRef:data({statuses:opts.statuses??[{context:"Test deployment verified",state:"success",target_url:"https://github.com/"+full+"/actions/runs/123"}]})},
    pulls:{get:data(pr),listReviews:async()=>opts.reviews??(opts.approved===false?[]:[{id:1,user:{login:'5he11',id:965517,type:'User'},state:'APPROVED',commit_id:head}])},
    actions:{getWorkflowRun:data({id:123,head_sha:head,head_repository:{full_name:full},path:".github/workflows/azure-deploy.yml",
      event:"push",conclusion:"success",run_attempt:2,...opts.run}),
      listJobsForWorkflowRunAttempt:async()=>opts.jobs??jobs}};
  return {github:{rest,paginate:async(fn,args)=>fn(args)},
    context:{repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},eventName:"workflow_dispatch",sha,ref:opts.ref??"refs/heads/main",
      payload:{inputs:{environment:opts.tier??"test",revoke_incompatible_sessions:opts.revoke??"false"}}},
    terminal:async input=>{assert.equal(input.currentMain,sha);assert.equal(input.candidate,head);assert.equal(input.expectedMain,old);
      const rows=opts.statuses??[{context:"Identity trigger-only TEST deployment verified",state:"success"}];
      if(rows.length!==1||rows[0].context!=="Identity trigger-only TEST deployment verified"||rows[0].state!=="success")throw Error("Missing exact v2 terminal receipt.");
      return {run:123,attempt:2,baseline:old};},
    workflowRef:opts.workflowRef??full+"/.github/workflows/azure-deploy.yml@refs/heads/main"};
}
test("normal manual deployment defaults no revocation; destructive selection refuses unverified client",async()=>{
  assert.deepEqual(await verifyManualRelease(fixture()),{tier:"test",revoke:false,commit:sha,baseline:old,testedHead:head,run:123,attempt:2});
  assert.equal((await verifyManualRelease(fixture({tier:"prod"}))).revoke,false);
  for(const tier of ["test","prod"])await assert.rejects(verifyManualRelease(fixture({tier,revoke:"true"})),/Reconnect readiness unverified/);
});
test("never accept arbitrary branch, workflow, unknown environment or changed main",async()=>{
  for(const opts of [{ref:"refs/heads/feature"},{workflowRef:"other"},{main:old},{tier:"other"},{revoke:"unknown"}])
    await assert.rejects(verifyManualRelease(fixture(opts)));
});
test("exact merged reviewed tree and real independent test proof are required",async()=>{
  for(const opts of [{approved:false},{reviews:[{id:1,user:{login:'other-writer',id:8765,type:'User'},state:'APPROVED',commit_id:head}]},{pr:{merged:false}},{tree:old},{statuses:[]},{statuses:[{context:"Test deployment verified",state:"success"}]},
                     {run:{head_sha:old}},{jobs:[]}])
    await assert.rejects(verifyManualRelease(fixture(opts)));
});

test("both tier guards reject stale main and missing opt-in provenance, without requiring proof on defaults",async()=>{
  const fs=require("node:fs"),path=require("node:path");
  const stage=path.join(__dirname,"../.github/reviewed-pipelines/azure-deploy.yml");
  const active=path.join(__dirname,"../.github/workflows/azure-deploy.yml");
  const workflow=fs.readFileSync(fs.existsSync(stage)?stage:active,"utf8");
  const guard=workflow.match(/- &manual_release_guard\n[\s\S]*?script: \|\n([\s\S]*?)(?=\n      - )/);
  assert.ok(guard,"manual release proof guard is installed");
  const code=guard[1].split("\n").map(line=>line.replace(/^ {12}/,"")).join("\n");
  const run=new Function("github","context","process","return (async()=>{"+code+"})()");
  const common={REVIEWED_MANUAL_SOURCE:sha,REVIEWED_MANUAL_BASELINE:old,REVIEWED_MANUAL_REVOKE:"false"};
  const selected={...common,REVIEWED_MANUAL_REVOKE:"true",
    REVIEWED_MANUAL_CLASSIFICATION:"breaking",REVIEWED_MANUAL_REPORT:"a".repeat(64)};
  const invoke=(env,current=sha)=>run({rest:{repos:{getBranch:async()=>({data:{commit:{sha:current}}})}}},{repo:{},sha},{env});
  await invoke(common);await invoke(selected);
  for(const [env,current] of [[{...selected,REVIEWED_MANUAL_REPORT:""},sha],
      [{...selected,REVIEWED_MANUAL_CLASSIFICATION:"unknown"},sha],
      [{...selected,REVIEWED_MANUAL_BASELINE:sha},sha],
      [{...selected,REVIEWED_MANUAL_SOURCE:head},sha],[common,head]])
    await assert.rejects(invoke(env,current));
});
