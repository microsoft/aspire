import { createHash } from "node:crypto";
import { createReadStream } from "node:fs";
import { mkdtemp, rm, rmdir } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { gunzipSync } from "node:zlib";
import { runAzureCli } from "./azure-devops.mjs";

export const repository = "microsoft/aspire";
const branch = "memory/ci-health";
const githubSource = "github:" + repository;
const azureOrg = "https://dev.azure.com/dnceng";
const azureReleaseKey = "azure:dnceng/internal/1602:release/*";
const shaPattern = /^[0-9a-f]{40}$/;
const releasePattern = /^release\/(\d+)\.(\d+)$/;
const dayMs = 86_400_000;
const maxCompressed = 16 * 1024 * 1024;
const maxExpanded = 64 * 1024 * 1024;
const overviewPassThreshold = 75;
// Push lanes have many attempts in a week. Scheduled lanes use seven attempts so
// a week with fewer scheduled runs doesn't make their rates unduly sensitive.
const overviewCadence = { push: "week", schedule: "runs" };
const scheduledSample = 7;
const minimumSample = 3;
const githubLanes = {
  "github-ci-main": ["ci.yml", "push", "GitHub CI", "Main"],
  "github-outerloop-main": ["tests-outerloop.yml", "schedule", "GitHub outerloop", "Other scheduled workflows"],
  "github-deployment-tests-main": ["deployment-tests.yml", "schedule", "GitHub deployment tests", "Other scheduled workflows"],
  "github-daily-smoke-main": ["tests-daily-smoke.yml", "schedule", "GitHub daily smoke", "Other scheduled workflows"],
  "github-pr-ci": ["ci.yml", "pull_request", "PR CI", "PR CI"],
};
const activeStatuses = new Set(["requested", "queued", "pending", "waiting", "in_progress"]);
const conclusions = new Set([null, "success", "failure", "cancelled", "skipped", "neutral", "timed_out",
  "action_required", "stale", "startup_failure"]);
const azureStatuses = new Map(Object.entries({
  notStarted: "queued", postponed: "waiting", inProgress: "in_progress", cancelling: "in_progress", completed: "completed",
}));
const azureOutcomes = new Map([[null, null], ["none", null], ["succeeded", "success"],
  ["partiallySucceeded", "success"], ["failed", "failure"], ["canceled", "cancelled"]]);

function requireSnapshot(condition, message) {
  if (!condition) throw new Error("Invalid CI snapshot: " + message);
}

function object(value) {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function timestamp(value) {
  requireSnapshot(typeof value === "string" && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|\+00:00)$/.test(value) &&
    Number.isFinite(Date.parse(value)) && date(Date.parse(value)) === value.slice(0, 10), "invalid UTC timestamp");
  return Date.parse(value);
}

const date = (ms) => new Date(ms).toISOString().slice(0, 10);
const daysEnding = (end, count) => Array.from({ length: count }, (_, index) => date(end - (count - 1 - index) * dayMs));

// The public publisher signs the canonical compact JSON with its checksum field omitted.
function canonical(value) {
  if (Array.isArray(value)) return "[" + value.map(canonical).join(",") + "]";
  if (object(value)) return "{" + Object.keys(value).sort().map((key) => canonical(key) + ":" + canonical(value[key])).join(",") + "}";
  return JSON.stringify(value).replace(/[\u007f-\uffff]/g, (char) => "\\u" + char.charCodeAt(0).toString(16).padStart(4, "0"));
}

