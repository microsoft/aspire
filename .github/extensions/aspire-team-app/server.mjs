// Per-instance loopback server for the Aspire Team App canvas.
//
// Serves the iframe assets and a small JSON API. Dashboard data is cached and
// shared across instances (single user), with Server-Sent Events used to push a
// refresh signal to every open iframe when prefs change or a refresh completes.
//
// Several GitHub accounts can be active at once; each watches its own set of
// repositories and the dashboard interleaves results from all of them.

import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { auditByName, ciGitHubTokens, fullRepositories, loadCiReport, reportHtml, startGeneration } from "./ci-report.mjs";
import { HTML, STYLES, APP_JS } from "./render.mjs";
import { loadDashboard } from "./github.mjs";
import { loadHealthDashboard } from "./health.mjs";
import { resolveAzureDevOpsPipeline } from "./azure-devops.mjs";
import { hostFromAccountId, resolveAccounts } from "./accounts.mjs";
import { buildAgentActionPrompt, buildAgentActionLog, resolveActionTarget, toActionPrNumber } from "./agent.mjs";
import {
  buildHealthActionLog,
  buildHealthActionPrompt,
  resolveHealthActionTarget,
} from "./health-agent.mjs";
import {
  addAzurePipeline,
  HEALTH_REFRESH_MODES,
  loadPrefs,
  removeAzurePipeline,
  updatePrefs as persistPrefs,
  parseRepos,
  accountConfig,
  setAccountRepos,
  setAccountActive,
  setHealthOrder,
  activeIds,
  activateNewProximaAccounts,
} from "./state.mjs";
import { isProximaAccountId } from "./accounts.mjs";

const servers = new Map(); // instanceId -> { server, url }
const sseClients = new Set();
// Maps each open SSE response to the instanceId whose server accepted it. sseClients is a
// module-global shared across every canvas instance (broadcasts fan out to all open
// iframes), but shutdown must be per-instance: closing one canvas must not end another
// still-open canvas's stream. A WeakMap avoids leaking entries once a response is GC'd.
const clientInstance = new WeakMap();
// The snapshot each iframe is currently expected to display. Background candidates do not advance
// this map when Auto is off, so card actions continue resolving against the cards the user can see.
const displayedSnapshots = new Map();
// Complete snapshots remain available per mode, so switching tabs does not refetch the same data.
// Refreshes still replace an existing board atomically; partial snapshots are only streamed for a
// mode without a complete board.
let cache = null;    // { dashboard, prefs, at, inputKey }
const modeCaches = new Map();
const modeTasks = new Map();
let resolveSnapshot = null;
let inflight = null;
let inflightTask = null;
let currentPrefs = null;
let bgTimer = null;
let nextPollAt = null;
// Monotonic semantic revision. It advances only when dashboard content changes, so a no-op poll
// cannot manufacture an update on reconnect merely because fetchedAt changed.
let stateSeq = 0;
let loadGeneration = 0;
let prefsRevision = 0;
let prefsWrites = 0;
// Logger captured from the most recent startInstance so background (non-request) work —
// the poller and stale-while-revalidate refreshes — has somewhere to report failures.
let bgLog = null;

function updatePrefs(mutator) {
  // Avoid reading the preferences file on each progress event while Windows replaces it.
  prefsRevision++;
  prefsWrites++;
  return persistPrefs(mutator)
    .then((prefs) => { currentPrefs = prefs; return prefs; })
    .finally(() => { prefsWrites--; });
}

// Stale-while-revalidate window: /api/state serves the cached dashboard instantly and
// only kicks a background refresh once the cache is older than this.
const STATE_TTL = 45 * 1000;
// Background monitor cadence. While at least one iframe is connected we silently
// re-fetch on this interval so open canvases pick up new PRs without a manual refresh.
const POLL_INTERVAL = 90 * 1000;

// Bridge to the main Copilot session, injected once from extension.mjs after
// joinSession resolves (server.mjs can't import the SDK session itself). Card action
// buttons post a prompt through here so the agent — not this server — opens PR
// sub-sessions or does interactive work. Null until wired, so a click that races
// startup fails cleanly instead of throwing an undefined-call.
let agentSend = null;
let browserOpen = null;

// Called from extension.mjs. The injected fn receives { prompt, log } and returns
// { messageId, queued } — queued is true when the agent was already mid-turn, so the
// prompt waits behind the current task rather than starting immediately.
export function setAgentSend(fn) {
  agentSend = typeof fn === "function" ? fn : null;
}

export function setBrowserOpen(fn) {
  browserOpen = typeof fn === "function" ? fn : null;
}

export function agentActionAvailability(sessionContext, previewSidebar = false) {
  // Sidebar providers still join a runtime control session, so sessionId and session.send
  // do not prove that agent work is supported. Use the active-session context supplied
  // to canvas.open, not process.cwd() or the SDK's session-artifact workspacePath.
  const available = !previewSidebar && typeof sessionContext?.workingDirectory === "string"
    && sessionContext.workingDirectory.trim().length > 0;
  return {
    available,
    reason: available ? null
      : "Agent actions require an active repository session. Open Aspire Team App from a session in the relevant repository; pinned sidebar canvases cannot start Copilot work.",
  };
}

// Account resolution probes every candidate credential against its account's
// watched repos, so we cache the result and only re-probe when the cache is stale
// or the per-account configuration (repos / active flags) changed.
let authCache = null;
let authInflight = null;
let authEpoch = 0;
const AUTH_TTL = 10 * 60 * 1000;

function accountsKey(prefs) {
  return JSON.stringify(prefs.accounts || {});
}

async function resolveAuth(prefs, { reprobe = false } = {}) {
  const key = accountsKey(prefs);
  if (reprobe) {
    invalidateAuth();
  } else {
    const fresh = authCache && Date.now() - authCache.at < AUTH_TTL && authCache.key === key;
    if (fresh) return authCache;
    if (authInflight?.key === key && authInflight.epoch === authEpoch) {
      const auth = await authInflight.promise;
      if (currentPrefs && accountsKey(currentPrefs) === auth.key) prefs.accounts = currentPrefs.accounts;
      return auth;
    }
  }

  // Cold tab loads share credential discovery; otherwise each tab repeats every CLI
  // lookup and repository-access probe before it can request any dashboard data.
  const entry = { key, epoch: authEpoch, promise: null };
  entry.promise = probeAuth(prefs, key, entry.epoch);
  authInflight = entry;
  try {
    return await entry.promise;
  } finally {
    if (authInflight === entry) authInflight = null;
  }
}

async function probeAuth(prefs, key, epoch) {
  const reposForId = (id) => accountConfig(prefs, id).repos;
  const isActive = (id) => accountConfig(prefs, id).active;
  const { accounts, tokenById } = await resolveAccounts(reposForId, isActive);
  if (epoch !== authEpoch) return resolveAuth(currentPrefs ?? prefs);

  const hasNewProximaAccount = accounts.some((account) =>
    isProximaAccountId(account.id) &&
    account.status !== "failed" &&
    account.accessible > 0 &&
    !Object.prototype.hasOwnProperty.call(prefs.accounts || {}, account.id));
  if (hasNewProximaAccount) {
    const saved = await updatePrefs((next) => {
      activateNewProximaAccounts(next, accounts);
    });
    prefs.accounts = saved.accounts;
  }
  for (const account of accounts) {
    account.active = accountConfig(prefs, account.id).active;
  }

  if (epoch !== authEpoch) return resolveAuth(currentPrefs ?? prefs);
  // A concurrent account mutation can update the preferences while credential probing is
  // in flight. Do not publish accounts probed from the old configuration under the new
  // cache key; re-probe against the latest repository selections instead.
  if (accountsKey(prefs) !== key) {
    return resolveAuth(prefs, { reprobe: true });
  }

  // First-run convenience: if the user has never configured accounts and none are
  // active, auto-enable the strongest usable account so the canvas works out of the
  // box (preserves the old single-account behavior without being disruptive).
  if (activeIds(prefs).length === 0 && Object.keys(prefs.accounts || {}).length === 0) {
    const best = accounts.find((a) => a.status !== "failed" && a.accessible > 0)
      ?? accounts.find((a) => a.status !== "failed");
    if (best) {
      const saved = await updatePrefs((next) => {
        if (activeIds(next).length === 0 && Object.keys(next.accounts || {}).length === 0) {
          setAccountActive(next, best.id, true);
        }
      });
      prefs.accounts = saved.accounts;
      best.active = accountConfig(prefs, best.id).active;
    }
  }

  // An explicit rescan or account edit may have superseded this probe.
  if (epoch !== authEpoch) return resolveAuth(currentPrefs ?? prefs);
  authCache = { key: accountsKey(prefs), accounts, tokenById, at: Date.now(), epoch };
  return authCache;
}

