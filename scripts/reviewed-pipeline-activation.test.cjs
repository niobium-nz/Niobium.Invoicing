const test=require("node:test");
const assert=require("node:assert/strict");
const {readFileSync,existsSync}=require("node:fs");
const {join}=require("node:path");
const {authenticatePipeline,PIPELINE_FILES,testedRun,currentTestedRun}=require("./delivery-policy.cjs");
const {MANIFEST,REPLACEMENTS,stagingPaths,validateManifest,verifyReleasePackageProof}=require("./reviewed-pipeline-activation.cjs");
const {authorizePublisher,verifyTestRun,preflightFeaturePush}=require("./test-publisher.cjs");

const full="niobium-nz/Niobium.Invoicing", owner="niobium-nz", repo="Niobium.Invoicing";
const main="a".repeat(40), feature="b".repeat(40);
const branch="feature/reviewed-release-activation";
const absent=()=>Object.assign(new Error("missing fictional file"),{status:404});

function fixture(options={}) {
  const base=Object.fromEntries(PIPELINE_FILES.map((path,i)=>[path,(i+1).toString(16).padStart(40,"0")]));
  const selected=options.only??REPLACEMENTS.map(x=>x.path);
  const replacements=stagingPaths(PIPELINE_FILES).filter(x=>selected.includes(x.path)).map((x,i)=>({...x,sha:String(i+5).repeat(40)}));
  const manifest={schema:1,base:{...base},replacements:replacements.map(x=>({...x}))};
  const files=replacements.flatMap(x=>[{filename:x.path,status:"modified"},{filename:x.staged,status:"removed"}]);
  files.push({filename:MANIFEST,status:"removed"});
  const packageRun={id:789,run_attempt:1,path:".github/workflows/release-package-only-contract.yml",event:"push",head_sha:feature,head_branch:options.branch??branch,head_repository:{full_name:full},status:"completed",conclusion:"success"};
  const packageSteps=["Run actual package-only command on this immutable source","Upload only the synthetic package provenance report"].map(name=>({name,status:"completed",conclusion:"success"}));
  const state={manifest,base,replacements,files,reads:[],packageRun,packageSteps,packageReads:0,...options};
  const github={rest:{repos:{
    getContent:async({path,ref})=>{
      state.reads.push([path,ref]);
      if(path===MANIFEST) {
        if(ref===feature&&!state.retainedManifest||ref===main&&state.noManifest)throw absent();
        const bytes=Buffer.from(JSON.stringify(state.manifest));
        return {data:{type:"file",encoding:"base64",size:bytes.length,sha:"c".repeat(40),content:bytes.toString("base64")}};
      }
      const staged=state.replacements.find(x=>x.staged===path);
      if(staged) {
        if(ref===feature&&!state.retainedStage)throw absent();
        return {data:{type:"file",sha:state.badStaged?"d".repeat(40):staged.sha}};
      }
      const replacement=state.replacements.find(x=>x.path===path);
      const hash=ref===feature&&path===state.tamperedProof?'f'.repeat(40):ref===feature&&replacement&&!state.ordinary?replacement.sha:state.base[path];
      return {data:{type:"file",sha:hash}};
    },
    compareCommits:async()=>({data:{status:"ahead",files:state.files}}),
    getBranch:async({branch:requested})=>({data:{commit:{sha:requested==="main"?main:feature}}}),
    getCollaboratorPermissionLevel:async()=>({data:{role_name:"admin"}})
  },actions:{
    getWorkflowRun:async({run_id})=>({data:run_id===789?{...state.packageRun,...state.packageCurrent}:{id:123,run_attempt:1,status:"completed",conclusion:"success",head_sha:feature,event:"push",path:".github/workflows/azure-deploy.yml",
      head_repository:{full_name:full},head_branch:state.branch??branch}}),
    listWorkflowRuns:async()=>{state.packageReads++;return {data:{workflow_runs:state.packageRuns??[state.packageRun]}};},
    getWorkflowRunAttempt:async()=>({data:{...state.packageRun,...state.packageAttempt}}),
    listJobsForWorkflowRunAttempt:async({run_id})=>run_id===123?[
      {name:"Build and local tests",conclusion:"success"},
      {name:"Deploy test and run integration",conclusion:"success",steps:[{name:"Run deployed integration tests",status:"completed",conclusion:"success"}]},
      {name:"Verify trusted deployed integration",conclusion:"success",steps:[{name:"Run trusted deployed integration tests at "+main,status:"completed",conclusion:"success"}]}
    ]:(state.packageJobs??[{name:"Actual Azd package and immutable metadata without cloud credentials",status:"completed",conclusion:"success",steps:state.packageSteps}])
  }},paginate:async(fn,args)=>fn(args)};
  const context={repo:{owner,repo},ref:"refs/heads/"+(state.branch??branch),sha:feature,eventName:"push",actor:"fictional-maintainer",
    runId:123,payload:{after:feature,deleted:false,repository:{full_name:full,fork:false}}};
  return {github,context,triggeringActor:"fictional-maintainer",trustedSha:main,state};
}
const check=f=>authenticatePipeline(f.github,owner,repo,feature,main);

