"use strict";
const test=require("node:test"),assert=require("node:assert/strict");
const {createHash}=require("node:crypto");
const {verifyNativeSource,sourceContractPin,INITIAL_TRANSITION,REFUSAL,PINS,SOURCE_CHECK,MAIN_RULES,CORE_RULES,CANDIDATE_WORKFLOW}=require("./identity-v2-transition-native-source.cjs");
const {BRANCH,REQUEST,WORKFLOW}=require("./identity-v2-transition-request.cjs");
const REPO="niobium-nz/Niobium.Invoicing",RID=1329624089,MAIN=30316505;
const sha=x=>x.repeat(40),h=x=>x.repeat(64);
const repo={id:RID,full_name:REPO};
function canon(v){if(v===null||typeof v!=="object")return JSON.stringify(v);
  if(Array.isArray(v))return "["+v.map(canon).join(",")+"]";
  return "{"+Object.keys(v).sort().map(k=>JSON.stringify(k)+":"+canon(v[k])).join(",")+"}";}
function digest(domain,v){return createHash("sha256").update("identity-v2-native-source:"+domain+"\0","ascii").update(canon(v)).digest("hex");}
function file(path,raw){const blob=createHash("sha1").update("blob "+raw.length+"\0","ascii").update(raw).digest("hex");
  return [{type:"file",path,sha:blob,encoding:"base64",size:raw.length,content:raw.toString("base64")},
    {blob,sha256:createHash("sha256").update(raw).digest("hex")}];}
