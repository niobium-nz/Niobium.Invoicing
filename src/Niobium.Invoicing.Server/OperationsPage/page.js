"use strict";
(() => {
  const by = id => document.getElementById(id);
  const message = by("message");
  const neutralVerificationInstruction = "Follow the verification instructions provided by your sign-in service.";
  const verificationInstructions = new Set([
    "No email is sent in TEST. Contact your verification operator for assistance.",
    "Check your email for an eight-digit code. It expires in ten minutes.",
    neutralVerificationInstruction
  ]);
  const projectedVerificationInstruction = message.getAttribute("data-verification-instruction");
  const verificationInstruction = verificationInstructions.has(projectedVerificationInstruction)
    ? projectedVerificationInstruction : neutralVerificationInstruction;
  let accessToken = null, challengeId = null, busy = false;
  let signInApplication = null, signInEmail = null;
  const status = text => { message.textContent = text; };
  const clearResult = () => { by("report").replaceChildren(); by("result").hidden = true; };
  function reset(text) {
    accessToken = challengeId = signInApplication = signInEmail = null;
    by("email").value = by("code").value = by("reference").value = "";
    by("challenge").hidden = false; by("verification").hidden = true;
    by("application").disabled = false;
    by("login").hidden = false; by("diagnosis").hidden = true;
    clearResult(); status(text);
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
      finally { busy = false; document.querySelectorAll("button").forEach(b => b.disabled = false); }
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
    status(verificationInstruction);
    by("code").focus();
  }));
  by("verification").addEventListener("submit", run(async () => {
    const code = by("code").value;
    by("code").value = "";
    const res = await request("session", "POST", { application: signInApplication, email: signInEmail, challenge: challengeId, code });
    if (res.status === 401) { status("The code is invalid or expired. Retry or start over."); return; }
    if (res.status !== 200) {
      reset(res.status === 403 ? "An existing authorized operator account is required." : res.status === 429 ? "Too many attempts. Wait before retrying." : "Could not complete sign-in. Start again.");
      return;
    }
    accessToken = (await res.json()).accessToken;
    if (typeof accessToken !== "string" || !accessToken) throw Error();
    const test = await request("access", "GET", undefined, true);
    if (test.status !== 200) { reset("Operator access was not confirmed. Sign in again."); return; }
    challengeId = signInApplication = signInEmail = null; by("email").value = "";
    by("login").hidden = true; by("diagnosis").hidden = false;
    status("Signed in. Read-only operations access confirmed."); by("reference").focus();
  }));
  by("cancel").addEventListener("click", () => reset("Sign in to continue."));
  by("signout").addEventListener("click", () => reset("Signed out. Browser session cleared."));
  by("inspect").addEventListener("submit", run(async () => {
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
  window.addEventListener("pagehide", () => { accessToken = challengeId = signInApplication = signInEmail = null; clearResult(); by("reference").value = by("email").value = by("code").value = ""; });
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
      reset("Sign in to continue.");
    } catch { status("Operations sign-in is not configured for this environment."); }
  })();
})();
