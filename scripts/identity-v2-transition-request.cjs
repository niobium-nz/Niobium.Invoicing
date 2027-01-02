"use strict";
// Pure bounded transition request and publisher terminal declaration.
// No GitHub client, actual native authority, status writer or deployment.
const {createHash}=require("node:crypto");
const REPO="niobium-nz/Niobium.Invoicing";
const REPO_ID=1329624089;
const MAIN_RULE=30316505;
const INTEGRATION=15368;
const BRANCH="identity-v2-transition";
const WORKFLOW=".github/workflows/identity-v2-transition-publisher.yml";
const REQUEST="config/identity-v2-transition-request.json";
const CONTEXT="Identity trigger-only TEST deployment verified";
const JOB="Verify and publish exact reviewed v2 transition evidence";
const STEPS=Object.freeze(["Verify independently reviewed protected source and request",
  "Verify actual exact current TEST and Identity v2 handoff evidence",
  "Publish exact v2 transition status"]);
const REFUSAL="Identity v2 protected transition declaration refused.";
const positive=v=>Number.isSafeInteger(v)&&v>0;
const hex=(v,n)=>typeof v==="string"&&v.length===n&&new RegExp("^[0-9a-f]{"+n+"}$").test(v);
function need(ok){if(!ok)throw new Error(REFUSAL);}
function closed(v,keys){
  need(v!==null&&typeof v==="object"&&!Array.isArray(v)
    &&[Object.prototype,null].includes(Object.getPrototypeOf(v))
    &&Object.keys(v).length===keys.length&&keys.every(k=>Object.hasOwn(v,k)));
}
function requestValid(r){
  closed(r,["schema","repository","repositoryId","contract","currentMain","baseline","candidate",
    "candidatePR","candidateRun","candidateAttempt","candidateWorkflowBlob","sourceContractPin",
    "consumerShapePin","identityHandoffPin","candidateInventory","trustedInventory","nativeDeployment",
    "nativeDeploymentStatus"]);
  need(r.schema===1&&r.repository===REPO&&r.repositoryId===REPO_ID
    &&r.contract==="identity-trigger-only-v2"
    &&[r.currentMain,r.baseline,r.candidate,r.candidateWorkflowBlob].every(x=>hex(x,40))
    &&new Set([r.currentMain,r.baseline,r.candidate]).size===3
    &&[r.candidatePR,r.candidateRun,r.candidateAttempt,r.nativeDeployment,r.nativeDeploymentStatus].every(positive)
    &&[r.sourceContractPin,r.consumerShapePin,r.identityHandoffPin,r.candidateInventory,r.trustedInventory].every(x=>hex(x,64)));
}
function sourceValid(s,r){
  closed(s,["repositoryId","branch","source","parent","workflowPath","workflowBlob","requestBlob",
    "sourceRuleId","sourceProtected","mainProtected","currentMain","sourceReviewPin","candidateReviewPin",
    "immutableSourcePin"]);
  need(s.repositoryId===REPO_ID&&s.branch===BRANCH&&s.workflowPath===WORKFLOW
    &&[s.source,s.parent,s.workflowBlob,s.requestBlob].every(x=>hex(x,40))
    &&s.parent===r.baseline&&s.source!==r.baseline&&s.source!==r.candidate&&s.source!==r.currentMain
    &&positive(s.sourceRuleId)&&s.sourceRuleId!==MAIN_RULE&&s.sourceProtected===true
    &&s.mainProtected===true&&s.currentMain===r.currentMain
    &&[s.sourceReviewPin,s.candidateReviewPin,s.immutableSourcePin].every(x=>hex(x,64)));
}
function runValid(p,s,r){
  closed(p,["repositoryId","run","attempt","event","branch","head","workflowPath","workflowBlob",
    "job","jobName","steps","status","conclusion"]);
  need(p.repositoryId===REPO_ID&&positive(p.run)&&p.run!==r.candidateRun&&p.attempt===1
    &&p.event==="push"&&p.branch===BRANCH&&p.head===s.source&&p.workflowPath===WORKFLOW
    &&p.workflowBlob===s.workflowBlob&&positive(p.job)&&p.jobName===JOB
    &&p.status==="completed"&&p.conclusion==="success"&&Array.isArray(p.steps)&&p.steps.length===STEPS.length);
  for(let i=0;i<STEPS.length;i++){
    const step=p.steps[i];
    closed(step,["name","number","status","conclusion"]);
    need(step.name===STEPS[i]&&positive(step.number)&&step.status==="completed"&&step.conclusion==="success"
      &&(i===0||p.steps[i-1].number<step.number));
  }
}
function statusValid(v,p,r){
  closed(v,["id","repositoryId","source","integrationId","context","state","targetUrl"]);
  need(positive(v.id)&&v.repositoryId===REPO_ID&&v.source===r.candidate
    &&v.integrationId===INTEGRATION&&v.context===CONTEXT&&v.state==="success"
    &&v.targetUrl==="https://github.com/"+REPO+"/actions/runs/"+p.run);
}
function same(a,b){return canonical(a)===canonical(b);}
function canonical(v){
  if(v===null||typeof v!=="object")return JSON.stringify(v);
  if(Array.isArray(v))return "["+v.map(canonical).join(",")+"]";
  return "{"+Object.keys(v).sort().map(k=>JSON.stringify(k)+":"+canonical(v[k])).join(",")+"}";
}
function pin(v){return createHash("sha256").update("identity-v2-transition-terminal-shape\0","ascii")
  .update(canonical(v),"utf8").digest("hex");}