function tree(path,pin){return {path,type:"blob",mode:"100644",sha:pin.blob};}
function envelope(r){return {schema:2,request:r,identityReceipts:{deploymentZip:Buffer.alloc(22,1).toString("base64"),handoffZip:Buffer.alloc(22,2).toString("base64")}};}
function rule(id,main){
  const params={pull_request:{required_approving_review_count:1,dismiss_stale_reviews_on_push:true,
    required_review_thread_resolution:true,allowed_merge_methods:["squash"],require_code_owner_review:false,
    require_last_push_approval:false,require_extra_approval_for_unattributed_changes:false,required_reviewers:[]},
    required_status_checks:{strict_required_status_checks_policy:true,do_not_enforce_on_create:false,
      required_status_checks:[{context:main?"Test deployment verified":SOURCE_CHECK,integration_id:15368}]},
    required_deployments:{required_deployment_environments:["test"]},code_quality:{severity:"invented"},
    code_coverage:{mode:"invented"}};
  return {id,target:"branch",enforcement:"active",bypass_actors:[],updated_at:"2027-01-02T00:00:00Z",
    conditions:{ref_name:{include:[main?"~DEFAULT_BRANCH":"refs/heads/"+BRANCH],exclude:[]}},
    rules:(main?MAIN_RULES:CORE_RULES).map(type=>Object.hasOwn(params,type)?{type,parameters:params[type]}:{type})};
}
function custody(rule){
  const visible={id:rule.id,target:rule.target,enforcement:rule.enforcement,conditions:rule.conditions,
    rules:rule.rules,updatedAt:new Date(rule.updated_at).toISOString()};
  return {ruleId:rule.id,updatedAt:new Date(rule.updated_at).toISOString(),visiblePin:digest("native-rule-visible",visible),
    adminPin:digest("native-rule-admin-custody",{visible,bypassActors:[]}),bypassEmptyConfirmed:true};
}
function approvals(head){
  const reviews=[{id:70,user:{id:965517,login:"5he11",type:"User"},state:"APPROVED",commit_id:head}];
  return [reviews,digest("reviews",[{id:70,uid:965517,login:"5he11",type:"User",state:"APPROVED",commit:head}])];
}
function pr(n,target,head,base,merge){
  return {number:n,base:{repo,ref:target,sha:base},head:{repo,sha:head,ref:target==="main"?"feature/reviewed-release-invented":"transition-source/invented-"+n},
    draft:false,user:{id:88,login:"invented-author"},state:merge?"closed":"open",merged:!!merge,merge_commit_sha:merge};
}
function fixture(){
  const r={schema:1,repository:REPO,repositoryId:RID,contract:"identity-trigger-only-v2",currentMain:INITIAL_TRANSITION.main,baseline:sha("b"),
    candidate:sha("c"),candidatePR:11,candidateRun:22,candidateAttempt:1,candidateWorkflowBlob:sha("d"),
    sourceContractPin:h("a"),consumerShapePin:h("b"),identityHandoffPin:h("c"),candidateInventory:h("d"),
    trustedInventory:h("e"),nativeDeployment:44,nativeDeploymentStatus:45};
  const [candidateWorkflow,candidateWorkflowPin]=file(CANDIDATE_WORKFLOW,Buffer.from("invented reviewed workflow"));
  r.candidateWorkflowBlob=candidateWorkflowPin.blob;
  const source=sha("e"),baselineHead=sha("f"),requestHead=sha("0"),sourceRuleId=50;
  const [baselineReviews,baselineReviewPin]=approvals(baselineHead),[requestReviews,requestReviewPin]=approvals(requestHead),
    [candidateReviews,candidateReviewPin]=approvals(r.candidate);
  const baselinePR=pr(12,BRANCH,baselineHead,INITIAL_TRANSITION.baseline,r.baseline),
    requestPR=pr(13,BRANCH,requestHead,r.baseline,source),candidatePR=pr(r.candidatePR,"main",r.candidate,r.currentMain,null);
  const mainRule=rule(MAIN,true),sourceRule=rule(sourceRuleId,false);
  const mainRulePins={quality:digest("native-rule-parameters",{severity:"invented"}),coverage:digest("native-rule-parameters",{mode:"invented"})};
  const sourcePins={},baselineFiles={},baselineTree={};
  for(const p of PINS){const [row,pin]=file(p,Buffer.from("invented "+p));sourcePins[p]=pin;baselineFiles[p]=row;baselineTree[p]=tree(p,pin);}
  r.sourceContractPin=sourceContractPin(r,sourcePins,candidateWorkflowPin);
  const [requestFile,requestFilePin]=file(REQUEST,Buffer.from(canon(envelope(r))+"\n"));
  const expected={request:r,source,sourceRuleId,baselinePR:12,baselineHead,requestPR:13,requestHead,
    candidateReviewPin,baselineReviewPin,requestReviewPin,mainRulePins,
    ruleCustody:{main:custody(mainRule),source:custody(sourceRule)},sourcePins,requestFilePin,candidateWorkflowPin};
  const applied=(types,id)=>types.map(type=>({type,ruleset_id:id,ruleset_source_type:"Repository",ruleset_source:REPO}));
  const observed={repository:{...repo,default_branch:"main"},main:{name:"main",protected:true,commit:{sha:r.currentMain}},
    source:{name:BRANCH,protected:true,commit:{sha:source}},mainRule,sourceRule,
    mainApplicable:applied(MAIN_RULES,MAIN),sourceApplicable:applied(CORE_RULES,sourceRuleId),
    baselineCommit:{sha:r.baseline,parents:[{sha:INITIAL_TRANSITION.baseline}]},sourceCommit:{sha:source,parents:[{sha:r.baseline}]},
    candidateCommit:{sha:r.candidate,parents:[{sha:INITIAL_TRANSITION.candidateParent}]},
    baselineAssociated:[baselinePR],requestAssociated:[requestPR],baselinePR,requestPR,baselineReviews,requestReviews,candidatePR,candidateReviews,
    candidateBranch:{name:candidatePR.head.ref,commit:{sha:r.candidate}},
    candidateCompare:{status:"ahead",base_commit:{sha:r.currentMain},merge_base_commit:{sha:r.currentMain},ahead_by:3,behind_by:0},
    requestCompare:{status:"ahead",base_commit:{sha:r.baseline},merge_base_commit:{sha:r.baseline},ahead_by:1,behind_by:0,
      total_commits:1,commits:[{sha:source}],files:[{filename:REQUEST,status:"added",sha:requestFilePin.blob}]},
    baselineFiles,sourceFiles:structuredClone(baselineFiles),baselineTree,sourceTree:structuredClone(baselineTree),
    requestFile,candidateWorkflow,requestTree:tree(REQUEST,requestFilePin),candidateWorkflowTree:tree(CANDIDATE_WORKFLOW,candidateWorkflowPin)};
  return {expected,observed};
}
const {acquireSource,verifyFeatureAdmission,acquireSteadySource,verifyTerminalNative,candidateFromPublisherSignal,pipelineDigest,PIPELINE,ADMISSION,FEATURE,REFUSAL:ACQUISITION_REFUSAL}=require("./identity-v2-transition-acquire-source.cjs");
function addInitial(commits,associated,prs,reviews){
  const i=INITIAL_TRANSITION,p=pr(i.pr,BRANCH,i.head,i.main,i.baseline);
  const [r]=approvals(i.head);r[0].id=i.review;
  commits[i.baseline]={sha:i.baseline,tree:{sha:i.tree},parents:[{sha:i.main}]};
  commits[i.head]={sha:i.head,tree:{sha:i.tree}};
  commits[i.candidateParent]={sha:i.candidateParent,tree:{sha:i.candidateParentTree},parents:[{sha:i.candidate}]};
  associated[i.baseline]=[p];prs[i.pr]=p;reviews[i.pr]=r;
}
function makeTrees(files, trees, counter){
  const root={};
  for(const [path,pin] of Object.entries(files)){
    let dir=root;const parts=path.split("/");
    for(let i=0;i<parts.length-1;i++)dir=dir[parts[i]]??=(Object.create(null));
    dir[parts.at(-1)]={blob:pin.blob};
  }
  function emit(dir){
    const hash=createHash("sha1").update("fictional tree "+counter.next++).digest("hex");
    const tree=Object.entries(dir).map(([path,value])=>Object.hasOwn(value,"blob")?
      {path,mode:"100644",type:"blob",sha:value.blob}:{path,mode:"040000",type:"tree",sha:emit(value)});
    trees[hash]={sha:hash,truncated:false,tree};
    return hash;
  }
  return emit(root);
}
function acquisitionFixture(){
  const f=fixture(), e=f.expected,o=f.observed,r=e.request;
  o.candidatePR.head.ref=FEATURE;o.candidateBranch.name=FEATURE;
  // All reviewed candidate/baseline pipeline paths exactly match;
  // the protected baseline adds only independently reviewed admission data.
  o.baselineFiles[CANDIDATE_WORKFLOW]=o.candidateWorkflow;
  o.sourceFiles[CANDIDATE_WORKFLOW]=o.candidateWorkflow;
  e.sourcePins[CANDIDATE_WORKFLOW]=e.candidateWorkflowPin;
  const pipelinePins={},pipelineFiles={};
  for(const path of PIPELINE){
    if(e.sourcePins[path]){
      pipelinePins[path]=e.sourcePins[path];pipelineFiles[path]=o.baselineFiles[path];
    }else{
      const [row,pin]=file(path,Buffer.from("invented fixed pipeline "+path));
      pipelineFiles[path]=row;pipelinePins[path]=pin;
    }
  }
  r.sourceContractPin=sourceContractPin(r,e.sourcePins,e.candidateWorkflowPin);
  const [updatedRequest,updatedPin]=file(REQUEST,Buffer.from(canon(envelope(r))+"\n"));
  o.requestFile=updatedRequest;e.requestFilePin=updatedPin;
  o.requestCompare.files[0].sha=updatedPin.blob;
  const prePR=pr(14,"main",r.candidate,r.currentMain,null);
  prePR.head.ref="transition-source/invented-candidate";
  const [preReviews]=approvals(r.candidate);
  const admission={schema:1,repositoryId:RID,currentMain:r.currentMain,candidate:r.candidate,
    featureRef:o.candidatePR.head.ref,preReviewPR:14,candidateWorkflowPin:e.candidateWorkflowPin,
    mainRulePins:e.mainRulePins,ruleCustody:e.ruleCustody,pipelinePin:pipelineDigest(Object.fromEntries(Object.entries(pipelinePins).map(([path,pin])=>[path,{blob:pin.blob,mode:"100644"}])))};
  const admissionBytes=Buffer.from(canon(admission)+"\n"),[admissionFile,admissionPin]=file(ADMISSION,admissionBytes);
  const requestBytes=Buffer.from(o.requestFile.content,"base64");
  const baselineFiles={...pipelineFiles,[ADMISSION]:admissionFile};
  const sourceFiles={...pipelineFiles,[ADMISSION]:admissionFile,[REQUEST]:o.requestFile};
  const candidateFiles={...pipelineFiles};
  const files={[r.baseline]:baselineFiles,[e.source]:sourceFiles,[r.candidate]:candidateFiles};
  const counter={next:1},trees={};
  const commits={
    [r.baseline]:{...o.baselineCommit,tree:{sha:makeTrees({...pipelinePins,[ADMISSION]:admissionPin},trees,counter)}},
    [e.source]:{...o.sourceCommit,tree:{sha:makeTrees({...pipelinePins,[ADMISSION]:admissionPin,[REQUEST]:e.requestFilePin},trees,counter)}},
    [r.candidate]:{...o.candidateCommit,tree:{sha:makeTrees(pipelinePins,trees,counter)}}
  };
  commits[e.baselineHead]={sha:e.baselineHead,tree:{sha:commits[r.baseline].tree.sha}};
  commits[e.requestHead]={sha:e.requestHead,tree:{sha:commits[e.source].tree.sha}};
  const branches={main:o.main,[BRANCH]:o.source,[admission.featureRef]:o.candidateBranch,
    [prePR.head.ref]:{name:prePR.head.ref,commit:{sha:r.candidate}}};
  const prRows={[e.baselinePR]:o.baselinePR,[e.requestPR]:o.requestPR,[r.candidatePR]:o.candidatePR,[prePR.number]:prePR};
  const reviews={[e.baselinePR]:o.baselineReviews,[e.requestPR]:o.requestReviews,[r.candidatePR]:o.candidateReviews,[prePR.number]:preReviews};
  const associated={[r.baseline]:o.baselineAssociated,[e.source]:o.requestAssociated};
  addInitial(commits,associated,prRows,reviews);
  const rules={[MAIN]:structuredClone(o.mainRule),[e.sourceRuleId]:structuredClone(o.sourceRule)};
  for(const rule of Object.values(rules))delete rule.bypass_actors;
  const applicable={main:o.mainApplicable,[BRANCH]:o.sourceApplicable};
  const compares={[r.currentMain+"..."+r.candidate]:o.candidateCompare,[r.baseline+"..."+e.source]:o.requestCompare};
  const records=[];
  const github={request:async(route,p)=>{
    assert.equal(p.owner,"niobium-nz");assert.equal(p.repo,"Niobium.Invoicing");
    records.push({route,params:p});
    let data;
    switch(route){
      case "GET /repos/{owner}/{repo}":data=o.repository;break;
      case "GET /repos/{owner}/{repo}/branches/{branch}":data=branches[p.branch];break;
      case "GET /repos/{owner}/{repo}/rulesets/{ruleset_id}":data=rules[p.ruleset_id];break;
      case "GET /repos/{owner}/{repo}/rules/branches/{branch}":data=applicable[p.branch];break;
      case "GET /repos/{owner}/{repo}/git/commits/{commit_sha}":data=commits[p.commit_sha];break;
      case "GET /repos/{owner}/{repo}/commits/{commit_sha}/pulls":data=associated[p.commit_sha];break;
      case "GET /repos/{owner}/{repo}/pulls/{pull_number}":data=prRows[p.pull_number];break;
      case "GET /repos/{owner}/{repo}/pulls/{pull_number}/reviews":data=reviews[p.pull_number];break;
      case "GET /repos/{owner}/{repo}/compare/{basehead}":data=compares[p.basehead];break;
      case "GET /repos/{owner}/{repo}/contents/{path}":data=files[p.ref]?.[p.path];break;
      case "GET /repos/{owner}/{repo}/git/trees/{tree_sha}":data=trees[p.tree_sha];break;
      default:throw new Error("invented unexpected route");
    }
    if(!data)throw new Error("invented missing data");
    return {status:200,headers:{},data:structuredClone(data)};
  }};
  const context={repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},eventName:"push",ref:"refs/heads/"+BRANCH,
    sha:e.source,payload:{repository:{id:RID,full_name:REPO,fork:false},after:e.source,deleted:false}};
  const input={github,context,workflowSha:e.source,workflowRef:REPO+"/"+WORKFLOW+"@refs/heads/"+BRANCH,requestBytes,admissionBytes};
  return {f,input,records,trees,commits,branches,prRows,reviews,associated,rules,applicable,compares,files,admission,pipelinePins};
}
test("actual adapter fixed GET closure only and exact protected result from native supplied data",async()=>{
  const x=acquisitionFixture(),got=await acquireSource(x.input);
  assert.equal(got.requestPin,x.f.expected.requestFilePin.sha256);
  assert.match(got.sourcePin,/^[0-9a-f]{64}$/);
  assert.match(got.admissionPin,/^[0-9a-f]{64}$/);
  assert.equal(got.pipelinePin,x.admission.pipelinePin);assert.ok(Object.isFrozen(got));
  assert.ok(x.records.length<320);
  assert.ok(x.records.every(x=>x.route.startsWith("GET /repos/{owner}/{repo}")));
  assert.equal(got.authority,undefined);
  // The future publisher must compare both independently acquired snapshots.
  const again=await acquireSource(x.input);
  assert.deepEqual(again,got);
});
test("wrong source context or noncanonical request refuses before native route",async()=>{
  for(const mutate of [x=>x.input.context.eventName="workflow_dispatch",x=>x.input.context.ref="refs/heads/main",
    x=>x.input.workflowSha=sha("9"),x=>x.input.context.payload.repository.id=1,
    x=>x.input.requestBytes=Buffer.from("{}"),x=>x.input.admissionBytes=Buffer.from("{}")]){
    const x=acquisitionFixture();mutate(x);
    await assert.rejects(acquireSource(x.input),{message:ACQUISITION_REFUSAL});
    assert.equal(x.records.length,0);
  }
});
test("native route shape and current pre-review, original tree and file drift refuse",async()=>{
  for(const mutate of [
    x=>x.reviews[14].length=0,
    x=>x.prRows[14].head.ref="feature/reviewed-release-invented",
    x=>x.branches["transition-source/invented-candidate"].commit.sha=sha("9"),
    x=>x.associated[x.f.expected.source][0].number="arbitrary",
    x=>x.rules[MAIN].rules.pop(),
    x=>x.applicable[BRANCH].push({...x.applicable[BRANCH][0],ruleset_id:99}),
    x=>x.trees[x.commits[x.f.expected.source].tree.sha].truncated=true,
    x=>x.files[x.f.expected.source][ADMISSION].content="YQ==",
    x=>x.files[x.f.expected.source][REQUEST].content="YQ=="
  ]){
    const x=acquisitionFixture();mutate(x);
    await assert.rejects(acquireSource(x.input),{message:ACQUISITION_REFUSAL});
  }
});
test("ambiguous native pagination is not a complete review/association",async()=>{
  const x=acquisitionFixture(),request=x.input.github.request;
  x.input.github.request=async(route,params)=>{
    const got=await request(route,params);
    if(route.endsWith("/reviews"))got.headers.link='<https://api.github.com/invented>; rel="next"';
    return got;
  };
  await assert.rejects(acquireSource(x.input),{message:ACQUISITION_REFUSAL});
});

