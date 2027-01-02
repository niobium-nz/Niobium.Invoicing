const test = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { runInNewContext } = require("node:vm");

const page = readFileSync(join(__dirname, "../src/Niobium.Invoicing.Server/OperationsPage/page.js"), "utf8");
const operator = "No email is sent in TEST. Contact your verification operator for assistance.";
const mailbox = "Check your email for a six-digit code. It expires in ten minutes.";
const neutral = "Follow the verification instructions provided by your sign-in service.";
const application = "10000000-1111-4444-8888-000000000001";
const email = "invented@example.invalid";

// Run the actual packaged browser source against a fictional DOM and an
// explicit two-response mock. There is no real network, account or session.
async function instruction(renderedInstruction, config, hostname) {
  const elements = new Map();
  const calls = [];
  const attributeReads = [];
  function element(id) {
    if (!elements.has(id)) {
      const listeners = new Map();
      elements.set(id, {
        value: "", textContent: "", listeners,
        replaceChildren() {}, focus() {},
        getAttribute(name) {
          attributeReads.push([id, name]);
          return id === "message" && name === "data-verification-instruction"
            ? renderedInstruction ?? null : null;
        },
        addEventListener(event, handler) { listeners.set(event, handler); }
      });
    }
    return elements.get(id);
  }
  const document = {
    getElementById: element,
    querySelectorAll() { return []; }
  };
  const window = {
    location: { hostname },
    addEventListener() {}
  };
  async function fetch(path, options) {
    calls.push({ path, options });
    if (path === "/operations/config")
      return { ok: true, json: async () => ({ application, ...config }) };
    if (path === "/operations/challenge")
      return { status: 202, json: async () => ({ deliveryAccepted: true }) };
    throw Error("Unexpected fixture request");
  }
  runInNewContext(page, { document, window, location: window.location, fetch, AbortController });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(element("message").textContent, "Sign in to continue.");
  element("email").value = email;
  await element("challenge").listeners.get("submit")({ preventDefault() {} });
  assert.equal(element("challenge").hidden, true);
  assert.equal(element("verification").hidden, false);
  assert.deepEqual(calls.map(call => call.path), ["/operations/config", "/operations/challenge"]);
  assert.deepEqual(attributeReads, []);
  const request = calls[1].options;
  assert.equal(request.method, "POST");
  assert.equal(request.cache, "no-store");
  assert.equal(request.credentials, "omit");
  assert.equal(request.redirect, "error");
  assert.equal(request.referrerPolicy, "no-referrer");
  assert.deepEqual(JSON.parse(request.body), { application, email });
  assert.equal(request.headers.Authorization, undefined);
  return element("message").textContent;
}

test("rendered verification guidance does not depend on config, tier or host labels", async () => {
  for (const text of [operator, mailbox, neutral]) {
    assert.equal(await instruction(text, { isTest: true, verificationInstruction: text === operator ? mailbox : operator }, "test.fixture.invalid"), mailbox);
    assert.equal(await instruction(text, { isTest: false, verificationInstruction: text === operator ? mailbox : operator }, "production.fixture.invalid"), mailbox);
  }
});

test("all stale or malformed instructions use fixed mailbox guidance without reflection", async () => {
  for (const renderedInstruction of [undefined, null, "", "invented private text",
    "<img src=x onerror=alert(1)>", { instruction: mailbox }, [operator], true, mailbox + " "]) {
    assert.equal(await instruction(renderedInstruction, { isTest: true, verificationInstruction: operator }, "production.fixture.invalid"), mailbox);
    assert.equal(await instruction(renderedInstruction, { isTest: false, verificationInstruction: mailbox }, "test.fixture.invalid"), mailbox);
  }
});