function validateLane(lane, azure) {
  requireSnapshot(object(lane) && typeof lane.id === "string", "invalid lane identity");
  const pr = lane.id === "github-pr-ci";
  const version = !pr && typeof lane.branch === "string" && releasePattern.exec(lane.branch);
  if (azure) {
    const sourceIndex = lane.id === "azdo-source-index-main";
    const definition = sourceIndex ? 1693 : 1602;
    const reasons = sourceIndex ? "schedule" : "batchedCI,individualCI";
    const expectedId = sourceIndex ? "azdo-source-index-main" : version ? `azdo-internal-release-${version[1]}.${version[2]}` : "azdo-internal-main";
    requireSnapshot(lane.id === expectedId && lane.provider === "azure-devops" &&
      lane.source_id === `azure:dnceng/internal/${definition}` && lane.organization === "dnceng" &&
      lane.project === "internal" && lane.definition_id === definition &&
      (lane.branch === "main" || !sourceIndex && version) && lane.event === "build" && lane.workflow === null &&
      Array.isArray(lane.eligible_reasons) && [...lane.eligible_reasons].sort().join(",") === reasons, "unexpected Azure lane");
    return { label: sourceIndex ? "AzDO source index" : "AzDO internal", group: sourceIndex ? "Other scheduled workflows" : version ? "Release" : "Main",
      critical: true, cadence: sourceIndex ? overviewCadence.schedule : overviewCadence.push };
  }
  const release = typeof lane.branch === "string" && /^release\/[^\s/~^:?*\x5b\\\x00-\x1f\x7f]+$/.test(lane.branch) &&
    !lane.branch.includes("..") && !lane.branch.includes("@{") && !lane.branch.startsWith("release/.") &&
    !lane.branch.endsWith(".") && !lane.branch.endsWith(".lock") &&
    /^github-ci-release-[0-9a-f]{12}$/.test(lane.id);
  const metadata = release ? ["ci.yml", "push", "GitHub CI", "Release"] :
    Object.hasOwn(githubLanes, lane.id) ? githubLanes[lane.id] : null;
  requireSnapshot(metadata && lane.provider === "github-actions" && lane.source_id === githubSource &&
    lane.workflow === metadata[0] && lane.event === metadata[1] &&
    (pr ? lane.attempt_one_population === true : (release || lane.branch === "main") &&
      lane.organization === null && lane.project === null && lane.definition_id === null &&
      Array.isArray(lane.eligible_reasons) && lane.eligible_reasons.length === 0), "unexpected GitHub lane");
  return { label: metadata[2], group: metadata[3], critical: !pr && lane.id !== "github-daily-smoke-main", pr,
    cadence: overviewCadence[lane.event] };
}

function validateCoverage(entry, cutoff, retention) {
  requireSnapshot(object(entry?.date_observed_at), "missing lane coverage");
  if (entry.last_full_reconciliation != null) {
    requireSnapshot(timestamp(entry.last_full_reconciliation + "T00:00:00Z") <= cutoff, "invalid reconciliation date");
  }
  const covered = new Map();
  for (const [day, stamp] of Object.entries(entry.date_observed_at)) {
    const start = timestamp(day + "T00:00:00Z");
    const observed = timestamp(stamp);
    requireSnapshot(start >= Date.parse(date(cutoff)) - (retention - 1) * dayMs && start <= observed && observed <= cutoff,
      "observation outside retention or publication cutoff");
    covered.set(day, observed);
  }
  return covered;
}

function validateRecord(row, lane, covered, cutoff, retention, pr, azure) {
  const created = timestamp(row.created_at);
  const day = date(created);
  const url = azure ? `${azureOrg}/internal/_build/results?buildId=${row.id}` :
    `https://github.com/${repository}/actions/runs/${row.id}`;
  requireSnapshot(Number.isSafeInteger(row.id) && row.id > 0 && row.source === lane.provider &&
    row.source_id === lane.source_id && row.identity === `${lane.source_id}:${row.id}` &&
    row.workflow === lane.workflow && row.event === lane.event && (pr || row.branch === lane.branch) &&
    row.url === url && created <= cutoff && created >= Date.parse(date(cutoff)) - (retention - 1) * dayMs &&
    (created <= covered.get(day) || row.counted === true && object(row.source_refresh) &&
      created <= timestamp(row.source_refresh.first_missing_at) &&
      timestamp(row.source_refresh.first_missing_at) <= timestamp(row.source_refresh.last_missing_at) &&
      timestamp(row.source_refresh.last_missing_at) <= cutoff), "run outside lane scope or coverage");
  requireSnapshot(Number.isSafeInteger(row.latest_attempt) && row.latest_attempt > 0 &&
    (row.initial_attempt === null || Number.isSafeInteger(row.initial_attempt) &&
      row.initial_attempt > 0 && row.initial_attempt <= row.latest_attempt) &&
    (!pr || row.initial_attempt === 1) && typeof row.counted === "boolean" &&
    (row.final_status === "completed" || activeStatuses.has(row.final_status)) &&
    conclusions.has(row.initial_conclusion) && conclusions.has(row.final_conclusion) &&
    (row.final_status === "completed" || row.final_conclusion === null) &&
    (!row.counted || row.initial_attempt !== null && ["success", "failure"].includes(row.initial_conclusion)),
  "invalid run outcome");
  if (azure) {
    requireSnapshot(lane.eligible_reasons.includes(row.raw_reason) &&
      azureStatuses.get(row.raw_status) === row.final_status && azureOutcomes.get(row.raw_result) === row.final_conclusion &&
      (row.final_status === "completed") === (row.final_conclusion !== null) && row.latest_attempt === 1 &&
      row.counted === ["success", "failure"].includes(row.final_conclusion) &&
      (!row.counted || row.initial_attempt === 1 && row.initial_conclusion === row.final_conclusion), "invalid Azure outcome");
  } else {
    requireSnapshot(row.raw_reason === lane.event && row.raw_result === row.final_conclusion, "invalid GitHub outcome");
  }
  return created;
}

