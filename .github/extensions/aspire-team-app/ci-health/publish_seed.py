"""Collect a GitHub-only CI seed or publish a validated bootstrap seed."""

import argparse
import gzip
import json
import os
import re
import subprocess
import sys
import threading
import time
from pathlib import Path

import ci_health as health
import published_seed as seed
import run
import sources
from shared_json_store import SharedJsonStore


class QuotaExhausted(RuntimeError):
    pass


class GitHubQuota:
    """Wait out primary REST quota resets without extending the sleep budget."""

    def __init__(self, budget, *, runner=subprocess.run, sleep=time.sleep, clock=time.time):
        if budget < 0:
            raise ValueError("CI_HEALTH_RATE_LIMIT_WAIT_SECONDS must be nonnegative")
        self.remaining = budget
        self.runner, self.sleep, self.clock = runner, sleep, clock
        self.lock = threading.Lock()
        self.generation = 0
        self.exhausted = False

    def wait_if_primary(self, detail, generation):
        if not re.search(r"API rate limit exceeded|primary rate limit", detail, re.IGNORECASE):
            return False
        with self.lock:
            if self.exhausted:
                raise QuotaExhausted("GitHub primary rate limit wait budget exhausted")
            if generation != self.generation:
                return True  # Another collector worker already waited for this reset.
            if self.remaining:
                # gh reports primary exhaustion on stderr without response headers.
                # The core-quota endpoint supplies the reset header without charging core quota.
                result = self.runner(["gh", "api", "--include", "--hostname", "github.com", "rate_limit"],
                                     capture_output=True, check=True, text=True, timeout=15)
                reset = re.search(r"^x-ratelimit-reset:\s*(\d+)\s*$", result.stdout, re.MULTILINE | re.IGNORECASE)
                resource = re.search(r"^x-ratelimit-resource:\s*core\s*$", result.stdout, re.MULTILINE | re.IGNORECASE)
                if not reset or not resource:
                    raise QuotaExhausted("GitHub primary limit response has no core X-RateLimit-Reset")
                delay = max(1, int(reset[1]) - self.clock() + 1)
                if delay <= self.remaining:
                    self.remaining -= delay
                    print(f"GitHub primary API quota exhausted; waiting {delay:.0f}s for reset", file=sys.stderr)
                    self.sleep(delay)
                    self.generation += 1
                    return True
            self.exhausted = True
            raise QuotaExhausted("GitHub primary rate limit wait budget exhausted")

    def __call__(self, command, **kwargs):
        while True:
            with self.lock:
                if self.exhausted:
                    raise QuotaExhausted("GitHub primary rate limit wait budget exhausted")
                generation = self.generation
            result = self.runner(command, **kwargs)
            error = result.stderr or ""
            if isinstance(error, bytes):
                error = error.decode(errors="replace")
            if not result.returncode or not self.wait_if_primary(error, generation):
                return result
            # Artifact downloads redirect stdout to a seekable file.
            output = kwargs.get("stdout")
            if hasattr(output, "truncate"):
                output.seek(0)
                output.truncate()


def github_config(config):
    filtered = {**config, "sources": [source for source in config["sources"]
                                       if source["provider"] == sources.GITHUB]}
    # Both report roles must resolve in the GitHub projection; never silently
    # collect a private source to satisfy a role.
    sources.compile_config(filtered)
    return filtered


