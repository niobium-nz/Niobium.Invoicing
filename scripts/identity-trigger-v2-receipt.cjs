"use strict";
// Version-neutral supplied receipt shape only. No source classification,
// native acquisition, publisher selection, status write or operation admission.
const {createHash}=require("node:crypto");
const REPO="niobium-nz/Niobium.Invoicing";
const V1="identity-interactive-v1";
const V2="identity-trigger-only-v2";
const LEGACY_CONTEXT="Test deployment verified";
const LEGACY_INTEGRATION=15368;
const NATIVE_CONTEXT="Identity trigger-only TEST deployment verified";
const REPOSITORY_ID=1329624089;
const MAIN_RULE_ID=30316505;
const TRANSITION_BRANCH="identity-v2-transition";
const TRANSITION_WORKFLOW=".github/workflows/identity-v2-transition-publisher.yml";
const MAIN_WORKFLOW=".github/workflows/pr-readiness.yml";
const REFUSAL="Versioned Identity TEST receipt declaration refused.";
const HISTORICAL=new Set(["historical-readiness","historical-recovery-readonly","historical-rollback-check"]);
const V2_PURPOSES=new Set(["promotion","manual-release","registration-readiness","recovery",
  "rollback-check","portal-public-readiness"]);
const positive=value=>Number.isSafeInteger(value)&&value>0;
const hex=(value,size)=>typeof value==="string"&&value.length===size&&new RegExp("^[0-9a-f]{"+size+"}$").test(value);
const text=(value,max)=>typeof value==="string"&&value.length>0&&value.length<=max&&/^[ -~]+$/.test(value)
  &&value===value.trim();
