const test=require("node:test");
const assert=require("node:assert/strict");
const {selectRollback,acceptedRelease,observedSource}=require("./rollback-source.cjs");
const full="niobium-nz/Niobium.Invoicing";
const main="a".repeat(40),head="b".repeat(40),merge="c".repeat(40),baseline="d".repeat(40),other="e".repeat(40);
const ownerRepo={full_name:full};
const currentId=123,targetId=456;
const targetArtifact=777,currentArtifact=888;
const fixtureTree="f".repeat(40);
const step=name=>({name,status:"completed",conclusion:"success"});
const job=(name,steps=[],conclusion="success")=>({name,status:"completed",conclusion,steps:steps.map(step)});
function fixture(opts={}){
 const tier=opts.tier??"test",mode=opts.mode??"check";
 const selectedRun=opts.selectedRun??targetId;
 const source=tier==="test"?head:merge;
 const run=(id)=>({id,run_attempt:2,path:".github/workflows/azure-deploy.yml",status:"completed",conclusion:"success",
   head_sha:head,head_repository:ownerRepo,event:tier==="test"?"push":"pull_request",head_branch:"feature/test",
   ...(id===targetId?opts.targetRun:opts.currentRun)});
 const pubName=tier==="test"?"Publish the approved TEST revision":"Deploy production and run read-only integration";
 const upload="Upload package custody digest receipt ("+tier+")";
 const admission="Recheck the TEST run and publisher before loading candidate code or signing in to Azure";
 const comparisons=[];
 const jobs=(id)=>tier==="test"?[
   job("Build and local tests"),job("Verify deployment source on reviewed main"),job(pubName,opts.missingAdmission?[upload]:[admission,upload]),
   job("Deploy test and run integration",["Run deployed integration tests"]),
   job("Verify trusted deployed integration",["Run trusted deployed integration tests at "+baseline]),
 ]:[job(pubName,[upload,"Run production read-only integration tests"])];
 const pr={merged:true,head:{sha:head,repo:ownerRepo},base:{ref:"main",repo:ownerRepo},merge_commit_sha:merge,number:9,user:{login:'author',id:42,type:'User'}};
 const github={rest:{
   repos:{
     getBranch:async()=>({data:{commit:{sha:opts.main??main}}}),
     compareCommits:async()=>({data:{status:opts.ancestry??"ahead"}}),
     listPullRequestsAssociatedWithCommit:async()=>[pr],
     getContent:async({ref,path})=>{comparisons.push({ref,path});return {data:{type:"file",sha:opts.badBlob===path&&ref===head?other:fixtureTree}};},
     getCommit:async({ref})=>({data:{commit:{tree:{sha:ref===head&&opts.badTree?other:fixtureTree}}}}),
     getCombinedStatusForRef:async()=>({data:{statuses:opts.noStatus?[]:[{
       context:"Test deployment verified",state:"success",target_url:"https://github.com/"+full+"/actions/runs/"+selectedRun}]}}),
   },
   pulls:{
     get:async()=>({data:pr}),
     listReviews:async()=>opts.reviews??(opts.noReview?[]:[{id:1,user:{login:'5he11',id:965517,type:'User'},state:'APPROVED',commit_id:head}]),
   },
   actions:{
     getWorkflowRun:async({run_id})=>({data:run(run_id)}),
     getWorkflowRunAttempt:async({run_id,attempt_number})=>({data:{...run(run_id),run_attempt:attempt_number}}),
     listJobsForWorkflowRunAttempt:async({run_id})=>opts.jobs?.(run_id)??jobs(run_id),
     listWorkflowRunArtifacts:async({run_id})=>[{
       name:"release-custody-"+tier+"-"+run_id+"-2",id:run_id===targetId?targetArtifact:currentArtifact,
       expired:opts.expired===true&&run_id===targetId,size_in_bytes:2048,digest:"sha256:"+"1".repeat(64),
     }],
   },
 },paginate:async(fn,args)=>fn(args)};
 const context={repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},ref:"refs/heads/main",sha:main,eventName:"workflow_dispatch",
   payload:{inputs:{environment:tier,action:mode,release_run:String(selectedRun)}}};
 const observe=async()=>({source,publisher:tier==="test"?baseline:merge,run:currentId,attempt:2,...opts.observed});
 return {github,context,observe,comparisons,terminal:async input=>{if(opts.noStatus||opts.oldStatus)throw Error("Missing exact v2 terminal receipt.");return {issuer:"steady",baseline,main,run:input.expectedRun};}};
}

