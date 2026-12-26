const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");

const script = fs.readFileSync(path.join(__dirname, "../src/Niobium.Invoicing.Server/OperationsPage/page.js"), "utf8");
const html = fs.readFileSync(path.join(__dirname, "../src/Niobium.Invoicing.Server/EntitlementsPage/index.html"), "utf8");
const subject = "3f32a588-8ae8-4a27-91b3-7fd423559ad7";
const app = "ea91dcbc-29a7-4339-86ca-7916ad4941b1";
const operation = "922dcf2b-fbce-4d77-b52a-271b60fb82a7";

class Element {
  constructor() { this.value=""; this.hidden=false; this.disabled=false; this.textContent=""; this.listeners={}; this.children=[]; }
  addEventListener(event, listener) { this.listeners[event]=listener; }
  async invoke(event) { if (this.listeners[event]) await this.listeners[event]({preventDefault(){}}); }
  append(...elements) { this.children.push(...elements); }
  replaceChildren() { this.children=[]; }
  focus() {}
}
const response = (status, data) => ({status,ok:status>=200&&status<300,json:async()=>data});

test("operator form freezes unknown operation, checks exact receipt and never blindly resends membership change",async()=>{
  const elements=Object.fromEntries(Array.from(html.matchAll(/\bid="([^"]+)"/g), match=>[match[1],new Element()]));
  const queue=[], requests=[];
  const document={
    getElementById:id=>elements[id]||null,
    querySelectorAll:()=>Object.values(elements),
    createElement:()=>new Element()
  };
  const window={ addEventListener(){} };
  queue.push(response(200,{application:app,isTest:true}));
  vm.runInNewContext(script,{document,window,crypto:{randomUUID:()=>operation},fetch:async(url,options)=>{
    requests.push({url,method:options.method,headers:options.headers,body:options.body?JSON.parse(options.body):undefined});
    assert.equal(options.cache,"no-store");assert.equal(options.credentials,"omit");
    assert.ok(queue.length,"Unexpected browser request");
    const next=queue.shift(); if(next instanceof Error)throw next; return next;
  }});
  await new Promise(resolve=>setImmediate(resolve));
  elements.email.value="synthetic@example.invalid";
  queue.push(response(202,{challengeId:app}));
  await elements.challenge.invoke("submit");
  assert.equal(requests.at(-1).url,"/operations/challenge");
  elements.code.value="12345678";
  queue.push(response(200,{accessToken:"synthetic-in-memory"}));
  await elements.verification.invoke("submit");
  assert.equal(requests.at(-1).url,"/operations/entitlements/session");
  elements.reference.value=subject;
  queue.push(response(200,{outcome:"Read",assigned:false,version:null}));
  await elements.inspect.invoke("submit");
  assert.equal(elements.grant.disabled,false);
  assert.equal(elements.revoke.disabled,true);

  queue.push(new Error("synthetic lost transport response"));
  await elements.grant.invoke("click");
  assert.equal(requests.at(-1).url,"/operations/entitlements/change");
  assert.deepEqual(requests.at(-1).body,{subject,operationId:operation,action:"grant",expectedVersion:null});
  assert.equal(elements.grant.disabled,true);
  assert.equal(elements.revoke.disabled,true);
  assert.equal(elements.reference.readOnly,true);
  assert.equal(elements.operation.value,operation);
  assert.match(elements.pending.textContent,new RegExp(operation));
  const before=requests.length;
  // Even a programmatic event cannot cause a second membership request.
  await elements.grant.invoke("click");
  assert.equal(requests.length,before);

  queue.push(response(200,{outcome:"Applied",operationId:app,version:"opaque"}));
  await elements.reconcile.invoke("submit");
  assert.equal(requests.at(-1).url,"/operations/entitlements/reconcile");
  assert.deepEqual(requests.at(-1).body,{subject,operationId:operation});
  assert.equal(elements.reference.readOnly,true);
  queue.push(response(200,{outcome:"Applied",operationId:operation,version:"opaque"}));
  await elements.reconcile.invoke("submit");
  assert.equal(elements.reference.readOnly,false);
  assert.equal(elements.grant.disabled,true,"Must read current state after a receipt");
  queue.push(response(200,{outcome:"Read",assigned:true,version:"opaque-current"}));
  await elements.inspect.invoke("submit");
  assert.equal(elements.grant.disabled,true);
  assert.equal(elements.revoke.disabled,false);
  assert.equal(requests.filter(r=>r.url.endsWith("/change")).length,1);
  for(const r of requests.filter(r=>r.url.match(/\/entitlements\/(read|change|reconcile)$/)))
    assert.equal(r.headers.Authorization,"Bearer synthetic-in-memory");
  assert.equal(queue.length,0);
});
