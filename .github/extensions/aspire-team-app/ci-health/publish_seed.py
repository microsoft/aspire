"""Refresh the public GitHub-only cache for the Aspire Team App.

Start with compatible cached observations, collect the missing or changed data,
and validate the exact gzip readers will receive before updating the data branch.
The dry run uses the same collection and validation without the Git push.
"""

import argparse
from contextlib import contextmanager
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

    def __init__(self, budget, *, runner=subprocess.run, sleep=time.sleep, clock=time.time,
                 deadline=None, rebuild=False):
        if budget < 0:
            raise ValueError("CI_HEALTH_RATE_LIMIT_WAIT_SECONDS must be nonnegative")
        self.remaining = budget
        self.runner, self.sleep, self.clock = runner, sleep, clock
        self.deadline, self.rebuild = deadline, rebuild
        self.lock = threading.Lock()
        self.generation = 0
        self.exhausted = False

    def _remaining(self, end):
        if end is None:
            return None
        remaining = end - time.monotonic()
        if remaining <= 0:
            raise QuotaExhausted("GitHub collection deadline exhausted")
        return remaining

    @contextmanager
    def _locked(self, end):
        remaining = self._remaining(end)
        acquired = self.lock.acquire() if remaining is None else self.lock.acquire(timeout=remaining)
        if not acquired:
            raise QuotaExhausted("GitHub collection deadline exhausted waiting for quota lock")
        try:
            yield
        finally:
            self.lock.release()

    def wait_if_primary(self, detail, generation, end):
        if not re.search(r"API rate limit exceeded|primary rate limit", detail, re.IGNORECASE):
            return False
        with self._locked(end):
            if self.exhausted:
                raise QuotaExhausted("GitHub primary rate limit wait budget exhausted")
            if generation != self.generation:
                return True  # Another collector worker already waited for this reset.
            if self.remaining:
                # gh reports primary exhaustion on stderr without response headers.
                # The core-quota endpoint supplies the reset header without charging core quota.
                remaining = self._remaining(end)
                result = self.runner(["gh", "api", "--include", "--hostname", "github.com", "rate_limit"],
                                     capture_output=True, check=True, text=True,
                                     timeout=15 if remaining is None else min(15, remaining))
                reset = re.search(r"^x-ratelimit-reset:\s*(\d+)\s*$", result.stdout, re.MULTILINE | re.IGNORECASE)
                resource = re.search(r"^x-ratelimit-resource:\s*core\s*$", result.stdout, re.MULTILINE | re.IGNORECASE)
                if not reset or not resource:
                    raise QuotaExhausted("GitHub primary limit response has no core X-RateLimit-Reset")
                delay = max(1, int(reset[1]) - self.clock() + 1)
                if delay <= self.remaining:
                    remaining = self._remaining(end)
                    if remaining is not None and delay >= remaining:
                        raise QuotaExhausted("GitHub quota reset would exceed the collection deadline")
                    self.remaining -= delay
                    print(f"GitHub primary API quota exhausted; waiting {delay:.0f}s for reset", file=sys.stderr)
                    self.sleep(delay)
                    self.generation += 1
                    return True
            self.exhausted = True
            raise QuotaExhausted("GitHub primary rate limit wait budget exhausted")

    def __call__(self, command, **kwargs):
        timeout = kwargs.get("timeout")
        end = self.deadline
        # Ordinary collector calls pass their remaining budget as a timeout.
        # A deliberate rebuild may wait longer, but still has an overall deadline.
        if timeout is not None and not self.rebuild:
            command_end = time.monotonic() + timeout
            end = command_end if end is None else min(end, command_end)
        while True:
            with self._locked(end):
                if self.exhausted:
                    raise QuotaExhausted("GitHub primary rate limit wait budget exhausted")
                generation = self.generation
            remaining = self._remaining(end)
            invocation = kwargs if remaining is None else {
                **kwargs, "timeout": remaining if timeout is None else min(timeout, remaining),
            }
            result = self.runner(command, **invocation)
            error = result.stderr or ""
            if isinstance(error, bytes):
                error = error.decode(errors="replace")
            if not result.returncode or not self.wait_if_primary(error, generation, end):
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


