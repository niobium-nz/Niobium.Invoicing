// Select exact existing release custody evidence. No Azure identity, source
// package, or triggered feature code is loaded here.
const {approvedHead,authenticatePipeline,PIPELINE_FILES}=require("./delivery-policy.cjs");
const full="niobium-nz/Niobium.Invoicing";
const path=".github/workflows/azure-deploy.yml";
const SHA=/^[a-f0-9]{40}$/;
const DIGEST=/^sha256:[a-f0-9]{64}$/;
const integer=value=>Number.isSafeInteger(value)&&value>0;
const prefix="https://github.com/"+full+"/actions/runs/";
const sameRepo=repo=>repo?.full_name===full;
const names={
 test:{publish:"Publish the approved TEST revision", verify:"Deploy test and run integration",
       trusted:"Verify trusted deployed integration", manual:"Redeploy reviewed TEST and verify before optional OAuth invalidation",
       manualStep:"Run verified current-main TEST integration"},
 prod:{publish:"Deploy production and run read-only integration", manual:"Redeploy reviewed PROD and verify before optional OAuth invalidation",
       manualStep:"Run production read-only integration tests"},
};

function exactJob(jobs,name,requireSuccess=true) {
 const result=jobs.filter(job=>job.name===name&&job.status==="completed"&&(!requireSuccess||job.conclusion==="success"));
 if(result.length!==1)throw new Error("Missing exact successful deployment job: "+name);
 return result[0];
}
function exactStep(job,name) {
 if(job.steps?.filter(step=>step.name===name&&step.status==="completed"&&step.conclusion==="success").length!==1)
   throw new Error("Missing exact successful deployment step: "+name);
}
async function ancestor(github,repo,base,head) {
 if(!SHA.test(base)||!SHA.test(head))throw new Error("Expected exact Git source.");
 const {data}=await github.rest.repos.compareCommits({...repo,base,head});
 if(!["identical","ahead"].includes(data.status))throw new Error("Release source is not on the reviewed ancestry.");
}
async function mergedProof(github,repo,sha,main) {
 const associated=await github.paginate(github.rest.repos.listPullRequestsAssociatedWithCommit,
    {...repo,commit_sha:sha,per_page:100});
 const candidates=[];
 for(const number of [...new Set(associated.map(p=>p.number))]) {
   const {data:pr}=await github.rest.pulls.get({...repo,pull_number:number});
   if(pr.merged&&pr.base.ref==="main"&&sameRepo(pr.base.repo)&&sameRepo(pr.head.repo)&&
      SHA.test(pr.head.sha)&&SHA.test(pr.merge_commit_sha)&&[pr.head.sha,pr.merge_commit_sha].includes(sha))
     candidates.push(pr);
 }
 if(candidates.length!==1)throw new Error("Cannot establish one exact reviewed merge for the selected release.");
 const pr=candidates[0];
 await ancestor(github,repo,pr.merge_commit_sha,main);
 const [merged,head,reviews]=await Promise.all([
   github.rest.repos.getCommit({...repo,ref:pr.merge_commit_sha}),
   github.rest.repos.getCommit({...repo,ref:pr.head.sha}),
   github.paginate(github.rest.pulls.listReviews,{...repo,pull_number:pr.number,per_page:100}),
 ]);
 if(merged.data.commit.tree.sha!==head.data.commit.tree.sha||!approvedHead(reviews,pr.head.sha,pr.user))
    throw new Error("The previous release does not match its independently 5he11-approved exact tree.");
 return {merge:pr.merge_commit_sha,head:pr.head.sha};
}

