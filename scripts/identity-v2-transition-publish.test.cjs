"use strict";
const test=require("node:test"),assert=require("node:assert/strict");
const fs=require("node:fs"),os=require("node:os"),path=require("node:path");
const {execFileSync}=require("node:child_process");
const https=require("node:https"),{EventEmitter}=require("node:events"),{createHash}=require("node:crypto");
const ROOT=path.resolve(__dirname,"..");
const REPO="niobium-nz/Niobium.Invoicing",RID=1329624089,IDENTITY="niobium-nz/Niobium.Identity";
const BRANCH="identity-v2-transition",WORKFLOW=".github/workflows/identity-v2-transition-publisher.yml";
const CONTEXT="Identity trigger-only TEST deployment verified";
const JOB="Verify and publish exact reviewed v2 transition evidence";
const CORE=["Verify independently reviewed protected source and request","Verify actual exact current TEST and Identity v2 handoff evidence",
  "Publish exact v2 transition status"];
const SETUP=["Set up job","Verify exact protected publisher checkout","Checkout exact reviewed protected source"];
const POSTS=["Materialize exact categorical publisher receipt","Upload exact categorical publisher receipt","Post Checkout exact reviewed protected source","Complete job"];
const sha=x=>x.repeat(40),h=x=>x.repeat(64);
function canon(v){if(v===null||typeof v!=="object")return JSON.stringify(v);
  if(Array.isArray(v))return "["+v.map(canon).join(",")+"]";
  return "{"+Object.keys(v).sort().map(k=>JSON.stringify(k)+":"+canon(v[k])).join(",")+"}";}
function digest(domain,v){return createHash("sha256").update(domain+"\0","ascii").update(canon(v),"utf8").digest("hex");}
function deployment(repo,head,id,status){
  const url="https://api.github.com/repos/"+repo;
  return [[{id,sha:head,environment:"test",created_at:"2027-01-02T00:00:00Z",
    url:url+"/deployments/"+id,repository_url:url}],
    [{id:status,state:"success",environment:"test",created_at:"2027-01-02T00:01:00Z",
      url:url+"/deployments/"+id+"/statuses/"+status,repository_url:url,deployment_url:url+"/deployments/"+id}]];
}
const PYTHON_CLOSURE=["identity_trigger_v2_evidence_acquisition.py","identity_trigger_v2_composed.py",
  "identity_trigger_v2_native_adapter.py","identity_trigger_v2_identity_native.py","identity_trigger_v2_identity_bundle.py",
  "identity_trigger_v2_upload_link.py","identity_trigger_v2_native.py","identity_trigger_v2_artifact.py","verify-identity-trigger-v2.py"];
