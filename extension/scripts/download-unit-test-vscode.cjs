'use strict';

const path = require('path');
const { pathToFileURL } = require('url');

const DOWNLOAD_ATTEMPTS = 3;
const RETRY_DELAY_MS = 15000;

/**
 * Runs `download` until it succeeds or the attempts run out, then rethrows the last error.
 *
 * `@vscode/test-electron` checks a pinned version against
 *   https://update.code.visualstudio.com/api/releases/stable?released=true
 * before downloading, and does not retry that request. The service occasionally answers with a
 * body that is not JSON ("Failed to parse response from ... as JSON"), which fails the whole job
 * even though the pinned version exists. Its own archive download is retried, but only after that
 * check has passed.
 */
async function downloadWithRetries(download, options, { attempts, retryDelayMs, sleep, warn }) {
  let lastError;
  for (let attempt = 1; attempt <= attempts; attempt++) {
    try {
      return await download(options);
    }
    catch (error) {
      lastError = error;
      if (attempt === attempts) {
        break;
      }

      warn(`VS Code download failed on attempt ${attempt}/${attempts}: ${error instanceof Error ? error.message : String(error)}`);
      await sleep(retryDelayMs * attempt);
    }
  }

  throw lastError;
}

/**
 * Downloads the VS Code build that `.vscode-test.mjs` pins into the default `.vscode-test` cache.
 * When the build is already unpacked there, `vscode-test` reuses it without asking the releases
 * service anything, so running this first moves the flaky network step out of the test run.
 */
async function main() {
  const extensionRoot = path.resolve(__dirname, '..');
  const { default: config } = await import(pathToFileURL(path.join(extensionRoot, '.vscode-test.mjs')).href);
  const { download } = require('@vscode/test-electron');

  await downloadWithRetries(download, { version: config.version, timeout: config.download?.timeout }, {
    attempts: DOWNLOAD_ATTEMPTS,
    retryDelayMs: RETRY_DELAY_MS,
    sleep: milliseconds => new Promise(resolve => setTimeout(resolve, milliseconds)),
    warn: message => console.warn(message),
  });
}

if (require.main === module) {
  main().catch(error => {
    console.error(error);
    process.exit(1);
  });
}

module.exports = { downloadWithRetries };
