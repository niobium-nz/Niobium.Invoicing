const test = require("node:test");
const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { runInNewContext } = require("node:vm");

const page = readFileSync(join(__dirname, "../src/Niobium.Invoicing.Server/OperationsPage/page.js"), "utf8");
const operator = "No email is sent in TEST. Contact your verification operator for assistance.";
const mailbox = "Check your email for an eight-digit code. It expires in ten minutes.";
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
      return { status: 202, json: async () => ({ challengeId: "fictional-challenge" }) };
    throw Error("Unexpected fixture request");
  }
  runInNewContext(page, { document, window, location: window.location, fetch });
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(element("message").textContent, "Sign in to continue.");
  element("email").value = email;
  await element("challenge").listeners.get("submit")({ preventDefault() {} });
  assert.equal(element("challenge").hidden, true);
  assert.equal(element("verification").hidden, false);
  assert.deepEqual(calls.map(call => call.path), ["/operations/config", "/operations/challenge"]);
  assert.deepEqual(attributeReads, [["message", "data-verification-instruction"]]);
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
    assert.equal(await instruction(text, { isTest: true, verificationInstruction: text === operator ? mailbox : operator }, "test.fixture.invalid"), text);
    assert.equal(await instruction(text, { isTest: false, verificationInstruction: text === operator ? mailbox : operator }, "production.fixture.invalid"), text);
  }
});

test("missing or unrecognized instructions use fixed neutral guidance without reflection", async () => {
  for (const renderedInstruction of [undefined, null, "", "invented private text",
    "<img src=x onerror=alert(1)>", { instruction: mailbox }, [operator], true, mailbox + " "]) {
    assert.equal(await instruction(renderedInstruction, { isTest: true, verificationInstruction: operator }, "production.fixture.invalid"), neutral);
    assert.equal(await instruction(renderedInstruction, { isTest: false, verificationInstruction: mailbox }, "test.fixture.invalid"), neutral);
  }
});