function zip(name,value){
  const code="import sys,io,zipfile,base64;b=io.BytesIO();z=zipfile.ZipFile(b,chr(119),compression=zipfile.ZIP_DEFLATED);z.writestr(sys.argv[1],sys.stdin.buffer.read());z.close();print(base64.b64encode(b.getvalue()).decode())";
  return execFileSync("python3",["-I","-S","-B","-c",code,name],{input:canon(value),encoding:"utf8",timeout:10000,maxBuffer:32768}).trim();
}
function fixture(){
  const r={schema:1,repository:REPO,repositoryId:RID,contract:"identity-trigger-only-v2",
    currentMain:sha("a"),baseline:sha("b"),candidate:sha("c"),candidatePR:11,candidateRun:22,candidateAttempt:1,
    candidateWorkflowBlob:sha("d"),sourceContractPin:h("a"),consumerShapePin:h("b"),identityHandoffPin:h("c"),
    candidateInventory:h("d"),trustedInventory:h("e"),nativeDeployment:44,nativeDeploymentStatus:45};
  const owning={source:sha("9"),deploymentRun:100,deploymentAttempt:1,handoffRun:101,deployment:50,deploymentStatus:51};
  const raw=Buffer.from(canon({schema:2,request:r,identityReceipts:{
    deploymentZip:zip("identity-v2-deployment-receipt.json",{source:owning.source,run:"100",attempt:"1"}),
    handoffZip:zip("identity-v2-handoff-receipt.json",{source:owning.source,deploymentRun:"100",deploymentAttempt:"1",
      requestRun:"101",deployment:"50",deploymentStatus:"51"})}})+"\n");
  const source={requestPin:createHash("sha256").update(raw).digest("hex"),sourcePin:h("1"),admissionPin:h("2"),
    preReviewPin:h("3"),pipelinePin:h("4"),workflowBlob:sha("f"),pythonPins:Object.fromEntries(PYTHON_CLOSURE.map(name=>[name,createHash("sha256").update(fs.readFileSync(path.join(__dirname,name))).digest("hex")]))};
  const composition={contract:r.contract,request_pin:source.requestPin,consumer_pin:r.consumerShapePin,
    identity_bundle_pin:r.identityHandoffPin,identity_native_pin:h("f"),declaration_pin:""};
  composition.declaration_pin=digest("identity-v2-composed-declaration",{contract:composition.contract,request:composition.request_pin,
    consumer:composition.consumer_pin,identityBundle:composition.identity_bundle_pin,identityNative:composition.identity_native_pin});
  const proof={schema:1,contract:r.contract,composition,owning};
  proof.publicationPin=digest("identity-v2-protected-publication-proof",proof);
  const repo={id:RID,full_name:REPO},R=sha("e"),runId=77;
  const context={repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},eventName:"push",ref:"refs/heads/"+BRANCH,sha:R,runId,
    payload:{repository:{...repo,fork:false},after:R,deleted:false}};
  const env={GITHUB_RUN_ATTEMPT:"1",GITHUB_WORKFLOW_SHA:R,GITHUB_WORKFLOW_REF:REPO+"/"+WORKFLOW+"@refs/heads/"+BRANCH};
  const nativeRepo={...repo,default_branch:"main"};
  const branches={main:{name:"main",protected:true,commit:{sha:r.currentMain}},[BRANCH]:{name:BRANCH,protected:true,commit:{sha:R}}};
  const ownRun={id:r.candidateRun,run_attempt:r.candidateAttempt,head_sha:r.candidate,event:"push",
    path:".github/workflows/azure-deploy.yml",head_branch:"feature/reviewed-release-identity-v2-cutover",
    repository:repo,head_repository:repo,status:"completed",conclusion:"success"};
  const publisherRun={id:runId,workflow_id:81,run_attempt:1,event:"push",path:WORKFLOW,head_branch:BRANCH,head_sha:R,
    repository:repo,head_repository:repo,status:"in_progress",conclusion:null};
  const steps=[...SETUP,...CORE,...POSTS].map((name,i)=>({number:i+1,name,
    status:i<SETUP.length+CORE.length-1?"completed":i===SETUP.length+CORE.length-1?"in_progress":"queued",
    conclusion:i<SETUP.length+CORE.length-1?"success":null}));
  const jobs={total_count:1,jobs:[{id:82,run_id:runId,run_attempt:1,head_sha:R,head_branch:BRANCH,
    name:JOB,status:"in_progress",conclusion:null,steps}]};
  const [dep,states]=deployment(REPO,r.candidate,r.nativeDeployment,r.nativeDeploymentStatus);
  const candidateJob={id:83,run_id:r.candidateRun,run_attempt:r.candidateAttempt,head_sha:r.candidate,
    head_branch:ownRun.head_branch,name:"Publish the approved TEST revision",status:"completed",conclusion:"success",
    html_url:"https://github.com/"+REPO+"/actions/runs/"+r.candidateRun+"/job/83"};
  states[0].log_url=states[0].target_url=candidateJob.html_url;
  const [idep,istates]=deployment(IDENTITY,owning.source,owning.deployment,owning.deploymentStatus);
  const ir={id:999,full_name:IDENTITY};
  const publicRows={"/branches/main":{name:"main",protected:true,commit:{sha:owning.source}},
    ["/actions/runs/"+owning.deploymentRun]:{id:owning.deploymentRun,run_attempt:owning.deploymentAttempt,
      path:".github/workflows/azure-deploy.yml",event:"push",head_branch:"main",head_sha:owning.source,
      repository:ir,head_repository:ir,status:"completed",conclusion:"success"},
    ["/actions/runs/"+owning.handoffRun]:{id:owning.handoffRun,run_attempt:1,path:".github/workflows/request-test-email.yml",
      event:"workflow_dispatch",head_branch:"main",head_sha:owning.source,repository:ir,head_repository:ir,
      status:"completed",conclusion:"success"},
    "/deployments?environment=test&per_page=100&page=1":idep,
    ["/deployments/"+owning.deployment+"/statuses?per_page=100&page=1"]:istates};
  const calls=[],post=[],existing=[];
  let reply={id:300,state:"success",context:CONTEXT,target_url:"https://github.com/"+REPO+"/actions/runs/"+runId,
    creator:{type:"Bot",login:"github-actions[bot]",id:42}};
  const github={request:async(route,p)=>{
    calls.push({route,params:p});
    assert.equal(p.owner,"niobium-nz");assert.equal(p.repo,"Niobium.Invoicing");
    let data;
    switch(route){
      case "GET /repos/{owner}/{repo}":data=nativeRepo;break;
      case "GET /repos/{owner}/{repo}/branches/{branch}":data=branches[p.branch];break;
      case "GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}":data={id:81,path:WORKFLOW,state:"active"};break;
      case "GET /repos/{owner}/{repo}/actions/runs/{run_id}":data=p.run_id===runId?publisherRun:ownRun;break;
      case "GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}":data=publisherRun;break;
      case "GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/1/jobs":data=jobs;break;
      case "GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}/jobs":data={total_count:1,jobs:[candidateJob]};break;
      case "GET /repos/{owner}/{repo}/commits/{ref}/statuses":data=existing;break;
      case "GET /repos/{owner}/{repo}/deployments":data=dep;break;
      case "GET /repos/{owner}/{repo}/deployments/{deployment_id}/statuses":data=states;break;
      case "POST /repos/{owner}/{repo}/statuses/{sha}":post.push(p);return {status:201,data:reply};
      default:throw Error("invented unknown native route");
    }
    return {status:200,data:structuredClone(data),headers:{}};
  }};
  return {r,raw,source,proof,owning,context,env,github,post,calls,publicRows,existing,dep,states,jobs,reply,ownRun,publisherRun,candidateJob};
}
async function useFixture(t,f,callback){
  const temp=fs.mkdtempSync(path.join(os.tmpdir(),"identity-v2-publish-invented-"));
  const work=path.join(temp,"scripts"),config=path.join(temp,"config");
  fs.mkdirSync(work,{mode:0o700});fs.mkdirSync(config,{mode:0o700});
  t.after(()=>fs.rmSync(temp,{recursive:true,force:true}));
  for(const name of ["identity-v2-transition-publish.cjs","identity-v2-transition-publisher-phase.cjs","identity-v2-transition-request.cjs",...PYTHON_CLOSURE])
    fs.copyFileSync(path.join(__dirname,name),path.join(work,name));
  fs.writeFileSync(path.join(config,"identity-v2-transition-request.json"),f.raw);
  fs.writeFileSync(path.join(config,"identity-v2-transition-admission.json"),"{}\n");
  // Only the already separately reviewed source adapter is intercepted.
  fs.writeFileSync(path.join(work,"identity-v2-transition-acquire-source.cjs"),
    "exports.ADMISSION='config/identity-v2-transition-admission.json';exports.acquireSource=async()=>("+JSON.stringify(f.source)+");exports.acquireSteadySource=exports.acquireSource;exports.nativeDeploymentPages=require("+JSON.stringify(path.join(__dirname,"identity-v2-transition-acquire-source.cjs"))+").nativeDeploymentPages;");
  const {publish,publishSteady,REFUSAL}=require(path.join(work,"identity-v2-transition-publish.cjs"));
  const request=https.request,old={};
  const keys=["http_proxy","https_proxy","all_proxy","node_use_env_proxy","ssl_cert_file","ssl_cert_dir","sslkeylogfile",
    "node_extra_ca_certs","node_tls_reject_unauthorized","node_options"];
  for(const key of Object.keys(process.env))if(keys.includes(key.toLowerCase())){old[key]=process.env[key];delete process.env[key];}
  https.request=(options,callback)=>{
    assert.equal(options.hostname,"api.github.com");assert.equal(options.agent,false);
    assert.equal(options.rejectUnauthorized,true);assert.equal(options.headers.Authorization,undefined);
    const publicPath=options.path.slice(("/repos/"+IDENTITY).length);
    const data=f.publicRows[publicPath];
    const req=new EventEmitter();req.destroy=()=>{};
    req.end=()=>setImmediate(()=>{
      const raw=Buffer.from(JSON.stringify(data));
      const res=new EventEmitter();res.statusCode=200;res.rawHeaders=["Content-Length",String(raw.length)];
      if(f.publicLinks?.[publicPath])res.rawHeaders.push("Link",f.publicLinks[publicPath]);
      res.destroy=()=>{};callback(res);setImmediate(()=>{res.emit("data",raw);res.emit("end");});
    });
    return req;
  };
  try{
    await callback(f.steady?publishSteady:publish,REFUSAL,{github:f.github,context:f.context,env:f.env,
      sourceText:canon(f.source),proofText:canon(f.proof)});
  }finally{https.request=request;for(const [k,v] of Object.entries(old))process.env[k]=v;}
}
test("exact reviewed source/trigger/current native phase produces one invented fixed POST only",async t=>{
  const f=fixture();
  await useFixture(t,f,async(publish,_r,input)=>{
    const receipt=await publish(input);
    assert.equal(receipt.statusId,300);assert.equal(receipt.run,f.context.runId);
    const {receiptPin,...terminal}=receipt.receipt;assert.equal(receiptPin,digest("identity-v2-native-terminal-receipt",terminal));
    assert.equal(terminal.issuer,"transition");assert.equal(terminal.baseline,f.r.baseline);assert.equal(terminal.main,f.r.currentMain);
    assert.equal(terminal.candidate,f.r.candidate);assert.equal(terminal.source,f.context.sha);assert.equal(terminal.run,f.r.candidateRun);
    assert.equal(f.post.length,1);
    const p=f.post[0];
    assert.equal(p.sha,f.r.candidate);assert.equal(p.context,CONTEXT);assert.equal(p.state,"success");
    assert.equal(p.target_url,"https://github.com/"+REPO+"/actions/runs/"+f.context.runId);
    assert.equal(p.request.retries,0);assert.ok(p.request.signal instanceof AbortSignal);assert.equal(receipt.integrationId,undefined);
  });
});
test("wrong proof/current native/source phase/prior status prevents any invented POST",async t=>{
  for(const mutate of [
    f=>f.proof.owning.source=sha("8"),
    f=>{ // Jointly repinned detached owning tuple and matching hypothetical native currentness.
      const old=f.proof.owning;f.proof.owning={...old,source:sha("8"),deploymentRun:200,handoffRun:201,deployment:60,deploymentStatus:61};
      const {publicationPin,...unsigned}=f.proof;f.proof.publicationPin=digest("identity-v2-protected-publication-proof",unsigned);
      f.publicRows["/branches/main"].commit.sha=sha("8");
      f.publicRows["/actions/runs/200"]={...f.publicRows["/actions/runs/100"],id:200,head_sha:sha("8")};
      f.publicRows["/actions/runs/201"]={...f.publicRows["/actions/runs/101"],id:201,head_sha:sha("8")};
      const [d,s]=deployment(IDENTITY,sha("8"),60,61);
      f.publicRows["/deployments?environment=test&per_page=100&page=1"]=d;f.publicRows["/deployments/60/statuses?per_page=100&page=1"]=s;
    },
    f=>f.states[0].state="inactive",
    f=>f.publicRows["/branches/main"].commit.sha=sha("8"),
    f=>f.jobs.jobs[0].steps[1].conclusion="failure",
    f=>f.jobs.jobs[0].steps.at(-1).name="invented extra",
    f=>f.existing.push({context:CONTEXT,state:"success"}),
    f=>f.env.GITHUB_RUN_ATTEMPT="2"
  ]){
    const f=fixture();mutate(f);
    await useFixture(t,f,async(publish,refusal,input)=>{
      await assert.rejects(publish(input),{message:refusal});
      assert.equal(f.post.length,0);
    });
  }
});
test("uncertain invented write response refuses without any repeat or integration claim",async t=>{
  const f=fixture();f.reply.creator.type="User";
  await useFixture(t,f,async(publish,refusal,input)=>{
    await assert.rejects(publish(input),{message:refusal});
    assert.equal(f.post.length,1);
  });
});

