// CI health reports for repositories with full collection (`collection: "full"` in
// ciHealthRepositories).
//
// ci-health/run.py, this extension's copy of the Rolling CI Health collector, collects
// GitHub Actions and Azure DevOps runs, renders the report, and assigns every lane its
// status. This module only reads finished runs and, on request, starts a new one. Runs
// are preparation only: nothing is published and no issue is touched.
//
// Each repository has its own runs folder, <audit root>/<owner>/<name>/, and its own
// generation; run.py keeps a separate collection cache per repository.
//
// Each run directory written by `run.py --out <dir> --config <lanes>` contains:
//   <dir>/run-summary.json          { repository, gates: { passed, checks }, report_sha256,
//                                     artifacts: { "index.html", "lanes", "pages-health.json" }, ... }
//   <dir>/work/index.html           full self-contained report
//   <dir>/work/lanes/<lane id>.html one lane's card (chart, latest builds), shown under its table row
//   <dir>/work/pages-health.json    report data, including `lanes`: one status per lane

import { execFile } from "node:child_process";
import { lstat, readdir, readFile, realpath, stat } from "node:fs/promises";
import { homedir } from "node:os";
import { dirname, join, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { azureCliEnvironment, resolveAzureCollectionCli } from "./azure-devops.mjs";
import { ciHealthRepositories } from "./constants.mjs";

const AUDIT_NAME = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;
const TIMESTAMPED_AUDIT = /^\d{8}T\d{6}Z/;
// run.py keeps only the newest few runs; the bound guards against a hand-filled directory.
const MAX_AUDITS_SCANNED = 60;
// A full collection after a long gap can take tens of minutes; a cached incremental run
// takes about 90 seconds. Kill a stuck run rather than leaving the button disabled forever.
const GENERATE_TIMEOUT_MS = 45 * 60 * 1000;

export function ciReportPaths(env = process.env) {
  const base = join(homedir(), ".local", "share", "github-workflows");
  return {
    auditRoot: env.ASPIRE_TEAM_CI_REPORT_AUDITS || join(base, "aspire-team-ci-health-runs"),
    script: env.ASPIRE_TEAM_CI_REPORT_SCRIPT || join(dirname(fileURLToPath(import.meta.url)), "ci-health", "run.py"),
    python: env.ASPIRE_TEAM_CI_REPORT_PYTHON || "python3",
  };
}

const REPOSITORY = /^[A-Za-z0-9][A-Za-z0-9-]*\/[A-Za-z0-9._-]+$/;

// Repositories configured for full collection, e.g. ["microsoft/aspire"].
export function fullRepositories(repositories = ciHealthRepositories) {
  return Object.keys(repositories).filter((name) => REPOSITORY.test(name) && repositories[name].collection === "full");
}

export function runsDir(auditRoot, repository) {
  const [owner, name] = repository.split("/");
  return join(auditRoot, owner, name);
}

// The lane configuration for a repository, relative to ci-health/; config.json is microsoft/aspire's.
function configPath(script, repository, repositories) {
  const config = repositories[repository]?.config;
  if (typeof config === "string" && config.trim()) return join(dirname(script), config);
  if (repository === "microsoft/aspire") return join(dirname(script), "config.json");
  return null;
}

function inside(dir, file) {
  const root = resolve(dir) + sep;
  return resolve(file).startsWith(root);
}

async function resolveInside(dir, file) {
  if (typeof file !== "string" || !file) return null;
  try {
    const actual = await realpath(file);
    return inside(dir, actual) ? actual : null;
  } catch (error) {
    if (["ENOENT", "ENOTDIR", "ELOOP"].includes(error.code)) return null;
    throw error;
  }
}

async function isFile(path) {
  try {
    return (await stat(path)).isFile();
  } catch {
    return false;
  }
}

async function isDirectory(path) {
  try {
    return (await stat(path)).isDirectory();
  } catch {
    return false;
  }
}

// Lane ids are lowercase slugs such as "github-ci-release-c6ed295dad96"; anything else
// could name a file outside the run's lanes directory.
const LANE_ID = /^[a-z0-9][a-z0-9-]{0,127}$/;

// Returns the audit only when the launcher recorded passing gates and both artifacts exist
// inside that audit. Anything else (in-progress run, failed gate, moved files) is skipped so
// the page never shows a report the launcher did not validate.
export async function readAudit(auditRoot, name, repository) {
  if (!AUDIT_NAME.test(name)) return null;
  const entry = join(auditRoot, name);
  let dir;
  let summary;
  try {
    if (!(await lstat(entry)).isDirectory()) return null;
    // Python writes canonical artifact paths even when the configured runs root is a symlink.
    dir = await realpath(entry);
    const summaryPath = await resolveInside(dir, join(dir, "run-summary.json"));
    if (!summaryPath) return null;
    summary = JSON.parse(await readFile(summaryPath, "utf8"));
  } catch {
    return null;
  }
  if (summary?.gates?.passed !== true || typeof summary.report_sha256 !== "string") return null;
  // A run belongs to the repository it collected, whatever folder it sits in.
  if (repository !== undefined && summary.repository !== repository) return null;
  const [html, lanes, data] = await Promise.all(["index.html", "lanes", "pages-health.json"]
    .map((key) => resolveInside(dir, summary.artifacts?.[key])));
  if (!html || !lanes || !data) return null;
  if (!(await isFile(html)) || !(await isFile(data)) || !(await isDirectory(lanes))) return null;
  return { name, dir, repository: summary.repository ?? null, summary, htmlPath: html, lanesDir: lanes, dataPath: data };
}

export async function findLatestAudit(auditRoot, repository, accept = null) {
  let entries;
  try {
    entries = await readdir(auditRoot, { withFileTypes: true });
  } catch (error) {
    if (error.code === "ENOENT") return null;
    throw error;
  }
  // Runs are named with a leading UTC timestamp (e.g. 20261214T183430Z-team-canvas), so a
  // descending name sort is newest-first without stat-ing every directory.
  const names = entries
    .filter((e) => e.isDirectory() && AUDIT_NAME.test(e.name) && TIMESTAMPED_AUDIT.test(e.name))
    .map((e) => e.name)
    .sort()
    .reverse()
    .slice(0, MAX_AUDITS_SCANNED);
  for (const name of names) {
    const audit = await readAudit(auditRoot, name, repository);
    if (audit && (!accept || await accept(audit))) return audit;
  }
  return null;
}

// The newest run whose report data also parses, so one truncated or corrupt
// pages-health.json falls back to the previous good run instead of hiding every report.
export async function findLatestReport(auditRoot, repository) {
  let report = null;
  await findLatestAudit(auditRoot, repository, async (audit) => {
    try {
      report = await summarizeAudit(audit);
      return true;
    } catch {
      return false;
    }
  });
  return report;
}

// Newest per-date collection cutoff. When it precedes the report cutoff, later activity may
// be absent from the report, and the page must say so rather than implying full freshness.
export function freshnessOf(aggregate) {
  const cutoffs = Object.values(aggregate?.freshness?.collection_cutoffs ?? {})
    .filter((v) => typeof v === "string" && !Number.isNaN(Date.parse(v)));
  const newest = cutoffs.length
    ? cutoffs.reduce((a, b) => (Date.parse(a) >= Date.parse(b) ? a : b))
    : null;
  const cutoff = typeof aggregate?.cutoff === "string" ? aggregate.cutoff : null;
  const stale = !!(newest && cutoff && Date.parse(newest) < Date.parse(cutoff));
  return {
    newestCollectionCutoff: newest,
    stale,
    cachedDates: Array.isArray(aggregate?.freshness?.cached_dates) ? aggregate.freshness.cached_dates.length : 0,
    mode: aggregate?.freshness?.mode ?? null,
  };
}

export async function summarizeAudit(audit) {
  const aggregate = JSON.parse(await readFile(audit.dataPath, "utf8"));
  const s = audit.summary;
  return {
    repository: audit.repository,
    audit: audit.name,
    auditDir: audit.dir,
    htmlPath: audit.htmlPath,
    dataPath: audit.dataPath,
    digest: s.report_sha256,
    publication: s.publication ?? null,
    seed: s.seed?.kind === "published_seed" && typeof s.seed.cutoff === "string" &&
      Number.isFinite(Date.parse(s.seed.cutoff))
      ? { kind: s.seed.kind, cutoff: s.seed.cutoff, repository: s.seed.repository, branch: s.seed.branch }
      : { kind: s.seed?.kind === "local_cache" ? "local_cache" : "none" },
    gates: s.gates?.checks ?? {},
    cutoff: aggregate.cutoff ?? null,
    renderedAt: aggregate.rendered_at ?? null,
    // The 48-hour window ends at the report cutoff, not at the time it is viewed.
    last48hStart: aggregate.last_48h_start ?? null,
    coverage: s.coverage ?? null,
    releaseDiscovery: aggregate.release_coverage ?? s.release_discovery ?? null,
    headline: aggregate.headline ?? s.numbers?.headline ?? null,
    // Statuses come from the collector so the canvas and the report always agree.
    lanes: Array.isArray(aggregate.lanes) ? aggregate.lanes : [],
    targets: aggregate.health_targets ?? null,
    thresholds: aggregate.health_thresholds ?? null,
    freshness: freshnessOf(aggregate),
    reportDataHref: typeof aggregate.data_path === "string" ? aggregate.data_path : null,
  };
}

// External links must leave the embedded frame; in-page "#lane" anchors keep working.
const LINK_SCRIPT = "<script>document.addEventListener('click',function(e){var a=e.target&&e.target.closest&&e.target.closest('a[href]');" +
  "if(!a)return;var u;try{u=new URL(a.getAttribute('href'),location.href)}catch(_){return}" +
  "if(u.origin!==location.origin){a.target='_blank';a.rel='noopener noreferrer'}},true);</script>";

// Returns the full report, or one lane's page when `lane` is given; null for an unknown lane.
export async function reportHtml(audit, { lane = null } = {}) {
  let path = audit.htmlPath;
  if (lane !== null) {
    if (!LANE_ID.test(lane)) return null;
    path = await resolveInside(audit.lanesDir, join(audit.lanesDir, lane + ".html"));
    if (!path || !(await isFile(path))) return null;
  }
  const html = await readFile(path, "utf8");
  const at = html.lastIndexOf("</body>");
  return at === -1 ? html + LINK_SCRIPT : html.slice(0, at) + LINK_SCRIPT + html.slice(at);
}

function utcStamp(now) {
  return now.toISOString().replace(/[-:]/g, "").replace(/\.\d+Z$/, "Z");
}

// Parse run.py's final stdout line, a single JSON object such as:
//   {"ok": true, "audit": "/.../20261214T183430Z-team-canvas", "seed": "canvas_cache", "seconds": 73.0}
//   {"ok": false, "error": "ValueError: report gates failed: date_coverage"}
// Earlier lines can carry progress text, so scan from the end for the first parseable object.
export function parseLauncherResult(stdout) {
  const lines = String(stdout || "").trim().split(/\r?\n/).reverse();
  for (const line of lines) {
    const text = line.trim();
    if (!text.startsWith("{")) continue;
    try {
      return JSON.parse(text);
    } catch {
      // keep scanning
    }
  }
  return null;
}

const generations = new Map(); // repository -> { startedAt, audit, promise }
const lastGenerations = new Map(); // repository -> { audit, finishedAt, ok, message }

export function ciGitHubTokens(auth, repository) {
  const tokens = (auth.accounts ?? [])
    .filter((account) => account.active && account.status !== "failed" && account.login &&
      account.host === "github.com" && account.repos?.some((repo) => repo.toLowerCase() === repository.toLowerCase()))
    .map((account) => auth.tokenById.get(account.id))
    .filter((token) => typeof token === "string" && token);
  return [...new Set(tokens)];
}

function collectorEnvironment(env, tokens) {
  const result = azureCliEnvironment(env);
  for (const name of Object.keys(result)) {
    if (/^(?:GH_TOKEN|GITHUB_TOKEN|GH_ENTERPRISE_TOKEN|GITHUB_ENTERPRISE_TOKEN|GH_HOST|ASPIRE_TEAM_CI_GITHUB_TOKENS|ASPIRE_TEAM_CI_AZURE_COMMAND|COPILOT_GH_ACCOUNT_.*)$/i.test(name)) {
      delete result[name];
    }
  }
  result.ASPIRE_TEAM_CI_GITHUB_TOKENS = JSON.stringify(tokens);
  return result;
}

function redactCredentials(value, secrets) {
  let text = String(value ?? "");
  for (const secret of secrets) {
    if (secret) {
      text = text.replaceAll(secret, "[REDACTED]");
      const escaped = JSON.stringify(secret).slice(1, -1);
      if (escaped !== secret) text = text.replaceAll(escaped, "[REDACTED]");
    }
  }
  return text;
}

export function generationStatus(repository) {
  const generation = generations.get(repository);
  return {
    running: !!generation,
    startedAt: generation?.startedAt ?? null,
    audit: generation?.audit ?? null,
    last: lastGenerations.get(repository) ?? null,
  };
}

function runFile(file, args, options) {
  return new Promise((resolvePromise) => {
    execFile(file, args, options, (error, stdout, stderr) => resolvePromise({ error, stdout, stderr }));
  });
}

// Starts one preparation-only collection run for a full-collection repository. Concurrent
// requests for the same repository join its active run instead of starting a second
// collection against the same cache; different repositories run independently.
export function startGeneration({ repository, githubTokens, env = process.env, now = new Date(), run = runFile, onDone,
  resolveAzure = resolveAzureCollectionCli,
  repositories = ciHealthRepositories } = {}) {
  if (!fullRepositories(repositories).includes(repository)) {
    throw new Error("Not a full-collection repository: " + repository);
  }
  if (generations.has(repository)) return generations.get(repository);
  const { auditRoot, script, python } = ciReportPaths(env);
  const audit = utcStamp(now) + "-team-canvas";
  const auditDir = join(runsDir(auditRoot, repository), audit);
  const startedAt = now.toISOString();
  const promise = Promise.resolve().then(async () => {
    let result;
    const config = configPath(script, repository, repositories);
    if (!Array.isArray(githubTokens) || !githubTokens.length ||
        githubTokens.some((token) => typeof token !== "string" || !token)) {
      result = { ok: false, code: "github_auth_required",
        message: "GitHub token is required. Enable an account that watches this repository in Accounts." };
    } else if (!config) {
      result = { ok: false, message: "Full CI collection requires an explicit config file for " + repository + "." };
    } else if (!(await isFile(script))) {
      result = { ok: false, message: "CI health collector not found at " + script + "." };
    } else {
      const secrets = [...githubTokens, env.AZURE_DEVOPS_EXT_PAT];
      try {
        const settings = JSON.parse(await readFile(config, "utf8"));
        const childEnv = collectorEnvironment(env, githubTokens);
        const sources = [...(settings.sources ?? []), ...(settings.lanes ?? [])];
        if (sources.some((source) => source.provider === "azure-devops")) {
          // Use the same CLI discovery (including the Windows Python entry point)
          // and Azure environment as the Health provider.
          const azureEnv = { ...childEnv };
          delete azureEnv.ASPIRE_TEAM_CI_GITHUB_TOKENS;
          const azure = await resolveAzure(azureEnv);
          childEnv.ASPIRE_TEAM_CI_AZURE_COMMAND = JSON.stringify([azure.path, ...azure.prefixArgs]);
        }
        const { error, stdout } = await run(python, [script, "--out", auditDir, "--config", config], {
          timeout: GENERATE_TIMEOUT_MS,
          maxBuffer: 16 * 1024 * 1024,
          env: childEnv,
        });
        const parsed = parseLauncherResult(stdout);
        if (parsed?.ok === true && parsed.repository !== repository) {
          result = { ok: false, message: "Report generation failed: the collector reported " + redactCredentials(parsed.repository, secrets) +
            " for " + repository + ". Check " + config + ". Run directory: " + auditDir };
        } else if (parsed?.ok === true) {
          result = { ok: true, message: "Report prepared in " + parsed.seconds + " s; all gates passed." };
        } else {
          const structuredError = typeof parsed?.error === "string" && !/Traceback \(most recent call last\)/.test(parsed.error)
            ? parsed.error : null;
          const detail = structuredError
            ?? (error?.killed ? "timed out after " + GENERATE_TIMEOUT_MS / 60000 + " minutes" : null)
            ?? (error?.code === "ENOENT" ? "Python is not installed or is not available on PATH" : null)
            ?? "the collector exited without a structured result";
          result = { ok: false, ...(parsed?.code ? { code: parsed.code } : {}),
            message: "Report generation failed: " + redactCredentials(detail, secrets) + ". Run directory: " + auditDir };
        }
      } catch (error) {
        result = { ok: false, ...(error?.code ? { code: error.code } : {}), message: "Report generation failed: " +
          redactCredentials(error?.message || "could not prepare collection", secrets) + ". Run directory: " + auditDir };
      }
    }
    const last = { audit, finishedAt: new Date().toISOString(), ...result };
    lastGenerations.set(repository, last);
    generations.delete(repository);
    if (onDone) onDone(last);
    return last;
  });
  const generation = { startedAt, audit, promise };
  generations.set(repository, generation);
  return generation;
}

// { config, auditRoot, script, repositories: { "<owner>/<name>": { runsDir, report, generation } } }
export async function loadCiReport(env = process.env, repositories = ciHealthRepositories) {
  const { auditRoot, script } = ciReportPaths(env);
  const entries = await Promise.all(fullRepositories(repositories).map(async (repository) => {
    const dir = runsDir(auditRoot, repository);
    // A failure reading one repository's runs must not hide the others.
    let report = null;
    let error = null;
    try {
      report = await findLatestReport(dir, repository);
    } catch (e) {
      error = "Could not read CI reports in " + dir + ": " + (e?.message || e);
    }
    return [repository, { runsDir: dir, report, error, generation: generationStatus(repository) }];
  }));
  return {
    config: { repositories },
    auditRoot,
    script,
    repositories: Object.fromEntries(entries),
  };
}

export async function auditByName(repository, name, env = process.env, repositories = ciHealthRepositories) {
  if (!fullRepositories(repositories).includes(repository)) return null;
  return readAudit(runsDir(ciReportPaths(env).auditRoot, repository), name, repository);
}

// Test hook: generation state is module-level so concurrent iframes share one run.
export function resetGenerationForTest() {
  generations.clear();
  lastGenerations.clear();
}