function featureFixture(){
  const x=acquisitionFixture(),r=x.f.expected.request;
  x.branches[BRANCH].commit.sha=r.baseline;
  const input={...x.input,baseline:r.baseline,workflowSha:r.candidate,
    workflowRef:REPO+"/"+CANDIDATE_WORKFLOW+"@refs/heads/"+FEATURE,
    context:{...x.input.context,ref:"refs/heads/"+FEATURE,sha:r.candidate,
      payload:{...x.input.context.payload,after:r.candidate}}};
  x.featureInput=input;
  return x;
}
test("reserved exact candidate feature acquires reviewed baseline and identical complete pipeline",async()=>{
  const x=featureFixture(),got=await verifyFeatureAdmission(x.featureInput);
  assert.equal(got.baseline,x.f.expected.request.baseline);
  assert.equal(got.currentMain,x.f.expected.request.currentMain);
  assert.equal(got.candidate,x.f.expected.request.candidate);
  assert.equal(got.pipelinePin,x.admission.pipelinePin);
  assert.equal(got.authority,undefined);
  assert.ok(x.records.length<100);
  assert.equal(x.records.filter(x=>x.route.endsWith("/contents/{path}")).length,2);
});
test("one fixed actual predecessor and separate successor native review required",async()=>{
  const i=INITIAL_TRANSITION;
  for(const mutate of [
    x=>x.commits[x.f.expected.request.baseline].parents[0].sha=i.main,
    x=>x.commits[x.f.expected.request.candidate].parents[0].sha=i.main,
    x=>x.commits[x.f.expected.request.candidate].parents.push({sha:sha("9")}),
    x=>x.commits[x.f.expected.request.candidate].parents={0:{sha:i.candidateParent},length:1},
    x=>x.commits[x.f.expected.request.baseline].parents={0:{sha:i.baseline},length:1},
    x=>x.commits[i.baseline].parents={0:{sha:i.main},length:1},
    x=>x.commits[i.baseline].parents[0].sha=sha("9"),
    x=>x.commits[i.head].tree.sha=sha("9"),
    x=>x.commits[i.candidateParent].tree.sha=sha("9"),
    x=>x.commits[i.candidateParent].parents[0].sha=i.main,
    x=>x.associated[i.baseline][0].number=198,
    x=>x.reviews[i.pr][0].id=1,
    x=>x.reviews[i.pr][0].state="DISMISSED"
  ]){
    let x=featureFixture();mutate(x);await assert.rejects(verifyFeatureAdmission(x.featureInput),{message:ACQUISITION_REFUSAL});
    x=acquisitionFixture();mutate(x);await assert.rejects(acquireSource(x.input),{message:ACQUISITION_REFUSAL});
  }
});
function related(){return [{number:77,state:"open",merge_commit_sha:sha("9")},{number:78,state:"closed",merge_commit_sha:sha("8")},{number:79,state:"open",merge_commit_sha:null}];}
test("actual acquisition and feature accept related associations but only exact owning merge",async()=>{
  for(const route of ["feature","publisher"]){
    let x=route==="feature"?featureFixture():acquisitionFixture(),call=route==="feature"?verifyFeatureAdmission:acquireSource,input=route==="feature"?x.featureInput:x.input;
    for(const rows of Object.values(x.associated))rows.push(...related());
    assert.ok(await call(input));
    for(const change of [
      rows=>rows.push({...rows[0],number:98}),rows=>rows.push({number:98,state:"open",merge_commit_sha:"invalid"}),
      rows=>{rows[0].merge_commit_sha=sha("9");},rows=>{rows[0].state="open";},rows=>{rows[0].base.ref="main";},
      rows=>{rows[0].head.repo={id:1,full_name:"foreign/repo"};}
    ]){
      x=route==="feature"?featureFixture():acquisitionFixture();input=route==="feature"?x.featureInput:x.input;
      change(x.associated[INITIAL_TRANSITION.baseline]);await assert.rejects(call(input));
    }
  }
});
test("new feature scope or stale advanced transition branch cannot enter admission",async()=>{
  for(const mutate of [
    x=>x.featureInput.context.ref="refs/heads/feature/other",
    x=>x.featureInput.workflowSha=sha("9"),
    x=>x.branches[BRANCH].commit.sha=x.f.expected.source,
    x=>x.branches.main.commit.sha=sha("9"),
    x=>x.reviews[14].length=0,
    x=>x.prRows[14].merged=true,
    x=>x.files[x.f.expected.request.candidate][PIPELINE[0]].content="YQ==",
    x=>x.files[x.f.expected.request.baseline][ADMISSION].content="YQ=="
  ]){
    const x=featureFixture();mutate(x);
    await assert.rejects(verifyFeatureAdmission(x.featureInput),{message:ACQUISITION_REFUSAL});
  }
});

