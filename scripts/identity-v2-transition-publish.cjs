"use strict";
// Prospective tiny exact native status effect. No actual invocation here;
// independently reviewed protected workflow/current native source required.
const {createHash}=require("node:crypto");
const {readFileSync,lstatSync,mkdtempSync,writeFileSync,rmSync}=require("node:fs");
const {execFileSync}=require("node:child_process");
const {resolve}=require("node:path");
const https=require("node:https");
const {acquireSource,acquireSteadySource,nativeDeploymentPages,ADMISSION}=require("./identity-v2-transition-acquire-source.cjs");
const {verifyPublisherPhase}=require("./identity-v2-transition-publisher-phase.cjs");
const {BRANCH,WORKFLOW,REQUEST,CONTEXT,JOB,STEPS,verifyRequestEnvelope}=require("./identity-v2-transition-request.cjs");
const REPO="niobium-nz/Niobium.Invoicing",RID=1329624089;
const IDENTITY="niobium-nz/Niobium.Identity",ROLE_REPO={owner:"niobium-nz",repo:"Niobium.Invoicing"};
const REFUSAL="Identity v2 exact protected publication refused.";
const STEADY_WORKFLOW=".github/workflows/pr-readiness.yml",STEADY_JOB="Verify and publish exact ordinary v2 readiness";
const STEADY_OWNING="config/identity-v2-current-owning.json",LEGACY_CONTEXT="Test deployment verified";
const DESCR="Exact reviewed Identity trigger-only TEST deployment verified";
const SETUP=Object.freeze(["Set up job","Verify exact protected publisher checkout","Checkout exact reviewed protected source"]);
const POSTS=Object.freeze(["Materialize exact categorical publisher receipt","Upload exact categorical publisher receipt",
  "Post Checkout exact reviewed protected source","Complete job"]);
const positive=v=>Number.isSafeInteger(v)&&v>0;
const hex=(v,n)=>typeof v==="string"&&v.length===n&&new RegExp("^[0-9a-f]{"+n+"}$").test(v);
function need(v){if(!v)throw new Error(REFUSAL);}
function closed(v,fields){need(v!==null&&typeof v==="object"&&!Array.isArray(v)&&Object.keys(v).length===fields.length
  &&fields.every(k=>Object.hasOwn(v,k)));}
function canonical(v){if(v===null||typeof v!=="object")return JSON.stringify(v);
  if(Array.isArray(v))return "["+v.map(canonical).join(",")+"]";
  return "{"+Object.keys(v).sort().map(k=>JSON.stringify(k)+":"+canonical(v[k])).join(",")+"}";}
function digest(domain,v){return createHash("sha256").update(domain+"\0","ascii").update(canonical(v),"utf8").digest("hex");}
function rawFile(path,max){
  const file=resolve(__dirname,"..",path),stat=lstatSync(file);
  need(stat.isFile()&&!stat.isSymbolicLink()&&positive(stat.size)&&stat.size<=max);
  const raw=readFileSync(file);need(raw.length===stat.size);return raw;
}
function parseOutput(text,maximum){
  need(typeof text==="string"&&text.length>0&&text.length<=maximum);
  const v=JSON.parse(text);need(canonical(v)===text);return v;
}
function repo(v){return v?.id===RID&&v.full_name===REPO;}
function contextValid(context,env){
  need(context?.repo?.owner===ROLE_REPO.owner&&context.repo.repo===ROLE_REPO.repo
    &&context.eventName==="push"&&context.ref==="refs/heads/"+BRANCH&&hex(context.sha,40)&&positive(context.runId)
    &&env.GITHUB_RUN_ATTEMPT==="1"&&env.GITHUB_WORKFLOW_SHA===context.sha
    &&env.GITHUB_WORKFLOW_REF===REPO+"/"+WORKFLOW+"@refs/heads/"+BRANCH
    &&repo(context.payload?.repository)&&context.payload.repository.fork===false
    &&context.payload.after===context.sha&&context.payload.deleted===false);
}
function requestData(raw){
  need(Buffer.isBuffer(raw)&&0<raw.length&&raw.length<=65536);
  const v=JSON.parse(new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(raw));
  verifyRequestEnvelope(raw,v.request);return v.request;
}
const PYTHON_CLOSURE=Object.freeze(["identity_trigger_v2_evidence_acquisition.py","identity_trigger_v2_composed.py",
  "identity_trigger_v2_native_adapter.py","identity_trigger_v2_identity_native.py",
  "identity_trigger_v2_identity_bundle.py","identity_trigger_v2_upload_link.py",
  "identity_trigger_v2_native.py","identity_trigger_v2_artifact.py","verify-identity-trigger-v2.py"]);