def collect(out, *, seed_repository, from_local_cache=False, quota=None):
    started = time.monotonic()
    config_path = health.rolling_prompt_path()
    raw_config = github_config(sources.load_config(config_path))
    repository = health.configure_repository(raw_config)
    if repository != health.DEFAULT_GITHUB_REPOSITORY:
        raise ValueError("the public seed must collect the public microsoft/aspire repository")
    out = Path(out).resolve()
    if out.exists() and any(out.iterdir()):
        raise ValueError(f"output directory must be new or empty: {out}")
    work = out / "work"
    work.mkdir(parents=True)
    now = run._now()
    cutoff = run._iso(now)
    config = sources.compile_config(raw_config)
    quota = quota or GitHubQuota(0)
    prior = None
    if from_local_cache:
        local, _, label = run._seed(SharedJsonStore(), config, now)
        if local is None:
            raise ValueError("no compatible local collection cache to warm the dry run")
        _, prior = seed.decode(seed.encode(config, local["now"], local["state"]), config, now)
    else:
        label = "published_github_seed"
        while True:
            generation = quota.generation
            try:
                _, prior = seed.get(config, now, repository=seed_repository, branch=seed.BRANCH)
                break
            except seed.UNAVAILABLE as exc:
                if quota.wait_if_primary(str(exc), generation):
                    continue
                label = "cold"
                print(f"Could not reuse published CI seed; collecting from GitHub: "
                      f"{health._collector_redact(str(exc))[:256]}", file=sys.stderr)
                break
    discovered, _ = sources.discover(raw_config, cutoff, work / "release-discovery", command_runner=quota,
                                     record_provider_attempts=health._provider_retry_recorder(work))
    config = sources.compile_config(raw_config, discovered)
    state_path = work / "rolling-source-state.json"
    if prior is not None:
        health.write_rolling_source_state(state_path, prior)
    health.collect_rolling_report(
        config_path, work, cutoff, None, "rolling-health.png", "rolling-health-public.json",
        source_state_path=state_path, source_mode="local", source_seed=label, resolved_config=config,
        command_runner=quota,
    )
    metrics = json.loads((work / "collection-metrics.json").read_bytes())
    if metrics.get("complete") is not True:
        raise ValueError("cannot publish an incomplete CI seed collection")
    state = health.load_rolling_source_state(state_path)
    raw = seed.encode(config, cutoff, state)
    gzip_bytes = gzip.compress(raw, mtime=0)
    # Apply the same compatibility, checksum and privacy gate the client uses
    # before placing anything in the public branch.
    seed.read_bytes(gzip_bytes, config, now)
    path = out / seed.FILENAME
    path.write_bytes(gzip_bytes)
    return path, {
        "cutoff": cutoff, "raw_bytes": len(raw), "gzip_bytes": len(gzip_bytes),
        "provider_commands": metrics["provider_commands"], "mode": metrics["mode"],
        "refresh_selection": metrics["refresh_selection"],
        "seconds": round(time.monotonic() - started, 1),
    }


def publish(data, remote):
    def git(*args, input=None):
        return subprocess.run(["git", "--no-pager", *args], input=input,
                              stdout=subprocess.PIPE, check=True).stdout.strip()

    # Build a parentless commit without checking out the data branch or staging
    # raw provider files. The entire tree is the one validated seed blob.
    blob = git("hash-object", "-w", "--stdin", input=data)
    tree = git("mktree", input=b"100644 blob " + blob + b"\t" + seed.FILENAME.encode() + b"\n")
    commit = git("-c", "user.name=github-actions[bot]",
                 "-c", "user.email=41898282+github-actions[bot]@users.noreply.github.com",
                 "commit-tree", tree.decode(), "-m", "Refresh GitHub CI health seed").decode()
    git("push", "--force", "--", remote, f"{commit}:refs/heads/{seed.BRANCH}")
    return commit


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out-dir", help="new or empty output directory for collection")
    parser.add_argument("--publish", action="store_true", help="replace the data branch")
    parser.add_argument("--seed-file", help="validate and publish an existing .json.gz without collecting")
    parser.add_argument("--remote", help="Git remote for a local bootstrap push")
    parser.add_argument("--from-local-cache", action="store_true",
                        help="warm a local dry run from compatible cached GitHub lanes without changing the cache")
    args = parser.parse_args(argv)
    if args.seed_file:
        if not args.publish or args.out_dir or args.from_local_cache:
            parser.error("--seed-file requires --publish and is exclusive with collection options")
    elif not args.out_dir:
        parser.error("--out-dir is required when collecting a seed")
    in_actions = os.environ.get("GITHUB_ACTIONS") == "true"
    if args.publish and not in_actions and (not args.seed_file or not args.remote):
        parser.error("local publication requires --seed-file and an explicit --remote")
    if args.publish and (args.from_local_cache or os.environ.get("ASPIRE_CI_SEED_FILE")):
        parser.error("use --seed-file to publish an existing local seed")
    os.environ["GH_HOST"] = "github.com"
    repository = os.environ.get("GITHUB_REPOSITORY")
    if args.publish and in_actions and not repository:
        parser.error("--publish requires GITHUB_REPOSITORY")
    if args.seed_file:
        config = sources.compile_config(github_config(sources.load_config(health.rolling_prompt_path())))
        data = seed.file_bytes(args.seed_file)
        cutoff, state = seed.read_bytes(data, config, run._now())
        required_lanes = {lane["id"] for lane in config["lanes"]}
        if not required_lanes <= health._rolling_reusable_lane_ids(state, config):
            raise ValueError("bootstrap seed is missing compatible configured GitHub lanes")
        result = {"cutoff": run._iso(cutoff), "gzip_bytes": len(data)}
    else:
        quota = GitHubQuota(int(os.environ.get("CI_HEALTH_RATE_LIMIT_WAIT_SECONDS", "0")))
        path, result = collect(args.out_dir, seed_repository=repository, from_local_cache=args.from_local_cache,
                               quota=quota)
        data = seed.file_bytes(path) if args.publish else None
    if args.publish:
        result["head"] = publish(data, args.remote or "origin")
    print(json.dumps(result))


if __name__ == "__main__":
    main()