test("ordinary publisher guard consumes only fixed protected local admission for reserved candidate",async()=>{
  const fs=require("node:fs"),os=require("node:os"),path=require("node:path");
  const temp=fs.mkdtempSync(path.join(os.tmpdir(),"identity-v2-invented-"));
  try{
    const scripts=path.join(temp,"scripts"),config=path.join(temp,"config");
    fs.mkdirSync(scripts,{mode:0o700});fs.mkdirSync(config,{mode:0o700});
    for(const name of ["test-publisher.cjs","test-promotion.cjs","delivery-policy.cjs",
      "reviewed-pipeline-activation.cjs","identity-v2-transition-acquire-source.cjs",
      "identity-v2-transition-native-source.cjs","identity-v2-transition-request.cjs"])
      fs.copyFileSync(path.join(__dirname,name),path.join(scripts,name));
    const x=featureFixture(),r=x.f.expected.request;
    fs.writeFileSync(path.join(temp,ADMISSION),x.featureInput.admissionBytes,{mode:0o600});
    let ordinaryRoleCalls=0;
    x.input.github.rest={repos:{
      getCollaboratorPermissionLevel:async()=>{ordinaryRoleCalls++;return {data:{role_name:"maintain"}};},
      getBranch:async({branch})=>({data:x.branches[branch]}),
      compareCommits:async({base,head})=>({data:x.compares[base+"..."+head]}),
      getContent:async({ref,path})=>({data:x.files[ref][path]})
    }};
    const oldSha=process.env.GITHUB_WORKFLOW_SHA,oldRef=process.env.GITHUB_WORKFLOW_REF;
    process.env.GITHUB_WORKFLOW_SHA=x.featureInput.workflowSha;process.env.GITHUB_WORKFLOW_REF=x.featureInput.workflowRef;
    try{
      const {authorizePublisher}=require(path.join(scripts,"test-publisher.cjs"));
      const context={...x.featureInput.context,actor:"invented-maintainer"};
      const args={github:x.input.github,context,trustedSha:r.baseline,triggeringActor:"invented-maintainer"};
      assert.equal(await authorizePublisher(args),"active");
      assert.equal(ordinaryRoleCalls,1);
      x.branches[BRANCH].commit.sha=x.f.expected.source;
      await assert.rejects(authorizePublisher(args));
      assert.equal(ordinaryRoleCalls,1);
      fs.unlinkSync(path.join(temp,ADMISSION));
      await assert.rejects(authorizePublisher(args));
      assert.equal(ordinaryRoleCalls,1);
    }finally{
      if(oldSha===undefined)delete process.env.GITHUB_WORKFLOW_SHA;else process.env.GITHUB_WORKFLOW_SHA=oldSha;
      if(oldRef===undefined)delete process.env.GITHUB_WORKFLOW_REF;else process.env.GITHUB_WORKFLOW_REF=oldRef;
    }
  }finally{fs.rmSync(temp,{recursive:true,force:true});}
});

test("exact trusted harness selects protected successor for reserved feature and main for ordinary feature",async()=>{
  const fs=require("node:fs"),path=require("node:path"),AsyncFunction=Object.getPrototypeOf(async function(){}).constructor;
  for(const file of [".github/workflows/azure-deploy.yml",".github/reviewed-pipelines/azure-deploy.yml"]){
    const text=fs.readFileSync(path.resolve(__dirname,"..",file),"utf8");
    const block=text.split("- name: Resolve reviewed test harness",2)[1].split("\n      -",1)[0];
    const script=block.split("script: |\n",2)[1].split("\n").map(line=>line.slice(12)).join("\n");
    async function run(reserved,expected,main,transition){
      const selected=[],calls=[];
      const github={rest:{repos:{getBranch:async({branch})=>{calls.push(branch);return {data:branch==="main"?main:transition};}}}};
      const core={setOutput:(key,value)=>selected.push([key,value])};
      await new AsyncFunction("github","context","core",script.replace("${{ needs.publisher.outputs.main }}",expected))(
        github,{repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},ref:reserved?"refs/heads/"+FEATURE:"refs/heads/feature/ordinary"},core);
      return {selected,calls};
    }
    const m={name:"main",protected:true,commit:{sha:INITIAL_TRANSITION.main}},
      b={name:BRANCH,protected:true,commit:{sha:sha("b")}};
    assert.deepEqual(await run(true,sha("b"),m,b),{selected:[["sha",sha("b")]],calls:["main",BRANCH]});
    assert.deepEqual(await run(false,m.commit.sha,m,b),{selected:[["sha",m.commit.sha]],calls:["main"]});
    for(const args of [[true,m.commit.sha,m,b],[true,INITIAL_TRANSITION.baseline,m,{...b,commit:{sha:INITIAL_TRANSITION.baseline}}],
      [true,sha("b"),{...m,commit:{sha:sha("9")}},b],[true,sha("b"),m,{...b,protected:false}],
      [true,sha("b"),m,{...b,commit:{sha:sha("9")}}],[false,sha("b"),m,b],[false,m.commit.sha,{...m,protected:false},b]])
      await assert.rejects(run(...args));
  }
});
test("embedded precheckout native association selector accepts unrelated and refuses ambiguous/malformed owner",()=>{
  const fs=require("node:fs"),path=require("node:path");
  for(const file of [".github/workflows/azure-deploy.yml",".github/reviewed-pipelines/azure-deploy.yml"]){
    const text=fs.readFileSync(path.resolve(__dirname,"..",file),"utf8");
    const body=text.split("function associatedMerge(rows,sha){",2)[1].split("\n              }",1)[0];
    const fn=new Function("need","id","hex","transition","sameRepo","return function associatedMerge(rows,sha){"+body+"\n}")(
      x=>{if(!x)throw Error("refused");},x=>Number.isSafeInteger(x)&&x>0,(x,n)=>typeof x==="string"&&x.length===n&&/^[0-9a-f]+$/.test(x),BRANCH,x=>x?.id===RID&&x?.full_name===REPO);
    const i=INITIAL_TRANSITION,row=pr(i.pr,BRANCH,i.head,i.main,i.baseline);
    assert.equal(fn([...related(),row],i.baseline).number,i.pr);
    for(const rows of [[...related()],[row,{...row,number:200}],[row,{number:200,state:"open",merge_commit_sha:"bad"}],[{...row,state:"open"}],[{...row,base:{...row.base,ref:"main"}}]])
      assert.throws(()=>fn(rows,i.baseline));
  }
});
test("both exact prospective workflows select fixed transition branch only for two early checkouts",()=>{
  const fs=require("node:fs"),path=require("node:path");
  const root=path.resolve(__dirname,"..");
  for(const file of [".github/workflows/azure-deploy.yml",".github/reviewed-pipelines/azure-deploy.yml"]){
    const content=fs.readFileSync(path.join(root,file),"utf8");
    for(const expression of ["steps.transition.outputs.baseline","needs.admit.outputs.transition-sha"]){
      const literal="ref: ${{ github.ref == 'refs/heads/"+FEATURE+"' && "+expression+" || 'refs/heads/main' }}";
      assert.equal(content.split(literal).length-1,1);
    }
    assert.ok(content.indexOf("Select exact protected v2 baseline before checkout")<content.indexOf("uses: actions/checkout@v4"));
    assert.ok(content.indexOf("Require exact selected v2 baseline SHA")<content.indexOf("uses: actions/checkout@v4"));
    assert.ok(content.includes("needs: [admit, verify]"));
    assert.equal(content.split('test "${#BASELINE_SHA}" -eq 40').length-1,2);
    assert.equal(content.split("ref: ${{ needs.publisher.outputs.main }}").length-1,3);
    assert.equal(content.split("ref: ${{ steps.source.outputs.sha }}").length-1,1);
    assert.equal(content.split("require('./scripts/test-publisher.cjs').verifyTestRun").length-1,4);
    assert.equal(content.split("require('./scripts/test-publisher.cjs').preflightFeaturePush").length-1,1);
    assert.equal(content.split("require('./scripts/test-publisher.cjs').authorizePublisher").length-1,1);
    for(const name of ["identity-v2-transition-request.test.cjs","identity-v2-transition-native-source.test.cjs",
      "identity-v2-transition-publisher-phase.test.cjs","identity-v2-transition-acquire-source.test.cjs"])
      assert.equal(content.split("scripts/"+name).length-1,1);
  }
});

