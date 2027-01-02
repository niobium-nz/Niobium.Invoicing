"use strict";
// Supplied native publisher phase only, no native acquisition or writer.
const {createHash}=require("node:crypto");
const {BRANCH,WORKFLOW,CONTEXT,JOB,STEPS}=require("./identity-v2-transition-request.cjs");
const REPO="niobium-nz/Niobium.Invoicing", RID=1329624089, INTEGRATION=15368;
const REFUSAL="Identity v2 native publisher phase refused.";
const positive=v=>Number.isSafeInteger(v)&&v>0;
const hex=(v,n)=>typeof v==="string"&&v.length===n&&new RegExp("^[0-9a-f]{"+n+"}$").test(v);
function need(v){if(!v)throw new Error(REFUSAL);}
function closed(v,keys){need(v!==null&&typeof v==="object"&&!Array.isArray(v)
  &&[Object.prototype,null].includes(Object.getPrototypeOf(v))
  &&Object.keys(v).length===keys.length&&keys.every(k=>Object.hasOwn(v,k)));}
function repo(v){return v&&v.id===RID&&v.full_name===REPO;}
function text(v,max){return typeof v==="string"&&v.length>0&&v.length<=max
  &&/^[ -~]+$/.test(v)&&v===v.trim();}
function canonical(v){
  if(v===null||typeof v!=="object")return JSON.stringify(v);
  if(Array.isArray(v))return "["+v.map(canonical).join(",")+"]";
  return "{"+Object.keys(v).sort().map(k=>JSON.stringify(k)+":"+canonical(v[k])).join(",")+"}";
}
function validExpected(e){
  closed(e,["phase","source","main","candidate","candidateRun","sourcePin","workflowBlob",
    "workflowId","publisherRun","publisherJob","stepRoster","statusId"]);
  need(["prewrite","terminal"].includes(e.phase)&&[e.source,e.main,e.candidate].every(x=>hex(x,40))
    &&new Set([e.source,e.main,e.candidate]).size===3&&hex(e.sourcePin,64)&&hex(e.workflowBlob,40)
    &&[e.candidateRun,e.workflowId,e.publisherRun,e.publisherJob].every(positive)
    &&e.publisherRun!==e.candidateRun&&(e.phase==="prewrite"?e.statusId===null:positive(e.statusId)));
  need(Array.isArray(e.stepRoster)&&e.stepRoster.length>=3&&e.stepRoster.length<=32);
  const roles=[];
  for(let i=0;i<e.stepRoster.length;i++){
    const s=e.stepRoster[i];closed(s,["number","name","role"]);
    need(positive(s.number)&&text(s.name,256)&&["setup","source","evidence","publish","post"].includes(s.role)
      &&(i===0||e.stepRoster[i-1].number<s.number));
    roles.push(s.role);
  }
  const core=e.stepRoster.filter(s=>["source","evidence","publish"].includes(s.role));
  need(core.length===3&&core.every((s,i)=>s.role===["source","evidence","publish"][i]&&s.name===STEPS[i])
    &&/^setup(?: setup)* source evidence publish(?: post)*$|^source evidence publish(?: post)*$/.test(roles.join(" "))
    &&e.stepRoster.filter(s=>s.role==="setup"||s.role==="post").every(s=>!STEPS.includes(s.name))
    &&(e.phase==="terminal"||roles.at(-1)==="publish"));
}
function exactRun(r,e){
  need(r&&r.id===e.publisherRun&&r.workflow_id===e.workflowId&&r.run_attempt===1
    &&r.event==="push"&&r.path===WORKFLOW&&r.head_branch===BRANCH&&r.head_sha===e.source
    &&repo(r.repository)&&repo(r.head_repository));
  need(e.phase==="prewrite"?r.status==="in_progress"&&r.conclusion===null:
    r.status==="completed"&&r.conclusion==="success");
}
function steps(e,job){
  need(Array.isArray(job.steps)&&job.steps.length===e.stepRoster.length);
  for(let i=0;i<e.stepRoster.length;i++){
    const s=job.steps[i],expected=e.stepRoster[i];
    need(s&&s.number===expected.number&&s.name===expected.name);
    const active=e.phase==="prewrite"&&expected.role==="publish";
    need(active?s.status==="in_progress"&&s.conclusion===null:
      s.status==="completed"&&s.conclusion==="success");
  }
}
function verifyPublisherPhase(e,o){
  try{
    validExpected(e);
    closed(o,["repository","sourceBranch","mainBranch","workflow","workflowSourceBlob","latestBefore",
      "firstAttempt","jobs","latestAfter","terminalStatus"]);
    need(repo(o.repository)&&o.repository.default_branch==="main"
      &&o.sourceBranch?.name===BRANCH&&o.sourceBranch.protected===true&&o.sourceBranch.commit?.sha===e.source
      &&o.mainBranch?.name==="main"&&o.mainBranch.protected===true&&o.mainBranch.commit?.sha===e.main
      &&o.workflow?.id===e.workflowId&&o.workflow.path===WORKFLOW&&o.workflow.state==="active"
      &&o.workflowSourceBlob===e.workflowBlob);
    exactRun(o.latestBefore,e);exactRun(o.firstAttempt,e);exactRun(o.latestAfter,e);
    need(o.jobs?.total_count===1&&Array.isArray(o.jobs.jobs)&&o.jobs.jobs.length===1);
    const job=o.jobs.jobs[0];
    need(job&&job.id===e.publisherJob&&job.run_id===e.publisherRun&&job.run_attempt===1
      &&job.head_sha===e.source&&job.head_branch===BRANCH&&job.name===JOB
      &&(e.phase==="prewrite"?job.status==="in_progress"&&job.conclusion===null:
        job.status==="completed"&&job.conclusion==="success"));
    steps(e,job);
    if(e.phase==="prewrite")need(o.terminalStatus===null);
    else{
      const s=o.terminalStatus;
      closed(s,["id","source","integrationId","context","state","targetUrl"]);
      need(s.id===e.statusId&&s.source===e.candidate&&s.integrationId===INTEGRATION&&s.context===CONTEXT
        &&s.state==="success"&&s.targetUrl==="https://github.com/"+REPO+"/actions/runs/"+e.publisherRun);
    }
    // Independent adapter must authenticate actual native response,
    // source-position roster, source/evidence pins and exact final status.
    // Same GitHub Actions integration/target URL cannot establish authorship.
    const pin=createHash("sha256").update("identity-v2-publisher-phase\0","ascii").update(canonical(e),"utf8").digest("hex");
    return Object.freeze({phase:e.phase,phasePin:pin});
  }catch(_){throw new Error(REFUSAL);}
}
module.exports={verifyPublisherPhase,REFUSAL};
