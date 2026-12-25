const test=require("node:test");
const assert=require("node:assert/strict");
const {selectIncident}=require("./incident-diagnostic-source.cjs");
const full="niobium-nz/Niobium.Invoicing",main="a".repeat(40),head="b".repeat(40);
function fixture(opts={}){
 const run={id:123,run_attempt:2,path:".github/workflows/azure-deploy.yml",head_sha:head,head_repository:{full_name:full},
   event:"push",conclusion:"failure",...opts.run};
 const github={rest:{repos:{getBranch:async()=>({data:{commit:{sha:opts.main??main}}})},
 actions:{getWorkflowRun:async()=>({data:{...run,...opts.current}}),
 listJobsForWorkflowRunAttempt:async()=>opts.jobs??[{name:"Deploy test and run integration",conclusion:"failure"}]}},
 paginate:async(fn,args)=>fn(args)};
 return {github,context:{repo:{owner:"niobium-nz",repo:"Niobium.Invoicing"},sha:main,ref:opts.ref??"refs/heads/main",
   eventName:opts.eventName??"workflow_run",payload:{workflow_run:run,inputs:{environment:opts.tier??"test",minutes:opts.minutes??"30"}}}};
}
test("manual accepts only reviewed main tier and bounded aggregate window",async()=>{
 assert.deepEqual(await selectIncident(fixture({eventName:"workflow_dispatch",tier:"prod",minutes:"60"})),{tier:"prod",minutes:"60",trigger:"manual"});
 for(const opts of [{tier:"other"},{minutes:"999"},{ref:"refs/heads/other"},{main:head}])
   await assert.rejects(selectIncident(fixture({eventName:"workflow_dispatch",...opts})));
});
test("only exact failed deployed job produces automatic diagnostic",async()=>{
 assert.deepEqual(await selectIncident(fixture()),{tier:"test",minutes:"30",trigger:"deployment-failure"});
 assert.deepEqual(await selectIncident(fixture({run:{event:"pull_request"},
   jobs:[{name:"Deploy production and run read-only integration",conclusion:"timed_out"}]})),{tier:"prod",minutes:"30",trigger:"deployment-failure"});
 for(const opts of [{jobs:[{name:"Build and local tests",conclusion:"failure"}]},
   {run:{head_repository:{full_name:"other/repo"}}},{current:{run_attempt:3}},
   {run:{conclusion:"cancelled"}},{run:{path:"other.yml"}}])
   assert.equal(await selectIncident(fixture(opts)),null);
});