test("selects exact reviewed prior TEST and current immutable run without an owner-supplied current revision",async()=>{
 const f=fixture();
 const result=await selectRollback(f);
 assert.equal(result.tier,"test");
 assert.equal(result.action,"check");
 assert.equal(result.current.run,currentId);
 assert.equal(result.target.run,targetId);
 assert.equal(result.target.publisher,baseline);
 assert.equal(result.target.artifact,targetArtifact);
 assert.equal(result.current.artifact,currentArtifact);
 for(const path of [".github/workflows/azure-deploy.yml","scripts/deployment_identity.py","scripts/test-publisher.cjs","scripts/release_custody.py","scripts/release-package-metadata.cs"]){
   assert.equal(f.comparisons.filter(x=>x.path===path&&x.ref===head).length,2);
   assert.equal(f.comparisons.filter(x=>x.path===path&&x.ref===baseline).length,2);
 }
});
test("selects the same reviewed current package as an idempotent rollback target",async()=>{
 const result=await selectRollback(fixture({mode:"rollback",selectedRun:currentId}));
 assert.equal(result.tier,"test");
 assert.equal(result.action,"rollback");
 assert.equal(result.current.run,currentId);
 assert.equal(result.target.run,currentId);
 assert.equal(result.target.artifact,currentArtifact);
 for(const field of ["tier","source","publisher","run","attempt","artifact","digest"])
   assert.equal(result.current[field],result.target[field]);
});
test("current failed acceptance remains identifiable but cannot be used as a rollback target",async()=>{
 const f=fixture({currentRun:{conclusion:"failure"}});
 assert.equal((await selectRollback(f)).current.run,currentId);
 await assert.rejects(acceptedRelease(f.github,f.context.repo,currentId,"test",main));
});
test("PROD source uses the approved exact merge rather than the feature head",async()=>{
 const f=fixture({tier:"prod"});
 const result=await selectRollback(f);
 assert.equal(result.current.source,merge);
 assert.equal(result.target.source,merge);
 assert.equal(result.target.publisher,merge);
});
test("rejects expired receipt, unreviewed target, changed merge tree, absent protected status or wrong source",async()=>{
 for(const options of [{expired:true},{noReview:true},{badTree:true},{noStatus:true},{oldStatus:true},{observed:{source:other}},
   {targetRun:{event:"workflow_dispatch",head_branch:"feature-not-main"}},{main:other},{ancestry:"behind"}])
   await assert.rejects(selectRollback(fixture(options)));
});
test("rejects incomplete publisher receipt and conflicting run identity",async()=>{
 const f=fixture({jobs:id=>id===targetId?[job("Build and local tests"),job("Verify deployment source on reviewed main"),
     job("Publish the approved TEST revision"),job("Deploy test and run integration",["Run deployed integration tests"]),
     job("Verify trusted deployed integration",["Run trusted deployed integration tests at "+baseline])]:undefined});
 await assert.rejects(selectRollback(f));
 await assert.rejects(selectRollback(fixture({targetRun:{id:999}})));
});

test("historical green jobs cannot certify changed publisher or custody helper and untrusted branch",async()=>{
 for(const path of [".github/workflows/azure-deploy.yml","scripts/deployment_identity.py","scripts/test-publisher.cjs","scripts/release_custody.py","scripts/release-package-metadata.cs"])
   await assert.rejects(selectRollback(fixture({badBlob:path})));
 await assert.rejects(selectRollback(fixture({missingAdmission:true})));
 await assert.rejects(selectRollback(fixture({targetRun:{head_branch:"unexpected/feature"}})));
 await assert.rejects(selectRollback(fixture({observed:{publisher:other}})));
});

test("another write collaborator's review does not admit the historical release",async()=>{
 const f=fixture({reviews:[{id:1,user:{login:'other-writer',id:8765,type:'User'},state:'APPROVED',commit_id:head}]});
 await assert.rejects(selectRollback(f));
});


test("read-only native current selection refuses every marked or ambiguous historical health shape",async()=>{
 const url="https://test.api.invoicing.niobium.co.nz/health";
 const known={status:"ready",commit:head,billeeWireVersion:2,privatePersistenceVersion:1,mcpOAuthChallengeVersion:1,releasePublisher:baseline,releaseRun:"123",releaseAttempt:"2"};
 const response=raw=>async requested=>{assert.equal(requested,url);return {status:200,url,headers:new Headers({"content-type":"application/json"}),body:new Response(raw).body};};
 assert.deepEqual(await observedSource("test",response(JSON.stringify(known))),{source:head,publisher:baseline,run:123,attempt:2});
 for(const marker of [null,"2","1","unknown",2,1,false,[]])
   await assert.rejects(observedSource("test",response(JSON.stringify({...known,invoiceIdAdmissionContract:marker}))),/Historical predecessor only/);
 for(const [field,value] of [["InvoiceIdAdmissionContract","2"],["INVOICEIDADMISSIONCONTRACT",null],["ReleasePublisher",baseline],["BilleeWireVersion",2]])
   await assert.rejects(observedSource("test",response(JSON.stringify({...known,[field]:value}))),/Historical predecessor only/);
 const clean=JSON.stringify(known);
 for(const value of ["2.0","2e0","true",'"2"'])
   await assert.rejects(observedSource("test",response(clean.replace('"billeeWireVersion":2','"billeeWireVersion":'+value))),/Invalid running release/);
 await assert.rejects(observedSource("test",response(JSON.stringify({...known,releaseAttempt:"12345"}))),/no exact immutable custody/);
 await assert.rejects(observedSource("test",response(clean.slice(0,-1)+',"releaseRun":"123"}')),/Ambiguous running release/);
 await assert.rejects(observedSource("test",response(clean.slice(0,-1)+',"\\u0072eleaseRun":"123"}')),/Ambiguous running release/);
 await assert.rejects(observedSource("test",response(clean.slice(0,-1)+',"nested":{"x":1,"x":2}}')),/Ambiguous running release/);
 await assert.rejects(observedSource("dev",response(clean)),/Unknown reviewed rollback tier/);
});
