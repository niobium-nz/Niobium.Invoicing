"use strict";
// Supplied native metadata source verification only; no API/client, token,
// environment, status write, actual native evidence or admission.
const {createHash}=require("node:crypto");
const {approvedHead}=require("./delivery-policy.cjs");
const {verifyRequestEnvelope,BRANCH,WORKFLOW,REQUEST}=require("./identity-v2-transition-request.cjs");
const REPO="niobium-nz/Niobium.Invoicing", REPO_ID=1329624089, MAIN_RULE=30316505;
const SOURCE_CHECK="Identity v2 transition source checks", LEGACY_CHECK="Test deployment verified";
const CANDIDATE_WORKFLOW=".github/workflows/azure-deploy.yml";
// Exact independently approved initial protected baseline, retained after the first real TEST trusted-source mismatch.
const INITIAL_TRANSITION=Object.freeze({main:"60cb27bda03a7297519fc5397b9932853c067432",baseline:"1759148ce3618cb991d653866811c5fdc60148fa",tree:"f3cf214bf8adf80fa7957a754f680b010127fed0",head:"539bf899a159d7b571352ca7bdf31c555aef4f3f",pr:199,review:6589836992,candidate:"b724961f42b06cf68eb43cf9fc6b01f80c80ce6f",candidateParent:"cd65aee8bbe33fc3eee9de9579a19434980a0cdc",candidateParentTree:"0680b79dc93161691a9325ce576031a5aa53a04e"});
const INTEGRATION=15368, REFUSAL="Identity v2 native source metadata refused.";
const PINS=Object.freeze([WORKFLOW,CANDIDATE_WORKFLOW,".github/workflows/identity-v2-transition-source-checks.yml",".github/workflows/pr-readiness.yml","scripts/delivery-policy.cjs","scripts/reviewed-pipeline-activation.cjs","scripts/identity-v2-transition-request.cjs",
  "scripts/identity-v2-transition-native-source.cjs","scripts/identity-trigger-v2-receipt.cjs",
  "scripts/identity-v2-transition-publisher-phase.cjs","scripts/identity_trigger_v2_native_adapter.py",
  "scripts/identity_trigger_v2_identity_bundle.py","scripts/identity_trigger_v2_identity_native.py",
  "scripts/identity_trigger_v2_upload_link.py","scripts/write_identity_v2_upload_link.py",
  "scripts/identity_trigger_v2_composed.py","scripts/identity-v2-transition-acquire-source.cjs",
  "scripts/identity_trigger_v2_evidence_acquisition.py","scripts/identity-v2-transition-publish.cjs",
  "scripts/test-publisher.cjs","scripts/test-promotion.cjs",
  "scripts/identity_trigger_v2_native.py","scripts/identity_trigger_v2_artifact.py",
  "scripts/verify-identity-trigger-v2.py","scripts/fixtures/identity-trigger-v2-inventory.json",
  "scripts/delivery-policy.test.cjs","scripts/reviewed-pipeline-activation.test.cjs",
  "scripts/identity-v2-transition-request.test.cjs","scripts/identity-v2-transition-native-source.test.cjs",
  "scripts/identity-trigger-v2-receipt.test.cjs","scripts/identity-v2-transition-publisher-phase.test.cjs",
  "scripts/test_identity_trigger_v2_native_adapter.py","scripts/test_identity_trigger_v2_identity_bundle.py",
  "scripts/test_identity_trigger_v2_identity_native.py","scripts/test_identity_trigger_v2_upload_link.py",
  "scripts/test_write_identity_v2_upload_link.py","scripts/test_identity_trigger_v2_composed.py",
  "scripts/test_identity_trigger_v2_native.py","scripts/test_identity_trigger_v2_artifact.py",
  "scripts/test_identity_trigger_v2.py","scripts/test_trigger_only_workflow_contract.py",
  "scripts/identity-v2-transition-acquire-source.test.cjs","scripts/test-publisher-preflight.test.cjs",
  "scripts/test-promotion.test.cjs","scripts/test_deployment_identity.py",
  "scripts/test_identity_trigger_v2_evidence_acquisition.py","scripts/identity-v2-transition-publish.test.cjs",
  "scripts/reviewed-manual-release.test.cjs","scripts/recovery-source.cjs","scripts/recovery-source.test.cjs",
  "scripts/readiness-source.cjs","scripts/readiness-source.test.cjs","scripts/rollback-source.cjs","scripts/rollback-source.test.cjs",
  ".github/workflows/pr-promotion.yml",".github/workflows/registration-readiness.yml",
  ".github/workflows/invoice-recovery-rehearsal.yml",".github/workflows/verified-release-rollback.yml"]);