test("prospective protected workflow has one exact request trigger, precheckout trust root and tiny writer",()=>{
  const publisher=fs.readFileSync(path.join(ROOT,".github/workflows/identity-v2-transition-publisher.yml"),"utf8");
  const source=fs.readFileSync(path.join(ROOT,".github/workflows/identity-v2-transition-source-checks.yml"),"utf8");
  assert.ok(publisher.includes("branches: [identity-v2-transition]\n    paths: [config/identity-v2-transition-request.json]"));
  assert.ok(!publisher.includes("workflow_dispatch")&&!publisher.includes("pull_request:"));
  assert.ok(publisher.includes("group: test-deploy")&&publisher.includes("cancel-in-progress: false"));
  assert.ok(publisher.indexOf("Verify exact protected publisher checkout")<publisher.indexOf("uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262"));
  assert.ok(publisher.includes("ref: ${{ github.sha }}")&&publisher.includes("persist-credentials: false"));
  assert.ok(publisher.includes("approved.tree?.sha===c.tree?.sha")&&publisher.includes("diff.files?.length===1"));
  assert.ok(publisher.includes("python3 -I -S -B")&&publisher.includes("with tempfile.TemporaryDirectory"));
  assert.ok(publisher.includes("if hashlib.sha256(data).hexdigest()!=pins[name]:raise ValueError()"));
  assert.equal(publisher.split("require('./scripts/identity-v2-transition-publish.cjs').publish").length-1,1);
  assert.equal((publisher.match(/actions\/github-script@ed597411d8f924073f98dfc5c65a23a2325f34cd/g)||[]).length,3);
  assert.ok(!publisher.includes("actions/github-script@v8")&&!publisher.includes("actions/checkout@v4"));
  assert.ok(publisher.includes("Upload exact categorical publisher receipt")&&publisher.includes("identity-v2-publisher-"));
  assert.ok(!publisher.includes("azure/login")&&!publisher.includes("id-token: write")&&!publisher.includes("environment:"));
  assert.ok(source.includes("pull_request:\n    branches: [identity-v2-transition]"));
  assert.ok(source.includes("name: Identity v2 transition source checks"));
  assert.ok(!source.includes("statuses: write")&&!source.includes("id-token: write")&&!source.includes("workflow_dispatch")
    &&!source.includes("azure/login")&&!source.includes("push:"));
});

