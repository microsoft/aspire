// Generic helpers for "tracking issues": a single deduplicated GitHub issue per
// subject, identified by a hidden HTML-comment marker, whose failures accrue as
// one comment per event (a failed run, a broken build, ...). The issue body is a
// fixed description written once at creation; every subsequent failure is a new
// comment. The comment both fires @notifications and — via a hidden per-run
// marker — is the dedup key, so there is no body rewriting and no ordering window.
//
// This module owns the reusable *mechanics* — marker-based dedup lookup, the
// per-run comment-recording loop, and the octokit primitives to
// create/comment on an issue. Callers own the *content and policy*: they build
// the marker text, title, body, comments, and labels, and decide what action to
// take. Nothing here is specific to any repository, label, workflow, or product —
// keep it that way.
//
// Its only consumer is the scheduled-workflow watchdog
// (monitor-scheduled-workflows.js). The pure helpers (no network) are unit-tested
// via tests/Infrastructure.Tests/WorkflowScripts/TrackingIssueTests.cs; the octokit
// primitives and recordRun are exercised by the watchdog's integration tests.

'use strict';

// ---------------------------------------------------------------------------
// Pure: marker mechanics
// ---------------------------------------------------------------------------

// Returns the oldest issue (lowest number) whose body carries the marker.
// "Oldest wins" gives a deterministic canonical issue. Concurrent double-filing is
// already unlikely — most consumer workflows serialize via a `concurrency` group,
// and the rest only file on their (infrequent) scheduled run — but if a duplicate
// is ever filed (e.g. one created manually) the older one stays canonical and the
// duplicate has to be closed by hand.
function findIssueForMarker(issues, marker) {
    const matches = (issues ?? []).filter(
        issue => typeof issue?.body === 'string' && issue.body.includes(marker));
    if (matches.length === 0) {
        return null;
    }

    return matches.reduce((oldest, issue) => (issue.number < oldest.number ? issue : oldest));
}

// Returns the newest issue (highest number) whose body carries the marker. A closed
// subject's newest issue is the one a fresh issue links back to.
function findLatestIssueForMarker(issues, marker) {
    const matches = (issues ?? []).filter(
        issue => typeof issue?.body === 'string' && issue.body.includes(marker));
    if (matches.length === 0) {
        return null;
    }

    return matches.reduce((newest, issue) => (issue.number > newest.number ? issue : newest));
}

function findOpenIssueForMarker(issues, marker) {
    return findIssueForMarker((issues ?? []).filter(issue => issue?.state === undefined || issue.state === 'open'), marker);
}

// Hidden marker embedded in each failure comment, e.g.
//   <!-- run:12345678 -->
// `runId` is stable across re-runs of the same run, so this is the dedup key that
// stops a poller (or a re-run) from posting a second comment for a run already
// recorded. Kept in an HTML comment so it never renders in the issue thread.
function runMarker(runId) {
    return `<!-- run:${runId} -->`;
}

// Builds a standard tracking-issue body: the hidden marker, a one-line lead, then
// a short explanatory note (closing policy + docs link). Consumers supply only the
// parts that differ; the skeleton (marker placement, spacing) is shared so every
// tracking issue reads the same. The body is static: failures are recorded as
// comments, not appended here.
function buildBody({ marker, lead, note }) {
    return [
        marker,
        '',
        lead,
        '',
        ...note,
        '',
    ].join('\n');
}

// ---------------------------------------------------------------------------
// Octokit primitives (network). Thin wrappers; no policy.
// ---------------------------------------------------------------------------

// Idempotently ensures a label exists. A 422 means it already exists.
async function ensureLabel(github, owner, repo, { name, color, description }) {
    try {
        await github.rest.issues.createLabel({ owner, repo, name, color, description });
    } catch (error) {
        if (error.status !== 422) {
            throw error;
        }
    }
}

// Lists issues carrying a label. Uses the (strongly-consistent) list
// API rather than Search, whose eventual-consistency window would let
// near-simultaneous pollers each see "0 hits" and file duplicates.
async function listIssuesByLabel(github, owner, repo, label, { state = 'all' } = {}) {
    const items = await github.paginate(github.rest.issues.listForRepo, {
        owner, repo, labels: label, state, per_page: 100,
    });
    // listForRepo returns pull requests too (they are issues in the REST model).
    // Exclude them so a labeled PR whose body happens to carry a tracking marker is
    // never mistaken for the managed issue and then commented/closed in its place.
    return items.filter(item => !item.pull_request);
}

