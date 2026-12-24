// Scheduled-workflow watchdog (.github/workflows/monitor-scheduled-workflows.yml).
//
// Analyze CI Failure reports every ordinary failure of the watched scheduled
// workflows as cause issues. This watchdog covers only what that analysis cannot:
//   - backstop:   a scheduled run that failed to start or timed out, which the
//                 analyzer's workflow_run trigger does not admit;
//   - unanalyzed: a failed scheduled run with no analysis record, because its
//                 workflow_run event never produced a published analysis;
//   - reporting:  a failed Analyze CI Failure execution itself.
//
// Each kind has one issue per workflow file, found by a hidden body marker. Every
// newly observed run is one comment, deduplicated by a per-run marker. Issues are
// never closed or reopened automatically: a human closes one after triage, and a
// later occurrence starts a new issue that links the closed one (see
// tracking-issue.js recordRun). The reusable issue mechanics live in
// ./tracking-issue.js; this module owns markers, titles, bodies, comments and the
// run() orchestrator. The pure helpers are unit-tested; run() is integration-tested
// against an in-memory octokit fake.

'use strict';

const fs = require('node:fs');
const path = require('node:path');

const tracking = require('./tracking-issue.js');

const AUTOMATION_BROKEN_LABEL = 'automation-broken';

// First line of every managed issue body. Used to map an issue back to the
// workflow it tracks without relying on the (eventually-consistent) Search API.
//   <!-- automation-broken:generate-api-diffs.yml -->              (backstop, reporting)
//   <!-- automation-broken:generate-api-diffs.yml:unanalyzed -->   (unanalyzed)
// Issues filed before titles carried a workflow tag use the same markers, so they
// still match.
const MARKER_PREFIX = 'automation-broken:';

// The analyzer's workflow_run trigger admits `failure` only. These two conclusions
// mean the scheduled run never reached a state the analyzer can diagnose.
// `cancelled` is excluded: operator cancellation and concurrency-superseded runs
// are not workflow defects.
const BACKSTOP_CONCLUSIONS = new Set(['startup_failure', 'timed_out']);

// Every unsuccessful conclusion of the analyzer itself is reported; nothing else
// would notice it.
const REPORTING_CONCLUSIONS = new Set(['failure', 'timed_out', 'startup_failure']);

const WORKFLOW_RUN_PAGE_SIZE = 100;
// The watchdog runs every two hours. Look back three hours so ordinary GitHub
// schedule/queue delay cannot create a gap where a completed run is never seen.
const POLLING_WINDOW_MS = 3 * 60 * 60 * 1000;

// The analyzer records every published scheduled run on its history branch as
// runs/<run-id>.json, so a failed source run without that record after a grace
// period was never analyzed. The grace period covers analyzer queueing, Outerloop's
// automatic rerun attempts (which move updated_at forward) and paced batch
// publication; the checked slice is as wide as the polling window so the two-hourly
// schedule overlaps it.
const ANALYSIS_HISTORY_BRANCH = 'memory/ci-failure-analysis';
const ANALYSIS_GRACE_MS = 6 * 60 * 60 * 1000;

const DOCS_LINK = 'See [docs/ci/monitor-scheduled-workflows.md](../../blob/main/docs/ci/monitor-scheduled-workflows.md).';

function buildMarker(workflowFile) {
    return `<!-- ${MARKER_PREFIX}${workflowFile} -->`;
}

function buildUnanalyzedMarker(workflowFile) {
    return `<!-- ${MARKER_PREFIX}${workflowFile}:unanalyzed -->`;
}

// Parses the watch-list config (the parsed JSON object) and returns the entries
// that are enabled (missing `enabled` defaults to enabled). Disabled entries are
// dropped so an operator can stop watching a workflow by flipping one flag.
function selectEnabled(config) {
    const watched = Array.isArray(config?.watched) ? config.watched : [];
    return watched.filter(entry => entry && typeof entry.file === 'string' && entry.enabled !== false);
}