test("protected publisher inline checkout trust root admits only exact independently reviewed B/R trees",async()=>{
  const workflow=fs.readFileSync(path.join(ROOT,".github/workflows/identity-v2-transition-publisher.yml"),"utf8");
  const text=workflow.split("      - name: Verify exact protected publisher checkout\n",2)[1]
    .split("          script: |\n",2)[1].split("\n      - name: Checkout exact reviewed protected source",1)[0]
    .split("\n").map(line=>line.slice(12)).join("\n");
  const AsyncFunction=Object.getPrototypeOf(async function(){}).constructor;
  const run=new AsyncFunction("github","context","process",text);
  function nativeFixture(){
    const f=fixture(),repo={id:RID,full_name:REPO};
    const initial=require("./identity-v2-transition-native-source.cjs").INITIAL_TRANSITION;
    const B=f.r.baseline,R=f.context.sha,M=initial.main,Bhead=sha("7"),Rhead=sha("8");
    const trees={B:sha("0"),R:sha("1")};
    const commits={
      [initial.baseline]:{sha:initial.baseline,parents:[{sha:M}],tree:{sha:initial.tree}},[initial.head]:{sha:initial.head,tree:{sha:initial.tree}},
      [B]:{sha:B,parents:[{sha:initial.baseline}],tree:{sha:trees.B}},[R]:{sha:R,parents:[{sha:B}],tree:{sha:trees.R}},
      [Bhead]:{sha:Bhead,tree:{sha:trees.B}},[Rhead]:{sha:Rhead,tree:{sha:trees.R}}};
    const prs={};
    for(const [number,merge,head] of [[initial.pr,initial.baseline,initial.head],[12,B,Bhead],[13,R,Rhead]]){
      prs[number]={number,state:"closed",merged:true,draft:false,merge_commit_sha:merge,
        base:{ref:BRANCH,repo},head:{sha:head,ref:"transition-source/invented-"+number,repo},user:{id:88,login:"invented-author"}};
    }
    const reviews={12:[{id:70,user:{id:965517,login:"5he11",type:"User"},state:"APPROVED",commit_id:Bhead}],
      13:[{id:71,user:{id:965517,login:"5he11",type:"User"},state:"APPROVED",commit_id:Rhead}],
      [initial.pr]:[{id:initial.review,user:{id:965517,login:"5he11",type:"User"},state:"APPROVED",commit_id:initial.head}]};
    const associated={[initial.baseline]:[prs[initial.pr]],[B]:[prs[12]],[R]:[prs[13]]};
    const branches={main:{name:"main",protected:true,commit:{sha:M}},[BRANCH]:{name:BRANCH,protected:true,commit:{sha:R}}};
    const compare={status:"ahead",base_commit:{sha:B},merge_base_commit:{sha:B},ahead_by:1,behind_by:0,
      total_commits:1,commits:[{sha:R}],files:[{filename:"config/identity-v2-transition-request.json",status:"added",sha:sha("6")}]};
    const github={request:async(route,args)=>{
      assert.equal(args.owner,"niobium-nz");assert.equal(args.repo,"Niobium.Invoicing");
      let data;
      switch(route){
        case "GET /repos/{owner}/{repo}":data={...repo,default_branch:"main"};break;
        case "GET /repos/{owner}/{repo}/branches/{branch}":data=branches[args.branch];break;
        case "GET /repos/{owner}/{repo}/git/commits/{commit_sha}":data=commits[args.commit_sha];break;
        case "GET /repos/{owner}/{repo}/commits/{commit_sha}/pulls":data=associated[args.commit_sha];break;
        case "GET /repos/{owner}/{repo}/pulls/{pull_number}":data=prs[args.pull_number];break;
        case "GET /repos/{owner}/{repo}/pulls/{pull_number}/reviews":data=reviews[args.pull_number];break;
        case "GET /repos/{owner}/{repo}/compare/{basehead}":data=compare;break;
        default:throw Error("invented unknown route");
      }
      return {status:200,data:structuredClone(data),headers:{}};
    }};
    return {f,github,commits,prs,reviews,branches,compare,Bhead,Rhead,initial,B,R,associated};
  }
  let x=nativeFixture();
  for(const rows of Object.values(x.associated))rows.push({number:77,state:"open",merge_commit_sha:sha("9")},{number:78,state:"closed",merge_commit_sha:sha("8")},{number:79,state:"open",merge_commit_sha:null});
  await run(x.github,x.f.context,{env:x.f.env});
  for(const mutate of [x=>x.commits[x.Rhead].tree.sha=sha("3"),x=>x.reviews[12].length=0,
    x=>x.commits[x.B].parents[0].sha=x.initial.main,x=>x.commits[x.initial.baseline].tree.sha=sha("3"),
    x=>x.reviews[x.initial.pr][0].id=1,x=>x.associated[x.initial.baseline].push({...x.prs[x.initial.pr],number:99}),
    x=>x.associated[x.B].push({number:99,state:"open",merge_commit_sha:"bad"}),x=>x.associated[x.R][0].merge_commit_sha=sha("9"),
    x=>x.commits[x.B].parents={0:{sha:x.initial.baseline},length:1},
    x=>x.compare.files.push({filename:"scripts/extra",status:"modified"}),x=>x.branches[BRANCH].protected=false]){
    x=nativeFixture();mutate(x);
    await assert.rejects(run(x.github,x.f.context,{env:x.f.env}),{message:"Exact independently reviewed protected publisher checkout refused."});
  }
});