def _load_prior_state(config, now, seed_repository, from_local_cache, *, expected_head=None):
    if from_local_cache:
        local, _, label = run._seed(SharedJsonStore(), config, now)
        if local is None:
            raise ValueError("no compatible local collection cache to warm the dry run")
        # The local cache can contain Azure DevOps observations. Use the same
        # projection as publishing so the dry run starts with GitHub data only.
        _, prior = seed.decode(seed.encode(config, local["now"], local["state"]), config, now)
        return prior, label

    repository, branch = seed.location(seed_repository, seed.BRANCH)
    if expected_head == "":
        print(f"Full CI seed bootstrap: {repository}@{branch} does not exist.", file=sys.stderr)
        return None, "missing_branch_bootstrap"
    # Fetch the raw file outside the REST quota. Retry a read failure, never a
    # validation failure: neither one authorizes replacing an existing snapshot.
    for attempt in range(2):
        try:
            _, prior = seed.get(config, now, repository=repository, branch=branch,
                                revision=expected_head, reuse_compatible=True)
            return prior, "published_github_seed"
        except seed.SeedReadError as exc:
            if attempt == 0:
                print(f"Retrying CI seed read once: {health._collector_redact(str(exc))[:256]}",
                      file=sys.stderr)
                continue
            if (expected_head is None and exc.status == 404
                    and _remote_head(f"https://github.com/{repository}.git") == ""):
                print(f"Full CI seed bootstrap: {repository}@{branch} does not exist.", file=sys.stderr)
                return None, "missing_branch_bootstrap"
            raise


def _remote_head(remote):
    # Git exit 2 means the lookup succeeded but the destination ref is absent.
    ref = f"refs/heads/{seed.BRANCH}"
    command = ["git", "--no-pager", "ls-remote", "--exit-code", "--refs",
               "--", remote, ref]
    for attempt in range(2):
        try:
            result = subprocess.run(command, capture_output=True, text=True, timeout=15,
                                    env={**os.environ, "GIT_TERMINAL_PROMPT": "0"})
        except (OSError, subprocess.TimeoutExpired) as exc:
            error = str(exc)
        else:
            if result.returncode == 0:
                match = re.fullmatch(r"([a-f0-9]{40})\t" + re.escape(ref), result.stdout.strip())
                if not match:
                    raise ValueError("unexpected CI seed branch lookup output")
                return match[1]
            if result.returncode == 2 and not result.stdout:
                return ""
            error = f"git exited {result.returncode}: {result.stderr.strip()}"
        error = health._collector_redact(error)[:256]
        if attempt == 0:
            print(f"Retrying CI seed branch lookup once: {error}", file=sys.stderr)
    raise ValueError(f"could not verify CI seed branch {seed.BRANCH}: {error}")


