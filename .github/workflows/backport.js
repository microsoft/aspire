// Helpers for .github/workflows/backport.yml.
//
// Like dotnet/arcade's backport workflow, only merged pull requests are backported. The source
// pull request must be merged into `main` or a `release/*` branch, and its merge commit is
// cherry-picked onto the target branch. Cherry-picking the merge commit backports exactly what
// landed on the base branch, including how the pull request was squashed or merged, and lets git
// use its regular three-way merge when the target branch has diverged.

const WORKFLOW_FILES_PREFIX = '.github/workflows/';

// Returns the merge commit to backport for a pull request returned by the REST API
// (GET /repos/{owner}/{repo}/pulls/{pull_number}), or an error message for the commenter.
function getBackportCommit(pullRequest) {
    if (pullRequest?.merged !== true) {
        return { error: 'Only merged pull requests can be backported. Merge this pull request first, then comment `/backport to <branch>` again.' };
    }

    // Backports flow from the long-lived branches. Changes merged into topic branches reach
    // release branches through those branches instead.
    const baseRef = pullRequest.base?.ref;
    if (typeof baseRef !== 'string' || !isSupportedBaseBranch(baseRef)) {
        return { error: 'Only pull requests merged into `main` or a `release/*` branch can be backported.' };
    }

    const mergeCommitSha = pullRequest.merge_commit_sha;
    if (typeof mergeCommitSha !== 'string' || !/^[0-9a-f]{40}$/.test(mergeCommitSha)) {
        return { error: 'The merge commit of this pull request could not be determined.' };
    }

    return { mergeCommitSha };
}

function isSupportedBaseBranch(ref) {
    return ref === 'main' || ref.startsWith('release/');
}

// Cherry-picks the merge commit onto the currently checked out branch.
// `exec` is the @actions/exec module provided by actions/github-script.
async function applyBackport(exec, mergeCommitSha) {
    // The merge commit may live on a base branch that was deleted after the merge, so fetch it explicitly.
    await exec.exec('git', ['fetch', '--no-tags', 'origin', mergeCommitSha]);

    // `git rev-list --parents -n 1 <sha>` prints "<sha> <parent1> [<parent2> ...]".
    const { stdout: revList } = await exec.getExecOutput('git', ['rev-list', '--parents', '-n', '1', mergeCommitSha]);
    const parentCount = revList.trim().split(/\s+/).length - 1;
    if (parentCount > 2) {
        return { success: false, reason: 'unsupported-merge', output: `Commit ${mergeCommitSha} has ${parentCount} parents.` };
    }

    // A squash merge has one parent. A merge commit has two; mainline parent 1 is the base branch,
    // so `-m 1` replays exactly the changes the pull request introduced into it.
    const args = ['cherry-pick', '-x', '--empty=keep'];
    if (parentCount === 2) {
        args.push('-m', '1');
    }
    args.push(mergeCommitSha);

    let output = `$ git ${args.join(' ')}\n\n`;
    try {
        await exec.exec('git', args, {
            listeners: {
                stdout: data => { output += data; },
                stderr: data => { output += data; },
            },
        });
    } catch (error) {
        return { success: false, reason: 'conflict', output: `${output}${error}` };
    }

    // Changes to workflow files are backported manually so they get a dedicated review on the target branch.
    const { stdout: changedFiles } = await exec.getExecOutput('git', ['diff-tree', '--no-commit-id', '--name-only', '-r', 'HEAD']);
    const workflowFiles = changedFiles.split('\n').filter(file => file.startsWith(WORKFLOW_FILES_PREFIX));
    if (workflowFiles.length > 0) {
        return { success: false, reason: 'workflow-files', output: workflowFiles.join('\n') };
    }

    return { success: true };
}

module.exports = {
    applyBackport,
    getBackportCommit,
};
