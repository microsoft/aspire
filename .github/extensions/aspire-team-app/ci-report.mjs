import { randomUUID } from "node:crypto";
import { ciHealthRepositories } from "./constants.mjs";
import { readSnapshot, repository, snapshotLanes } from "./ci-snapshot.mjs";

export const ciRefreshInterval = 10 * 60_000;
const azureBackoff = 30 * 60_000;

export function createCiReport({ read = readSnapshot, now = Date.now, log = () => {} } = {}) {
  let published;
  let github;
  let azure;
  let azureRetryAt = 0;
  let azureUnavailable = false;
  let report = null;
  let checking = null;
  let collecting = null;
  let lastCollection = null;
  let collectionMessage = null;
  let last = null;

  function load() {
    const active = checking ?? collecting;
    return {
      config: { repositories: ciHealthRepositories },
      repositories: { [repository]: { report, generation: {
        running: Boolean(active), checking: Boolean(checking), collecting: Boolean(collecting || checking?.topUp),
        collectionAudit: collecting?.audit ?? (checking?.topUp ? checking.audit : undefined),
        audit: active?.audit, startedAt: active?.startedAt, last, lastCollection,
      } } },
    };
  }

  async function refreshAzure(time, retry) {
    if (!retry && time < azureRetryAt) return;
    try {
      azure = await read("azure", azure, now);
      azureUnavailable = false;
      azureRetryAt = 0;
    } catch (error) {
      azureUnavailable = true;
      azureRetryAt = now() + azureBackoff;
      log("Azure CI snapshot unavailable: " + (error?.code || error?.name || "Error"));
    }
  }

  const cutoff = (snapshot) => snapshot ? new Date(snapshot.cutoff).toISOString() : null;

  function updateReport(refreshed) {
    const showAzure = azureUnavailable ? null : azure;
    if (!github && !showAzure) return;
    const revision = `${github?.revision ?? ""}:${showAzure?.revision ?? ""}`;
    report = {
      repository,
      audit: revision,
      cutoff: cutoff(github),
      azureCutoff: cutoff(showAzure),
      renderedAt: refreshed ? new Date(now()).toISOString() : report?.renderedAt,
      azureAccess: azureUnavailable ? { reason: "snapshot_unavailable" } : null,
      collectionMessage,
      lanes: report?.audit === revision ? report.lanes
        : [...(github ? snapshotLanes(github) : []), ...(showAzure ? snapshotLanes(showAzure) : [])],
    };
  }

  async function topUp({ audit, startedAt, topUp: { collect, allowed } }) {
    collecting = { audit, startedAt };
    try {
      const local = await collect();
      if (!(await allowed())) return;
      if (!github || local.cutoff >= github.cutoff) github = local;
      collectionMessage = null;
      updateReport(true);
    } catch (error) {
      log("Local CiHealth collection failed: " + (error?.code || error?.name || "Error"));
      collectionMessage = error?.code === "session_checkout"
        ? "Local CiHealth collection requires a checkout outside this canvas session. Showing published data."
        : error?.code === "collection_timeout"
          ? "Local CiHealth collection exceeded its 15-minute deadline. Showing the last available data."
          : "Local CiHealth collection failed. Showing the last available data; check the configured checkout, SDK and GitHub account.";
      updateReport(false);
    } finally {
      lastCollection = { audit };
      collecting = null;
    }
  }

  function start({ automatic, allowed = async () => true, collect }) {
    const time = now();
    if (collecting) collect = undefined;
    if (checking) {
      // A toolbar refresh can join an automatic check without losing its requested collection.
      if (automatic || !collect || checking.topUp) return false;
      checking.topUp = { collect, allowed };
      return true;
    }
    if (automatic && last && time - Date.parse(last.finishedAt) < ciRefreshInterval) return false;
    const audit = randomUUID();
    const check = checking = { audit, startedAt: new Date(time).toISOString(), topUp: collect ? { collect, allowed } : null };
    const eligible = () => (check.topUp?.allowed ?? allowed)();
    let startTopUp = false;
    void (async () => {
      try {
        let githubError = false;
        try {
          published = await read("github", published, now);
          if (!github || published.cutoff >= github.cutoff) github = published;
        } catch (error) {
          githubError = true;
          log("GitHub CI snapshot refresh failed: " + (error?.code || error?.name || "Error"));
        }
        if (!(await eligible())) return;
        await refreshAzure(now(), !automatic || Boolean(check.topUp));
        if (!(await eligible())) return;
        if (report && report.cutoff !== cutoff(github)) collectionMessage = null;
        updateReport(!githubError || Boolean(azure && !azureUnavailable));
        const finishedAt = new Date(now()).toISOString();
        last = { audit, ok: !githubError, finishedAt, ...(githubError ? {
          code: "github_snapshot_unavailable", message: "Could not refresh the published GitHub CI snapshot.",
        } : {}) };
        startTopUp = Boolean(check.topUp);
      } catch (error) {
        log("CI report refresh failed: " + (error?.code || error?.name || "Error"));
        last = { audit, ok: false, message: "Could not refresh the CI report.", finishedAt: new Date(now()).toISOString() };
      } finally {
        if (last?.audit !== audit) {
          last = { audit, ok: false, message: "Health refresh stopped after settings changed.", finishedAt: new Date(now()).toISOString() };
        }
        checking = null;
        if (startTopUp) void topUp(check);
      }
    })();
    return true;
  }
  return { load, start };
}