function immutableOwning(raw,pin,source,steady=false){
  closed(source.pythonPins,PYTHON_CLOSURE);
  const home=mkdtempSync("/tmp/identity-v2-owning-");
  try{
    for(const name of PYTHON_CLOSURE){
      const bytes=rawFile("scripts/"+name,512*1024);
      need(hex(source.pythonPins[name],64)&&createHash("sha256").update(bytes).digest("hex")===source.pythonPins[name]);
      writeFileSync(resolve(home,name),bytes,{flag:"wx",mode:0o600});
    }
    const helper=steady?"steady_owning_coordinates":"owning_coordinates";
    const code="import sys,json;sys.path.insert(0,sys.argv[1]);from identity_trigger_v2_evidence_acquisition import "+helper+";print(json.dumps("+helper+"(sys.stdin.buffer.read(65537),sys.argv[2]),sort_keys=True,separators=(chr(44),chr(58))))";
    // No ambient token/config or hydrated source: fresh private verified closure,
    // exact original request on stdin, no native acquisition or ZIP extraction.
    const output=execFileSync("python3",["-I","-S","-B","-c",code,home,pin],{
      input:raw,encoding:"utf8",timeout:15000,maxBuffer:8192,env:{PATH:"/usr/bin:/bin",LANG:"C.UTF-8"},stdio:["pipe","pipe","ignore"]});
    need(output.endsWith("\n"));return parseOutput(output.slice(0,-1),8192);
  }finally{rmSync(home,{recursive:true,force:true});}
}
function proofValue(proof,r,requestPin,owning){
  closed(proof,["schema","contract","composition","owning","publicationPin"]);
  need(proof.schema===1&&proof.contract==="identity-trigger-only-v2"&&hex(proof.publicationPin,64));
  const c=proof.composition;
  closed(c,["contract","request_pin","consumer_pin","identity_bundle_pin","identity_native_pin","declaration_pin"]);
  need(c.contract===proof.contract&&c.request_pin===requestPin&&c.consumer_pin===r.consumerShapePin
    &&c.identity_bundle_pin===r.identityHandoffPin&&hex(c.identity_native_pin,64)&&hex(c.declaration_pin,64)
    &&c.declaration_pin===digest("identity-v2-composed-declaration",{contract:c.contract,request:c.request_pin,
      consumer:c.consumer_pin,identityBundle:c.identity_bundle_pin,identityNative:c.identity_native_pin}));
  const i=proof.owning;
  closed(i,["source","deploymentRun","deploymentAttempt","handoffRun","deployment","deploymentStatus"]);
  need(hex(i.source,40)&&[i.deploymentRun,i.deploymentAttempt,i.handoffRun,i.deployment,i.deploymentStatus].every(positive)
    &&i.deploymentRun!==i.handoffRun&&canonical(i)===canonical(owning));
  need(proof.publicationPin===digest("identity-v2-protected-publication-proof",{schema:proof.schema,contract:proof.contract,
    composition:c,owning:i}));
  return i;
}
function native(github){
  let calls=0;
  async function get(route,args={},max=2*1024*1024,paged=false){
    need(++calls<=60);
    const v=await github.request(route,{...ROLE_REPO,...args,request:{signal:AbortSignal.timeout(20000),retries:0}});
    need(v.status===200&&v.data!==null&&typeof v.data==="object"&&(paged||!v.headers?.link)
      &&Buffer.byteLength(JSON.stringify(v.data))<=max);
    return paged?v:v.data;
  }
  return {
    repo:()=>get("GET /repos/{owner}/{repo}"),
    branch:branch=>get("GET /repos/{owner}/{repo}/branches/{branch}",{branch}),
    workflow:(path=WORKFLOW)=>get("GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}",{workflow_id:path.split("/").at(-1)}),
    owningData:ref=>get("GET /repos/{owner}/{repo}/contents/{path}",{path:STEADY_OWNING,ref}),
    run:run_id=>get("GET /repos/{owner}/{repo}/actions/runs/{run_id}",{run_id}),
    attempt:(run_id,attempt_number)=>get("GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}",{run_id,attempt_number}),
    jobs:run_id=>get("GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/1/jobs",{run_id,per_page:100}),
    candidateJobs:(run_id,attempt_number)=>get("GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}/jobs",{run_id,attempt_number,per_page:100}),
    statuses:ref=>get("GET /repos/{owner}/{repo}/commits/{ref}/statuses",{ref,per_page:100}),
    deployments:()=>nativeDeploymentPages(page=>get("GET /repos/{owner}/{repo}/deployments",{environment:"test",per_page:100,page},2*1024*1024,true),REPO,RID,"/deployments",{environment:"test"}),
    deploymentStatuses:deployment_id=>nativeDeploymentPages(page=>get("GET /repos/{owner}/{repo}/deployments/{deployment_id}/statuses",{deployment_id,per_page:100,page},2*1024*1024,true),REPO,RID,"/deployments/"+deployment_id+"/statuses")
  };
}
function timestamp(v){
  need(typeof v==="string"&&/^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$/.test(v)
    &&Number.isFinite(Date.parse(v))&&new Date(v).toISOString()===v.slice(0,-1)+".000Z");
  return Date.parse(v);
}
function newest(rows){
  need(Array.isArray(rows)&&rows.length>0&&rows.length<=3200&&rows.every(x=>positive(x?.id))
    &&new Set(rows.map(x=>x.id)).size===rows.length);
  const times=rows.map(x=>timestamp(x.created_at));
  need(times.every((t,i)=>i===0||times[i-1]>t));return rows[0];
}
function activeDeployment(rows,statuses,repoName,sha,deployment,status){
  const url="https://api.github.com/repos/"+repoName;
  const d=newest(rows),s=newest(statuses);
  need(rows.every(x=>x.environment==="test"&&x.repository_url===url&&x.url===url+"/deployments/"+x.id)
    &&statuses.every(x=>x.deployment_url===d.url&&x.repository_url===url&&x.url===d.url+"/statuses/"+x.id
      &&timestamp(x.created_at)>=timestamp(d.created_at))
    &&d.id===deployment&&d.sha===sha&&s.id===status&&s.state==="success"&&s.environment==="test");
  return s;
}
function directContext(env){
  const blocked=new Set(["http_proxy","https_proxy","all_proxy","node_use_env_proxy","ssl_cert_file",
    "ssl_cert_dir","sslkeylogfile","node_extra_ca_certs","node_tls_reject_unauthorized"]);
  need(!Object.keys(env).some(key=>blocked.has(key.toLowerCase()))
    &&!/--(?:tls-keylog|use-openssl-ca|use-system-ca)(?:=|\s|$)/.test(env.NODE_OPTIONS||"")
    &&!process.execArgv.some(x=>x.startsWith("--tls-keylog")));
}
function publicGet(path, deploymentPage=false){
  // Fixed direct public owning metadata, no workflow token or redirect.
  need(/^\/branches\/main$|^\/actions\/runs\/[1-9][0-9]{0,15}$|^\/deployments\?environment=test&per_page=100&page=[1-9][0-9]{0,2}$|^\/deployments\/[1-9][0-9]{0,15}\/statuses\?per_page=100&page=[1-9][0-9]{0,2}$/.test(path));
  directContext(process.env);
  return new Promise((resolveResult,reject)=>{
    let ended=false,timer;
    const fail=()=>{if(!ended){ended=true;clearTimeout(timer);reject(new Error(REFUSAL));}};
    const request=https.request({protocol:"https:",hostname:"api.github.com",port:443,method:"GET",
      path:"/repos/"+IDENTITY+path,agent:false,rejectUnauthorized:true,minVersion:"TLSv1.2",
      headers:{Accept:"application/vnd.github+json","X-GitHub-Api-Version":"2022-11-28",
        "User-Agent":"Niobium-v2-reviewed-publication","Accept-Encoding":"identity"}},response=>{
      try{
        const header=name=>{
          const values=[];
          for(let i=0;i<response.rawHeaders.length;i+=2)
            if(response.rawHeaders[i].toLowerCase()===name)values.push(response.rawHeaders[i+1]);
          need(values.length<=1);return values[0];
        };
        const length=header("content-length"),encoding=header("content-encoding"),transfer=header("transfer-encoding");
        const link=header("link");
        need(response.statusCode===200&&(deploymentPage||link===undefined)&&(encoding===undefined||encoding==="identity")
          &&(transfer===undefined||(transfer==="chunked"&&length===undefined))
          &&(length===undefined||(/^[0-9]+$/.test(length)&&Number(length)<=2*1024*1024)));
        let chunks=[],size=0;
        response.on("data",chunk=>{
          size+=chunk.length;
          if(size>2*1024*1024){request.destroy();fail();return;}
          chunks.push(chunk);
        });
        response.on("error",fail);
        response.on("end",()=>{
          try{
            need(size>0&&(length===undefined||Number(length)===size));
            const value=JSON.parse(new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(Buffer.concat(chunks)));
            need(value!==null&&typeof value==="object");
            if(!ended){ended=true;clearTimeout(timer);resolveResult(deploymentPage?{data:value,headers:{link}}:value);}
          }catch(_){fail();}
        });
      }catch(_){response.destroy();request.destroy();fail();}
    });
    request.on("error",fail);
    timer=setTimeout(()=>{request.destroy();fail();},20000);
    request.end();
  });
}
async function currentOwning(i,read=publicGet){
  const m=await read("/branches/main"),d=await read("/actions/runs/"+i.deploymentRun),
    h=await read("/actions/runs/"+i.handoffRun),rows=await nativeDeploymentPages(page=>read("/deployments?environment=test&per_page=100&page="+page,true),IDENTITY,1286855126,"/deployments",{environment:"test"}),
    states=await nativeDeploymentPages(page=>read("/deployments/"+i.deployment+"/statuses?per_page=100&page="+page,true),IDENTITY,1286855126,"/deployments/"+i.deployment+"/statuses");
  need(m.name==="main"&&m.protected===true&&m.commit?.sha===i.source);
  for(const [run,number,attempt,path,events] of [[d,i.deploymentRun,i.deploymentAttempt,".github/workflows/azure-deploy.yml",["push","workflow_dispatch"]],
    [h,i.handoffRun,1,".github/workflows/request-test-email.yml",["workflow_dispatch"]]]){
    need(run.id===number&&run.run_attempt===attempt&&run.path===path&&events.includes(run.event)
      &&run.head_branch==="main"&&run.head_sha===i.source&&run.status==="completed"&&run.conclusion==="success"
      &&run.repository?.full_name===IDENTITY&&run.head_repository?.full_name===IDENTITY);
  }
  activeDeployment(rows,states,IDENTITY,i.source,i.deployment,i.deploymentStatus);
  need(canonical(await nativeDeploymentPages(page=>read("/deployments?environment=test&per_page=100&page="+page,true),IDENTITY,1286855126,"/deployments",{environment:"test"}))===canonical(rows)
    &&canonical(await nativeDeploymentPages(page=>read("/deployments/"+i.deployment+"/statuses?per_page=100&page="+page,true),IDENTITY,1286855126,"/deployments/"+i.deployment+"/statuses"))===canonical(states));
  need(canonical(await read("/branches/main"))===canonical(m)&&canonical(await read("/actions/runs/"+i.deploymentRun))===canonical(d)
    &&canonical(await read("/actions/runs/"+i.handoffRun))===canonical(h));
}
async function currentConsumer(api,r,branch="feature/reviewed-release-identity-v2-cutover"){
  const run=await api.run(r.candidateRun);
  need(run.id===r.candidateRun&&run.run_attempt===r.candidateAttempt&&run.head_sha===r.candidate
    &&run.event==="push"&&run.path===".github/workflows/azure-deploy.yml"&&run.head_branch===branch
    &&repo(run.repository)&&repo(run.head_repository)&&run.status==="completed"&&run.conclusion==="success");
  const page=await api.candidateJobs(r.candidateRun,r.candidateAttempt);
  need(Array.isArray(page.jobs)&&page.total_count===page.jobs.length&&page.jobs.length>0&&page.jobs.length<=64
    &&page.jobs.every(j=>positive(j.id)&&j.run_id===r.candidateRun&&j.run_attempt===r.candidateAttempt
      &&j.head_sha===r.candidate&&j.head_branch===branch)&&new Set(page.jobs.map(j=>j.id)).size===page.jobs.length);
  const matches=page.jobs.filter(j=>j.name==="Publish the approved TEST revision");
  need(matches.length===1);const job=matches[0];
  need(job.status==="completed"&&job.conclusion==="success"&&[
    "https://github.com/"+REPO+"/actions/runs/"+r.candidateRun+"/job/"+job.id,
    "https://github.com/"+REPO+"/runs/"+r.candidateRun+"/jobs/"+job.id].includes(job.html_url));
  const rows=await api.deployments(),statuses=await api.deploymentStatuses(r.nativeDeployment);
  const status=activeDeployment(rows,statuses,REPO,r.candidate,r.nativeDeployment,r.nativeDeploymentStatus);
  const links=[status.log_url,status.target_url].filter(v=>v!==null&&v!==undefined&&v!=="");
  need(links.length>0&&links.every(v=>v===job.html_url)&&canonical(await api.deployments())===canonical(rows)
    &&canonical(await api.deploymentStatuses(r.nativeDeployment))===canonical(statuses)
    &&canonical(await api.run(r.candidateRun))===canonical(run));
  return run;
}
async function prewrite(api,context,r,source){
  const repository=await api.repo(),sourceBranch=await api.branch(BRANCH),mainBranch=await api.branch("main"),
    workflow=await api.workflow(),latestBefore=await api.run(context.runId),firstAttempt=await api.attempt(context.runId,1),
    present=await api.jobs(context.runId);
  need(present.total_count===1&&Array.isArray(present.jobs)&&present.jobs.length===1);
  const job=present.jobs[0];need(Array.isArray(job.steps)&&job.steps.length<=32
    &&job.steps.every((s,i)=>positive(s.number)&&(i===0||s.number>job.steps[i-1].number)));
  const active=job.steps.filter(s=>s.status==="in_progress");
  need(active.length===1&&active[0].name===STEPS[2]&&active[0].conclusion===null);
  const prefix=job.steps.filter(s=>s.number<=active[0].number),tail=job.steps.filter(s=>s.number>active[0].number);
  need(prefix.length===SETUP.length+STEPS.length&&prefix.every((s,i)=>s.name===[...SETUP,...STEPS][i])
    &&tail.length<=POSTS.length&&tail.every((s,i)=>s.name===POSTS[i]&&["queued","pending"].includes(s.status)&&s.conclusion===null));
  const roster=prefix.map((s,i)=>({number:s.number,name:s.name,role:i<SETUP.length?"setup":["source","evidence","publish"][i-SETUP.length]}));
  const expected={phase:"prewrite",source:context.sha,main:r.currentMain,candidate:r.candidate,candidateRun:r.candidateRun,
    sourcePin:source.sourcePin,workflowBlob:source.workflowBlob,workflowId:workflow.id,publisherRun:context.runId,
    publisherJob:job.id,stepRoster:roster,statusId:null};
  const observed={repository,sourceBranch,mainBranch,workflow,workflowSourceBlob:source.workflowBlob,
    latestBefore,firstAttempt,jobs:{total_count:1,jobs:[{...job,steps:prefix}]},latestAfter:await api.run(context.runId),terminalStatus:null};
  return {...verifyPublisherPhase(expected,observed),job:job.id};
}
async function publish({github,context,env,sourceText,proofText}){
  try{
    contextValid(context,env);directContext(env);
    const requestBytes=rawFile(REQUEST,65536),admissionBytes=rawFile(ADMISSION,8192),r=requestData(requestBytes);
    const prior=parseOutput(sourceText,32768),proof=parseOutput(proofText,8192);
    const source=await acquireSource({github,context,workflowSha:env.GITHUB_WORKFLOW_SHA,workflowRef:env.GITHUB_WORKFLOW_REF,
      requestBytes,admissionBytes});
    need(canonical(source)===canonical(prior)&&source.requestPin===createHash("sha256").update(requestBytes).digest("hex"));
    const i=proofValue(proof,r,source.requestPin,immutableOwning(requestBytes,source.requestPin,source));
    const api=native(github);
    const candidateRun=await currentConsumer(api,r);await currentOwning(i);
    const phase=await prewrite(api,context,r,source);
    const existing=await api.statuses(r.candidate);
    need(Array.isArray(existing)&&existing.length<100&&!existing.some(x=>x.context===CONTEXT)
      &&canonical(await api.run(r.candidateRun))===canonical(candidateRun));
    // Sole exact protected write. No retry or alternate route/issuer.
    const target="https://github.com/"+REPO+"/actions/runs/"+context.runId;
    const reply=await github.request("POST /repos/{owner}/{repo}/statuses/{sha}",{...ROLE_REPO,sha:r.candidate,
      state:"success",context:CONTEXT,description:DESCR,target_url:target,request:{signal:AbortSignal.timeout(20000),retries:0}});
    const status=reply.data;
    need(reply.status===201&&positive(status.id)&&status.state==="success"&&status.context===CONTEXT&&status.target_url===target
      &&status.creator?.type==="Bot"&&status.creator.login==="github-actions[bot]"&&positive(status.creator.id));
    // REST does not expose a per-status integration ID. Independent
    // actual native rule selection/readback and terminal publisher proof
    // remain required; no inference of 15368 from the Bot name.
    const receipt=terminalReceipt({schema:1,contract:proof.contract,issuer:"transition",source:context.sha,main:r.currentMain,
      baseline:r.baseline,candidate:r.candidate,branch:"feature/reviewed-release-identity-v2-cutover",run:r.candidateRun,
      attempt:r.candidateAttempt,sourceContractPin:r.sourceContractPin,owningInputPin:source.requestPin,
      consumerPin:proof.composition.consumer_pin,identityBundlePin:proof.composition.identity_bundle_pin,
      identityNativePin:proof.composition.identity_native_pin,owning:i,deployment:r.nativeDeployment,deploymentStatus:r.nativeDeploymentStatus,
      publisherRun:context.runId,publisherAttempt:1,publisherJob:phase.job,workflowBlob:source.workflowBlob,
      issuerSourcePin:source.sourcePin,phasePin:phase.phasePin,proofPin:proof.publicationPin,statusId:status.id});
    return Object.freeze({schema:1,statusId:status.id,source:r.candidate,run:context.runId,context:CONTEXT,
      phasePin:phase.phasePin,publicationPin:proof.publicationPin,receipt});
  }catch(_){throw new Error(REFUSAL);}
}
function terminalReceipt(receipt){return Object.freeze({...receipt,receiptPin:digest("identity-v2-native-terminal-receipt",receipt)});}
const STEADY_PRE=Object.freeze(["Set up job","Verify exact protected current-main checkout","Checkout exact reviewed current main",
  "Verify independently protected ordinary source and current run","Verify actual native ordinary v2 TEST and owning evidence",
  "Publish exact ordinary v2 status"]);