test("actual read-only omission accepted only with separate reviewed custody, visible rule drift refuses",async()=>{
  const x=featureFixture();
  assert.equal(Object.hasOwn(x.rules[MAIN],"bypass_actors"),false);
  assert.equal(Object.hasOwn(x.rules[x.f.expected.sourceRuleId],"bypass_actors"),false);
  assert.equal((await verifyFeatureAdmission(x.featureInput)).candidate,x.f.expected.request.candidate);
  for(const mutate of [
    x=>x.rules[MAIN].updated_at="2027-01-02T00:00:01Z",
    x=>x.rules[x.f.expected.sourceRuleId].bypass_actors=[{actor_id:1}],
    x=>{delete x.admission.ruleCustody;
        x.featureInput.admissionBytes=Buffer.from(canon(x.admission)+"\n");},
    x=>{x.admission.ruleCustody.main.bypassEmptyConfirmed=false;
        x.featureInput.admissionBytes=Buffer.from(canon(x.admission)+"\n");},
    x=>{x.admission.ruleCustody.main.adminPin=h("9");
        x.featureInput.admissionBytes=Buffer.from(canon(x.admission)+"\n");
        const [row]=file(ADMISSION,x.featureInput.admissionBytes);
        const baseline=x.f.expected.request.baseline;
        x.files[baseline][ADMISSION]=row;
        const tree=Object.values(x.trees).flatMap(t=>t.tree).find(e=>e.path==="identity-v2-transition-admission.json");
        tree.sha=row.sha;}
  ]){
    const y=featureFixture();mutate(y);
    await assert.rejects(verifyFeatureAdmission(y.featureInput),{message:ACQUISITION_REFUSAL});
  }
});

function inlineBootstrap(){
  const fs=require("node:fs"),path=require("node:path"),root=path.resolve(__dirname,"..");
  const extract=file=>fs.readFileSync(path.join(root,file),"utf8")
    .split("      - name: Select exact protected v2 baseline before checkout\n",2)[1]
    .split("          script: |\n",2)[1].split("\n      - name: Require exact selected v2 baseline SHA",1)[0]
    .split("\n").map(line=>line.slice(12)).join("\n");
  const script=extract(".github/workflows/azure-deploy.yml");
  assert.equal(script,extract(".github/reviewed-pipelines/azure-deploy.yml"));
  const AsyncFunction=Object.getPrototypeOf(async function(){}).constructor;
  return new AsyncFunction("github","context","core","process","require",script);
}
test("actual inline bootstrap establishes independently approved immutable baseline before checkout",async()=>{
  const x=featureFixture(),outputs={};
  await inlineBootstrap()(x.input.github,x.featureInput.context,{setOutput:(k,v)=>{outputs[k]=v;}},
    {env:{GITHUB_WORKFLOW_SHA:x.featureInput.workflowSha,GITHUB_WORKFLOW_REF:x.featureInput.workflowRef}},require);
  assert.deepEqual(outputs,{baseline:x.f.expected.request.baseline});
  assert.ok(x.records.every(r=>r.route.startsWith("GET /repos/{owner}/{repo}")));
});
test("inline precheckout refuses altered approved tree, rule custody, pre-review or current branch",async()=>{
  for(const mutate of [
    x=>x.commits[x.f.expected.baselineHead].tree.sha=sha("9"),
    x=>x.rules[MAIN].updated_at="2027-01-02T00:00:01Z",
    x=>x.reviews[14].length=0,
    x=>x.branches[BRANCH].commit.sha=x.f.expected.source,
    x=>x.files[x.f.expected.request.candidate][CANDIDATE_WORKFLOW].content="YQ=="
  ]){
    const x=featureFixture(),outputs={};mutate(x);
    await assert.rejects(inlineBootstrap()(x.input.github,x.featureInput.context,{setOutput:(k,v)=>{outputs[k]=v;}},
      {env:{GITHUB_WORKFLOW_SHA:x.featureInput.workflowSha,GITHUB_WORKFLOW_REF:x.featureInput.workflowRef}},require),
      {message:"Exact independent protected v2 baseline refused."});
    assert.deepEqual(outputs,{});
  }
});


const STEADY_WORKFLOW=".github/workflows/pr-readiness.yml",OWNING_DATA="config/identity-v2-current-owning.json";
function steadyFixture(){
  const source=sha("a"),candidate=sha("c"),branch="feature/ordinary-reviewed",run=222,publisher=223;
  const repoRow={...repo,default_branch:"main",private:false,fork:false};
  const files={},pins={};for(const p of PIPELINE){[files[p],pins[p]]=file(p,Buffer.from("invented "+p));}
  const [data,dp]=file(OWNING_DATA,Buffer.from("invented categorical data"));
  const trees={},count={next:1},commits={
    [source]:{sha:source,tree:{sha:makeTrees(pins,trees,count)}},
    [candidate]:{sha:candidate,tree:{sha:makeTrees({...pins,[OWNING_DATA]:dp},trees,count)}}};
  const branches={main:{name:"main",protected:true,commit:{sha:source}},[branch]:{name:branch,commit:{sha:candidate}}};
  const mainRule=rule(MAIN,true);delete mainRule.bypass_actors;
  mainRule.rules.find(r=>r.type==="required_status_checks").parameters.required_status_checks[0].context="Identity trigger-only TEST deployment verified";
  mainRule.rules.find(r=>r.type==="code_quality").parameters={severity:"all"};
  mainRule.rules.find(r=>r.type==="code_coverage").parameters={max_coverage_drop:10,minimum_coverage:80};
  const applied=mainRule.rules.map(r=>({...structuredClone(r),ruleset_id:MAIN,ruleset_source_type:"Repository",ruleset_source:REPO}));
  const rows={
    [run]:{id:run,workflow_id:80,run_attempt:1,head_branch:branch,head_sha:candidate,path:CANDIDATE_WORKFLOW,event:"push",
      status:"completed",conclusion:"success",repository:repo,head_repository:repo},
    [publisher]:{id:publisher,workflow_id:81,run_attempt:1,head_branch:"main",head_sha:source,path:STEADY_WORKFLOW,event:"workflow_run",
      status:"in_progress",conclusion:null,repository:repo,head_repository:repo}};
  const event={...structuredClone(rows[run])},context={repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},eventName:"workflow_run",
    ref:"refs/heads/main",sha:source,runId:publisher,payload:{repository:repoRow,action:"completed",workflow_run:event}};
  const calls=[],github={request:async(route,p)=>{
    calls.push(route);assert.ok(route.startsWith("GET "));assert.equal(p.owner,"niobium-nz");assert.equal(p.repo,"Niobium.Invoicing");
    let out;
    switch(route){
      case "GET /repos/{owner}/{repo}":out=repoRow;break;
      case "GET /repos/{owner}/{repo}/branches/{branch}":out=branches[p.branch];break;
      case "GET /repos/{owner}/{repo}/rulesets/{ruleset_id}":out=mainRule;break;
      case "GET /repos/{owner}/{repo}/rules/branches/{branch}":out=applied;break;
      case "GET /repos/{owner}/{repo}/actions/runs/{run_id}":out=rows[p.run_id];break;
      case "GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}":out=p.workflow_id==="pr-readiness.yml"?{id:81,path:STEADY_WORKFLOW,state:"active"}:{id:80,path:CANDIDATE_WORKFLOW,state:"active"};break;
      case "GET /repos/{owner}/{repo}/git/commits/{commit_sha}":out=commits[p.commit_sha];break;
      case "GET /repos/{owner}/{repo}/git/trees/{tree_sha}":out=trees[p.tree_sha];break;
      case "GET /repos/{owner}/{repo}/contents/{path}":out=p.ref===source?files[p.path]:p.ref===candidate&&p.path===OWNING_DATA?data:undefined;break;
      default:throw new Error("invented unexpected route");
    }
    if(!out)throw new Error("invented missing data");return {status:200,headers:{},data:structuredClone(out)};
  }};
  return {input:{github,context,workflowSha:source,workflowRef:REPO+"/"+STEADY_WORKFLOW+"@refs/heads/main",attempt:"1"},
    calls,source,candidate,branch,run,publisher,rows,event,mainRule,applied,branches,commits,trees,files,pins,data,dp};
}
test("ordinary protected-main source admission exact registry, own current run and bounded owning data",async()=>{
  const f=steadyFixture(),got=await acquireSteadySource(f.input);
  assert.equal(got.expected.source,f.source);assert.equal(got.expected.candidate,f.candidate);assert.equal(got.expected.branch,f.branch);
  assert.equal(got.expected.owningDataPin,f.dp.sha256);assert.equal(got.publisherRun,f.publisher);
  assert.equal(got.workflowBlob,f.pins[STEADY_WORKFLOW].blob);assert.equal(Object.keys(got.pythonPins).length,9);
  assert.ok(f.calls.length<320);assert.equal(got.authority,undefined);
});
test("ordinary source rejects immutable pipeline, branch, status rule and publisher drift before evidence",async()=>{
  for(const change of [
    f=>f.event.head_branch=FEATURE,f=>f.event.head_branch="feature/x\u2028",f=>f.input.attempt="2",
    f=>f.input.workflowSha=sha("9"),f=>f.event.repository={id:1,full_name:"invented/foreign"},f=>f.event.workflow_id=999,f=>f.rows[f.run].run_attempt++,f=>f.rows[f.publisher].head_sha=sha("9"),
    f=>f.branches.main.protected=false,f=>f.mainRule.bypass_actors=[{actor_id:1}],
    f=>f.mainRule.rules.find(r=>r.type==="required_status_checks").parameters.required_status_checks[0].context="Test deployment verified",
    f=>f.applied.find(r=>r.type==="required_deployments").parameters.required_deployment_environments=["invented"],
    f=>{for(const rows of [f.mainRule.rules,f.applied])rows.find(r=>r.type==="code_quality").parameters={severity:"critical"};},
    f=>{for(const rows of [f.mainRule.rules,f.applied])rows.find(r=>r.type==="code_coverage").parameters={max_coverage_drop:99,minimum_coverage:1};},
    f=>f.trees[f.commits[f.candidate].tree.sha].truncated=true,
    f=>f.files[STEADY_WORKFLOW].content="YQ==",f=>f.data.content="YQ=="
  ]){const f=steadyFixture();change(f);await assert.rejects(acquireSteadySource(f.input),{message:ACQUISITION_REFUSAL});}
  const f=steadyFixture(),request=f.input.github.request;let count=0;
  f.input.github.request=async(route,p)=>{const response=await request(route,p);if(route.endsWith("/rulesets/{ruleset_id}")&&++count===2)response.data.updated_at="2027-01-02T00:01:00Z";return response;};
  await assert.rejects(acquireSteadySource(f.input),{message:ACQUISITION_REFUSAL});
});