const CORE_RULES=Object.freeze(["deletion","non_fast_forward","required_linear_history","pull_request","required_status_checks"]);
const MAIN_RULES=Object.freeze([...CORE_RULES,"required_deployments","code_quality","code_coverage"]);
const positive=v=>Number.isSafeInteger(v)&&v>0;
const hex=(v,n)=>typeof v==="string"&&v.length===n&&new RegExp("^[0-9a-f]{"+n+"}$").test(v);
function need(ok){if(!ok)throw new Error(REFUSAL);}
function closed(v,keys){
  need(v!==null&&typeof v==="object"&&!Array.isArray(v)&&[Object.prototype,null].includes(Object.getPrototypeOf(v))
    &&Object.keys(v).length===keys.length&&keys.every(k=>Object.hasOwn(v,k)));
}
function repo(v){return v&&v.id===REPO_ID&&v.full_name===REPO;}
function list(v,max){need(Array.isArray(v)&&v.length<=max);return v;}
function eqSet(v,expected){return Array.isArray(v)&&v.length===expected.length&&new Set(v).size===v.length
  &&expected.every(k=>v.includes(k));}
function ruleVisible(rule){
  return {id:rule.id,target:rule.target,enforcement:rule.enforcement,conditions:rule.conditions,
    rules:rule.rules,updatedAt:canonicalRuleTime(rule.updated_at)};
}
function canonicalRuleTime(value){
  // Native ruleset API returns RFC3339 offsets and fractional seconds.
  // Normalize the exact instant only; validation distinguishes a real
  // calendar time from Date.parse normalization.
  if(typeof value!=="string")return null;
  const match=/^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.\d{1,3})?(Z|[+-]\d{2}:\d{2})$/.exec(value);
  if(!match||match[0].length!==value.length||!Number.isFinite(Date.parse(value))||match[1].startsWith("0000"))return null;
  const wall=new Date(match[1]+"Z");
  if(!Number.isFinite(wall.getTime())||wall.toISOString().slice(0,19)!==match[1])return null;
  const zone=match[2];
  if(zone!=="Z"&&(Number(zone.slice(1,3))>23||Number(zone.slice(4,6))>59))return null;
  const canonical=new Date(value).toISOString();
  return canonical.length===24?canonical:null;
}
function exactRule(rule,id,branch,main,extraPins,custody){
  need(rule&&rule.id===id&&rule.target==="branch"&&rule.enforcement==="active");
  // GitHub intentionally omits bypass_actors for a read-only token.
  // Do not fabricate an empty list or a full-admin receipt from omission.
  if(custody===undefined){
    need(Array.isArray(rule.bypass_actors)&&rule.bypass_actors.length===0);
  }else{
    closed(custody,["ruleId","updatedAt","visiblePin","adminPin","bypassEmptyConfirmed"]);
    need(custody.ruleId===id&&typeof custody.updatedAt==="string"&&canonicalRuleTime(custody.updatedAt)!==null&&canonicalRuleTime(custody.updatedAt)===custody.updatedAt&&canonicalRuleTime(rule.updated_at)===custody.updatedAt
      &&hex(custody.visiblePin,64)&&hex(custody.adminPin,64)&&custody.adminPin!=="0".repeat(64)
      &&custody.bypassEmptyConfirmed===true&&custody.visiblePin===digest("native-rule-visible",ruleVisible(rule)));
    // This is consistency of the independently supplied ADMIN declaration
    // that explicitly confirmed an empty list, not an observation or proof
    // of any hidden field in this read-only native response.
    need(custody.adminPin===digest("native-rule-admin-custody",{visible:ruleVisible(rule),bypassActors:[]}));
    if(Object.hasOwn(rule,"bypass_actors"))
      need(Array.isArray(rule.bypass_actors)&&rule.bypass_actors.length===0
        &&custody.adminPin===digest("native-rule-admin-custody",{visible:ruleVisible(rule),bypassActors:rule.bypass_actors}));
  }
  need(rule.conditions&&rule.conditions.ref_name&&eqSet(rule.conditions.ref_name.include,
    [main?"~DEFAULT_BRANCH":"refs/heads/"+branch])&&eqSet(rule.conditions.ref_name.exclude,[]));
  const names=main?MAIN_RULES:CORE_RULES;
  need(eqSet(list(rule.rules,32).map(r=>r?.type),names));
  const rules=Map.groupBy(rule.rules,r=>r.type);
  const get=type=>rules.get(type)[0].parameters;
  const pr=get("pull_request"), check=get("required_status_checks");
  need(pr&&pr.required_approving_review_count===1&&pr.dismiss_stale_reviews_on_push===true
    &&pr.required_review_thread_resolution===true&&eqSet(pr.allowed_merge_methods,["squash"])
    &&pr.require_code_owner_review===false&&pr.require_last_push_approval===false
    &&pr.require_extra_approval_for_unattributed_changes===false&&eqSet(pr.required_reviewers,[]));
  need(check&&check.strict_required_status_checks_policy===true&&check.do_not_enforce_on_create===false
    &&Array.isArray(check.required_status_checks)&&check.required_status_checks.length===1);
  const s=check.required_status_checks[0];
  need(s&&s.context===(main?LEGACY_CHECK:SOURCE_CHECK)&&s.integration_id===INTEGRATION);
  if(main){
    need(eqSet(get("required_deployments")?.required_deployment_environments,["test"]));
    // Preserve the independently pinned native quality and coverage
    // parameter values without inventing a repository-specific schema.
    need(digest("native-rule-parameters",get("code_quality"))===extraPins.quality
      &&digest("native-rule-parameters",get("code_coverage"))===extraPins.coverage);
  }
}
function applicable(rows,id,types){
  need(eqSet(list(rows,32).map(r=>r?.type),types)&&rows.every(r=>r.ruleset_id===id
    &&r.ruleset_source_type==="Repository"&&r.ruleset_source===REPO));
}
function branch(v,name,sha){need(v&&v.name===name&&v.protected===true&&v.commit?.sha===sha);}
function commit(v,sha,parent){need(v&&v.sha===sha&&Array.isArray(v.parents)&&v.parents.length===1&&v.parents[0]?.sha===parent);}
function canonical(v,depth=0){
  need(depth<20);
  if(v===null||typeof v==="boolean"||typeof v==="string"||typeof v==="number"){
    need(typeof v!=="string"||v.length<=8192);
    need(typeof v!=="number"||Number.isFinite(v));
    return JSON.stringify(v);
  }
  if(Array.isArray(v))return "["+list(v,512).map(x=>canonical(x,depth+1)).join(",")+"]";
  need(v&&typeof v==="object"&&[Object.prototype,null].includes(Object.getPrototypeOf(v)));
  return "{"+list(Object.keys(v),128).sort().map(k=>JSON.stringify(k)+":"+canonical(v[k],depth+1)).join(",")+"}";
}
function digest(domain,v){return createHash("sha256").update("identity-v2-native-source:"+domain+"\0","ascii")
  .update(canonical(v),"utf8").digest("hex");}
