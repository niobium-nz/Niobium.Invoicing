"use strict";
const test=require("node:test");
const assert=require("node:assert/strict");
const {verifyVersionedReceipt,REFUSAL,V1,V2,NATIVE_CONTEXT}=require("./identity-trigger-v2-receipt.cjs");
const sha=c=>c.repeat(40), digest=c=>c.repeat(64);
function expected(contract=V2,kind="native-required-workflow"){
  const base={schema:2,repository:"niobium-nz/Niobium.Invoicing",contract,
    purpose:contract===V1?"historical-recovery-readonly":"promotion",
    source:sha("a"),run:123,attempt:2,sourceContractPin:digest("b")};
  if(contract===V1)return {...base,issuer:{kind:"legacy-actions-status",integrationId:15368,
    context:"Test deployment verified",statusId:1},proof:{legacyReceiptPin:digest("c")}};
  const issuer=kind==="native-required-workflow"?
    {kind,ruleId:1,workflowRepositoryId:9,workflowSource:sha("c"),workflowBlob:sha("d"),
      workflowPath:".github/workflows/invented-v2.yml",checkName:"Invented v2 native check",
      integrationId:15368,checkRunId:10}:
    {kind,ruleId:1,appId:99,installationId:100,context:"Invented v2 status",statusId:11};
  return {...base,issuer,proof:{consumerShapePin:digest("d"),identityHandoffPin:digest("e"),
    candidateInventory:digest("f"),trustedInventory:digest("a"),nativeDeployment:50,nativeDeploymentStatus:51}};
}
const observed=pin=>({binding:structuredClone(pin),state:"success",historical:pin.contract===V1,
  current:pin.contract===V2});
function refuse(pin,rows){assert.throws(()=>verifyVersionedReceipt(pin,rows),{message:REFUSAL});}
test("both proposed native issuer shapes and exact historical read-only, no eligibility",()=>{
  for(const pin of [expected(V1),expected(),expected(V2,"dedicated-status-app")]){
    const shape=verifyVersionedReceipt(pin,[observed(pin)]);
    assert.equal(shape.contract,pin.contract);assert.equal(shape.issuerKind,pin.issuer.kind);
    assert.match(shape.shapePin,/^[0-9a-f]{64}$/);assert.ok(Object.isFrozen(shape));
    assert.equal(shape.eligible,undefined);assert.equal(shape.source,undefined);
  }
});
test("expected v2 cannot downgrade to green v1 or mixed ambiguous statuses",()=>{
  const pin=expected(), legacy=expected(V1);
  refuse(pin,[observed(legacy)]);
  refuse(pin,[observed(pin),observed(legacy)]);
  refuse(pin,[observed(pin),observed(pin)]);
  refuse(pin,[]);
  const wrong=observed(pin);wrong.current=false;refuse(pin,[wrong]);
  const invalid=observed(pin);invalid.historical=true;refuse(pin,[invalid]);
});
test("historical v1 never authorizes new or interactive operations",()=>{
  for(const purpose of ["promotion","manual-release","recovery","registration-readiness","rollback-check","rollback-execution","portal-public-readiness"]){
    const pin={...expected(V1),purpose};refuse(pin,[observed(pin)]);
  }
  const pin={...expected(),purpose:"rollback-execution"};refuse(pin,[observed(pin)]);
});
test("historical v1 declaration cannot be simultaneously current",()=>{
  const pin=expected(V1), row=observed(pin);row.current=true;
  refuse(pin,[row]);
});
test("wrong exact source/run/attempt/issuer/proof or failed status refuses",()=>{
  const pin=expected();
  for(const change of [{source:sha("f")},{run:124},{attempt:1},{sourceContractPin:digest("f")}]) {
    const row=observed(pin);Object.assign(row.binding,change);refuse(pin,[row]);
  }
  for(const field of ["workflowRepositoryId","checkRunId","integrationId"]){
    const row=observed(pin);row.binding.issuer[field]++;refuse(pin,[row]);
  }
  for(const field of ["workflowSource","workflowBlob"]){
    const row=observed(pin);row.binding.issuer[field]=sha("f");refuse(pin,[row]);
  }
  for(const field of ["consumerShapePin","identityHandoffPin","candidateInventory","trustedInventory"]){
    const row=observed(pin);row.binding.proof[field]=digest("b");refuse(pin,[row]);
  }
  const failed=observed(pin);failed.state="failure";refuse(pin,[failed]);
});
test("repinned legacy context aliases, non-independent or unknown issuer shape refuses",()=>{
  for(const context of ["Test deployment verified","TEST DEPLOYMENT VERIFIED"," Test deployment verified"]){
    const pin=expected(V2,"dedicated-status-app");pin.issuer.context=context;
    refuse(pin,[observed(pin)]);
  }
  const sameApp=expected(V2,"dedicated-status-app");sameApp.issuer.appId=15368;
  refuse(sameApp,[observed(sameApp)]);
  const invalid=expected();invalid.issuer.workflowPath="../unexpected.yml";
  refuse(invalid,[observed(invalid)]);
  const unknown=expected();unknown.issuer.extra="invented";
  refuse(unknown,[observed(unknown)]);
});

