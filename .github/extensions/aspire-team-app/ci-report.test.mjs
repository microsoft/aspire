import assert from "node:assert/strict";
import { mkdir, realpath, rm, symlink, writeFile } from "node:fs/promises";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import {
  ciGitHubTokens,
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

test("findLatestAudit accepts a symlinked runs root but skips artifacts outside the audit", async () => {
  const actualRoot = join(root, "canonical-audits");
  await mkdir(actualRoot, { recursive: true });
  const canonical = await realpath(actualRoot);
  const alias = join(root, "linked-audits");
  await symlink(canonical, alias, "junction");
  const valid = await writeAudit(canonical, "20261214T100000Z-valid");
  const newerName = "20261214T110000Z-escaped";
  const linkedWork = join(canonical, newerName, "outside");
  await writeAudit(canonical, newerName, { htmlPath: join(linkedWork, "index.html") });
  await symlink(join(valid, "work"), linkedWork, "junction");

  const audit = await findLatestAudit(alias, "microsoft/aspire");

  assert.equal(audit?.name, "20261214T100000Z-valid");
  assert.match(await reportHtml(audit, { lane: "github-ci-main" }), /lane card/);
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
  await mkdir(join(root, "collector", "repos"), { recursive: true });
  await writeFile(script, "");
  await writeFile(join(root, "collector", "config.json"), JSON.stringify({ sources: [] }));
  await writeFile(join(root, "collector", "repos", "dotnet-aspire-samples.json"), JSON.stringify({ sources: [] }));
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

  const first = startGeneration({ repository: "microsoft/aspire", githubTokens: ["account-token"], env, run, now, repositories });
  const second = startGeneration({ repository: "microsoft/aspire", githubTokens: ["account-token"], env, run, repositories });
  const other = startGeneration({ repository: "dotnet/aspire-samples", githubTokens: ["account-token"], env, run, now, repositories });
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
    githubTokens: ["account-token"],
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
    githubTokens: ["account-token"],
    repositories: { "dotnet/aspire-samples": { collection: "full" } },
    env: { ASPIRE_TEAM_CI_REPORT_SCRIPT: script, ASPIRE_TEAM_CI_REPORT_AUDITS: join(root, "x") },
    run: async () => { ran = true; return {}; },
  }).promise;

  assert.equal(ran, false);
  assert.equal(result.ok, false);
  assert.match(result.message, /requires an explicit config file for dotnet\/aspire-samples/);
  assert.equal(generationStatus("dotnet/aspire-samples").running, false);
});

test("CI collection selects active github.com credentials for the watched repository", async () => {
  const auth = {
    accounts: [
      { id: "one", active: true, status: "partial", login: "one", host: "github.com", repos: ["Microsoft/Aspire"] },
      { id: "two", active: true, status: "ok", login: "two", host: "github.com", repos: ["microsoft/aspire"] },
      { id: "off", active: false, status: "ok", login: "off", host: "github.com", repos: ["microsoft/aspire"] },
      { id: "enterprise", active: true, status: "ok", login: "enterprise", host: "example.ghe.com", repos: ["microsoft/aspire"] },
      { id: "other", active: true, status: "ok", login: "other", host: "github.com", repos: ["microsoft/dcp"] },
      { id: "failed", active: true, status: "failed", login: "failed", host: "github.com", repos: ["microsoft/aspire"] },
    ],
    tokenById: new Map(["one", "two", "off", "enterprise", "other", "failed"].map((id) => [id, id + "-token"])),
  };
  assert.deepEqual(ciGitHubTokens(auth, "microsoft/aspire"), ["one-token", "two-token"]);
  assert.deepEqual(ciGitHubTokens(auth, "dotnet/aspire"), []);
  resetGenerationForTest();
  const missing = await startGeneration({ repository: "microsoft/aspire", githubTokens: [] }).promise;
  assert.equal(missing.ok, false);
  assert.equal(missing.code, "github_auth_required");
  assert.match(missing.message, /GitHub token is required.*Accounts/);
  assert.deepEqual(generationStatus("microsoft/aspire").last, missing);
});

