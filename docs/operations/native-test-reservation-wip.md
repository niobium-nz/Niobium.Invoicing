# Native auto-merge reservation: inactive policy design (#156)

This proposal is pure, non-deploy source. It implements no controller,
workflow admission, rerun, merge, status publication, credential handling,
configuration or API client. The existing reviewed App promotion path and
all active protected bytes are unchanged. An untrusted input cannot prove
actual authority, active deployment, independent approval or merge intent.

The independently observed #179 native auto-merge and downstream receipt
shows native delivery works without a new App. The current publisher's
reservation check is coupled to the optional App-enabled controller
(see the [source audit](https://github.com/niobium-nz/Niobium.Invoicing/issues/156#issuecomment-8102679894)).
For an incremental native-only path, keep existing ordinary review,
protected checks and actual TEST serialization; reuse the existing
independent approval, exact PR/run/deployment, ancestry and actual health
observation helpers. A later trusted adapter must distinguish a complete
native negative from an unavailable/pending/inconsistent observation
before supplying the pure normalized inputs in this proposal.

- **Reserve** only a distinct exact current, ready, independently approved
  active prior feature PR with both actual suites passed on current pinned
  publisher, resolved conversations, a genuine current exact native squash
  merge intention and verified TEST native deployment/health. A pending
  protected status after successful exact suites may briefly reserve, never
  permit merge. Native rules/status/active deployment and genuine 5he11 remain
  the final gate. Recheck immediately before any future real publication,
  without creating a deployment in preflight.
- **Clear** means confirmed absence, stale/ineligible prior PR/base,
  explicit no approval/no intention, or confirmed missing current evidence.
  It removes a reservation only, not authority to publish. An unapproved
  fresh candidate must still obtain ordinary candidate/trusted TEST proof.
- **Hold** means ambiguous source, pending native deployment, inconsistent
  active health, uncertain or contradictory review/intent, missing actual
  test/status evidence, or unknown input shape. A future implementation
  should finish the source-only deferred run with a bounded later trusted
  reevaluation; do not indefinitely hold a runner or manufacture successful
  status. Unknown native API results are not absence.

Native PR auto-merge metadata does not itself assert a previously selected
head SHA. The exact native selection and current actor authority must be
established by the future trusted binding (e.g. existing independently
verified expected-head selection/review receipt); a generic enabled object,
stale selection, or new head is insufficient. If such binding is unavailable,
fail closed; do not invent a signature/receipt or select auto-merge on behalf
of an operator. No assertion of actual supported evidence availability is
made here. A later reviewed adapter should reuse the existing exact
review/source/TEST proof, not introduce a parallel authorization mechanism.

This is not a merge controller. It emits only fixed decision/reason labels
and contains no actual GitHub account permissions, native actions or live
operations. The no-App option may reduce admission/merge timing gaps, not
automatically re-certify a displaced deployment. A separate genuine
two-candidate experiment (ordinary independent PRs, approved exact rerun
only if needed, normal protected production verification) remains necessary.
Fully unattended re-certification remains a separately supported identity
and owner decision: no generic workflow actor or broad new credential.

The 43 fictional in-memory cases exercise current/behind/stale/pending/
unknown, explicit negative observations, review/intent/source/health
binding, stale selection, both actual-suite markers and fixed no-input
projection. No product authorization, deployment, API call or gate proof
follows from those fictional observations.