function validateReleaseCoverage(discovery, cutoff, retention, azure) {
  requireSnapshot(object(discovery), "invalid release discovery");
  const keys = azure ? [azureReleaseKey] : [`${githubSource}:ci.yml:push:release/*`];
  for (const [key, entry] of Object.entries(discovery)) {
    const start = timestamp(entry?.start + "T00:00:00Z");
    const end = timestamp(entry?.through + "T00:00:00Z");
    requireSnapshot(keys.includes(key) && start <= end && end <= cutoff &&
      start >= Date.parse(date(cutoff)) - (retention - 1) * dayMs, "invalid release discovery coverage");
  }
  requireSnapshot(keys.every((key) => Object.hasOwn(discovery, key)), "missing release discovery coverage");
}

function validateAzureRelease(discovery, lanes) {
  // Schema 4 replaces the discovery date range with the source repository and
  // the selected ref, e.g. { source: "azure_repos_refs", repository_id: "...", branch: "release/18.0" }.
  const entry = discovery?.[azureReleaseKey];
  requireSnapshot(object(discovery) && Object.keys(discovery).length === 1 &&
    object(entry) && Object.keys(entry).length === 3 && entry.source === "azure_repos_refs" &&
    typeof entry.repository_id === "string" && entry.repository_id.length > 0 &&
    (entry.branch === null || typeof entry.branch === "string" && releasePattern.test(entry.branch)),
  "invalid Azure release discovery");
  const releases = [...lanes.values()].filter((lane) => lane.group === "Release");
  requireSnapshot(entry.branch === null ? releases.length === 0 :
    releases.length === 1 && releases[0].branch === entry.branch, "Azure release discovery does not match its lane");
}

