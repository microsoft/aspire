import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdir, mkdtemp, readFile, realpath, rm, stat, symlink, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { setImmediate, setTimeout } from "node:timers/promises";
import { gzipSync } from "node:zlib";
import test from "node:test";
import { createCiReport } from "./ci-report.mjs";
import { collectCiSnapshot } from "./ci-collect.mjs";
import { decodeSnapshot, readSnapshot, repository, snapshotLanes } from "./ci-snapshot.mjs";

const cutoff = "2026-12-14T18:00:00Z";
const now = Date.parse(cutoff);
const githubSource = "github:" + repository;
const revision = "1".repeat(40);
const dates = Array.from({ length: 14 }, (_, i) => `2026-12-${String(i + 1).padStart(2, "0")}`);

function coverage() {
  return { date_observed_at: Object.fromEntries(dates.map((day) => [day, day === "2026-12-14" ? cutoff : `${day}T23:59:59Z`])),
    last_full_reconciliation: "2026-12-14" };
}

function snapshot() {
  const pr = { id: "github-pr-ci", event: "pull_request", workflow: "ci.yml", provider: "github-actions",
    source_id: githubSource, attempt_one_population: true };
  const lanes = [
    ["github-ci-main", "ci.yml", "push", "main"],
    ["github-ci-release-123456789abc", "ci.yml", "push", "release/9.9"],
    ["github-ci-release-0123456789ab", "ci.yml", "push", "release/10.0"],
    ["github-outerloop-main", "tests-outerloop.yml", "schedule", "main"],
    ["github-deployment-tests-main", "deployment-tests.yml", "schedule", "main"],
    ["github-daily-smoke-main", "tests-daily-smoke.yml", "schedule", "main"],
  ].map(([id, workflow, event, branch]) => ({ id, workflow, event, branch, provider: pr.provider, source_id: githubSource,
    organization: null, project: null, definition_id: null, definition_name: null, diagnostics: false, eligible_reasons: [] }));
  const source = { evidence_parser_version: 3, graph_history_days: 21, rolling_window_days: 7, pr_ci: pr };
  const row = (id, day, initial, final, lane = lanes[0]) => ({
    id, identity: `${githubSource}:${id}`, source: pr.provider, source_id: githubSource, lane_id: lane.id,
    event: lane.event, workflow: lane.workflow, branch: "main", url: `https://github.com/${repository}/actions/runs/${id}`,
    created_at: `2026-12-${day}T${day === "12" ? "20" : "12"}:00:00Z`, counted: initial !== null, initial_attempt: initial === null ? null : 1,
    initial_conclusion: initial, final_conclusion: final, latest_attempt: initial === final || final === null ? 1 : 2,
    final_status: final ? "completed" : "in_progress", raw_reason: lane.event, raw_result: final,
    rerun_actor: null, initial_started_at: null, initial_completed_at: null,
  });
  const records = [row(1, "02", "success", "success"), row(2, "12", "failure", "success"),
    row(3, "14", "success", "success"), row(4, "14", null, null)];
  const evidence = { [`${githubSource}:2:1`]: { run_id: 2, created_at: records[1].created_at, failed_test_cases: 4 } };
  return {
    schema_version: 3, identity: { repository, source, history_retention_days: 90 }, collected_at: cutoff,
    state: {
      schema_version: 6, identity: { ...source, lanes }, records, pr_ci_records: [row(5, "14", "failure", "success", pr)],
      coverage: Object.fromEntries([...lanes, pr].map((lane) => [lane.id, coverage()])),
      release_discovery: { [`${githubSource}:ci.yml:push:release/*`]: { start: dates[0], through: dates.at(-1) } },
      evidence: { attempts: evidence },
    },
  };
}

