const test=require("node:test");
const assert=require("node:assert/strict");
const {selectRecovery,previousRecovery,pendingRecovery}=require("./recovery-source.cjs");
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
    terminal:async input=>{assert.equal(input.currentMain,main);assert.equal(input.candidate,deployed);
      const rows=changes.statuses??[{context:"Identity trigger-only TEST deployment verified",state:"success"}];
      if(rows.length!==1||rows[0].context!=="Identity trigger-only TEST deployment verified"||rows[0].state!=="success"||
        (input.expectedRun!==null&&input.expectedRun!==123)||changes.jobs?.length===0||changes.ancestry==="diverged")throw Error("Missing exact protected TEST v2 terminal receipt.");
      return {run:123,attempt:1,baseline:trusted};},
    testedRun:async(...args)=>{calls.push(["tested",...args.slice(3)]);return {run_attempt:changes.testedAttempt??1};}};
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
    "Remove the published rehearsal fixture"]).map(name=>typeof name==="string"?{name,status:"completed",conclusion:"success"}:name);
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

test("previous completed receipt permits only a report-only failure after the exact successful aged TEST chain",async()=>{
  const jobs=["Verify recovery selection and report contract without Azure",
    "Locate a bounded uncleaned original synthetic capture","Verify the TEST deployment record",
    "Capture the owned TEST invoice","Age the private TEST capture without Azure access",
    "Restore and verify the aged TEST copy","Reconcile and remove only the proven owned rehearsal fixture",
    {name:"Reconcile retained TEST rehearsal fixture",status:"completed",conclusion:"skipped"},
    {name:"Report recovery evidence status",status:"completed",conclusion:"failure"}];
  const run={conclusion:"failure"};
  assert.deepEqual(await previousRecovery(past({run,jobs})),{runId:234,artifactId:98,commit:deployed});
  assert.equal(await previousRecovery(past({run,jobs:jobs.filter(j=>j!=="Age the private TEST capture without Azure access")})),null);
  assert.equal(await previousRecovery(past({run,jobs:[...jobs,{name:"extra",status:"completed",conclusion:"failure"}]})),null);
  assert.equal(await previousRecovery(past({run,jobs:jobs.map(j=>j==="Restore and verify the aged TEST copy"?
    {name:j,status:"completed",conclusion:"cancelled"}:j)})),null);
  assert.equal(await previousRecovery(past({run,jobs,artifact:{expired:true}})),null);
});

test("scheduled capture selects the actual running verified TEST release", async()=>{
  const f=fixture({event:"schedule"});
  f.context.payload={schedule:"47 14 * * 0"};
  assert.deepEqual(await selectRecovery(f),{commit:deployed,harness:main,runId:123});
});

