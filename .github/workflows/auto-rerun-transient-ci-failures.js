// Dispatch CI rerun analysis and execution to the appropriate policy.
// The workflow keeps these phases in separate jobs to give analysis a read-only
// GITHUB_TOKEN. Permissions cannot be conditional or escalated between steps:
// https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idpermissions
//
// PR/manual analysis currently enables force mode: no classification, an open PR,
// and at most three automatic retries. Main never uses force mode: every real
// failure must match its narrow allowlist, with at most one retry of current main.
// When CI_PR_ANALYSIS_MODE is 'enforce' and the Analyze CI Failure workflow was
// dispatched, automatic PR retries belong to that workflow and this dispatcher
// skips automatic PR runs. If the dispatch failed, this dispatcher keeps them.
// When that workflow cannot publish a decision it dispatches this workflow with
// expected_run_attempt, which makes the dispatch behave as an automatic retry.
const pullRequest = require('./auto-rerun/rerun-pull-request.js');
const main = require('./auto-rerun/rerun-main.js');
const common = require('./auto-rerun/common.js');

function selectPolicy({ eventName, owner, repo, workflowRun }) {
    if (owner !== 'microsoft' || !workflowRun || (workflowRun.name && workflowRun.name !== 'CI')) {
        return null;
    }

    // Manual dispatch retains the PR-associated policy, even when a supplied failed
    // run originated from a push. It must not enable the automatic current-main policy.
    if (eventName === 'workflow_dispatch' &&
        workflowRun.status === 'completed' &&
        workflowRun.conclusion === 'failure') {
        return 'pull-request';
    }

    if (eventName !== 'workflow_run' || workflowRun.conclusion !== 'failure') {
        return null;
    }

    if (workflowRun.event === 'pull_request') {
        return 'pull-request';
    }

    if (repo === 'aspire' && workflowRun.event === 'push' && workflowRun.head_branch === 'main') {
        return 'main';
    }

    return null;
}

async function analyze({ github, core, context, runId, expectedRunAttempt, dryRun, forceRerunAll, pullRequestAnalysisMode, pullRequestAnalysisDispatchResult, workspace, token }) {
    const { owner, repo } = context.repo;
    // The Analyze CI Failure fallback supplies the attempt it validated. Such a dispatch is an automatic retry, not
    // an explicit manual request, so it keeps the automatic attempt cap and current-PR-head checks.
    const automaticFallbackAttempt = context.eventName === 'workflow_dispatch'
        ? parseExpectedRunAttempt(expectedRunAttempt)
        : null;
    const requestedRunId = context.eventName === 'workflow_dispatch' ? parseRunId(runId) : null;
    const workflowRun = requestedRunId !== null
        ? (await github.rest.actions.getWorkflowRun({ owner, repo, run_id: requestedRunId })).data
        : context.payload.workflow_run;
    // The requested ID stays a decimal string so IDs above Number.MAX_SAFE_INTEGER reach the API unchanged. Octokit
    // parses the response with JSON.parse, which rounds such IDs, and the rerun path acts on workflowRun.id, so a
    // mismatch would retry a different run than the one requested.
    if (requestedRunId !== null && String(workflowRun.id) !== requestedRunId) {
        const message = `The fetched run ID ${workflowRun.id} does not exactly match the requested run ${requestedRunId}. No jobs were rerun.`;
        core.setFailed(message);
        await common.writeRerunOutcomeSummary({
            summary: core.summary,
            sourceRunUrl: workflowRun.html_url,
            sourceRunAttempt: workflowRun.run_attempt,
            message,
        });
        core.setOutput('rerun_execution_eligible', 'false');
        return;
    }
    const policy = selectPolicy({ ...context.repo, eventName: context.eventName, workflowRun });
    // In enforce mode, analyze-ci-failure decides automatic pull-request retries from its validated
    // analysis, so this workflow must not also rerun the same failure. That holds only once the analysis
    // was dispatched; otherwise nothing else would retry or explain the failure. Manual dispatch stays available.
    const analysisEnforced = policy === 'pull-request' &&
        context.eventName === 'workflow_run' &&
        String(pullRequestAnalysisMode).toLowerCase() === 'enforce';
    const handedOffToAnalysis = analysisEnforced && pullRequestAnalysisDispatchResult === 'success';
    // In enforce mode, dispatch-pr-analysis is skipped only past the automatic retry cap. This workflow's own
    // attempt cap then declines the retry, so only a dispatch that ran and did not succeed is unexpected.
    if (analysisEnforced && !handedOffToAnalysis && pullRequestAnalysisDispatchResult !== 'skipped') {
        core.warning(`The Analyze CI Failure workflow was not dispatched (result: ${pullRequestAnalysisDispatchResult || 'unknown'}). ` +
            'This workflow keeps ownership of the automatic pull-request retry.');
    }
    if (!policy || handedOffToAnalysis) {
        const message = handedOffToAnalysis
            ? 'Automatic pull-request retries are decided by the Analyze CI Failure workflow. No jobs were rerun.'
            : 'The source run is not a supported completed failed CI run. No jobs were rerun.';
        core.info(message);
        await common.writeRerunOutcomeSummary({
            summary: core.summary,
            sourceRunUrl: workflowRun.html_url,
            sourceRunAttempt: workflowRun.run_attempt,
            message,
        });
        core.setOutput('rerun_execution_eligible', 'false');
        return;
    }

    const automaticFallback = automaticFallbackAttempt !== null;
    if (automaticFallback && Number(workflowRun.run_attempt) !== automaticFallbackAttempt) {
        const message = `The workflow run advanced from attempt ${automaticFallbackAttempt} to attempt ${workflowRun.run_attempt}. No jobs were rerun.`;
        core.info(message);
        await common.writeRerunOutcomeSummary({
            summary: core.summary,
            sourceRunUrl: workflowRun.html_url,
            sourceRunAttempt: workflowRun.run_attempt,
            message,
        });
        core.setOutput('rerun_execution_eligible', 'false');
        return;
    }

    const options = {
        github, core, owner, repo, workflowRun, eventName: context.eventName,
        automaticFallback, dryRun, forceRerunAll, workspace, token,
    };
    const analysis = policy === 'main'
        ? await main.analyzeMainFailures(options)
        : await pullRequest.analyzePullRequestFailures(options);
    analysis.eventName = context.eventName;
    analysis.automaticFallback = automaticFallback;
    core.setOutput('analysis', JSON.stringify(analysis));
    core.setOutput('rerun_execution_eligible', String(analysis.executionEligible));
    return analysis;
}