test("ordinary feature exact protected files never inspect a staging manifest",async()=>{
  const f=fixture({ordinary:true,noManifest:true,branch:"feature/ordinary"});
  assert.equal(await check(f),"active");
  assert.deepEqual(await preflightFeaturePush(f),{admitted:true,reason:"exact-current-feature"});
  assert.equal(f.state.packageReads,0);
  assert.equal(f.state.reads.some(([path])=>path===MANIFEST),false);
});
test("reviewed complete pair matches immutable main manifest and consumes exact staged source only",async()=>{
  const f=fixture();
  assert.equal(await check(f),"activation");
  assert.equal(await authorizePublisher(f),"activation");
  assert.deepEqual(await preflightFeaturePush(f),{admitted:true,reason:"exact-current-feature"});
  assert.equal(await verifyTestRun({...f,mode:"read"}),"activation");
  assert.equal(f.state.packageReads,2);
  assert.ok(f.state.reads.some(([path,ref])=>path===MANIFEST&&ref===main));
});
test("absent, malformed, stale or feature-supplied activation manifest cannot authorize pipeline changes",async()=>{
  for (const mutate of [
    x=>{x.state.noManifest=true;x.state.retainedManifest=true;},
    x=>{x.state.manifest.schema=2;},
    x=>{x.state.manifest.base={...x.state.base,[PIPELINE_FILES[0]]:"f".repeat(40)};},
    x=>{x.state.manifest.replacements=[x.state.replacements[0],x.state.replacements[0]];},
    x=>{x.state.manifest.replacements=x.state.replacements.map((r,i)=>i===0?{...r,sha:"e".repeat(40)}:r);},
    x=>{x.state.badStaged=true;},
    x=>{x.state.retainedManifest=true;},
    x=>{x.state.retainedStage=true;}
  ]) {
    const f=fixture();mutate(f);
    await assert.rejects(check(f),/Untrusted pipeline definition/);
  }
});
test("activation cannot mix runtime changes, other pipeline paths or keep its manifest around",async()=>{
  for(const mutate of [
    x=>x.state.files.push({filename:"src/runtime.cs",status:"modified"}),
    x=>x.state.files.pop(),
    x=>x.state.files[0].status="added",
    x=>x.state.files[0].filename=x.state.files[1].filename
  ]) {
    const f=fixture();mutate(f);
    await assert.rejects(check(f),/Untrusted pipeline definition/);
  }
  const f=fixture({branch:"feature/ordinary"});
  await assert.rejects(authorizePublisher(f),/dedicated candidate branch/);
});
test("trusted activation preparation uses reviewed staged helper, normal preparation uses active helper",()=>{
  const staged=join(__dirname,"../.github/reviewed-pipelines/azure-deploy.yml");
  const active=join(__dirname,"../.github/workflows/azure-deploy.yml");
  const workflow=readFileSync(existsSync(staged)?staged:active,"utf8");
  const prepare=workflow.slice(workflow.indexOf("\n  prepare:"),workflow.indexOf("\n  deploy-test:"));
  assert.match(prepare,/ref: \$\{\{ needs\.publisher\.outputs\.main \}\}/);
  assert.match(prepare,/id: verified-source\s+uses: actions\/github-script@v8/);
  assert.match(prepare,/const mode=await require\('\.\/scripts\/test-publisher\.cjs'\)\.verifyTestRun/);
  assert.match(prepare,/VERIFIED_PUBLISHER_MODE: \$\{\{ steps\.verified-source\.outputs\.mode \}\}/);
  assert.match(prepare,/active\|helper-activation\) script=scripts\/deployment_identity\.py/);
  assert.match(prepare,/activation\) script=\.github\/reviewed-pipelines\/deployment_identity\.py/);
  assert.match(prepare,/PYTHONPATH="\$PWD\/scripts" python3 "\$script" prepare-test/);
  assert.ok(prepare.indexOf("verifyTestRun")<prepare.indexOf("azure/login@"));
  assert.doesNotMatch(prepare,/ref: \$\{\{ github\.sha \}\}/);
});