const STEADY_WORKFLOW=".github/workflows/pr-readiness.yml",STEADY_OWNING="config/identity-v2-current-owning.json";
const STEADY_JOB="Verify and publish exact ordinary v2 readiness";
const STEADY_STEPS=["Set up job","Verify exact protected current-main checkout","Checkout exact reviewed current main",
  "Verify independently protected ordinary source and current run","Verify actual native ordinary v2 TEST and owning evidence",
  "Publish exact ordinary v2 status","Materialize exact categorical publisher receipt","Upload exact categorical publisher receipt",
  "Post Checkout exact reviewed current main","Complete job"];
function steadyFixture(){
  const f=fixture();f.steady=true;
  const branch="feature/ordinary-reviewed",r=f.r,main=r.currentMain;
  const raw=Buffer.from(canon({schema:1,identityReceipts:JSON.parse(f.raw).identityReceipts})+"\n");
  f.data={type:"file",path:STEADY_OWNING,encoding:"base64",size:raw.length,content:raw.toString("base64"),
    sha:createHash("sha1").update("blob "+raw.length+"\0").update(raw).digest("hex")};
  const expected={source:main,candidate:r.candidate,branch,candidateRun:r.candidateRun,candidateAttempt:r.candidateAttempt,
    candidateWorkflowBlob:r.candidateWorkflowBlob,candidateInventory:r.candidateInventory,trustedInventory:r.trustedInventory,
    sourceContractPin:r.sourceContractPin,owningDataPin:createHash("sha256").update(raw).digest("hex")};
  f.source={expected,workflowBlob:sha("f"),publisherRun:f.context.runId,rulePin:h("1"),pythonPins:f.source.pythonPins};
  f.proof={schema:1,contract:r.contract,source:main,candidate:r.candidate,branch,run:r.candidateRun,attempt:r.candidateAttempt,
    sourceContractPin:r.sourceContractPin,owningDataPin:expected.owningDataPin,consumerPin:r.consumerShapePin,
    identityBundlePin:r.identityHandoffPin,identityNativePin:h("f"),deployment:r.nativeDeployment,
    deploymentStatus:r.nativeDeploymentStatus,owning:f.owning};
  f.proof.declarationPin=digest("identity-v2-steady-native-proof",f.proof);
  f.context.eventName="workflow_run";f.context.ref="refs/heads/main";f.context.sha=main;
  f.env.GITHUB_WORKFLOW_SHA=main;f.env.GITHUB_WORKFLOW_REF=REPO+"/"+STEADY_WORKFLOW+"@refs/heads/main";
  f.ownRun.head_branch=branch;f.candidateJob.head_branch=branch;Object.assign(f.publisherRun,{head_branch:"main",head_sha:main,path:STEADY_WORKFLOW,event:"workflow_run"});
  const job=f.jobs.jobs[0];Object.assign(job,{name:STEADY_JOB,head_sha:main,head_branch:"main",run_id:f.context.runId,run_attempt:1,
    steps:STEADY_STEPS.map((name,i)=>({name,number:i+1,status:i<5?"completed":i===5?"in_progress":"queued",conclusion:i<5?"success":null}))});
  const request=f.github.request;f.github.request=async(route,p)=>{
    if(route==="GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}")return {status:200,headers:{},data:{id:81,path:STEADY_WORKFLOW,state:"active"}};
    if(route==="GET /repos/{owner}/{repo}/contents/{path}"){
      assert.equal(p.path,STEADY_OWNING);assert.equal(p.ref,r.candidate);return {status:200,headers:{},data:structuredClone(f.data)};
    }
    return request(route,p);
  };
  return f;
}
test("ordinary protected-main exact current source and evidence yields one fixed status and categorical receipt",async t=>{
  const f=steadyFixture();await useFixture(t,f,async(publish,_r,input)=>{
    const result=await publish(input);const {receiptPin,...unsigned}=result;
    assert.equal(receiptPin,digest("identity-v2-native-terminal-receipt",unsigned));
    assert.equal(result.issuer,"steady");assert.equal(result.baseline,f.r.currentMain);assert.equal(result.main,f.r.currentMain);
    assert.equal(result.source,f.r.currentMain);assert.equal(result.candidate,f.r.candidate);
    assert.equal(result.statusId,300);assert.equal(f.post.length,1);assert.equal(result.publisherRun,f.context.runId);
    assert.equal(f.post[0].context,CONTEXT);assert.equal(f.post[0].request.retries,0);
    assert.ok(f.post[0].request.signal instanceof AbortSignal);assert.equal(result.integrationId,undefined);
  });
});
test("ordinary current proof, data, protected publisher phase or mixed status refuses without write",async t=>{
  for(const mutate of [
    f=>f.data.content="YQ==",f=>f.proof.owning={...f.proof.owning,source:sha("8")},
    f=>{ const {declarationPin,...unsigned}=f.proof;unsigned.owning={...unsigned.owning,source:sha("8")};
      f.proof={...unsigned,declarationPin:digest("identity-v2-steady-native-proof",unsigned)};f.publicRows["/branches/main"].commit.sha=sha("8");},
    f=>f.proof.sourceContractPin=h("8"),
    f=>{ // Same candidate SHA, different deployment and foreign exact native job; jointly repin the proof.
      const {declarationPin,...unsigned}=f.proof;unsigned.deployment=440;unsigned.deploymentStatus=450;
      f.proof={...unsigned,declarationPin:digest("identity-v2-steady-native-proof",unsigned)};
      const [d,s]=deployment(REPO,f.r.candidate,440,450);f.dep.splice(0,1,...d);f.states.splice(0,1,...s);
      f.states[0].log_url=f.states[0].target_url="https://github.com/"+REPO+"/actions/runs/999/job/999";
    },f=>f.candidateJob.run_attempt++,f=>f.ownRun.run_attempt++,f=>f.publisherRun.run_attempt++,
    f=>f.jobs.jobs[0].steps[2].conclusion="failure",f=>f.existing.push({context:"Test deployment verified",state:"success"}),
    f=>f.existing.push({context:CONTEXT,state:"success"}),f=>f.states[0].state="inactive"
  ]){const f=steadyFixture();mutate(f);await useFixture(t,f,async(publish,refusal,input)=>{
    await assert.rejects(publish(input),{message:refusal});assert.equal(f.post.length,0);
  });}
});
test("ordinary uncertain native write cannot retry or yield terminal receipt",async t=>{
  const f=steadyFixture();f.reply.creator.type="User";
  await useFixture(t,f,async(publish,refusal,input)=>{
    await assert.rejects(publish(input),{message:refusal});assert.equal(f.post.length,1);
  });
});
test("ordinary protected workflow has immutable actions, exact current checkout, fixed evidence and receipt",()=>{
  const workflow=fs.readFileSync(path.join(ROOT,STEADY_WORKFLOW),"utf8");
  assert.ok(workflow.includes("workflow_run:")&&workflow.includes("feature/reviewed-release-identity-v2-cutover"));
  assert.ok(workflow.includes("ref: ${{ github.workflow_sha }}")&&workflow.includes("persist-credentials: false"));
  const uses=[...workflow.matchAll(/^\s+uses: ([^\n#]+)/gm)].map(x=>x[1].trim());
  assert.equal(uses.length,5);assert.ok(uses.every(v=>/^[A-Za-z0-9_./-]+@[0-9a-f]{40}$/.test(v)));
  assert.equal(workflow.split(".publishSteady(").length-1,1);assert.ok(workflow.includes("acquire_steady_evidence"));
  assert.ok(workflow.includes("identity-v2-publisher-")&&workflow.includes("overwrite: false"));
  assert.ok(!workflow.includes("id-token:")&&!workflow.includes("azure/login")&&!workflow.includes("workflow_dispatch:"));
});

 test("exact protected publication reads complete 708 consumer and 154 owning pages before one invented write",async t=>{
  const f=fixture(),ownPath="/deployments?environment=test&per_page=100&page=",base=f.publicRows[ownPath+"1"][0];
  function rows(head,n,repo){return Array.from({length:n},(_,i)=>{const id=head.id+i;return {...head,id,url:"https://api.github.com/repos/"+repo+"/deployments/"+id,created_at:new Date(Date.parse(head.created_at)-1000*i).toISOString().replace(".000Z","Z")};});}
  function header(page,last,rid){const l=(n,rel)=>`<https://api.github.com/repositories/${rid}/deployments?environment=test&per_page=100&page=${n}>; rel="${rel}"`;const all=[];if(page>1)all.push(l(page-1,"prev"),l(1,"first"));if(page<last)all.push(l(page+1,"next"),l(last,"last"));return all.join(", ");}
  const owningRows=rows(base,154,IDENTITY),consumerRows=rows(f.dep[0],708,REPO);f.publicLinks={};
  for(let page=1;page<=2;page++){f.publicRows[ownPath+page]=owningRows.slice((page-1)*100,page*100);f.publicLinks[ownPath+page]=header(page,2,1286855126);}
  const original=f.github.request;f.github.request=async(route,args)=>{if(route==="GET /repos/{owner}/{repo}/deployments"){assert.equal(args.environment,"test");const page=args.page;return {status:200,data:consumerRows.slice((page-1)*100,page*100),headers:{link:header(page,8,1329624089)}};}return original(route,args);};
  await useFixture(t,f,async(publish,_r,input)=>{await publish(input);assert.equal(f.post.length,1);});
 });
