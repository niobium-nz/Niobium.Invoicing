"use strict";
(() => {
  const by = id => document.getElementById(id);
  const message = by("message");
  const verificationInstruction = "Check your email for a six-digit code. It expires in ten minutes.";
  let accessToken = null, pending = null, current = null, generation = 0, configured = false;
  const status = text => { message.textContent = text; };
  const clearResult = () => { by("report").replaceChildren(); by("result").hidden = true; };
  const validApplication = value => typeof value === "string" && value.length === 36 && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value);
  const exact = (value, fields) => value !== null && typeof value === "object" && !Array.isArray(value)
    && Object.keys(value).length === fields.length && fields.every(field => Object.hasOwn(value, field));

  function controls() {
    const busy = current !== null;
    document.querySelectorAll("button").forEach(b => b.disabled = busy && b.id !== "cancel" && b.id !== "cancel-delivery" && b.id !== "signout");
    by("application").disabled = by("email").disabled = busy || pending !== null;
    by("code").disabled = busy;
  }
  function invalidate() {
    const prior = current;
    generation++;
    current = null;
    prior?.controller.abort();
  }
  function reset(text) {
    invalidate();
    accessToken = pending = null;
    by("email").value = by("code").value = by("reference").value = "";
    by("challenge").hidden = false; by("verification").hidden = true;
    by("login").hidden = !configured; by("diagnosis").hidden = true;
    clearResult(); controls(); status(text);
  }
  const isCurrent = operation => current === operation && operation.generation === generation && !operation.controller.signal.aborted;
  function requireCurrent(operation) {
    if (!isCurrent(operation)) throw Error();
  }
  async function request(operation, path, method = "GET", body = undefined, bearer = null) {
    requireCurrent(operation);
    const headers = { Accept: "application/json" };
    if (body !== undefined) headers["Content-Type"] = "application/json";
    if (bearer !== null) headers.Authorization = "Bearer " + bearer;
    const res = await fetch("/operations/" + path, {
      method, headers, cache: "no-store", credentials: "omit", redirect: "error",
      referrerPolicy: "no-referrer", body: body === undefined ? undefined : JSON.stringify(body),
      signal: operation.controller.signal
    });
    requireCurrent(operation);
    return res;
  }
  async function body(operation, response) {
    requireCurrent(operation);
    const data = await response.json();
    requireCurrent(operation);
    return data;
  }
  async function execute(handler, failure = "The service is unavailable. Sign in again.") {
    if (current !== null) return;
    const operation = { generation, controller: new AbortController() };
    current = operation; controls();
    let focus;
    try { focus = await handler(operation); }
    catch { if (isCurrent(operation)) reset(failure); }
    finally {
      // A canceled old callback must not enable controls or clear the new operation.
      if (isCurrent(operation)) {
        current = null; controls();
        if (focus !== undefined) by(focus).focus();
      }
    }
  }
  function run(handler) {
    return event => {
      event.preventDefault();
      if (!configured) return;
      return execute(handler);
    };
  }
  by("challenge").addEventListener("submit", run(async operation => {
    const application = by("application").value.trim();
    if (!validApplication(application)) { status("Enter your known management group ID."); return; }
    const attempted = Object.freeze({ application, email: by("email").value.trim() });
    pending = accessToken = null;
    by("code").value = "";
    const res = await request(operation, "challenge", "POST", attempted);
    requireCurrent(operation);
    if (res.status !== 202) {
      status(res.status === 429 ? "Too many attempts. Wait before retrying." : "Could not start sign-in.");
      return;
    }
    const accepted = await body(operation, res);
    requireCurrent(operation);
    if (!exact(accepted, ["deliveryAccepted"]) || accepted.deliveryAccepted !== true) throw Error();
    // Delivery acceptance is UI state only, never a verified identity or session.
    pending = attempted;
    by("challenge").hidden = true; by("verification").hidden = false;
    status(verificationInstruction);
    return "code";
  }));
  by("verification").addEventListener("submit", run(async operation => {
    if (pending === null) { reset("Sign in to continue."); return; }
    const attempted = pending;
    const code = by("code").value;
    by("code").value = "";
    if (code.length !== 6 || !/^[0-9]{6}$/.test(code)) { status("Enter the six-digit code."); return; }
    const res = await request(operation, "session", "POST", { application: attempted.application, email: attempted.email, code });
    requireCurrent(operation);
    if (res.status === 401) { status("The code is invalid or expired. Retry or start over."); return; }
    if (res.status !== 200) {
      reset(res.status === 403 ? "An existing authorized operator account is required." : res.status === 429 ? "Too many attempts. Wait before retrying." : "Could not complete sign-in. Start again.");
      return;
    }
    const result = await body(operation, res);
    requireCurrent(operation);
    if (!exact(result, ["accessToken"]) || typeof result.accessToken !== "string"
        || !result.accessToken.trim() || result.accessToken.length > 32768) throw Error();
    // Keep the candidate solely in this current operation until the separate
    // same-origin role/group access confirmation returns; never persist it.
    const candidate = result.accessToken;
    const test = await request(operation, "access", "GET", undefined, candidate);
    requireCurrent(operation);
    if (test.status !== 200) { reset("Operator access was not confirmed. Sign in again."); return; }
    accessToken = candidate; pending = null; by("email").value = "";
    by("login").hidden = true; by("diagnosis").hidden = false;
    status("Signed in. Read-only operations access confirmed."); by("reference").focus();
  }));
  by("cancel-delivery").addEventListener("click", () => reset("Sign in to continue."));
  by("cancel").addEventListener("click", () => reset("Sign in to continue."));
  by("signout").addEventListener("click", () => reset("Signed out. Browser session cleared."));
  by("inspect").addEventListener("submit", run(async operation => {
    if (accessToken === null) { reset("Sign in to continue."); return; }
    clearResult();
    const reference = by("reference").value.trim();
    by("reference").value = "";
    const res = await request(operation, "incident", "POST", { reference }, accessToken);
    requireCurrent(operation);
    if (res.status === 401 || res.status === 403) { reset("Your operator session expired or is no longer authorized. Sign in again."); return; }
    if (res.status !== 200) {
      status(res.status === 400 ? "Enter an exact invoice or operation ID and biller ID." : "Diagnosis is unavailable. Try again.");
      return;
    }
    const data = await body(operation, res);
    requireCurrent(operation);
    for (const [field,label] of Object.entries({observation:"Observation",preparation:"Preparation",operation:"Issue operation",lines:"Line evidence",delivery:"Delivery evidence",nextAction:"Next action"})) {
      const dt = document.createElement("dt"), dd = document.createElement("dd");
      dt.textContent = label;
      const val = data[field];
      dd.textContent = typeof val === "string" && /^[A-Za-z]{1,80}$/.test(val) ? val.replace(/([a-z])([A-Z])/g, "$1 $2") : "Not available";
      by("report").append(dt,dd);
    }
    by("result").hidden = false; status("Read-only diagnosis complete.");
  }));
  function configure() {
    return execute(async operation => {
      const res = await request(operation, "config");
      requireCurrent(operation);
      if (!res.ok) throw Error();
      const config = await body(operation, res);
      requireCurrent(operation);
      if (config.application === null) {
        by("group").hidden = false;
        by("application").required = true;
      } else {
        if (!validApplication(config.application)) throw Error();
        by("group").hidden = true; by("application").value = config.application;
        by("application").required = false;
      }
      configured = true;
      reset("Sign in to continue.");
    }, "Operations sign-in is not configured for this environment.");
  }
  window.addEventListener("pagehide", () => reset("Sign in to continue."));
  window.addEventListener("pageshow", e => {
    if (e.persisted) { reset("Sign in to continue."); if (!configured) void configure(); }
  });
  void configure();
})();