export function decodeSnapshot(bytes, provider, now) {
  requireSnapshot(bytes.length <= maxCompressed, "compressed size limit");
  const text = gunzipSync(bytes, { maxOutputLength: maxExpanded }).toString("utf8");
  const envelope = JSON.parse(text);
  const state = envelope?.state;
  const azure = provider === "azure";
  const azureV4 = azure && envelope?.schema_version === 4;
  requireSnapshot((envelope?.schema_version === 3 || azureV4) && state?.schema_version === 6, "unsupported envelope or state schema");
  const cutoff = timestamp(envelope.collected_at);
  requireSnapshot(cutoff <= now, "publication cutoff is in the future");
  const identity = state.identity;
  const retention = azure ? identity?.history_retention_days : envelope.identity?.history_retention_days;
  requireSnapshot(azureV4 ? retention === 90 : Number.isInteger(retention) && retention >= 14 && retention <= 366, "invalid history retention");
  if (azure) {
    requireSnapshot(envelope.provider === "azure-devops" && envelope.organization === "dnceng" &&
      envelope.project === "internal", "unexpected Azure organization or project");
  } else {
    const { sha256, ...unsigned } = envelope;
    const source = envelope.identity?.source;
    requireSnapshot(envelope.identity?.repository === repository && source?.evidence_parser_version === 3 &&
      source.graph_history_days === 21 && source.rolling_window_days === 7 &&
      canonical(source.pr_ci) === canonical(identity.pr_ci) &&
      ["evidence_parser_version", "graph_history_days", "rolling_window_days"].every((key) => source[key] === identity[key]),
    "unexpected GitHub snapshot identity");
    requireSnapshot(sha256 === createHash("sha256").update(canonical(unsigned)).digest("hex"), "checksum mismatch");
  }
  if (!azureV4) validateReleaseCoverage(azure ? envelope.release_discovery : state.release_discovery, cutoff, retention, azure);
  requireSnapshot(Array.isArray(identity?.lanes) && identity.lanes.length > 0 && identity.lanes.length <= 100 &&
    object(state.coverage) && Array.isArray(state.records) && state.records.length <= 100_000 &&
    (azure || Array.isArray(state.pr_ci_records) && state.pr_ci_records.length <= 100_000), "invalid lane or record collection");
  const lanes = new Map();
  const populations = new Set();
  for (const lane of azure ? identity.lanes : [...identity.lanes, identity.pr_ci]) {
    const metadata = validateLane(lane, azure);
    const population = `${lane.source_id}:${lane.workflow}:${lane.event}:${lane.branch}`;
    const coverage = state.coverage[lane.id];
    const covered = validateCoverage(coverage, cutoff, retention);
    requireSnapshot(!lanes.has(lane.id) && !populations.has(population) && (!azure || covered.size > 0), "duplicate or unobserved lane");
    if (azureV4) {
      requireSnapshot(covered.size === retention && coverage.last_full_reconciliation === date(cutoff) &&
        Object.values(coverage.date_observed_at).every((stamp) => stamp === envelope.collected_at), "incomplete Azure lane coverage");
    }
    populations.add(population);
    lanes.set(lane.id, { ...lane, ...metadata, covered, records: [] });
  }
  const required = azure ? ["azdo-internal-main", "azdo-source-index-main"] : Object.keys(githubLanes);
  requireSnapshot(required.every((id) => lanes.has(id)) && Object.keys(state.coverage).length === lanes.size, "missing lane coverage");
  if (azureV4) validateAzureRelease(envelope.release_discovery, lanes);
  const seen = new Set();
  const attempts = state.evidence?.attempts;
  requireSnapshot(object(attempts) && Object.keys(attempts).length <= 25_000, "invalid evidence collection");
  for (const [rows, pr] of [[state.records, false], [azure ? [] : state.pr_ci_records, true]]) {
    for (const row of rows) {
      const lane = lanes.get(row?.lane_id);
      requireSnapshot(lane && Boolean(lane.pr) === pr && !seen.has(row.identity), "unexpected or duplicate run identity");
      const at = validateRecord(row, lane, lane.covered, cutoff, retention, pr, azure);
      seen.add(row.identity);
      const evidence = Object.hasOwn(attempts, `${row.identity}:${row.initial_attempt}`) ? attempts[`${row.identity}:${row.initial_attempt}`] : null;
      const failedTests = row.initial_conclusion === "failure" && evidence?.run_id === row.id &&
        evidence.created_at === row.created_at && Number.isSafeInteger(evidence.failed_test_cases) &&
        evidence.failed_test_cases > 0 ? evidence.failed_test_cases : null;
      lane.records.push({ at, url: row.url, initial: row.initial_conclusion, final: row.final_conclusion,
        rerun: row.latest_attempt > 1,
        counted: row.counted, running: activeStatuses.has(row.final_status), failedTests,
        failedTestsLowerBound: Boolean(failedTests && evidence.failed_test_cases_lower_bound === true) });
    }
  }
  return { cutoff, lanes: [...lanes.values()] };
}

function score(passed, evaluated) {
  return { passed, evaluated, rate: evaluated ? 100 * passed / evaluated : null };
}