function bytes(envelope) {
  // Fixtures use ASCII. Canonical key order is the publisher's wire format.
  const sort = (value) => Array.isArray(value) ? value.map(sort) :
    value && typeof value === "object" ? Object.fromEntries(Object.keys(value).sort().map((key) => [key, sort(value[key])])) : value;
  const sha256 = createHash("sha256").update(JSON.stringify(sort(envelope))).digest("hex");
  return gzipSync(JSON.stringify(sort({ ...envelope, sha256 })) + "\n");
}

const azureDiscoveryKey = "azure:dnceng/internal/1602:release/*";

function azureSnapshot(version, branch = "release/18.0") {
  const lanes = [
    ["azdo-internal-main", "main", 1602, "microsoft-aspire", ["batchedCI", "individualCI"]],
    ...(branch ? [[`azdo-internal-release-${branch.slice("release/".length)}`, branch, 1602, "microsoft-aspire", ["batchedCI", "individualCI"]]] : []),
    ["azdo-source-index-main", "main", 1693, "microsoft-aspire-source-index", ["schedule"]],
  ].map(([id, branch, definition_id, definition_name, eligible_reasons]) => ({
    id, branch, definition_id, definition_name, eligible_reasons, provider: "azure-devops",
    organization: "dnceng", project: "internal", event: "build", workflow: null, diagnostics: false,
    source_id: `azure:dnceng/internal/${definition_id}`,
  }));
  const fullCoverage = { date_observed_at: Object.fromEntries(Array.from({ length: 90 }, (_, i) => [
    new Date(now - (89 - i) * 86_400_000).toISOString().slice(0, 10), cutoff,
  ])), last_full_reconciliation: dates.at(-1) };
  const records = ["succeeded", "failed", "partiallySucceeded"].map((raw_result, i) => {
    const lane = lanes[0];
    const id = i + 1;
    const conclusion = raw_result === "failed" ? "failure" : "success";
    return { id, identity: `${lane.source_id}:${id}`, source: lane.provider, source_id: lane.source_id,
      lane_id: lane.id, event: lane.event, workflow: lane.workflow, branch: lane.branch,
      url: `https://dev.azure.com/dnceng/internal/_build/results?buildId=${id}`,
      created_at: `2026-12-14T1${id}:00:00Z`, initial_started_at: `2026-12-14T1${id}:01:00Z`,
      initial_completed_at: `2026-12-14T1${id}:03:00Z`, rerun_actor: null, counted: true,
      initial_attempt: 1, latest_attempt: 1, initial_conclusion: conclusion, final_conclusion: conclusion,
      final_status: "completed", raw_status: "completed", raw_reason: "individualCI", raw_result };
  });
  return {
    schema_version: version, provider: "azure-devops", organization: "dnceng", project: "internal", collected_at: cutoff,
    release_discovery: { [azureDiscoveryKey]: version === 4
      ? { source: "azure_repos_refs", repository_id: "bb1d539e-8ba7-44a7-8da5-8f2db45af04d", branch }
      : { start: Object.keys(fullCoverage.date_observed_at)[0], through: dates.at(-1) } },
    state: {
      schema_version: 6, identity: { history_retention_days: 90, lanes }, records,
      coverage: Object.fromEntries(lanes.map((lane) => [lane.id, structuredClone(fullCoverage)])),
      evidence: { schema_version: 3, parser_version: 3, selection_policy_version: 2, attempts: Object.fromEntries(records.map((row) => [
        `${row.identity}:1`, { identity: row.identity, lane_id: row.lane_id, created_at: row.created_at,
          initial_started_at: row.initial_started_at, initial_completed_at: row.initial_completed_at, initial_attempt: 1,
          run_id: row.id, kind: "other", reason: "no_recognized_result_files", failed_test_cases: 0, observed_at: cutoff,
          parser_version: 3, selection_policy_version: 2, retry_count: 0, retry_scopes: [] },
      ])) },
    },
    details: Object.fromEntries(records.map((row) => [row.identity, {
      build_number: String(row.id), source_version: "a".repeat(40), azure_times: {
        queue: row.created_at, start: row.initial_started_at, finish: row.initial_completed_at,
      },
    }])),
  };
}