function invalidateAuth() {
  authEpoch++;
  authCache = null;
  modeCaches.clear();
}

// Decorate a loaded dashboard with the account context the canvas actions in extension.mjs
// read back off an active account: set_repos reads `repos`, summary reads
// `sourceKinds`/`status`/`repos`. Omitting them made set_repos return an empty repo list
// and summary report undefined sources/status for active accounts.
function decorateDashboard(dashboard, auth, active, prefs) {
  if (!dashboard) return;
  dashboard.accounts = auth.accounts;
  dashboard.activeAccounts = active.map((a) => ({ id: a.id, login: a.login, avatarUrl: a.avatarUrl, enterprise: a.enterprise, host: a.host, repos: a.repos, status: a.status, sourceKinds: a.sourceKinds }));
  dashboard.dismissedCount = (prefs.dismissedNotifications || []).length;
  applyHealthOrder(dashboard, prefs.healthOrder);
}

export function applyHealthOrder(dashboard, order) {
  const items = dashboard?.health?.items;
  if (!Array.isArray(items) || items.length < 2) return dashboard;
  const rank = new Map((Array.isArray(order) ? order : []).map((id, index) => [id, index]));
  const ordered = items
    .map((item, index) => ({ item, index }))
    .sort((a, b) => {
      const aRank = rank.get(a.item?.id);
      const bRank = rank.get(b.item?.id);
      if (aRank === undefined && bRank === undefined) return a.index - b.index;
      if (aRank === undefined) return 1;
      if (bRank === undefined) return -1;
      return aRank - bRank;
    })
    .map(({ item }) => item);
  const grouped = new Map();
  for (const item of ordered) {
    const groupId = item?.groupId || `source:${String(item?.id ?? "")}`;
    const group = grouped.get(groupId) ?? [];
    group.push(item);
    grouped.set(groupId, group);
  }
  dashboard.health.items = [...grouped.values()].flat();
  return dashboard;
}

function dashboardContent(dashboard) {
  if (!dashboard) return null;
  const { seq: _seq, fetchedAt: _fetchedAt, ...content } = dashboard;
  return JSON.stringify(content);
}

export function dashboardChanged(previous, next) {
  return dashboardContent(previous) !== dashboardContent(next);
}

function dashboardInputKey(prefs) {
  return JSON.stringify({
    mode: prefs.mode,
    healthRefresh: prefs.mode === "health" ? prefs.healthRefresh : undefined,
    release: prefs.release,
    showDrafts: prefs.showDrafts,
    notifications: prefs.notifications,
    dismissedNotifications: prefs.dismissedNotifications,
    azurePipelines: prefs.azurePipelines,
    accounts: prefs.accounts,
  });
}

function usesCachedHealth(prefs) {
  return prefs?.mode === "health" && prefs.healthRefresh !== "automatic";
}

function showCachedHealth(prefs) {
  const inputKey = dashboardInputKey(prefs);
  if (cache?.inputKey === inputKey && cache.authEpoch === authEpoch) {
    cache = { ...cache, prefs };
    return cache;
  }
  const saved = modeCaches.get("health");
  // Keep the last provider snapshot when turning Health off, but never show results
  // for a different account or pipeline configuration in manual mode.
  const previousHealth = prefs.healthRefresh === "manual" && saved?.authEpoch === authEpoch &&
    accountsKey(saved.prefs) === accountsKey(prefs) &&
    JSON.stringify(saved.prefs.azurePipelines) === JSON.stringify(prefs.azurePipelines) ? saved.dashboard : null;
  const dashboard = previousHealth
    ? { ...previousHealth, health: { ...previousHealth.health } }
    : { mode: "health", authenticated: false, errors: [], accounts: authCache?.accounts ?? [], message: prefs.healthRefresh === "off"
        ? "Health is turned off in Settings."
        : "No cached Health results. Use the toolbar Refresh button to check sources." };
  dashboard.seq = ++stateSeq;
  applyHealthOrder(dashboard, prefs.healthOrder);
  cache = { dashboard, prefs, inputKey, authEpoch };
  resolveSnapshot = dashboard;
  broadcastState(dashboard, prefs);
  return cache;
}

function cachedMode(prefs) {
  const saved = modeCaches.get(prefs.mode);
  return saved?.authEpoch === authEpoch && saved.inputKey === dashboardInputKey(prefs) ? saved : null;
}

function saveModeCache(snapshot) {
  const saved = modeCaches.get(snapshot.dashboard.mode);
  // Review and Ship can finish out of order while sharing the same PR data.
  if (saved?.authEpoch === snapshot.authEpoch && saved.inputKey === snapshot.inputKey &&
      saved.generation > snapshot.generation) return saved;
  modeCaches.set(snapshot.dashboard.mode, snapshot);
  return snapshot;
}

function activateCachedMode(prefs) {
  if (usesCachedHealth(prefs)) return showCachedHealth(prefs);
  const saved = cachedMode(prefs);
  if (!saved) return null;
  const alreadyActive = cache?.dashboard === saved.dashboard;
  const dashboard = alreadyActive ? saved.dashboard : { ...saved.dashboard, seq: ++stateSeq };
  applyHealthOrder(dashboard, prefs.healthOrder);
  cache = { ...saved, dashboard, prefs };
  modeCaches.set(prefs.mode, cache);
  resolveSnapshot = dashboard;
  if (!alreadyActive && sseClients.size > 0) broadcastState(dashboard, prefs);
  if (Date.now() - saved.at > STATE_TTL) {
    // A previous mode can still be fetching. Revalidate after it settles instead of
    // joining and silently discarding that now-outdated computation.
    if (inflight) inflight.then(backgroundRefresh, backgroundRefresh);
    else backgroundRefresh();
  }
  return cache;
}