const helperPath="scripts/release_custody.py";
test("future helper-only exact reviewed replacement preserves ordinary active preparation",async()=>{
  const f=fixture({only:[helperPath]});
  assert.equal(await check(f),"helper-activation");
  assert.deepEqual(await preflightFeaturePush(f),{admitted:true,reason:"exact-current-feature"});
  assert.equal(await verifyTestRun({...f,mode:"read"}),"helper-activation");
  const combined=fixture({only:[...REPLACEMENTS.map(x=>x.path),helperPath]});
  assert.equal(await check(combined),"activation");
  const partial=fixture({only:[REPLACEMENTS[0].path]});
  await assert.rejects(check(partial),/complete reviewed replacement pair/);
  const foreign=fixture({only:[helperPath]});
  foreign.state.manifest.replacements[0]={path:"src/runtime.cs",staged:".github/reviewed-pipelines/protected/src/runtime.cs",sha:"d".repeat(40)};
  await assert.rejects(check(foreign),/out-of-registry/);
  const stagedCollision=fixture({only:[helperPath]});
  stagedCollision.state.manifest.replacements[0]={...stagedCollision.state.manifest.replacements[0],staged:REPLACEMENTS[0].staged};
  await assert.rejects(check(stagedCollision),/out-of-registry/);
});
test("only an authenticated exact successful package proof admits release activation",async()=>{
  for(const options of [
    {packageRuns:[]},
    {packageAttempt:{run_attempt:2}},
    {packageCurrent:{run_attempt:2}},
    {packageJobs:[]},
    {packageSteps:[{name:"Run actual package-only command on this immutable source",status:"completed",conclusion:"success"}]}
  ]) {
    const f=fixture(options);
    await assert.rejects(verifyReleasePackageProof({...f,wait:false}),/Untrusted pipeline definition/);
    await assert.rejects(verifyTestRun({...f,mode:"read"}),/Untrusted pipeline definition/);
  }
  for(const mutate of [
    r=>r.head_sha="f".repeat(40),
    r=>r.head_branch="feature/other",
    r=>r.path=".github/workflows/other.yml",
    r=>r.head_repository={full_name:"other/repo"},
    r=>r.event="workflow_dispatch",
    r=>r.conclusion="failure"
  ]) {
    const f=fixture();mutate(f.state.packageRun);
    await assert.rejects(verifyReleasePackageProof({...f,wait:false}),/Untrusted pipeline definition/);
  }
  const f=fixture();f.state.packageRuns=[f.state.packageRun,{...f.state.packageRun,id:900}];
  await assert.rejects(verifyReleasePackageProof({...f,wait:false}),/Ambiguous/);
  const failed=fixture();failed.state.packageRun.conclusion="failure";
  let slept=0;await assert.rejects(preflightFeaturePush({...failed,pause:async()=>{slept++;}}),/proof failed/);
  assert.equal(slept,0,"real failed package proof is not blindly retried");
});
test("package proof pending is bounded and independently revalidated before Azure",async()=>{
  const f=fixture();f.state.packageRun.status="in_progress";f.state.packageRun.conclusion=null;
  let sleeps=0;
  const pause=async()=>{sleeps++;f.state.packageRun.status="completed";f.state.packageRun.conclusion="success";};
  assert.deepEqual(await preflightFeaturePush({...f,pause}),{admitted:true,reason:"exact-current-feature"});
  assert.equal(sleeps,1);
  const stale=fixture({packageCurrent:{status:"in_progress",run_attempt:2}});
  await assert.rejects(verifyReleasePackageProof({...stale,wait:false}),/superseded/);
});

test("subsequent dedicated preparation branch requires exact package proof even while active publisher remains unchanged",async()=>{
  const f=fixture({ordinary:true,noManifest:true});
  assert.equal(await check(f),"active");
  assert.deepEqual(await preflightFeaturePush(f),{admitted:true,reason:"exact-current-feature"});
  assert.equal(f.state.packageReads,1);
  f.state.packageRun.conclusion="failure";
  await assert.rejects(preflightFeaturePush(f),/Exact package-only proof failed/);
});
test("changed unreviewed package verifier or workflow refuses ordinary preparation despite successful named package jobs",async()=>{
  for(const tamperedProof of [".github/workflows/release-package-only-contract.yml","scripts/verify-release-package-only.py"]){
    const f=fixture({ordinary:true,noManifest:true,tamperedProof});
    assert.equal(f.state.packageRun.conclusion,"success");
    await assert.rejects(preflightFeaturePush(f),/Untrusted pipeline definition/);
    await assert.rejects(currentTestedRun(f.github,owner,repo,feature,main,123),/Untrusted pipeline definition/);
    assert.equal(f.state.packageReads,0,"do not trust matching successful job labels before immutable source proof");
  }
});
test("current certification and native merge gate recheck latest package proof, historic evidence stays readable",async()=>{
  const f=fixture();
  assert.equal((await currentTestedRun(f.github,owner,repo,feature,main,123)).id,123);
  f.state.packageRun.conclusion="failure";
  assert.equal((await testedRun(f.github,owner,repo,feature,main,123)).id,123);
  await assert.rejects(currentTestedRun(f.github,owner,repo,feature,main,123),/Exact package-only proof failed/);
});

