# CLI E2E Docker images

The CLI E2E tests run in Docker containers through Hex1b. GitHub Actions splits those tests across many isolated jobs. CI builds the images once per workflow run and publishes them to GHCR so Docker can download layers in parallel and reuse shared layers on the same runner. Fork PRs and builds that cannot publish use short-lived workflow artifacts instead.

## Image contract

The reusable `.github/workflows/build-cli-e2e-image.yml` workflow publishes `ghcr.io/microsoft/<image>:run-<run-id>-<run-attempt>`, using the image names below. Consumers retag pulled images to the same local tags used by the artifact fallback.

| Variant | Dockerfile | Artifact | Image tag | Image env var | Require env var |
| --- | --- | --- | --- | --- | --- |
| DotNet | `tests/Shared/Docker/Dockerfile.e2e` | `cli-e2e-dotnet-image` | `aspire-cli-e2e-dotnet:prebuilt` | `ASPIRE_E2E_DOTNET_IMAGE` | `ASPIRE_E2E_REQUIRE_DOTNET_IMAGE` |
| Polyglot | `tests/Shared/Docker/Dockerfile.e2e-polyglot-base` | `cli-e2e-polyglot-image` | `aspire-cli-e2e-polyglot:prebuilt` | `ASPIRE_E2E_POLYGLOT_IMAGE` | `ASPIRE_E2E_REQUIRE_POLYGLOT_IMAGE` |
| Polyglot Java | `tests/Shared/Docker/Dockerfile.e2e-polyglot-java` | `cli-e2e-polyglot-java-image` | `aspire-cli-e2e-polyglot-java:prebuilt` | `ASPIRE_E2E_POLYGLOT_JAVA_IMAGE` | `ASPIRE_E2E_REQUIRE_POLYGLOT_JAVA_IMAGE` |
| Polyglot Go | `tests/Shared/Docker/Dockerfile.e2e-polyglot-go` | `cli-e2e-polyglot-go-image` | `aspire-cli-e2e-polyglot-go:prebuilt` | `ASPIRE_E2E_POLYGLOT_GO_IMAGE` | `ASPIRE_E2E_REQUIRE_POLYGLOT_GO_IMAGE` |

`Dockerfile.e2e-podman` is not part of this contract because it uses a separate privileged Podman-in-Docker runtime path.

## Fail-fast semantics

`CliE2ETestHelpers` uses the image environment variable for the selected Dockerfile variant when it is set. If the matching `ASPIRE_E2E_REQUIRE_*_IMAGE` variable is `true` or `1`, the helper throws when the image variable is missing. If the require variable is not set, the helper falls back to building the variant Dockerfile locally.

This preserves the local development path while making opted-in CI jobs fail early when a required prebuilt image cannot be pulled or loaded.

## Workflow behavior

The image build workflow has an `includePolyglotImages` input. It defaults to `true` and builds all four shared images. Daily CLI smoke tests set it to `false` because they only need the DotNet image.

Consumer workflows pass the producer's `registryTag` output to `eng/scripts/load-cli-e2e-images.sh`. A consumer-only rerun uses the original producer output, not the current attempt number. When that output is empty, consumers download image artifacts into `${{ github.workspace }}/cli-e2e-image` and load them from there. A pull failure after a successful publish fails the job: there is no duplicate artifact to fall back to.

Regular split CLI E2E jobs always require DotNet and Polyglot images. Java and Go image selection is conditional on the split job name: Java jobs match `Java` and Go jobs match `-Go`, so Go CLI E2E test classes must be named `Go*` (for example `Cli.EndToEnd-GoStarterTemplateTests`). Specialized quarantine and outerloop runs are named after the test project, so a Go or Java class that is quarantined or marked outerloop does not receive its prebuilt image. The flaky-test reproduction workflow requests all variants for CLI E2E runs. Polyglot SDK validation uses different Dockerfiles and builds its images in its own jobs; it does not depend on these packages.

The `distributeImages` input defaults to `true` for test workflows. The cache warmer sets it to `false` so it only exports BuildKit cache layers.

### Permissions and retention

The publish job uses the repository `GITHUB_TOKEN` with `packages: write`; consumer jobs use `packages: read`. Fork and Dependabot PRs skip publishing and GHCR login. Their consumer jobs still declare `packages: read` and receive the job's `GITHUB_TOKEN`, which is read-only for those PRs, and CLI E2E test processes that need GitHub access get it as `GH_TOKEN`; the image loader does not use it for the registry. If the Microsoft organization restricts package creation, a package administrator must allow `microsoft/aspire` Actions access to the four private packages. An unsuccessful publish emits no registry tag and the build uploads the same one-day artifacts as the fork path.