test("CI collection preserves provider authentication errors and hides raw tracebacks", async () => {
  resetGenerationForTest();
  const folder = join(root, "auth-failure");
  const script = join(folder, "run.py");
  await mkdir(folder, { recursive: true });
  await writeFile(script, "");
  await writeFile(join(folder, "config.json"), JSON.stringify({ sources: [] }));
  const options = { repository: "microsoft/aspire", githubTokens: ["account-token"],
    env: { ASPIRE_TEAM_CI_REPORT_SCRIPT: script, ASPIRE_TEAM_CI_REPORT_AUDITS: join(folder, "audits") } };
  const message = "Azure DevOps authentication is required. Run az login or set AZURE_DEVOPS_EXT_PAT.";
  const failure = await startGeneration({ ...options, run: async () => ({
    stdout: JSON.stringify({ ok: false, code: "azdo_auth_required", error: message }),
  }) }).promise;
  assert.equal(failure.ok, false);
  assert.equal(failure.code, "azdo_auth_required");
  assert.match(failure.message, /Azure DevOps authentication is required.*az login.*AZURE_DEVOPS_EXT_PAT/);
  const crash = await startGeneration({ ...options, run: async () => ({
    error: new Error("failed"), stdout: "", stderr: "Traceback (most recent call last):\ninternal paths",
  }) }).promise;
  assert.match(crash.message, /collector exited without a structured result/);
  assert.doesNotMatch(crash.message, /Traceback|internal paths/);
  const structuredCrash = await startGeneration({ ...options, run: async () => ({
    stdout: JSON.stringify({ ok: false, error: "Traceback (most recent call last):\ninternal paths" }),
  }) }).promise;
  assert.match(structuredCrash.message, /collector exited without a structured result/);
  assert.doesNotMatch(structuredCrash.message, /Traceback|internal paths/);
});

test("CI collection passes only selected GitHub tokens and Azure CLI settings without exposing secrets in errors", async () => {
  resetGenerationForTest();
  const script = join(root, "credential-test", "run.py");
  await mkdir(join(root, "credential-test"), { recursive: true });
  await writeFile(script, "");
  await writeFile(join(root, "credential-test", "config.json"), JSON.stringify({ sources: [{ provider: "azure-devops" }] }));
  const env = {
    ASPIRE_TEAM_CI_REPORT_SCRIPT: script,
    ASPIRE_TEAM_CI_REPORT_AUDITS: join(root, "credential-audits"),
    GH_TOKEN: "unselected-github-token",
    COPILOT_GH_ACCOUNT_github_2E_com_other: "unselected-copilot-token",
    GH_HOST: "enterprise.example",
    AZURE_DEVOPS_EXT_PAT: "azure-private-token",
    COPILOT_AGENT_SESSION_ID: "correlation",
  };
  let observed;
  let azureEnvironment;
  const generation = startGeneration({
    repository: "microsoft/aspire", githubTokens: ["selected-token"], env,
    resolveAzure: async (resolvedEnv) => {
      azureEnvironment = resolvedEnv;
      return { path: "/cli/python", prefixArgs: ["-IBm", "azure.cli"] };
    },
    run: async (_file, args, options) => {
      observed = { args, env: options.env };
      return { stdout: JSON.stringify({ ok: false, error: "selected-token azure-private-token" }), stderr: "" };
    },
  });
  const result = await generation.promise;
  assert.deepEqual(JSON.parse(observed.env.ASPIRE_TEAM_CI_GITHUB_TOKENS), ["selected-token"]);
  assert.equal(observed.env.AZURE_DEVOPS_EXT_PAT, "azure-private-token");
  assert.equal(observed.env.AZURE_EXTENSION_USE_DYNAMIC_INSTALL, "no");
  assert.equal(observed.env.COPILOT_AGENT_SESSION_ID, undefined);
  assert.equal(observed.env.GH_TOKEN, undefined);
  assert.equal(observed.env.GH_HOST, undefined);
  assert.equal(observed.env.COPILOT_GH_ACCOUNT_github_2E_com_other, undefined);
  assert.equal(azureEnvironment.ASPIRE_TEAM_CI_GITHUB_TOKENS, undefined);
  assert.deepEqual(JSON.parse(observed.env.ASPIRE_TEAM_CI_AZURE_COMMAND), ["/cli/python", "-IBm", "azure.cli"]);
  assert.equal(observed.args.some((arg) => arg.includes("selected-token") || arg.includes("azure-private-token")), false);
  assert.match(result.message, /\[REDACTED\] \[REDACTED\]/);
});