test("Azure schema 4 reports the same scores as schema 3, including a quiet selected release", () => {
  const decode = (version, branch) => snapshotLanes(decodeSnapshot(gzipSync(JSON.stringify(azureSnapshot(version, branch))), "azure", now));
  const lanes = decode(4);
  assert.deepEqual(lanes, decode(3));
  assert.deepEqual(lanes.find((lane) => lane.id === "azdo-internal-main").current, { passed: 2, evaluated: 3, rate: 200 / 3 });
  assert.deepEqual(lanes.find((lane) => lane.group === "Release").current, { passed: 0, evaluated: 0, rate: null });
  assert.deepEqual(decode(4, null).map((lane) => lane.id), ["azdo-internal-main", "azdo-source-index-main"]);
});

test("Azure schema 4 rejects malformed release discovery, missing coverage and mismatched scope", () => {
  for (const [mutate, message] of [
    [(data) => { data.release_discovery[azureDiscoveryKey].source = "build_history"; }, /invalid Azure release discovery/],
    [(data) => { data.release_discovery[azureDiscoveryKey].repository_id = ""; }, /invalid Azure release discovery/],
    [(data) => { data.release_discovery[azureDiscoveryKey].branch = "release/17.0"; }, /release discovery does not match/],
    [(data) => { data.release_discovery[azureDiscoveryKey].branch = null; }, /release discovery does not match/],
    [(data) => { delete data.state.coverage["azdo-internal-main"].date_observed_at[dates[0]]; }, /incomplete Azure lane coverage/],
    [(data) => { data.state.identity.lanes[0].definition_id = 12; }, /unexpected Azure lane/],
    [(data) => { data.state.records[0].url = "https://dev.azure.com/dnceng/public/_build/results?buildId=1"; }, /outside lane scope/],
  ]) {
    const data = azureSnapshot(4);
    mutate(data);
    assert.throws(() => decodeSnapshot(gzipSync(JSON.stringify(data)), "azure", now), message);
  }
});

test("snapshot scores first attempts, not final reruns, and distinguishes quiet days from missing coverage", () => {
  const envelope = snapshot();
  envelope.state.evidence.attempts[`${githubSource}:2:1`].failed_test_cases_lower_bound = true;
  delete envelope.state.coverage["github-ci-main"].date_observed_at["2026-12-09"];
  const lanes = snapshotLanes(decodeSnapshot(bytes(envelope), "github", now));
  const main = lanes.find((lane) => lane.id === "github-ci-main");
  assert.equal(main.provider, "github-actions");
  assert.deepEqual(main.last48h, { passed: 1, evaluated: 2, rate: 50 });
  assert.equal(main.current, null);
  assert.deepEqual(main.prior, { passed: 1, evaluated: 1, rate: 100 });
  assert.equal(main.daily.length, 21);
  assert.deepEqual(main.daily.filter(({ date }) => ["2026-12-09", "2026-12-10"].includes(date))
    .map(({ date, passed, failed }) => [date, passed, failed]),
    [["2026-12-09", null, null], ["2026-12-10", 0, 0]]);
  assert.deepEqual(main.runs.map(({ initial, status, failedTests }) => [initial, status, failedTests]), [
    ["success", undefined, null], ["failure", undefined, 4], ["success", undefined, null], [null, "running", null],
  ]);
  assert.equal(main.runs.find((run) => run.failedTests === 4).failedTestsLowerBound, true);
  assert.equal(main.buildNotes.hasGaps, true);
  assert.equal(main.buildNotes.latest.running, false);
  assert.deepEqual(lanes.filter((lane) => lane.group === "Release").map((lane) => lane.label), ["GitHub CI — release/10.0"]);
  const pr = lanes.find((lane) => lane.id === "github-pr-ci");
  assert.deepEqual([pr.current.rate, pr.afterReruns, pr.runs], [0, 1, []]);
});