const STEADY_TAIL=Object.freeze(["Materialize exact categorical publisher receipt","Upload exact categorical publisher receipt",
  "Post Checkout exact reviewed current main","Complete job"]);
function steadyOwningData(row,pin){
  need(row?.type==="file"&&row.path===STEADY_OWNING&&row.encoding==="base64"&&positive(row.size)&&row.size<=65536
    &&typeof row.content==="string"&&row.content.length<=90000);
  const text=row.content.replace(/\n/g,""),raw=Buffer.from(text,"base64");
  need(raw.toString("base64")===text&&raw.length===row.size&&createHash("sha256").update(raw).digest("hex")===pin
    &&createHash("sha1").update("blob "+raw.length+"\0","ascii").update(raw).digest("hex")===row.sha);
  return raw;
}
function steadyProof(proof,expected,owning){
  closed(proof,["schema","contract","source","candidate","branch","run","attempt","sourceContractPin","owningDataPin",
    "consumerPin","identityBundlePin","identityNativePin","deployment","deploymentStatus","owning","declarationPin"]);
  need(proof.schema===1&&proof.contract==="identity-trigger-only-v2"&&proof.source===expected.source&&proof.candidate===expected.candidate
    &&proof.branch===expected.branch&&proof.run===expected.candidateRun&&proof.attempt===expected.candidateAttempt
    &&proof.sourceContractPin===expected.sourceContractPin&&proof.owningDataPin===expected.owningDataPin
    &&[proof.consumerPin,proof.identityBundlePin,proof.identityNativePin,proof.declarationPin].every(v=>hex(v,64))
    &&positive(proof.deployment)&&positive(proof.deploymentStatus)&&canonical(proof.owning)===canonical(owning));
  const {declarationPin,...unsigned}=proof;
  need(declarationPin===digest("identity-v2-steady-native-proof",unsigned));
}
async function steadyPrewrite(api,context,source){
  const e=source.expected,workflow=await api.workflow(STEADY_WORKFLOW),latest=await api.run(context.runId),
    first=await api.attempt(context.runId,1),page=await api.jobs(context.runId);
  need(workflow?.path===STEADY_WORKFLOW&&workflow.state==="active"&&positive(workflow.id));
  const run=raw=>need(raw?.id===context.runId&&raw.run_attempt===1&&raw.workflow_id===workflow.id&&raw.path===STEADY_WORKFLOW
    &&raw.event==="workflow_run"&&raw.head_branch==="main"&&raw.head_sha===e.source&&repo(raw.repository)&&repo(raw.head_repository)
    &&raw.status==="in_progress"&&raw.conclusion===null);
  run(latest);run(first);
  need(page.total_count===1&&Array.isArray(page.jobs)&&page.jobs.length===1);
  const job=page.jobs[0];need(positive(job.id)&&job.run_id===context.runId&&job.run_attempt===1&&job.head_sha===e.source
    &&job.head_branch==="main"&&job.name===STEADY_JOB&&job.status==="in_progress"&&job.conclusion===null
    &&Array.isArray(job.steps)&&job.steps.length>=STEADY_PRE.length&&job.steps.length<=STEADY_PRE.length+STEADY_TAIL.length
    &&job.steps.every((s,i)=>positive(s.number)&&(i===0||s.number>job.steps[i-1].number)));
  for(let i=0;i<job.steps.length;i++){
    const s=job.steps[i];need(s.name===[...STEADY_PRE,...STEADY_TAIL][i]);
    if(i<STEADY_PRE.length-1)need(s.status==="completed"&&s.conclusion==="success");
    else if(i===STEADY_PRE.length-1)need(s.status==="in_progress"&&s.conclusion===null);
    else need(["queued","pending"].includes(s.status)&&s.conclusion===null);
  }
  run(await api.run(context.runId));
  return {job:job.id,phasePin:digest("identity-v2-steady-prewrite",{source:e.source,candidate:e.candidate,
    sourceContractPin:e.sourceContractPin,workflowBlob:source.workflowBlob,publisherRun:context.runId,
    job:job.id,steps:job.steps.slice(0,STEADY_PRE.length).map(s=>({number:s.number,name:s.name,status:s.status,conclusion:s.conclusion}))})};
}
async function publishSteady({github,context,env,sourceText,proofText}){
  try{
    directContext(env);
    const prior=parseOutput(sourceText,32768),proof=parseOutput(proofText,8192);
    const source=await acquireSteadySource({github,context,workflowSha:env.GITHUB_WORKFLOW_SHA,
      workflowRef:env.GITHUB_WORKFLOW_REF,attempt:env.GITHUB_RUN_ATTEMPT});
    need(canonical(source)===canonical(prior));
    const e=source.expected,api=native(github),raw=steadyOwningData(await api.owningData(e.candidate),e.owningDataPin);
    const owning=immutableOwning(raw,e.owningDataPin,source,true);steadyProof(proof,e,owning);
    const candidateRun=await currentConsumer(api,{...e,nativeDeployment:proof.deployment,nativeDeploymentStatus:proof.deploymentStatus},e.branch);
    await currentOwning(owning);
    const phase=await steadyPrewrite(api,context,source),existing=await api.statuses(e.candidate);
    need(Array.isArray(existing)&&existing.length<100&&!existing.some(x=>[CONTEXT,LEGACY_CONTEXT].includes(x.context))
      &&canonical(await api.run(e.candidateRun))===canonical(candidateRun));
    const target="https://github.com/"+REPO+"/actions/runs/"+context.runId;
    const reply=await github.request("POST /repos/{owner}/{repo}/statuses/{sha}",{...ROLE_REPO,sha:e.candidate,
      state:"success",context:CONTEXT,description:DESCR,target_url:target,request:{signal:AbortSignal.timeout(20000),retries:0}});
    const status=reply.data;need(reply.status===201&&positive(status.id)&&status.state==="success"&&status.context===CONTEXT
      &&status.target_url===target&&status.creator?.type==="Bot"&&status.creator.login==="github-actions[bot]"&&positive(status.creator.id));
    return terminalReceipt({schema:1,contract:proof.contract,issuer:"steady",source:e.source,main:e.source,baseline:e.source,
      candidate:e.candidate,branch:e.branch,run:e.candidateRun,attempt:e.candidateAttempt,
      sourceContractPin:e.sourceContractPin,owningInputPin:e.owningDataPin,consumerPin:proof.consumerPin,
      identityBundlePin:proof.identityBundlePin,identityNativePin:proof.identityNativePin,owning,
      deployment:proof.deployment,deploymentStatus:proof.deploymentStatus,publisherRun:context.runId,publisherAttempt:1,
      publisherJob:phase.job,workflowBlob:source.workflowBlob,issuerSourcePin:source.rulePin,phasePin:phase.phasePin,
      proofPin:proof.declarationPin,statusId:status.id});
  }catch(_){throw new Error(REFUSAL);}
}
module.exports={publish,publishSteady,REFUSAL};