// kind: 'backstop' | 'unanalyzed' | 'reporting'. The bracketed tag names the
// workflow, matching the tag Analyze CI Failure puts on that workflow's cause issues.
function buildIssueTitle({ kind, titleTag, displayName }) {
    switch (kind) {
        case 'backstop':
            return `[${titleTag}] Scheduled workflow did not complete: ${displayName}`;
        case 'unanalyzed':
            return `[${titleTag}] Failed scheduled runs were not analyzed: ${displayName}`;
        case 'reporting':
            return `[${titleTag}] Reporting workflow failing`;
        default:
            throw new Error(`Unknown issue kind '${kind}'.`);
    }
}

// Static issue body written once at filing; each run is a comment. previousIssue
// is the newest closed issue for the same marker, when this issue replaces one.
function buildIssueBody({ kind, marker, displayName, workflowFile, previousIssue = null }) {
    const workflow = `**${displayName}** ([\`${workflowFile}\`](../../actions/workflows/${workflowFile}))`;
    const lead = {
        backstop: `Workflow: ${workflow}\nBranch: \`main\`\n\nA scheduled run failed to start or timed out, so Analyze CI Failure could not diagnose it. Ordinary failures of this workflow are reported as cause issues by Analyze CI Failure.`,
        unanalyzed: `Workflow: ${workflow}\nBranch: \`main\`\n\nA failed scheduled run has no Analyze CI Failure record, so its failure was not reported as a cause issue. Analyze the run manually (workflow_dispatch of Analyze CI Failure with its run ID) and check why the analyzer did not run or publish.`,
        reporting: `Workflow: ${workflow}\nSource branch: \`main\`\n\nThe reporting workflow failed. Inspect its collection, analysis, completion and publication logs for the source run and retained diagnostics.`,
    }[kind];
    if (lead === undefined) {
        throw new Error(`Unknown issue kind '${kind}'.`);
    }

    const note = [
        'Filed by the scheduled-workflow watchdog. Each failing run is added as a',
        'comment below. Close this issue manually once the cause is understood; a later',
        'failure starts a new issue that links this one.',
        DOCS_LINK,
    ];
    if (previousIssue !== null && previousIssue !== undefined) {
        note.push('', `Previous issue: #${previousIssue.number}`);
    }

    return tracking.buildBody({ marker, lead, note });
}

// Comment recorded per newly observed run.
function formatComment({ kind, runUrl, runNumber, sha, conclusion }) {
    const runLink = runUrl ? `[run #${runNumber ?? '?'}](${runUrl})` : `run #${runNumber ?? '?'}`;
    const shaPart = sha ? ` (commit \`${String(sha).slice(0, 8)}\`)` : '';

    return kind === 'unanalyzed'
        ? `The scheduled ${runLink}${shaPart} failed, but Analyze CI Failure has no record of it.`
        : `The ${kind === 'reporting' ? 'reporting' : 'scheduled'} run concluded \`${conclusion}\` in ${runLink}${shaPart}.`;
}

function getRunTimestamp(run) {
    const value = run?.updated_at ?? run?.run_started_at ?? run?.created_at;
    if (typeof value !== 'string') {
        return null;
    }

    const timestamp = Date.parse(value);
    return Number.isNaN(timestamp) ? null : timestamp;
}

function selectRunsForPollingWindow(runs, { now = new Date(), pollingWindowMs = POLLING_WINDOW_MS } = {}) {
    const nowTimestamp = now.getTime();
    const cutoff = nowTimestamp - pollingWindowMs;
    return (runs ?? [])
        .filter(run => {
            const timestamp = getRunTimestamp(run);
            return timestamp !== null && timestamp >= cutoff && timestamp <= nowTimestamp;
        })
        .sort((left, right) => getRunTimestamp(left) - getRunTimestamp(right));
}

// Failed runs that completed between grace + window and grace ago, oldest first.
function selectRunsDueForAnalysisCheck(runs, { now = new Date(), graceMs = ANALYSIS_GRACE_MS, pollingWindowMs = POLLING_WINDOW_MS } = {}) {
    const dueBefore = new Date(now.getTime() - graceMs);
    return selectRunsForPollingWindow(runs, { now: dueBefore, pollingWindowMs })
        .filter(run => normalizeConclusion(run.conclusion) === 'failure');
}