test("snapshot rejects foreign run links, mismatched populations and observations after publication", () => {
  for (const mutate of [
    (data) => { data.state.records[0].url = "https://github.com/another/repository/actions/runs/1"; },
    (data) => { data.state.records[0].lane_id = "github-deployment-tests-main"; },
    (data) => { data.state.coverage["github-ci-main"].date_observed_at["2026-12-14"] = "2026-12-14T18:01:00Z"; },
  ]) {
    const data = snapshot();
    mutate(data);
    assert.throws(() => decodeSnapshot(bytes(data), "github", now), /Invalid CI snapshot/);
  }
  assert.throws(() => decodeSnapshot(gzipSync(JSON.stringify({ ...snapshot(), sha256: "bad" })), "github", now), /checksum mismatch/);
});

test("publisher release variants are accepted without displacing the displayed release, and active reruns keep their first try", () => {
  const data = snapshot();
  for (const [index, branch] of ["release/preview", "release/13.2.1"].entries()) {
    const lane = { ...data.state.identity.lanes[1], branch, id: `github-ci-release-${String(index).repeat(12)}` };
    data.state.identity.lanes.push(lane);
    data.state.coverage[lane.id] = coverage();
  }
  const row = data.state.records[1];
  row.final_status = "in_progress";
  row.final_conclusion = row.raw_result = null;
  const lanes = snapshotLanes(decodeSnapshot(bytes(data), "github", now));
  assert.deepEqual(lanes.filter((lane) => lane.group === "Release").map((lane) => lane.label), ["GitHub CI — release/10.0"]);
  const runs = lanes.find((lane) => lane.id === "github-ci-main").runs.filter((run) => run.url === row.url);
  assert.deepEqual(runs.map(({ initial, running, status }) => [initial, running, status]), [["failure", true, undefined]]);
});

test("Overview gates push lanes at 75% and uses older scheduled runs to fill the sample", () => {
  const data = snapshot();
  const push = data.state.identity.lanes[0];
  const scheduled = data.state.identity.lanes.find((lane) => lane.event === "schedule");
  const counts = (lane, outcomes) => outcomes.map(([day, outcome], index) => {
    const id = (lane === push ? 100 : 200) + index;
    return { ...data.state.records[0], id, identity: `${githubSource}:${id}`,
      url: `https://github.com/${repository}/actions/runs/${id}`, lane_id: lane.id,
      created_at: `2026-12-${day}T10:00:00Z`, workflow: lane.workflow, event: lane.event, raw_reason: lane.event,
      initial_conclusion: outcome, final_conclusion: outcome, raw_result: outcome };
  });
  const results = () => Object.fromEntries(snapshotLanes(decodeSnapshot(bytes(data), "github", now))
    .map((lane) => [lane.id, lane.overview]));
  data.state.records = [...counts(push, [["02", "failure"], ["11", "success"], ["12", "success"], ["13", "failure"], ["14", "success"]]),
    ...counts(scheduled, [["03", "failure"], ["06", "failure"], ["14", "success"]])];
  assert.deepEqual(results()[push.id], { broken: false, passed: 3, evaluated: 4, rate: 75, window: "Last 7 days" });
  assert.deepEqual(results()[scheduled.id], { broken: true, passed: 1, evaluated: 3, rate: 100 / 3, window: "Last 3 runs" });
  data.state.records = [...counts(push, [["12", "failure"], ["13", "success"], ["14", "failure"]]),
    ...counts(scheduled, [["06", "success"], ["14", "failure"]])];
  assert.equal(results()[push.id].broken, true);
  assert.deepEqual(results()[scheduled.id], {
    broken: true, passed: 0, evaluated: 1, rate: 0, window: "Latest observed first try",
  });
});

