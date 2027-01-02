"use strict";
// Prospective actual read-only native source acquisition. No status writer,
// deploy, arbitrary endpoint/role, artifact download or candidate execution.
const {createHash}=require("node:crypto");
const {readFileSync,lstatSync,mkdtempSync,writeFileSync,rmSync}=require("node:fs");
const {resolve}=require("node:path");
const {execFileSync}=require("node:child_process");
const {verifyNativeSource,verifyProtection,canonicalRuleTime,INITIAL_TRANSITION,PINS,CANDIDATE_WORKFLOW,MAIN_RULES}=require("./identity-v2-transition-native-source.cjs");
const {verifyRequestEnvelope,BRANCH,WORKFLOW,REQUEST}=require("./identity-v2-transition-request.cjs");
const {approvedHead,PIPELINE_FILES}=require("./delivery-policy.cjs");
const REPO="niobium-nz/Niobium.Invoicing",RID=1329624089,MAIN=30316505;
const ADMISSION="config/identity-v2-transition-admission.json";
const PYTHON_CLOSURE=Object.freeze(["identity_trigger_v2_evidence_acquisition.py","identity_trigger_v2_composed.py",
  "identity_trigger_v2_native_adapter.py","identity_trigger_v2_identity_native.py",
  "identity_trigger_v2_identity_bundle.py","identity_trigger_v2_upload_link.py",
  "identity_trigger_v2_native.py","identity_trigger_v2_artifact.py","verify-identity-trigger-v2.py"]);

const FEATURE="feature/reviewed-release-identity-v2-cutover";
const STEADY_WORKFLOW=".github/workflows/pr-readiness.yml",OWNING_DATA="config/identity-v2-current-owning.json";
const V2_CONTEXT="Identity trigger-only TEST deployment verified";
// Independently read current native rule30316505 before context replacement.
// These required policy values are not selected by candidate or current observation.
const STEADY_QUALITY=Object.freeze({severity:"all"}),STEADY_COVERAGE=Object.freeze({max_coverage_drop:10,minimum_coverage:80});
const PIPELINE=Object.freeze([...new Set([...PIPELINE_FILES,...PINS,".github/reviewed-pipelines/azure-deploy.yml"])]);
const REFUSAL="Identity v2 protected native source acquisition refused.";
const exactRepo={owner:"niobium-nz",repo:"Niobium.Invoicing"};
const hex=(v,n)=>typeof v==="string"&&v.length===n&&new RegExp("^[0-9a-f]{"+n+"}$").test(v);
const id=v=>Number.isSafeInteger(v)&&v>0;
function need(ok){if(!ok)throw new Error(REFUSAL);}
function closed(v,keys){need(v!==null&&typeof v==="object"&&!Array.isArray(v)&&
  Object.keys(v).length===keys.length&&keys.every(k=>Object.hasOwn(v,k)));}
function canonical(v){if(v===null||typeof v!=="object")return JSON.stringify(v);
  if(Array.isArray(v))return "["+v.map(canonical).join(",")+"]";
  return "{"+Object.keys(v).sort().map(k=>JSON.stringify(k)+":"+canonical(v[k])).join(",")+"}";}
function digest(domain,v){return createHash("sha256").update("identity-v2-native-source:"+domain+"\0","ascii")
  .update(canonical(v),"utf8").digest("hex");}
function filePin(raw){return {blob:createHash("sha1").update("blob "+raw.length+"\0","ascii").update(raw).digest("hex"),
  sha256:createHash("sha256").update(raw).digest("hex")};}
