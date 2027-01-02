"use strict";
const test=require("node:test"),assert=require("node:assert/strict");
const {createHash}=require("node:crypto");
const {verifyNativeSource,sourceContractPin,adminRuleCustody,INITIAL_TRANSITION,REFUSAL,PINS,SOURCE_CHECK,MAIN_RULES,CORE_RULES,CANDIDATE_WORKFLOW}=require("./identity-v2-transition-native-source.cjs");
const {BRANCH,REQUEST}=require("./identity-v2-transition-request.cjs");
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
function refuse(f){assert.throws(()=>verifyNativeSource(f.expected,f.observed),{message:REFUSAL});}
test("exact independent supplied branch/rule/review/request/source declaration, no authority",()=>{
  const f=fixture(),result=verifyNativeSource(f.expected,f.observed);
  assert.equal(result.requestPin,f.expected.requestFilePin.sha256);assert.match(result.sourcePin,/^[0-9a-f]{64}$/);
  assert.ok(Object.isFrozen(result));assert.equal(result.eligible,undefined);
});
test("native current protection, all old main protections and exact source rules refuse drift",()=>{
  for(const change of [
    f=>f.observed.main.protected=false,f=>f.observed.source.commit.sha=sha("9"),
    f=>f.observed.mainRule.bypass_actors.push({actor_id:1}),
    f=>f.observed.mainRule.rules.pop(),f=>f.observed.mainApplicable.pop(),
    f=>f.observed.sourceRule.conditions.ref_name.include=["refs/heads/feature/*"],
    f=>f.observed.sourceRule.rules.find(r=>r.type==="required_status_checks").parameters.strict_required_status_checks_policy=false,
    f=>f.observed.sourceApplicable[0].ruleset_id=MAIN,
    f=>f.observed.mainRule.rules.find(r=>r.type==="code_coverage").parameters.mode="other",
    f=>f.observed.mainRule.rules.find(r=>r.type==="required_status_checks").parameters.required_status_checks[0].context="invented"]){
    const f=fixture();change(f);refuse(f);
  }
});
test("associated native related open or merged PR is nonproof; exact owner required",()=>{
  const f=fixture();for(const rows of [f.observed.baselineAssociated,f.observed.requestAssociated])
    rows.push({number:77,state:"open",merge_commit_sha:sha("9")},{number:78,state:"closed",merge_commit_sha:sha("8")},{number:79,state:"open",merge_commit_sha:null});
  assert.equal(verifyNativeSource(f.expected,f.observed).requestPin,f.expected.requestFilePin.sha256);
  for(const mutate of [
    f=>f.observed.baselineAssociated.push({...f.observed.baselineAssociated[0],number:77}),
    f=>f.observed.baselineAssociated.push({number:77,state:"open",merge_commit_sha:"invalid"}),
    f=>f.observed.baselineAssociated[0].merge_commit_sha=sha("9"),
    f=>f.observed.baselineAssociated[0].state="open",
    f=>f.observed.baselineAssociated[0].base.ref="main",
    f=>f.observed.baselineAssociated[0].head.repo={id:1,full_name:"invented/foreign"}
  ]){const f=fixture();mutate(f);refuse(f);}
});
test("source PR exact protected source independent reviews and single data-only squash child",()=>{
  for(const change of [
    f=>f.observed.baselineCommit.parents.push({sha:sha("9")}),
    f=>f.observed.baselineCommit.parents[0].sha=INITIAL_TRANSITION.main,
    f=>f.observed.baselineCommit.parents[0].sha=sha("9"),
    f=>f.observed.candidateCommit.parents[0].sha=INITIAL_TRANSITION.main,
    f=>f.observed.candidateCommit.parents.push({sha:sha("9")}),
    f=>f.observed.sourceCommit.parents[0].sha=sha("9"),
    f=>f.observed.requestAssociated.push(f.observed.requestPR),
    f=>f.observed.baselinePR.head.ref="feature/invented",
    f=>f.observed.requestPR.merge_commit_sha=sha("9"),
    f=>f.observed.baselineReviews[0].commit_id=sha("9"),
    f=>f.observed.requestReviews.push({id:71,user:{id:9,login:"other",type:"User"},state:"CHANGES_REQUESTED",commit_id:f.expected.requestHead}),
    f=>f.observed.requestCompare.files.push({filename:"scripts/extra",status:"modified"}),
    f=>f.observed.requestCompare.files[0].status="modified",
    f=>f.observed.requestCompare.total_commits=2]){
    const f=fixture();change(f);refuse(f);
  }
});
test("candidate exact current independent approved main-target head refuses drift or alias",()=>{
  for(const change of [
    f=>f.observed.candidatePR.draft=true,f=>f.observed.candidatePR.base.sha=sha("9"),
    f=>f.observed.candidatePR.head.ref="feature/reviewed-release-invented\n",
    f=>f.observed.candidatePR.user={id:965517,login:"5he11"},
    f=>f.observed.candidateReviews[0].commit_id=sha("9"),
    f=>f.observed.candidateBranch.commit.sha=sha("9"),
    f=>f.observed.candidateCompare.merge_base_commit.sha=sha("9")]){
    const f=fixture();change(f);refuse(f);
  }
});
test("exact source files/bytes and canonical request before any eligibility",()=>{
  for(const change of [
    f=>f.observed.sourceFiles[PINS[0]].content="YQ==",
    f=>delete f.observed.baselineFiles[PINS[1]],
    f=>f.observed.sourceFiles.extra={},
    f=>f.observed.requestFile.content="YQ==",
    f=>f.observed.candidateWorkflow.content="YQ==",
    f=>f.expected.candidateWorkflowPin.blob=sha("9"),
    f=>f.expected.request.identityHandoffPin=h("9"),
    f=>f.expected.request.sourceContractPin=h("9"),f=>f.observed.sourceTree[PINS[0]].mode="120000",
    f=>delete f.observed.baselineTree[PINS[1]],f=>f.observed.requestTree.type="tree",
    f=>f.observed.candidateWorkflowTree.sha=sha("9")]){
    const f=fixture();change(f);refuse(f);
  }
  for(const raw of [r=>Buffer.from(" "+canon(envelope(r))+"\n"),r=>Buffer.from(canon(envelope(r))+"\n\n"),
    r=>Buffer.from(canon(envelope(r)).replace('"schema":1','"schema":1,"schema":1')+"\n"),
    r=>Buffer.from("\ufeff"+canon(envelope(r))+"\n"),r=>Buffer.from(canon(r)+"\n"),
    r=>Buffer.from(canon({...envelope(r),extra:"invented"})+"\n"),
    r=>Buffer.from(canon({...envelope(r),identityReceipts:{deploymentZip:"YQ==",handoffZip:"Yg=="}})+"\n")]){
    const f=fixture(),[row,pin]=file(REQUEST,raw(f.expected.request));
    f.expected.requestFilePin=pin;f.observed.requestFile=row;f.observed.requestCompare.files[0].sha=pin.blob;f.observed.requestTree=tree(REQUEST,pin);
    refuse(f);
  }
});

