#!/usr/bin/env python3

import json
import os
import re
import shutil
import sys
import xml.etree.ElementTree as ElementTree
from collections.abc import Iterator
from pathlib import Path

OS_NAMES = ("ubuntu-latest", "windows-latest", "macos-latest")
REPORT_ROOTS = {"TestRun", "testsuite", "testsuites"}
ROOT_START = re.compile(r"<(?:[^\s<>/:]+:)?(?P<name>[^\s<>/:=]+)")
DOWNLOAD_OUTCOMES = {"success", "failure", "skipped", "cancelled", "unknown"}
INFRASTRUCTURE_ARTIFACTS = {
    "logs-enumerate-tests-linux",
    "logs-enumerate-tests-windows",
    "logs-enumerate-tests-macos",
    "logs-runsheet",
}


def expected_sources_from_matrix(matrix_path: Path) -> list[dict[str, str]]:
    # enumerate-tests writes {"include":[{"shortname":"Hosting","runs-on":"ubuntu-latest"}]}.
    matrix = json.loads(matrix_path.read_text(encoding="utf-8-sig"))
    if not isinstance(matrix, dict) or not isinstance(matrix.get("include"), list):
        raise ValueError("Invalid test matrix.")

    sources = []
    for entry in matrix["include"]:
        if not isinstance(entry, dict):
            raise ValueError("Invalid test matrix entry.")
        name = entry.get("shortname")
        runner = entry.get("runs-on")
        if not isinstance(name, str) or not name or not isinstance(runner, str) or not any(
            runner == os_name or runner.endswith(f"-{os_name}") for os_name in OS_NAMES
        ):
            raise ValueError("Test matrix entry has an unsupported artifact name.")
        sources.append({"name": f"logs-{name}-{runner}", "job_name": f"{name} ({runner})"})

    if len({source["name"] for source in sources}) != len(sources) or \
            len({source["job_name"] for source in sources}) != len(sources):
        raise ValueError("Test matrix contains duplicate artifact names.")
    return sorted(sources, key=lambda source: source["name"])


def inventory(path: Path) -> dict[str, int]:
    # gh --paginate --slurp returns pages shaped like:
    # [{"total_count":1,"artifacts":[{"id":42,"name":"logs-Hosting-ubuntu-latest"}]}].
    pages = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(pages, list):
        raise ValueError("Invalid artifact inventory.")
    artifacts = [artifact for page in pages for artifact in page["artifacts"]]
    if not pages or len(artifacts) != pages[0]["total_count"] or len(artifacts) > 1000:
        raise ValueError("Incomplete or oversized artifact inventory.")

    latest = {}
    for artifact in artifacts:
        name = artifact["name"]
        artifact_id = artifact["id"]
        if (isinstance(name, str) and name.startswith("logs-") and name.lower() not in INFRASTRUCTURE_ARTIFACTS
                and isinstance(artifact_id, int) and artifact_id > latest.get(name, 0)):
            latest[name] = artifact_id
    return latest


def _verified_sources(result_directories: dict[str, Path], run_id: int, attempt: int) -> dict[str, Path]:
    sources = {}
    for os_name, root in result_directories.items():
        if root.is_symlink() or not root.is_dir():
            continue
        # A single download is extracted directly into the OS directory;
        # multiple downloads each have their own artifact-named directory.
        # https://github.com/actions/download-artifact/blob/9000827ccba6bdab643e8b6fd33ac0654aef8333/src/download-artifact.ts#L189-L194
        nested = [directory for directory in root.glob(f"logs-*-{os_name}") if directory.is_dir()]
        if nested and (root / "test-artifact-metadata.json").exists():
            continue  # A mixed layout cannot reliably attribute every report.
        for directory in nested or [root]:
            metadata_path = directory / "test-artifact-metadata.json"
            if directory.is_symlink() or metadata_path.is_symlink() or not metadata_path.is_file():
                continue
            try:
                with metadata_path.open("rb") as stream:
                    raw = stream.read(1024 * 1024 + 1)
                if len(raw) > 1024 * 1024:
                    continue
                metadata = json.loads(raw)
            except (ValueError, OSError, RecursionError):
                continue
            if not isinstance(metadata, dict):
                continue
            name = metadata.get("artifactName")
            # The writer emits {"runId":"123","runAttempt":2,"artifactName":"logs-Hosting-ubuntu-latest",...}.
            if (metadata.get("runId") != str(run_id) or type(metadata.get("runAttempt")) is not int
                    or metadata["runAttempt"] != attempt or not isinstance(name, str)
                    or not name.startswith("logs-") or not name.endswith(f"-{os_name}")
                    or (directory != root and directory.name != name)):
                continue
            sources[name] = directory
    return sources


