// One exact reviewed-main activation; no branch-rule bypass. Only data
// from the immutable trusted main can authorize a complete pinned transition,
// and no candidate policy code is executed by this check.
const MANIFEST=".github/reviewed-pipelines/activation.json";
const REPLACEMENTS=Object.freeze([
  Object.freeze({path:".github/workflows/azure-deploy.yml",staged:".github/reviewed-pipelines/azure-deploy.yml"}),
  Object.freeze({path:"scripts/deployment_identity.py",staged:".github/reviewed-pipelines/deployment_identity.py"}),
]);
const blob=/^[a-f0-9]{40}$/;
const keys=(value,expected)=>value && typeof value==="object" && !Array.isArray(value) &&
  Object.keys(value).length===expected.length && expected.every(key=>Object.hasOwn(value,key));
const fail=reason=>new Error("Untrusted pipeline definition: "+reason);

// The original reviewed pair keeps its historical staged paths. A future
// known protected helper uses a deterministic full source-relative path;
// candidate data never defines the protected registry or staged mapping.
function stagingPaths(paths) {
  if(!Array.isArray(paths)||!paths.length||new Set(paths).size!==paths.length||
     paths.some(path=>typeof path!=="string"||!path.split("/").every(part=>/^[A-Za-z0-9_.-]+$/.test(part)&&part!=="."&&part!=="..")))
    throw fail("Invalid immutable protected path registry.");
  if(!REPLACEMENTS.every(item=>paths.includes(item.path)))throw fail("Incomplete immutable publisher path registry.");
  return paths.map(path=>REPLACEMENTS.find(item=>item.path===path)??{path,staged:".github/reviewed-pipelines/protected/"+path});
}

function validateManifest(manifest,paths) {
  if(!keys(manifest,["schema","base","replacements"])||manifest.schema!==1||
     !keys(manifest.base,paths)||!paths.every(path=>blob.test(manifest.base[path]))||
     !Array.isArray(manifest.replacements)||!manifest.replacements.length||
     manifest.replacements.length>paths.length)
    throw fail("Invalid pinned activation manifest schema or complete predecessor.");
  const known=stagingPaths(paths);
  const selected=new Map();
  for(const entry of manifest.replacements) {
    if(!keys(entry,["path","staged","sha"])||!blob.test(entry.sha)||
       !known.some(item=>item.path===entry.path&&item.staged===entry.staged)||selected.has(entry.path))
      throw fail("Invalid, duplicate or out-of-registry staged replacement.");
    selected.set(entry.path,entry);
  }
  const count=REPLACEMENTS.filter(item=>selected.has(item.path)).length;
  if(count!==0&&count!==REPLACEMENTS.length)
    throw fail("The workflow/Python publisher must be activated as a complete pair.");
  return {selected,mode:count===REPLACEMENTS.length?"activation":"helper-activation"};
}

async function activatedPipeline({github,owner,repo,featureSha,trustedSha,paths,observed,changed}) {
  if(!changed.length||!changed.every(path=>paths.includes(path)))
    throw fail(changed.join(", ")+". No exact reviewed protected replacement.");
  // Preserve the historical diagnostic for a partial pair before looking
  // up staged files. Helper-only replacement still requires a real manifest.
  if(REPLACEMENTS.some(item=>changed.includes(item.path))&&!REPLACEMENTS.every(item=>changed.includes(item.path)))
    throw fail(changed.join(", ")+". No exact complete reviewed replacement pair.");
  let manifest;
  try {
    const {data}=await github.rest.repos.getContent({owner,repo,path:MANIFEST,ref:trustedSha});
    if(data.type!=="file"||data.encoding!=="base64"||!Number.isSafeInteger(data.size)||
       data.size<1||data.size>16384||!blob.test(data.sha))
      throw fail(changed.join(", ")+". Invalid pinned activation manifest.");
    const decoded=Buffer.from(data.content??"","base64");
    if(decoded.length!==data.size)throw fail(changed.join(", ")+". Invalid pinned activation manifest size.");
    manifest=JSON.parse(decoded.toString("utf8"));
  }catch(error) {
    if(error.status===404)throw fail(changed.join(", ")+". No reviewed activation manifest exists on the immutable main revision.");
    if(error instanceof SyntaxError)throw fail(changed.join(", ")+". Invalid pinned activation manifest JSON.");
    throw error;
  }
  const {selected,mode}=validateManifest(manifest,paths);
  if(!paths.every(path=>observed.get(path)?.trusted===manifest.base[path]))
    throw fail("Reviewed activation predecessor differs from the complete pinned pipeline.");
  if(changed.length!==selected.size||!changed.every(path=>selected.has(path)))
    throw fail("Candidate differs from the exact reviewed protected replacement set.");
  for(const {path,staged,sha} of selected.values()) {
    if(observed.get(path)?.feature!==sha)
      throw fail("Candidate does not match exact staged publisher bytes.");
    const {data}=await github.rest.repos.getContent({owner,repo,path:staged,ref:trustedSha});
    if(data.type!=="file"||data.sha!==sha)
      throw fail("Pinned staged main file differs from reviewed activation.");
  }
  // Only the selected modified protected paths and consumed staging records
  // may change. No unrelated runtime, unreviewed helper or controller edit.
  const expected=new Map([...selected.values()].flatMap(({path,staged})=>[[path,"modified"],[staged,"removed"]]));
  expected.set(MANIFEST,"removed");
  const {data:comparison}=await github.rest.repos.compareCommits({owner,repo,base:trustedSha,head:featureSha});
  if(comparison.status!=="ahead"||!Array.isArray(comparison.files)||
     comparison.files.length!==expected.size||
     new Set(comparison.files.map(file=>file.filename)).size!==expected.size||
     !comparison.files.every(file=>expected.get(file.filename)===file.status))
    throw fail("Activation must contain only the exact reviewed replacements and consume their staging records.");
  for(const path of [MANIFEST,...[...selected.values()].map(item=>item.staged)]) {
    try {
      await github.rest.repos.getContent({owner,repo,path,ref:featureSha});
    }catch(error) {
      if(error.status===404)continue;
      throw error;
    }
    throw fail("The activation did not consume its reviewed staging record.");
  }
  return mode;
}