function need(ok){if(!ok)throw new Error(REFUSAL);}
function closed(value,keys){
  need(value!==null&&typeof value==="object"&&!Array.isArray(value)
    &&[Object.prototype,null].includes(Object.getPrototypeOf(value))
    &&Object.keys(value).length===keys.length&&keys.every(key=>Object.hasOwn(value,key)));
}
function canonical(value){
  if(value===null||typeof value!=="object")return JSON.stringify(value);
  return "{"+Object.keys(value).sort().map(key=>JSON.stringify(key)+":"+canonical(value[key])).join(",")+"}";
}
function same(left,right){return canonical(left)===canonical(right);}
function issuerValid(issuer,contract){
  need(issuer&&typeof issuer.kind==="string");
  if(contract===V1){
    closed(issuer,["kind","integrationId","context","statusId"]);
    need(issuer.kind==="legacy-actions-status"&&issuer.integrationId===LEGACY_INTEGRATION
      &&issuer.context===LEGACY_CONTEXT&&positive(issuer.statusId));
  }else if(issuer.kind==="native-required-workflow"){
    // These are independently supplied coordinates, not evidence this
    // organization actually supports/installed this native capability.
    closed(issuer,["kind","ruleId","workflowRepositoryId","workflowSource","workflowBlob","workflowPath","checkName","integrationId","checkRunId"]);
    need(positive(issuer.ruleId)&&positive(issuer.workflowRepositoryId)&&hex(issuer.workflowSource,40)
      &&hex(issuer.workflowBlob,40)&&typeof issuer.workflowPath==="string"
      &&/^\.github\/workflows\/[a-zA-Z0-9_-]+\.ya?ml$/.test(issuer.workflowPath)
      &&text(issuer.checkName,128)&&issuer.checkName.toLowerCase()!==LEGACY_CONTEXT.toLowerCase()
      &&positive(issuer.integrationId)&&positive(issuer.checkRunId));
  }else if(issuer.kind==="protected-actions-status"){
    // Existing native status integration identifies Actions, not an individual
    // workflow. Independent exact publisher provenance and admission must be
    // established elsewhere; this checker only binds the supplied declaration.
    closed(issuer,["kind","ruleId","sourceRuleId","workflowRepositoryId","phase","sourceBranch",
      "workflowSource","workflowBlob","workflowPath","publisherRun","publisherAttempt",
      "publisherEvidencePin","protectedBranch","integrationId","context","statusId"]);
    need(issuer.ruleId===MAIN_RULE_ID&&positive(issuer.sourceRuleId)
      &&issuer.workflowRepositoryId===REPOSITORY_ID&&issuer.integrationId===LEGACY_INTEGRATION
      &&issuer.context===NATIVE_CONTEXT&&issuer.protectedBranch===true
      &&hex(issuer.workflowSource,40)&&hex(issuer.workflowBlob,40)
      &&positive(issuer.publisherRun)&&issuer.publisherAttempt===1&&positive(issuer.statusId)
      &&hex(issuer.publisherEvidencePin,64));
    need((issuer.phase==="transition"&&issuer.sourceBranch===TRANSITION_BRANCH
      &&issuer.workflowPath===TRANSITION_WORKFLOW&&issuer.sourceRuleId!==MAIN_RULE_ID)
      ||(issuer.phase==="steady"&&issuer.sourceBranch==="main"
      &&issuer.workflowPath===MAIN_WORKFLOW&&issuer.sourceRuleId===MAIN_RULE_ID));
  }else if(issuer.kind==="dedicated-status-app"){
    closed(issuer,["kind","ruleId","appId","installationId","context","statusId"]);
    need(positive(issuer.ruleId)&&positive(issuer.appId)&&issuer.appId!==LEGACY_INTEGRATION
      &&positive(issuer.installationId)&&positive(issuer.statusId)&&text(issuer.context,128)
      &&issuer.context.toLowerCase()!==LEGACY_CONTEXT.toLowerCase());
  }else need(false);
}
function validateExpected(expected){
  closed(expected,["schema","repository","contract","purpose","source","run","attempt","sourceContractPin","issuer","proof"]);
  need(expected.schema===2&&expected.repository===REPO&&hex(expected.source,40)
    &&positive(expected.run)&&positive(expected.attempt)&&hex(expected.sourceContractPin,64)
    &&[V1,V2].includes(expected.contract));
  issuerValid(expected.issuer,expected.contract);
  if(expected.contract===V1){
    // Old green evidence is historical-only, never an active operation or
    // a substitute for v2, including old interactive rollback.
    need(HISTORICAL.has(expected.purpose));
    closed(expected.proof,["legacyReceiptPin"]);
    need(hex(expected.proof.legacyReceiptPin,64));
  }else{
    need(V2_PURPOSES.has(expected.purpose));
    if(expected.issuer.kind==="protected-actions-status"){
      // Publishing is a different independently qualified native run;
      // the candidate cannot certify its own deployment with its run.
      need(expected.issuer.publisherRun!==expected.run&&expected.issuer.workflowSource!==expected.source);
    }
    closed(expected.proof,["consumerShapePin","identityHandoffPin","candidateInventory","trustedInventory",
      "nativeDeployment","nativeDeploymentStatus"]);
    for(const key of ["consumerShapePin","identityHandoffPin","candidateInventory","trustedInventory"])
      need(hex(expected.proof[key],64));
    need(positive(expected.proof.nativeDeployment)&&positive(expected.proof.nativeDeploymentStatus));
  }
}
function verifyVersionedReceipt(expected,observed){
  try{
    validateExpected(expected);
    // The future adapter may supply only a single exact independently
    // selected version/issuer declaration. No mixed or ambiguous context.
    need(Array.isArray(observed)&&observed.length===1);
    const receipt=observed[0];
    closed(receipt,["binding","state","historical","current"]);
    validateExpected(receipt.binding);
    need(same(receipt.binding,expected)&&receipt.state==="success"
      &&typeof receipt.historical==="boolean"&&typeof receipt.current==="boolean");
    need(expected.contract===V1?receipt.historical===true&&receipt.current===false:
      receipt.historical===false&&receipt.current===true);
    const pin=createHash("sha256").update("identity-versioned-receipt-shape-v2\0","ascii")
      .update(canonical(receipt),"utf8").digest("hex");
    return Object.freeze({contract:expected.contract,issuerKind:expected.issuer.kind,shapePin:pin});
  }catch(_){throw new Error(REFUSAL);}
}
module.exports={verifyVersionedReceipt,REFUSAL,V1,V2,NATIVE_CONTEXT};