function overviewRating(lane, counted, observedScore, today, cutoff) {
  if (!lane.cadence) return null;
  let window = "Last 7 days";
  let result;
  if (lane.cadence === "runs") {
    // Don't skip gaps in observation to manufacture a last-N sample.
    let start = today;
    while (lane.covered.has(date(start - dayMs))) start -= dayMs;
    const recent = lane.covered.has(date(today)) ? counted.filter((row) => row.at >= start && row.at <= cutoff).slice(-scheduledSample) : [];
    result = score(recent.filter((row) => row.initial === "success").length, recent.length);
    window = `Last ${recent.length} runs`;
  } else {
    const coveredDays = daysEnding(today, 7).filter((day) => lane.covered.has(day)).length;
    result = observedScore(today - 6 * dayMs, cutoff);
    if (coveredDays < 7) window += ` (${coveredDays} of 7 days covered)`;
  }
  if (result && result.evaluated >= minimumSample) {
    return { broken: result.rate < overviewPassThreshold, ...result, window };
  }
  const last = counted.at(-1);
  return last ? { broken: last.initial === "failure", ...score(Number(last.initial === "success"), 1),
    window: "Latest observed first try" } : null;
}

export function snapshotLanes({ cutoff, lanes }) {
  const compareVersionPart = (a, b) => {
    a = a.replace(/^0+/, "");
    b = b.replace(/^0+/, "");
    return a.length - b.length || (a < b ? -1 : a > b ? 1 : 0);
  };
  const releases = lanes.filter((lane) => lane.group === "Release" && releasePattern.test(lane.branch)).sort((a, b) => {
    const [, am, an] = releasePattern.exec(a.branch);
    const [, bm, bn] = releasePattern.exec(b.branch);
    return compareVersionPart(bm, am) || compareVersionPart(bn, an);
  });
  const today = Date.parse(date(cutoff));
  const chartDates = daysEnding(today, 21);
  return lanes.filter((lane) => lane.group !== "Release" || lane === releases[0]).map((lane) => {
    const records = [...lane.records].sort((a, b) => a.at - b.at);
    const observed = records.filter((row) => row.at <= lane.covered.get(date(row.at)));
    const counted = observed.filter((row) => row.counted);
    const observedScore = (start, end) => {
      const rows = counted.filter((row) => row.at >= start && row.at <= end);
      return score(rows.filter((row) => row.initial === "success").length, rows.length);
    };
    const period = (start, end) => {
      const window = daysEnding(end, Math.floor((Date.parse(date(end)) - Date.parse(date(start))) / dayMs) + 1);
      return window.every((day) => lane.covered.has(day)) ? observedScore(start, end) : null;
    };
    const current = period(today - 6 * dayMs, cutoff);
    const prior = period(today - 13 * dayMs, today - 6 * dayMs - 1);
    const last48h = period(cutoff - 2 * dayMs, cutoff);
    const recent = counted.slice(-10);
    const running = records.findLast((record) => record.running && !record.counted);
    const run = (record) => ({ ...record, at: new Date(record.at).toISOString(),
      ...(record.running && !record.counted ? { status: "running" } : {}) });
    const green = lane.pr ? 52.5 : 75;
    const orange = lane.pr ? 35 : 50;
    const toneFor = (p) => p?.rate == null ? "none" : p.rate >= green ? "success" : p.rate >= orange ? "warning" : "danger";
    const last = recent.at(-1);
    const idle = !lane.pr && last && current && !records.some((row) => row.at >= today - 6 * dayMs)
      ? new Date(last.at).toISOString() : null;
    const tone = idle ? (last.initial === "success" ? "success" : "danger") : toneFor(current);
    const coverage = [...lane.covered.keys()].sort();
    const currentRows = counted.filter((row) => row.at >= today - 6 * dayMs && row.at <= cutoff);
    const latestCompleted = observed.findLast((row) => !row.running);
    const url = lane.provider === "azure-devops" ? `${azureOrg}/internal/_build?definitionId=${lane.definition_id}` :
      `https://github.com/${repository}/actions/workflows/${lane.workflow}`;
    return {
      id: lane.id, label: lane.pr ? "PR CI — first try" : `${lane.label} — ${lane.branch}`,
      group: lane.group, provider: lane.provider, critical: lane.critical, url, tone, priorTone: toneFor(prior), idle, current, prior, last48h,
      overview: overviewRating(lane, counted, observedScore, today, cutoff),
      status: { none: "Unknown", success: "Healthy", warning: "Degraded", danger: "Unhealthy" }[tone],
      ...(lane.pr ? { target: 70, greenFrom: green, orangeFrom: orange,
        afterReruns: current && counted.filter((row) => row.at >= today - 6 * dayMs && row.final === "success").length } : {}),
      buildNotes: {
        firstDate: coverage[0], lastDate: coverage.at(-1),
        hasGaps: coverage.length > 0 && coverage.length < (today - Date.parse(coverage[0])) / dayMs + 1,
        latest: latestCompleted ? run(latestCompleted) : null,
        reruns: lane.provider === "github-actions" && current ? currentRows.filter((row) => row.rerun).length : null,
        recovered: currentRows.filter((row) => row.initial === "failure" && row.final === "success").length,
      },
      daily: chartDates.map((day) => {
        const start = Date.parse(day);
        const end = Math.min(cutoff, start + dayMs - 1);
        const daily = period(start, end);
        const trend = observedScore(start - 6 * dayMs, end);
        const trendCoveredDays = daysEnding(start, 7).filter((day) => lane.covered.has(day)).length;
        return { date: day, passed: daily?.passed ?? null, failed: daily ? daily.evaluated - daily.passed : null,
          hasRuns: observed.some((row) => row.at >= start && row.at <= end),
          partial: start === today, trend: trend.rate, trendCount: trend.evaluated, trendPassed: trend.passed, trendCoveredDays };
      }),
      runs: lane.pr ? [] : (running ? [...recent, running].sort((a, b) => a.at - b.at) : recent).map(run),
    };
  });
}