// Existing boards are replaced atomically. A cold board can stream partial snapshots while
// slow sources finish; background updates still honor the user's auto-apply preference.
async function computeDashboard({ progress = true, background = false, toolbarRefresh = false } = {}, task) {
  const stream = sseClients.size > 0;
  const startingPrefsRevision = prefsRevision;
  const prefsReadDuringWrite = prefsWrites > 0;
  const prefs = await loadPrefs();
  if (startingPrefsRevision === prefsRevision && prefsWrites === 0) currentPrefs = prefs;
  if (usesCachedHealth(prefs) && (!toolbarRefresh || prefs.healthRefresh === "off")) {
    return showCachedHealth(prefs);
  }
  task.authEpoch = authEpoch;
  const inputKey = dashboardInputKey(prefs);
  if (task.inputKey && task.inputKey !== inputKey) {
    if (modeTasks.get(task.inputKey) === task) modeTasks.delete(task.inputKey);
    task.partial = null;
  }
  const existing = modeTasks.get(inputKey);
  if (task.parallelMode && existing && existing !== task && existing.authEpoch === authEpoch &&
      !existing.waitingFor && !isWaitingFor(existing, task)) {
    task.waitingFor = existing;
    try {
      return await existing.promise;
    } finally {
      task.waitingFor = null;
    }
  }
  task.inputKey = inputKey;
  modeTasks.set(inputKey, task);
  const healthMode = prefs.mode === "health";
  let auth;
  let githubDiscoveryError = null;
  try {
    auth = await resolveAuth(prefs);
  } catch (error) {
    if (!["gh_cli_missing", "gh_cli_lookup_failed", "gh_cli_discovery_failed"].includes(error.code)) {
      throw error;
    }
    // Discovery failures must leave navigation available so Azure-only users can
    // reach Health and Settings. Preserve the diagnostic without claiming GitHub access.
    githubDiscoveryError = error.message;
    auth = { accounts: [], tokenById: new Map(), epoch: authEpoch };
  }
  const loadAuthEpoch = auth.epoch;
  if (loadAuthEpoch !== authEpoch || (healthMode && currentPrefs?.healthRefresh !== prefs.healthRefresh)) {
    return computeDashboard({ progress, background, toolbarRefresh }, task);
  }
  task.authEpoch = loadAuthEpoch;
  const generation = ++loadGeneration;
  const active = auth.accounts.filter((a) => a.active && a.status !== "failed");
  const accountsForLoad = active
    .map((a) => ({ token: auth.tokenById.get(a.id), login: a.login, repos: a.repos, graphql: a.graphql }))
    .filter((a) => a.token && a.login);

  let acceptingPartials = true;
  let relatedDashboard = null;
  const canStreamPartial = !background && !prefsReadDuringWrite && prefsWrites === 0
    && startingPrefsRevision === prefsRevision && cache?.dashboard?.mode !== prefs.mode && !cachedMode(prefs);
  const isSelected = () => loadAuthEpoch === authEpoch && prefsWrites === 0 && currentPrefs &&
    dashboardInputKey(currentPrefs) === inputKey && (cachedMode(currentPrefs)?.generation ?? 0) <= generation;
  const publishProgress = (update) => {
    if (isSelected()) broadcastProgress(update);
  };
  const publishPartial = (partial) => {
    if (!acceptingPartials || !isSelected() || sseClients.size === 0) return;
    partial.githubDiscoveryError = githubDiscoveryError;
    if (githubDiscoveryError) partial.errors.push(`GitHub account discovery: ${githubDiscoveryError}`);
    decorateDashboard(partial, auth, active, currentPrefs);
    partial.seq = ++stateSeq;
    task.partial = { dashboard: partial, prefs: currentPrefs };
    broadcastState(partial, currentPrefs);
  };

  let dashboard;
  try {
    if (accountsForLoad.length === 0 && !healthMode) {
      const anyDetected = auth.accounts.length > 0;
      const anyActive = auth.accounts.some((a) => a.active);
      dashboard = {
        authenticated: false,
        mode: prefs.mode,
        message: githubDiscoveryError ?? (!anyDetected
          ? "No GitHub credentials detected. Run `gh auth login` so the canvas can read your review queue."
          : anyActive
            ? "The active GitHub account can't read its watched repositories. Adjust its repos or enable another account below."
            : "No account is active. Enable an account in the Accounts tab to load your review queue."),
        accounts: auth.accounts,
        activeAccounts: [],
        errors: [],
      };
    } else {
      dashboard = healthMode
        ? await loadHealthDashboard({
            accounts: accountsForLoad,
            pipelines: prefs.azurePipelines,
            onProgress: stream && progress ? publishProgress : undefined,
            onPartial: canStreamPartial ? publishPartial : undefined,
          })
        : await loadDashboard({
            accounts: accountsForLoad,
            mode: prefs.mode,
            release: prefs.release,
            prefs: prefs.notifications,
            dismissed: prefs.dismissedNotifications,
            showDrafts: prefs.showDrafts,
            onProgress: stream && progress ? publishProgress : undefined,
            onPartial: canStreamPartial ? publishPartial : undefined,
            onRelated: (related) => { relatedDashboard = related; },
          });
    }
  } finally {
    acceptingPartials = false;
  }
  dashboard.githubDiscoveryError = githubDiscoveryError;
  if (githubDiscoveryError) {
    dashboard.errors.push(`GitHub account discovery: ${githubDiscoveryError}`);
  }

  // A preference mutation can finish while GitHub requests are in flight. Auto is a publish choice,
  // and health ordering does not require a provider refetch, so decorate with the latest committed
  // preferences. If an input that shaped the dashboard changed, discard this stale candidate when a
  // prior complete cache exists; the forced mutation compute queued behind it will publish the
  // correctly-shaped replacement.
  const latestPrefs = await loadPrefs();
  if (loadAuthEpoch !== authEpoch) {
    const saved = activateCachedMode(latestPrefs);
    if (saved) return saved;
    const latestTask = modeTasks.get(dashboardInputKey(latestPrefs));
    if (latestTask && latestTask !== task && latestTask.authEpoch === authEpoch && !isWaitingFor(latestTask, task)) {
      task.waitingFor = latestTask;
      try {
        return await latestTask.promise;
      } finally {
        task.waitingFor = null;
      }
    }
    return computeDashboard({ progress, background, toolbarRefresh }, task);
  }
  if (relatedDashboard) {
    const relatedPrefs = { ...latestPrefs, mode: relatedDashboard.mode };
    if (dashboardInputKey({ ...prefs, mode: relatedDashboard.mode }) === dashboardInputKey(relatedPrefs)) {
      relatedDashboard.githubDiscoveryError = githubDiscoveryError;
      if (githubDiscoveryError) relatedDashboard.errors.push(`GitHub account discovery: ${githubDiscoveryError}`);
      decorateDashboard(relatedDashboard, auth, active, relatedPrefs);
      saveModeCache({
        dashboard: relatedDashboard, prefs: relatedPrefs, at: Date.now(), inputKey: dashboardInputKey(relatedPrefs),
        authEpoch: loadAuthEpoch, generation,
      });
    }
  }
  if (dashboardInputKey(prefs) !== dashboardInputKey(latestPrefs)) {
    const completedPrefs = { ...latestPrefs, mode: prefs.mode };
    if (dashboardInputKey(prefs) === dashboardInputKey(completedPrefs)) {
      // Keep a finished cold tab even when the user switched away while it was loading.
      decorateDashboard(dashboard, auth, active, completedPrefs);
      saveModeCache({
        dashboard, prefs: completedPrefs, at: Date.now(), inputKey: dashboardInputKey(completedPrefs),
        authEpoch: loadAuthEpoch, generation,
      });
    }
    const saved = activateCachedMode(latestPrefs);
    if (saved) return saved;
    if (cache?.authEpoch === authEpoch) return cache;
    // A cold tab can load independently of the superseded one. Join it instead of
    // repeating its requests, unless it is itself queued behind this computation.
    const latestTask = inflightTask;
    if (latestTask && latestTask !== task && !isWaitingFor(latestTask, task)) {
      task.waitingFor = latestTask;
      try {
        return await latestTask.promise;
      } finally {
        task.waitingFor = null;
      }
    }
    return computeDashboard({ progress, background, toolbarRefresh }, task);
  }

  const newer = cachedMode(latestPrefs);
  if (newer && newer.generation > generation) return activateCachedMode(latestPrefs);
  decorateDashboard(dashboard, auth, active, latestPrefs);
  const previous = cache?.dashboard ?? null;
  const changed = dashboardChanged(previous, dashboard) || cache?.prefs.healthRefresh !== latestPrefs.healthRefresh;
  dashboard.seq = !previous || changed ? ++stateSeq : previous.seq;
  cache = {
    dashboard, prefs: latestPrefs, at: Date.now(), inputKey: dashboardInputKey(latestPrefs),
    authEpoch: loadAuthEpoch, generation,
  };
  modeCaches.set(dashboard.mode, cache);
  resolveSnapshot = dashboard;

  // Re-check the live client set at completion: an iframe can connect after the compute begins.
  // Explicit operations always publish. Silent polls publish only when data changed, and honor the
  // user's choice to review a completed update before applying it.
  if (sseClients.size > 0 && (!background || changed)) {
    if (!background || latestPrefs.autoApplyUpdates) {
      broadcastState(dashboard, latestPrefs);
    } else {
      broadcastUpdateAvailable(dashboard);
    }
  }
  return cache;
}

