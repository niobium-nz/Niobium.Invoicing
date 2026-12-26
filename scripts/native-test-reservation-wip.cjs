'use strict';

// INACTIVE source-only design for #156. No GitHub client, I/O, environment,
// credentials, deployment, merge or rerun capability. Inputs are normalized
// observations a later reviewed immutable-main adapter must establish from
// authoritative sources. A caller's fabricated objects prove nothing.
const REPOSITORY = 'niobium-nz/Niobium.Invoicing';
const DESIGNATED_REVIEWER = '5he11';
const SHA = /^[a-f0-9]{40}$/;
const isSha = value => typeof value === 'string' && SHA.test(value);
const positive = value => Number.isSafeInteger(value) && value > 0;
const role = value => ['write', 'maintain', 'admin'].includes(value);
const record = (value, fields) => {
  if (!value || Object.getPrototypeOf(value) !== Object.prototype) return false;
  const descriptors = Object.getOwnPropertyDescriptors(value);
  return Reflect.ownKeys(descriptors).length === fields.length &&
    fields.every(field => Object.hasOwn(descriptors, field) &&
      Object.hasOwn(descriptors[field], 'value') && descriptors[field].enumerable);
};
const decision = (action, reason) => Object.freeze({ action, reason });
const hold = reason => decision('hold', reason);
const clear = reason => decision('clear', reason);
const reserve = reason => decision('reserve', reason);

// Clear removes a reservation only. It is not authorization to deploy, mark
// a status, select native auto-merge, rerun or merge. Hold is a bounded
// source-only defer requiring a fresh authoritative observation, not an
// indefinite running lock. Reserve protects the prior already-approved
// candidate's active native TEST slot; native protections remain final.
function decideNativeReservation(context, observed) {
  if (!record(context, ['repository', 'candidate', 'main', 'observedMain', 'candidateCurrent']) ||
      context.repository !== REPOSITORY || !isSha(context.candidate) ||
      !isSha(context.main) || context.observedMain !== context.main ||
      context.candidateCurrent !== true || context.candidate === context.main)
    return hold('candidate_context');
  if (!record(observed, ['active', 'health', 'prior']))
    return hold('observation_shape');

  const active = observed.active;
  // No successful active deployment is a trusted, complete negative
  // observation, not an API error, empty partial page, pending or ambiguity.
  if (record(active, ['kind', 'complete']) && active.kind === 'none' && active.complete === true)
    return clear('confirmed_no_active_deployment');
  if (!record(active, ['kind', 'sha', 'deployment', 'status']) || active.kind !== 'success' ||
      !isSha(active.sha) || !positive(active.deployment) || !positive(active.status))
    return hold('native_deployment_unknown');
  const health = observed.health;
  if (!record(health, ['kind', 'sha']) || health.kind !== 'ready' ||
      !isSha(health.sha) || health.sha !== active.sha)
    return hold('native_health_uncertain_or_mismatched');
  if (active.sha === context.main) return clear('reviewed_main_active');
  if (active.sha === context.candidate) return clear('same_candidate_active');

  const prior = observed.prior;
  if (record(prior, ['kind', 'complete']) && prior.kind === 'none' && prior.complete === true)
    return clear('confirmed_no_associated_open_pr');
  if (!record(prior, ['kind', 'number', 'headRepo', 'baseRepo', 'baseRef', 'head',
                      'branchHead', 'branch', 'prState', 'draft', 'baseObservation',
                      'ancestry', 'review', 'threads', 'intent', 'tests']) ||
      prior.kind !== 'present' || !positive(prior.number) || prior.headRepo !== REPOSITORY ||
      prior.baseRepo !== REPOSITORY || prior.baseRef !== 'main' ||
      !isSha(prior.head) || prior.head !== active.sha || !isSha(prior.branchHead) ||
      typeof prior.branch !== 'string' || !prior.branch.startsWith('feature/') || prior.branch.length <= 8 ||
      !['open','closed'].includes(prior.prState) || typeof prior.draft !== 'boolean' ||
      prior.baseObservation !== context.main)
    return hold('associated_pr_unknown_or_inconsistent');
  if (prior.prState === 'closed' || prior.draft || prior.branchHead !== prior.head)
    return clear('confirmed_stale_or_ineligible_pr');
  if (prior.ancestry === 'behind' || prior.ancestry === 'diverged')
    return clear('confirmed_stale_base');
  if (prior.ancestry !== 'ahead')
    return hold('candidate_ancestry_unknown');

  const review = prior.review;
  if (record(review, ['state']) && review.state === 'not-approved')
    return clear('confirmed_no_current_approval');
  if (!record(review, ['state', 'head', 'reviewer', 'independent', 'permission']) ||
      review.state !== 'approved' || review.head !== prior.head ||
      review.reviewer !== DESIGNATED_REVIEWER || review.independent !== true ||
      !role(review.permission))
    return hold('approval_uncertain_or_mismatched');
  if (prior.threads === 'unresolved') return clear('confirmed_unresolved_review');
  if (prior.threads !== 'resolved') return hold('review_threads_unknown');

  const intent = prior.intent;
  if (record(intent, ['state']) && intent.state === 'none')
    return clear('confirmed_no_native_merge_intent');
  // A native auto_merge object is not in itself an exact selected-head
  // receipt. The future trusted adapter must explicitly establish the
  // selection for this exact head + squash, and the actor's current authority.
  // Unavailable binding is not permission to assume a new merge selection.
  if (!record(intent, ['state', 'head', 'method', 'actorAuthorized']) ||
      intent.state !== 'enabled' || intent.head !== prior.head ||
      intent.method !== 'squash' || intent.actorAuthorized !== true)
    return hold('native_intent_uncertain_or_mismatched');

  const tests = prior.tests;
  if (record(tests, ['state']) && ['failed','absent','confirmed-old-base'].includes(tests.state))
    return clear('confirmed_no_current_test_proof');
  if (!record(tests, ['state', 'source', 'testSource', 'publisher', 'run', 'attempt',
                      'currentAttempt', 'candidatePassed', 'trustedPassed', 'protectedStatus']) ||
      tests.state !== 'passed' || tests.source !== active.sha ||
      !isSha(tests.testSource) || !isSha(tests.publisher) || tests.publisher !== tests.testSource ||
      !positive(tests.run) || !positive(tests.attempt) ||
      tests.currentAttempt !== true || tests.candidatePassed !== true || tests.trustedPassed !== true)
    return hold('test_proof_uncertain_or_mismatched');
  if (tests.testSource !== context.main) return clear('confirmed_old_pinned_test_source');
  if (tests.protectedStatus === 'failed') return clear('confirmed_noneligible_status');
  // A genuinely pending status after both real suites can temporarily
  // reserve this exact candidate while immutable-main readiness completes.
  // Actual native merge still requires genuine success, current active
  // deployment, exact source and independent formal approval.
  if (!['success','pending'].includes(tests.protectedStatus))
    return hold('protected_status_unknown');

  return reserve('exact_approved_active_native_intent');
}

module.exports = { decideNativeReservation };
