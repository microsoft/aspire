import { execFile } from "node:child_process";
import { createReadStream } from "node:fs";
import { mkdtemp, rm, stat } from "node:fs/promises";
import { tmpdir } from "node:os";
import { isAbsolute, join } from "node:path";
import { promisify } from "node:util";
import { boundedBytes, decodeSnapshot, repository } from "./ci-snapshot.mjs";

const runDotnet = promisify(execFile);

export async function collectCiSnapshot(checkout, token, { run = runDotnet, now = Date.now } = {}) {
  if (!isAbsolute(checkout)) throw new Error("CiHealth requires an absolute checkout path.");
  if (!token) throw new Error("CiHealth requires a selected GitHub account.");
  const out = await mkdtemp(join(tmpdir(), "aspire-ci-collect-"));
  const file = join(out, "ci-health-seed.json.gz");
  // Do not pass Azure credentials or ambient GitHub tokens to the checkout's build.
  const env = Object.fromEntries(["PATH", "HOME", "USERPROFILE", "SystemRoot", "TMPDIR", "TEMP", "TMP",
    "DOTNET_ROOT", "NUGET_PACKAGES"].filter((key) => process.env[key]).map((key) => [key, process.env[key]]));
  env.GH_TOKEN = token;
  env.GIT_TERMINAL_PROMPT = "0";
  try {
    const localDotnet = join(checkout, ".dotnet", process.platform === "win32" ? "dotnet.exe" : "dotnet");
    const localInfo = await stat(localDotnet).catch((error) => {
      if (error.code !== "ENOENT") throw error;
      return null;
    });
    await run(localInfo?.isFile() ? localDotnet : "dotnet", ["run", "--project", "tools/CiHealth", "--", "collect",
      "--config", "tools/CiHealth/config.json", "--out-dir", out,
      "--remote", `https://github.com/${repository}.git`], { cwd: checkout, env });
    const snapshot = decodeSnapshot(await boundedBytes(createReadStream(file)), "github", now());
    return { ...snapshot, revision: `local-${snapshot.cutoff}` };
  } finally {
    // The collector may leave diagnostics or atomic-write scratch files on failure.
    await rm(out, { recursive: true, force: true });
  }
}