function actions(phase="transition"){
  const pin=expected();
  pin.issuer={kind:"protected-actions-status",ruleId:30316505,
    sourceRuleId:phase==="transition"?902:30316505,workflowRepositoryId:1329624089,
    phase,sourceBranch:phase==="transition"?"identity-v2-transition":"main",
    workflowSource:sha("c"),workflowBlob:sha("d"),
    workflowPath:phase==="transition"?".github/workflows/identity-v2-transition-publisher.yml":".github/workflows/pr-readiness.yml",
    publisherRun:432,publisherAttempt:1,publisherEvidencePin:digest("e"),protectedBranch:true,
    integrationId:15368,context:NATIVE_CONTEXT,statusId:11};
  return pin;
}
test("protected Actions issuer exact independently supplied transition and steady shapes",()=>{
  for(const phase of ["transition","steady"]){
    const pin=actions(phase),result=verifyVersionedReceipt(pin,[observed(pin)]);
    assert.equal(result.issuerKind,"protected-actions-status");
    assert.equal(result.eligible,undefined);assert.equal(result.publisherVerified,undefined);
    assert.ok(Object.isFrozen(result));
  }
  const pin=actions();refuse(pin,[observed(actions("steady"))]);
});
test("Actions integration alone, wrong branch/source rule/workflow or alias refuses even repinned",()=>{
  for(const [field,value] of Object.entries({ruleId:1,sourceRuleId:30316505,workflowRepositoryId:9,
    phase:"steady",sourceBranch:"feature/invented",workflowPath:".github/workflows/pr-readiness.yml",
    publisherAttempt:2,protectedBranch:false,integrationId:99,context:"Test deployment verified",
    publisherEvidencePin:"invalid",publisherRun:123,workflowSource:sha("a")})){
    const pin=actions();pin.issuer[field]=value;refuse(pin,[observed(pin)]);
  }
  const steady=actions("steady");steady.issuer.sourceRuleId=902;refuse(steady,[observed(steady)]);
  const ambiguous=actions();delete ambiguous.issuer.publisherEvidencePin;refuse(ambiguous,[observed(ambiguous)]);
  const unknown=actions();unknown.issuer.other=true;refuse(unknown,[observed(unknown)]);
});
test("protected Actions exact publisher identity/evidence must match expected and cannot downgrade",()=>{
  const pin=actions();
  for(const [field,value] of Object.entries({sourceRuleId:903,workflowSource:sha("f"),workflowBlob:sha("f"),
    publisherRun:433,publisherEvidencePin:digest("f"),statusId:12})){
    const row=observed(pin);row.binding.issuer[field]=value;refuse(pin,[row]);
  }
  refuse(pin,[observed(pin),observed(expected(V1))]);
  refuse(pin,[observed(pin),observed(pin)]);
  refuse(pin,[observed(expected(V2,"dedicated-status-app"))]);
});

test("repinned exact hexadecimal coordinates forbid trailing line terminators",()=>{
  for(const field of ["workflowSource","workflowBlob","publisherEvidencePin"]){
    for(const suffix of ["\n","\r","\u2028","\u2029"]){
      const pin=actions();pin.issuer[field]+=suffix;refuse(pin,[observed(pin)]);
    }
  }
});