function normalizedApprovals(pr,reviews){
  list(reviews,256);
  need(approvedHead(reviews,pr.head.sha,pr.user));
  const decisions=reviews.filter(r=>["APPROVED","CHANGES_REQUESTED","DISMISSED"].includes(r.state))
    .map(r=>({id:r.id,uid:r.user.id,login:r.user.login,type:r.user.type,state:r.state,commit:r.commit_id}));
  need(decisions.every(r=>positive(r.id)&&positive(r.uid)&&typeof r.login==="string"&&r.login.length<=128
    &&typeof r.type==="string"&&r.type.length<=32&&hex(r.commit,40))
    &&new Set(decisions.map(r=>r.id)).size===decisions.length);
  return digest("reviews",decisions.sort((a,b)=>a.id-b.id));
}
function exactPR(pr,number,target,head,base,merged,mergeSha){
  need(pr&&pr.number===number&&repo(pr.base?.repo)&&repo(pr.head?.repo)
    &&pr.base.ref===target&&pr.head.sha===head&&pr.draft===false
    &&pr.user&&positive(pr.user.id)&&typeof pr.user.login==="string");
  if(merged){
    need(pr.state==="closed"&&pr.merged===true&&pr.merge_commit_sha===mergeSha
      &&typeof pr.head.ref==="string"&&pr.head.ref.length<=255
      &&/^transition-source\/[A-Za-z0-9][A-Za-z0-9._-]*$/.test(pr.head.ref)
      &&!pr.head.ref.includes("..")&&!pr.head.ref.endsWith(".")&&!pr.head.ref.endsWith(".lock")
      &&pr.head.ref.length===pr.head.ref.trim().length);
    // The native squash parent independently proves the selected base;
    // GitHub's merged PR base SHA is not guaranteed immutable after merge.
  }else{
    need(pr.state==="open"&&pr.merged===false&&pr.base.sha===base
      &&typeof pr.head.ref==="string"&&pr.head.ref.length<=255
      &&/^feature\/reviewed-release-[A-Za-z0-9][A-Za-z0-9._-]*$/.test(pr.head.ref)
      &&!pr.head.ref.includes("..")&&!pr.head.ref.endsWith(".")&&!pr.head.ref.endsWith(".lock"));
    need(pr.head.ref.length===pr.head.ref.trim().length);
  }
}
function associatedMerge(rows,sha){
  need(hex(sha,40)&&list(rows,99).length>0&&rows.every(row=>row&&typeof row==="object"&&!Array.isArray(row)
    &&positive(row.number)&&["open","closed"].includes(row.state)&&(row.merge_commit_sha===null||hex(row.merge_commit_sha,40)))
    &&new Set(rows.map(row=>row.number)).size===rows.length);
  const matches=rows.filter(row=>row.merge_commit_sha===sha);
  need(matches.length===1&&matches[0].state==="closed"&&matches[0].base?.ref===BRANCH
    &&repo(matches[0].base.repo)&&repo(matches[0].head?.repo));
  return matches[0];
}
function associated(rows,number,sha){need(associatedMerge(rows,sha).number===number);}
function sourceFile(row,path,pin,tree){
  need(tree&&tree.path===path&&tree.type==="blob"&&tree.mode==="100644"&&tree.sha===pin.blob);
  need(row&&row.type==="file"&&row.path===path&&row.sha===pin.blob&&row.encoding==="base64"
    &&positive(row.size)&&row.size<=512*1024&&typeof row.content==="string"&&row.content.length<=720000);
  // Native Contents API uses newline-wrapped canonical base64. Reject
  // aliases or malformed bytes; raw and git blob pins independently match.
  const b64=row.content.replace(/\n/g,"");
  need(/^[A-Za-z0-9+/]+={0,2}$/.test(b64)&&b64.length%4===0);
  const raw=Buffer.from(b64,"base64");
  need(raw.toString("base64")===b64&&raw.length===row.size
    &&createHash("sha1").update("blob "+raw.length+"\0","ascii").update(raw).digest("hex")===pin.blob
    &&createHash("sha256").update(raw).digest("hex")===pin.sha256);
  return raw;
}
function checkPins(pins){
  closed(pins,PINS);
  for(const v of Object.values(pins)){closed(v,["blob","sha256"]);need(hex(v.blob,40)&&hex(v.sha256,64));}
}
function sourceContractPin(r,sourcePins,candidateWorkflowPin){
  return digest("source-contract",{currentMain:r.currentMain,baseline:r.baseline,candidate:r.candidate,
    sourcePins,candidateWorkflowPin});
}
function verifyNativeSource(expected,observed){
  try{
    closed(expected,["request","source","sourceRuleId","baselinePR","baselineHead","requestPR","requestHead",
      "candidateReviewPin","baselineReviewPin","requestReviewPin","mainRulePins","ruleCustody","sourcePins","requestFilePin","candidateWorkflowPin"]);
    const r=expected.request;
    need(r&&hex(expected.source,40)&&expected.source!==r.baseline&&expected.source!==r.candidate
      &&expected.source!==r.currentMain&&positive(expected.sourceRuleId)&&expected.sourceRuleId!==MAIN_RULE
      &&positive(expected.baselinePR)&&positive(expected.requestPR)&&positive(r.candidatePR)
      &&new Set([expected.baselinePR,expected.requestPR,r.candidatePR]).size===3
      &&[expected.baselineHead,expected.requestHead].every(x=>hex(x,40))
      &&[expected.candidateReviewPin,expected.baselineReviewPin,expected.requestReviewPin].every(x=>hex(x,64)));
    closed(expected.mainRulePins,["quality","coverage"]);
    need(Object.values(expected.mainRulePins).every(x=>hex(x,64)));
    checkPins(expected.sourcePins);
    closed(expected.requestFilePin,["blob","sha256"]);
    closed(expected.candidateWorkflowPin,["blob","sha256"]);
    need(hex(expected.requestFilePin.blob,40)&&hex(expected.requestFilePin.sha256,64)
      &&hex(expected.candidateWorkflowPin.blob,40)&&hex(expected.candidateWorkflowPin.sha256,64)
      &&expected.candidateWorkflowPin.blob===r.candidateWorkflowBlob
      &&r.sourceContractPin===sourceContractPin(r,expected.sourcePins,expected.candidateWorkflowPin));
    closed(observed,["repository","main","source","mainRule","sourceRule","mainApplicable","sourceApplicable",
      "baselineCommit","sourceCommit","candidateCommit","baselineAssociated","requestAssociated","baselinePR","requestPR",
      "baselineReviews","requestReviews","candidatePR","candidateReviews","candidateBranch","candidateCompare",
      "requestCompare","baselineFiles","sourceFiles","requestFile","candidateWorkflow",
      "baselineTree","sourceTree","requestTree","candidateWorkflowTree"]);
    need(repo(observed.repository)&&observed.repository.default_branch==="main");
    branch(observed.main,"main",r.currentMain);branch(observed.source,BRANCH,expected.source);
    verifyProtection(observed.mainRule,observed.sourceRule,observed.mainApplicable,observed.sourceApplicable,
      expected.sourceRuleId,expected.mainRulePins,expected.ruleCustody);
    need(r.currentMain===INITIAL_TRANSITION.main&&r.baseline!==INITIAL_TRANSITION.baseline&&r.candidate!==INITIAL_TRANSITION.candidate&&r.candidate!==INITIAL_TRANSITION.candidateParent);
    commit(observed.candidateCommit,r.candidate,INITIAL_TRANSITION.candidateParent);
    commit(observed.baselineCommit,r.baseline,INITIAL_TRANSITION.baseline);
    commit(observed.sourceCommit,expected.source,r.baseline);
    associated(observed.baselineAssociated,expected.baselinePR,r.baseline);
    associated(observed.requestAssociated,expected.requestPR,expected.source);
    exactPR(observed.baselinePR,expected.baselinePR,BRANCH,expected.baselineHead,INITIAL_TRANSITION.baseline,true,r.baseline);
    exactPR(observed.requestPR,expected.requestPR,BRANCH,expected.requestHead,r.baseline,true,expected.source);
    exactPR(observed.candidatePR,r.candidatePR,"main",r.candidate,r.currentMain,false,null);
    need(normalizedApprovals(observed.baselinePR,observed.baselineReviews)===expected.baselineReviewPin
      &&normalizedApprovals(observed.requestPR,observed.requestReviews)===expected.requestReviewPin
      &&normalizedApprovals(observed.candidatePR,observed.candidateReviews)===expected.candidateReviewPin);
    need(observed.candidateBranch?.name===observed.candidatePR.head.ref&&observed.candidateBranch.commit?.sha===r.candidate);
    const comp=observed.candidateCompare;
    need(comp?.status==="ahead"&&comp.base_commit?.sha===r.currentMain
      &&comp.merge_base_commit?.sha===r.currentMain&&positive(comp.ahead_by)&&comp.behind_by===0);
    const req=observed.requestCompare;
    need(req?.status==="ahead"&&req.base_commit?.sha===r.baseline&&req.merge_base_commit?.sha===r.baseline
      &&req.ahead_by===1&&req.behind_by===0&&req.total_commits===1&&list(req.commits,2).length===1
      &&req.commits[0]?.sha===expected.source&&list(req.files,2).length===1
      &&req.files[0]?.filename===REQUEST&&req.files[0].status==="added"&&req.files[0].sha===expected.requestFilePin.blob);
    for(const [files,tree] of [[observed.baselineFiles,observed.baselineTree],[observed.sourceFiles,observed.sourceTree]]){
      closed(files,PINS);closed(tree,PINS);
      for(const path of PINS)sourceFile(files[path],path,expected.sourcePins[path],tree[path]);
    }
    sourceFile(observed.candidateWorkflow,CANDIDATE_WORKFLOW,expected.candidateWorkflowPin,observed.candidateWorkflowTree);
    const requestPin=verifyRequestEnvelope(sourceFile(observed.requestFile,REQUEST,expected.requestFilePin,observed.requestTree),r).requestPin;
    // Pure declaration only; actual independently authenticated acquisition,
    // complete source closure and current run phase remain mandatory.
    return Object.freeze({requestPin,sourcePin:digest("source",{requestPin,expected})});
  }catch(_){throw new Error(REFUSAL);}
}
function verifyProtection(mainRule,sourceRule,mainApplicable,sourceApplicable,sourceRuleId,mainRulePins,custody){
  closed(custody,["main","source"]);
  exactRule(mainRule,MAIN_RULE,"main",true,mainRulePins,custody.main);
  exactRule(sourceRule,sourceRuleId,BRANCH,false,mainRulePins,custody.source);
  applicable(mainApplicable,MAIN_RULE,MAIN_RULES);
  applicable(sourceApplicable,sourceRuleId,CORE_RULES);
}
// Only an independently authorized actual administrator read of the full
// native rules may supply this receipt. This pure function does not assert
// native provenance or acquire extra permissions; omission refuses.
function adminRuleCustody(mainRule,sourceRule,mainApplicable,sourceApplicable,sourceRuleId,mainRulePins){
  exactRule(mainRule,MAIN_RULE,"main",true,mainRulePins);
  exactRule(sourceRule,sourceRuleId,BRANCH,false,mainRulePins);
  applicable(mainApplicable,MAIN_RULE,MAIN_RULES);
  applicable(sourceApplicable,sourceRuleId,CORE_RULES);
  function receipt(rule){
    need(canonicalRuleTime(rule.updated_at)!==null);
    return Object.freeze({ruleId:rule.id,updatedAt:canonicalRuleTime(rule.updated_at),
      visiblePin:digest("native-rule-visible",ruleVisible(rule)),
      adminPin:digest("native-rule-admin-custody",{visible:ruleVisible(rule),bypassActors:rule.bypass_actors}),
      bypassEmptyConfirmed:true});
  }
  return Object.freeze({main:receipt(mainRule),source:receipt(sourceRule)});
}
module.exports={verifyNativeSource,sourceContractPin,verifyProtection,adminRuleCustody,canonicalRuleTime,INITIAL_TRANSITION,associatedMerge,REFUSAL,PINS,SOURCE_CHECK,MAIN_RULES,CORE_RULES,CANDIDATE_WORKFLOW};