test("chart trend pools covered runs across a gap until the trailing window is empty", () => {
  const cutoff = Date.parse("2026-12-14T18:00:00Z");
  const dates = Array.from({ length: 14 }, (_, i) => `2026-12-${String(i + 1).padStart(2, "0")}`);
  const covered = new Map(dates.filter((day) => day !== "2026-12-04").map((day) => [day, Date.parse(day + "T18:00:00Z")]));
  const records = [[3, "success"], [4, "failure"], [5, "failure"]].map(([day, initial]) => ({
    at: Date.UTC(2026, 11, day, 12), initial, counted: true,
  }));
  const [lane] = snapshotLanes({ cutoff, lanes: [{
    id: "github-ci-main", provider: "github-actions", group: "Main", covered, records,
  }] });
  const days = lane.daily.filter(({ date }) => date >= "2026-12-04");
  assert.deepEqual(days.map(({ trend }) => trend), [100, 50, 50, 50, 50, 50, 0, 0, null, null, null]);
  assert.deepEqual(days.map(({ trendCoveredDays }) => trendCoveredDays), [3, 4, 5, 6, 6, 6, 6, 7, 7, 7, 7]);
  assert.deepEqual(days.slice(0, 2).map(({ passed, failed }) => [passed, failed]), [[null, null], [0, 1]]);
});

test("Overview rates enough observed first tries despite a gap in a push lane", () => {
  const covered = new Map(dates.filter((day) => day !== "2026-12-10")
    .map((day) => [day, Date.parse(day + "T18:00:00Z")]));
  const records = [[8, "failure"], [9, "failure"], [12, "failure"], [14, "success"]].map(([day, initial]) => ({
    at: Date.UTC(2026, 11, day, 12), initial, counted: true,
  }));
  const [lane] = snapshotLanes({ cutoff: now, lanes: [{
    id: "github-ci-main", provider: "github-actions", group: "Main", cadence: "week", covered, records,
  }] });
  assert.equal(lane.current, null);
  assert.deepEqual(lane.overview, { passed: 1, evaluated: 4, rate: 25, broken: true,
    window: "Last 7 days (6 of 7 days covered)" });
});

test("build notes select the latest completion even if it was not rated", () => {
  const [lane] = snapshotLanes({ cutoff: now, lanes: [{
    id: "github-ci-main", provider: "github-actions", group: "Main",
    covered: new Map([["2026-12-14", now]]),
    records: [{ at: now - 2, final: "success", initial: "success", counted: true },
      { at: now - 1, final: "timed_out" }, { at: now, final: null, running: true }],
  }] });
  assert.equal(lane.buildNotes.latest.final, "timed_out");
});

test("a waiting run appears before later completed first tries", () => {
  const envelope = snapshot();
  envelope.state.records[3].created_at = "2026-12-13T12:00:00Z";
  const main = snapshotLanes(decodeSnapshot(bytes(envelope), "github", now)).find((lane) => lane.id === "github-ci-main");
  assert.deepEqual(main.runs.map(({ url, status }) => [url.split("/").at(-1), status]), [
    ["1", undefined], ["2", undefined], ["4", "running"], ["3", undefined],
  ]);
});

test("collector rejects a checkout alias of the session workspace before launching", async (t) => {
  const dir = await mkdtemp(join(tmpdir(), "ci-session-test-"));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const workspace = join(dir, "workspace");
  await mkdir(join(workspace, "subdir"), { recursive: true });
  await mkdir(join(workspace, "sibling"));
  await writeFile(join(workspace, ".git"), "gitdir: ../administrative-dir\n");
  const alias = join(dir, "alias");
  await symlink(workspace, alias, process.platform === "win32" ? "junction" : "dir");
  let launches = 0;
  await assert.rejects(collectCiSnapshot(alias, "selected", {
    sessionDirectory: join(workspace, "subdir"), run: async () => { launches++; },
  }), { code: "session_checkout" });
  await assert.rejects(collectCiSnapshot(join(workspace, "sibling"), "selected", {
    sessionDirectory: join(workspace, "subdir"), run: async () => { launches++; },
  }), { code: "session_checkout" });
  assert.equal(launches, 0);
});

