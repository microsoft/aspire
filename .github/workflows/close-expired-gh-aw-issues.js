// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

const retentionMs = 7 * 24 * 60 * 60 * 1000;
const failureTitles = new Set([
  '[aw] Failed jobs: Analyze CI Failure',
  '[aw] Failed jobs: PR Documentation Check',
]);
// A title and body marker are not proof that gh-aw filed a public issue.
const creators = [
  ['github-actions[bot]', 41898282],
  ['aspire-repo-bot[bot]', 268009190],
];

function isExpired(issue, authorId, now, core) {
  const isFailureReport = failureTitles.has(issue.title);
  if (issue.pull_request || issue.state !== 'open' || issue.user?.id !== authorId ||
      (!isFailureReport && issue.title !== '[aw] Detection Runs')) {
    return false;
  }

  const body = issue.body ?? '';
  let expires;
  const markers = body.match(/<!--[ \t]*gh-aw-expires:/g);
  if (markers) {
    // gh-aw writes "- [x] expires <!-- gh-aw-expires: 2026-12-15T00:00:00.000Z --> on ...",
    // sometimes prefixed with "> " in a footer.
    const date = body.match(/^(?:>[ \t]*)?- \[x\] expires <!-- gh-aw-expires: (\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z) -->/m)?.[1];
    expires = Date.parse(date);
    if (markers.length !== 1 || !Number.isFinite(expires) || new Date(expires).toISOString() !== date) {
      core.info(`Skipping #${issue.number}: invalid or ambiguous gh-aw expiry marker.`);
      return false;
    }
  } else if (isFailureReport) {
    // gh-aw no longer emits the implicit seven-day marker without native maintenance.
    expires = Date.parse(issue.created_at) + retentionMs;
  }

  return Number.isFinite(expires) && expires <= now;
}

async function closeExpiredIssues({ github, context, core, now = Date.now() }) {
  const { owner, repo } = context.repo;
  const expired = new Map();
  for (const [creator, authorId] of creators) {
    const pages = github.paginate.iterator(github.rest.issues.listForRepo, {
      owner, repo, creator, state: 'open', per_page: 100,
    });
    for await (const { data: issues } of pages) {
      for (const issue of issues) {
        if (isExpired(issue, authorId, now, core)) {
          expired.set(issue.number, authorId);
        }
      }
    }
  }

  // Closing an issue while paginating the open list can shift the next page.
  for (const [issueNumber, authorId] of expired) {
    // Recheck the issue in case its expiry or state changed during pagination.
    try {
      const { data: issue } = await github.rest.issues.get({ owner, repo, issue_number: issueNumber });
      if (!isExpired(issue, authorId, now, core)) {
        continue;
      }
      await github.rest.issues.update({
        owner, repo, issue_number: issueNumber, state: 'closed', state_reason: 'not_planned',
      });
      core.info(`Closed expired gh-aw issue #${issueNumber}.`);
    } catch (error) {
      if (error.status !== 404 && error.status !== 410) {
        throw error;
      }
      core.info(`Skipping #${issueNumber}: issue is no longer available (${error.status}).`);
    }
  }
}

module.exports = { closeExpiredIssues };