async function authenticateHistoricalCustody(github,repo,source,publisher) {
 // Validate historical immutable bytes; current branch-head/main assumptions
 // in testedRun/authorizePublisher are deliberately inappropriate here.
 for(const path of ["scripts/test-publisher.cjs","scripts/release_custody.py","scripts/release-package-metadata.cs"])
   if(!PIPELINE_FILES.includes(path)) throw new Error("Custody publisher is not protected by the reviewed controller: "+path);
 await authenticatePipeline(github,repo.owner,repo.repo,source,publisher);
}
function completedTrustedPublisher(jobs) {
 const trusted=jobs.filter(job=>job.name===names.test.trusted&&job.status==="completed"&&job.conclusion==="success");
 if(trusted.length===0)return null;
 if(trusted.length!==1)throw new Error("Ambiguous independent TEST harness job.");
 const baseline=trusted[0].steps?.filter(step=>/^Run trusted deployed integration tests at [a-f0-9]{40}$/.test(step.name)&&step.status==="completed"&&step.conclusion==="success");
 if(baseline?.length!==1)throw new Error("Missing independent TEST harness source.");
 return baseline[0].name.slice(-40);
}

async function acceptedRelease(github,repo,runId,tier,main,current=null,terminal=require("./identity-v2-transition-acquire-source.cjs").readNativeV2Terminal,token=process.env.GH_TOKEN) {
 if(!integer(runId)||!["test","prod"].includes(tier))throw new Error("Invalid exact release selection.");
 const {data:latest}=await github.rest.actions.getWorkflowRun({...repo,run_id:runId});
 let run=latest;
 if(current&&current.attempt!==latest.run_attempt)
    ({data:run}=await github.rest.actions.getWorkflowRunAttempt({...repo,run_id:runId,attempt_number:current.attempt}));
 if(run.id!==runId||!integer(run.run_attempt)||run.path!==path||run.status!=="completed"||
    (!current&&run.conclusion!=="success")||!sameRepo(run.head_repository)||!SHA.test(run.head_sha)||
    current&&run.run_attempt!==current.attempt)
   throw new Error("The exact package attempt is not a completed trusted deployment.");
 const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
   {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
 let source,publisher,published,terminalReceipt;
 if(tier==="test"&&run.event==="push"&&typeof run.head_branch==="string"&&run.head_branch.startsWith("feature/")){
   source=run.head_sha;
   exactJob(jobs,"Build and local tests");
   exactJob(jobs,"Verify deployment source on reviewed main");
   published=exactJob(jobs,names.test.publish,!current);
   exactStep(published,"Recheck the TEST run and publisher before loading candidate code or signing in to Azure");
   const reviewedPublisher=completedTrustedPublisher(jobs);
   if(current){
     // A deployment may have published a new binary but failed its later
     // acceptance tests. The immutable running package marker plus the
     // trusted publisher-admission job and retained receipt identify it,
     // without treating it as a valid rollback target.
     publisher=current.publisher;
     if(reviewedPublisher&&reviewedPublisher!==publisher)throw new Error("Running release marker differs from independent TEST harness.");
   } else {
     exactStep(exactJob(jobs,names.test.verify),"Run deployed integration tests");
     if(!reviewedPublisher)throw new Error("Missing independent TEST harness source.");
     publisher=reviewedPublisher;
     terminalReceipt=await terminal({github,token,currentMain:main,candidate:source,mode:"historical",expectedRun:run.id,expectedAttempt:run.run_attempt});
     if(terminalReceipt.baseline!==publisher)throw new Error("Missing exact protected TEST v2 baseline receipt.");
     // Historical acceptance, independently approved exact merge tree, and
     // the original immutable package receipt establish the target.
     await mergedProof(github,repo,source,main);
   }
   if(terminalReceipt?.issuer==="transition"){
     await ancestor(github,repo,terminalReceipt.main,main);
     await ancestor(github,repo,terminalReceipt.main,source);
   }else{
     await ancestor(github,repo,publisher,main);
     await ancestor(github,repo,publisher,source);
   }
   await authenticateHistoricalCustody(github,repo,source,publisher);
 } else if(tier==="prod"&&run.event==="pull_request"){
   published=exactJob(jobs,names.prod.publish,!current);
   if(!current)exactStep(published,"Run production read-only integration tests");
   const merged=await mergedProof(github,repo,run.head_sha,main);
   source=publisher=merged.merge;
 } else if(run.event==="workflow_dispatch"&&run.head_branch==="main"){
   exactJob(jobs,"Validate reviewed current-main redeployment source");
   published=exactJob(jobs,names[tier].manual,!current);
   if(!current)exactStep(published,names[tier].manualStep);
   source=publisher=run.head_sha;
   await mergedProof(github,repo,source,main);
 } else throw new Error("Selected release belongs to another environment or workflow type.");
 if(current&&(source!==current.source||publisher!==current.publisher))
   throw new Error("Selected package is not the observed immutable deployed source.");
 exactStep(published,"Upload package custody digest receipt ("+tier+")");
 const artifactName="release-custody-"+tier+"-"+run.id+"-"+run.run_attempt;
 const artifacts=await github.paginate(github.rest.actions.listWorkflowRunArtifacts,
   {...repo,run_id:run.id,per_page:100});
 const exact=artifacts.filter(a=>a.name===artifactName&&a.expired===false&&integer(a.id)&&
   integer(a.size_in_bytes)&&a.size_in_bytes<=65536&&DIGEST.test(a.digest));
 if(exact.length!==1)throw new Error("Exact digest receipt missing or expired; no historical package inferred.");
 const {data:again}=await github.rest.actions.getWorkflowRunAttempt({...repo,run_id:run.id,attempt_number:run.run_attempt});
 const unchanged=value=>value.id===run.id&&value.run_attempt===run.run_attempt&&value.conclusion===run.conclusion&&
    value.status==="completed"&&value.head_sha===run.head_sha&&value.path===path&&sameRepo(value.head_repository)&&
    value.head_branch===run.head_branch&&value.event===run.event;
 if(!unchanged(again)||(!current&&!unchanged((await github.rest.actions.getWorkflowRun({...repo,run_id:run.id})).data)))
   throw new Error("The release attempt changed during selection.");
 return {tier,source,publisher,run:run.id,attempt:run.run_attempt,artifact:exact[0].id,digest:exact[0].digest.slice(7)};
}

function strictHealthJson(payload) {
 const text=new TextDecoder("utf-8",{fatal:true}).decode(payload);
 const value=JSON.parse(text); // Syntax/number grammar before scanning names.
 const stack=[];
 for(let index=0;index<text.length;index++) {
   const ch=text[index];
   if(ch==='"') {
     const start=index++;
     while(index<text.length&&text[index]!=='"') { if(text[index]==='\\') index++; index++; }
     let next=index+1; while(/\s/.test(text[next]??"")) next++;
     const names=stack[stack.length-1];
     if(text[next]===":"&&names instanceof Set) {
       const name=JSON.parse(text.slice(start,index+1));
       if(names.has(name))throw new Error("Ambiguous running release health receipt.");
       names.add(name);
       // JavaScript JSON numbers otherwise erase whether the source was an
       // integer, decimal or exponent. Match the same canonical exact health
       // ABI shape as the Python execution gate.
       if(stack.length===1&&["billeeWireVersion","privatePersistenceVersion","mcpOAuthChallengeVersion"].includes(name)&&
          !/^\s*[12]\s*(?=[,}])/.test(text.slice(next+1)))throw new Error("Invalid running release health receipt.");
     }
   } else if(ch==="{") stack.push(new Set());
   else if(ch==="[") stack.push(null);
   else if(ch==="}"||ch==="]") stack.pop();
 }
 if(value===null||typeof value!=="object"||Array.isArray(value))throw new Error("Invalid running release health receipt.");
 return value;
}

