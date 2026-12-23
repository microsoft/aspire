// Red-branch CI reporter, used by ci.yml. Files/updates a single deduplicated issue
// when a push to a release branch (release/**) fails CI, and closes that issue
// again once later pushes to the same branch have been green several times in a
// row (see CLOSE_AFTER_SUCCESSES).
//
// `main` is deliberately not tracked here: the Analyze CI Failure workflow
// (analyze-ci-failure.md) already files one issue per distinct failure cause for
// main, and main is red often enough that a single per-branch issue closed and
// reopened on almost every push, which carried no signal. That analyzer does not
// run for release branches, so this reporter still owns them.
//
// Self-closing by design: ci.yml runs on every push, so green pushes are the most
// timely signal that the branch is no longer red — there is no need to wait for an
// external poll. The issue carries an autoClose:true stamp (see tracking-issue.js)
// that records the close policy on the issue itself.
//
// Per-branch keying: a red `release/13.3` and a red `release/13.4` are different
// problems, so the marker embeds the ref and each branch gets its own issue:
//   <!-- ci-failure:ci.yml:push:release/13.3 -->
//
// The reusable find-or-create + comment-dedup loop and the octokit primitives live
// in ./tracking-issue.js. The pure helpers here are unit-tested by
// tests/Infrastructure.Tests/WorkflowScripts/ReportCiFailureTests.cs; reportFailure()
// and resolveSuccess() are covered through report-ci-failure.integration.harness.js.

'use strict';

const tracking = require('./tracking-issue.js');

// All red-branch issues carry this label; it is also the lookup key used to narrow
// the strongly-consistent issue list before the marker filter. Shared with the
// scanner and the nightly-pipeline reporter — the per-branch marker keeps the
// issues from being managed by each other.
const AUTOMATION_BROKEN_LABEL = 'automation-broken';

// Per-branch dedup marker; the ref segment keeps each release branch distinct.
const MARKER_PREFIX = 'ci-failure:ci.yml:push:';

// Only refs under this prefix are tracked. `main` is owned by Analyze CI Failure.
const TRACKED_REF_PREFIX = 'release/';

// Consecutive green pushes required before the issue closes.
const CLOSE_AFTER_SUCCESSES = tracking.DEFAULT_CLOSE_AFTER_SUCCESSES;

// Hidden green-streak stamp kept in the issue body while the issue is open, e.g.
//   <!-- green-streak:2:123456789 -->
// = two consecutive green pushes since the latest recorded failure, the most recent
// being run 123456789. ci.yml has no other durable record of which runs were green
// in the CI_GREEN sense: a docs-only push also concludes `success` at the workflow
// level while skipping tests, so the streak cannot be rebuilt from the Actions run
// list. Body edits do not notify subscribers, so updating the stamp is silent. The
// run id makes a re-run of an already-counted green run a no-op. ci.yml serializes
// runs per ref (its concurrency group), so two trackers never race on one stamp.
const GREEN_STREAK_PATTERN = /\n?<!--\s*green-streak:(\d+):(\d+)\s*-->/;

function isTrackedRef(ref) {
    return typeof ref === 'string' && ref.startsWith(TRACKED_REF_PREFIX);
}

// Returns { count, runId } from the body's stamp, or { count: 0, runId: null } when
// the body has none (no green push counted since the latest failure).
function readGreenStreak(body) {
    const match = typeof body === 'string' ? GREEN_STREAK_PATTERN.exec(body) : null;
    return match === null
        ? { count: 0, runId: null }
        : { count: Number(match[1]), runId: match[2] };
}

// Returns the body with its stamp replaced by `count`/`runId`, or removed when
// `count` is 0. The stamp is appended on its own line at the end of the body.
function withGreenStreak(body, { count, runId }) {
    const stripped = String(body ?? '').replace(GREEN_STREAK_PATTERN, '');
    return count > 0
        ? `${stripped}\n<!-- green-streak:${count}:${runId} -->`
        : stripped;
}

function buildMarker(ref) {
    return `<!-- ${MARKER_PREFIX}${ref} -->`;
}

function buildIssueTitle(ref) {
    return `CI failing on \`${ref}\``;
}

// Builds the static issue body, stamped autoClose:true (a green push closes it).
// Each failed run is recorded as a comment (see reportFailure), so the body is a
// fixed description written once at filing.
function buildIssueBody({ marker, ref }) {
    return tracking.buildBody({
        marker,
        autoClose: true,
        lead: `CI (\`ci.yml\`) is failing on push to \`${ref}\`. The branch is red.`,
        note: [
            'Filed automatically when a push to this branch fails CI. Each failed run is',
            'recorded as a comment below. The issue is **closed automatically** once',
            `${CLOSE_AFTER_SUCCESSES} consecutive later pushes to the same branch pass CI.`,
            'See [docs/ci/ci-failure-issues.md](../../blob/main/docs/ci/ci-failure-issues.md).',
        ],
    });
}

// Comment recorded per failed run. Intentionally does NOT parse test results:
// a push can fail for non-test reasons (setup, build, a non-TRX job), so the
// comment links the run rather than asserting a failing-test list.
function formatComment({ run }) {
    const runLink = `[run #${run.runNumber ?? '?'}](${run.runUrl})`;
    const shaPart = run.sha ? ` (commit \`${String(run.sha).slice(0, 8)}\`)` : '';

    return `CI failed in ${runLink}${shaPart}.`;
}

