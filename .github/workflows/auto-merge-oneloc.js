// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

module.exports = async function automate({ github, context, core, appSlug }) {
    const owner = 'microsoft';
    const repo = 'aspire';
    const repository = `${owner}/${repo}`;
    if (context.eventName !== 'pull_request_target' ||
        context.repo.owner !== owner || context.repo.repo !== repo ||
        !appSlug || appSlug === 'dotnet-oneloc-localization') {
        throw new Error('Expected the independent Aspire App in microsoft/aspire.');
    }

    const pull_number = context.payload.pull_request.number;
    const getPull = async () => (await github.rest.pulls.get({ owner, repo, pull_number })).data;
    const eligible = pull => pull.state === 'open' && pull.draft === false &&
        pull.user?.type === 'Bot' && pull.user.login === 'dotnet-oneloc-localization[bot]' &&
        pull.base?.ref === 'main' && pull.base.repo?.full_name === repository &&
        pull.head?.repo?.full_name === repository && pull.head.repo.fork === false;
    const pull = await getPull();
    if (!eligible(pull)) {
        core.info('Not an eligible OneLoc handback; leaving it alone.');
        return;
    }
    if (!/^[a-f0-9]{40}$/.test(pull.head.sha) || !pull.node_id) {
        throw new Error('Missing PR identity or head SHA.');
    }

    // listFiles returns { filename, status, previous_filename? }; a rename such
    // as Program.cs -> Resources.fr.xlf must not disguise a source deletion.
    // The REST endpoint caps results at 3,000, so require a complete, nonempty list.
    // https://docs.github.com/en/rest/pulls/pulls#list-pull-requests-files
    const files = await github.paginate(github.rest.pulls.listFiles, { owner, repo, pull_number, per_page: 100 });
    const isXlf = path => typeof path === 'string' &&
        /^(?:src\/(?:[^/]+\/)*xlf|extension\/loc\/xlf)\/[^/]+\.xlf$/.test(path);
    if (!Number.isSafeInteger(pull.changed_files) || pull.changed_files < 1 ||
        pull.changed_files > 3000 || files.length !== pull.changed_files ||
        !files.every(file => isXlf(file.filename) &&
            ['added', 'modified', 'removed', 'renamed'].includes(file.status) &&
            (file.status !== 'renamed' || isXlf(file.previous_filename)))) {
        core.info('Changes are not exclusively localization XLF files; leaving the PR alone.');
        return;
    }

    // Auto-merge is not a CI waiter without required checks. Stale-review
    // dismissal also prevents a later non-XLF push from reusing this approval.
    // Require rulesets rather than relying on unobservable classic protection.
    const rules = await github.paginate(github.rest.repos.getBranchRules, {
        owner, repo, branch: 'main', per_page: 100
    });
    const checksRequired = rules.some(rule => rule.type === 'required_status_checks' &&
        rule.parameters?.required_status_checks?.length > 0);
    const staleReviewRequired = rules.some(rule => rule.type === 'pull_request' &&
        rule.parameters?.required_approving_review_count >= 1 &&
        rule.parameters.dismiss_stale_reviews_on_push === true);
    if (!checksRequired || !staleReviewRequired) {
        throw new Error('Configure a main ruleset requiring CI, one approval, and stale-review dismissal; see docs/ci/auto-merge-oneloc.md.');
    }

    const assertUnchanged = async () => {
        const current = await getPull();
        if (!eligible(current) || current.head.sha !== pull.head.sha ||
            current.changed_files !== pull.changed_files) {
            throw new Error('PR head or scope changed; a new event must revalidate it.');
        }
        return current;
    };
    const reviews = await github.paginate(github.rest.pulls.listReviews, { owner, repo, pull_number, per_page: 100 });
    const previous = reviews.filter(review => review.user?.login === `${appSlug}[bot]`).at(-1);
    await assertUnchanged();
    if (previous?.state !== 'APPROVED' || previous.commit_id !== pull.head.sha) {
        await github.rest.pulls.createReview({
            owner, repo, pull_number, commit_id: pull.head.sha, event: 'APPROVE',
            body: 'Automatically approved OneLoc XLF handback. Required CI must pass before merge.'
        });
    }
    const current = await assertUnchanged();
    if (current.auto_merge?.merge_method === 'squash') {
        core.info('Approval and squash auto-merge are already in place.');
        return;
    }

    // Both writes name the validated head. GitHub rejects the mutation if a push
    // races the last read; ordinary required reviews/checks still govern merging.
    await github.graphql(`
        mutation($pullRequestId: ID!, $expectedHeadOid: GitObjectID!) {
            enablePullRequestAutoMerge(input: {
                pullRequestId: $pullRequestId, expectedHeadOid: $expectedHeadOid, mergeMethod: SQUASH
            }) { pullRequest { number } }
        }
    `, { pullRequestId: pull.node_id, expectedHeadOid: pull.head.sha });
    core.info('Approved OneLoc handback and enabled squash auto-merge, subject to required CI.');
};
