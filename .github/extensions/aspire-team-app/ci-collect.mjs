import { execFile, spawn } from "node:child_process";
import { createReadStream } from "node:fs";
import { mkdtemp, realpath, rm, stat } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, isAbsolute, join, relative, sep } from "node:path";
import { promisify } from "node:util";
import { boundedBytes, decodeSnapshot, repository } from "./ci-snapshot.mjs";

const collectionTimeout = 15 * 60_000;
const exec = promisify(execFile);

async function runDotnet(command, args, { cwd, env, timeout }) {
  const windows = process.platform === "win32";
  // Keep the POSIX launcher and its children in their own process group.
  const child = spawn(command, args, { cwd, env, detached: !windows, stdio: ["ignore", "pipe", "pipe"], windowsHide: true });
  child.stdout.resume();
  child.stderr.resume();
  const closed = new Promise((resolve, reject) => {
    child.once("error", reject);
    child.once("close", (code, signal) => resolve({ code, signal }));
  });
  let timer;
  const deadline = new Promise((resolve) => { timer = setTimeout(() => resolve(null), timeout); });
  try {
    const result = await Promise.race([closed, deadline]);
    if (result) {
      if (result.code !== 0) throw Object.assign(new Error("CiHealth exited unsuccessfully."), { code: result.code ?? result.signal });
      return;
    }

    try {
      if (windows) {
        const taskkill = join(process.env.SystemRoot || "C:\\Windows", "System32", "taskkill.exe");
        await exec(taskkill, ["/pid", String(child.pid), "/t", "/f"], { timeout: 10_000, windowsHide: true });
      } else {
        process.kill(-child.pid, "SIGKILL");
      }
    } catch (error) {
      if (error.code !== "ESRCH") {
        // Leave the output alone if the termination tool could not stop the tree.
        throw Object.assign(new Error("Could not terminate the CiHealth process tree."), { code: "collection_termination_failed" });
      }
    }
    await closed;
    throw Object.assign(new Error("CiHealth collection exceeded its deadline."), { code: "collection_timeout" });
  } finally {
    clearTimeout(timer);
  }
}

async function fileInfo(path) {
  try {
    return await stat(path);
  } catch (error) {
    if (error.code !== "ENOENT") throw error;
    return null;
  }
}

async function worktreeRoot(directory) {
  for (let path = directory; ; path = dirname(path)) {
    // Linked worktrees have a .git file; ordinary checkouts have a directory.
    if (await fileInfo(join(path, ".git"))) return path;
    if (dirname(path) === path) return directory;
  }
}

function containsPath(parent, child) {
  const path = relative(parent, child);
  return !isAbsolute(path) && path !== ".." && !path.startsWith(`..${sep}`);
}

export async function collectCiSnapshot(checkout, token, {
  sessionDirectory, run = runDotnet, now = Date.now, timeout = collectionTimeout,
} = {}) {
  if (!isAbsolute(checkout)) throw new Error("CiHealth requires an absolute checkout path.");
  if (!sessionDirectory || !isAbsolute(sessionDirectory)) {
    throw Object.assign(new Error("Cannot verify the canvas session workspace."), { code: "session_checkout_unknown" });
  }
  const [root, session] = await Promise.all([realpath(checkout), realpath(sessionDirectory)]);
  const workspace = await worktreeRoot(session);
  if (containsPath(root, workspace) || containsPath(workspace, root)) {
    throw Object.assign(new Error("CiHealth requires a checkout outside the canvas session workspace."), { code: "session_checkout" });
  }
  if (!token) throw new Error("CiHealth requires a selected GitHub account.");
  const out = await mkdtemp(join(tmpdir(), "aspire-ci-collect-"));
  const file = join(out, "ci-health-seed.json.gz");
  // Do not pass Azure credentials or ambient GitHub tokens to the checkout's build.
  const env = Object.fromEntries(["PATH", "HOME", "USERPROFILE", "SystemRoot", "TMPDIR", "TEMP", "TMP",
    "DOTNET_ROOT", "NUGET_PACKAGES"].filter((key) => process.env[key]).map((key) => [key, process.env[key]]));
  env.GH_TOKEN = token;
  env.GIT_TERMINAL_PROMPT = "0";
  let cleanUp = true;
  try {
    const localDotnet = join(root, ".dotnet", process.platform === "win32" ? "dotnet.exe" : "dotnet");
    const localInfo = await fileInfo(localDotnet);
    // Keep compilation within this invocation instead of reusing persistent build servers.
    await run(localInfo?.isFile() ? localDotnet : "dotnet", ["run", "--disable-build-servers", "--project", "tools/CiHealth", "--", "collect",
      "--config", "tools/CiHealth/config.json", "--out-dir", out,
      "--remote", `https://github.com/${repository}.git`], { cwd: root, env, timeout });
    const snapshot = decodeSnapshot(await boundedBytes(createReadStream(file)), "github", now());
    return { ...snapshot, revision: `local-${snapshot.cutoff}` };
  } catch (error) {
    cleanUp = error?.code !== "collection_termination_failed";
    throw error;
  } finally {
    // The collector may leave diagnostics or atomic-write scratch files on failure.
    if (cleanUp) await rm(out, { recursive: true, force: true });
  }
}
