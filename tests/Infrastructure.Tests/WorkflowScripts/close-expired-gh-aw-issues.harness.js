// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

const assert = require('node:assert/strict');
const { test } = require('node:test');
const { closeExpiredIssues } = require('../../../.github/workflows/close-expired-gh-aw-issues.js');

const repo = { owner: 'microsoft', repo: 'aspire' };
const now = Date.parse('2026-12-15T00:00:00.000Z');
const expiry = (date) => `- [x] expires <!-- gh-aw-expires: ${date} --> on date`;
const dated = expiry('2026-12-15T00:00:00.000Z');
const actions = { id: 41898282 };
const aspire = { id: 268009190 };
const issue = (number, fields = {}) => ({
  number, user: actions, title: '[aw] Failed jobs: Analyze CI Failure', body: '',
  created_at: '2026-12-08T00:00:00Z', state: 'open', ...fields,
});

test('closes only eligible expired issues from both creator queries', async () => {
  const updated = [];
  const issues = {
    'github-actions[bot]': [
      issue(1),
      issue(2, { body: dated, created_at: '2026-12-14T00:00:00Z' }),
      issue(3, { body: `> ${dated}`, created_at: '2026-12-14T00:00:00Z' }),
      issue(4, { created_at: '2026-12-08T00:00:01Z' }),
      issue(5, { body: expiry('2026-12-16T00:00:00.000Z') }),
      issue(6, { body: expiry('2026-02-30T00:00:00.000Z') }),
      issue(7, { pull_request: {} }),
      issue(8, { user: { id: 123 }, body: dated }),
      issue(9, { title: '[aw] Other report', body: dated }),
      issue(10, { state: 'closed' }),
      issue(11, { body: dated.replace('[x]', '[ ]') }),
      issue(12, { body: `${dated}\n${dated}` }),
      issue(16),
      issue(17, { body: 'Documentation mentions gh-aw-expires: in plain text.' }),
      issue(18),
      issue(19),
      issue(20, { body: expiry('2026-12-16T00:00:00.000Z').replace('<!-- ', '<!--\n') }),
    ],
    'aspire-repo-bot[bot]': [
      issue(13, { user: aspire, title: '[aw] Failed jobs: PR Documentation Check' }),
      issue(14, { user: aspire, title: '[aw] Detection Runs' }),
      issue(15, { user: aspire, title: '[aw] Detection Runs', body: `> ${dated}` }),
    ],
  };
  const github = {
    rest: { issues: {
      listForRepo() {},
      async get({ issue_number }) {
        if (issue_number === 18) {
          throw Object.assign(new Error('Issue deleted'), { status: 404 });
        }
        const data = Object.values(issues).flat().find(item => item.number === issue_number);
        return { data: issue_number === 16 ? { ...data, body: expiry('2026-12-16T00:00:00.000Z') } : data };
      },
      async update({ owner, repo: repoName, issue_number, state, state_reason }) {
        assert.deepEqual({ owner, repo: repoName, state, state_reason }, { ...repo, state: 'closed', state_reason: 'not_planned' });
        if (issue_number === 19) {
          throw Object.assign(new Error('Issue gone'), { status: 410 });
        }
        updated.push(issue_number);
      },
    } },
    paginate: {
      async *iterator(method, { owner, repo: repoName, creator, state }) {
        assert.deepEqual({ owner, repo: repoName, state }, { ...repo, state: 'open' });
        yield { data: issues[creator].slice(0, 1) };
        // Closing page 1 before requesting page 2 shifts the open issue list.
        yield { data: issues[creator].filter(item => !updated.includes(item.number)).slice(1) };
      },
    },
  };

  await closeExpiredIssues({ github, context: { repo }, core: { info() {} }, now });
  assert.deepEqual(updated, [1, 2, 3, 17, 13, 15]);
  github.rest.issues.update = async () => {
    throw Object.assign(new Error('Issue update forbidden'), { status: 403 });
  };
  await assert.rejects(closeExpiredIssues({ github, context: { repo }, core: { info() {} }, now }), { status: 403 });
});
