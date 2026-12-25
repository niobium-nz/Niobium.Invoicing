// Read-only incident diagnostic target selection. Never execute triggering
// feature code or consume its artifacts. All returned labels are fixed.
const full="niobium-nz/Niobium.Invoicing";
const expectedPath=".github/workflows/azure-deploy.yml";
const failed=["failure","timed_out"];
const testJobs=["Publish the approved TEST revision","Deploy test and run integration","Verify trusted deployed integration"];
const prodJobs=["Deploy production and run read-only integration"];
const manualTest="Redeploy reviewed TEST and verify before optional OAuth invalidation";
const manualProd="Redeploy reviewed PROD and verify before optional OAuth invalidation";

async function selectIncident({github,context}) {
  const repo=context.repo;
  if(repo.owner+"/"+repo.repo!==full || context.ref!=="refs/heads/main" || !/^[a-f0-9]{40}$/.test(context.sha))
    throw new Error("Use reviewed main for the read-only diagnostic.");
  const {data:main}=await github.rest.repos.getBranch({...repo,branch:"main"});
  if(main.commit.sha!==context.sha) throw new Error("Reviewed main changed while queued.");
  if(context.eventName==="workflow_dispatch"){
    const {environment,minutes}=context.payload.inputs??{};
    if(!["test","prod"].includes(environment)||!["30","60"].includes(String(minutes)))
      throw new Error("Select an existing tier and bounded window.");
    return {tier:environment,minutes:String(minutes),trigger:"manual"};
  }
  if(context.eventName!=="workflow_run")throw new Error("Unexpected diagnostic event.");
  const run=context.payload.workflow_run;
  if(!run || run.path!==expectedPath || run.head_repository?.full_name!==full || !failed.includes(run.conclusion) ||
     !Number.isSafeInteger(run.id) || !Number.isSafeInteger(run.run_attempt))return null;
  const {data:current}=await github.rest.actions.getWorkflowRun({...repo,run_id:run.id});
  if(current.id!==run.id || current.run_attempt!==run.run_attempt || current.head_sha!==run.head_sha ||
     current.path!==expectedPath || current.event!==run.event || !failed.includes(current.conclusion) ||
     current.head_repository?.full_name!==full)return null;
  const jobs=await github.paginate(github.rest.actions.listJobsForWorkflowRunAttempt,{
    ...repo,run_id:run.id,attempt_number:run.run_attempt,per_page:100});
  const relevant=names=>jobs.some(job=>names.includes(job.name)&&failed.includes(job.conclusion));
  let tier;
  if(run.event==="push" && relevant(testJobs))tier="test";
  else if(run.event==="pull_request" && relevant(prodJobs))tier="prod";
  else if(run.event==="workflow_dispatch" && relevant([manualTest])&&!relevant([manualProd]))tier="test";
  else if(run.event==="workflow_dispatch" && relevant([manualProd])&&!relevant([manualTest]))tier="prod";
  else return null; // build-only or superseded failure is not a runtime signal
  return {tier,minutes:"30",trigger:"deployment-failure"};
}
module.exports={selectIncident};
