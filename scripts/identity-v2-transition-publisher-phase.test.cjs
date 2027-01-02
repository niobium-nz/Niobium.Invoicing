"use strict";
const test=require("node:test"),assert=require("node:assert/strict");
const {verifyPublisherPhase,REFUSAL}=require("./identity-v2-transition-publisher-phase.cjs");
const {BRANCH,WORKFLOW,CONTEXT,JOB,STEPS}=require("./identity-v2-transition-request.cjs");
const repo={id:1329624089,full_name:"niobium-nz/Niobium.Invoicing"};
const sha=c=>c.repeat(40);
function fixture(phase){
  const source=sha("a"), main=sha("b"), candidate=sha("c"), workflowBlob=sha("d");
  const terminal=phase==="terminal", stepRoster=[{number:1,name:"Set up job",role:"setup"},
    ...STEPS.map((name,i)=>({number:i+2,name,role:["source","evidence","publish"][i]}))];
  if(terminal)stepRoster.push({number:5,name:"Complete job",role:"post"});
  const expected={phase,source,main,candidate,candidateRun:11,sourcePin:"e".repeat(64),workflowBlob,
    workflowId:22,publisherRun:33,publisherJob:44,stepRoster,statusId:terminal?55:null};
  const status=terminal?"completed":"in_progress",conclusion=terminal?"success":null;
  const run={id:33,workflow_id:22,run_attempt:1,event:"push",path:WORKFLOW,head_branch:BRANCH,
    head_sha:source,repository:repo,head_repository:repo,status,conclusion};
  const steps=stepRoster.map(s=>({number:s.number,name:s.name,
    status:!terminal&&s.role==="publish"?"in_progress":"completed",
    conclusion:!terminal&&s.role==="publish"?null:"success"}));
  const observed={repository:{...repo,default_branch:"main"},
    sourceBranch:{name:BRANCH,protected:true,commit:{sha:source}},
    mainBranch:{name:"main",protected:true,commit:{sha:main}},
    workflow:{id:22,path:WORKFLOW,state:"active"},workflowSourceBlob:workflowBlob,
    latestBefore:structuredClone(run),firstAttempt:structuredClone(run),latestAfter:structuredClone(run),
    jobs:{total_count:1,jobs:[{id:44,run_id:33,run_attempt:1,head_sha:source,head_branch:BRANCH,
      name:JOB,status,conclusion,steps}]},
    terminalStatus:terminal?{id:55,source:candidate,integrationId:15368,context:CONTEXT,state:"success",
      targetUrl:"https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/33"}:null};
  return {expected,observed};
}
function refuse(f){assert.throws(()=>verifyPublisherPhase(f.expected,f.observed),{message:REFUSAL});}
test("separate exact current prewrite and terminal phase declarations, no eligibility",()=>{
  for(const phase of ["prewrite","terminal"]){
    const f=fixture(phase),result=verifyPublisherPhase(f.expected,f.observed);
    assert.equal(result.phase,phase);assert.match(result.phasePin,/^[0-9a-f]{64}$/);
    assert.ok(Object.isFrozen(result));assert.equal(result.eligible,undefined);
  }
});
test("current native run first attempt, exact branch and workflow identity refuse drift",()=>{
  for(const change of [f=>f.observed.latestBefore.run_attempt=2,f=>f.observed.latestAfter.run_attempt=2,
    f=>f.observed.firstAttempt.event="workflow_run",f=>f.observed.sourceBranch.protected=false,
    f=>f.observed.mainBranch.commit.sha=sha("f"),f=>f.observed.workflow.state="disabled",
    f=>f.observed.workflowSourceBlob=sha("f"),f=>f.expected.publisherRun=f.expected.candidateRun,
    f=>f.observed.jobs.jobs[0].head_branch="feature/invented"]){
    const f=fixture("prewrite");change(f);refuse(f);
  }
});
test("prewrite only sole active publisher after exact earlier success; terminal requires all success",()=>{
  for(const change of [
    f=>f.observed.jobs.jobs[0].steps[1].conclusion="skipped",
    f=>f.observed.jobs.jobs[0].steps[2].status="in_progress",
    f=>f.observed.jobs.jobs[0].steps[3].status="completed",
    f=>f.observed.jobs.jobs[0].steps.push({number:5,name:"Other",status:"in_progress",conclusion:null}),
    f=>f.expected.stepRoster[1].number=1,f=>f.expected.stepRoster[1].role="setup",
    f=>f.observed.terminalStatus={id:55}]){
    const f=fixture("prewrite");change(f);refuse(f);
  }
  for(const change of [f=>f.observed.latestAfter.status="in_progress",
    f=>f.observed.jobs.jobs[0].steps[4].conclusion="failure",
    f=>f.observed.jobs.jobs[0].steps[3].conclusion="skipped",
    f=>f.observed.jobs.total_count=2,f=>f.observed.jobs.jobs[0].steps[4].number=4]){
    const f=fixture("terminal");change(f);refuse(f);
  }
});
test("terminal exact status ID and publisher run target cannot use old/candidate or mixed shape",()=>{
  for(const change of [f=>f.observed.terminalStatus.integrationId=99,
    f=>f.observed.terminalStatus.context="Test deployment verified",
    f=>f.observed.terminalStatus.targetUrl="https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/11",
    f=>f.observed.terminalStatus.source=f.expected.source,
    f=>f.observed.terminalStatus.state="pending",f=>f.observed.terminalStatus.id=56,
    f=>f.observed.terminalStatus.extra=true]){
    const f=fixture("terminal");change(f);refuse(f);
  }
});