def collect(out, *, seed_repository, from_local_cache=False, rebuild=False, quota=None, expected_head=None):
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
    quota = quota or GitHubQuota(0)
    if rebuild:
        print("Full CI seed rebuild: explicitly requested by manual workflow dispatch.", file=sys.stderr)
        prior, label = None, "manual_rebuild"
    else:
        prior, label = _load_prior_state(
            sources.compile_config(raw_config), now, seed_repository, from_local_cache,
            expected_head=expected_head)

    # Resolve today's release branches independently of the cache. The collector
    # can reuse compatible lanes while backfilling any newly discovered ones.
    discovered, _ = sources.discover(raw_config, cutoff, work / "release-discovery", command_runner=quota,
                                     record_provider_attempts=health._provider_retry_recorder(work))
    config = sources.compile_config(raw_config, discovered)
    state_path = work / "rolling-source-state.json"
    if prior is not None:
        health.write_rolling_source_state(state_path, prior)
    health.collect_rolling_report(
        config_path, work, cutoff, None, "rolling-health.png", "rolling-health-public.json",
        source_state_path=state_path, source_mode="local", source_seed=label, resolved_config=config,
        command_runner=quota, force_full=rebuild, require_incremental=prior is not None,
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


def publish(data, remote, expected_head):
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
    # Checkout leaves no credentials behind. The Actions push uses GH_TOKEN
    # through gh for this command only; local bootstrap keeps Git's usual auth.
    credentials = ()
    if os.environ.get("GITHUB_ACTIONS") == "true":
        credentials = ("-c", "credential.helper=", "-c", "credential.helper=!gh auth git-credential")
    ref = f"refs/heads/{seed.BRANCH}"
    git(*credentials, "push", f"--force-with-lease={ref}:{expected_head}", "--", remote, f"{commit}:{ref}")
    return commit


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out-dir", help="new or empty output directory for collection")
    parser.add_argument("--publish", action="store_true", help="replace the data branch")
    parser.add_argument("--seed-file", help="validate and publish an existing .json.gz without collecting")
    parser.add_argument("--remote", help="Git remote whose head is captured before collection or local publication")
    parser.add_argument("--expected-head", help="head captured by the collection job; empty for an absent branch")
    parser.add_argument("--from-local-cache", action="store_true",
                        help="warm a local dry run from compatible cached GitHub lanes without changing the cache")
    parser.add_argument("--rebuild", action="store_true", help="rebuild all history on manual workflow dispatch")
    args = parser.parse_args(argv)
    if args.seed_file:
        if not args.publish or args.out_dir or args.from_local_cache:
            parser.error("--seed-file requires --publish and is exclusive with collection options")
    elif not args.out_dir:
        parser.error("--out-dir is required when collecting a seed")
    in_actions = os.environ.get("GITHUB_ACTIONS") == "true"
    if args.rebuild and (not in_actions or os.environ.get("GITHUB_EVENT_NAME") != "workflow_dispatch"
                         or not (args.publish or args.remote) or args.seed_file or args.from_local_cache):
        parser.error("--rebuild is only for collection and publication on manual workflow dispatch")
    if args.publish and not in_actions and (not args.seed_file or not args.remote):
        parser.error("local publication requires --seed-file and an explicit --remote")
    if (args.publish or args.remote) and (args.from_local_cache or os.environ.get("ASPIRE_CI_SEED_FILE")):
        parser.error("use --seed-file to publish an existing local seed")
    if args.expected_head is not None and (
            not (in_actions and args.seed_file)
            or not re.fullmatch(r"(?:[a-f0-9]{40})?", args.expected_head)):
        parser.error("--expected-head requires --seed-file in Actions and must be empty or a Git commit SHA")
    os.environ["GH_HOST"] = "github.com"
    repository = os.environ.get("GITHUB_REPOSITORY")
    if in_actions and (args.publish or args.remote):
        default_branch = os.environ.get("CI_HEALTH_DEFAULT_BRANCH")
        ref = os.environ.get("GITHUB_REF", "")
        # Scheduled workflows always run from the default branch, but their
        # event payload does not supply its name.
        scheduled = os.environ.get("GITHUB_EVENT_NAME") == "schedule"
        if (not repository or not ref.startswith("refs/heads/")
                or (not scheduled and (not default_branch or ref != f"refs/heads/{default_branch}"))):
            parser.error("CI seed publication is only allowed from the repository default branch")
    remote = args.remote or "origin"
    expected_head = args.expected_head
    if expected_head is None and (args.publish or args.remote):
        expected_head = _remote_head(remote)
    if args.seed_file:
        config = sources.compile_config(github_config(sources.load_config(health.rolling_prompt_path())))
        data = seed.file_bytes(args.seed_file)
        cutoff, state = seed.read_bytes(data, config, run._now())
        required_lanes = {lane["id"] for lane in config["lanes"]}
        if not required_lanes <= health._rolling_reusable_lane_ids(state, config):
            raise ValueError("bootstrap seed is missing compatible configured GitHub lanes")
        result = {"cutoff": run._iso(cutoff), "gzip_bytes": len(data)}
    else:
        quota = GitHubQuota(int(os.environ.get("CI_HEALTH_RATE_LIMIT_WAIT_SECONDS", "0")),
                            deadline=time.monotonic() + (330 if args.rebuild else 150) * 60,
                            rebuild=args.rebuild)
        path, result = collect(args.out_dir, seed_repository=repository, from_local_cache=args.from_local_cache,
                               rebuild=args.rebuild, quota=quota, expected_head=expected_head)
        data = seed.file_bytes(path) if args.publish else None
    if args.publish:
        result["head"] = publish(data, remote, expected_head)
    elif expected_head is not None:
        result["expected_head"] = expected_head
    print(json.dumps(result))


if __name__ == "__main__":
    main()
