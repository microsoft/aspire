// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

const assert = require('node:assert/strict');
const { test } = require('node:test');
const automate = require('../../../.github/workflows/auto-merge-oneloc.js');

function fixture() {
    const pull = {
        number: 42, node_id: 'PR_42', state: 'open', draft: false,
        user: { login: 'dotnet-oneloc-localization[bot]', type: 'Bot' },
        base: { ref: 'main', repo: { full_name: 'microsoft/aspire' } },
        head: { sha: 'a'.repeat(40), repo: { full_name: 'microsoft/aspire', fork: false } },
        changed_files: 1, auto_merge: null
    };
    const data = {
        pull, files: [{ filename: 'src/Aspire.Cli/Resources/xlf/Resources.fr.xlf', status: 'modified' }],
        rules: [
            { type: 'required_status_checks', parameters: { required_status_checks: [{ context: 'CI' }] } },
            { type: 'pull_request', parameters: { required_approving_review_count: 1, dismiss_stale_reviews_on_push: true } }
        ],
        reviews: [], writes: [], reads: 0
    };
    const listFiles = Symbol('files');
    const listReviews = Symbol('reviews');
    const github = {
        rest: {
            pulls: {
                get: async () => {
                    data.reads++;
                    if (data.onRead) data.onRead(data.reads);
                    return { data: structuredClone(pull) };
                },
                listFiles, listReviews,
                createReview: async args => {
                    if (data.failApproval) throw new Error('Approval unavailable');
                    data.writes.push(['approve', args]);
                }
            },
            repos: { getBranchRules: Symbol('rules') }
        },
        paginate: async (method, args) => {
            assert.equal(args.per_page, 100);
            if (method === listFiles) return data.files;
            if (method === listReviews) return data.reviews;
            return data.rules;
        },
        graphql: async (query, args) => {
            assert.match(query, /mergeMethod: SQUASH/);
            assert.match(query, /expectedHeadOid: \$expectedHeadOid/);
            if (data.failMerge) throw new Error('Auto-merge unavailable');
            data.writes.push(['auto-merge', args]);
        }
    };
    const context = {
        repo: { owner: 'microsoft', repo: 'aspire' },
        eventName: 'pull_request_target',
        payload: { pull_request: { number: 42 } }
    };
    return {
        data, context,
        run: () => automate({ github, context, core: { info() {} }, appSlug: 'aspire-bot' })
    };
}

test('approves the inspected head and enables squash auto-merge', async () => {
    const f = fixture();
    f.data.files.push({ filename: 'extension/loc/xlf/aspire-vscode.fr.xlf', status: 'added' });
    f.data.pull.changed_files = 2;
    await f.run();
    assert.deepEqual(f.data.writes, [
        ['approve', {
            owner: 'microsoft', repo: 'aspire', pull_number: 42,
            commit_id: 'a'.repeat(40), event: 'APPROVE',
            body: 'Automatically approved OneLoc XLF handback. Required CI must pass before merge.'
        }],
        ['auto-merge', { pullRequestId: 'PR_42', expectedHeadOid: 'a'.repeat(40) }]
    ]);
});

for (const [name, change] of [
    ['other author', p => p.user.login = 'someone'],
    ['non-bot identity', p => p.user.type = 'User'],
    ['fork', p => p.head.repo.fork = true],
    ['foreign repository', p => p.head.repo.full_name = 'someone/aspire'],
    ['deleted head repository', p => p.head.repo = null],
    ['draft', p => p.draft = true],
    ['closed', p => p.state = 'closed'],
    ['other target', p => p.base.ref = 'release/13.5']
]) {
    test(`leaves ${name} alone`, async () => {
        const f = fixture();
        change(f.data.pull);
        await f.run();
        assert.deepEqual(f.data.writes, []);
    });
}

