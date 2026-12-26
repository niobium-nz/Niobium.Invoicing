// Manual redeployment from reviewed current main only. This is separate from
// feature-branch test publication; it does not weaken candidate authentication.
const SHA=/^[0-9a-f]{40}$/;
const RUN=/^[1-9][0-9]{0,15}$/;
const {approvedHead}=require("./delivery-policy.cjs");
const full="niobium-nz/Niobium.Invoicing";
const prefix="https://github.com/"+full+"/actions/runs/";
const jobNames=["Build and local tests","Verify deployment source on reviewed main",
  "Publish the approved TEST revision","Deploy test and run integration","Verify trusted deployed integration"];

async function verifyManualRelease({github,context,workflowRef}) {
  const repo=context.repo;
  if(repo.owner+"/"+repo.repo!==full || context.eventName!=="workflow_dispatch" ||
     context.ref!=="refs/heads/main" || workflowRef!==full+"/.github/workflows/azure-deploy.yml@refs/heads/main" ||
     !SHA.test(context.sha))
    throw new Error("Manual deployment must use the reviewed current main workflow.");
  const tier=context.payload.inputs?.environment;
  const raw=context.payload.inputs?.revoke_incompatible_sessions ?? "false";
  if(!["test","prod"].includes(tier) || !["true","false",true,false].includes(raw))
    throw new Error("Select an existing deployment environment and explicit optional session policy.");
  const revoke=raw==="true" || raw===true;
  // This selector is reserved until supported same-tier external client
  // acceptance can be verified by the workflow for the exact new policy.
  // A server discovery response or an operator assertion is not that proof.
  if(revoke)throw new Error("Reconnect readiness unverified; incompatible-session invalidation is unavailable. Select ordinary deployment. No families were modified.");
  const {data:main}=await github.rest.repos.getBranch({...repo,branch:"main"});
  if(main.commit.sha!==context.sha)
    throw new Error("Main changed; rerun the reviewed current revision.");
  const {data:merge}=await github.rest.repos.getCommit({...repo,ref:context.sha});
  if(merge.parents?.length!==1 || !SHA.test(merge.parents[0].sha))
    throw new Error("The current main squash merge and predecessor must be known.");
  const predecessor=merge.parents[0].sha;
  const associated=await github.paginate(github.rest.repos.listPullRequestsAssociatedWithCommit,
     {...repo,commit_sha:context.sha,per_page:100});
  const merged=[];
  for(const p of associated.filter(p=>p.merge_commit_sha===context.sha)) {
    const {data:pr}=await github.rest.pulls.get({...repo,pull_number:p.number});
    if(pr.merged && pr.merge_commit_sha===context.sha && pr.base.ref==="main" &&
       pr.base.repo?.full_name===full && pr.head.repo?.full_name===full && SHA.test(pr.head.sha)) merged.push(pr);
  }
  if(merged.length!==1)
    throw new Error("Current main must identify one reviewed merged pull request.");
  const pr=merged[0], head=pr.head.sha;
  const reviews=await github.paginate(github.rest.pulls.listReviews,{...repo,pull_number:pr.number,per_page:100});
  if(!approvedHead(reviews,head,pr.user))
    throw new Error("Current main needs the exact head's recorded independent 5he11 approval.");
  // Verify the candidate's protected status and real workflow/job receipt.
  // Do not re-run a newer policy against a historic, already-reviewed staged
  // publisher activation: that could reject its explicitly reviewed predecessor.
  // The current main merge, exact feature tree and protected controller status
  // are the authority for this *redeployment*, not a new feature admission.
  const {data:candidate}=await github.rest.repos.getCommit({...repo,ref:head});
  if(merge.commit.tree.sha!==candidate.commit.tree.sha)
    throw new Error("Merged deployment source differs from the tested candidate tree.");
  const {data:status}=await github.rest.repos.getCombinedStatusForRef({...repo,ref:head});
  const check=status.statuses.find(s=>s.context==="Test deployment verified" && s.state==="success");
  const id=check?.target_url?.startsWith(prefix)?check.target_url.slice(prefix.length):"";
  if(!RUN.test(id) || !Number.isSafeInteger(Number(id)))
    throw new Error("The merged head needs the exact protected TEST receipt.");
  const {data:run}=await github.rest.actions.getWorkflowRun({...repo,run_id:Number(id)});
  if(run.id!==Number(id) || run.head_sha!==head || run.head_repository?.full_name!==full ||
     run.path!==".github/workflows/azure-deploy.yml" || run.event!=="push" ||
     run.conclusion!=="success" || !Number.isSafeInteger(run.run_attempt))
    throw new Error("The merged head's exact deployment attempt is unverified.");
  const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,
     {...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
  if(jobNames.some(name=>jobs.filter(j=>j.name===name && j.conclusion==="success").length!==1))
    throw new Error("The merged head lacks the complete successful candidate and trusted TEST workflow.");
  for(const [name,step] of [["Deploy test and run integration","Run deployed integration tests"],
                            ["Verify trusted deployed integration","Run trusted deployed integration tests at "+predecessor]]) {
    if(!jobs.find(j=>j.name===name).steps?.some(s=>s.name===step && s.status==="completed" && s.conclusion==="success"))
      throw new Error("The exact independent TEST harness receipt is missing.");
  }
  return {tier,revoke,commit:context.sha,baseline:predecessor,testedHead:head,run:run.id,attempt:run.run_attempt};
}
module.exports={verifyManualRelease};
