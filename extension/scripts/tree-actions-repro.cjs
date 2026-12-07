'use strict';

const fs = require('node:fs');
const path = require('node:path');

const suite = 'Aspire tree action command E2E';
const expectedSpec = 'out/test-e2e/test-e2e/treeActions.e2e.test.js';
const workload = [
  'canceling Go debugger setup through the public Debug command does not report a launch failure',
  'routes all AppHost actions to the exact secondary AppHost and owning CLI target',
  'uses the legacy pipeline input fallback for trimmed, invalid, and canceled input',
  'lets the current CLI select and execute run and debug pipeline steps with exact final args',
  'does not duplicate an AppHost launch while the same AppHost is reserved',
  'keeps one durable operation per AppHost while a deploy session is in flight',
  'routes view, copy, endpoint, log, and resource commands through tree handlers',
];
const target = workload[1];
const hookTitle = `"after each" hook for "${target}"`;
const replicaCount = 30;
const statuses = ['exact-hit', 'full-miss', 'no-evidence'];
// Mocha's AggregateError records teardown errors as strings, e.g.:
// Error: EBUSY: resource busy or locked, rmdir 'C:\...\aev-94zGTQ\workspace\AspireE2E.SecondaryActions'
const exactRmdirFailure = /^Error: EBUSY: resource busy or locked, rmdir '[A-Z]:\\[^'\r\n]+\\aev-[^\\']+\\workspace\\AspireE2E\.SecondaryActions'$/i;

function isTreeActionsEntry(test) {
  const file = typeof test?.file === 'string' && test.file.replace(/\\/g, '/');
  return file && (file === expectedSpec || file.endsWith(`/extension/${expectedSpec}`))
    && typeof test.title === 'string' && test.fullTitle === `${suite} ${test.title}`;
}

function matchesWorkload(entries, titles) {
  return entries.length === titles.length && entries.every((test, index) => test.title === titles[index]);
}

function noEvidence(reason) {
  return { status: 'no-evidence', reason };
}

function classify(report, runnerOutcome) {
  if (report?.complete !== true) {
    return noEvidence('Mocha report did not reach run end.');
  }

  const { tests, passes, failures, pending } = report;
  if (![tests, passes, failures, pending].every(entries => Array.isArray(entries) && entries.every(isTreeActionsEntry))) {
    return noEvidence('Malformed report or entries outside the Windows tree-actions spec.');
  }

  const hook = failures[0];
  // An afterEach failure stops the original suite after the second test. A passed
  // target is not sufficient on its own: the original predecessor must pass first.
  if (runnerOutcome === 'failure' && pending.length === 0 && failures.length === 1 &&
      hook.title === hookTitle && Array.isArray(hook.err?.errors) &&
      hook.err.errors.some(error => typeof error === 'string' && exactRmdirFailure.test(error)) &&
      matchesWorkload(tests, workload.slice(0, 2)) && matchesWorkload(passes, workload.slice(0, 2))) {
    return { status: 'exact-hit' };
  }

  if (runnerOutcome === 'success' && failures.length === 0 && pending.length === 0 &&
      matchesWorkload(tests, workload) && matchesWorkload(passes, workload)) {
    return { status: 'full-miss' };
  }

  return noEvidence('Expected the exact afterEach failure after two passed bodies, or a successful run of all seven tests.');
}

function evidenceName(attempt, replica) {
  return `tree-actions-evidence-attempt${attempt}-replica${replica}`;
}

function summarize(directory, attempt, downloadOutcome) {
  const byReplica = new Map();
  const prefix = `tree-actions-evidence-attempt${attempt}-replica`;
  const visit = (root, artifactName) => {
    for (const entry of fs.readdirSync(root, { withFileTypes: true })) {
      const entryPath = path.join(root, entry.name);
      if (entry.isDirectory() && artifactName === undefined && entry.name.startsWith(prefix)) {
        visit(entryPath, entry.name);
      } else if (entry.isFile() && entry.name.startsWith(prefix) && entry.name.endsWith('.json')) {
        const replica = Number(entry.name.slice(prefix.length, -'.json'.length));
        const name = evidenceName(attempt, replica);
        if (!Number.isInteger(replica) || replica < 1 || replica > replicaCount ||
            entry.name !== `${name}.json` || (artifactName !== undefined && artifactName !== name)) {
          continue;
        }

        if (byReplica.has(replica)) {
          byReplica.set(replica, 'no-evidence');
          continue;
        }

        try {
          const evidence = JSON.parse(fs.readFileSync(entryPath, 'utf8'));
          const status = evidence.replica === replica && evidence.attempt === attempt && statuses.includes(evidence.status)
            ? evidence.status
            : 'no-evidence';
          byReplica.set(replica, status);
        } catch {
          byReplica.set(replica, 'no-evidence');
        }
      }
    }
  };

  // The pinned downloader extracts one match at the root, or multiple into artifact-named subdirectories.
  if (downloadOutcome === 'success' && fs.existsSync(directory)) {
    visit(directory);
  }
  const replicas = Array.from({ length: replicaCount }, (_, i) => i + 1);
  const rows = statuses.map((status, index) => {
    const ids = replicas.filter(replica => (byReplica.get(replica) ?? 'no-evidence') === status);
    const label = ['Exact hits', 'Eligible full misses', 'No evidence'][index];
    return `| ${label} | ${ids.length} / ${replicaCount} | ${ids.join(', ') || '—'} |`;
  });
  return [
    '### Windows tree-actions reproduction',
    ...(downloadOutcome === 'success' ? [] : ['', 'Evidence download failed; no downloaded results were counted.']),
    '',
    '| Result | Count | Replicas |',
    '| --- | ---: | --- |',
    ...rows,
  ].join('\n');
}

if (require.main === module) {
  try {
    const [mode, inputPath, ...args] = process.argv.slice(2);
    if (mode === 'baseline') {
      const evidence = classify(JSON.parse(fs.readFileSync(inputPath, 'utf8')), 'failure');
      if (evidence.status !== 'exact-hit') {
        throw new Error(`Original report does not establish the exact hook failure: ${evidence.reason}`);
      }
      console.log(expectedSpec);
    } else if (mode === 'replica') {
      const [replicaText, attemptText, runnerOutcome] = args;
      const [replica, attempt] = [Number(replicaText), Number(attemptText)];
      if (!Number.isInteger(replica) || replica < 1 || replica > replicaCount || attempt !== 1 ||
          !['success', 'failure'].includes(runnerOutcome)) {
        throw new Error('Expected a valid replica ID, first workflow attempt, and invoked runner outcome.');
      }
      let classification;
      try {
        classification = classify(JSON.parse(fs.readFileSync(inputPath, 'utf8')), runnerOutcome);
      } catch (error) {
        classification = noEvidence(error.code === 'ENOENT' ? 'Mocha report is missing.' : 'Mocha report could not be read.');
      }
      const evidence = { replica, attempt, ...classification };
      fs.writeFileSync(`${evidenceName(attempt, replica)}.json`, JSON.stringify(evidence, null, 2), { flag: 'wx' });
      console.log(`Replica ${replica} Mocha evidence: ${JSON.stringify(classification)}`);
      if (classification.status === 'no-evidence') {
        process.exitCode = 1;
      }
    } else if (mode === 'summarize') {
      console.log(summarize(inputPath, Number(args[0]), args[1]));
    } else {
      throw new Error('Expected baseline, replica, or summarize.');
    }
  } catch (error) {
    console.error(`Tree-actions reproduction evidence unavailable: ${error.message}`);
    process.exitCode = 1;
  }
}

module.exports = { classify };
