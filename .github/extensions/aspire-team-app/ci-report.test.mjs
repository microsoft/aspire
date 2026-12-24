import assert from "node:assert/strict";
import { mkdir, rm, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import {
  findLatestAudit,
  freshnessOf,
  generationStatus,
  loadCiReport,
  parseLauncherResult,
  reportHtml,
  resetGenerationForTest,
  startGeneration,
} from "./ci-report.mjs";

const root = fileURLToPath(new URL("../../../artifacts/copilot-extension-ci-report-tests/", import.meta.url));

async function writeAudit(auditRoot, name, { passed = true, htmlPath, dataPath, repository = "microsoft/aspire", seed } = {}) {
  const dir = join(auditRoot, name);
  const work = join(dir, "work");
  await mkdir(work, { recursive: true });
  await writeFile(join(work, "index.html"), "<html><body><a href=\"#lane\">lane</a></body></html>");
  await mkdir(join(work, "lanes"), { recursive: true });
  await writeFile(join(work, "lanes", "github-ci-main.html"), "<html><body>lane card</body></html>");
  await writeFile(join(work, "pages-health.json"), JSON.stringify({ cutoff: "2026-12-14T17:00:00Z" }));
  await writeFile(join(dir, "run-summary.json"), JSON.stringify({
    repository,
    seed,
    gates: { passed, checks: {} },
    report_sha256: "abc",
    artifacts: {
      "index.html": htmlPath ?? join(work, "index.html"),
      lanes: join(work, "lanes"),
      "pages-health.json": dataPath ?? join(work, "pages-health.json"),
    },
  }));
  return dir;
}

test.after(() => rm(root, { recursive: true, force: true }));

test("loadCiReport includes the shared-cache cutoff and source from the report summary", async () => {
  const auditRoot = join(root, "published-seed");
  const repository = "microsoft/aspire";
  const seed = { kind: "published_seed", cutoff: "2026-12-14T15:17:00Z",
    repository: "radical/aspire", branch: "memory/ci-health" };
  await writeAudit(join(auditRoot, repository), "20261214T170000Z-team-canvas", { seed });
  const report = await loadCiReport({ ASPIRE_TEAM_CI_REPORT_AUDITS: auditRoot },
    { [repository]: { collection: "full", critical: [] } });
  assert.deepEqual(report.repositories[repository].report.seed, seed);
});

test("findLatestAudit picks the newest audit with passing gates and contained artifacts", async () => {
  const auditRoot = join(root, "latest");
  await rm(auditRoot, { recursive: true, force: true });
  await writeAudit(auditRoot, "20261214T080000Z-old");
  const outside = await writeAudit(auditRoot, "20261214T090000Z-other");
  await writeAudit(auditRoot, "20261214T100000Z-valid");
  await writeAudit(auditRoot, "20261214T110000Z-failed-gates", { passed: false });
  await writeAudit(auditRoot, "20261214T120000Z-escapes", { htmlPath: join(outside, "work", "index.html") });
  await mkdir(join(auditRoot, "20261214T130000Z-in-progress"), { recursive: true });
  await writeAudit(auditRoot, "20261214T140000Z-other-repo", { repository: "dotnet/aspire-samples" });

  const audit = await findLatestAudit(auditRoot, "microsoft/aspire");

  assert.equal(audit.name, "20261214T100000Z-valid");
});

test("loadCiReport reads each full-collection repository from its own runs folder", async () => {
  const auditRoot = join(root, "per-repo");
  await rm(auditRoot, { recursive: true, force: true });
  await writeAudit(join(auditRoot, "microsoft", "aspire"), "20261214T100000Z-a");
  await writeAudit(join(auditRoot, "dotnet", "aspire-samples"), "20261214T090000Z-s", { repository: "dotnet/aspire-samples" });
  const repositories = {
    "microsoft/aspire": { collection: "full", critical: [] },
    "dotnet/aspire-samples": { collection: "full", critical: [], config: "repos/dotnet-aspire-samples.json" },
    "microsoft/dcp": { collection: "recent" },
  };

  const data = await loadCiReport({ ASPIRE_TEAM_CI_REPORT_AUDITS: auditRoot }, repositories);

  assert.deepEqual(Object.entries(data.repositories).map(([name, repo]) => [name, repo.report.audit, repo.report.repository]), [
    ["microsoft/aspire", "20261214T100000Z-a", "microsoft/aspire"],
    ["dotnet/aspire-samples", "20261214T090000Z-s", "dotnet/aspire-samples"],
  ]);
});

test("findLatestAudit returns null when the audit root does not exist", async () => {
  assert.equal(await findLatestAudit(join(root, "missing")), null);
});

test("freshnessOf flags reports whose newest collection precedes the cutoff", () => {
  const stale = freshnessOf({
    cutoff: "2026-12-14T17:00:00Z",
    freshness: { cached_dates: ["2026-12-13"], collection_cutoffs: { "2026-12-13": "2026-12-14T10:00:00Z", "2026-12-12": "2026-12-13T10:00:00Z" } },
  });
  const fresh = freshnessOf({
    cutoff: "2026-12-14T17:00:00Z",
    freshness: { collection_cutoffs: { "2026-12-14": "2026-12-14T17:00:00Z" } },
  });

  assert.deepEqual(stale, { newestCollectionCutoff: "2026-12-14T10:00:00Z", stale: true, cachedDates: 1, mode: null });
  assert.equal(fresh.stale, false);
});

test("reportHtml serves the full page or one lane's page, with cross-origin links leaving the frame", async () => {
  const auditRoot = join(root, "html");
  const dir = await writeAudit(auditRoot, "20261214T100000Z-a");
  await writeFile(join(dir, "work", "outside.html"), "<html><body>not a lane</body></html>");
  const audit = { htmlPath: join(dir, "work", "index.html"), lanesDir: join(dir, "work", "lanes") };

  assert.match(await reportHtml(audit), /href="#lane"[\s\S]*a\.target='_blank'[\s\S]*<\/script><\/body><\/html>$/);
  assert.match(await reportHtml(audit, { lane: "github-ci-main" }), /lane card[\s\S]*a\.target='_blank'[\s\S]*<\/script><\/body><\/html>$/);
  assert.equal(await reportHtml(audit, { lane: "github-pr-ci" }), null);
  assert.equal(await reportHtml(audit, { lane: "../outside" }), null);
});

test("parseLauncherResult reads the final JSON line after progress output", () => {
  assert.deepEqual(parseLauncherResult("collecting...\n{\"ok\": true, \"seconds\": 73}\n"), { ok: true, seconds: 73 });
  assert.equal(parseLauncherResult("Traceback\nboom"), null);
});

test("startGeneration shares one run between concurrent requests and reports collector failures", async () => {
  resetGenerationForTest();
  const script = join(root, "collector", "run.py");
  await mkdir(join(root, "collector"), { recursive: true });
  await writeFile(script, "");
  const env = { ASPIRE_TEAM_CI_REPORT_SCRIPT: script, ASPIRE_TEAM_CI_REPORT_AUDITS: join(root, "gen-audits") };
  const repositories = {
    "microsoft/aspire": { collection: "full" },
    "dotnet/aspire-samples": { collection: "full", config: "repos/dotnet-aspire-samples.json" },
  };
  const calls = [];
  const run = async (file, args) => {
    calls.push([file, args]);
    return args.includes(join(root, "collector", "config.json"))
      ? { error: null, stdout: "{\"ok\": false, \"error\": \"report gates failed: date_coverage\"}\n", stderr: "" }
      : { error: null, stdout: "{\"ok\": true, \"repository\": \"dotnet/aspire-samples\", \"seconds\": 5}\n", stderr: "" };
  };
  const now = new Date("2026-12-14T17:00:00Z");

  const first = startGeneration({ repository: "microsoft/aspire", env, run, now, repositories });
  const second = startGeneration({ repository: "microsoft/aspire", env, run, repositories });
  const other = startGeneration({ repository: "dotnet/aspire-samples", env, run, now, repositories });
  const [result, otherResult] = await Promise.all([first.promise, other.promise]);

  assert.equal(first, second);
  assert.notEqual(first, other);
  assert.deepEqual(calls.map(([, args]) => args).sort(([,, left], [,, right]) => left.localeCompare(right)), [
    [script, "--out", join(root, "gen-audits", "dotnet", "aspire-samples", "20261214T170000Z-team-canvas"),
      "--config", join(root, "collector", "repos", "dotnet-aspire-samples.json")],
    [script, "--out", join(root, "gen-audits", "microsoft", "aspire", "20261214T170000Z-team-canvas"),
      "--config", join(root, "collector", "config.json")],
  ]);
  assert.equal(result.ok, false);
  assert.match(result.message, /report gates failed: date_coverage/);
  assert.equal(otherResult.ok, true);
  assert.throws(() => startGeneration({ repository: "microsoft/dcp", env, run, repositories }), /Not a full-collection repository/);
});

test("startGeneration explains a missing collector without running anything", async () => {
  resetGenerationForTest();
  let ran = false;
  const result = await startGeneration({
    repository: "microsoft/aspire",
    env: { ASPIRE_TEAM_CI_REPORT_SCRIPT: join(root, "no-collector", "run.py"), ASPIRE_TEAM_CI_REPORT_AUDITS: join(root, "x") },
    run: async () => { ran = true; return {}; },
  }).promise;

  assert.equal(ran, false);
  assert.match(result.message, /collector not found/);
});

test("startGeneration does not run the Aspire config for another full repository", async () => {
  resetGenerationForTest();
  const script = join(root, "explicit-config", "run.py");
  await mkdir(join(root, "explicit-config"), { recursive: true });
  await writeFile(script, "");
  let ran = false;
  const result = await startGeneration({
    repository: "dotnet/aspire-samples",
    repositories: { "dotnet/aspire-samples": { collection: "full" } },
    env: { ASPIRE_TEAM_CI_REPORT_SCRIPT: script, ASPIRE_TEAM_CI_REPORT_AUDITS: join(root, "x") },
    run: async () => { ran = true; return {}; },
  }).promise;

  assert.equal(ran, false);
  assert.equal(result.ok, false);
  assert.match(result.message, /requires an explicit config file for dotnet\/aspire-samples/);
  assert.equal(generationStatus("dotnet/aspire-samples").running, false);
});