function validate(v){
  closed(v,["request","source","publisher","status"]);
  requestValid(v.request);sourceValid(v.source,v.request);
  runValid(v.publisher,v.source,v.request);statusValid(v.status,v.publisher,v.request);
}
function verifyTransitionDeclaration(expected,observed){
  try{
    validate(expected);
    need(Array.isArray(observed)&&observed.length===1);
    const row=observed[0];validate(row);need(same(row,expected));
    // All coordinates are independently supplied declarations. In particular
    // step shape/target URL/status app do not authenticate a publisher.
    return Object.freeze({contract:expected.request.contract,shapePin:pin(row)});
  }catch(_){throw new Error(REFUSAL);}
}
function verifyRequestBytes(raw, expected){
  try{
    requestValid(expected);
    need(Buffer.isBuffer(raw)&&raw.length>0&&raw.length<=8192);
    const decoded=new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(raw);
    const value=JSON.parse(decoded);requestValid(value);
    need(decoded===canonical(value)+"\n"&&same(value,expected));
    return Object.freeze({requestPin:createHash("sha256").update(raw).digest("hex")});
  }catch(_){throw new Error(REFUSAL);}
}
// Protected v2 request files use only the canonical schema2 envelope;
// the old inner checker remains a pure component, not file admission.
function verifyRequestEnvelope(raw,expected){
  try{
    requestValid(expected);
    need(Buffer.isBuffer(raw)&&raw.length>0&&raw.length<=65536);
    const decoded=new TextDecoder("utf-8",{fatal:true,ignoreBOM:true}).decode(raw);
    const value=JSON.parse(decoded);
    closed(value,["schema","request","identityReceipts"]);
    need(value.schema===2);
    closed(value.identityReceipts,["deploymentZip","handoffZip"]);
    for(const zipped of Object.values(value.identityReceipts)){
      need(typeof zipped==="string"&&zipped.length>0&&zipped.length<=21848
        &&zipped.length%4===0&&/^[A-Za-z0-9+/]+={0,2}$/.test(zipped));
      const bytes=Buffer.from(zipped,"base64");
      need(bytes.length>=22&&bytes.length<=16384&&bytes.toString("base64")===zipped);
    }
    requestValid(value.request);
    need(decoded===canonical(value)+"\n"&&same(value.request,expected));
    // Independent owning validator must verify original ZIPs and pin;
    // this merely binds exact original envelope bytes to native source.
    return Object.freeze({requestPin:createHash("sha256").update(raw).digest("hex")});
  }catch(_){throw new Error(REFUSAL);}
}
module.exports={verifyTransitionDeclaration,verifyRequestBytes,verifyRequestEnvelope,REFUSAL,BRANCH,WORKFLOW,REQUEST,CONTEXT,JOB,STEPS};