The [daily cleanup workflow](../../.github/workflows/prune-cli-e2e-images.yml) removes versions older than 35 days from those four packages only if all their tags match `run-<run-id>-<run-attempt>`. This leaves time for GitHub's 30-day rerun window. Every trusted `tests.yml` run publishes all four packages, so none is expected to be missing: if a package cannot be listed or a version cannot be deleted, the workflow still processes the other packages and then fails so the scheduled-workflow monitor reports it. GitHub returns 404 both for a missing package and for a private package the token cannot access. The cleanup token needs package admin access, which GitHub grants to the repository that publishes a package from a workflow. Each published manifest has an attempt-specific config label, so deleting an expired version cannot also remove a more recent run's tag; the actual image layers are unchanged.

### Bounded apt mirror fallback

Both test builds and the cache warmer run `eng/scripts/build-cli-e2e-images.sh`.
Each image (.NET, polyglot base, Java and Go) first uses the Azure Ubuntu apt
mirror, with a five-minute limit. A failed or timed-out primary attempt retries
once with the Dockerfile's default Ubuntu apt sources. The fallback's failure
exit code and both attempts' output are preserved; there is no third attempt.

The job has a 60-minute cap: 45 minutes for builds and artifacts plus 15 minutes
for the GHCR push, whose step is limited to 10 minutes. Four primary attempts can
consume at most 20 minutes plus two minutes of cancellation grace, leaving 23
minutes for fallback builds, setup, saving and uploading images. This prevents a
slow but successful apt transfer, or a stalled push, from consuming the entire
job before the fallback runs.
Observed throttled transfers took 38-41 minutes for 82-108 MB.

The Node.js build supervisor signals the Docker client's process group with `TERM` so
BuildKit can cancel the build session before fallback starts. If the client
cannot stop within another 30 seconds, the supervisor kills the process group and the
script fails without fallback: a forced kill cannot establish that the remote
build acknowledged cancellation. Interrupts, termination and supervisor execution
errors also fail without retrying.

The mirror configuration script preserves the base image's original Ubuntu
sources before replacing them. An empty mirror restores those files, including
in derived Java/Go images, without changing third-party repositories. A
supervisor tracks external cancellation independently of its deadline, including
signals during cleanup and clients that exit with an ordinary failure code.

## Cross-PR BuildKit cache

The image build workflow exports BuildKit layers to the GitHub Actions cache with stable scopes:

| Variant | Cache scope |
| --- | --- |
| DotNet | `cli-e2e-dotnet` |
| Polyglot | `cli-e2e-polyglot-base` |

GitHub Actions does not let one pull request restore cache entries written by a sibling pull request. Pull request runs can restore cache entries from the current PR ref and from the base/default branch. The `.github/workflows/warm-cli-e2e-image-cache.yml` workflow runs on `main` by schedule, manual dispatch, and relevant `main` pushes so new PRs can restore layers seeded from `main`.

The Java and Go images are built from the local polyglot base image and do not use a separate shared BuildKit cache scope.

## Adding another variant

When adding a new shared CLI E2E Dockerfile variant:

1. Add a stable artifact name, image tag, image environment variable, and require environment variable.
2. Update `.github/workflows/build-cli-e2e-image.yml` to build, publish, and upload the fallback tarball.
3. Update `eng/scripts/load-cli-e2e-images.sh` to pull the image or load the tarball and export the environment variables.
4. Update workflow consumers to request the image where needed and add its package to the cleanup workflow.
5. Update `CliE2ETestHelpers.GetDockerfilePath`, `CliE2ETestHelpers.GetPrebuiltImageName`, and the helper tests.

## Local usage

To run a CLI E2E test against a prebuilt image locally, load the tarball and set the matching image variable:

```bash
docker load -i /path/to/aspire-cli-e2e-dotnet.tar.gz
ASPIRE_E2E_DOTNET_IMAGE=aspire-cli-e2e-dotnet:prebuilt \
  dotnet test tests/Aspire.Cli.EndToEnd.Tests/Aspire.Cli.EndToEnd.Tests.csproj \
  -- --filter-class "*.SmokeTests"
```

Set the matching `ASPIRE_E2E_REQUIRE_*_IMAGE=true` variable when you want local execution to fail instead of falling back to a Dockerfile build.