// Refreshes normally share or queue behind the current computation to limit provider fan-out.
// A cold mode switch starts independently so a slow source on another tab cannot block it.
// Track dependencies so a superseded computation can join a newer one without a promise cycle.
function isWaitingFor(task, target) {
  for (let current = task; current; current = current.waitingFor) {
    if (current === target) return true;
  }
  return false;
}

function startCompute(opts, force = false, reuseMode = false, parallelMode = false, requestedPrefs = null) {
  const currentInflight = inflightTask?.authEpoch === authEpoch;
  if (inflight && !force && currentInflight) return inflight;
  const prior = parallelMode || !currentInflight ? null : inflightTask;
  const task = { waitingFor: prior, promise: null, inputKey: null, partial: null, parallelMode, authEpoch };
  if (requestedPrefs) {
    task.inputKey = dashboardInputKey(requestedPrefs);
    modeTasks.set(task.inputKey, task);
  }
  const run = (prior ? prior.promise.catch(() => {}) : Promise.resolve())
    .then(async () => {
      task.waitingFor = null;
      if (reuseMode) {
        const prefs = await loadPrefs();
        const saved = activateCachedMode(prefs);
        if (saved) return saved;
      }
      return computeDashboard(opts, task);
    })
    .finally(() => {
      if (task.inputKey && modeTasks.get(task.inputKey) === task) modeTasks.delete(task.inputKey);
      // Clear the in-flight marker whether the load resolved OR threw, but only if a newer
      // forced generation hasn't already superseded it. A rejected promise left here would
      // otherwise replay the same failure to every later request until the process restarted.
      if (inflight === run) {
        inflight = null;
        inflightTask = null;
      }
    });
  task.promise = run;
  inflight = run;
  inflightTask = task;
  return inflight;
}

// Fire-and-forget background revalidation. startCompute() rejects on a transient
// credential/GitHub failure; without a handler that rejection would surface as an
// unhandledRejection and could terminate the extension host instead of merely leaving the
// stale cache in place. Swallow + log it so the next tick (poller or TTL) can retry safely.
function backgroundRefresh() {
  Promise.resolve()
    .then(() => refreshInBackground())
    .catch((e) => {
      // bgLog wraps the async session logger (session.log). If the session has disconnected the
      // log call itself can reject, and returning that rejected promise from this handler would
      // recreate the very unhandled-rejection path this wrapper exists to prevent. Swallow the
      // logger's own failure (async via .catch, sync via try) so the chain always settles.
      try {
        const logged = bgLog?.(`background refresh failed: ${e?.message || e}`);
        logged?.catch?.(() => {});
      } catch { /* logger unavailable */ }
    });
}

async function getDashboard(force = false, { toolbarRefresh = false } = {}) {
  if (usesCachedHealth(currentPrefs) && (!toolbarRefresh || currentPrefs.healthRefresh === "off")) {
    return showCachedHealth(currentPrefs);
  }
  if (!force && cache?.authEpoch === authEpoch) {
    // Stale-while-revalidate: hand back the cached dashboard immediately so (re)opening the
    // canvas is instant, and kick a silent background refresh once it's aged past the TTL.
    // progress:false so this passive revalidation doesn't flash the top bar — only the very
    // first load and explicit user refreshes drive it. New data still streams via `state`.
    if (Date.now() - (cache.at || 0) > STATE_TTL) backgroundRefresh();
    return cache;
  }
  return startCompute({ toolbarRefresh }, force);
}

// Background monitor: while iframes are connected, silently revalidate on an interval so
// open canvases surface new/updated PRs without a manual refresh. Unref'd + gated on client
// count so it never keeps the process alive or works when nobody is watching.
function ensurePoller() {
  if (bgTimer) return;
  nextPollAt = Date.now() + POLL_INTERVAL;
  bgTimer = setInterval(() => {
    nextPollAt = Date.now() + POLL_INTERVAL;
    writeSse("poll-schedule", JSON.stringify({ nextPollAt }));
    if (sseClients.size === 0) return;
    // Route through backgroundRefresh so a rejected poll can't become an unhandled rejection
    // on the timer path (which has no caller to await it) and crash the extension.
    backgroundRefresh();
  }, POLL_INTERVAL);
  if (typeof bgTimer.unref === "function") bgTimer.unref();
}

function writeSse(event, data) {
  for (const res of sseClients) {
    if (!writeSseResponse(res, event, data)) {
      sseClients.delete(res);
    }
  }
}

function writeSseResponse(res, event, data) {
  try {
    res.write(`event: ${event}\ndata: ${data}\n\n`);
    return true;
  } catch {
    return false;
  }
}

// SSE data lines must be single-line; JSON.stringify escapes any newlines inside strings,
// so the whole dashboard/prefs payload is safe to emit as one `data:` line.
function broadcastState(dashboard, prefs) {
  for (const res of sseClients) {
    const instanceId = clientInstance.get(res);
    if (instanceId) recordDisplayedSnapshot(instanceId, dashboard);
  }
  writeSse("state", JSON.stringify({ dashboard, prefs }));
}

function recordDisplayedSnapshot(instanceId, dashboard) {
  const displayed = displayedSnapshots.get(instanceId);
  if (!displayed || dashboard.seq >= displayed.seq) {
    displayedSnapshots.set(instanceId, dashboard);
  }
}

function broadcastProgress(p) {
  writeSse("progress", JSON.stringify(p));
}

function broadcastUpdateAvailable(dashboard) {
  writeSse("update-available", JSON.stringify({
    seq: dashboard.seq,
    fetchedAt: dashboard.fetchedAt ?? null,
    counts: dashboard.counts ?? null,
  }));
}

function broadcastPreferences(prefs) {
  writeSse("preferences", JSON.stringify(prefs));
}

// Resolve a client-supplied card-action PR descriptor against the server's own cached
// dashboard so a tampered url/title/author (ultimately sourced from attacker-controllable
// PR metadata) can't reach the agent prompt. Every card the user can click was computed by
// this server and lives in the current cache, keyed by "<owner/repo>#<number>". On GitHub a
// number is unique per repo across issues and PRs, so that key is unambiguous. When the PR is
// found we return the server's own canonical url/title/author. When it ISN'T (aged out, never
// present, or a tampered repo/number) we return null so the caller rejects the action: falling
// back to the client's owner/repo/number would let a tampered or stale descriptor retarget a
// tool-enabled action at an arbitrary github.com PR, and would misroute a GHES/EMU card to the
// same-slug repo on dotcom — exactly the cache trust boundary this resolution exists to enforce.
function resolveActionPr(pr, instanceId) {
  const repository = String(pr?.repository ?? "").trim();
  const number = toActionPrNumber(pr?.number);
  const canonical = Number.isInteger(number)
    ? findCachedPr(repository, number, pr?.url, instanceId)
    : undefined;
  if (canonical) {
    return { repository: canonical.repository, number: canonical.number, url: canonical.url, title: canonical.title, author: canonical.author };
  }
  return null;
}

// Parse the host out of a canonical PR url, lower-cased for comparison. Returns "" on any
// malformed/empty input so a tampered hint simply fails to select a candidate.
function hostOf(url) {
  try {
    return new URL(String(url)).host.toLowerCase();
  } catch {
    return "";
  }
}