// An actual independent hosted package proof is required for a release
// controller activation before any Azure-bearing deployment job is admitted.
const PACKAGE_WORKFLOW="release-package-only-contract.yml";
const packagePath=".github/workflows/"+PACKAGE_WORKFLOW;
const packageJob="Actual Azd package and immutable metadata without cloud credentials";
const packageSteps=["Run actual package-only command on this immutable source","Upload only the synthetic package provenance report"];
const validId=id=>Number.isSafeInteger(id)&&id>0;
const {setTimeout:sleep}=require("node:timers/promises");

async function verifyReleasePackageProof({github,context,pause=sleep,wait=true}) {
  const {owner,repo}=context.repo, full=owner+"/"+repo;
  const branch=context.ref?.slice("refs/heads/".length);
  function exact(run) {
    return run?.path===packagePath&&run.event==="push"&&run.head_sha===context.sha&&
      run.head_branch===branch&&run.head_repository?.full_name===full&&validId(run.id)&&validId(run.run_attempt);
  }
  const delays=wait?[0,...Array(32).fill(60_000)]:[0];
  for(const delay of delays) {
    if(delay)await pause(delay);
    const {data}=await github.rest.actions.listWorkflowRuns({owner,repo,workflow_id:PACKAGE_WORKFLOW,
      event:"push",head_sha:context.sha,per_page:100});
    if(!Array.isArray(data.workflow_runs))throw fail("Package-only workflow lookup unavailable.");
    const matches=data.workflow_runs.filter(exact);
    if(!matches.length)continue;
    if(matches.length!==1)throw fail("Ambiguous exact package-only proof.");
    const selected=matches[0];
    if(selected.status!=="completed") {
      if(!["queued","in_progress","pending","requested","waiting"].includes(selected.status))throw fail("Unknown exact package-only workflow state.");
      continue;
    }
    if(selected.conclusion!=="success")throw fail("Exact package-only proof failed.");
    const {data:observed}=await github.rest.actions.getWorkflowRunAttempt({owner,repo,run_id:selected.id,attempt_number:selected.run_attempt});
    if(!exact(observed)||observed.id!==selected.id||observed.run_attempt!==selected.run_attempt||
       observed.status!=="completed"||observed.conclusion!=="success")
      throw fail("Exact package-only attempt could not be authenticated.");
    const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
      {owner,repo,run_id:selected.id,attempt_number:selected.run_attempt,per_page:100});
    const matching=jobs.filter(job=>job.name===packageJob);
    if(matching.length!==1||matching[0].status!=="completed"||matching[0].conclusion!=="success"||!packageSteps.every(name=>{
      const steps=(matching[0].steps??[]).filter(step=>step.name===name);
      return steps.length===1&&steps[0].status==="completed"&&steps[0].conclusion==="success";
    }))
      throw fail("Exact package-only proof is missing successful package and provenance steps.");
    const {data:current}=await github.rest.actions.getWorkflowRun({owner,repo,run_id:selected.id});
    if(!exact(current)||current.id!==selected.id||current.run_attempt!==selected.run_attempt||
       current.status!=="completed"||current.conclusion!=="success")
      throw fail("Package-only attempt was superseded.");
    console.log("Verified exact credential-free package proof run "+selected.id+" attempt "+selected.run_attempt+".");
    return selected.id;
  }
  throw fail("Exact credential-free package proof did not complete in the bounded admission window.");
}

module.exports={activatedPipeline, stagingPaths, validateManifest, verifyReleasePackageProof, MANIFEST, REPLACEMENTS};