function terminalFixture(kind="steady",mode="current"){
  const oldMain=kind==="transition"?INITIAL_TRANSITION.main:sha("a"),currentMain=mode==="current"?oldMain:sha("9"),candidate=sha("c"),baseline=kind==="steady"?oldMain:sha("b"),
    source=kind==="steady"?oldMain:sha("d"),branch=kind==="steady"?"main":BRANCH,feature=kind==="steady"?"feature/ordinary-reviewed":FEATURE;
  const publisherRun=77,candidateRun=22,publisherJob=88,statusId=99;
  const path=kind==="steady"?STEADY_WORKFLOW:WORKFLOW;
  const [wf,wfp]=file(path,Buffer.from("invented exact protected publisher")),files={[source]:{[path]:wf}},trees={},count={next:1},commits={};
  const row={schema:1,contract:"identity-trigger-only-v2",issuer:kind,source,main:oldMain,baseline,candidate,branch:feature,run:candidateRun,
    attempt:2,sourceContractPin:h("1"),owningInputPin:h("2"),consumerPin:h("3"),identityBundlePin:h("4"),identityNativePin:h("5"),
    owning:{source:sha("8"),deploymentRun:50,deploymentAttempt:1,handoffRun:51,deployment:52,deploymentStatus:53},deployment:44,
    deploymentStatus:45,publisherRun,publisherAttempt:1,publisherJob,workflowBlob:wfp.blob,issuerSourcePin:h("6"),phasePin:h("7"),proofPin:h("8"),statusId};
  const associated={},prs={},reviews={},compares={};
  if(kind==="steady"){
    const [data,dp]=file(OWNING_DATA,Buffer.from("invented bounded owning data"));row.owningInputPin=dp.sha256;files[candidate]={[OWNING_DATA]:data};
    commits[source]={sha:source,tree:{sha:makeTrees({[path]:wfp},trees,count)}};commits[candidate]={sha:candidate,tree:{sha:makeTrees({[OWNING_DATA]:dp},trees,count)}};
  }else{
    const r={schema:1,repository:REPO,repositoryId:RID,contract:row.contract,currentMain:oldMain,baseline,candidate,candidatePR:11,
      candidateRun,candidateAttempt:2,candidateWorkflowBlob:sha("e"),sourceContractPin:row.sourceContractPin,
      consumerShapePin:row.consumerPin,identityHandoffPin:row.identityBundlePin,candidateInventory:h("a"),trustedInventory:h("b"),
      nativeDeployment:row.deployment,nativeDeploymentStatus:row.deploymentStatus};
    const [request,rp]=file(REQUEST,Buffer.from(canon(envelope(r))+"\n"));row.owningInputPin=rp.sha256;files[source][REQUEST]=request;
    const bt=makeTrees({[path]:wfp},trees,count),rt=makeTrees({[path]:wfp,[REQUEST]:rp},trees,count);
    commits[baseline]={sha:baseline,parents:[{sha:INITIAL_TRANSITION.baseline}],tree:{sha:bt}};commits[source]={sha:source,parents:[{sha:baseline}],tree:{sha:rt}};
    for(const [n,merge,head,parent,t] of [[12,baseline,sha("6"),INITIAL_TRANSITION.baseline,bt],[13,source,sha("7"),baseline,rt]]){
      const p=pr(n,BRANCH,head,parent,merge);prs[n]=p;reviews[n]=approvals(head)[0];associated[merge]=[p];commits[head]={sha:head,tree:{sha:t}};
    }
    addInitial(commits,associated,prs,reviews);
    commits[candidate]={sha:candidate,parents:[{sha:INITIAL_TRANSITION.candidateParent}]};
    compares[baseline+"..."+source]={status:"ahead",base_commit:{sha:baseline},merge_base_commit:{sha:baseline},ahead_by:1,behind_by:0,
      total_commits:1,commits:[{sha:source}],files:[{filename:REQUEST,status:"added",sha:rp.blob}]};
  }
  if(mode==="historical")compares[oldMain+"..."+currentMain]={status:"ahead",base_commit:{sha:oldMain},merge_base_commit:{sha:oldMain},behind_by:0};
  const currentRule=rule(MAIN,true);delete currentRule.bypass_actors;
  currentRule.rules.find(r=>r.type==="required_status_checks").parameters.required_status_checks[0].context="Identity trigger-only TEST deployment verified";
  currentRule.rules.find(r=>r.type==="code_quality").parameters={severity:"all"};currentRule.rules.find(r=>r.type==="code_coverage").parameters={max_coverage_drop:10,minimum_coverage:80};
  const applied=currentRule.rules.map(r=>({...structuredClone(r),ruleset_id:MAIN,ruleset_source_type:"Repository",ruleset_source:REPO}));
  if(kind==="steady"&&mode==="current")row.issuerSourcePin=digest("steady-visible-main-rule",{id:MAIN,conditions:currentRule.conditions,rules:currentRule.rules,updatedAt:new Date(currentRule.updated_at).toISOString()});
  row.receiptPin=h("9");
  const status={id:statusId,context:"Identity trigger-only TEST deployment verified",state:"success",creator:{type:"Bot",login:"github-actions[bot]",id:1},
    target_url:"https://github.com/"+REPO+"/actions/runs/"+publisherRun,created_at:"2027-01-02T00:02:00Z"};
  const statuses=[status];if(kind==="transition")statuses.push({id:100,context:"Test deployment verified",state:"failure"});
  const publisher={id:publisherRun,run_attempt:1,workflow_id:90,head_branch:branch,head_sha:source,path,event:kind==="steady"?"workflow_run":"push",
    repository:repo,head_repository:repo,status:"completed",conclusion:"success",run_started_at:"2027-01-02T00:01:00Z",updated_at:"2027-01-02T00:04:00Z"};
  const candidateNative={id:candidateRun,run_attempt:2,workflow_id:91,head_branch:feature,head_sha:candidate,path:CANDIDATE_WORKFLOW,event:"push",repository:repo,head_repository:repo,status:"completed",conclusion:"success"};
  const steps=kind==="steady"?["Set up job","Verify exact protected current-main checkout","Checkout exact reviewed current main","Verify independently protected ordinary source and current run","Verify actual native ordinary v2 TEST and owning evidence","Publish exact ordinary v2 status"]:
    ["Set up job","Verify exact protected publisher checkout","Checkout exact reviewed protected source","Verify independently reviewed protected source and request","Verify actual exact current TEST and Identity v2 handoff evidence","Publish exact v2 transition status"];
  steps.push("Materialize exact categorical publisher receipt","Upload exact categorical publisher receipt",kind==="steady"?"Post Checkout exact reviewed current main":"Post Checkout exact reviewed protected source","Complete job");
  const pj={id:publisherJob,run_id:publisherRun,run_attempt:1,head_sha:source,head_branch:branch,name:kind==="steady"?"Verify and publish exact ordinary v2 readiness":"Verify and publish exact reviewed v2 transition evidence",status:"completed",conclusion:"success",
    steps:steps.map((name,i)=>({name,number:i+1,status:"completed",conclusion:"success"}))};
  const names=["Admit current repository feature push","Build and local tests","Verify deployment source on reviewed main","Prepare TEST OAuth on reviewed main","Publish the approved TEST revision","Deploy test and run integration","Verify trusted deployed integration"];
  const named={"Build and local tests":"Validate exact local v2 test inventories","Publish the approved TEST revision":"Upload package custody digest receipt (test)","Deploy test and run integration":"Run deployed integration tests","Verify trusted deployed integration":"Run trusted deployed integration tests at "+baseline};
  const cj=names.map((name,i)=>({id:1000+i,run_id:candidateRun,run_attempt:2,head_sha:candidate,head_branch:feature,name,status:"completed",conclusion:"success",steps:named[name]?[{name:named[name],status:"completed",conclusion:"success"}]:[]}));
  const apiUrl="https://api.github.com/repos/"+REPO,publish=cj.find(j=>j.name==="Publish the approved TEST revision");
  publish.html_url="https://github.com/"+REPO+"/actions/runs/"+candidateRun+"/job/"+publish.id;
  const deployments=[{id:row.deployment,sha:candidate,environment:"test",repository_url:apiUrl,url:apiUrl+"/deployments/"+row.deployment,created_at:"2027-01-02T00:00:00Z"}];
  const deploymentStatuses=[{id:row.deploymentStatus,state:"success",environment:"test",repository_url:apiUrl,deployment_url:deployments[0].url,url:deployments[0].url+"/statuses/"+row.deploymentStatus,created_at:"2027-01-02T00:01:00Z",log_url:publish.html_url,target_url:publish.html_url}];
  const branches={main:{name:"main",protected:true,commit:{sha:currentMain}},[feature]:{name:feature,commit:{sha:candidate}}};
  const original={receipt:row,artifact:123,size:1024,digest:h("a"),memberDigest:h("b"),createdAt:"2027-01-02T00:03:00Z"};
  let archiveReads=0;
  const api={repo:async()=>({...repo,default_branch:"main"}),branch:async n=>structuredClone(branches[n]),rule:async()=>structuredClone(currentRule),applicable:async()=>structuredClone(applied),
    statuses:async()=>structuredClone(statuses),deployments:async()=>structuredClone(deployments),deploymentStatuses:async()=>structuredClone(deploymentStatuses),run:async n=>structuredClone(n===publisherRun?publisher:candidateNative),attempt:async(n,a)=>structuredClone(n===publisherRun?publisher:candidateNative),
    jobs:async n=>structuredClone(n===publisherRun?{total_count:1,jobs:[pj]}:{total_count:cj.length,jobs:cj}),commit:async s=>structuredClone(commits[s]),tree:async s=>structuredClone(trees[s]),file:async(s,p)=>structuredClone(files[s]?.[p]),
    associated:async s=>structuredClone(associated[s]),pr:async n=>structuredClone(prs[n]),reviews:async n=>structuredClone(reviews[n]),compare:async(b,h)=>structuredClone(compares[b+"..."+h])};
  const input={api,currentMain,candidate,mode,expectedRun:candidateRun,expectedAttempt:2,expectedMain:oldMain,readArchive:async()=>{archiveReads++;return structuredClone(original);}};
  return {input,row,original,publisher,pj,cj,status,statuses,currentRule,branches,files,commits,prs,reviews,associated,compares,deployments,deploymentStatuses,archiveReads:()=>archiveReads};
}
test("exact terminal native steady current and historical, transition B/R and original receipt scope",async()=>{
  for(const kind of ["steady","transition"])for(const mode of ["current","historical"]){
    const f=terminalFixture(kind,mode),got=await verifyTerminalNative(f.input);assert.equal(got.issuer,kind);assert.equal(got.run,22);assert.equal(got.artifact,123);assert.equal(f.archiveReads(),1);
  }
});
test("terminal exact historical owner tolerates native related open/merged rows only",async()=>{
  for(const mode of ["current","historical"]){
    let f=terminalFixture("transition",mode);for(const rows of Object.values(f.associated))rows.push(...related());
    assert.equal((await verifyTerminalNative(f.input)).issuer,"transition");
    for(const change of [rows=>rows.push({...rows[0],number:98}),rows=>rows.push({number:98,state:"open",merge_commit_sha:"invalid"}),rows=>{rows[0].merge_commit_sha=sha("9");}]){
      f=terminalFixture("transition",mode);change(f.associated[f.row.baseline]);await assert.rejects(verifyTerminalNative(f.input));
    }
  }
});
test("native terminal proof refuses mixed success, wrong source/attempt, incomplete terminal artifact and historical drift",async()=>{
  for(const change of [
    f=>f.statuses.push({id:100,context:"Test deployment verified",state:"success"}),f=>f.publisher.run_attempt++,
    f=>f.pj.steps.at(-2).conclusion="failure",f=>f.pj.steps[7].name="invented upload",f=>f.original.createdAt="2027-01-02T00:00:00Z",
    f=>f.row.publisherJob++,f=>f.row.workflowBlob=sha("f"),f=>f.row.run++,f=>f.row.issuerSourcePin=h("f"),
    f=>f.cj[5].steps[0].conclusion="failure",f=>f.branches.main.protected=false
  ]){const f=terminalFixture();change(f);await assert.rejects(verifyTerminalNative(f.input),{message:ACQUISITION_REFUSAL});}
  for(const change of [f=>f.reviews[13]=[],f=>f.commits[f.row.source].parents[0].sha=sha("f"),f=>f.row.owningInputPin=h("f"),f=>f.reviews[INITIAL_TRANSITION.pr]=[],f=>f.commits[f.row.baseline].parents[0].sha=INITIAL_TRANSITION.main,f=>f.commits[f.row.candidate].parents[0].sha=INITIAL_TRANSITION.main,
    f=>f.commits[f.row.candidate].parents={0:{sha:INITIAL_TRANSITION.candidateParent},length:1},
    f=>f.commits[f.row.baseline].parents={0:{sha:INITIAL_TRANSITION.baseline},length:1},
    f=>f.commits[f.row.source].parents={0:{sha:f.row.baseline},length:1},
    f=>f.commits[INITIAL_TRANSITION.baseline].parents={0:{sha:INITIAL_TRANSITION.main},length:1},
    f=>f.compares[f.row.main+"..."+f.input.currentMain].merge_base_commit.sha=sha("f")]){
    const f=terminalFixture("transition","historical");change(f);await assert.rejects(verifyTerminalNative(f.input),{message:ACQUISITION_REFUSAL});
  }
});