for (const files of [
    [],
    [{ filename: 'src/Aspire.Cli/Program.cs', status: 'modified' }],
    [{ filename: '.github/workflows/build.xlf', status: 'added' }],
    [{ filename: 'src/Aspire.Cli/Resources/xlf/a.xlf', status: 'renamed', previous_filename: 'src/Aspire.Cli/Program.cs' }],
    [{ filename: 'src/Aspire.Cli/Resources/xlf/a.xlf', status: 'renamed' }]
]) {
    test(`rejects unsafe file set ${JSON.stringify(files)}`, async () => {
        const f = fixture();
        f.data.files = files;
        f.data.pull.changed_files = files.length;
        await f.run();
        assert.deepEqual(f.data.writes, []);
    });
}

test('checks beyond the first page and rejects incomplete or capped file lists', async () => {
    for (const count of [101, 3001]) {
        const f = fixture();
        f.data.files = Array.from({ length: 101 }, (_, i) => ({
            filename: `extension/loc/xlf/${i}.xlf`, status: 'modified'
        }));
        f.data.files[100].filename = 'extension/src/code.ts';
        f.data.pull.changed_files = count;
        await f.run();
        assert.deepEqual(f.data.writes, []);
    }
    const f = fixture();
    f.data.pull.changed_files = 2;
    await f.run();
    assert.deepEqual(f.data.writes, []);
});

test('accepts a complete list larger than one page', async () => {
    const f = fixture();
    f.data.files = Array.from({ length: 201 }, (_, i) => ({
        filename: `extension/loc/xlf/${i}.xlf`, status: 'modified'
    }));
    f.data.pull.changed_files = f.data.files.length;
    await f.run();
    assert.equal(f.data.writes.length, 2);
});

test('accepts XLF-to-XLF renames', async () => {
    const f = fixture();
    f.data.files[0].status = 'renamed';
    f.data.files[0].previous_filename = 'extension/loc/xlf/old.xlf';
    await f.run();
    assert.equal(f.data.writes.length, 2);
});

test('fails closed without required checks, required review, or stale dismissal', async () => {
    for (const rules of [
        [],
        [{ type: 'required_status_checks', parameters: { required_status_checks: [] } }],
        fixture().data.rules.slice(0, 1),
        fixture().data.rules.slice(1),
        fixture().data.rules.map(r => r.type === 'pull_request'
            ? { ...r, parameters: { required_approving_review_count: 1, dismiss_stale_reviews_on_push: false } } : r)
    ]) {
        const f = fixture();
        f.data.rules = rules;
        await assert.rejects(f.run(), /ruleset/);
        assert.deepEqual(f.data.writes, []);
    }
});

test('refuses changed head or scope before each write', async () => {
    for (const read of [2, 3]) {
        for (const change of [
            p => p.head.sha = 'b'.repeat(40),
            p => p.base.ref = 'release/13.5',
            p => p.draft = true
        ]) {
            const f = fixture();
            f.data.onRead = n => { if (n === read) change(f.data.pull); };
            await assert.rejects(f.run(), /changed/);
            assert.equal(f.data.writes.length, read === 2 ? 0 : 1);
        }
    }
});

test('reruns do not duplicate an existing approval or auto-merge request', async () => {
    const f = fixture();
    f.data.reviews = [{
        user: { login: 'aspire-bot[bot]' }, state: 'APPROVED', commit_id: 'a'.repeat(40)
    }];
    f.data.pull.auto_merge = { merge_method: 'squash' };
    await f.run();
    assert.deepEqual(f.data.writes, []);
});

test('read failures propagate without fallback', async () => {
    const f = fixture();
    // A failed read must never turn into an empty-success response.
    f.data.onRead = () => { throw new Error('API unavailable'); };
    await assert.rejects(f.run(), /API unavailable/);
    assert.deepEqual(f.data.writes, []);
});

test('approval failures prevent auto-merge and merge failures propagate', async () => {
    const approval = fixture();
    approval.data.failApproval = true;
    await assert.rejects(approval.run(), /Approval unavailable/);
    assert.deepEqual(approval.data.writes, []);
    const merge = fixture();
    merge.data.failMerge = true;
    await assert.rejects(merge.run(), /Auto-merge unavailable/);
    assert.equal(merge.data.writes.length, 1);
});