def _is_report(path: Path, *, validate_contents: bool = False) -> bool:
    try:
        with path.open("rb") as stream:
            events = ElementTree.iterparse(stream, events=("start", "end"))
            _, root = next(events)
            if root.tag.rsplit("}", 1)[-1] not in REPORT_ROOTS:
                return False
            if validate_contents:
                # Coverage requires reaching EOF, but completed subtrees needn't stay in memory.
                ancestors = [root]
                for event, element in events:
                    if event == "start":
                        ancestors.append(element)
                    else:
                        ancestors.pop()
                        if ancestors:
                            ancestors[-1].remove(element)
    except (ElementTree.ParseError, LookupError, OSError, StopIteration, ValueError):
        return False
    return True


def _has_damaged_report_root(path: Path) -> bool:
    # A report cut off in its opening tag (e.g. "<testsuite") produces no
    # parser start event. Look only at the leading markup, not arbitrary XML
    # text or the filename. Rootless files have no evidence of being reports.
    limit = 4096
    with path.open("rb") as stream:
        raw = stream.read(limit + 1)
    encoding = "utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
    prefix = raw[:limit].decode(encoding, errors="replace").lstrip(" \t\r\n")
    while prefix.startswith(("<?", "<!--")):
        terminator = "?>" if prefix.startswith("<?") else "-->"
        end = prefix.find(terminator)
        if end == -1:
            return False
        prefix = prefix[end + len(terminator):].lstrip(" \t\r\n")
    root = ROOT_START.match(prefix)
    if root is None or root["name"] not in REPORT_ROOTS:
        return False
    # A scan boundary is not EOF: the root name could continue past it.
    return (prefix[root.end()] in " \t\r\n/>" if root.end() < len(prefix) else len(raw) <= limit)


def _report_files(directory: Path) -> Iterator[Path]:
    for path in directory.rglob("*"):
        if path.is_symlink() or not path.is_file():
            continue
        suffix = path.suffix.casefold()
        # A .trx is a report even when damaged. Keep it so the collector can flag it.
        if suffix == ".trx" or (suffix == ".xml" and (_is_report(path) or _has_damaged_report_root(path))):
            yield path


def _has_complete_reports(directory: Path) -> bool:
    reports = _report_files(directory)
    first = next(reports, None)
    return (first is not None and _is_report(first, validate_contents=True) and
            all(_is_report(path, validate_contents=True) for path in reports))


def stage_reports(source_directory: Path, destination: Path) -> None:
    source_directory = source_directory.resolve(strict=True)
    marker = source_directory / "ci-health-aggregate.json"
    if marker.is_symlink() or not marker.is_file():
        raise FileNotFoundError(f"Missing CI health aggregate marker: {marker}")
    identity = json.loads(marker.read_text(encoding="utf-8"))
    directories = {os_name: source_directory / os_name for os_name in OS_NAMES}
    destination.mkdir(parents=True, exist_ok=True)
    # Use the identity even when inventory failed: the fallback marker still
    # lets proven reports through without claiming their sources are covered.
    for directory in _verified_sources(directories, identity["run_id"], identity["attempt"]).values():
        for path in _report_files(directory):
            target = destination / path.relative_to(source_directory)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(path, target)
    shutil.copyfile(marker, destination / marker.name)


def build_marker(before: dict[str, int], after: dict[str, int], download_outcomes: dict[str, str],
                 result_directories: dict[str, Path], expected_sources: list[str] | None,
                 run_id: int, attempt: int) -> dict:
    if set(download_outcomes) != set(OS_NAMES) or not set(download_outcomes.values()) <= DOWNLOAD_OUTCOMES:
        raise ValueError("Invalid artifact download outcomes.")

    stable = before == after
    verified = _verified_sources(result_directories, run_id, attempt)
    sources = [
        {
            "id": artifact_id,
            "name": name,
            "covered": stable and download_outcomes[os_name] == "success" and
                name in verified and _has_complete_reports(verified[name]),
        }
        for name, artifact_id in sorted(before.items())
        for os_name in OS_NAMES if name.endswith(f"-{os_name}")
    ]

    return {
        "version": 1,
        "run_id": run_id,
        "attempt": attempt,
        "downloads": download_outcomes,
        "expected_sources_known": expected_sources is not None,
        "expected_sources": expected_sources or [],
        "sources": sources,
    }


def _write_expected_sources(matrix_path: Path, output_path: Path) -> None:
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(
        json.dumps(expected_sources_from_matrix(matrix_path), separators=(",", ":")) + "\n",
        encoding="utf-8",
    )