test("terminal current mode repeats exact feature ref and latest candidate attempt after all native evidence",async()=>{
  for(const kind of ["branch","attempt"]){
    const f=terminalFixture("steady","current"),api=f.input.api;let count=0;
    if(kind==="branch"){
      const before=api.branch;api.branch=async name=>{const value=await before(name);if(name===f.row.branch&&++count===2)value.commit.sha=sha("f");return value;};
    }else{
      const before=api.run;api.run=async n=>{const value=await before(n);if(n===f.row.run&&++count===2)value.run_attempt++;return value;};
    }
    await assert.rejects(verifyTerminalNative(f.input),{message:ACQUISITION_REFUSAL});
  }
  const historical=terminalFixture("steady","historical"),original=historical.input.api.run;
  historical.input.api.run=async n=>{const value=await original(n);if(n===historical.row.run)value.run_attempt++;return value;};
  assert.equal((await verifyTerminalNative(historical.input)).attempt,2);
});


test("current terminal requires same exact active native deployment and status linked to original candidate job",async()=>{
  for(const change of [f=>f.deploymentStatuses[0].log_url="https://github.com/"+REPO+"/actions/runs/999/job/999",
    f=>f.deployments.unshift({...f.deployments[0],id:1,url:"https://api.github.com/repos/"+REPO+"/deployments/1",created_at:"2027-01-02T00:02:00Z"}),
    f=>f.deployments.unshift({...f.deployments[0],id:1,sha:sha("f"),url:"https://api.github.com/repos/"+REPO+"/deployments/1",created_at:"2027-01-02T00:02:00Z"})]){
    const f=terminalFixture();change(f);await assert.rejects(verifyTerminalNative(f.input),{message:ACQUISITION_REFUSAL});
  }
  const duplicate=terminalFixture();const original=duplicate.cj.find(j=>j.name==="Publish the approved TEST revision");
  const failed={...structuredClone(original),id:9999,conclusion:"failure",html_url:"https://github.com/"+REPO+"/actions/runs/"+duplicate.row.run+"/job/9999"};
  duplicate.cj.unshift(failed);duplicate.deploymentStatuses[0].log_url=duplicate.deploymentStatuses[0].target_url=failed.html_url;
  await assert.rejects(verifyTerminalNative(duplicate.input),{message:ACQUISITION_REFUSAL});
  const duplicateStep=terminalFixture();const successful=duplicateStep.cj.find(j=>j.name==="Publish the approved TEST revision");
  successful.steps.unshift({...structuredClone(successful.steps[0]),conclusion:"failure"});
  await assert.rejects(verifyTerminalNative(duplicateStep.input),{message:ACQUISITION_REFUSAL});
  for(const method of ["deployments","deploymentStatuses"]){
    const f=terminalFixture(),api=f.input.api,before=api[method];let count=0;
    api[method]=async()=>{const value=await before();if(++count===2)value[0].created_at="2027-01-02T00:02:00Z";return value;};
    await assert.rejects(verifyTerminalNative(f.input),{message:ACQUISITION_REFUSAL});
  }
  const historical=terminalFixture("steady","historical");historical.input.api.deployments=()=>{throw Error("historical current deployment forbidden");};
  assert.equal((await verifyTerminalNative(historical.input)).issuer,"steady");
});