function normalizeConclusion(conclusion) {
    return typeof conclusion === 'string' ? conclusion.toLowerCase() : null;
}

// The analyzer entry is the only workflow_run entry; every other entry is a
// scheduled workflow that Analyze CI Failure diagnoses.
function isReportingEntry(entry) {
    return entry.event === 'workflow_run';
}

// Returns the kind of issue to record for a completed run of this entry, or null.
function classifyRun(entry, conclusion) {
    const normalized = normalizeConclusion(conclusion);
    if (isReportingEntry(entry)) {
        return REPORTING_CONCLUSIONS.has(normalized) ? 'reporting' : null;
    }

    return BACKSTOP_CONCLUSIONS.has(normalized) ? 'backstop' : null;
}

// The Contents API returns a base64 file, e.g. runs/41.json with {"run_attempt":2}.
// Missing or stale records are actionable; unreadable records are not proof of absence.
async function hasAnalysisRecord(github, owner, repo, sourceRun, core) {
    const { id, run_attempt: attempt } = sourceRun;
    try {
        const { data } = await github.rest.repos.getContent({ owner, repo, path: `runs/${id}.json`, ref: ANALYSIS_HISTORY_BRANCH });
        if (data?.encoding !== 'base64' || typeof data.content !== 'string') {
            throw new Error('Expected a base64 history file');
        }
        const record = JSON.parse(Buffer.from(data.content, 'base64').toString('utf8'));
        if (!Number.isSafeInteger(attempt) || attempt < 1 || !Number.isSafeInteger(record?.run_attempt) || record.run_attempt < 1) {
            throw new Error('Expected positive attempt numbers in the workflow run and history record');
        }
        return record.run_attempt === attempt;
    } catch (error) {
        if (error?.status === 404) {
            return false;
        }
        core.warning(`Could not read the analysis record for run ${id}: ${error?.message ?? error}`);
        return null;
    }
}

function formatIssueReference(issue) {
    return issue?.dryRunPlaceholder ? 'the new issue' : `issue #${issue.number}`;
}

// Orchestrator. Reads the watch list next to this file, polls each workflow's
// recently completed runs, and records backstop, unanalyzed and reporting
// occurrences. dryRun logs intended actions without mutating GitHub.
async function run({ github, context, core, dryRun = false, now = new Date() }) {
    const { owner, repo } = context.repo;
    const label = AUTOMATION_BROKEN_LABEL;
    const log = msg => core.info(`${dryRun ? '[dry-run] ' : ''}${msg}`);

    // Resolve the config next to this file so the read is independent of cwd.
    const configPath = path.join(__dirname, 'monitor-scheduled-workflows.config.json');
    const config = JSON.parse(fs.readFileSync(configPath, 'utf8'));
    const watched = selectEnabled(config);
    core.info(`Watching ${watched.length} workflow(s) from ${path.basename(configPath)}.`);

    if (dryRun) {
        log(`would ENSURE label '${label}' exists`);
    } else {
        await tracking.ensureLabel(github, owner, repo, {
            name: label, color: 'B60205', description: 'A scheduled/automation workflow is failing',
        });
    }

    // List once (all states) and reuse across watched workflows. Closed issues are
    // needed to skip already-recorded runs and to link a new issue to its predecessor.
    const issues = await tracking.listIssuesByLabel(github, owner, repo, label);
    const record = occurrence => recordOccurrence({ github, context, core, dryRun, log, issues, label, ...occurrence });

    for (const wf of watched) {
        let completedRuns;
        try {
            // Scheduled entries list only `schedule` runs: watched workflows commonly
            // also have workflow_dispatch (and some a push: trigger), and a manual run
            // is followed up by whoever started it. The analyzer entry lists its
            // workflow_run executions. This watchdog is not analyzed itself.
            const runs = await github.rest.actions.listWorkflowRuns({
                owner, repo, workflow_id: wf.file, branch: 'main', event: wf.event ?? 'schedule', status: 'completed', per_page: WORKFLOW_RUN_PAGE_SIZE,
            });
            completedRuns = runs.data.workflow_runs ?? [];
        } catch (error) {
            core.warning(`Could not list runs for ${wf.file}: ${error.message}`);
            continue;
        }

        for (const latest of selectRunsForPollingWindow(completedRuns, { now })) {
            const kind = classifyRun(wf, latest.conclusion);
            core.info(`${wf.file}: run=${latest.id ?? '?'} conclusion=${latest.conclusion ?? 'none'} -> ${kind ?? 'noop'}`);
            if (kind !== null) {
                await record({ wf, kind, sourceRun: latest, marker: buildMarker(wf.file) });
            }
        }

        if (isReportingEntry(wf)) {
            continue;
        }

        for (const sourceRun of selectRunsDueForAnalysisCheck(completedRuns, { now })) {
            if (await hasAnalysisRecord(github, owner, repo, sourceRun, core) !== false) {
                continue;
            }

            core.info(`${wf.file}: failed run=${sourceRun.id} attempt=${sourceRun.run_attempt} has no matching analysis record -> unanalyzed`);
            await record({ wf, kind: 'unanalyzed', sourceRun, marker: buildUnanalyzedMarker(wf.file) });
        }
    }
}