const otherApp = "10000000-1111-4444-8888-000000000002";
const otherEmail = "second@example.invalid";
const token = "fictional-operator-bearer";
const flush = () => new Promise(resolve => setImmediate(resolve));
function deferred() {
  let resolve, reject;
  const promise = new Promise((a,b) => { resolve = a; reject = b; });
  return { promise, resolve, reject };
}
const response = (status, data) => ({ status, ok: status >= 200 && status < 300, json: async () => data });
function browserFixture(send) {
  const elements = new Map(), events = new Map(), calls = [], focusCalls = [];
  function element(id) {
    if (!elements.has(id)) {
      const listeners = new Map();
      elements.set(id, {
        id, value: "", textContent: "", hidden: true, disabled: false, listeners, children: [],
        replaceChildren() { this.children = []; },
        append(...children) { this.children.push(...children); },
        focus() { focusCalls.push({id,disabled:this.disabled}); },
        getAttribute(name) { return id === "message" && name === "data-verification-instruction" ? mailbox : null; },
        addEventListener(event, handler) { listeners.set(event,handler); }
      });
    }
    return elements.get(id);
  }
  const document = {
    getElementById: element,
    createElement: tag => ({ tag, textContent: "" }),
    querySelectorAll: () => ["request-button","verify-button","inspect-button","cancel","cancel-delivery","signout"].map(element)
  };
  const window = { addEventListener: (event,handler) => events.set(event,handler) };
  const storage = new Proxy({}, { get() { throw Error("No browser storage use is permitted"); } });
  async function fetch(path, options) {
    assert.ok(path.startsWith("/operations/"));
    assert.equal(options.credentials,"omit");
    assert.equal(options.cache,"no-store");
    assert.equal(options.redirect,"error");
    assert.equal(options.referrerPolicy,"no-referrer");
    assert.ok(options.signal instanceof AbortSignal);
    calls.push({path,options});
    return send(path,options,calls);
  }
  runInNewContext(page,{ document,window,fetch,AbortController,localStorage:storage,sessionStorage:storage });
  return {
    element,calls,focusCalls,
    submit: id => element(id).listeners.get("submit")({preventDefault(){}}),
    click: id => element(id).listeners.get("click")(),
    pagehide: () => events.get("pagehide")({}),
    pageshow: () => events.get("pageshow")({persisted:true}),
    async email(address = email) { element("email").value = address; await this.submit("challenge"); },
    async code(value = "012345") { element("code").value = value; await this.submit("verification"); }
  };
}
function configured(path) {
  if (path === "/operations/config") return response(200,{application,isTest:true});
  if (path === "/operations/challenge") return response(202,{deliveryAccepted:true});
  if (path === "/operations/session") return response(200,{accessToken:token});
  if (path === "/operations/access") return response(200);
  if (path === "/operations/incident") return response(200,{observation:"SyntheticOnly"});
  throw Error("Unexpected fixture path");
}

test("typed delivery rejects status-only, legacy, extra and malformed receipts", async () => {
  for (const receipt of [undefined, null, {}, { deliveryAccepted:false }, { deliveryAccepted:true, challengeId:"old" },
    { challengeId:"old" }, { deliveryAccepted:"true" }, [true]]) {
    const f = browserFixture(path => path === "/operations/challenge" ? response(202,receipt) : configured(path));
    await flush(); await f.email();
    assert.equal(f.element("verification").hidden,true);
    assert.equal(f.element("diagnosis").hidden,true);
    await f.code();
    assert.deepEqual(f.calls.map(c=>c.path),["/operations/config","/operations/challenge"]);
  }
});

test("pending mailbox/app is immutable, six ASCII text and candidate token only for independent access", async () => {
  const access = deferred();
  const f = browserFixture(path => path === "/operations/access" ? access.promise : configured(path));
  await flush(); await f.email();
  assert.equal(f.element("email").disabled,true);
  assert.equal(f.element("application").disabled,true);
  assert.deepEqual(f.focusCalls,[{id:"code",disabled:false}]);
  f.element("email").value=otherEmail; f.element("application").value=otherApp;
  for (const bad of ["12345","1234567","12345678","１２３４５６","01234\n"]) await f.code(bad);
  assert.equal(f.calls.length,2);
  const signing = f.code(); await flush();
  assert.deepEqual(JSON.parse(f.calls[2].options.body),{application,email,code:"012345"});
  assert.equal(f.calls[2].options.headers.Authorization,undefined);
  assert.equal(f.calls[3].path,"/operations/access");
  assert.equal(f.calls[3].options.headers.Authorization,"Bearer "+token);
  assert.equal(f.element("diagnosis").hidden,true);
  await f.submit("inspect");
  assert.equal(f.calls.length,4);
  access.resolve(response(200)); await signing;
  assert.equal(f.element("diagnosis").hidden,false);
  f.element("reference").value="fictional-reference";
  await f.submit("inspect");
  assert.equal(f.calls[4].options.headers.Authorization,"Bearer "+token);
  assert.equal(f.element("result").hidden,false);
  f.click("signout");
  await f.submit("inspect");
  assert.equal(f.calls.length,5);
  assert.equal(f.element("diagnosis").hidden,true);
  assert.equal(f.element("report").children.length,0);
});

test("malformed session and access refusal never publish bearer or diagnosis", async () => {
  for (const data of [undefined,{accessToken:""},{accessToken:token,extra:true},{accessToken:42}]) {
    const f=browserFixture(path=>path==="/operations/session"?response(200,data):configured(path));
    await flush();await f.email();await f.code();
    assert.equal(f.element("diagnosis").hidden,true);
    assert.equal(f.calls.length,3);
    await f.submit("inspect");assert.equal(f.calls.length,3);
  }
  const f=browserFixture(path=>path==="/operations/access"?response(403):configured(path));
  await flush();await f.email();await f.code();
  assert.equal(f.element("diagnosis").hidden,true);
  await f.submit("inspect");assert.equal(f.calls.length,4);
});