// Walk the cached dashboard for PR nodes matching owner/repo#number. repository#number
// is NOT globally unique across the GitHub hosts this app can watch at once (github.com plus a
// GHES/EMU instance): two active accounts on different hosts can each hold a distinct PR with
// the identical slug and number. So we collect EVERY match (deduped by canonical url, since one
// PR can surface in several lanes) instead of stopping at the first, then disambiguate by the
// host of the client-supplied url. That url is used ONLY to pick among the user's own cached
// PRs — the returned url/title/author always come from the cache, never the client, so a
// tampered hint can at worst fail to select a candidate. A single match resolves outright; when
// multiple hosts collide we require the hint's host to select exactly one and otherwise reject
// (undefined) rather than silently targeting whichever host the scan reached first.
//
// We match PR records ONLY. Normalized PRs carry a `review` object (normalizePr in github.mjs);
// issues, PRs' linkedIssues, and issues' linkedPullRequests share repository/number/url but have no
// `review`. Without that discriminator a tampered descriptor could resolve one of those nested
// records and retarget a tool-enabled action at a PR that is not a visible actionable card.
function findCachedPr(repository, number, urlHint, instanceId) {
  // Refreshes keep the previous complete snapshot available until the replacement is complete, so
  // card actions remain resolvable throughout an in-flight load.
  const dashboard = displayedSnapshots.get(instanceId) ?? resolveSnapshot ?? cache?.dashboard;
  if (!dashboard || !repository) return undefined;
  const target = `${repository}#${number}`.toLowerCase();
  const byUrl = new Map();
  const visit = (node) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const v of node) visit(v);
      return;
    }
    if (typeof node.repository === "string" && Number.isInteger(node.number) && typeof node.url === "string" && node.url
      && node.review && typeof node.review === "object" && !Array.isArray(node.review)
      && `${node.repository}#${node.number}`.toLowerCase() === target) {
      if (!byUrl.has(node.url)) {
        byUrl.set(node.url, {
          repository: node.repository,
          number: node.number,
          url: node.url,
          title: typeof node.title === "string" ? node.title : "",
          author: typeof node.author === "string" ? node.author : "",
        });
      }
      // A matched PR node's own properties are never other top-level PRs, so don't descend
      // into it (mirrors the original single-match traversal).
      return;
    }
    for (const v of Object.values(node)) visit(v);
  };
  visit(dashboard);
  const matches = [...byUrl.values()];
  if (matches.length <= 1) return matches[0];
  const wantHost = hostOf(urlHint);
  const onHost = wantHost ? matches.filter((m) => hostOf(m.url) === wantHost) : [];
  return onHost.length === 1 ? onHost[0] : undefined;
}

// Health action clients send only a source id. Resolve it against the complete snapshot
// displayed by this canvas so provider coordinates come from this server, never the iframe
// payload or a background candidate the user has not applied.
function resolveHealthSource(ref, instanceId) {
  const id = String(ref?.id ?? ref ?? "").trim();
  if (!id) return null;
  const dashboard = displayedSnapshots.get(instanceId) ?? resolveSnapshot ?? cache?.dashboard;
  const items = dashboard?.health?.items;
  return Array.isArray(items) ? items.find((item) => item?.id === id) ?? null : null;
}

// Linked-PR URLs are client-supplied when clicked. Resolve them against the snapshot this canvas is
// displaying before asking the host to open a browser canvas, so a modified DOM/request cannot turn
// the loopback route into an arbitrary in-app URL opener.
function findCachedLinkedPullRequest(url, instanceId) {
  const dashboard = displayedSnapshots.get(instanceId) ?? resolveSnapshot ?? cache?.dashboard;
  if (!dashboard || typeof url !== "string") return undefined;
  let match;
  const visit = (node) => {
    if (match || !node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const value of node) visit(value);
      return;
    }
    if (!node.review && (node.state === "OPEN" || node.state === "MERGED")
      && typeof node.repository === "string" && Number.isInteger(node.number)
      && typeof node.title === "string" && node.url === url) {
      match = {
        repository: node.repository,
        number: node.number,
        title: node.title,
        url: node.url,
        state: node.state,
      };
      return;
    }
    for (const value of Object.values(node)) visit(value);
  };
  visit(dashboard);
  return match;
}

function send(res, status, body, type = "application/json") {
  res.writeHead(status, { "Content-Type": type + "; charset=utf-8", "Cache-Control": "no-store" });
  res.end(typeof body === "string" ? body : JSON.stringify(body));
}

// Serves each lane's card of a validated run as
// /ci-report/<owner>/<name>/<run>/lanes/<lane id>.html, and the run's data as
// /ci-report/<owner>/<name>/<run>/pages-health.json. The canvas draws its own overview,
// so the full report page is not served. Nothing else in the run directory is readable.
async function serveCiReportFile(res, path) {
  const [, , owner, repo, name, ...rest] = path.split("/");
  const audit = owner && repo && name ? await auditByName(owner + "/" + repo, name) : null;
  if (!audit) return send(res, 404, { error: "CI report not found" });
  const file = rest.join("/");
  const lane = /^lanes\/([^/]+)\.html$/.exec(file);
  try {
    if (lane) {
      const html = await reportHtml(audit, { lane: lane[1] });
      return html === null ? send(res, 404, { error: "lane not found" }) : send(res, 200, html, "text/html");
    }
    if (file === "pages-health.json") {
      return send(res, 200, await readFile(audit.dataPath, "utf8"));
    }
  } catch (error) {
    // Old runs are pruned when a new report finishes, so a file can vanish between the
    // checks above and the read.
    if (error?.code === "ENOENT") return send(res, 404, { error: "CI report file was removed" });
    throw error;
  }
  return send(res, 404, { error: "not found" });
}

async function readBody(req) {
  const chunks = [];
  for await (const c of req) chunks.push(c);
  if (!chunks.length) return {};
  try {
    return JSON.parse(Buffer.concat(chunks).toString("utf8"));
  } catch {
    return {};
  }
}

// Reject cross-origin mutating requests. The iframe served by this instance calls the
// loopback API same-origin, so a present Origin header must match this server's host and
// a present Sec-Fetch-Site must indicate a same-origin (or non-site) navigation. Missing
// headers (older clients / direct navigations) are allowed through. This mirrors the
// origin guard used by the sibling issue-triage-canvas extension so any browser page that
// happens to reach the loopback port cannot drive preference/account/notification changes.
export function isAllowedPostRequest(req) {
  const host = req.headers.host;
  if (!host) {
    return false;
  }
  // Pin the Host header to THIS server's real loopback origin — a loopback hostname on the exact
  // ephemeral port this connection was accepted on (req.socket.localPort). We must not derive the
  // expected origin from the attacker-controlled Host header, because that enables DNS rebinding:
  // a page on evil.example.com (whose DNS is rebound to 127.0.0.1) is "same-origin" with its own
  // hostname, so Host, Origin, and Sec-Fetch-Site: same-origin would all agree and a forged
  // request could enqueue privileged Test/Review/conflict actions into the Copilot session. The
  // socket's localPort can't be spoofed by request headers, so it is the trustworthy anchor.
  // See https://en.wikipedia.org/wiki/DNS_rebinding.
  if (!isLoopbackHost(host, req.socket?.localPort)) {
    return false;
  }

  const expectedOrigin = `http://${host}`;
  const origin = req.headers.origin;
  if (origin && !isSameOrigin(origin, expectedOrigin)) {
    return false;
  }

  const fetchSite = req.headers["sec-fetch-site"];
  if (fetchSite && fetchSite !== "same-origin" && fetchSite !== "none") {
    return false;
  }

  return true;
}

function isSameOrigin(origin, expectedOrigin) {
  try {
    return new URL(origin).origin === new URL(expectedOrigin).origin;
  } catch {
    return false;
  }
}

