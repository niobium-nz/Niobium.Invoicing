// A single exact reviewed release-publisher activation, with no rule bypass.
// Only data from the immutable trusted main revision can authorize the
// complete two-file replacement; no feature file is executed by this check.
const MANIFEST=".github/reviewed-pipelines/activation.json";
const REPLACEMENTS=Object.freeze([
  Object.freeze({path:".github/workflows/azure-deploy.yml",staged:".github/reviewed-pipelines/azure-deploy.yml"}),
  Object.freeze({path:"scripts/deployment_identity.py",staged:".github/reviewed-pipelines/deployment_identity.py"}),
]);
const blob=/^[a-f0-9]{40}$/;
const keys=(value,expected)=>value && typeof value==="object" && !Array.isArray(value) &&
  Object.keys(value).length===expected.length && expected.every(key=>Object.hasOwn(value,key));
const fail=reason=>new Error("Untrusted pipeline definition: "+reason);

async function activatedPipeline({github,owner,repo,featureSha,trustedSha,paths,observed,changed}) {
  if(changed.length!==REPLACEMENTS.length||!REPLACEMENTS.every(x=>changed.includes(x.path)))
    throw fail(changed.join(", ")+". No exact complete reviewed replacement pair.");
  let manifest;
  try {
    const {data}=await github.rest.repos.getContent({owner,repo,path:MANIFEST,ref:trustedSha});
    if(data.type!=="file"||data.encoding!=="base64"||!Number.isSafeInteger(data.size)||
       data.size<1||data.size>8192||!blob.test(data.sha))
      throw fail("Invalid pinned activation manifest.");
    const decoded=Buffer.from(data.content??"","base64");
    if(decoded.length!==data.size)throw fail("Invalid pinned activation manifest size.");
    manifest=JSON.parse(decoded.toString("utf8"));
  }catch(error) {
    if(error.status===404)throw fail("No reviewed activation manifest exists on the immutable main revision.");
    if(error instanceof SyntaxError)throw fail("Invalid pinned activation manifest JSON.");
    throw error;
  }
  if(!keys(manifest,["schema","base","replacements"])||manifest.schema!==1||
     !keys(manifest.base,paths)||!Array.isArray(manifest.replacements)||
     manifest.replacements.length!==REPLACEMENTS.length)
    throw fail("Invalid pinned activation manifest schema.");
  if(!paths.every(path=>blob.test(manifest.base[path])&&observed.get(path)?.trusted===manifest.base[path]))
    throw fail("Reviewed activation predecessor differs from the complete pinned pipeline.");
  for(const {path,staged} of REPLACEMENTS) {
    const matches=manifest.replacements.filter(entry=>keys(entry,["path","staged","sha"])&&entry.path===path&&entry.staged===staged);
    if(matches.length!==1||!blob.test(matches[0].sha)||observed.get(path)?.feature!==matches[0].sha)
      throw fail("Candidate does not match exact staged publisher bytes.");
    const {data}=await github.rest.repos.getContent({owner,repo,path:staged,ref:trustedSha});
    if(data.type!=="file"||data.sha!==matches[0].sha)
      throw fail("Pinned staged main file differs from reviewed activation.");
  }
  // The feature candidate may change *only* the active pair and remove the
  // reviewed copies/manifest. Thus no runtime changes or controller rewrite
  // can hitch a ride on this one-time activation.
  const expected=new Map(REPLACEMENTS.flatMap(({path,staged})=>[[path,"modified"],[staged,"removed"]]));
  expected.set(MANIFEST,"removed");
  const {data:comparison}=await github.rest.repos.compareCommits({owner,repo,base:trustedSha,head:featureSha});
  if(comparison.status!=="ahead"||!Array.isArray(comparison.files)||
     comparison.files.length!==expected.size||
     new Set(comparison.files.map(file=>file.filename)).size!==expected.size||
     !comparison.files.every(file=>expected.get(file.filename)===file.status))
    throw fail("Activation must contain only the exact pair and consume its reviewed staging records.");
  // GitHub compare's exact path result and explicit absence are independently
  // checked: a stale manifest must not authorize another activation afterward.
  for(const path of [MANIFEST,...REPLACEMENTS.map(item=>item.staged)]) {
    try {
      await github.rest.repos.getContent({owner,repo,path,ref:featureSha});
    }catch(error) {
      if(error.status===404)continue;
      throw error;
    }
    throw fail("The activation did not consume its reviewed staging record.");
  }
  return "activation";
}

module.exports={activatedPipeline, MANIFEST, REPLACEMENTS};