async function observedSource(tier,request=fetch) {
 if(!["test","prod"].includes(tier))throw new Error("Unknown reviewed rollback tier.");
 const url=tier==="test"?"https://test.api.invoicing.niobium.co.nz/health":"https://api.invoicing.niobium.co.nz/health";
 const reply=await request(url,{redirect:"error",headers:{"Accept":"application/json","Cache-Control":"no-cache"},signal:AbortSignal.timeout(10000)});
 if(reply.status!==200||reply.url!==url||reply.headers.get("content-type")?.split(";",1)[0].trim().toLowerCase()!=="application/json")
   throw new Error("Exact running release health is unavailable.");
 const reader=reply.body.getReader();
 let size=0,parts=[];
 try {
   for(;;){
     const {done,value}=await reader.read();
     if(done)break;
     size+=value.length;if(size>4096)throw new Error("Invalid running release health receipt.");
     parts.push(value);
   }
 } finally {await reader.cancel().catch(()=>{});}
 const data=strictHealthJson(Buffer.concat(parts));
 // Historical operational selection is held for ANY present ABI marker.
 // The downstream private-custody execution independently rechecks this.
 const canonical=new Set(["status","commit","releasePublisher","releaseRun","releaseAttempt","billeeWireVersion","privatePersistenceVersion","mcpOAuthChallengeVersion","invoiceIdAdmissionContract"]);
 const folded=new Set([...canonical].map(name=>name.toLowerCase()));
 if(Object.keys(data).some(key=>!canonical.has(key)&&folded.has(key.toLowerCase()))||Object.hasOwn(data,"invoiceIdAdmissionContract"))throw new Error("Historical predecessor only; separate reviewed writer transition required.");
 if(data.status!=="ready"||typeof data.commit!=="string"||!SHA.test(data.commit)||data.billeeWireVersion!==2||data.privatePersistenceVersion!==1||data.mcpOAuthChallengeVersion!==1||
    typeof data.releasePublisher!=="string"||!SHA.test(data.releasePublisher)||!integer(Number(data.releaseRun))||!integer(Number(data.releaseAttempt))||
    typeof data.releaseRun!=="string"||!/^\d{1,16}$/.test(data.releaseRun)||typeof data.releaseAttempt!=="string"||!/^\d{1,4}$/.test(data.releaseAttempt)||
    String(Number(data.releaseRun))!==data.releaseRun||String(Number(data.releaseAttempt))!==data.releaseAttempt)
   throw new Error("Running release has no exact immutable custody identity; select reviewed roll-forward.");
 return {source:data.commit,publisher:data.releasePublisher,run:Number(data.releaseRun),attempt:Number(data.releaseAttempt)};
}