async function execute({ github, core, context, analysis }) {
    const { owner, repo } = context.repo;
    const policy = selectPolicy({
        owner, repo, eventName: analysis.eventName, workflowRun: analysis.run,
    });
    if (!policy || policy !== analysis.policy || analysis.eventName !== context.eventName) {
        throw new Error('The analysis does not match a supported CI rerun policy.');
    }
    if (!analysis.executionEligible || analysis.dryRun) {
        core.info('The analyzed run is not eligible for execution. Skipping.');
        return;
    }

    const options = {
        github, owner, repo, summary: core.summary,
        log: message => core.info(message),
        sourceRunId: analysis.run.id,
        sourceRunUrl: analysis.run.html_url,
        sourceRunAttempt: analysis.run.run_attempt,
        sourceHeadSha: analysis.run.head_sha,
        retryableJobs: analysis.retryableJobs,
    };
    if (policy === 'main') {
        const state = await main.rerunMainFailures({
            ...options,
            maxRunAttempt: main.mainMaxRunAttempt,
        });
        core.info(`Current-main rerun: ${state.outcome} (${state.reason}).`);
        if (state.outcome === 'failed') {
            core.setFailed(`Current-main rerun failed: ${state.reason}.`);
        }
        return state;
    }

    return pullRequest.rerunPullRequestFailures({
        ...options,
        eventName: analysis.eventName,
        automaticFallback: analysis.automaticFallback === true,
        pullRequestNumbers: analysis.pullRequestNumbers,
        testPatternMatchedTests: analysis.testPatternMatchedTests,
        forceRerunAll: analysis.forceRerunAll,
    });
}

// Returns the canonical decimal string (for example "9007199254740993") rather than a Number, which would round
// IDs above Number.MAX_SAFE_INTEGER.
function parseRunId(value) {
    const runId = String(value ?? '').trim();
    if (!/^[1-9][0-9]*$/.test(runId)) {
        throw new Error('workflow_dispatch requires a valid run_id input.');
    }
    return runId;
}

function parseExpectedRunAttempt(value) {
    if (value === undefined || value === null || String(value).trim() === '') {
        return null;
    }
    const attempt = Number(value);
    if (!Number.isInteger(attempt) || attempt <= 0) {
        throw new Error('expected_run_attempt must be a positive integer when supplied.');
    }
    return attempt;
}

async function run({ phase, ...options }) {
    switch (phase) {
        case 'analyze':
            return analyze(options);
        case 'execute':
            return execute(options);
        default:
            throw new Error(`Unsupported rerun phase '${phase}'.`);
    }
}

module.exports = { run, selectPolicy };