function pending(options={}) {
  const old={id:234,status:"completed",conclusion:"cancelled",path:".github/workflows/invoice-recovery-rehearsal.yml",
    head_repository:{full_name:full},head_branch:"main",event:"workflow_dispatch",run_attempt:1,head_sha:trusted,
    created_at:"2026-12-23T01:00:00Z",...options.run};
  const marker={...old,id:345,event:"schedule",run_attempt:1,conclusion:"success",
    created_at:"2026-12-24T01:00:00Z"};
  const steps=names=>names.map(name=>({name,status:"completed",conclusion:"success",started_at:"2026-12-23T01:02:00Z"}));
  const capture={name:"Capture the owned TEST invoice",status:"completed",conclusion:"success",
    steps:steps(["Capture a private recovery copy and handoff","Record the verified cutoff time"]),...options.capture};
  const cleanup={name:"Reconcile and remove only the proven owned rehearsal fixture",status:"completed",conclusion:"success"};
  const reconciliation={name:"Reconcile retained TEST rehearsal fixture",status:"completed",conclusion:"success",
    steps:steps(["Authenticate the exact original capture receipt","Verify and clean only the exact original owned TEST fixture","Record exact successful reconciliation"])};
  const artifact={id:98,name:"test-recovery-capture-"+old.id+"-1",expired:false,size_in_bytes:440,
    digest:"sha256:"+"d".repeat(64),...options.artifact};
  const proof={id:99,name:"test-recovery-reconciled-234-1-1",expired:false,size_in_bytes:320,digest:"sha256:"+"f".repeat(64)};
  const calls=[];
  const jobs=options.jobs??[capture];
  const data=v=>async()=>({data:v});
  const github={rest:{repos:{getBranch:data({commit:{sha:options.main??main}}),compareCommits:data({status:options.ancestry??"ahead"})},
    actions:{listWorkflowRuns:data({workflow_runs:options.list??(options.reconciled?[old,marker]:[old])}),
      getWorkflowRun:async({run_id})=>({data:run_id===old.id?old:marker}),
      getWorkflowRunAttempt:async({run_id,attempt_number})=>({data:{...(run_id===old.id?old:marker),run_attempt:attempt_number}}),
      listJobsForWorkflowRunAttempt:async({run_id,attempt_number})=>{
        calls.push([run_id,attempt_number]);
        return run_id===old.id?(options.attemptJobs?.[attempt_number]??(options.cleaned?[...jobs,cleanup]:jobs)):
          (options.reconcileJobs??[reconciliation]);},
      listWorkflowRunArtifacts:async({run_id})=>run_id===old.id?(options.artifacts??[artifact]):[proof]}},
    paginate:async(fn,args)=>fn(args)};
  const context={repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},ref:"refs/heads/main",sha:main,
    runId:456,eventName:options.event??"schedule",payload:{inputs:{mode:options.mode??"reconcile",capture_run:options.input??""}}};
  return {github,context,calls};
}
test("cancelled original with an exact successful capture receipt is reconciled",async()=>{
  const f=pending();
  assert.deepEqual(await pendingRecovery(f),{status:"pending",runId:234,attempt:1,artifactId:98,digest:"d".repeat(64),receiptSource:"public",harness:trusted,original:"234-1"});
});
test("a cleaned original attempt or exact later successful reconciliation is not repeated",async()=>{
  assert.deepEqual(await pendingRecovery(pending({cleaned:true})),{status:"none"});
  assert.deepEqual(await pendingRecovery(pending({reconciled:true})),{status:"none"});
  assert.equal((await pendingRecovery(pending({reconciled:true,reconcileJobs:[]}))).status,"pending");
});
test("only authenticated unexpired original receipt and completed capture and cutoff stages are eligible",async()=>{
  for(const opts of [{artifacts:[]},{artifact:{expired:true}},{artifact:{digest:"bad"}},{artifact:{size_in_bytes:16385}},
    {capture:{steps:[{name:"Capture a private recovery copy and handoff",status:"completed",conclusion:"success"}]}}]){
    assert.deepEqual(await pendingRecovery(pending(opts)),{status:"unverified_capture",run:"234-1",original:"234-1"});
  }
  assert.deepEqual(await pendingRecovery(pending({capture:{steps:[]}})),{status:"none"});
});
test("cross-repository, non-main and divergent commits cannot admit a cleanup",async()=>{
  for(const opts of [{run:{head_branch:"feature"}},{run:{head_repository:{full_name:"other/repo"}}},{ancestry:"diverged"}]){
    assert.deepEqual(await pendingRecovery(pending(opts)),{status:"none"});
  }
  await assert.rejects(pendingRecovery(pending({main:trusted})),/Reviewed main changed/);
});
test("an older exact attempt may be explicitly rescued only in cleanup mode",async()=>{
  const f=pending({event:"workflow_dispatch",input:"234-1",mode:"reconcile",list:[],run:{run_attempt:7}});
  assert.equal((await pendingRecovery(f)).attempt,1);
  assert.deepEqual(f.calls,[[234,1]]);
  await assert.rejects(pendingRecovery(pending({event:"workflow_dispatch",input:"234",mode:"run"})),/only for cleanup/);
  await assert.rejects(pendingRecovery(pending({event:"workflow_dispatch",input:"234-9"})),/does not exist/);
});
test("a later rerun cannot hide a previously retained original attempt",async()=>{
  const f=pending({run:{run_attempt:2},attemptJobs:{2:[],1:[{name:"Capture the owned TEST invoice",status:"completed",steps:[
    {name:"Capture a private recovery copy and handoff",status:"completed",conclusion:"success"},
    {name:"Record the verified cutoff time",status:"completed",conclusion:"success"}
  ]}]}});
  assert.equal((await pendingRecovery(f)).attempt,1);
});