async function createIssue(github, owner, repo, { title, body, labels }) {
    const created = await github.rest.issues.create({ owner, repo, title, body, labels });
    return created.data;
}

async function addComment(github, owner, repo, issueNumber, body) {
    await github.rest.issues.createComment({ owner, repo, issue_number: issueNumber, body });
}

// True when a comment carrying `marker` already exists on the issue. The marker is
// the hidden per-run token (see runMarker); scanning comments — never collapsed or
// truncated — reliably detects "already recorded this exact run".
async function hasCommentForRun(github, owner, repo, issueNumber, marker) {
    const comments = await github.paginate(github.rest.issues.listComments, {
        owner, repo, issue_number: issueNumber, per_page: 100,
    });
    return comments.some(comment => typeof comment?.body === 'string' && comment.body.includes(marker));
}

async function findRunReceipt(github, owner, repo, issues, marker, runId) {
    const receipt = runMarker(runId);
    for (const issue of issues) {
        if (!issue?.dryRunPlaceholder && typeof issue?.body === 'string' && issue.body.includes(marker) &&
            await hasCommentForRun(github, owner, repo, issue.number, receipt)) {
            return issue;
        }
    }
    return null;
}

// ---------------------------------------------------------------------------
// Orchestration: find-or-create the tracking issue, then record this run as a
// comment unless it is already recorded. This is the one place the dedup contract
// lives, so every consumer shares identical semantics.
// ---------------------------------------------------------------------------

// Options:
//   label       - the lookup label; the issue is found and (by default) filed with it.
//   labels      - full label set for a newly-filed issue (defaults to [label]).
//   marker      - per-subject body marker used to find the canonical issue.
//   title       - title for a newly-filed issue.
//   runId       - stable run identifier; the dedup key (see runMarker).
//   buildBody   - (previousIssue | null) => string, the static body for a fresh issue.
//   comment     - the failure comment text; the run marker is appended to it.
//   issues      - optional pre-fetched all-state issue list (a multi-subject caller,
//                 e.g. the watchdog, lists once and reuses it across subjects).
//
// A closed issue is never reopened. Issues are closed by a human once the problem is
// understood, so a later failure starts a new issue that links the newest closed one
// (buildBody receives it). Reopening instead would undo that triage decision, and a
// subject that alternates between red and green would flap open and closed. A run
// already recorded on any episode is still skipped, so a poller that sees
// the same run again after the issue was closed does not file a new issue for it.
//
// Returns { number, created, previousNumber } when a comment was posted, or
// { number, skipped } when the run was already recorded.
async function recordRun(github, context, core, { label, labels, marker, title, runId, buildBody, comment, issues }) {
    const { owner, repo } = context.repo;
    const list = issues ?? await listIssuesByLabel(github, owner, repo, label);
    const open = findOpenIssueForMarker(list, marker);
    const latest = open ?? findLatestIssueForMarker(list, marker);
    const runComment = runMarker(runId);
    const commentBody = `${comment}\n\n${runComment}`;

    const recorded = await findRunReceipt(github, owner, repo, list, marker, runId);
    if (recorded !== null) {
        core.info(`Run ${runId} already recorded in #${recorded.number}; skipping duplicate comment.`);
        return { number: recorded.number, skipped: true };
    }

    if (open === null) {
        const created = await createIssue(github, owner, repo, { title, body: buildBody(latest), labels: labels ?? [label] });
        // A fresh issue has no comments, so the first failure is always posted
        // without a dedup check; the comment is what notifies subscribers.
        await addComment(github, owner, repo, created.number, commentBody);
        return { number: created.number, created: true, previousNumber: latest?.number ?? null };
    }

    await addComment(github, owner, repo, open.number, commentBody);
    return { number: open.number, created: false };
}

module.exports = {
    findIssueForMarker,
    findLatestIssueForMarker,
    findOpenIssueForMarker,
    runMarker,
    buildBody,
    ensureLabel,
    listIssuesByLabel,
    createIssue,
    addComment,
    findRunReceipt,
    recordRun,
};
