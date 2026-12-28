'use strict';

const { runWithRetries } = require('./e2e-download-retry');

function getPositiveIntegerSetting(env, name, defaultValue) {
  const configured = Number(env[name] || defaultValue);
  if (!Number.isInteger(configured) || configured <= 0) {
    throw new Error(`${name} must be a positive integer. Got '${env[name]}'.`);
  }

  return configured;
}

function getSetupDownloadRetryOptions(env, { beforeRetry, terminateOrphansUnder }) {
  return {
    attempts: getPositiveIntegerSetting(env, 'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_ATTEMPTS', 5),
    retryDelayMs: getPositiveIntegerSetting(env, 'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_DELAY_MS', 15000),
    // Doubling turns the 15s base into 15s, 30s, 60s and 120s waits. The ChromeDriver manifest fetch
    // can answer HTTP 429 for longer than five attempts at a flat 15s cover (#23202).
    backoffFactor: getPositiveIntegerSetting(env, 'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_RETRY_BACKOFF_FACTOR', 2),
    // Keeps a single wait from growing without bound when the attempt count is raised. It does not
    // limit the total setup time: attempts, per-attempt timeouts and waits add up.
    maxRetryDelayMs: 120000,
    beforeRetry,
    timeout: getPositiveIntegerSetting(env, 'ASPIRE_EXTENSION_E2E_SETUP_DOWNLOAD_TIMEOUT_MS', 240000),
    // Orphans are matched by the path ExTester was actually given, which is the projection rather
    // than the candidate whenever the cache path is not inert to the command interpreter.
    terminateOrphansUnder,
  };
}

/**
 * Downloads VS Code and then ChromeDriver through ExTester, retrying each step with the setup
 * download policy. `execute` runs one attempt and `sleep` waits between attempts; the runner passes
 * its real process runner and the default blocking sleep, tests pass fakes.
 */
function downloadSetupArtifacts({ env, nodeExecutable, extesterCli, vscodeVersion, downloadDirectory, extestEnv, beforeRetry, execute, logStep, sleep }) {
  const options = getSetupDownloadRetryOptions(env, { beforeRetry, terminateOrphansUnder: downloadDirectory });
  const steps = [
    { title: 'Downloading VS Code', extesterCommand: 'get-vscode' },
    { title: 'Downloading ChromeDriver', extesterCommand: 'get-chromedriver' },
  ];

  for (const { title, extesterCommand } of steps) {
    logStep(title);
    const args = [extesterCli, extesterCommand, '--storage', downloadDirectory, '--code_version', vscodeVersion];
    runWithRetries(() => execute(nodeExecutable, args, extestEnv, options), {
      attempts: options.attempts,
      retryDelayMs: options.retryDelayMs,
      backoffFactor: options.backoffFactor,
      maxRetryDelayMs: options.maxRetryDelayMs,
      beforeRetry: options.beforeRetry,
      description: `${nodeExecutable} ${args.join(' ')}`,
      ...(sleep ? { sleep } : {}),
    });
  }
}

module.exports = {
  downloadSetupArtifacts,
  getSetupDownloadRetryOptions,
};