test("configured checkout runs only the read-only collector with the selected token and cleans its output", async (t) => {
  const checkout = await mkdtemp(join(tmpdir(), "ci-trusted-test-"));
  t.after(() => rm(checkout, { recursive: true, force: true }));
  let output;
  const result = await collectCiSnapshot(checkout, "selected", { sessionDirectory: resolve("."), now: () => now, run: async (command, args, options) => {
    output = args[args.indexOf("--out-dir") + 1];
    assert.equal(command, "dotnet");
    assert.deepEqual(args, ["run", "--disable-build-servers", "--project", "tools/CiHealth", "--", "collect", "--config",
      "tools/CiHealth/config.json", "--out-dir", output, "--remote", "https://github.com/microsoft/aspire.git"]);
    assert.equal(options.cwd, await realpath(checkout));
    assert.equal(options.env.GH_TOKEN, "selected");
    assert.equal(options.env.AZURE_DEVOPS_EXT_PAT, undefined);
    assert.equal(options.timeout, 15 * 60_000);
    await writeFile(join(output, "ci-health-seed.json.gz"), bytes(snapshot()));
  } });
  assert.equal(result.cutoff, now);
  await assert.rejects(stat(output), { code: "ENOENT" });
});

test("the collection deadline stops a launcher and its child before removing output", { skip: process.platform === "win32" }, async (t) => {
  const checkout = await mkdtemp(join(tmpdir(), "ci-timeout-test-"));
  t.after(() => rm(checkout, { recursive: true, force: true }));
  const dotnet = join(checkout, ".dotnet");
  await mkdir(dotnet);
  const launcher = `#!${process.execPath}
    const { spawn } = require("node:child_process");
    const { writeFileSync } = require("node:fs");
    const { join } = require("node:path");
    const out = process.argv[process.argv.indexOf("--out-dir") + 1];
    spawn(process.execPath, ["-e", \`
      const { writeFileSync } = require("node:fs");
      writeFileSync("ready", process.argv[1]);
      setTimeout(() => writeFileSync("escaped", "alive"), 1200);
    \`, out], { stdio: "inherit" });
    setInterval(() => {}, 1000);
  `;
  await writeFile(join(dotnet, "dotnet"), launcher, { mode: 0o700 });
  await assert.rejects(collectCiSnapshot(checkout, "selected", { sessionDirectory: resolve("."), timeout: 1000 }),
    { code: "collection_timeout" });
  const output = await readFile(join(checkout, "ready"), "utf8");
  await assert.rejects(stat(output), { code: "ENOENT" });
  await setTimeout(400);
  await assert.rejects(stat(join(checkout, "escaped")), { code: "ENOENT" });
});

test("disabling Health during the GitHub check prevents the Azure read and top-up", async () => {
  let enabled = true;
  const calls = [];
  const state = createCiReport({ now: () => now, read: async (provider) => {
    calls.push(provider);
    enabled = false;
    return { revision, cutoff: now, lanes: [] };
  } });
  state.start({ automatic: false, allowed: async () => enabled, collect: async () => { calls.push("collect"); } });
  await setImmediate();
  assert.deepEqual(calls, ["github"]);
  assert.equal(state.load().repositories[repository].report, null);
});

test("a failed explicit top-up keeps the published report and explains the fallback", async () => {
  const state = createCiReport({ now: () => now, read: async () => ({ revision, cutoff: now, lanes: [] }) });
  state.start({ automatic: false, collect: async () => { throw new Error("missing SDK"); } });
  await setImmediate();
  const result = state.load().repositories[repository];
  assert.equal(result.generation.last.ok, true);
  assert.match(result.report.collectionMessage, /check the configured checkout, SDK and GitHub account/);
});