test("durable original cannot silently age out of the bounded history", async()=>{
  const original=pending({list:[],artifacts:[]});
  assert.deepEqual(await pendingRecovery({...original,knownCapture:"234-1"}),
    {status:"unverified_capture",run:"234-1",original:"234-1"});
  const absent=pending({list:[],run:{head_branch:"feature"}});
  assert.deepEqual(await pendingRecovery({...absent,knownCapture:"234-1"}),
    {status:"unverified_capture",run:"234-1",original:"234-1"});
  const missing=pending({list:[],artifacts:[]});
  missing.github.rest.actions.getWorkflowRun=async()=>{throw new Error("original no longer available");};
  assert.equal((await pendingRecovery({...missing,knownCapture:"234-1"})).status,"unverified_capture");
});
test("durable terminal proof prevents repeating historical cleanup even if marker aged out",async()=>{
  const f=pending({list:[],event:"workflow_dispatch",mode:"reconcile",input:"234-1"});
  assert.deepEqual(await pendingRecovery({...f,isComplete:async key=>key==="234-1"}),{status:"none"});
  const current=pending({list:[],cleaned:true});
  assert.deepEqual(await pendingRecovery({...current,knownCapture:"234-1"}),{status:"closed",original:"234-1"});
});
test("known durable admission permits retirement only on explicit skipped capture, not missing steps",async()=>{
  const noCapture=pending({capture:{steps:[]}});
  assert.equal((await pendingRecovery({...noCapture,knownCapture:"234-1"})).status,"unverified_capture");
  const skipped=pending({capture:{steps:[
    {name:"Claim exact durable synthetic recovery admission",status:"completed",conclusion:"success"},
    {name:"Capture a private recovery copy and handoff",status:"completed",conclusion:"skipped",started_at:"2026-12-23T01:02:00Z"}
  ]}});
  assert.deepEqual(await pendingRecovery({...skipped,knownCapture:"234-1"}),{status:"closed",original:"234-1"});
  const lostAcknowledgement=pending({capture:{steps:[
    {name:"Claim exact durable synthetic recovery admission",status:"completed",conclusion:"failure"},
    {name:"Capture a private recovery copy and handoff",status:"completed",conclusion:"skipped"}
  ]}});
  assert.deepEqual(await pendingRecovery({...lostAcknowledgement,knownCapture:"234-1"}),{status:"closed",original:"234-1"});
  const ambiguous=pending({capture:{steps:[
    {name:"Claim exact durable synthetic recovery admission",status:"completed",conclusion:"failure"},
    {name:"Capture a private recovery copy and handoff",status:"queued",conclusion:"skipped"}
  ]}});
  assert.equal((await pendingRecovery({...ambiguous,knownCapture:"234-1"})).status,"unverified_capture");
});
test("active original takes precedence over a request to rescue unrelated history",async()=>{
  const f=pending({event:"workflow_dispatch",input:"999-1"});
  await assert.rejects(pendingRecovery({...f,knownCapture:"234-1"}),/Resolve the existing durable original/);
  await assert.rejects(pendingRecovery({...f,knownCapture:"bad"}),/Invalid durable/);
});
test("a previous completed attempt of the current rerun can be reconciled but never the current active attempt",async()=>{
  const f=pending({list:[],run:{id:456,run_attempt:1}});
  assert.equal((await pendingRecovery({...f,knownCapture:"456-1",currentAttempt:2})).status,"pending");
  assert.equal((await pendingRecovery({...f,knownCapture:"456-1",currentAttempt:1})).status,"unverified_capture");
});

const goodSealSteps = (conclusion="success")=>[
  {name:"Capture a private recovery copy and handoff",status:"completed",conclusion:"success"},
  {name:"Record the verified cutoff time",status:"completed",conclusion:"success"},
  {name:"Seal exact private capture receipt",status:"completed",conclusion,started_at:"2026-12-23T01:03:00Z"}
];
test("exact sealed original can be reconciled after public artifact expiry, missing upload or lost seal acknowledgement",async()=>{
  for(const conclusion of ["success","failure","cancelled"]) {
    const f=pending({list:[],artifacts:[],capture:{conclusion:"failure",steps:goodSealSteps(conclusion)}});
    f.github.rest.actions.listWorkflowRunArtifacts=async()=>{throw new Error("public artifact must not be needed for private seal");};
    assert.deepEqual(await pendingRecovery({...f,knownCapture:"234-1",knownSealed:true}),
      {status:"pending",runId:234,attempt:1,receiptSource:"private",harness:trusted,original:"234-1"});
  }
});
test("private seal never bypasses original trusted completed capture and cutoff, unique actual seal step or ancestry",async()=>{
  const valid=goodSealSteps();
  const invalid=[
    valid.slice(0,2),
    [valid[0],valid[1],{...valid[2],conclusion:"skipped"}],
    [valid[0],valid[1],{...valid[2],started_at:null}],
    [valid[0],valid[1],{...valid[2],status:"in_progress",conclusion:null}],
    [valid[0],{...valid[1],conclusion:"failure"},valid[2]],
    [{...valid[0],conclusion:"failure"},valid[1],valid[2]],
    [...valid,valid[2]]
  ];
  for(const steps of invalid) {
    const f=pending({capture:{steps},artifacts:[]});
    assert.deepEqual(await pendingRecovery({...f,knownCapture:"234-1",knownSealed:true}),
      {status:"unverified_capture",run:"234-1",original:"234-1"});
  }
  const divergent=pending({ancestry:"diverged",capture:{steps:valid}});
  assert.equal((await pendingRecovery({...divergent,knownCapture:"234-1",knownSealed:true})).status,"unverified_capture");
  const f=pending({capture:{steps:valid}});
  await assert.rejects(pendingRecovery({...f,knownSealed:true}),/exact active original/);
  await assert.rejects(pendingRecovery({...f,knownCapture:"234-1",knownSealed:"true"}),/Invalid private/);
});
test("private seal never re-admits already verified cleanup or a different original",async()=>{
  const f=pending({cleaned:true,capture:{steps:goodSealSteps()}});
  assert.deepEqual(await pendingRecovery({...f,knownCapture:"234-1",knownSealed:true}),
    {status:"closed",original:"234-1"});
  const different=pending({event:"workflow_dispatch",input:"999-1"});
  await assert.rejects(pendingRecovery({...different,knownCapture:"234-1",knownSealed:true}),/Resolve the existing durable original/);
});