async function currentRelease(github,repo,tier,main,observed,terminal,token) {
 return await acceptedRelease(github,repo,observed.run,tier,main,observed,terminal,token);
}

async function selectRollback({github,context,observe=observedSource,terminal=require("./identity-v2-transition-acquire-source.cjs").readNativeV2Terminal,token=process.env.GH_TOKEN}) {
 const repo=context.repo;
 if(repo.owner+"/"+repo.repo!==full||context.ref!=="refs/heads/main"||context.eventName!=="workflow_dispatch"||!SHA.test(context.sha))
   throw new Error("Rollback must select the reviewed current-main workflow.");
 const {data:main}=await github.rest.repos.getBranch({...repo,branch:"main"});
 if(main.commit.sha!==context.sha)throw new Error("Reviewed main changed during queueing.");
 const input=context.payload.inputs??{};
 const tier=input.environment,action=input.action;
 if(!["test","prod"].includes(tier)||!["check","rollback"].includes(action)||
    !/^[1-9][0-9]{0,15}$/.test(input.release_run??"")||!integer(Number(input.release_run)))
   throw new Error("Select one environment, check/rollback, and the previous verified GitHub Actions run ID.");
 const running=await observe(tier);
 const target=await acceptedRelease(github,repo,Number(input.release_run),tier,context.sha,null,terminal,token);
 const current=await currentRelease(github,repo,tier,context.sha,running,terminal,token);
 return {tier,action,current,target};
}
module.exports={acceptedRelease,currentRelease,selectRollback,observedSource};
