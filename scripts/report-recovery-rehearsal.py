"""Summarize only verified synthetic TEST recovery metadata, without private invoice data."""
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import re

NAME = "test-invoice-retained-restore.json"
MAXIMUM = 8192
TARGET_AGE = 60 * 60 * 1000
TARGET_RESTORE = 4 * 60 * 60 * 1000


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def instant(value):
    require(isinstance(value, str), "invalid receipt timestamp")
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    require(result.utcoffset() is not None, "missing UTC offset")
    return result.astimezone(timezone.utc)


def integer(value, minimum=0):
    return type(value) is int and minimum <= value < 2**31


def number(value):
    return type(value) in (float, int) and math.isfinite(value) and value >= 0


def proof(receipt, commit, now):
    require(isinstance(commit, str) and re.fullmatch("[0-9a-f]{40}", commit), "invalid running TEST commit")
    require(isinstance(receipt, dict), "missing restore receipt")
    core = receipt["restoreEvidence"]
    require(isinstance(core, dict) and type(core["schema"]) is int and core["schema"] == 1
            and core["environment"] == "test" and core["commit"] == commit and core["completed"] is True,
            "wrong TEST receipt identity")
    require(receipt["staleCutoffRejected"] is True and receipt["usedHandoff"] is True,
            "the aged private handoff was not verified")
    require(all(integer(core[k], 1) for k in ("restoredRows", "restoredRevisions", "restoredPaymentOperations"))
            and integer(core["restoredPaymentIndexRows"]) and integer(receipt["backupBytes"], 1)
            and integer(receipt["removedRows"], 1), "missing restore measurements")
    cutoff, outage = instant(receipt["cutoffUtc"]), instant(receipt["outageUtc"])
    age, elapsed, restore = receipt["backupAgeMilliseconds"], receipt["outageToVerifiedMilliseconds"], core["restoreMilliseconds"]
    require(cutoff <= outage <= now and all(number(v) for v in (age, elapsed, restore))
            and 45*60*1000 <= age <= TARGET_AGE and abs(age-(outage-cutoff).total_seconds()*1000) <= 2
            and restore <= elapsed <= TARGET_RESTORE, "invalid or out-of-target restore timing")
    return dict(cutoff=cutoff, age=age, elapsed=elapsed, restore=restore,
                rows=core["restoredRows"], revisions=core["restoredRevisions"],
                paymentOperations=core["restoredPaymentOperations"], backupBytes=receipt["backupBytes"])


def read_proof(path, commit, now):
    with path.open("rb") as binary:
        data = binary.read(MAXIMUM+1)
    require(len(data) <= MAXIMUM, "oversized synthetic report")
    return proof(json.loads(data), commit, now)


def outcome(value):
    return value if value in {"success", "failure", "cancelled", "skipped"} else "unknown"


def summary(env, root, now):
    keys = (("Source selection", "SELECT_RESULT"), ("Private capture", "CAPTURE_RESULT"),
            ("Aged restore and verification", "RESTORE_RESULT"), ("Owned fixture cleanup", "CLEANUP_RESULT"))
    rows = [f"- {name}: {outcome(env.get(key))}" for name, key in keys]
    accepted = all(outcome(env.get(key)) == "success" for _, key in keys)
    commit = env.get("EXPECTED_COMMIT", "")
    if re.fullmatch("[0-9a-f]{40}", commit):
        rows.append(f"- Running TEST commit: `{commit}`")
    if env.get("CUTOFF_UTC"):
        capture = instant(env["CUTOFF_UTC"])
        require(capture <= now, "future capture cutoff")
        rows.append(f"- This capture cutoff: {capture.isoformat()}")
        rows.append(f"- This capture's elapsed age at report: {(now-capture).total_seconds()/60:.1f} minutes (not measured restore time).")
    previous = env.get("PREVIOUS_RUN", "")
    if accepted:
        current = read_proof(root/"current-recovery"/NAME, commit, now)
        require(env.get("CUTOFF_UTC") and instant(env["CUTOFF_UTC"]) == current["cutoff"],
                "current capture and restore report differ")
        verified = current
        rows.append("- New completed and cleaned synthetic recovery: verified.")
    elif re.fullmatch("[1-9][0-9]{0,15}", previous):
        verified = read_proof(root/"previous-recovery"/NAME, env.get("PREVIOUS_COMMIT", ""), now)
        rows.append(f"- No new accepted recovery. Previous completed [synthetic rehearsal](https://github.com/niobium-nz/Niobium.Invoicing/actions/runs/{previous}).")
    else:
        verified = None
        rows.append("- No readable completed/cleaned recovery receipt from the bounded previous main-run search.")
    if verified:
        rows.extend([f"- Latest independently verified cutoff: {verified['cutoff'].isoformat()}; evidence age {(now-verified['cutoff']).total_seconds()/60:.1f} minutes.",
                     f"- At simulated loss, copy age {verified['age']/60000:.2f} min; outage-to-verified {verified['elapsed']/1000:.2f} s; restore work {verified['restore']/1000:.2f} s.",
                     f"- Synthetic proof: {verified['rows']} restored rows, {verified['revisions']} revisions, {verified['paymentOperations']} payment operations, {verified['backupBytes']} retained bytes.",
                     "- This cleaned historical drill is evidence, not an available current backup or achieved service-wide RPO."])
    if outcome(env.get("CAPTURE_RESULT")) == "success" and outcome(env.get("CLEANUP_RESULT")) != "success":
        rows.append("- Private handoff retained; resume only the original run/attempt and digest, no blind deletion.")
    rows.append("- No recurring capture schedule is active. Hypothetical 20-minute cadence plus one missed start and 15-minute verification budget gives 55 minutes (before scheduler delay); this workflow does not verify ongoing capture frequency.")
    rows.append("- Scope: one synthetic TEST invoice, not an account, cross-region or PROD recovery guarantee.")
    return "### TEST invoice recovery rehearsal\n"+"\n".join(rows)+"\n"


def main(env):
    path = Path(env["GITHUB_STEP_SUMMARY"])
    try:
        result = summary(env, Path(env["RUNNER_TEMP"]), datetime.now(timezone.utc))
    except (OSError, ValueError, TypeError, KeyError, OverflowError, RecursionError):
        # Never print raw archive JSON, data identifiers or arbitrary exception details.
        result = "### TEST invoice recovery rehearsal\nReceipt unavailable or invalid; no new recovery claim.\n"
        with path.open("a", encoding="utf-8") as output:
            output.write(result)
        return 1
    with path.open("a", encoding="utf-8") as output:
        output.write(result)
    return 0


if __name__ == "__main__":
    raise SystemExit(main(os.environ))