test("same-process importer cannot alter fixed protection sets, missing rules still refuse",()=>{
  assert.ok(Object.isFrozen(CORE_RULES));assert.ok(Object.isFrozen(MAIN_RULES));
  assert.throws(()=>CORE_RULES.splice(0,1),TypeError);
  assert.throws(()=>MAIN_RULES.pop(),TypeError);
  for(const [rule,applied] of [["sourceRule","sourceApplicable"],["mainRule","mainApplicable"]]){
    for(const type of ["deletion","non_fast_forward","required_linear_history"]){
      const f=fixture();
      f.observed[rule].rules=f.observed[rule].rules.filter(r=>r.type!==type);
      f.observed[applied]=f.observed[applied].filter(r=>r.type!==type);
      refuse(f);
    }
  }
});

test("fixed integrated source and regression roster cannot omit or change test proof",()=>{
  const roster=["scripts/delivery-policy.test.cjs","scripts/reviewed-pipeline-activation.test.cjs",
    "scripts/identity-v2-transition-request.test.cjs","scripts/identity-v2-transition-native-source.test.cjs",
    "scripts/identity-trigger-v2-receipt.test.cjs","scripts/identity-v2-transition-publisher-phase.test.cjs",
    "scripts/test_identity_trigger_v2_native_adapter.py","scripts/test_identity_trigger_v2_identity_bundle.py",
    "scripts/test_identity_trigger_v2_identity_native.py","scripts/test_identity_trigger_v2_upload_link.py",
    "scripts/test_write_identity_v2_upload_link.py","scripts/test_identity_trigger_v2_composed.py",
    "scripts/test_identity_trigger_v2_native.py","scripts/test_identity_trigger_v2_artifact.py",
    "scripts/test_identity_trigger_v2.py","scripts/test_trigger_only_workflow_contract.py"];
  assert.ok(Object.isFrozen(PINS)&&roster.every(path=>PINS.includes(path)));
  for(const path of roster){
    const absent=fixture();
    delete absent.expected.sourcePins[path];delete absent.observed.baselineFiles[path];
    delete absent.observed.sourceFiles[path];delete absent.observed.baselineTree[path];
    delete absent.observed.sourceTree[path];
    absent.expected.request.sourceContractPin=sourceContractPin(absent.expected.request,
      absent.expected.sourcePins,absent.expected.candidateWorkflowPin);
    const [row,pin]=file(REQUEST,Buffer.from(canon(envelope(absent.expected.request))+"\n"));
    absent.expected.requestFilePin=pin;absent.observed.requestFile=row;
    absent.observed.requestTree=tree(REQUEST,pin);absent.observed.requestCompare.files[0].sha=pin.blob;
    refuse(absent);
    const changed=fixture();
    const [different,differentPin]=file(path,Buffer.from("invented unreviewed test change"));
    changed.observed.sourceFiles[path]=different;changed.observed.sourceTree[path]=tree(path,differentPin);
    refuse(changed);
  }
});