def _load_expected_manifest(path: Path, outcome: str) -> list[dict[str, str]] | None:
    if outcome != "success" or not path.is_file():
        return None
    manifest = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(manifest, list) or any(
        not isinstance(source, dict) or
        not isinstance(source.get("name"), str) or not source["name"].startswith("logs-") or
        not isinstance(source.get("job_name"), str) or not source["job_name"]
        for source in manifest
    ):
        raise ValueError("Invalid expected test artifact manifest.")
    if len({source["name"] for source in manifest}) != len(manifest) or \
            len({source["job_name"] for source in manifest}) != len(manifest):
        raise ValueError("Expected test artifact manifest contains duplicates.")
    return manifest


def _load_attempt_jobs(path: Path, outcome: str) -> list[dict] | None:
    if outcome != "success" or not path.is_file():
        return None
    pages = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(pages, list):
        raise ValueError("Invalid current-attempt job inventory.")
    jobs = [job for page in pages for job in page["jobs"]]
    if not pages or len(jobs) != pages[0]["total_count"] or len(jobs) > 2000:
        raise ValueError("Incomplete or oversized current-attempt job inventory.")
    return jobs


def expected_sources_for_attempt(manifest: list[dict[str, str]] | None, jobs: list[dict] | None,
                                 attempt: int) -> list[str] | None:
    if manifest is None or jobs is None:
        return None

    selected_sources = set()
    matched_jobs = set()
    for job in jobs:
        job_name = job.get("name")
        if not isinstance(job_name, str):
            raise ValueError("Current-attempt job has no name.")
        steps = job.get("steps") or []
        if not isinstance(steps, list):
            raise ValueError("Current-attempt job has invalid steps.")

        matches = [
            source for source in manifest
            if job_name == source["job_name"] or job_name.endswith(f" / {source['job_name']}")
        ]
        if len(matches) > 1:
            raise ValueError("Current-attempt job matches multiple test artifacts.")
        if matches:
            source = matches[0]
            if source["name"] in selected_sources:
                raise ValueError("Current-attempt jobs contain duplicate test artifacts.")
            selected_sources.add(source["name"])
            matched_jobs.add(source["job_name"])
        elif any(
            isinstance(step, dict) and step.get("name") == "Upload logs, and test results"
            for step in steps
        ):
            raise ValueError("Current-attempt test job is absent from the expected manifest.")

    if attempt == 1 and len(matched_jobs) != len(manifest):
        return None
    return sorted(selected_sources)


def _record_marker() -> None:
    runner_temp = Path(os.environ["RUNNER_TEMP"])
    workspace = Path(os.environ["GITHUB_WORKSPACE"])
    before = inventory(runner_temp / "test-artifacts-before.json")
    after = inventory(runner_temp / "test-artifacts-after.json")
    expected_manifest = _load_expected_manifest(
        Path(os.environ["EXPECTED_ARTIFACTS_PATH"]),
        os.environ["EXPECTED_ARTIFACTS_OUTCOME"],
    )
    attempt_jobs = _load_attempt_jobs(
        Path(os.environ["CURRENT_ATTEMPT_JOBS_PATH"]),
        os.environ["CURRENT_ATTEMPT_JOBS_OUTCOME"],
    )
    expected_sources = expected_sources_for_attempt(
        expected_manifest, attempt_jobs, int(os.environ["GITHUB_RUN_ATTEMPT"])
    )
    download_outcomes = {
        "ubuntu-latest": os.environ["LINUX_OUTCOME"],
        "windows-latest": os.environ["WINDOWS_OUTCOME"],
        "macos-latest": os.environ["MACOS_OUTCOME"],
    }
    result_directories = {
        "ubuntu-latest": workspace / "testresults" / "ubuntu-latest",
        "windows-latest": workspace / "testresults" / "windows-latest",
        "macos-latest": workspace / "testresults" / "macos-latest",
    }
    marker = build_marker(
        before,
        after,
        download_outcomes,
        result_directories,
        expected_sources,
        int(os.environ["GITHUB_RUN_ID"]),
        int(os.environ["GITHUB_RUN_ATTEMPT"]),
    )
    destination = workspace / "testresults" / "ci-health-aggregate.json"
    temporary = destination.with_suffix(".tmp")
    temporary.write_text(json.dumps(marker, separators=(",", ":")) + "\n", encoding="utf-8")
    temporary.replace(destination)


def main() -> None:
    if len(sys.argv) == 4 and sys.argv[1] == "--write-expected":
        _write_expected_sources(Path(sys.argv[2]), Path(sys.argv[3]))
        return
    if len(sys.argv) == 4 and sys.argv[1] == "--stage-reports":
        stage_reports(Path(sys.argv[2]), Path(sys.argv[3]))
        return
    if len(sys.argv) != 1:
        raise ValueError("Unsupported command line.")
    _record_marker()


if __name__ == "__main__":
    main()
