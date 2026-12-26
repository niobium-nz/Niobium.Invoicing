'use strict';

// INACTIVE source-only design for #156. No GitHub client, I/O, environment,
// credentials, deployment, merge or rerun capability. Inputs are normalized
// observations a later reviewed immutable-main adapter must establish from
// authoritative sources. A caller's fabricated objects prove nothing.
const REPOSITORY = 'niobium-nz/Niobium.Invoicing';
const DESIGNATED_REVIEWER = '5he11';
const DESIGNATED_REVIEWER_ID = 965517;
const PROTECTED_CONTEXT = 'Test deployment verified';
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
  if (record(active, ['kind', 'complete', 'main']) && active.kind === 'none' &&
      active.complete === true && active.main === context.main)
    return clear('confirmed_no_active_deployment');
  // The native deployment/status -> immutable publisher run association
  // must be separately verified. One commit may have multiple releases.
  if (!record(active, ['kind', 'sha', 'deployment', 'status', 'run', 'attempt',
                       'publisher', 'associationVerified']) || active.kind !== 'success' ||
      !isSha(active.sha) || !positive(active.deployment) || !positive(active.status) ||
      !positive(active.run) || !positive(active.attempt) || !isSha(active.publisher) ||
      active.associationVerified !== true)
    return hold('native_deployment_unknown');
  const health = observed.health;
  if (!record(health, ['kind', 'sha', 'releaseRun', 'releaseAttempt', 'releasePublisher']) ||
      health.kind !== 'ready' || health.sha !== active.sha || health.releaseRun !== active.run ||
      health.releaseAttempt !== active.attempt || health.releasePublisher !== active.publisher)
    return hold('native_health_uncertain_or_mismatched');
  if (active.sha === context.main) return clear('reviewed_main_active');
  if (active.sha === context.candidate) return clear('same_candidate_active');

  const prior = observed.prior;
  if (record(prior, ['kind', 'complete', 'sha']) && prior.kind === 'none' &&
      prior.complete === true && prior.sha === active.sha)
    return clear('confirmed_no_associated_open_pr');
  if (!record(prior, ['kind', 'number', 'headRepo', 'baseRepo', 'baseRef', 'head',
                      'branchHead', 'branch', 'prState', 'draft', 'baseObservation',
                      'ancestry', 'author', 'review', 'threads', 'intent', 'tests']) ||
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

  const author = prior.author;
  if (!record(author, ['login', 'id', 'type']) || typeof author.login !== 'string' ||
      !author.login || !positive(author.id) || author.type !== 'User')
    return hold('approval_uncertain_or_mismatched');
  const review = prior.review;
  if (record(review, ['state', 'complete', 'head', 'authorId']) &&
      review.state === 'not-approved' && review.complete === true &&
      review.head === prior.head && review.authorId === author.id)
    return clear('confirmed_no_current_approval');
  // Future adapter must use the existing approvedHead/independentApproval
  // helpers, not trust a login or boolean alone. Cross-check stable current
  // designated decision and the distinct actual PR author.
  if (!record(review, ['state', 'id', 'head', 'reviewer', 'authorId', 'currentDecision',
                       'independent', 'permission']) || review.state !== 'approved' ||
      !positive(review.id) || review.head !== prior.head || review.authorId !== author.id ||
      review.currentDecision !== true || review.independent !== true || !role(review.permission) ||
      !record(review.reviewer, ['login', 'id', 'type']) ||
      typeof review.reviewer.login !== 'string' ||
      review.reviewer.login.toLowerCase() !== DESIGNATED_REVIEWER ||
      review.reviewer.id !== DESIGNATED_REVIEWER_ID || review.reviewer.type !== 'User' ||
      author.id === DESIGNATED_REVIEWER_ID || author.login.toLowerCase() === DESIGNATED_REVIEWER)
    return hold('approval_uncertain_or_mismatched');
  if (prior.threads === 'unresolved') return clear('confirmed_unresolved_review');
  if (prior.threads !== 'resolved') return hold('review_threads_unknown');

  const intent = prior.intent;
  if (record(intent, ['state', 'complete', 'head']) && intent.state === 'none' &&
      intent.complete === true && intent.head === prior.head)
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
  if (record(tests, ['state', 'complete', 'source', 'run', 'attempt', 'publisher']) &&
      ['failed','absent','confirmed-old-base'].includes(tests.state) && tests.complete === true &&
      tests.source === active.sha && tests.run === active.run && tests.attempt === active.attempt &&
      tests.publisher === active.publisher &&
      (tests.state !== 'confirmed-old-base' || active.publisher !== context.main))
    return clear('confirmed_no_current_test_proof');
  if (!record(tests, ['state', 'source', 'testSource', 'publisher', 'run', 'attempt',
                      'deployment', 'deploymentStatus', 'currentAttempt', 'candidatePassed',
                      'trustedPassed', 'protectedStatus']) ||
      tests.state !== 'passed' || tests.source !== active.sha ||
      tests.publisher !== active.publisher || tests.testSource !== active.publisher ||
      tests.run !== active.run || tests.attempt !== active.attempt ||
      tests.deployment !== active.deployment || tests.deploymentStatus !== active.status ||
      tests.currentAttempt !== true || tests.candidatePassed !== true || tests.trustedPassed !== true)
    return hold('test_proof_uncertain_or_mismatched');

  const status = tests.protectedStatus;
  // Status target identifies a run, not necessarily its attempt. A future
  // trusted adapter must prove latest status/current-attempt association
  // independently, not infer it from URL equality.
  if (!record(status, ['state', 'id', 'context', 'sha', 'run', 'attempt', 'target',
                       'currentAttemptVerified']) || !positive(status.id) ||
      status.context !== PROTECTED_CONTEXT || status.sha !== active.sha ||
      status.run !== active.run || status.attempt !== active.attempt ||
      status.target !== 'https://github.com/' + REPOSITORY + '/actions/runs/' + active.run ||
      status.currentAttemptVerified !== true ||
      !['success','pending','failed'].includes(status.state))
    return hold('protected_status_unknown_or_mismatched');
  if (tests.testSource !== context.main) return clear('confirmed_old_pinned_test_source');
  if (status.state === 'failed') return clear('confirmed_noneligible_status');
  // Genuine pending status after both real suites may briefly reserve.
  // Actual merge still requires successful native status and protections.

  return reserve('exact_approved_active_native_intent');
}

module.exports = { decideNativeReservation };