export async function boundedBytes(stream) {
  const chunks = [];
  let length = 0;
  for await (const chunk of stream) {
    length += chunk.length;
    requireSnapshot(length <= maxCompressed, "compressed size limit");
    chunks.push(chunk);
  }
  return Buffer.concat(chunks, length);
}

async function github(url) {
  const response = await fetch(url, { signal: AbortSignal.timeout(15_000), redirect: "error" });
  if (!response.ok) throw new Error(`GitHub snapshot request failed (${response.status})`);
  return response;
}

function azArgs(resource, query) {
  return ["devops", "invoke", "--organization", azureOrg, "--area", "git", "--resource", resource,
    "--route-parameters", "project=internal", "repositoryId=microsoft-aspire", "--query-parameters", ...query, "--api-version", "7.1"];
}

export async function readSnapshot(provider, previous, now = Date.now, runAz = runAzureCli) {
  let revision, bytes;
  if (provider === "github") {
    const ref = await (await github(`https://api.github.com/repos/${repository}/git/ref/heads/${branch}`)).json();
    requireSnapshot(ref.ref === `refs/heads/${branch}` && ref.object?.type === "commit" && shaPattern.test(ref.object.sha), "invalid GitHub ref");
    revision = ref.object.sha;
    if (previous?.revision === revision) return previous;
    const response = await github(`https://raw.githubusercontent.com/${repository}/${revision}/ci-health-seed.json.gz`);
    bytes = await boundedBytes(response.body);
  } else {
    const refs = await runAz(azArgs("refs", [`filter=heads/${branch}`]));
    const matches = refs.value.filter((ref) => ref.name === `refs/heads/${branch}`);
    requireSnapshot(matches.length === 1 && shaPattern.test(matches[0].objectId), "invalid Azure ref");
    revision = matches[0].objectId;
    if (previous?.revision === revision) return previous;
    const dir = await mkdtemp(join(tmpdir(), "aspire-ci-snapshot-"));
    const file = join(dir, "ci-health-azure.json.gz");
    try {
      await runAz([...azArgs("items", ["path=/ci-health-azure.json.gz", `versionDescriptor.version=${revision}`,
        "versionDescriptor.versionType=commit", "download=true"]), "--accept-media-type", "application/octet-stream", "--out-file", file]);
      bytes = await boundedBytes(createReadStream(file));
    } finally {
      await rm(file, { force: true });
      await rmdir(dir);
    }
  }
  return { revision, ...decodeSnapshot(bytes, provider, now()) };
}