test("read-only native bypass omission requires independently reviewed full admin custody, never inferred empty",()=>{
  const f=fixture(),e=f.expected,o=f.observed;
  const admin=adminRuleCustody(o.mainRule,o.sourceRule,o.mainApplicable,o.sourceApplicable,e.sourceRuleId,e.mainRulePins);
  assert.deepEqual(admin,e.ruleCustody);assert.ok(Object.isFrozen(admin)&&Object.isFrozen(admin.main));
  delete o.mainRule.bypass_actors;delete o.sourceRule.bypass_actors;
  assert.match(verifyNativeSource(e,o).sourcePin,/^[0-9a-f]{64}$/);
  assert.throws(()=>adminRuleCustody(o.mainRule,o.sourceRule,o.mainApplicable,o.sourceApplicable,e.sourceRuleId,e.mainRulePins));
  const wrong=fixture();delete wrong.observed.mainRule.bypass_actors;
  wrong.expected.ruleCustody.main.adminPin=h("9");refuse(wrong);
  for(const mutate of [
    x=>delete x.expected.ruleCustody,
    x=>x.expected.ruleCustody.main.bypassEmptyConfirmed=false,
    x=>x.expected.ruleCustody.source.adminPin="0".repeat(64),
    x=>x.observed.sourceRule.updated_at="2027-01-02T00:00:01Z",
    x=>x.observed.sourceRule.bypass_actors=[{actor_id:1}],
    x=>x.expected.ruleCustody.main.adminPin=h("9")
  ]){
    const x=fixture();mutate(x);refuse(x);
  }
  const empty=fixture();
  empty.observed.sourceRule.bypass_actors=[{actor_id:1}];
  assert.throws(()=>adminRuleCustody(empty.observed.mainRule,empty.observed.sourceRule,
    empty.observed.mainApplicable,empty.observed.sourceApplicable,empty.expected.sourceRuleId,empty.expected.mainRulePins));
});

 test("native ruleset timestamps normalize equivalent native offset/fraction custody only",()=>{
  const {canonicalRuleTime,adminRuleCustody}=require("./identity-v2-transition-native-source.cjs");
  for(const value of ["2026-12-24T00:35:23.366+13:00","2026-12-23T11:35:23.366Z","2027-01-02T00:00:00Z","2027-01-02T00:00:00.1-05:30"])assert.equal(canonicalRuleTime(value),new Date(value).toISOString());
  for(const value of ["2026-02-30T00:35:23.366+13:00","2026-12-24T24:00:00Z","2026-12-24T00:35:23.366+24:00","2026-12-24T00:35:23.366+13:60","2026-12-24T00:35:23.366","2026-12-24T00:35:23Z\n"])assert.equal(canonicalRuleTime(value),null);
  const f=fixture(),o=f.observed,e=f.expected;
  o.mainRule.updated_at="2026-12-24T00:35:23.366+13:00";o.sourceRule.updated_at="2027-01-02T00:00:00.123-05:00";
  e.ruleCustody=adminRuleCustody(o.mainRule,o.sourceRule,o.mainApplicable,o.sourceApplicable,e.sourceRuleId,e.mainRulePins);
  assert.equal(e.ruleCustody.main.updatedAt,"2026-12-23T11:35:23.366Z");assert.equal(e.ruleCustody.source.updatedAt,"2027-01-02T05:00:00.123Z");
  assert.match(verifyNativeSource(e,o).sourcePin,/^[0-9a-f]{64}$/);
  // Equivalent native read-only time spelling qualifies, actual changed instant refuses.
  o.mainRule.updated_at="2026-12-23T11:35:23.366Z";delete o.mainRule.bypass_actors;
  assert.match(verifyNativeSource(e,o).sourcePin,/^[0-9a-f]{64}$/);
  o.mainRule.updated_at="2026-12-23T11:35:23.367Z";refuse(f);
  const invalid=fixture(),r=invalid.observed.mainRule; r.updated_at="2026-02-30T00:35:23.366+13:00";
  const visible={id:r.id,target:r.target,enforcement:r.enforcement,conditions:r.conditions,rules:r.rules,updatedAt:null};
  invalid.expected.ruleCustody.main={ruleId:r.id,updatedAt:null,visiblePin:digest("native-rule-visible",visible),adminPin:digest("native-rule-admin-custody",{visible,bypassActors:[]}),bypassEmptyConfirmed:true};
  delete r.bypass_actors;refuse(invalid);
 });