// The branch under test, from github.ref_name (e.g. `main`, `release/13.3`).
function readRef() {
    const ref = process.env.REF;
    if (!ref) {
        throw new Error('REF env var is required (set it to github.ref_name).');
    }

    return ref;
}

function runContext(context) {
    const { owner, repo } = context.repo;

    return {
        runUrl: `https://github.com/${owner}/${repo}/actions/runs/${context.runId}`,
        runNumber: context.runNumber,
        sha: context.sha,
    };
}

// Files or updates the branch's CI-failure issue. Required env: REF.
async function reportFailure({ github, context, core }) {
    const ref = readRef();
    const { owner, repo } = context.repo;

    await tracking.ensureLabel(github, owner, repo, {
        name: AUTOMATION_BROKEN_LABEL, color: 'B60205',
        description: 'A scheduled/automation workflow is failing',
    });

    const marker = buildMarker(ref);
    const issues = await tracking.listIssuesByLabel(github, owner, repo, AUTOMATION_BROKEN_LABEL);
    const result = await tracking.recordRun(github, context, core, {
        label: AUTOMATION_BROKEN_LABEL,
        labels: [AUTOMATION_BROKEN_LABEL],
        marker,
        title: buildIssueTitle(ref),
        runId: context.runId,
        buildBody: () => buildIssueBody({ marker, ref }),
        comment: formatComment({ run: runContext(context) }),
        issues,
    });

    if (result.skipped) {
        return;
    }

    core.info(`${result.created ? 'Filed' : 'Updated'} #${result.number} for ci.yml on ${ref}`);

    // A new failure restarts the count: the issue closes only after
    // CLOSE_AFTER_SUCCESSES green pushes *since the latest failure*.
    const issue = issues.find(candidate => candidate.number === result.number);
    if (issue !== undefined && readGreenStreak(issue.body).count > 0) {
        await tracking.updateIssueBody(github, owner, repo, issue.number, withGreenStreak(issue.body, { count: 0 }));
    }
}

// Counts a green push toward closing the branch's issue, and closes it once
// CLOSE_AFTER_SUCCESSES consecutive green pushes have been seen since the latest
// recorded failure. Earlier green pushes only update the hidden streak stamp (no
// comment, no notification). A no-op when no issue is open for the branch.
// Required env: REF.
async function resolveSuccess({ github, context, core }) {
    const ref = readRef();
    const { owner, repo } = context.repo;

    const marker = buildMarker(ref);
    const open = await tracking.listOpenIssuesByLabel(github, owner, repo, AUTOMATION_BROKEN_LABEL);
    const issue = tracking.findOpenIssueForMarker(open, marker);

    if (issue === null) {
        core.info(`No open CI-failure issue for ${ref}; nothing to close.`);
        return;
    }

    const autoClose = tracking.readAutoClose(issue.body);
    if (autoClose !== true) {
        core.info(`CI-failure issue #${issue.number} for ${ref} does not opt into auto-close; leaving it open.`);
        return;
    }

    const streak = readGreenStreak(issue.body);
    if (streak.runId === String(context.runId)) {
        core.info(`Run ${context.runId} is already counted toward closing #${issue.number}; nothing to do.`);
        return;
    }

    const count = streak.count + 1;
    if (count < CLOSE_AFTER_SUCCESSES) {
        await tracking.updateIssueBody(github, owner, repo, issue.number, withGreenStreak(issue.body, { count, runId: context.runId }));
        core.info(`CI is green on ${ref} (${count}/${CLOSE_AFTER_SUCCESSES} consecutive); leaving #${issue.number} open.`);
        return;
    }

    const run = runContext(context);
    await tracking.closeIssue(github, owner, repo, issue.number);
    await tracking.addComment(github, owner, repo, issue.number,
        `CI has been green on \`${ref}\` for ${count} consecutive pushes (latest: [run #${run.runNumber}](${run.runUrl})). Closing automatically.`);
    core.info(`Closed #${issue.number} for ci.yml on ${ref}`);
}

// Single entry point for ci.yml's tracker job, which runs on every push
// (if: always()). Refs outside TRACKED_REF_PREFIX (that is, `main`) are a no-op.
// The workflow computes the aggregate CI result from
// needs.*.result and passes it in env:
//   CI_RED   = 'true' when any dependency failed (the branch is red).
//   CI_GREEN = 'true' when every dependency succeeded (the branch is green).
// A run that is neither (a skipped no-relevant-changes push, or a cancelled run)
// is a no-op: there is no CI signal, so an open issue is left untouched. CI_RED is
// checked first so a genuine failure is always reported even if env is malformed.
async function track({ github, context, core }) {
    const ref = readRef();
    if (!isTrackedRef(ref)) {
        core.info(`${ref} is not tracked by this reporter (only ${TRACKED_REF_PREFIX}**); Analyze CI Failure owns main.`);
        return;
    }

    if (process.env.CI_RED === 'true') {
        await reportFailure({ github, context, core });
        return;
    }

    if (process.env.CI_GREEN === 'true') {
        await resolveSuccess({ github, context, core });
        return;
    }

    core.info('CI run is neither cleanly red nor green (skipped or cancelled); nothing to do.');
}

module.exports = {
    AUTOMATION_BROKEN_LABEL,
    MARKER_PREFIX,
    TRACKED_REF_PREFIX,
    CLOSE_AFTER_SUCCESSES,
    isTrackedRef,
    readGreenStreak,
    withGreenStreak,
    buildMarker,
    buildIssueTitle,
    buildIssueBody,
    formatComment,
    reportFailure,
    resolveSuccess,
    track,
};