test("GitHub download uses the verified commit and skips unchanged revisions", async (t) => {
  const calls = [];
  t.mock.method(globalThis, "fetch", async (url) => {
    calls.push(url);
    if (url.startsWith("https://api.github.com/")) {
      return Response.json({ ref: "refs/heads/memory/ci-health", object: { type: "commit", sha: revision } });
    }
    return new Response(bytes(snapshot()));
  });
  const published = await readSnapshot("github", null, () => now);
  assert.equal(await readSnapshot("github", published, () => now), published);
  assert.deepEqual(calls, [
    "https://api.github.com/repos/microsoft/aspire/git/ref/heads/memory/ci-health",
    `https://raw.githubusercontent.com/microsoft/aspire/${revision}/ci-health-seed.json.gz`,
    "https://api.github.com/repos/microsoft/aspire/git/ref/heads/memory/ci-health",
  ]);
});

test("Azure downloads schema 3 at the resolved commit, skips unchanged reads and rejects foreign runs", async () => {
  const data = azureSnapshot(3);
  const calls = [];
  const runAz = async (args) => {
    const resource = args[args.indexOf("--resource") + 1];
    const query = args.slice(args.indexOf("--query-parameters") + 1, args.indexOf("--api-version"));
    calls.push([resource, ...query]);
    if (resource === "refs") return { value: [
      { name: "refs/heads/memory/ci-health-extra", objectId: "2".repeat(40) },
      { name: "refs/heads/memory/ci-health", objectId: revision },
    ] };
    await writeFile(args[args.indexOf("--out-file") + 1], gzipSync(JSON.stringify(data)));
  };
  const published = await readSnapshot("azure", null, () => now, runAz);
  assert.equal(published.revision, revision);
  assert.deepEqual(snapshotLanes(published).find((lane) => lane.id === "azdo-internal-main").current,
    { passed: 2, evaluated: 3, rate: 200 / 3 });
  assert.equal(await readSnapshot("azure", published, () => now, runAz), published);
  assert.deepEqual(calls, [
    ["refs", "filter=heads/memory/ci-health"],
    ["items", "path=/ci-health-azure.json.gz", `versionDescriptor.version=${revision}`, "versionDescriptor.versionType=commit", "download=true"],
    ["refs", "filter=heads/memory/ci-health"],
  ]);
  data.state.records[0].raw_reason = "manual";
  await assert.rejects(readSnapshot("azure", null, () => now, runAz), /invalid Azure outcome/);
});

test("automatic checks back off unavailable Azure, manual retries immediately, and failed GitHub refresh keeps the report", async () => {
  const calls = [];
  let time = now;
  let denyGitHub = false;
  let denyAzure = true;
  const state = createCiReport({ now: () => time, read: async (provider) => {
    calls.push(provider);
    if (provider === "github" && denyGitHub || provider === "azure" && denyAzure) throw new Error("network");
    return { revision, cutoff: now, lanes: [] };
  } });
  const result = () => state.load().repositories[repository];
  assert.equal(state.start({ automatic: true }), true);
  assert.equal(state.start({ automatic: false }), false);
  await setImmediate();
  assert.equal(result().report.azureAccess.reason, "snapshot_unavailable");
  assert.equal(state.start({ automatic: true }), false);
  time += 10 * 60_000;
  assert.equal(state.start({ automatic: true }), true);
  await setImmediate();
  assert.deepEqual(calls, ["github", "azure", "github"]);
  denyAzure = false;
  assert.equal(state.start({ automatic: false }), true);
  await setImmediate();
  const good = result().report;
  assert.equal(good.azureAccess, null);
  assert.equal(good.azureCutoff, cutoff.replace("Z", ".000Z"));
  assert.deepEqual(calls.slice(-2), ["github", "azure"]);
  denyGitHub = true;
  assert.equal(state.start({ automatic: false }), true);
  await setImmediate();
  assert.deepEqual(result().report, good);
  assert.equal(result().generation.last.ok, false);
});