function bytes(row,path){
  need(row?.type==="file"&&row.path===path&&row.encoding==="base64"&&id(row.size)&&row.size<=512*1024
    &&typeof row.content==="string"&&row.content.length<=720000);
  const b64=row.content.replace(/\n/g,"");
  need(/^[A-Za-z0-9+/]+={0,2}$/.test(b64)&&b64.length%4===0);
  const raw=Buffer.from(b64,"base64");
  need(raw.toString("base64")===b64&&raw.length===row.size&&filePin(raw).blob===row.sha);
  return raw;
}
function reviewPin(pr,reviews){
  need(approvedHead(reviews,pr.head.sha,pr.user));
  const decisions=reviews.filter(r=>["APPROVED","CHANGES_REQUESTED","DISMISSED"].includes(r.state))
    .map(r=>({id:r.id,uid:r.user.id,login:r.user.login,type:r.user.type,state:r.state,commit:r.commit_id}));
  return digest("reviews",decisions.sort((a,b)=>a.id-b.id));
}
function admission(raw,r){
  need(Buffer.isBuffer(raw)&&raw.length>0&&raw.length<=8192);
  const decoded=new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(raw);
  const a=JSON.parse(decoded);
  closed(a,["schema","repositoryId","currentMain","candidate","featureRef","preReviewPR",
    "candidateWorkflowPin","mainRulePins","ruleCustody","pipelinePin"]);
  need(a.schema===1&&a.repositoryId===RID&&hex(a.currentMain,40)&&hex(a.candidate,40)
    &&a.currentMain!==a.candidate&&a.currentMain===r.currentMain&&a.candidate===r.candidate
    &&id(a.preReviewPR)&&a.preReviewPR!==r.candidatePR
    &&a.featureRef===FEATURE
    &&hex(a.pipelinePin,64));
  closed(a.candidateWorkflowPin,["blob","sha256"]);closed(a.mainRulePins,["quality","coverage"]);
  need(hex(a.candidateWorkflowPin.blob,40)&&a.candidateWorkflowPin.blob===r.candidateWorkflowBlob&&hex(a.candidateWorkflowPin.sha256,64)
    &&Object.values(a.mainRulePins).every(x=>hex(x,64))&&decoded===canonical(a)+"\n");
  return a;
}
function currentContext(context,workflowSha,workflowRef){
  need(context?.repo?.owner===exactRepo.owner&&context.repo.repo===exactRepo.repo
    &&context.eventName==="push"&&context.ref==="refs/heads/"+BRANCH&&hex(context.sha,40)
    &&workflowSha===context.sha&&workflowRef===REPO+"/"+WORKFLOW+"@refs/heads/"+BRANCH
    &&context.payload?.repository?.id===RID&&context.payload.repository.full_name===REPO
    &&context.payload.repository.fork===false&&context.payload.after===context.sha&&context.payload.deleted===false);
}
function nativeList(response,maximum=100){
  const rows=response.data;
  need(Array.isArray(rows)&&rows.length<maximum
    &&(response.headers?.link===undefined||response.headers.link===""));
  return rows;
}
const PAGE_SIZE=100, MAX_PAGES=32;
function pagination(reply, page, repository, repositoryId, suffix, filters) {
  const header=reply.headers?.link;
  if(header===undefined || header===null || header==="")return new Map();
  need(typeof header==="string" && header.length<=4096);
  const links=new Map();
  for(const part of header.split(",")){
    const match=/^\s*<([^<>]+)>; rel="(first|prev|next|last)"\s*$/.exec(part);
    need(match && !links.has(match[2]));
    const u=new URL(match[1]);
    need(u.protocol==="https:" && u.host==="api.github.com" && !u.username && !u.password && !u.hash &&
      ["/repos/"+repository+suffix,"/repositories/"+repositoryId+suffix].includes(u.pathname));
    const params=[...u.searchParams.entries()];
    need(params.length===Object.keys(filters).length+2 && new Set(params.map(x=>x[0])).size===params.length &&
      u.searchParams.get("per_page")===String(PAGE_SIZE) && Object.entries(filters).every(([k,v])=>u.searchParams.get(k)===v));
    const raw=u.searchParams.get("page");
    need(typeof raw==="string" && /^[1-9][0-9]{0,2}$/.test(raw));
    const coord=Number(raw);need(coord<=MAX_PAGES);
    links.set(match[2],coord);
  }
  need((page===1&&!links.has("first")&&!links.has("prev")) ||
    (page>1&&links.get("first")===1&&links.get("prev")===page-1));
  return links;
}
async function nativeDeploymentPages(read,repository,repositoryId,suffix,filters={}){
  const rows=[];let last=null;
  for(let page=1;page<=MAX_PAGES;page++){
    const reply=await read(page);
    need(reply && Array.isArray(reply.data) && reply.data.length>0 && reply.data.length<=PAGE_SIZE);
    const links=pagination(reply,page,repository,repositoryId,suffix,filters);
    if(page>1)need(links.get("first")===1&&links.get("prev")===page-1);
    if(links.has("next")){
      need(reply.data.length===PAGE_SIZE&&links.get("next")===page+1&&links.has("last")&&links.get("last")>=page+1);
      if(last===null)last=links.get("last");else need(last===links.get("last"));
    }else{
      need(!links.has("last")&&(last===null?page===1:last===page));
    }
    rows.push(...reply.data);
    if(!links.has("next")){
      need(rows.every(x=>id(x?.id))&&new Set(rows.map(x=>x.id)).size===rows.length);
      const times=rows.map(x=>terminalClock(x.created_at));need(times.every((time,i)=>i===0||times[i-1]>time));
      return rows;
    }
  }
  throw new Error(REFUSAL);
}
function transport(github){
  let calls=0;
  async function get(route,params={},maximum=1024*1024){
    need(++calls<=320);
    const response=await github.request(route,{...exactRepo,...params,request:{signal:AbortSignal.timeout(20000),retries:0}});
    need(response?.status===200&&response.data!==null&&typeof response.data==="object"
      &&Buffer.byteLength(JSON.stringify(response.data),"utf8")<=maximum);
    return response;
  }
  return {
    repo:async()=> (await get("GET /repos/{owner}/{repo}")).data,
    run:async(run_id)=> (await get("GET /repos/{owner}/{repo}/actions/runs/{run_id}",{run_id})).data,
    attempt:async(run_id,attempt_number)=> (await get("GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}",{run_id,attempt_number})).data,
    jobs:async(run_id,attempt_number)=> (await get("GET /repos/{owner}/{repo}/actions/runs/{run_id}/attempts/{attempt_number}/jobs",{run_id,attempt_number,per_page:100})).data,
    statuses:async(ref)=>nativeList(await get("GET /repos/{owner}/{repo}/commits/{ref}/statuses",{ref,per_page:100})),
    artifacts:async(run_id)=> {const r=await get("GET /repos/{owner}/{repo}/actions/runs/{run_id}/artifacts",{run_id,per_page:100});need(!r.headers?.link);return r.data;},
    deployments:async()=>nativeDeploymentPages(page=>get("GET /repos/{owner}/{repo}/deployments",{environment:"test",per_page:100,page}),REPO,RID,"/deployments",{environment:"test"}),
    deploymentStatuses:async(deployment_id)=>nativeDeploymentPages(page=>get("GET /repos/{owner}/{repo}/deployments/{deployment_id}/statuses",{deployment_id,per_page:100,page}),REPO,RID,"/deployments/"+deployment_id+"/statuses"),
    workflow:async(path)=> (await get("GET /repos/{owner}/{repo}/actions/workflows/{workflow_id}",{workflow_id:path.split("/").at(-1)})).data,
    branch:async(name)=> (await get("GET /repos/{owner}/{repo}/branches/{branch}",{branch:name})).data,
    rule:async(rule)=> (await get("GET /repos/{owner}/{repo}/rulesets/{ruleset_id}",{ruleset_id:rule})).data,
    applicable:async(name)=> nativeList(await get("GET /repos/{owner}/{repo}/rules/branches/{branch}",{branch:name})),
    commit:async(sha)=> (await get("GET /repos/{owner}/{repo}/git/commits/{commit_sha}",{commit_sha:sha})).data,
    associated:async(sha)=> nativeList(await get("GET /repos/{owner}/{repo}/commits/{commit_sha}/pulls",{commit_sha:sha,per_page:100})),
    pr:async(pr)=> (await get("GET /repos/{owner}/{repo}/pulls/{pull_number}",{pull_number:pr})).data,
    reviews:async(pr)=> nativeList(await get("GET /repos/{owner}/{repo}/pulls/{pull_number}/reviews",{pull_number:pr,per_page:100})),
    compare:async(base,head)=> (await get("GET /repos/{owner}/{repo}/compare/{basehead}",{basehead:base+"..."+head},16*1024*1024)).data,
    file:async(sha,path)=> (await get("GET /repos/{owner}/{repo}/contents/{path}",{path,ref:sha})).data,
    tree:async(sha)=> (await get("GET /repos/{owner}/{repo}/git/trees/{tree_sha}",{tree_sha:sha})).data
  };
}
async function exactTree(api,commit,paths){
  need(hex(commit?.tree?.sha,40));
  const cache=new Map();
  const actual={};
  async function entries(sha){
    if(!cache.has(sha)){
      const row=await api.tree(sha);
      need(row?.sha===sha&&row.truncated===false&&Array.isArray(row.tree)&&row.tree.length<=1024
        &&row.tree.every(e=>typeof e?.path==="string"&&e.path.length>0&&!e.path.includes("/")
          &&e.path!=="."&&e.path!==".."&&hex(e.sha,40))
        &&new Set(row.tree.map(e=>e.path)).size===row.tree.length);
      cache.set(sha,row.tree);
    }
    return cache.get(sha);
  }
  for(const path of paths){
    let current=commit.tree.sha;
    const parts=path.split("/");
    for(let i=0;i<parts.length;i++){
      const found=(await entries(current)).filter(e=>e.path===parts[i]);
      need(found.length===1);
      const entry=found[0];
      if(i===parts.length-1){
        need(entry.type==="blob"&&entry.mode==="100644");
        actual[path]={path,type:entry.type,mode:entry.mode,sha:entry.sha};
      }else{
        need(entry.type==="tree"&&entry.mode==="040000");current=entry.sha;
      }
    }
  }
  return actual;
}
function sameRepo(v){return v?.id===RID&&v.full_name===REPO;}
function prIdentity(pr){
  return [pr.number,pr.state,pr.draft,pr.merged,pr.merge_commit_sha,pr.base?.ref,pr.base?.sha,
    pr.base?.repo?.id,pr.head?.sha,pr.head?.ref,pr.head?.repo?.id,pr.user?.id];
}
function exactPreReview(pr,reviews,a){
  need(pr?.number===a.preReviewPR&&pr.state==="open"&&pr.draft===false&&pr.merged===false
    &&sameRepo(pr.base?.repo)&&sameRepo(pr.head?.repo)&&pr.base.ref==="main"
    &&pr.base.sha===a.currentMain&&pr.head.sha===a.candidate
    &&typeof pr.head.ref==="string"&&/^transition-source\/[A-Za-z0-9][A-Za-z0-9._-]*$/.test(pr.head.ref)
    &&pr.head.ref===pr.head.ref.trim()&&!pr.head.ref.includes("..")&&!pr.head.ref.endsWith(".lock")
    &&!pr.head.ref.endsWith(".")&&approvedHead(reviews,pr.head.sha,pr.user));
}
// Each call performs one complete, bounded actual native snapshot when
// invoked by the future independently reviewed protected publisher only.
async function acquireSource({github,context,workflowSha,workflowRef,requestBytes,admissionBytes}){
  try{
    currentContext(context,workflowSha,workflowRef);
    need(Buffer.isBuffer(requestBytes)&&requestBytes.length>0&&requestBytes.length<=65536);
    const envelope=JSON.parse(new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(requestBytes));
    const r=envelope.request;
    verifyRequestEnvelope(requestBytes,r);
    const a=admission(admissionBytes,r);
    const api=transport(github), source=context.sha;
    need(source!==r.currentMain&&source!==r.baseline&&source!==r.candidate);
    const repository=await api.repo(), main=await api.branch("main"), transition=await api.branch(BRANCH);
    const mainRule=await api.rule(MAIN),mainApplicable=await api.applicable("main"),
      sourceApplicable=await api.applicable(BRANCH);
    const ids=[...new Set(sourceApplicable.map(x=>x.ruleset_id))];
    need(ids.length===1&&id(ids[0])&&ids[0]!==MAIN);
    const sourceRuleId=ids[0],sourceRule=await api.rule(sourceRuleId);
    const initialPin=await verifyInitialBaseline(api,r.currentMain);
    const baselineCommit=await api.commit(r.baseline),sourceCommit=await api.commit(source),
      candidateCommit=await api.commit(r.candidate);
    need(baselineCommit.sha===r.baseline&&sourceCommit.sha===source&&candidateCommit.sha===r.candidate);
    const baselineAssociated=await api.associated(r.baseline),requestAssociated=await api.associated(source);
    need(baselineAssociated.length===1&&requestAssociated.length===1
      &&id(baselineAssociated[0]?.number)&&id(requestAssociated[0]?.number)
      &&baselineAssociated[0].merge_commit_sha===r.baseline&&requestAssociated[0].merge_commit_sha===source);
    const baselinePR=await api.pr(baselineAssociated[0].number),requestPR=await api.pr(requestAssociated[0].number),
      candidatePR=await api.pr(r.candidatePR),preReview=await api.pr(a.preReviewPR);
    need(baselinePR.number===baselineAssociated[0].number&&requestPR.number===requestAssociated[0].number
      &&candidatePR.number===r.candidatePR&&preReview.number===a.preReviewPR
      &&hex(baselinePR.head?.sha,40)&&hex(requestPR.head?.sha,40));
    const reviewedBaseline=await api.commit(baselinePR.head.sha),reviewedRequest=await api.commit(requestPR.head.sha);
    need(reviewedBaseline.sha===baselinePR.head.sha&&reviewedBaseline.tree?.sha===baselineCommit.tree?.sha
      &&reviewedRequest.sha===requestPR.head.sha&&reviewedRequest.tree?.sha===sourceCommit.tree?.sha);
    const baselineReviews=await api.reviews(baselinePR.number),requestReviews=await api.reviews(requestPR.number),
      candidateReviews=await api.reviews(candidatePR.number),preReviews=await api.reviews(preReview.number);
    exactPreReview(preReview,preReviews,a);
    need(candidatePR.head?.ref===a.featureRef);
    const candidateBranch=await api.branch(a.featureRef),preReviewBranch=await api.branch(preReview.head.ref);
    need(preReviewBranch.name===preReview.head.ref&&preReviewBranch.commit?.sha===r.candidate);
    const candidateCompare=await api.compare(r.currentMain,r.candidate),
      requestCompare=await api.compare(r.baseline,source);
    const baselineAll=await exactTree(api,baselineCommit,[...PIPELINE,ADMISSION]),
      sourceTreeAll=await exactTree(api,sourceCommit,[...PIPELINE,ADMISSION,REQUEST]),
      candidateTree=await exactTree(api,candidateCommit,PIPELINE);
    const baselineFiles={},sourceFiles={},sourcePins={},sourceTree={},baselineTree={},pipelinePins={};
    for(const path of PIPELINE){
      const entry=baselineAll[path];
      need(sourceTreeAll[path].sha===entry.sha&&candidateTree[path].sha===entry.sha);
      pipelinePins[path]={blob:entry.sha,mode:entry.mode};
      if(PINS.includes(path)){
        const b=await api.file(r.baseline,path),s=await api.file(source,path);
        const raw=bytes(b,path),pin=filePin(raw);
        need(pin.blob===entry.sha&&bytes(s,path).equals(raw));
        baselineFiles[path]=b;sourceFiles[path]=s;sourcePins[path]=pin;
        baselineTree[path]=entry;sourceTree[path]=sourceTreeAll[path];
      }
    }
    // Exact reviewed Git tree/blob identity binds the whole candidate
    // pipeline; original protected executable/test bytes independently
    // checked above, and candidate workflow original bytes below.
    need(pipelineDigest(pipelinePins)===a.pipelinePin);
    const candidateWorkflow=await api.file(r.candidate,CANDIDATE_WORKFLOW);
    const admB=await api.file(r.baseline,ADMISSION),admS=await api.file(source,ADMISSION);
    need(bytes(admB,ADMISSION).equals(admissionBytes)&&bytes(admS,ADMISSION).equals(admissionBytes)
      &&baselineAll[ADMISSION].sha===filePin(admissionBytes).blob&&sourceTreeAll[ADMISSION].sha===filePin(admissionBytes).blob);
    const requestFile=await api.file(source,REQUEST);
    need(bytes(requestFile,REQUEST).equals(requestBytes));
    const expected={request:r,source,sourceRuleId,baselinePR:baselinePR.number,baselineHead:baselinePR.head.sha,
      requestPR:requestPR.number,requestHead:requestPR.head.sha,candidateReviewPin:reviewPin(candidatePR,candidateReviews),
      baselineReviewPin:reviewPin(baselinePR,baselineReviews),requestReviewPin:reviewPin(requestPR,requestReviews),
      mainRulePins:a.mainRulePins,ruleCustody:a.ruleCustody,sourcePins,requestFilePin:filePin(requestBytes),candidateWorkflowPin:a.candidateWorkflowPin};
    const observed={repository,main,source:transition,mainRule,sourceRule,mainApplicable,sourceApplicable,
      baselineCommit,sourceCommit,candidateCommit,baselineAssociated,requestAssociated,baselinePR,requestPR,baselineReviews,
      requestReviews,candidatePR,candidateReviews,candidateBranch,candidateCompare,requestCompare,baselineFiles,
      sourceFiles,requestFile,candidateWorkflow,baselineTree,sourceTree,requestTree:sourceTreeAll[REQUEST],
      candidateWorkflowTree:candidateTree[CANDIDATE_WORKFLOW]};
    const verified=verifyNativeSource(expected,observed);
    const [endMain,endSource,endCandidate,endPre]=await Promise.all([
      api.branch("main"),api.branch(BRANCH),api.branch(FEATURE),api.branch(preReview.head.ref)]);
    need(endMain.name==="main"&&endMain.protected===true&&endMain.commit?.sha===r.currentMain
      &&endSource.name===BRANCH&&endSource.protected===true&&endSource.commit?.sha===source
      &&endCandidate.name===FEATURE&&endCandidate.commit?.sha===r.candidate
      &&endPre.name===preReview.head.ref&&endPre.commit?.sha===r.candidate);
    verifyProtection(await api.rule(MAIN),await api.rule(sourceRuleId),await api.applicable("main"),
      await api.applicable(BRANCH),sourceRuleId,a.mainRulePins,a.ruleCustody);
    for(const [before,pin] of [[baselinePR,expected.baselineReviewPin],[requestPR,expected.requestReviewPin],
      [candidatePR,expected.candidateReviewPin]]){
      const after=await api.pr(before.number),reviews=await api.reviews(before.number);
      need(canonical(prIdentity(after))===canonical(prIdentity(before))&&reviewPin(after,reviews)===pin);
    }
    const preEnd=await api.pr(a.preReviewPR),preReviewEnd=await api.reviews(a.preReviewPR);
    exactPreReview(preEnd,preReviewEnd,a);
    need(reviewPin(preEnd,preReviewEnd)===reviewPin(preReview,preReviews)
      &&await verifyInitialBaseline(api,r.currentMain)===initialPin);
    const pythonPins=Object.freeze(Object.fromEntries(PYTHON_CLOSURE.map(name=>[name,sourcePins["scripts/"+name].sha256])));
    return Object.freeze({requestPin:verified.requestPin,sourcePin:verified.sourcePin,
      admissionPin:filePin(admissionBytes).sha256,preReviewPin:reviewPin(preReview,preReviews),
      pipelinePin:a.pipelinePin,workflowBlob:sourcePins[WORKFLOW].blob,pythonPins});
  }catch(_){throw new Error(REFUSAL);}
}
function featureContext(context,workflowSha,workflowRef){
  need(context?.repo?.owner===exactRepo.owner&&context.repo.repo===exactRepo.repo
    &&context.eventName==="push"&&context.ref==="refs/heads/"+FEATURE&&hex(context.sha,40)
    &&workflowSha===context.sha&&workflowRef===REPO+"/"+CANDIDATE_WORKFLOW+"@refs/heads/"+FEATURE
    &&context.payload?.repository?.id===RID&&context.payload.repository.full_name===REPO
    &&context.payload.repository.fork===false&&context.payload.after===context.sha&&context.payload.deleted===false);
}
function sourcePR(pr,reviews,association,baseline,main){
  need(pr?.number===association.number&&pr.state==="closed"&&pr.merged===true&&pr.draft===false
    &&pr.merge_commit_sha===baseline&&sameRepo(pr.base?.repo)&&sameRepo(pr.head?.repo)
    &&pr.base.ref===BRANCH&&hex(pr.head.sha,40)
    &&typeof pr.head.ref==="string"&&/^transition-source\/[A-Za-z0-9][A-Za-z0-9._-]*$/.test(pr.head.ref)
    &&pr.head.ref===pr.head.ref.trim()&&!pr.head.ref.includes("..")&&!pr.head.ref.endsWith(".lock")
    &&!pr.head.ref.endsWith(".")&&approvedHead(reviews,pr.head.sha,pr.user)
    &&hex(main,40));
}
// Fixed one-time recovery predecessor. No caller-selected ancestor and no direct-main fallback.
async function verifyInitialBaseline(api,main){
  const i=INITIAL_TRANSITION;
  need(main===i.main);
  const prior=await api.commit(i.baseline),associated=await api.associated(i.baseline);
  need(prior.sha===i.baseline&&prior.tree?.sha===i.tree&&Array.isArray(prior.parents)&&prior.parents.length===1&&prior.parents[0].sha===i.main
    &&associated.length===1&&associated[0]?.number===i.pr&&associated[0].merge_commit_sha===i.baseline
    &&associated[0].base?.ref===BRANCH&&sameRepo(associated[0].base.repo)&&sameRepo(associated[0].head?.repo));
  const pr=await api.pr(i.pr),reviews=await api.reviews(i.pr),reviewed=await api.commit(i.head);
  sourcePR(pr,reviews,associated[0],i.baseline,i.main);
  need(pr.head.sha===i.head&&reviewed.sha===i.head&&reviewed.tree?.sha===i.tree
    &&reviews.filter(r=>r.id===i.review&&r.user?.id===965517&&r.user.login.toLowerCase()==="5he11"&&r.user.type==="User"
      &&r.state==="APPROVED"&&r.commit_id===i.head).length===1);
  return reviewPin(pr,reviews);
}
function pipelineDigest(pins){
  return digest("transition-pipeline",pins);
}
// This actual read-only route is usable only from the independently reviewed
// exact B checkout by the reserved C feature workflow. Every existing
// protected stage must separately invoke it before its original checks.
async function verifyFeatureAdmission({github,context,workflowSha,workflowRef,baseline,admissionBytes}){
  try{
    featureContext(context,workflowSha,workflowRef);
    need(hex(baseline,40)&&baseline!==context.sha&&Buffer.isBuffer(admissionBytes)
      &&admissionBytes.length>0&&admissionBytes.length<=8192);
    let parsed=JSON.parse(new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(admissionBytes));
    const a=admission(admissionBytes,{currentMain:parsed.currentMain,candidate:context.sha,
      candidateWorkflowBlob:parsed.candidateWorkflowPin?.blob});
    need(baseline!==a.currentMain);
    const api=transport(github);
    const repository=await api.repo(),main=await api.branch("main"),source=await api.branch(BRANCH),
      candidate=await api.branch(FEATURE);
    need(sameRepo(repository)&&repository.default_branch==="main"&&main.name==="main"&&main.protected===true
      &&main.commit?.sha===a.currentMain&&source.name===BRANCH&&source.protected===true
      &&source.commit?.sha===baseline&&candidate.name===FEATURE&&candidate.commit?.sha===context.sha);
    const mainRule=await api.rule(MAIN),mainApplicable=await api.applicable("main"),
      sourceApplicable=await api.applicable(BRANCH);
    const ruleIds=[...new Set(sourceApplicable.map(x=>x.ruleset_id))];
    need(ruleIds.length===1&&id(ruleIds[0])&&ruleIds[0]!==MAIN);
    const sourceRule=await api.rule(ruleIds[0]);
    verifyProtection(mainRule,sourceRule,mainApplicable,sourceApplicable,ruleIds[0],a.mainRulePins,a.ruleCustody);
    const initialPin=await verifyInitialBaseline(api,a.currentMain);
    const baseCommit=await api.commit(baseline),candidateCommit=await api.commit(context.sha);
    need(baseCommit.sha===baseline&&Array.isArray(baseCommit.parents)&&baseCommit.parents.length===1
      &&baseCommit.parents[0]?.sha===INITIAL_TRANSITION.baseline&&candidateCommit.sha===context.sha
      &&context.sha!==INITIAL_TRANSITION.candidate&&Array.isArray(candidateCommit.parents)&&candidateCommit.parents.length===1&&candidateCommit.parents[0].sha===INITIAL_TRANSITION.candidate);
    const association=await api.associated(baseline);
    need(association.length===1&&id(association[0]?.number)&&association[0].merge_commit_sha===baseline
      &&association[0].base?.ref===BRANCH&&sameRepo(association[0].base.repo)&&sameRepo(association[0].head?.repo));
    const bpr=await api.pr(association[0].number),bReviews=await api.reviews(association[0].number),
      pre=await api.pr(a.preReviewPR),preReviews=await api.reviews(a.preReviewPR);
    sourcePR(bpr,bReviews,association[0],baseline,INITIAL_TRANSITION.baseline);
    const reviewedBaseline=await api.commit(bpr.head.sha);
    need(reviewedBaseline.sha===bpr.head.sha&&reviewedBaseline.tree?.sha===baseCommit.tree?.sha);
    exactPreReview(pre,preReviews,a);
    const preBranch=await api.branch(pre.head.ref);
    need(preBranch.name===pre.head.ref&&preBranch.commit?.sha===context.sha);
    const comp=await api.compare(a.currentMain,context.sha);
    need(comp.status==="ahead"&&comp.base_commit?.sha===a.currentMain&&comp.merge_base_commit?.sha===a.currentMain
      &&id(comp.ahead_by)&&comp.behind_by===0);
    const bTree=await exactTree(api,baseCommit,[...PIPELINE,ADMISSION]),cTree=await exactTree(api,candidateCommit,PIPELINE);
    const original=bytes(await api.file(baseline,ADMISSION),ADMISSION);
    need(original.equals(admissionBytes)&&bTree[ADMISSION].sha===filePin(original).blob);
    const pins={};
    // The native Git tree has exact ordinary blob identities and both
    // reviewed commits independently match. Re-reading every raw file
    // on every protected job would add no identity and waste API budget.
    for(const path of PIPELINE){
      need(bTree[path].sha===cTree[path].sha);
      pins[path]={blob:bTree[path].sha,mode:bTree[path].mode};
    }
    const workflow=bytes(await api.file(context.sha,CANDIDATE_WORKFLOW),CANDIDATE_WORKFLOW);
    need(pipelineDigest(pins)===a.pipelinePin&&pins[CANDIDATE_WORKFLOW].blob===a.candidateWorkflowPin.blob
      &&filePin(workflow).blob===a.candidateWorkflowPin.blob&&filePin(workflow).sha256===a.candidateWorkflowPin.sha256);
    // Fence current refs after the exact source review/registry acquisition.
    const [endMain,endSource,endCandidate,endPre]=await Promise.all([
      api.branch("main"),api.branch(BRANCH),api.branch(FEATURE),api.branch(pre.head.ref)]);
    need(endMain.name==="main"&&endMain.protected===true&&endMain.commit?.sha===a.currentMain
      &&endSource.name===BRANCH&&endSource.protected===true&&endSource.commit?.sha===baseline
      &&endCandidate.name===FEATURE&&endCandidate.commit?.sha===context.sha
      &&endPre.name===pre.head.ref&&endPre.commit?.sha===context.sha);
    verifyProtection(await api.rule(MAIN),await api.rule(ruleIds[0]),await api.applicable("main"),
      await api.applicable(BRANCH),ruleIds[0],a.mainRulePins,a.ruleCustody);
    const bEnd=await api.pr(bpr.number),bEndReviews=await api.reviews(bpr.number);
    sourcePR(bEnd,bEndReviews,association[0],baseline,INITIAL_TRANSITION.baseline);
    need(reviewPin(bEnd,bEndReviews)===reviewPin(bpr,bReviews));
    const preEnd=await api.pr(a.preReviewPR),preEndReviews=await api.reviews(a.preReviewPR);
    exactPreReview(preEnd,preEndReviews,a);
    need(reviewPin(preEnd,preEndReviews)===reviewPin(pre,preReviews));
    need(await verifyInitialBaseline(api,a.currentMain)===initialPin);
    return Object.freeze({baseline,currentMain:a.currentMain,candidate:context.sha,
      pipelinePin:a.pipelinePin,admissionPin:filePin(admissionBytes).sha256,preReviewPin:reviewPin(pre,preReviews)});
  }catch(_){throw new Error(REFUSAL);}
}
function ordinaryBranch(value){
  return typeof value==="string"&&value.length<=256&&/^feature\/[A-Za-z0-9._/-]+$/.test(value)
    &&!/[^\x20-\x7e]/.test(value)&&value!==FEATURE&&!value.includes("..")
    &&value.split("/").every(p=>p&&p[0]!=="."&&!p.endsWith(".")&&!p.endsWith(".lock"));
}
function sameSet(v,required){return Array.isArray(v)&&v.length===required.length&&new Set(v).size===v.length&&required.every(x=>v.includes(x));}
function steadyRule(rule,rows){
  // Read-only native visibility is not proof of a hidden administrator bypass list.
  // Actual admin custody verified at the authorized rule transition/merge, separate.
  need(rule?.id===MAIN&&rule.target==="branch"&&rule.enforcement==="active"
    &&sameSet(rule.conditions?.ref_name?.include,["~DEFAULT_BRANCH"])&&sameSet(rule.conditions?.ref_name?.exclude,[])
    &&(!Object.hasOwn(rule,"bypass_actors")||sameSet(rule.bypass_actors,[]))
    &&sameSet(rule.rules?.map(x=>x.type),MAIN_RULES)&&sameSet(rows?.map(x=>x.type),MAIN_RULES)
    &&rows.every(x=>x.ruleset_id===MAIN&&x.ruleset_source_type==="Repository"&&x.ruleset_source===REPO));
  const items=new Map(rule.rules.map(x=>[x.type,x.parameters]));
  const p=items.get("pull_request"),c=items.get("required_status_checks");
  need(p?.required_approving_review_count===1&&p.dismiss_stale_reviews_on_push===true&&p.required_review_thread_resolution===true
    &&sameSet(p.allowed_merge_methods,["squash"])&&p.require_code_owner_review===false&&p.require_last_push_approval===false
    &&p.require_extra_approval_for_unattributed_changes===false&&sameSet(p.required_reviewers,[])
    &&c?.strict_required_status_checks_policy===true&&c.do_not_enforce_on_create===false
    &&Array.isArray(c.required_status_checks)&&c.required_status_checks.length===1
    &&c.required_status_checks[0].context===V2_CONTEXT&&c.required_status_checks[0].integration_id===15368
    &&sameSet(items.get("required_deployments")?.required_deployment_environments,["test"])
    &&canonical(items.get("code_quality"))===canonical(STEADY_QUALITY)&&canonical(items.get("code_coverage"))===canonical(STEADY_COVERAGE)
    &&canonicalRuleTime(rule.updated_at)!==null);
  // The independently current native effective rows must match the active
  // rule parameters, not just names. No inferred hidden custody.
  for(const row of rows){const expected=items.get(row.type)??null;need(canonical(row.parameters??null)===canonical(expected));}
  return digest("steady-visible-main-rule",{id:rule.id,conditions:rule.conditions,rules:rule.rules,updatedAt:canonicalRuleTime(rule.updated_at)});
}
function steadyEvent(context,workflowSha,workflowRef,attempt){
  const e=context?.payload?.workflow_run;
  need(context?.repo?.owner===exactRepo.owner&&context.repo.repo===exactRepo.repo&&context.eventName==="workflow_run"
    &&context.ref==="refs/heads/main"&&hex(context.sha,40)&&context.sha===workflowSha&&id(context.runId)&&attempt==="1"
    &&workflowRef===REPO+"/"+STEADY_WORKFLOW+"@refs/heads/main"&&sameRepo(context.payload?.repository)
    &&context.payload.repository.fork===false&&context.payload.action==="completed"&&sameRepo(e?.head_repository)&&sameRepo(e?.repository)
    &&e.event==="push"&&ordinaryBranch(e.head_branch)&&hex(e.head_sha,40)&&e.head_sha!==context.sha
    &&id(e.id)&&e.id!==context.runId&&id(e.run_attempt)&&id(e.workflow_id)&&e.status==="completed"&&e.conclusion==="success");
  return e;
}
function steadyRun(run,idValue,branch,shaValue,path,attempt,event,completed){
  need(run?.id===idValue&&run.run_attempt===attempt&&run.head_branch===branch&&run.head_sha===shaValue
    &&run.path===path&&run.event===event&&sameRepo(run.repository)&&sameRepo(run.head_repository)
    &&id(run.workflow_id)&&run.status===(completed?"completed":"in_progress")&&run.conclusion===(completed?"success":null));
}
async function acquireSteadySource({github,context,workflowSha,workflowRef,attempt}){
  try{
    const e=steadyEvent(context,workflowSha,workflowRef,attempt),api=transport(github);
    const source=context.sha,candidate=e.head_sha,branch=e.head_branch;
    const fence=async()=>{
      const [repository,main,feature,rule,applied,run,publisher,wf,candidateWf]=await Promise.all([
        api.repo(),api.branch("main"),api.branch(branch),api.rule(MAIN),api.applicable("main"),api.run(e.id),
        api.run(context.runId),api.workflow(STEADY_WORKFLOW),api.workflow(CANDIDATE_WORKFLOW)]);
      need(sameRepo(repository)&&repository.default_branch==="main"&&repository.private===false
        &&main.name==="main"&&main.protected===true&&main.commit?.sha===source
        &&feature.name===branch&&feature.commit?.sha===candidate);
      steadyRun(run,e.id,branch,candidate,CANDIDATE_WORKFLOW,e.run_attempt,"push",true);
      steadyRun(publisher,context.runId,"main",source,STEADY_WORKFLOW,1,"workflow_run",false);
      need(wf?.id===publisher.workflow_id&&wf.path===STEADY_WORKFLOW&&wf.state==="active"
        &&candidateWf?.id===run.workflow_id&&run.workflow_id===e.workflow_id&&candidateWf.path===CANDIDATE_WORKFLOW&&candidateWf.state==="active");
      return steadyRule(rule,applied);
    };
    const rulePin=await fence();
    const [mainCommit,candidateCommit]=await Promise.all([api.commit(source),api.commit(candidate)]);
    need(mainCommit.sha===source&&candidateCommit.sha===candidate);
    const paths=[...new Set([...PIPELINE,STEADY_WORKFLOW])];
    const [mainTree,candidateTree]=await Promise.all([exactTree(api,mainCommit,paths),exactTree(api,candidateCommit,[...paths,OWNING_DATA])]);
    const pins={};
    for(const path of paths){
      need(mainTree[path].sha===candidateTree[path].sha);
      const raw=bytes(await api.file(source,path),path),pin=filePin(raw);
      need(pin.blob===mainTree[path].sha);pins[path]=pin;
    }
    const data=bytes(await api.file(candidate,OWNING_DATA),OWNING_DATA),dp=filePin(data);
    need(data.length<=65536&&dp.blob===candidateTree[OWNING_DATA].sha);
    // The only candidate-only current owning file is bounded data. Its
    // independent original native receipt verification is next, never authority here.
    need(await fence()===rulePin);
    const expected={source,candidate,branch,candidateRun:e.id,candidateAttempt:e.run_attempt,
      candidateWorkflowBlob:pins[CANDIDATE_WORKFLOW].blob,candidateInventory:pins["scripts/fixtures/identity-trigger-v2-inventory.json"].sha256,
      trustedInventory:pins["scripts/fixtures/identity-trigger-v2-inventory.json"].sha256,
      sourceContractPin:digest("steady-source",{source,candidate,branch,run:e.id,attempt:e.run_attempt,pins,owningDataPin:dp.sha256,
        publisherRun:context.runId,workflowBlob:pins[STEADY_WORKFLOW].blob,rulePin}),owningDataPin:dp.sha256};
    const pythonPins=Object.freeze(Object.fromEntries(PYTHON_CLOSURE.map(name=>[name,pins["scripts/"+name].sha256])));
    return Object.freeze({expected,workflowBlob:pins[STEADY_WORKFLOW].blob,publisherRun:context.runId,rulePin,pythonPins});
  }catch(_){throw new Error(REFUSAL);}
}
const TERMINAL_SETUP=Object.freeze({steady:["Set up job","Verify exact protected current-main checkout","Checkout exact reviewed current main",
  "Verify independently protected ordinary source and current run","Verify actual native ordinary v2 TEST and owning evidence","Publish exact ordinary v2 status"],
  transition:["Set up job","Verify exact protected publisher checkout","Checkout exact reviewed protected source",
  "Verify independently reviewed protected source and request","Verify actual exact current TEST and Identity v2 handoff evidence","Publish exact v2 transition status"]});