test("ordinary readiness completion without receipt is no-op only for exact native skipped job",async()=>{
  const source=sha("a"),run={id:77,run_attempt:1,path:STEADY_WORKFLOW,event:"workflow_run",head_branch:"main",head_sha:source,
    repository:repo,head_repository:repo,status:"completed",conclusion:"success"};
  const job={name:"Verify and publish exact ordinary v2 readiness",run_id:77,run_attempt:1,head_sha:source,head_branch:"main",status:"completed",conclusion:"skipped"};
  const github={request:async(route)=>{
    const data=route.endsWith("/actions/runs/{run_id}")?run:route.endsWith("/artifacts")?{total_count:0,artifacts:[]}:{total_count:1,jobs:[job]};
    return {status:200,headers:{},data:structuredClone(data)};
  }};
  assert.equal(await candidateFromPublisherSignal({github,currentMain:source,run,mode:"current"}),null);
  job.conclusion="success";
  await assert.rejects(candidateFromPublisherSignal({github,currentMain:source,run,mode:"current"}),{message:ACQUISITION_REFUSAL});
});

 test("fixed native deployment pagination spans the observed 708 rows and rejects malformed continuation",async()=>{
  const {nativeDeploymentPages}=require("./identity-v2-transition-acquire-source.cjs"),repo="niobium-nz/Niobium.Invoicing",rid=1329624089,suffix="/deployments";
  const data=Array.from({length:708},(_,i)=>({id:1000+i,created_at:new Date(Date.UTC(2027,0,2,0,30,0)-i*1000).toISOString().replace(".000Z","Z")}));
  function reader(change=()=>{}){return async page=>{const link=(n,rel)=>`<https://api.github.com/repositories/${rid}${suffix}?environment=test&per_page=100&page=${n}>; rel="${rel}"`;
    const links=[];if(page>1)links.push(link(page-1,"prev"),link(1,"first"));if(page<8)links.push(link(page+1,"next"),link(8,"last"));
    const result={data:structuredClone(data.slice((page-1)*100,page*100)),headers:{link:links.join(", ")}};change(result,page);return result;};}
  assert.deepEqual(await nativeDeploymentPages(reader(),repo,rid,suffix,{environment:"test"}),data);
  for(const change of [(r,p)=>{if(p===1)r.headers.link=r.headers.link.replace("api.github.com","example.invalid");},(r,p)=>{if(p===2)r.data[0]=data[99];},(r,p)=>{if(p===8)r.headers={};},(r,p)=>{if(p===4)r.headers.link=r.headers.link.replace('page=8>; rel="last"','page=9>; rel="last"');}])
    await assert.rejects(nativeDeploymentPages(reader(change),repo,rid,suffix,{environment:"test"}));
 });

 test("ordinary exact main rule accepts current native offset/fraction syntax, invalid or changed raw time refuses",async()=>{
  const f=steadyFixture();f.mainRule.updated_at="2026-12-24T00:35:23.366+13:00";assert.equal((await acquireSteadySource(f.input)).expected.source,f.source);
  const wrong=steadyFixture();wrong.mainRule.updated_at="2026-02-30T00:35:23.366+13:00";await assert.rejects(acquireSteadySource(wrong.input));
 });

 test("inline precheckout accepts equivalent native administrator/read-only timestamp instant",async()=>{
  const x=featureFixture(),outputs={};x.rules[MAIN].updated_at="2027-01-02T13:00:00.000+13:00";delete x.rules[MAIN].bypass_actors;
  await inlineBootstrap()(x.input.github,x.featureInput.context,{setOutput:(k,v)=>{outputs[k]=v;}},{env:{GITHUB_WORKFLOW_SHA:x.featureInput.workflowSha,GITHUB_WORKFLOW_REF:x.featureInput.workflowRef}},require);
  assert.deepEqual(outputs,{baseline:x.f.expected.request.baseline});
 });
 test("steady exact rule reread accepts only equivalent instant across native timestamp spellings",async()=>{
  const x=steadyFixture(),request=x.input.github.request;x.mainRule.updated_at="2026-12-24T00:35:23.366+13:00";let n=0;
  x.input.github.request=async(route,p)=>{const result=await request(route,p);if(route.endsWith("/rulesets/{ruleset_id}")&&++n>=2)result.data.updated_at="2026-12-23T11:35:23.366Z";return result;};
  assert.equal((await acquireSteadySource(x.input)).expected.source,x.source);
 });
