"use strict";
const test=require("node:test");
const assert=require("node:assert/strict");
const {verifyTransitionDeclaration,REFUSAL,BRANCH,WORKFLOW,CONTEXT,JOB,STEPS}=require("./identity-v2-transition-request.cjs");
const sha=x=>x.repeat(40), digest=x=>x.repeat(64);
function fixture(){
  const request={schema:1,repository:"niobium-nz/Niobium.Invoicing",repositoryId:1329624089,
    contract:"identity-trigger-only-v2",currentMain:sha("a"),baseline:sha("b"),candidate:sha("c"),
    candidatePR:11,candidateRun:22,candidateAttempt:1,candidateWorkflowBlob:sha("d"),sourceContractPin:digest("a"),
    consumerShapePin:digest("b"),identityHandoffPin:digest("c"),candidateInventory:digest("d"),
    trustedInventory:digest("e"),nativeDeployment:44,nativeDeploymentStatus:45};
  const source={repositoryId:1329624089,branch:BRANCH,source:sha("e"),parent:request.baseline,
    workflowPath:WORKFLOW,workflowBlob:sha("f"),requestBlob:sha("a"),sourceRuleId:50,
    sourceProtected:true,mainProtected:true,currentMain:request.currentMain,sourceReviewPin:digest("f"),
    candidateReviewPin:digest("a"),immutableSourcePin:digest("b")};
  const publisher={repositoryId:1329624089,run:33,attempt:1,event:"push",branch:BRANCH,
    head:source.source,workflowPath:WORKFLOW,workflowBlob:source.workflowBlob,
    job:55,jobName:JOB,steps:STEPS.map((name,i)=>({name,number:i+2,status:"completed",conclusion:"success"})),
    status:"completed",conclusion:"success"};
  const status={id:66,repositoryId:1329624089,source:request.candidate,integrationId:15368,
    context:CONTEXT,state:"success",targetUrl:"https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/33"};
  return {request,source,publisher,status};
}
function refuse(expected,observed=[structuredClone(expected)]){
  assert.throws(()=>verifyTransitionDeclaration(expected,observed),{message:REFUSAL});
}
test("exact independently supplied complete transition terminal shape, no eligibility or authority",()=>{
  const p=fixture(), result=verifyTransitionDeclaration(p,[structuredClone(p)]);
  assert.equal(result.contract,"identity-trigger-only-v2");assert.match(result.shapePin,/^[0-9a-f]{64}$/);
  assert.ok(Object.isFrozen(result));assert.equal(result.eligible,undefined);assert.equal(result.publisherVerified,undefined);
});
test("repinned old main baseline, candidate-selected source, unprotected or wrong branch refuses",()=>{
  for(const change of [
    p=>p.request.baseline=p.request.currentMain,p=>p.source.source=p.request.candidate,
    p=>p.source.sourceProtected=false,p=>p.source.mainProtected=false,
    p=>p.source.branch="feature/invented",p=>p.source.sourceRuleId=30316505,
    p=>p.source.currentMain=sha("d"),p=>p.source.parent=sha("d"),p=>p.source.workflowPath=".github/workflows/pr-readiness.yml",
    p=>delete p.source.sourceReviewPin,p=>p.request.contract="identity-interactive-v1",
    p=>p.request.extra="invented"]){
    const p=fixture();change(p);refuse(p);
  }
});
test("repinned wrong native run, rerun, incomplete step or self-issued target refuses",()=>{
  for(const change of [
    p=>p.publisher.run=p.request.candidateRun,p=>p.publisher.attempt=2,p=>p.publisher.event="workflow_run",
    p=>p.publisher.head=p.request.candidate,p=>p.publisher.workflowBlob=sha("a"),
    p=>p.publisher.jobName="Invented",p=>p.publisher.status="in_progress",
    p=>p.publisher.steps[0].conclusion="failure",p=>p.publisher.steps[1].number=p.publisher.steps[0].number,
    p=>p.publisher.steps.pop(),p=>p.publisher.steps.push({...p.publisher.steps[1]}),
    p=>p.status.integrationId=99,p=>p.status.context="Test deployment verified",
    p=>p.status.source=p.source.source,p=>p.status.targetUrl="https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/22",
    p=>p.status.state="pending"]){
    const p=fixture();change(p);refuse(p);
  }
});
test("all actual expected proof and publisher pins independently match, no mixed rows",()=>{
  const p=fixture();
  for(const change of [
    q=>q.request.consumerShapePin=digest("f"),q=>q.request.identityHandoffPin=digest("f"),
    q=>q.request.candidateRun=23,q=>q.source.sourceReviewPin=digest("e"),
    q=>q.source.candidateReviewPin=digest("e"),q=>q.source.immutableSourcePin=digest("e"),
    q=>q.publisher.job=56,q=>q.status.id=67]){
    const q=structuredClone(p);change(q);refuse(p,[q]);
  }
  refuse(p,[]);refuse(p,[p,p]);
});

test("repinned trailing newline cannot be an exact source, review or digest pin",()=>{
  for(const suffix of ["\n","\r","\u2028","\u2029"]){
    for(const change of [p=>p.source.requestBlob+=suffix,p=>p.source.sourceReviewPin+=suffix,
      p=>p.request.identityHandoffPin+=suffix]){
      const p=fixture();change(p);refuse(p);
    }
  }
});
