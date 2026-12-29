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
  let running = null;
  let queuedTopUp = null;
  let last = null;

  function load() {
    return {
      config: { repositories: ciHealthRepositories },
      repositories: { [repository]: { report, generation: { running: Boolean(running), ...running, last } } },
    };
  }

  async function refreshAzure(time, retry) {
    if (!retry && time < azureRetryAt) return;
    try {
      azure = await read("azure", azure, time);
      azureUnavailable = false;
      azureRetryAt = 0;
    } catch (error) {
      azureUnavailable = true;
      azureRetryAt = time + azureBackoff;
      log("Azure CI snapshot unavailable: " + (error?.code || error?.name || "Error"));
    }
  }

  function start({ automatic, allowed = async () => true, collect }) {
    const time = now();
    if (running) {
      // A toolbar refresh can join an automatic check without losing its requested collection.
      if (automatic || !collect || running.collecting) return false;
      queuedTopUp = { collect, allowed };
      running.collecting = true;
      return true;
    }
    if (automatic && last && time - Date.parse(last.finishedAt) < ciRefreshInterval) return false;
    const audit = randomUUID();
    running = { audit, startedAt: new Date(time).toISOString(), ...(collect ? { collecting: true } : {}) };
    const eligible = () => (queuedTopUp?.allowed ?? allowed)();
    const cutoff = (snapshot) => snapshot ? new Date(snapshot.cutoff).toISOString() : null;
    void (async () => {
      try {
        let githubError = false;
        try {
          published = await read("github", published, time);
          if (!github || published.cutoff >= github.cutoff) github = published;
        } catch (error) {
          githubError = true;
          log("GitHub CI snapshot refresh failed: " + (error?.code || error?.name || "Error"));
        }
        if (!(await eligible())) return;
        await refreshAzure(time, !automatic || Boolean(queuedTopUp));
        if (!(await eligible())) return;
        let collectionMessage = report?.collectionMessage ?? null;
        const topUp = collect ?? queuedTopUp?.collect;
        if (topUp) {
          try {
            const local = await topUp();
            if (!github || local.cutoff >= github.cutoff) github = local;
            githubError = false;
            collectionMessage = null;
          } catch (error) {
            log("Local CiHealth collection failed: " + (error?.code || error?.name || "Error"));
            collectionMessage = "Local CiHealth collection failed. Showing the last available data; check the configured checkout, SDK and GitHub account.";
          }
          if (!(await eligible())) return;
        } else if (report && report.cutoff !== cutoff(github)) {
          collectionMessage = null;
        }
        const showAzure = azureUnavailable ? null : azure;
        const finishedAt = new Date(now()).toISOString();
        if (github || showAzure) {
          const revision = `${github?.revision ?? ""}:${showAzure?.revision ?? ""}`;
          report = {
            repository,
            audit: revision,
            cutoff: cutoff(github),
            azureCutoff: cutoff(showAzure),
            renderedAt: !githubError || showAzure ? finishedAt : report?.renderedAt,
            azureAccess: azureUnavailable ? { reason: "snapshot_unavailable" } : null,
            collectionMessage,
            lanes: report?.audit === revision ? report.lanes
              : [...(github ? snapshotLanes(github) : []), ...(showAzure ? snapshotLanes(showAzure) : [])],
          };
        }
        last = { audit, ok: !githubError, finishedAt, ...(githubError ? {
          code: "github_snapshot_unavailable", message: "Could not refresh the published GitHub CI snapshot.",
        } : {}) };
      } catch (error) {
        log("CI report refresh failed: " + (error?.code || error?.name || "Error"));
        last = { audit, ok: false, message: "Could not refresh the CI report.", finishedAt: new Date(now()).toISOString() };
      } finally {
        if (last?.audit !== audit) {
          last = { audit, ok: false, message: "Health refresh stopped after settings changed.", finishedAt: new Date(now()).toISOString() };
        }
        queuedTopUp = null;
        running = null;
      }
    })();
    return true;
  }
  return { load, start };
}