async function recordOccurrence({ github, context, core, dryRun, log, issues, label, wf, kind, sourceRun, marker }) {
    const { owner, repo } = context.repo;
    const issueLabels = [...new Set([label, ...(wf.labels ?? [])])];
    const title = buildIssueTitle({ kind, titleTag: wf.titleTag, displayName: wf.name });
    const runId = kind === 'unanalyzed' && sourceRun.run_attempt > 1
        ? `${sourceRun.id}/attempts/${sourceRun.run_attempt}` : sourceRun.id;
    const buildBody = previousIssue => buildIssueBody({ kind, marker, displayName: wf.name, workflowFile: wf.file, previousIssue });
    const comment = formatComment({
        kind, runUrl: runId === sourceRun.id ? sourceRun.html_url : `${sourceRun.html_url}/attempts/${sourceRun.run_attempt}`,
        runNumber: sourceRun.run_number, sha: sourceRun.head_sha, conclusion: sourceRun.conclusion,
    });

    if (dryRun) {
        const open = tracking.findOpenIssueForMarker(issues, marker);
        const latest = open ?? tracking.findLatestIssueForMarker(issues, marker);
        const recorded = await tracking.findRunReceipt(github, owner, repo, issues, marker, runId);
        if (recorded !== null) {
            core.info(`Run ${runId} already recorded in #${recorded.number}; skipping duplicate comment.`);
            return;
        }

        if (open === null) {
            log(`would CREATE '${title}' for run ${sourceRun.id}${latest ? ` (previous ${formatIssueReference(latest)})` : ''}`);
            issues.push({ number: 0, body: buildBody(latest), labels: issueLabels, state: 'open', dryRunPlaceholder: true });
        } else {
            log(`would RECORD run ${sourceRun.id} for ${wf.file} on ${formatIssueReference(open)}`);
        }
        return;
    }

    const result = await tracking.recordRun(github, context, core, {
        label, labels: issueLabels, marker, title, runId, buildBody, comment, issues,
    });
    if (result.created) {
        issues.push({ number: result.number, body: buildBody(null), labels: issueLabels, state: 'open' });
    }
    if (!result.skipped) {
        core.info(`${result.created ? 'Filed' : 'Updated'} #${result.number} for ${wf.file} (${kind})`);
    }
}

module.exports = {
    AUTOMATION_BROKEN_LABEL,
    MARKER_PREFIX,
    BACKSTOP_CONCLUSIONS,
    REPORTING_CONCLUSIONS,
    ANALYSIS_GRACE_MS,
    buildMarker,
    buildUnanalyzedMarker,
    buildIssueTitle,
    selectEnabled,
    buildIssueBody,
    formatComment,
    classifyRun,
    selectRunsForPollingWindow,
    selectRunsDueForAnalysisCheck,
    run,
};