test("exact staged package workflow names its required artifact and cannot use credentials",()=>{
  const source=readFileSync(join(__dirname,"../.github/workflows/release-package-only-contract.yml"),"utf8");
  assert.match(source,/name: Run actual package-only command on this immutable source/);
  assert.match(source,/name: Upload only the synthetic package provenance report/);
  assert.match(source,/permissions:\s+contents: read/);
  assert.doesNotMatch(source,/id-token:|azure\/login|environment:/);
});

function verifyPreparationManifest(root,required) {
  const file=join(root,MANIFEST);
  const known=stagingPaths(PIPELINE_FILES);
  const present=known.filter(item=>existsSync(join(root,item.staged)));
  if(!existsSync(file)) {
    if(!present.length)return;
    const pairCount=present.filter(x=>REPLACEMENTS.some(r=>r.path===x.path)).length;
    assert.ok(pairCount===0||pairCount===REPLACEMENTS.length,"never stage half of the reviewed publisher pair");
    assert.equal(required,false,"the actual staged publisher needs its reviewed exact activation manifest");
    return;
  }
  const {execFileSync}=require("node:child_process");
  const git=(...args)=>execFileSync("git",args,{cwd:root,encoding:"utf8"}).trim();
  const hash=path=>git("rev-parse","HEAD:"+path);
  const manifest=JSON.parse(readFileSync(file,"utf8"));
  assert.deepEqual(manifest,JSON.parse(git("show","HEAD:"+MANIFEST)),"manifest must be the committed exact source");
  const {selected}=validateManifest(manifest,PIPELINE_FILES);
  assert.deepEqual(manifest.base,Object.fromEntries(PIPELINE_FILES.map(path=>[path,hash(path)])));
  assert.deepEqual([...selected.values()].map(x=>x.staged).sort(),present.map(x=>x.staged).sort());
  for(const replacement of selected.values()) assert.equal(replacement.sha,hash(replacement.staged));
  const expected=[MANIFEST,...[...selected.values()].map(x=>x.staged)].sort();
  assert.deepEqual(git("ls-tree","-r","--name-only","HEAD",".github/reviewed-pipelines").split("\n").sort(),expected,
    "the reviewed stage cannot hide unrelated inert source");
}
test("actual preparation checkout must pin complete protected Git blob identities",()=>{
  verifyPreparationManifest(join(__dirname,".."),process.env.GITHUB_ACTIONS==="true");
});
test("real isolated Git tree manifest detects missing, partial or stale preparation",()=>{
  const fs=require("node:fs"),os=require("node:os"),path=require("node:path");
  const {execFileSync}=require("node:child_process");
  for(const selected of [REPLACEMENTS,stagingPaths(PIPELINE_FILES).filter(x=>x.path===helperPath)]) {
    const root=fs.mkdtempSync(join(os.tmpdir(),"inv-activation-tree-"));
    try {
      const git=(...args)=>execFileSync("git",args,{cwd:root,encoding:"utf8",stdio:["ignore","pipe","pipe"]}).trim();
      const write=(name,value)=>{const target=join(root,name);fs.mkdirSync(path.dirname(target),{recursive:true});fs.writeFileSync(target,value);};
      git("init","-q");git("config","user.email","synthetic@example.invalid");git("config","user.name","Synthetic local test");
      for(const name of PIPELINE_FILES)write(name,"fixture:"+name);
      write(selected[0].staged,"fictional staged first");
      if(selected.length===2) {
        assert.throws(()=>verifyPreparationManifest(root,true),/never stage half/);
        write(selected[1].staged,"fictional staged second");
      }
      assert.throws(()=>verifyPreparationManifest(root,true),/needs its reviewed exact activation manifest/);
      git("add",".");git("commit","-qm","synthetic protected files");
      const sha=name=>git("rev-parse","HEAD:"+name);
      const manifest={schema:1,base:Object.fromEntries(PIPELINE_FILES.map(name=>[name,sha(name)])),
        replacements:selected.map(item=>({...item,sha:sha(item.staged)}))};
      write(MANIFEST,JSON.stringify(manifest));git("add",".");git("commit","-qm","synthetic pinned preparation");
      verifyPreparationManifest(root,true);
      write(PIPELINE_FILES[0],"changed protected predecessor");git("add",".");git("commit","-qm","synthetic drift");
      assert.throws(()=>verifyPreparationManifest(root,true));
    }finally{fs.rmSync(root,{recursive:true,force:true});}
  }
});
