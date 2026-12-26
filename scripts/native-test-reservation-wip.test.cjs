'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { decideNativeReservation: decide } = require('./native-test-reservation-wip.cjs');
const repo = 'niobium-nz/Niobium.Invoicing';
const main = 'a'.repeat(40), candidate = 'b'.repeat(40), active = 'c'.repeat(40);
const fresh = () => ({
  context: { repository: repo, candidate, main, observedMain: main, candidateCurrent: true },
  observed: {
    active: { kind:'success', sha:active, deployment:41, status:42, run:51, attempt:1,
      publisher:main, associationVerified:true },
    health: { kind:'ready', sha:active, releaseRun:51, releaseAttempt:1, releasePublisher:main },
    prior: {
      kind:'present', number:23, headRepo:repo, baseRepo:repo, baseRef:'main',
      head:active, branchHead:active, branch:'feature/fictional-prior', prState:'open',
      draft:false, baseObservation:main, ancestry:'ahead',
      author: { login:'fictional-author', id:71, type:'User' },
      review: { state:'approved', id:72, head:active,
        reviewer:{login:'5he11',id:965517,type:'User'}, authorId:71, currentDecision:true,
        independent:true, permission:'write' },
      threads:'resolved', intent: { state:'enabled', head:active, method:'squash', actorAuthorized:true },
      tests: { state:'passed', source:active, testSource:main, publisher:main, run:51, attempt:1,
        deployment:41, deploymentStatus:42, currentAttempt:true, candidatePassed:true, trustedPassed:true,
        protectedStatus:{state:'success',id:73,context:'Test deployment verified',sha:active,run:51,attempt:1,
          target:'https://github.com/'+repo+'/actions/runs/51',currentAttemptVerified:true} },
    },
  },
});
const cases = [
  ['exact approved current active native merge intent reserves', 'reserve', 'exact_approved_active_native_intent', f=>{}],
  ['known pending protected status after complete exact tests reserves (never merges)', 'reserve','exact_approved_active_native_intent', f=>f.observed.prior.tests.protectedStatus.state='pending'],
  ['wrong repository holds','hold','candidate_context',f=>f.context.repository='fictional/other'],
  ['main advanced during source verification holds','hold','candidate_context',f=>f.context.observedMain='d'.repeat(40)],
  ['unknown candidate currentness holds','hold','candidate_context',f=>f.context.candidateCurrent=undefined],
  ['complete true native negative clears','clear','confirmed_no_active_deployment',f=>f.observed.active={kind:'none',complete:true,main}],
  ['unverified empty deployment scan holds','hold','native_deployment_unknown',f=>f.observed.active={kind:'none',complete:false,main}],
  ['pending deployment holds','hold','native_deployment_unknown',f=>f.observed.active={kind:'pending'}],
  ['unknown/partial deployment observation holds','hold','native_deployment_unknown',f=>f.observed.active={kind:'unknown'}],
  ['native success and unavailable canonical health holds','hold','native_health_uncertain_or_mismatched',f=>f.observed.health={kind:'unknown'}],
  ['native success and mismatched health holds','hold','native_health_uncertain_or_mismatched',f=>f.observed.health.sha=main],
  ['reviewed main active clears without reservation','clear','reviewed_main_active',f=>{f.observed.active.sha=main;f.observed.health.sha=main}],
  ['same candidate active clears only reservation','clear','same_candidate_active',f=>{f.observed.active.sha=candidate;f.observed.health.sha=candidate}],
  ['confirmed no associated current PR clears','clear','confirmed_no_associated_open_pr',f=>f.observed.prior={kind:'none',complete:true,sha:active}],
  ['incomplete associated PR search holds','hold','associated_pr_unknown_or_inconsistent',f=>f.observed.prior={kind:'none',complete:false,sha:active}],
  ['association contradicts active identity holds','hold','associated_pr_unknown_or_inconsistent',f=>f.observed.prior.head=candidate],
  ['checked prior moved branch clears','clear','confirmed_stale_or_ineligible_pr',f=>f.observed.prior.branchHead=candidate],
  ['confirmed prior closed clears','clear','confirmed_stale_or_ineligible_pr',f=>f.observed.prior.prState='closed'],
  ['confirmed draft clears','clear','confirmed_stale_or_ineligible_pr',f=>f.observed.prior.draft=true],
  ['confirmed old or diverged base clears','clear','confirmed_stale_base',f=>f.observed.prior.ancestry='behind'],
  ['contradictory identical comparison for distinct commit holds','hold','candidate_ancestry_unknown',f=>f.observed.prior.ancestry='identical'],
  ['unavailable ancestry holds','hold','candidate_ancestry_unknown',f=>f.observed.prior.ancestry='unknown'],
  ['fresh unapproved PR is not reserved','clear','confirmed_no_current_approval',f=>f.observed.prior.review={state:'not-approved',complete:true,head:active,authorId:71}],
  ['review retrieval unavailable holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review={state:'unknown'}],
  ['different or unauthorized reviewer cannot reserve','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.reviewer.login='not-designated'],
  ['review head drift holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.head=candidate],
  ['resolved review state missing holds','hold','review_threads_unknown',f=>f.observed.prior.threads='unknown'],
  ['confirmed unresolved review no reserved slot','clear','confirmed_unresolved_review',f=>f.observed.prior.threads='unresolved'],
  ['confirmed absent native merge intention clears','clear','confirmed_no_native_merge_intent',f=>f.observed.prior.intent={state:'none',complete:true,head:active}],
  ['native auto-merge object without exact binding holds','hold','native_intent_uncertain_or_mismatched',f=>delete f.observed.prior.intent.head],
  ['stale selection cannot be silently rebound','hold','native_intent_uncertain_or_mismatched',f=>f.observed.prior.intent.head=candidate],
  ['unqualified selector authority holds','hold','native_intent_uncertain_or_mismatched',f=>f.observed.prior.intent.actorAuthorized=false],
  ['wrong native merge method holds','hold','native_intent_uncertain_or_mismatched',f=>f.observed.prior.intent.method='merge'],
  ['confirmed failed tests do not reserve','clear','confirmed_no_current_test_proof',f=>f.observed.prior.tests={state:'failed',complete:true,source:active,run:51,attempt:1,publisher:main}],
  ['unavailable actual test proof holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests={state:'unknown'}],
  ['old pinned reviewed-main observed clears','clear','confirmed_old_pinned_test_source',f=>{f.observed.prior.tests.testSource='d'.repeat(40);f.observed.prior.tests.publisher=f.observed.prior.tests.testSource;f.observed.active.publisher=f.observed.prior.tests.publisher;f.observed.health.releasePublisher=f.observed.prior.tests.publisher}],
  ['mismatched publisher/source proof holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.publisher=candidate],
  ['wrong release source proof holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.source=candidate],
  ['superseded exact attempt uncertainty holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.currentAttempt=false],
  ['incomplete trusted suite holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.trustedPassed=false],
  ['confirmed failed protected status clears','clear','confirmed_noneligible_status',f=>f.observed.prior.tests.protectedStatus.state='failed'],
  ['unknown protected status holds','hold','protected_status_unknown_or_mismatched',f=>f.observed.prior.tests.protectedStatus.state='unknown'],
  ['same SHA native release association unverified holds','hold','native_deployment_unknown',f=>f.observed.active.associationVerified=false],
  ['same SHA native release missing run holds','hold','native_deployment_unknown',f=>delete f.observed.active.run],
  ['same SHA health from a different run holds','hold','native_health_uncertain_or_mismatched',f=>f.observed.health.releaseRun=52],
  ['same SHA health from another attempt holds','hold','native_health_uncertain_or_mismatched',f=>f.observed.health.releaseAttempt=2],
  ['same SHA health from another publisher holds','hold','native_health_uncertain_or_mismatched',f=>f.observed.health.releasePublisher=candidate],
  ['complete absence on different main cannot clear','hold','native_deployment_unknown',f=>f.observed.active={kind:'none',complete:true,main:candidate}],
  ['complete no associated PR for different SHA cannot clear','hold','associated_pr_unknown_or_inconsistent',f=>f.observed.prior={kind:'none',complete:true,sha:candidate}],
  ['reviewer login with another stable ID holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.reviewer.id=999],
  ['review by app instead of User holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.reviewer.type='Bot'],
  ['stale review decision holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.currentDecision=false],
  ['invalid review identity holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.id=0],
  ['same stable author/reviewer identity holds','hold','approval_uncertain_or_mismatched',f=>{f.observed.prior.author.id=965517;f.observed.prior.review.authorId=965517}],
  ['same reviewer login author holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.author.login='5HE11'],
  ['review bound to wrong author holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review.authorId=99],
  ['negative review for wrong source holds','hold','approval_uncertain_or_mismatched',f=>f.observed.prior.review={state:'not-approved',complete:true,head:candidate,authorId:71}],
  ['negative merge intent for wrong source holds','hold','native_intent_uncertain_or_mismatched',f=>f.observed.prior.intent={state:'none',complete:true,head:candidate}],
  ['same SHA tests from different native run holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.run=52],
  ['same SHA tests from different native attempt holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.attempt=2],
  ['proof on different active deployment holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.deployment=44],
  ['proof on different active native status holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests.deploymentStatus=44],
  ['negative proof for different release attempt holds','hold','test_proof_uncertain_or_mismatched',f=>f.observed.prior.tests={state:'failed',complete:true,source:active,run:51,attempt:2,publisher:main}],
  ['protected status wrong run holds','hold','protected_status_unknown_or_mismatched',f=>f.observed.prior.tests.protectedStatus.run=52],
  ['protected status wrong attempt holds','hold','protected_status_unknown_or_mismatched',f=>f.observed.prior.tests.protectedStatus.attempt=2],
  ['pending status with unverified exact attempt holds','hold','protected_status_unknown_or_mismatched',f=>{f.observed.prior.tests.protectedStatus.state='pending';f.observed.prior.tests.protectedStatus.currentAttemptVerified=false}],
  ['protected status wrong native context holds','hold','protected_status_unknown_or_mismatched',f=>f.observed.prior.tests.protectedStatus.context='Wrong'],
  ['protected status wrong release holds','hold','protected_status_unknown_or_mismatched',f=>f.observed.prior.tests.protectedStatus.sha=candidate],
  ['protected status wrong exact target holds','hold','protected_status_unknown_or_mismatched',f=>f.observed.prior.tests.protectedStatus.target='https://github.com/'+repo+'/actions/runs/52'],
  ['protected status missing native status ID holds','hold','protected_status_unknown_or_mismatched',f=>delete f.observed.prior.tests.protectedStatus.id],
  ['unknown input properties refuse','hold','observation_shape',f=>f.observed.extra='fictional'],
];
for (const [name, action, reason, alter] of cases) {
  test(name, () => {
    const f = fresh();
    alter(f);
    const before = JSON.stringify(f);
    const result = decide(f.context, f.observed);
    assert.deepEqual(result, { action, reason });
    assert.ok(Object.isFrozen(result));
    assert.equal(JSON.stringify(f), before);
    assert.ok(!JSON.stringify(result).includes(active));
    assert.ok(!JSON.stringify(result).includes(repo));
  });
}