test("explicit top-up joins an in-flight automatic check once", async () => {
  let finishGitHub;
  const calls = [];
  const published = { revision, cutoff: now, lanes: [] };
  const state = createCiReport({ now: () => now, read: async (provider) => {
    calls.push(provider);
    return provider === "azure" ? published : new Promise((resolve) => { finishGitHub = resolve; });
  } });
  const topUp = { automatic: false, collect: async () => {
    calls.push("collect");
    return { ...published, revision: "local", cutoff: now + 1000 };
  } };
  assert.equal(state.start({ automatic: true }), true);
  assert.deepEqual(calls, ["github"]);
  const active = () => state.load().repositories[repository];
  const audit = active().generation.audit;
  assert.equal(state.start(topUp), true);
  assert.equal(state.start(topUp), false);
  finishGitHub(published);
  await setImmediate();
  assert.deepEqual(calls, ["github", "azure", "collect"]);
  assert.equal(active().generation.last.audit, audit);
  assert.match(active().report.audit, /^local:/);
});

test("published snapshot refreshes continue while an explicit collector is stalled", async () => {
  let time = now;
  let finishCollection;
  let collections = 0;
  const state = createCiReport({ now: () => time, read: async (provider) => ({
    revision: `${provider}-${time}`, cutoff: time, lanes: [],
  }) });
  const active = () => state.load().repositories[repository];
  const collect = () => new Promise((resolve) => { collections++; finishCollection = resolve; });
  assert.equal(state.start({ automatic: false, collect }), true);
  await setImmediate();
  assert.match(active().report.audit, new RegExp(`^github-${now}:azure-${now}$`));
  assert.equal(active().generation.collecting, true);
  const collectionAudit = active().generation.audit;
  time += 30 * 60_000;
  assert.equal(state.start({ automatic: false, collect }), true);
  const checkAudit = active().generation.audit;
  assert.notEqual(checkAudit, collectionAudit);
  assert.equal(active().generation.collectionAudit, collectionAudit);
  await setImmediate();
  assert.match(active().report.audit, new RegExp(`^github-${time}:azure-${time}$`));
  assert.equal(active().generation.last.audit, checkAudit);
  assert.equal(collections, 1);
  finishCollection({ revision: "older-local", cutoff: now + 1000, lanes: [] });
  await setImmediate();
  assert.match(active().report.audit, new RegExp(`^github-${time}:azure-${time}$`));
  assert.equal(active().generation.running, false);
});

test("a snapshot published during download is validated against the read time", async () => {
  let time = now - 1000;
  const calls = [];
  const state = createCiReport({ now: () => time, read: async (provider, previous, clock) => {
    calls.push(provider);
    time += 1000;
    const cutoff = now + (provider === "azure" ? 1000 : 0);
    if (cutoff > (typeof clock === "function" ? clock() : clock)) throw new Error("future cutoff");
    return { revision, cutoff, lanes: [] };
  } });
  assert.equal(state.start({ automatic: true }), true);
  await setImmediate();
  assert.equal(state.load().repositories[repository].report.azureAccess, null);
  time += 10 * 60_000;
  assert.equal(state.start({ automatic: true }), true);
  await setImmediate();
  assert.deepEqual(calls, ["github", "azure", "github", "azure"]);
});

test("first-load GitHub failure does not suppress the Azure snapshot", async () => {
  const state = createCiReport({ now: () => now, read: async (provider) => {
    if (provider === "github") throw new Error("network");
    return { revision, cutoff: now, lanes: [] };
  } });
  state.start({ automatic: false });
  await setImmediate();
  const result = state.load().repositories[repository];
  assert.equal(result.report.cutoff, null);
  assert.equal(result.report.azureCutoff, new Date(now).toISOString());
  assert.equal(result.generation.last.code, "github_snapshot_unavailable");
});