test("failed uncommitted private seal can use authenticated public cutoff receipt",async()=>{
  const f=pending({capture:{conclusion:"failure",steps:goodSealSteps("failure")}});
  assert.deepEqual(await pendingRecovery({...f,knownCapture:"234-1",knownSealed:false}),
    {status:"pending",runId:234,attempt:1,artifactId:98,digest:"d".repeat(64),receiptSource:"public",harness:trusted,original:"234-1"});
  const missing=pending({capture:{conclusion:"failure",steps:goodSealSteps("failure")},artifacts:[]});
  assert.equal((await pendingRecovery({...missing,knownCapture:"234-1",knownSealed:false})).status,"unverified_capture");
});

test("workflow retains cutoff receipt after failed seal without accepting failed capture",()=>{
  const {readFileSync}=require("node:fs");
  const {join}=require("node:path");
  const yaml=readFileSync(join(__dirname,"../.github/workflows/invoice-recovery-rehearsal.yml"),"utf8");
  const capture=yaml.slice(yaml.indexOf("\n  capture:"),yaml.indexOf("\n  age-wait:"));
  const seal=capture.indexOf("name: Seal exact private capture receipt");
  const fallback=capture.indexOf("name: test-recovery-capture-");
  assert.ok(seal>=0&&fallback>seal);
  assert.match(capture.slice(seal,fallback),/if:\s+\$\{\{\s*!cancelled\(\) && steps\.cutoff\.outcome == 'success'\s*\}\}/);
  assert.doesNotMatch(capture.slice(seal,fallback),/continue-on-error:\s*true/);
});

// GitHub applies an implicit success() to jobs without a status-check
// function, so an optional skipped ancestor can skip a valid selected path.
test("recovery continuation depends on successful direct prerequisites, not the optional skipped reconciliation",()=>{
  const {readFileSync}=require("node:fs");
  const {join}=require("node:path");
  const yaml=readFileSync(join(__dirname,"../.github/workflows/invoice-recovery-rehearsal.yml"),"utf8");
  const stages={
    capture:["age-wait","select","needs.select.result == 'success'"],
    "age-wait":["restore","capture","needs.capture.result == 'success'"],
    restore:["cleanup","[select, capture, age-wait]","needs.select.result == 'success' && needs.capture.result == 'success' && needs.age-wait.result == 'success'"]
  };
  for(const [name,[next,needs,condition]] of Object.entries(stages)){
    const job=yaml.slice(yaml.indexOf("\n  "+name+":"),yaml.indexOf("\n  "+next+":"));
    assert.ok(job.includes("    needs: "+needs+"\n"),name);
    assert.ok(job.includes("    if: ${{ !cancelled() && "+condition+" }}\n"),name);
  }
});

test("exact artifact-id downloads flatten the single receipt into report input directories",()=>{
  const {readFileSync}=require("node:fs"), {join}=require("node:path");
  const yaml=readFileSync(join(__dirname,"../.github/workflows/invoice-recovery-rehearsal.yml"),"utf8");
  assert.match(yaml,/artifact-ids: \$\{\{ needs\.restore\.outputs\.artifactId \}\}[\s\S]*?path: \$\{\{ runner\.temp \}\}\/current-recovery\n\s+merge-multiple: true/);
  assert.match(yaml,/artifact-ids: \$\{\{ steps\.previous\.outputs\.artifactId \}\}[\s\S]*?path: \$\{\{ runner\.temp \}\}\/previous-recovery\n\s+merge-multiple: true/);
});

 test('different downstream attempt cannot admit recovery from historical receipt',async()=>{
  await assert.rejects(selectRecovery(fixture({testedAttempt:2})),/TEST attempt was superseded/);
 });