// A legitimate request carries a Host header naming this server's own loopback origin: a loopback
// hostname (127.0.0.1 / localhost / [::1]) on the exact ephemeral port this connection landed on.
// The server always listens on 127.0.0.1:<random port> and the iframe url embeds that port, so a
// public hostname (even one that resolves to 127.0.0.1 via rebinding) or a mismatched/absent port
// is never legitimate and is rejected before any mutating handler runs.
function isLoopbackHost(hostHeader, localPort) {
  if (!Number.isInteger(localPort)) {
    return false;
  }
  let url;
  try {
    // Wrap the bare authority in a scheme so URL parses hostname/port (and normalizes IPv6 forms).
    url = new URL(`http://${hostHeader}`);
  } catch {
    return false;
  }
  // Host must carry an explicit port matching the accepted socket. A default/absent port ("" ->
  // 80) never matches an ephemeral listener, so a Host without a port is rejected too.
  if (url.port === "" || Number(url.port) !== localPort) {
    return false;
  }
  return url.hostname === "127.0.0.1" || url.hostname === "localhost" || url.hostname === "[::1]";
}

async function handle(req, res, log, instanceId) {
  const url = new URL(req.url, "http://127.0.0.1");
  const path = url.pathname;

  try {
    // Pin EVERY request to this server's own loopback origin before serving anything — not just
    // mutating POSTs. The iframe this server rendered at http://127.0.0.1:<our port>/ always calls
    // back with that loopback Host, so a request whose Host isn't our loopback origin isn't from
    // our iframe. This must gate reads too: the /events stream and /api/state response carry
    // private PR metadata and watched-repo preferences, so a DNS-rebinding page (evil.example
    // rebound to 127.0.0.1, "same-origin" with its own hostname) could otherwise READ that data
    // even though it can't POST. isLoopbackHost anchors on the accepted socket's localPort, which
    // request headers can't spoof. See https://en.wikipedia.org/wiki/DNS_rebinding.
    if (!isLoopbackHost(req.headers.host, req.socket?.localPort)) {
      return send(res, 403, { error: "forbidden" });
    }

    // Every mutating route on this API is a POST, so additionally gate POSTs on the CSRF origin
    // guard (Origin / Sec-Fetch-Site) before dispatching to any handler that reads the body or
    // writes preferences.
    if (req.method === "POST" && !isAllowedPostRequest(req)) {
      return send(res, 403, { error: "forbidden" });
    }

    if (req.method === "GET" && (path === "/" || path === "/index.html")) {
      return send(res, 200, HTML, "text/html");
    }
    if (req.method === "GET" && path === "/styles.css") {
      return send(res, 200, STYLES, "text/css");
    }
    if (req.method === "GET" && path === "/app.js") {
      const availability = servers.get(instanceId)?.agentActions ?? agentActionAvailability();
      return send(res, 200, `const agentActions = ${JSON.stringify(availability)};\n${APP_JS}`, "text/javascript");
    }
    if (req.method === "GET" && path === "/api/state") {
      const next = await getDashboard(false);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (path.startsWith("/api/ci-report") || path.startsWith("/ci-report/") || path.startsWith("/api/health/")) {
      if ((await loadPrefs()).healthRefresh === "off") {
        return send(res, 409, { error: "Health is turned off in Settings.", code: "health_off" });
      }
    }
    if (req.method === "GET" && path === "/api/ci-report") {
      return send(res, 200, await loadCiReport());
    }
    if (req.method === "POST" && path === "/api/ci-report/generate") {
      const { repository, toolbarRefresh } = await readBody(req);
      const prefs = await loadPrefs();
      const { healthRefresh } = prefs;
      if (healthRefresh === "off" || (healthRefresh === "manual" && toolbarRefresh !== true)) {
        return send(res, 409, { error: "Use the Health toolbar Refresh button to generate a report." });
      }
      if (!fullRepositories().includes(repository)) {
        return send(res, 400, { error: "Not a full-collection repository: " + repository });
      }
      const watchesRepository = () => activeIds(prefs).some((id) =>
        (hostFromAccountId(id) ?? "github.com") === "github.com" &&
        accountConfig(prefs, id).repos.some((repo) => repo.toLowerCase() === repository.toLowerCase()));
      if (toolbarRefresh === true && Object.keys(prefs.accounts ?? {}).length && !watchesRepository()) {
        return send(res, 200, await loadCiReport());
      }
      let auth;
      try {
        auth = await resolveAuth(prefs);
      } catch (error) {
        if (!["gh_cli_missing", "gh_cli_lookup_failed", "gh_cli_discovery_failed"].includes(error.code)) {
          return send(res, 503, { error: "GitHub account discovery failed. Check the Accounts tab and GitHub CLI configuration." });
        }
        // A watched repository (or an explicit request) still needs sign-in guidance.
        auth = { accounts: [], tokenById: new Map() };
      }
      if (toolbarRefresh === true && !watchesRepository()) {
        return send(res, 200, await loadCiReport());
      }
      try {
        startGeneration({ repository, githubTokens: ciGitHubTokens(auth, repository) });
      } catch (error) {
        return send(res, 400, { error: error.message });
      }
      return send(res, 202, await loadCiReport());
    }
    if (req.method === "GET" && path.startsWith("/ci-report/")) {
      return await serveCiReportFile(res, path);
    }
    if (req.method === "GET" && path === "/api/prefs") {
      return send(res, 200, { prefs: await loadPrefs() });
    }
    if (req.method === "POST" && path === "/api/refresh") {
      const next = await getDashboard(true, { toolbarRefresh: true });
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/auto-apply") {
      const { enabled } = await readBody(req);
      if (typeof enabled !== "boolean") {
        return send(res, 400, { error: "enabled must be a boolean" });
      }
      const prefs = await updatePrefs((latest) => { latest.autoApplyUpdates = enabled; });
      if (cache) cache = { ...cache, prefs };
      broadcastPreferences(prefs);
      return send(res, 200, { prefs });
    }
    if (req.method === "POST" && path === "/api/layout") {
      const { layout } = await readBody(req);
      if (layout !== "grid" && layout !== "rows") {
        return send(res, 400, { error: "layout must be grid or rows" });
      }
      const prefs = await updatePrefs((latest) => {
        if (latest.layoutRevision === Number.MAX_SAFE_INTEGER) throw new Error("Layout revision limit reached");
        latest.layout = layout;
        latest.layoutRevision++;
      });
      if (cache) cache = { ...cache, prefs };
      broadcastPreferences(prefs);
      return send(res, 200, { prefs });
    }
    if (req.method === "POST" && path === "/api/mode") {
      const { mode } = await readBody(req);
      const next = ["review", "issues", "ship", "health"].includes(mode)
        ? await setDashboardMode(mode)
        : await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/prefs") {
      // Release milestone + notification preferences + draft visibility. Watched
      // repos are configured per account via /api/account/repos.
      const body = await readBody(req);
      if (body.healthRefresh !== undefined && !HEALTH_REFRESH_MODES.includes(body.healthRefresh)) {
        return send(res, 400, { error: "healthRefresh must be automatic, manual, or off" });
      }
      await updatePrefs((prefs) => {
        if (typeof body.release === "string" && body.release.trim()) prefs.release = body.release.trim();
        if (typeof body.showDrafts === "boolean") prefs.showDrafts = body.showDrafts;
        if (typeof body.detachedSessions === "boolean") prefs.detachedSessions = body.detachedSessions;
        if (body.healthRefresh !== undefined) prefs.healthRefresh = body.healthRefresh;
        if (body.notifications) prefs.notifications = { ...prefs.notifications, ...body.notifications };
      });
      const next = await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/account/toggle") {
      const { id, active } = await readBody(req);
      if (typeof id === "string" && id) {
        await updatePrefs((prefs) => { setAccountActive(prefs, id, !!active); });
        invalidateAuth();
      }
      const next = await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/account/repos") {
      // Persist a single account's watched repos. Deliberately does NOT broadcast:
      // the iframe that owns the repo editor is mid-edit and a broadcast would
      // clobber its local draft. The dashboard cache is still recomputed.
      const { id, repos } = await readBody(req);
      if (typeof id === "string" && id) {
        // Pass an empty fallback so a cleared submission resets to the account's own
        // default (public vs Proxima) inside setAccountRepos, rather than parseRepos
        // pre-filling the public default here.
        await updatePrefs((prefs) => { setAccountRepos(prefs, id, parseRepos(repos, [])); });
        invalidateAuth();
      }
      const next = await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/health/pipeline/add") {
      const { url: pipelineUrl, branch } = await readBody(req);
      if (typeof pipelineUrl !== "string" || !pipelineUrl.trim()) {
        return send(res, 400, { error: "An Azure DevOps pipeline URL is required.", code: "invalid_pipeline_url" });
      }
      try {
        const next = await addAzurePipelineSource(pipelineUrl, branch);
        recordDisplayedSnapshot(instanceId, next.dashboard);
        return send(res, 200, next);
      } catch (error) {
        return send(res, 400, { error: error.message, code: error.code ?? "invalid_pipeline" });
      }
    }
    if (req.method === "POST" && path === "/api/health/pipeline/remove") {
      const { id } = await readBody(req);
      if (typeof id !== "string" || !id.trim()) {
        return send(res, 400, { error: "A pipeline id is required.", code: "invalid_pipeline" });
      }
      try {
        const next = await removeAzurePipelineSource(id);
        recordDisplayedSnapshot(instanceId, next.dashboard);
        return send(res, 200, next);
      } catch (error) {
        return send(res, 400, { error: error.message, code: error.code ?? "invalid_pipeline" });
      }
    }
    if (req.method === "POST" && path === "/api/health/order") {
      const { order } = await readBody(req);
      if (!Array.isArray(order)) {
        return send(res, 400, { error: "Health source order must be an array.", code: "invalid_health_order" });
      }
      try {
        const next = await setHealthSourceOrder(order, instanceId);
        recordDisplayedSnapshot(instanceId, next.dashboard);
        return send(res, 200, next);
      } catch (error) {
        return send(res, 400, { error: error.message, code: error.code ?? "invalid_health_order" });
      }
    }
    if (req.method === "POST" && path === "/api/health/action") {
      const availability = servers.get(instanceId)?.agentActions ?? agentActionAvailability();
      if (!availability.available) {
        return send(res, 409, { error: availability.reason, code: "agent_session_required" });
      }
      const { kind, target, source } = await readBody(req);
      if (!agentSend) {
        return send(res, 503, { error: "The Copilot session is not ready yet. Try again in a moment." });
      }
      const resolvedSource = resolveHealthSource(source, instanceId);
      if (!resolvedSource) {
        return send(res, 400, { error: "This health source is no longer in view. Refresh and try again." });
      }
      const prefs = await loadPrefs();
      let prompt;
      try {
        prompt = buildHealthActionPrompt(kind, resolvedSource, target, prefs);
      } catch (error) {
        return send(res, 400, { error: error.message });
      }
      const log = buildHealthActionLog(kind, resolvedSource, target);
      const result = await agentSend({ prompt, log });
      const messageId = typeof result === "string" ? result : (result && result.messageId) ?? null;
      const queued = typeof result === "object" && result ? !!result.queued : false;
      return send(res, 200, {
        ok: true,
        kind,
        target: resolveHealthActionTarget(resolvedSource, target),
        messageId,
        queued,
      });
    }
    if (req.method === "POST" && path === "/api/agent/action") {
      // A card action button (Test / Review / Resolve conflicts / Address review)
      // posts { kind, target, pr }. target is "new-session" (open a sub-session in the
      // PR's repo) or "current-session" (work here). We build the prompt and hand it to
      // the main session via the injected bridge; the agent then opens a sub-session or
      // works the PR. This route does not touch the dashboard cache, so it neither
      // refreshes nor broadcasts.
      const availability = servers.get(instanceId)?.agentActions ?? agentActionAvailability();
      if (!availability.available) {
        return send(res, 409, { error: availability.reason, code: "agent_session_required" });
      }
      const { kind, target, pr } = await readBody(req);
      if (!agentSend) {
        return send(res, 503, { error: "The Copilot session is not ready yet. Try again in a moment." });
      }
      // Resolve the PR from server-side cache before building any prompt, so the operational
      // instruction handed to the agent uses this server's own canonical url and never a
      // client-tampered url/host/path (see resolveActionPr / agent.mjs safePrUrl). A descriptor
      // that doesn't resolve to a unique cached PR is rejected outright: we never reconstruct a
      // target from the client's owner/repo/number, so a tampered or aged-out card can't retarget
      // a tool-enabled action at an arbitrary github.com PR (or a same-slug dotcom repo).
      const resolvedPr = resolveActionPr(pr, instanceId);
      if (!resolvedPr) {
        return send(res, 400, { error: "This pull request is no longer in view. Refresh and try again." });
      }
      const prefs = await loadPrefs();
      let prompt;
      try {
        prompt = buildAgentActionPrompt(kind, resolvedPr, target, prefs);
      } catch (e) {
        return send(res, 400, { error: e.message });
      }
      const log = buildAgentActionLog(kind, resolvedPr, target);
      const result = await agentSend({ prompt, log });
      // Tolerate a bare messageId string in case an older bridge is wired.
      const messageId = typeof result === "string" ? result : (result && result.messageId) ?? null;
      const queued = typeof result === "object" && result ? !!result.queued : false;
      // Report the target actually used, not the one requested: buildAgentActionPrompt degrades
      // new-session to current-session for non-github.com (GHES) PRs, so echoing the raw request
      // would tell the client "Opened in a new session" when the work is really running in place.
      const effectiveTarget = resolveActionTarget(resolvedPr, target);
      return send(res, 200, { ok: true, kind, target: effectiveTarget, messageId, queued });
    }
    if (req.method === "POST" && path === "/api/open-pr") {
      if (!browserOpen) {
        return send(res, 503, { error: "The in-app browser is not ready yet. Try again in a moment." });
      }
      const { url } = await readBody(req);
      const pr = findCachedLinkedPullRequest(url, instanceId);
      if (!pr) {
        return send(res, 400, { error: "This pull request is no longer linked to a visible issue. Refresh and try again." });
      }
      const opened = await browserOpen(pr);
      return send(res, 200, { ok: true, instanceId: opened?.instanceId ?? null });
    }
    if (req.method === "POST" && path === "/api/notifications/dismiss") {
      const { id } = await readBody(req);
      if (typeof id === "string" && id) {
        await updatePrefs((prefs) => {
          if (!prefs.dismissedNotifications.includes(id)) prefs.dismissedNotifications.push(id);
        });
      }
      const next = await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/notifications/dismiss-all") {
      const current = await getDashboard(false);
      const ids = (current.dashboard.notifications || []).map((n) => n.id).filter(Boolean);
      await updatePrefs((prefs) => {
        const set = new Set(prefs.dismissedNotifications);
        for (const id of ids) set.add(id);
        prefs.dismissedNotifications = [...set];
      });
      const next = await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "POST" && path === "/api/notifications/restore") {
      await updatePrefs((prefs) => { prefs.dismissedNotifications = []; });
      const next = await getDashboard(true);
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "GET" && path === "/api/accounts") {
      const next = await rescanAccounts();
      recordDisplayedSnapshot(instanceId, next.dashboard);
      return send(res, 200, next);
    }
    if (req.method === "GET" && path === "/events") {
      res.writeHead(200, {
        "Content-Type": "text/event-stream",
        "Cache-Control": "no-cache",
        Connection: "keep-alive",
      });
      res.write(": connected\n\n");
      sseClients.add(res);
      // Remember which instance owns this stream so stopInstance ends only its own clients.
      clientInstance.set(res, instanceId);
      // Start the shared cadence before replaying metadata so this client gets an exact deadline even
      // when it is the first canvas to connect after the extension process starts.
      ensurePoller();
      writeSseResponse(res, "poll-schedule", JSON.stringify({ nextPollAt }));
      if (cache) {
        writeSseResponse(res, "snapshot", JSON.stringify({
          seq: cache.dashboard.seq,
          fetchedAt: cache.dashboard.fetchedAt ?? null,
          prefs: cache.prefs,
          nextPollAt,
        }));
      }
      req.on("close", () => { sseClients.delete(res); clientInstance.delete(res); });
      return;
    }
    return send(res, 404, { error: "not found" });
  } catch (e) {
    // The error path's logger is the async session log, which can itself reject when the session
    // has disconnected — often the same failure that landed us here (e.g. a rejected agentSend).
    // Firing it without observing that rejection would surface as an unhandled rejection and can
    // terminate the extension host, so swallow the logger's own failure — sync via try, async via
    // .catch — exactly as backgroundRefresh does.
    try {
      const logged = log?.(`request error ${path}: ${e.message}`);
      logged?.catch?.(() => {});
    } catch { /* logger unavailable */ }
    return send(res, 500, { error: e.message });
  }
}

export async function startInstance(instanceId, log, sessionContext, previewSidebar = false) {
  const agentActions = agentActionAvailability(sessionContext, previewSidebar);
  let entry = servers.get(instanceId);
  if (entry) {
    entry.agentActions = agentActions;
    return entry;
  }
  if (log) bgLog = log;
  const server = createServer((req, res) => handle(req, res, log, instanceId));
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const port = server.address().port;
  entry = { server, url: `http://127.0.0.1:${port}/`, agentActions };
  servers.set(instanceId, entry);
  return entry;
}

export async function stopInstance(instanceId) {
  const entry = servers.get(instanceId);
  if (!entry) return;
  servers.delete(instanceId);
  displayedSnapshots.delete(instanceId);
  // SSE responses are long-lived, so server.close() would hang forever waiting for them
  // to drain. End the open event streams first, then force any lingering sockets closed so
  // shutdown completes promptly (e.g. when the canvas iframe is still connected). sseClients
  // is shared across all instances, so end ONLY the streams this instance accepted —
  // otherwise closing one canvas would disconnect every other still-open canvas.
  for (const res of [...sseClients]) {
    if (clientInstance.get(res) !== instanceId) continue;
    try { res.end(); } catch { /* already torn down */ }
    sseClients.delete(res);
    clientInstance.delete(res);
  }
  const closed = new Promise((resolve) => entry.server.close(() => resolve()));
  if (typeof entry.server.closeAllConnections === "function") {
    entry.server.closeAllConnections();
  }
  await closed;
}

export async function forceRefresh() {
  return getDashboard(true);
}

export async function refreshInBackground() {
  if (usesCachedHealth(currentPrefs)) return showCachedHealth(currentPrefs);
  return startCompute({ progress: false, background: true });
}

export async function rescanAccounts() {
  const prefs = await loadPrefs();
  const auth = await resolveAuth(prefs, { reprobe: true });
  const next = await startCompute(undefined, true, false, true);
  return { accounts: auth.accounts, activeAccounts: next.dashboard.activeAccounts ?? [], ...next };
}

export async function toggleAccount(id, active) {
  await updatePrefs((prefs) => { setAccountActive(prefs, id, !!active); });
  invalidateAuth();
  return getDashboard(true);
}

export async function setReposFor(id, repos) {
  // Empty fallback: a cleared list resets to the account's own default in
  // setAccountRepos (public vs Proxima) instead of parseRepos forcing the public one.
  await updatePrefs((prefs) => { setAccountRepos(prefs, id, parseRepos(repos, [])); });
  invalidateAuth();
  return getDashboard(true);
}

export async function addAzurePipelineSource(url, branch) {
  if ((await loadPrefs()).healthRefresh === "off") {
    const error = new Error("Health is turned off in Settings.");
    error.code = "health_off";
    throw error;
  }
  const pipeline = await resolveAzureDevOpsPipeline(url, { branch });
  await updatePrefs((prefs) => { addAzurePipeline(prefs, pipeline); });
  return getDashboard(true);
}

export async function setDashboardMode(mode) {
  const prefs = await updatePrefs((next) => { next.mode = mode; });
  const saved = activateCachedMode(prefs);
  if (saved) return saved;
  const task = modeTasks.get(dashboardInputKey(prefs));
  if (task && task.authEpoch === authEpoch && !task.waitingFor) {
    inflightTask = task;
    inflight = task.promise;
    if (task.partial && sseClients.size > 0) {
      const dashboard = { ...task.partial.dashboard, seq: ++stateSeq };
      applyHealthOrder(dashboard, prefs.healthOrder);
      task.partial = { dashboard, prefs };
      broadcastState(dashboard, prefs);
    }
    return task.promise;
  }
  return startCompute({ progress: true }, true, true, true, prefs);
}

export async function removeAzurePipelineSource(id) {
  await updatePrefs((prefs) => {
    const known = prefs.azurePipelines.some((pipeline) => pipeline.id === id);
    if (!known) {
      const error = new Error("The Azure DevOps pipeline is no longer configured.");
      error.code = "pipeline_not_found";
      throw error;
    }
    removeAzurePipeline(prefs, id);
  });
  return getDashboard(true);
}

export async function setHealthSourceOrder(order, instanceId) {
  const displayed = displayedSnapshots.get(instanceId);
  if (displayed?.mode === "health" && displayed.loading) {
    const error = new Error("Wait for health sources to finish loading before reordering.");
    error.code = "health_sources_loading";
    throw error;
  }
  const currentItems = displayed?.health?.items
    ?? cache?.dashboard?.health?.items
    ?? resolveSnapshot?.health?.items;
  const currentIds = Array.isArray(currentItems)
    ? currentItems.map((item) => item?.id).filter((id) => typeof id === "string" && id)
    : [];
  if (currentIds.length === 0) {
    const error = new Error("No health sources are currently available to reorder.");
    error.code = "health_sources_unavailable";
    throw error;
  }

  const currentSet = new Set(currentIds);
  const submitted = [];
  const seen = new Set();
  for (const raw of order) {
    const id = String(raw ?? "").trim();
    if (currentSet.has(id) && !seen.has(id)) {
      seen.add(id);
      submitted.push(id);
    }
  }
  for (const id of currentIds) {
    if (!seen.has(id)) submitted.push(id);
  }
  const normalizedDashboard = { health: { items: [...currentItems] } };
  applyHealthOrder(normalizedDashboard, submitted);
  const normalizedSubmitted = normalizedDashboard.health.items.map((item) => item.id);

  const prefs = await updatePrefs((next) => {
    const unseen = (next.healthOrder ?? []).filter((id) => !currentSet.has(id));
    setHealthOrder(next, [...normalizedSubmitted, ...unseen]);
  });

  const dashboards = new Set([cache?.dashboard, resolveSnapshot].filter(Boolean));
  for (const dashboard of dashboards) applyHealthOrder(dashboard, prefs.healthOrder);
  if (cache?.dashboard) {
    cache.dashboard.seq = ++stateSeq;
    cache = { ...cache, prefs, at: Date.now(), inputKey: dashboardInputKey(prefs) };
    modeCaches.set(cache.dashboard.mode, cache);
    broadcastState(cache.dashboard, prefs);
    return cache;
  }
  return getDashboard(false);
}

export { getDashboard };