test("late delivery response and catch/finally cannot modify a newer busy generation", async () => {
  const first=deferred(),second=deferred();
  let n=0;
  const f=browserFixture(path=>path==="/operations/challenge"?(++n===1?first.promise:second.promise):configured(path));
  await flush();
  const old=f.email();await flush();
  const oldSignal=f.calls[1].options.signal;
  f.pagehide();f.pageshow();
  assert.equal(oldSignal.aborted,true);
  const fresh=f.email(otherEmail);await flush();
  assert.equal(f.element("request-button").disabled,true);
  assert.equal(f.element("cancel-delivery").disabled,false);
  first.reject(Error("fictional old callback"));await old;
  assert.equal(f.element("request-button").disabled,true);
  assert.equal(f.element("verification").hidden,true);
  assert.deepEqual(f.focusCalls,[]);
  second.resolve(response(202,{deliveryAccepted:true}));await fresh;
  assert.equal(f.element("verification").hidden,false);
  assert.equal(f.element("request-button").disabled,false);
  assert.deepEqual(f.focusCalls,[{id:"code",disabled:false}]);
  await f.code();
  assert.equal(JSON.parse(f.calls[3].options.body).email,otherEmail);
});

test("late delivery body and verification response are retired on reset", async () => {
  const delayedBody=deferred();
  const f=browserFixture(path=>path==="/operations/challenge"?{status:202,json:()=>delayedBody.promise}:configured(path));
  await flush();
  const old=f.email();await flush();
  assert.equal(f.element("cancel-delivery").disabled,false);
  f.click("cancel-delivery");
  assert.equal(f.calls[1].options.signal.aborted,true);
  delayedBody.resolve({deliveryAccepted:true});await old;
  assert.deepEqual(f.focusCalls,[]);
  assert.equal(f.element("verification").hidden,true);
  assert.equal(f.element("email").value,"");
  assert.equal(f.element("message").textContent,"Sign in to continue.");

  const delayedSession=deferred();
  const g=browserFixture(path=>path==="/operations/session"?delayedSession.promise:configured(path));
  await flush();await g.email();
  const verifying=g.code();await flush();
  assert.equal(g.element("cancel").disabled,false);
  g.click("cancel");
  assert.equal(g.calls[2].options.signal.aborted,true);
  delayedSession.resolve(response(200,{accessToken:token}));await verifying;
  assert.equal(g.calls.length,3);
  assert.equal(g.element("diagnosis").hidden,true);
});

test("late candidate access confirmation and diagnosis body cannot resurrect cleared session", async () => {
  const access=deferred();
  const f=browserFixture(path=>path==="/operations/access"?access.promise:configured(path));
  await flush();await f.email();
  const signing=f.code();await flush();
  f.pagehide();f.pageshow();
  assert.equal(f.calls[3].options.signal.aborted,true);
  access.resolve(response(200));await signing;
  assert.equal(f.element("diagnosis").hidden,true);
  await f.submit("inspect");assert.equal(f.calls.length,4);

  const report=deferred();
  const g=browserFixture(path=>path==="/operations/incident"?{status:200,json:()=>report.promise}:configured(path));
  await flush();await g.email();await g.code();
  g.element("reference").value="fictional-reference";
  const inspecting=g.submit("inspect");await flush();
  g.click("signout");
  assert.equal(g.calls[4].options.signal.aborted,true);
  report.resolve({observation:"OldResult"});await inspecting;
  assert.equal(g.element("report").children.length,0);
  assert.equal(g.element("result").hidden,true);
  assert.equal(g.element("diagnosis").hidden,true);
});

test("bfcache invalidates a pending config response or JSON body before a fresh config", async () => {
  for (const bodyHeld of [false,true]) {
    const old=deferred(),fresh=deferred();
    let count=0;
    const f=browserFixture(path=>{
      assert.equal(path,"/operations/config");
      if (++count===1) return bodyHeld?{ok:true,json:()=>old.promise}:old.promise;
      return fresh.promise;
    });
    await flush();
    f.pagehide();f.pageshow();await flush();
    assert.equal(f.calls[0].options.signal.aborted,true);
    if (bodyHeld) old.resolve({application});
    else old.resolve(response(200,{application}));
    await flush();
    assert.equal(f.element("login").hidden,true);
    assert.equal(f.element("request-button").disabled,true);
    fresh.resolve(response(200,{application:otherApp}));await flush();
    assert.equal(f.element("application").value,otherApp);
    assert.equal(f.element("login").hidden,false);
    assert.equal(f.element("request-button").disabled,false);
  }
});
