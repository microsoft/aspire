// Dispatch CI rerun analysis and execution for failed CI runs on main.
// The workflow keeps these phases in separate jobs to give analysis a read-only
// GITHUB_TOKEN. Permissions cannot be conditional or escalated between steps:
// https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idpermissions
//
// Every main failure must match a narrow allowlist, with at most one retry of current main.
// Pull-request runs are not handled here: the Analyze CI Failure workflow decides their retries.
const main = require('./auto-rerun/rerun-main.js');
const common = require('./auto-rerun/common.js');

function selectPolicy({ eventName, owner, repo, workflowRun }) {
    if (owner !== 'microsoft' ||
        repo !== 'aspire' ||
        eventName !== 'workflow_run' ||
        !workflowRun ||
        (workflowRun.name && workflowRun.name !== 'CI') ||
        workflowRun.conclusion !== 'failure') {
        return null;
    }

    if (workflowRun.event === 'push' && workflowRun.head_branch === 'main') {
        return 'main';
    }

    return null;
}

async function analyze({ github, core, context, workspace, token }) {
    const { owner, repo } = context.repo;
    const workflowRun = context.payload.workflow_run;
    const policy = selectPolicy({ ...context.repo, eventName: context.eventName, workflowRun });
    if (!policy) {
        const message = 'The source run is not a supported completed failed CI run on main. No jobs were rerun.';
        core.info(message);
        await common.writeRerunOutcomeSummary({
            summary: core.summary,
            sourceRunUrl: workflowRun?.html_url,
            sourceRunAttempt: workflowRun?.run_attempt,
            message,
        });
        core.setOutput('rerun_execution_eligible', 'false');
        return;
    }

    const analysis = await main.analyzeMainFailures({
        github, core, owner, repo, workflowRun, eventName: context.eventName, workspace, token,
    });
    analysis.eventName = context.eventName;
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
    if (!analysis.executionEligible) {
        core.info('The analyzed run is not eligible for execution. Skipping.');
        return;
    }

    const state = await main.rerunMainFailures({
        github, owner, repo, summary: core.summary,
        log: message => core.info(message),
        sourceRunId: analysis.run.id,
        sourceRunUrl: analysis.run.html_url,
        sourceRunAttempt: analysis.run.run_attempt,
        sourceHeadSha: analysis.run.head_sha,
        retryableJobs: analysis.retryableJobs,
        maxRunAttempt: main.mainMaxRunAttempt,
    });
    core.info(`Current-main rerun: ${state.outcome} (${state.reason}).`);
    if (state.outcome === 'failed') {
        core.setFailed(`Current-main rerun failed: ${state.reason}.`);
    }
    return state;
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