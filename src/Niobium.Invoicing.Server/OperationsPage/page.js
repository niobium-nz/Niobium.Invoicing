"use strict";
(() => {
  const by = id => document.getElementById(id);
  const message = by("message");
  const admin = by("entitlement-admin") !== null;
  const guid = value => typeof value === "string" && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
  let observed = null, pending = null;
  let accessToken = null, challengeId = null, isTest = false, busy = false;
  let signInApplication = null, signInEmail = null;
  const status = text => { message.textContent = text; };
  const clearResult = () => { observed = null; by("report").replaceChildren(); by("result").hidden = true; };
  function updateAdminButtons() {
    if (!admin) return;
    const ready = !!accessToken && observed && observed.subject === by("reference").value.trim().toLowerCase() && !pending;
    by("reference").readOnly = !!pending;
    by("grant").disabled = busy || !ready || observed?.assigned === true;
    by("revoke").disabled = busy || !ready || observed?.assigned === false;
  }
  function showPending() {
    if (!admin) return;
    by("pending").textContent = pending ? "Outcome not confirmed. Keep operation ID " + pending.operationId +
      " and the selected subject. Check its receipt before submitting another change." : "";
    if (pending) { by("operation").value = pending.operationId; by("reference").value = pending.subject; }
  }
  function reset(text) {
    accessToken = challengeId = signInApplication = signInEmail = null;
    by("email").value = by("code").value = by("reference").value = "";
    by("challenge").hidden = false; by("verification").hidden = true;
    by("application").disabled = false;
    by("login").hidden = false; by("diagnosis").hidden = true;
    clearResult(); if (admin) { showPending(); updateAdminButtons(); } status(text);
  }
  async function request(path, method = "GET", body = undefined, authorized = false) {
    const headers = { Accept: "application/json" };
    if (body !== undefined) headers["Content-Type"] = "application/json";
    if (authorized && accessToken) headers.Authorization = "Bearer " + accessToken;
    const res = await fetch("/operations/" + path, {
      method, headers, cache: "no-store", credentials: "omit", redirect: "error",
      referrerPolicy: "no-referrer", body: body === undefined ? undefined : JSON.stringify(body)
    });
    return res;
  }
  function run(handler) {
    return async event => {
      event.preventDefault();
      if (busy) return;
      busy = true; document.querySelectorAll("button").forEach(b => b.disabled = true);
      try { await handler(); } catch { status("The service is unavailable. Try again."); }
      finally { busy = false; document.querySelectorAll("button").forEach(b => b.disabled = false); updateAdminButtons(); }
    };
  }
  by("challenge").addEventListener("submit", run(async () => {
    signInApplication = by("application").value.trim();
    if (!/^[0-9a-f-]{36}$/i.test(signInApplication)) { status("Enter your known management group ID."); return; }
    signInEmail = by("email").value.trim();
    const res = await request("challenge", "POST", { application: signInApplication, email: signInEmail });
    if (res.status !== 202) {
      signInApplication = signInEmail = null;
      status(res.status === 429 ? "Too many attempts. Wait before retrying." : "Could not start sign-in.");
      return;
    }
    challengeId = (await res.json()).challengeId;
    if (!challengeId) throw Error();
    by("application").disabled = true; by("challenge").hidden = true; by("verification").hidden = false;
    status(isTest ? "TEST does not send an email. Use the configured TEST verification mechanism." : "Check your email for the verification code.");
    by("code").focus();
  }));
  by("verification").addEventListener("submit", run(async () => {
    const code = by("code").value;
    by("code").value = "";
    const res = await request(admin ? "entitlements/session" : "session", "POST", { application: signInApplication, email: signInEmail, challenge: challengeId, code });
    if (res.status === 401) { status("The code is invalid or expired. Retry or start over."); return; }
    if (res.status !== 200) {
      reset(res.status === 403 ? "An existing authorized operator account is required." : res.status === 429 ? "Too many attempts. Wait before retrying." : "Could not complete sign-in. Start again.");
      return;
    }
    accessToken = (await res.json()).accessToken;
    if (typeof accessToken !== "string" || !accessToken) throw Error();
    if (!admin) {
      const test = await request("access", "GET", undefined, true);
      if (test.status !== 200) { reset("Operator access was not confirmed. Sign in again."); return; }
    }
    challengeId = signInApplication = signInEmail = null; by("email").value = "";
    by("login").hidden = true; by("diagnosis").hidden = false;
    status(admin ? "Signed in. Current stored administrator authority is checked on every operation." : "Signed in. Read-only operations access confirmed."); by("reference").focus();
    updateAdminButtons();
  }));
  by("cancel").addEventListener("click", () => reset("Sign in to continue."));
  by("signout").addEventListener("click", () => {
    const prior = pending;
    pending = null; if (admin) by("operation").value = "";
    reset(prior ? "Signed out. Keep prior uncertain operation ID " + prior.operationId + " and subject " + prior.subject + " for reconciliation." : "Signed out. Browser session cleared.");
  });
  by("inspect").addEventListener("submit", run(async () => {
    if (admin) { await inspectEntitlement(); return; }
    clearResult();
    const reference = by("reference").value.trim();
    by("reference").value = "";
    const res = await request("incident", "POST", { reference }, true);
    if (res.status === 401 || res.status === 403) { reset("Your operator session expired or is no longer authorized. Sign in again."); return; }
    if (res.status !== 200) {
      status(res.status === 400 ? "Enter an exact invoice or operation ID and biller ID." : "Diagnosis is unavailable. Try again.");
      return;
    }
    const data = await res.json();
    for (const [field,label] of Object.entries({observation:"Observation",preparation:"Preparation",operation:"Issue operation",lines:"Line evidence",delivery:"Delivery evidence",nextAction:"Next action"})) {
      const dt = document.createElement("dt"), dd = document.createElement("dd");
      dt.textContent = label;
      const val = data[field];
      dd.textContent = typeof val === "string" && /^[A-Za-z]{1,80}$/.test(val) ? val.replace(/([a-z])([A-Z])/g, "$1 $2") : "Not available";
      by("report").append(dt,dd);
    }
    by("result").hidden = false; status("Read-only diagnosis complete.");
  }));
  function renderAccess(subject, data) {
    clearResult();
    if (data.outcome !== "Read" || typeof data.assigned !== "boolean" ||
        !(data.version === null || typeof data.version === "string")) throw Error();
    observed = { subject, assigned: data.assigned, version: data.version };
    const dt = document.createElement("dt"), dd = document.createElement("dd");
    dt.textContent = "Read-only invoice operations access";
    dd.textContent = observed.assigned ? "Assigned" : "Not assigned";
    by("report").append(dt, dd);
    by("result").hidden = false; updateAdminButtons();
  }
  async function inspectEntitlement() {
    clearResult();
    const subject = by("reference").value.trim().toLowerCase();
    if (!guid(subject)) { status("Enter an existing biller subject GUID."); return; }
    const res = await request("entitlements/read", "POST", { subject }, true);
    if (res.status === 401 || res.status === 403) {
      status("Current administrator access or the selected same-group biller was not confirmed.");
      return;
    }
    if (res.status !== 200) { status("Could not confirm current access. No change was made."); return; }
    renderAccess(subject, await res.json());
    status("Current access read. Select the change you need.");
  }
  async function submitChange(action) {
    const subject = by("reference").value.trim().toLowerCase();
    if (!observed || observed.subject !== subject || pending || !guid(subject)) {
      status("First read current access or resolve the prior operation.");
      return;
    }
    const operationId = crypto.randomUUID();
    const expectedVersion = observed.version;
    pending = { subject, operationId };
    showPending(); updateAdminButtons();
    status("Submitting the requested role change.");
    let res, data;
    try {
      res = await request("entitlements/change", "POST", { subject, operationId, action, expectedVersion }, true);
      data = await res.json();
    } catch {
      clearResult(); showPending(); status("The outcome is unknown. Check the exact prior receipt."); return;
    }
    if (res.status === 200 && data.operationId === operationId && ["Applied","AlreadyInState"].includes(data.outcome)) {
      pending = null; by("operation").value = ""; showPending(); clearResult();
      status("Role change confirmed. Reading the current access state.");
      try { await inspectEntitlement(); } catch { status("Role change confirmed. Read the current access state again."); }
      return;
    }
    if ((res.status === 409 && data.operationId === operationId && data.outcome === "Conflict") ||
        (res.status === 403 && data.outcome === "Denied")) {
      pending = null; by("operation").value = ""; showPending(); clearResult();
      status(res.status === 409 ? "The observed access version changed. Read current access again." :
        "The change was denied. No new role change was authorized.");
      return;
    }
    clearResult(); showPending(); status("The operation outcome is not verified. Do not resubmit a new change.");
  }
  if (admin) {
    by("reference").addEventListener("input", () => { clearResult(); updateAdminButtons(); });
    by("grant").addEventListener("click", run(() => submitChange("grant")));
    by("revoke").addEventListener("click", run(() => submitChange("revoke")));
    by("reconcile").addEventListener("submit", run(async () => {
      const subject = pending?.subject || by("reference").value.trim().toLowerCase();
      const operationId = pending?.operationId || by("operation").value.trim().toLowerCase();
      if (!guid(subject) || !guid(operationId)) { status("Enter the subject and exact prior operation GUID."); return; }
      try {
        const res = await request("entitlements/reconcile", "POST", { subject, operationId }, true);
        if (res.status === 200 || res.status === 409) {
          const data = await res.json();
          if (data.operationId === operationId && ["Applied","AlreadyInState","Conflict"].includes(data.outcome)) {
            pending = null; by("operation").value = ""; showPending(); clearResult();
            status("Prior operation receipt confirmed. Read current access before changing it.");
            return;
          }
        }
      } catch { /* No response is not evidence. */ }
      pending = { subject, operationId }; showPending(); clearResult();
      status("The prior receipt was not confirmed. The check never changes membership.");
    }));
  }
  window.addEventListener("pagehide", () => { accessToken = challengeId = signInApplication = signInEmail = null; pending = null; clearResult(); by("reference").value = by("email").value = by("code").value = ""; if (admin) { by("operation").value = ""; showPending(); } });
  window.addEventListener("pageshow", e => { if (e.persisted) reset("Sign in to continue."); });
  (async () => {
    try {
      const res = await request("config"); if (!res.ok) throw Error();
      const config = await res.json();
      if (config.application === null) {
        by("group").hidden = false;
        by("application").required = true;
      } else {
        if (typeof config.application !== "string" || !/^[0-9a-f-]{36}$/i.test(config.application)) throw Error();
        by("group").hidden = true; by("application").value = config.application;
        by("application").required = false;
      }
      isTest = config.isTest === true; reset("Sign in to continue.");
    } catch { status("Operations sign-in is not configured for this environment."); }
  })();
})();