function terminalClock(v){
  need(typeof v==="string"&&v.length===20&&/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(v)
    &&Number.isFinite(Date.parse(v))&&new Date(v).toISOString()===v.slice(0,-1)+".000Z");return Date.parse(v);
}
async function readTerminalSource(api,token,main,expected){
  need(typeof token==="string"&&0<token.length&&token.length<=4096&&/^[A-Za-z0-9_-]+$/.test(token)&&token.trim()===token);
  const blocked=new Set(["http_proxy","https_proxy","all_proxy","ssl_cert_file","ssl_cert_dir","sslkeylogfile",
    "requests_ca_bundle","curl_ca_bundle","node_use_env_proxy","node_extra_ca_certs","node_tls_reject_unauthorized"]);
  // A private child must not silently discard a configured network policy.
  need(!Object.keys(process.env).some(k=>blocked.has(k.toLowerCase())));
  const commit=await api.commit(main);need(commit.sha===main);
  const paths=PYTHON_CLOSURE.map(name=>"scripts/"+name),tree=await exactTree(api,commit,paths),temp=mkdtempSync("/tmp/identity-v2-terminal-");
  try{
    for(const name of PYTHON_CLOSURE){
      const path="scripts/"+name,local=resolve(__dirname,name),stat=lstatSync(local);
      need(stat.isFile()&&!stat.isSymbolicLink()&&stat.size>0&&stat.size<=512*1024);
      const original=readFileSync(local),pin=filePin(original),native=bytes(await api.file(main,path),path);
      need(original.length===stat.size&&pin.blob===tree[path].sha&&original.equals(native));
      writeFileSync(resolve(temp,name),original,{flag:"wx",mode:0o600});
    }
    const code="import sys,os,json;sys.path.insert(0,sys.argv[1]);from identity_trigger_v2_evidence_acquisition import read_terminal_archive;print(json.dumps(read_terminal_archive(os.environ['GH_TOKEN'],json.loads(sys.stdin.buffer.read(8193))),sort_keys=True,separators=(chr(44),chr(58))))";
    const out=execFileSync("python3",["-I","-S","-B","-c",code,temp],{input:canonical(expected),encoding:"utf8",timeout:320000,
      maxBuffer:16384,env:{PATH:"/usr/bin:/bin",LANG:"C.UTF-8",GH_TOKEN:token},stdio:["pipe","pipe","ignore"]});
    need(out.endsWith("\n")&&out.length<=16384);const result=JSON.parse(out);need(canonical(result)+"\n"===out);return result;
  }finally{rmSync(temp,{recursive:true,force:true});}
}
function terminalStatus(rows,candidate){
  need(Array.isArray(rows)&&rows.length<100&&rows.every(v=>id(v.id))&&new Set(rows.map(v=>v.id)).size===rows.length);
  const hits=rows.filter(s=>s.context===V2_CONTEXT),old=rows.filter(s=>s.context==="Test deployment verified");
  need(hits.length===1&&hits[0].state==="success"&&hits[0].creator?.type==="Bot"&&hits[0].creator.login==="github-actions[bot]"
    &&id(hits[0].creator.id)&&typeof hits[0].target_url==="string"&&!old.some(s=>s.state==="success"));
  const prefix="https://github.com/"+REPO+"/actions/runs/",raw=hits[0].target_url;
  need(raw.startsWith(prefix));const number=raw.slice(prefix.length);
  need(/^[1-9][0-9]{0,15}$/.test(number)&&String(Number(number))===number&&id(Number(number)));
  return {status:hits[0],publisherRun:Number(number),legacyCount:old.length};
}
function terminalJobs(page,run,issuer,source,branch){
  need(page?.total_count===1&&Array.isArray(page.jobs)&&page.jobs.length===1);
  const job=page.jobs[0],checkout=issuer==="steady"?"Post Checkout exact reviewed current main":"Post Checkout exact reviewed protected source";
  const steps=[...TERMINAL_SETUP[issuer],"Materialize exact categorical publisher receipt","Upload exact categorical publisher receipt",checkout,"Complete job"];
  need(id(job.id)&&job.run_id===run&&job.run_attempt===1&&job.head_sha===source&&job.head_branch===branch
    &&job.name===(issuer==="steady"?"Verify and publish exact ordinary v2 readiness":"Verify and publish exact reviewed v2 transition evidence")
    &&job.status==="completed"&&job.conclusion==="success"&&Array.isArray(job.steps)&&job.steps.length===steps.length
    &&job.steps.every((s,i)=>id(s.number)&&(i===0||s.number>job.steps[i-1].number)&&s.name===steps[i]&&s.status==="completed"&&s.conclusion==="success"));
  return job;
}
async function exactHistoricalTransition(api,row){
  const initialPin=await verifyInitialBaseline(api,row.main);
  const [r,b,c]=await Promise.all([api.commit(row.source),api.commit(row.baseline),api.commit(row.candidate)]);
  need(c.sha===row.candidate&&row.candidate!==INITIAL_TRANSITION.candidate&&Array.isArray(c.parents)&&c.parents.length===1&&c.parents[0].sha===INITIAL_TRANSITION.candidate);
  need(r.sha===row.source&&b.sha===row.baseline&&Array.isArray(r.parents)&&r.parents.length===1&&r.parents[0].sha===row.baseline&&Array.isArray(b.parents)&&b.parents.length===1&&b.parents[0].sha===INITIAL_TRANSITION.baseline);
  for(const [commit,parent] of [[b,INITIAL_TRANSITION.baseline],[r,row.baseline]]){
    const list=await api.associated(commit.sha);need(list.length===1&&id(list[0].number)&&list[0].merge_commit_sha===commit.sha);
    const p=await api.pr(list[0].number),reviews=await api.reviews(p.number);sourcePR(p,reviews,list[0],commit.sha,parent);
    const approved=await api.commit(p.head.sha);need(approved.sha===p.head.sha&&approved.tree?.sha===commit.tree?.sha);
  }
  const compare=await api.compare(row.baseline,row.source),tree=await exactTree(api,r,[REQUEST]);
  need(compare.status==="ahead"&&compare.base_commit?.sha===row.baseline&&compare.merge_base_commit?.sha===row.baseline
    &&compare.ahead_by===1&&compare.behind_by===0&&compare.total_commits===1&&compare.commits?.length===1&&compare.commits[0].sha===row.source
    &&compare.files?.length===1&&compare.files[0].filename===REQUEST&&compare.files[0].status==="added"&&compare.files[0].sha===tree[REQUEST].sha);
  const raw=bytes(await api.file(row.source,REQUEST),REQUEST),pin=filePin(raw);need(pin.blob===tree[REQUEST].sha&&pin.sha256===row.owningInputPin);
  const request=JSON.parse(raw.toString("utf8")).request;verifyRequestEnvelope(raw,request);
  need(request.currentMain===row.main&&request.baseline===row.baseline&&request.candidate===row.candidate
    &&request.candidateRun===row.run&&request.candidateAttempt===row.attempt&&request.sourceContractPin===row.sourceContractPin
    &&request.consumerShapePin===row.consumerPin&&request.identityHandoffPin===row.identityBundlePin
    &&request.nativeDeployment===row.deployment&&request.nativeDeploymentStatus===row.deploymentStatus);
  need(await verifyInitialBaseline(api,row.main)===initialPin);
}
async function verifyTerminalNative({api,currentMain,candidate,mode,expectedRun=null,expectedAttempt=null,expectedMain=null,readArchive}){
  try{
    need(hex(currentMain,40)&&hex(candidate,40)&&["current","historical"].includes(mode)&&typeof readArchive==="function"
      &&(expectedRun===null||id(expectedRun))&&(expectedAttempt===null||id(expectedAttempt))&&(expectedMain===null||hex(expectedMain,40)));
    const fence=async()=>{
      const [repository,main,rule,rows]=await Promise.all([api.repo(),api.branch("main"),api.rule(MAIN),api.applicable("main")]);
      need(sameRepo(repository)&&repository.default_branch==="main"&&main.name==="main"&&main.protected===true&&main.commit?.sha===currentMain);
      return steadyRule(rule,rows);
    };
    const rulePin=await fence(),statuses=await api.statuses(candidate),selected=terminalStatus(statuses,candidate),p=await api.run(selected.publisherRun);
    const issuer=p?.path===STEADY_WORKFLOW?"steady":p?.path===WORKFLOW?"transition":null;
    need(issuer!==null);const branch=issuer==="steady"?"main":BRANCH,event=issuer==="steady"?"workflow_run":"push";
    if(issuer==="steady")need(selected.legacyCount===0);
    const path=issuer==="steady"?STEADY_WORKFLOW:WORKFLOW;
    const exactPublisher=v=>need(v?.id===selected.publisherRun&&v.run_attempt===1&&v.head_branch===branch&&hex(v.head_sha,40)
      &&v.head_sha===p.head_sha&&v.path===path&&v.event===event&&sameRepo(v.repository)&&sameRepo(v.head_repository)
      &&id(v.workflow_id)&&v.workflow_id===p.workflow_id&&v.status==="completed"&&v.conclusion==="success");
    exactPublisher(p);exactPublisher(await api.attempt(p.id,1));
    const start=terminalClock(p.run_started_at),end=terminalClock(p.updated_at),statusTime=terminalClock(selected.status.created_at);
    need(start<=statusTime&&statusTime<=end);
    const job=terminalJobs(await api.jobs(p.id,1),p.id,issuer,p.head_sha,branch);
    const expected={candidate,publisherRun:p.id,source:p.head_sha,branch,statusId:selected.status.id};
    const original=await readArchive(expected),row=original.receipt;
    need(row?.issuer===issuer&&row.source===p.head_sha&&row.candidate===candidate&&row.publisherRun===p.id&&row.publisherAttempt===1
      &&row.publisherJob===job.id&&row.statusId===selected.status.id&&id(original.artifact)&&id(original.size)&&original.size<=16384
      &&hex(original.digest,64)&&hex(original.memberDigest,64)&&statusTime<=terminalClock(original.createdAt)&&terminalClock(original.createdAt)<=end
      &&(expectedRun===null||row.run===expectedRun)&&(expectedAttempt===null||row.attempt===expectedAttempt)&&(expectedMain===null||row.main===expectedMain));
    const commit=await api.commit(row.source),tree=await exactTree(api,commit,[path]),raw=bytes(await api.file(row.source,path),path);
    need(commit.sha===row.source&&filePin(raw).blob===tree[path].sha&&tree[path].sha===row.workflowBlob);
    if(mode==="current"){
      need(row.main===currentMain);const feature=await api.branch(row.branch);need(feature.name===row.branch&&feature.commit?.sha===candidate);
      if(issuer==="steady")need(row.issuerSourcePin===rulePin);
    }else if(row.main!==currentMain){
      const cmp=await api.compare(row.main,currentMain);
      need(cmp.status==="ahead"&&cmp.base_commit?.sha===row.main&&cmp.merge_base_commit?.sha===row.main&&cmp.behind_by===0);
    }
    if(issuer==="transition")await exactHistoricalTransition(api,row);
    else{
      need(row.source===row.main&&row.baseline===row.main&&ordinaryBranch(row.branch));
      const candidateCommit=await api.commit(candidate),dataTree=await exactTree(api,candidateCommit,[OWNING_DATA]);
      const data=bytes(await api.file(candidate,OWNING_DATA),OWNING_DATA),dp=filePin(data);
      need(candidateCommit.sha===candidate&&data.length<=65536&&dp.blob===dataTree[OWNING_DATA].sha&&dp.sha256===row.owningInputPin);
    }
    const tested=mode==="current"?await api.run(row.run):await api.attempt(row.run,row.attempt);
    steadyRun(tested,row.run,row.branch,candidate,CANDIDATE_WORKFLOW,row.attempt,"push",true);
    const page=await api.jobs(row.run,row.attempt);
    need(Array.isArray(page.jobs)&&page.total_count===page.jobs.length&&page.jobs.length<=64&&page.jobs.every(j=>id(j.id)&&j.run_id===row.run
      &&j.run_attempt===row.attempt&&j.head_sha===candidate&&j.head_branch===row.branch)&&new Set(page.jobs.map(j=>j.id)).size===page.jobs.length);
    const requiredJobs=["Admit current repository feature push","Build and local tests","Verify deployment source on reviewed main",
      "Prepare TEST OAuth on reviewed main","Publish the approved TEST revision","Deploy test and run integration","Verify trusted deployed integration"];
    need(requiredJobs.every(name=>{const found=page.jobs.filter(j=>j.name===name);
      return found.length===1&&found[0].status==="completed"&&found[0].conclusion==="success";}));
    for(const [name,step] of [["Build and local tests","Validate exact local v2 test inventories"],
      ["Publish the approved TEST revision","Upload package custody digest receipt (test)"],["Deploy test and run integration","Run deployed integration tests"],
      ["Verify trusted deployed integration","Run trusted deployed integration tests at "+row.baseline]]){
      const found=page.jobs.filter(j=>j.name===name&&j.status==="completed"&&j.conclusion==="success");
      need(found.length===1&&Array.isArray(found[0].steps));
      const exact=found[0].steps.filter(s=>s.name===step);
      need(exact.length===1&&exact[0].status==="completed"&&exact[0].conclusion==="success");
    }
    if(mode==="current"){
      const publish=page.jobs.find(j=>j.name==="Publish the approved TEST revision");
      const urls=["https://github.com/"+REPO+"/actions/runs/"+row.run+"/job/"+publish.id,
        "https://github.com/"+REPO+"/runs/"+row.run+"/jobs/"+publish.id];
      need(urls.includes(publish.html_url));
      const newest=rows=>{need(Array.isArray(rows)&&rows.length>0&&rows.length<=3200&&rows.every(x=>id(x.id))&&new Set(rows.map(x=>x.id)).size===rows.length);
        const times=rows.map(x=>terminalClock(x.created_at));need(times.every((t,i)=>i===0||times[i-1]>t));return rows[0];};
      const ds=await api.deployments(),d=newest(ds),url="https://api.github.com/repos/"+REPO;
      need(d.id===row.deployment&&d.sha===candidate);
      const ss=await api.deploymentStatuses(row.deployment),status=newest(ss);
      need(ds.every(x=>x.environment==="test"&&x.repository_url===url&&x.url===url+"/deployments/"+x.id)
        &&ss.every(x=>x.deployment_url===d.url&&x.repository_url===url&&x.url===d.url+"/statuses/"+x.id&&terminalClock(x.created_at)>=terminalClock(d.created_at))
        &&d.id===row.deployment&&d.sha===candidate&&status.id===row.deploymentStatus&&status.environment==="test"&&status.state==="success");
      const links=[status.log_url,status.target_url].filter(x=>x!==null&&x!==undefined&&x!=="");
      need(links.length>0&&links.every(x=>x===publish.html_url)&&canonical(await api.deployments())===canonical(ds)
        &&canonical(await api.deploymentStatuses(row.deployment))===canonical(ss));
      const head=await api.branch(row.branch);need(head.name===row.branch&&head.commit?.sha===candidate);
    }
    exactPublisher(await api.run(p.id));need(await fence()===rulePin&&canonical(await api.statuses(candidate))===canonical(statuses));
    if(mode==="current"){
      const head=await api.branch(row.branch);need(head.name===row.branch&&head.commit?.sha===candidate);
      steadyRun(await api.run(row.run),row.run,row.branch,candidate,CANDIDATE_WORKFLOW,row.attempt,"push",true);
    }else steadyRun(await api.attempt(row.run,row.attempt),row.run,row.branch,candidate,CANDIDATE_WORKFLOW,row.attempt,"push",true);
    return Object.freeze({...row,artifact:original.artifact,artifactDigest:original.digest,artifactMemberDigest:original.memberDigest});
  }catch(_){throw new Error(REFUSAL);}
}
async function readNativeV2Terminal({github,token,currentMain,candidate,mode,expectedRun=null,expectedAttempt=null,expectedMain=null}){
  const api=transport(github);return verifyTerminalNative({api,currentMain,candidate,mode,expectedRun,expectedAttempt,expectedMain,
    readArchive:expected=>readTerminalSource(api,token,currentMain,expected)});
}
async function candidateFromPublisherSignal({github,token,currentMain,run,mode}){
  try{
    need(hex(currentMain,40)&&id(run?.id)&&run.run_attempt===1&&run.path===STEADY_WORKFLOW&&run.event==="workflow_run"
      &&run.head_branch==="main"&&hex(run.head_sha,40)&&sameRepo(run.head_repository)&&run.status==="completed"&&run.conclusion==="success");
    const api=transport(github),actual=await api.run(run.id);
    need(actual.id===run.id&&actual.run_attempt===1&&actual.path===STEADY_WORKFLOW&&actual.event==="workflow_run"
      &&actual.head_branch==="main"&&actual.head_sha===run.head_sha&&sameRepo(actual.repository)&&sameRepo(actual.head_repository)
      &&actual.status==="completed"&&actual.conclusion==="success");
    const page=await api.artifacts(run.id),prefix="identity-v2-publisher-"+run.id+"-1-";
    need(Array.isArray(page.artifacts)&&page.total_count===page.artifacts.length&&page.artifacts.length<=64);
    if(page.artifacts.length===0){
      // The actual workflow also wakes on nonordinary/main completions. Its
      // exact skipped job is a no-op, not a terminal positive receipt.
      const jobs=await api.jobs(run.id,1);need(jobs?.total_count===1&&Array.isArray(jobs.jobs)&&jobs.jobs.length===1);
      const j=jobs.jobs[0];need(j.name==="Verify and publish exact ordinary v2 readiness"&&j.run_id===run.id&&j.run_attempt===1
        &&j.head_sha===actual.head_sha&&j.head_branch==="main"&&j.status==="completed"&&j.conclusion==="skipped");
      return null;
    }
    const selected=page.artifacts.filter(a=>typeof a.name==="string"&&a.name.startsWith(prefix));
    need(selected.length===1&&id(selected[0].id)&&selected[0].expired===false&&hex(selected[0].name.slice(prefix.length),40)
      &&selected[0].workflow_run?.id===run.id&&selected[0].workflow_run.head_sha===actual.head_sha&&selected[0].workflow_run.head_branch==="main"
      &&selected[0].workflow_run.repository_id===RID&&selected[0].workflow_run.head_repository_id===RID);
    const candidate=selected[0].name.slice(prefix.length);
    const receipt=await readNativeV2Terminal({github,token,currentMain,candidate,mode,expectedMain:run.head_sha});
    need(receipt.publisherRun===run.id&&receipt.artifact===selected[0].id&&receipt.issuer==="steady");return receipt;
  }catch(_){throw new Error(REFUSAL);}
}
module.exports={acquireSource,verifyFeatureAdmission,acquireSteadySource,readNativeV2Terminal,verifyTerminalNative,candidateFromPublisherSignal,nativeDeploymentPages,pipelineDigest,PIPELINE,ADMISSION,FEATURE,REFUSAL};
