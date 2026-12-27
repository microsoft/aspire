// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text.Json.Nodes;
using static Infrastructure.Tests.TestServices.GitHubHttpMessageHandler;
using static Infrastructure.Tests.TestServices.GitHubScenarioFixture;

namespace Infrastructure.Tests.TestServices;

internal static class CollectionGitHubFixture
{
    private const string RepositoryPrefix = "/repos/microsoft/aspire/";

    internal static GitHubScenarioFixture Create(
        string workspace,
        string responses,
        string scenario,
        string outputPath,
        JsonObject run,
        JsonArray jobs,
        JsonArray artifacts,
        JsonArray? historicalJobs)
        => new((request, fixture) =>
        {
            if (File.Exists(Path.Combine(workspace, "require-final-outputs")) &&
                File.ReadLines(outputPath).Any(line => line.StartsWith("has_work=", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Workflow outputs were written before collection finished.");
            }

            var failOutcome = File.Exists(Path.Combine(workspace, "fail-outcome-write"));
            if (failOutcome || (scenario.StartsWith("write-evidence-failure", StringComparison.Ordinal) &&
                request.RequestUri!.AbsolutePath == RepositoryPrefix + "actions/runs/123/artifacts"))
            {
                const string key = "evidence_dir=";
                var evidence = File.ReadLines(outputPath).First(line => line.StartsWith(key, StringComparison.Ordinal))[key.Length..];
                Directory.CreateDirectory(Path.Combine(evidence, failOutcome ? "collection-outcome.json" : "evidence.json"));
            }

            return Endpoint(request) switch
            {
                "actions/runs/123/attempts/2/jobs" => scenario == "job-list-api-failure"
                    ? Failure(HttpStatusCode.BadGateway)
                    : fixture.Pages(request, jobs),
                "actions/runs/123/jobs" when scenario == "combined-rerun-history-unavailable" => Failure(HttpStatusCode.BadGateway),
                "actions/runs/123/jobs" when historicalJobs is not null => fixture.Pages(request, historicalJobs),
                "actions/runs/123" or "actions/runs/123/attempts/2" => Json(run.ToJsonString()),
                "actions/runs/123/attempts/1" => PreviousAttempt(scenario == "commit-already-passed"),
                "actions/workflows/7/runs" => Json("""{"total_count":1,"workflow_runs":[{"id":100,"created_at":"2026-09-04T11:00:00Z","head_sha":"successful-sha"}]}"""),
                "compare/successful-sha...failed-sha" => Json("""{"status":"ahead","total_commits":1,"commits":[{"sha":"candidate-sha","commit":{"message":"Candidate"},"html_url":"https://github.com/microsoft/aspire/commit/candidate-sha"}]}"""),
                "commits/candidate-sha/pulls" => Json("""[{"number":41,"title":"Merged","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-09-04T11:30:00Z","base":{"ref":"main","repo":{"full_name":"microsoft/aspire"}}}]"""),
                "commits/failed-sha/pulls" when scenario.StartsWith("fork", StringComparison.Ordinal) => Json("[]"),
                "commits/failed-sha/pulls" when scenario == "ambiguous" => Json("""[{"number":42,"base":{"repo":{"full_name":"microsoft/aspire"}}},{"number":43,"base":{"repo":{"full_name":"microsoft/aspire"}}}]"""),
                "commits/failed-sha/pulls" => fixture.Pages(request, """[[],[{"number":42,"base":{"repo":{"full_name":"microsoft/aspire"}}}]]"""),
                "pulls" when request.RequestUri!.Query.Contains("head=fork-owner%3Afeature", StringComparison.OrdinalIgnoreCase)
                    => scenario == "fork" ? Json("""[{"number":42,"head":{"sha":"failed-sha"}}]""") : Json("""[{"number":42,"head":{"sha":"other-sha"}}]"""),
                "actions/jobs/77/logs" => JobLog(scenario),
                "actions/jobs/79/logs" => Json("Other test failure\n"),
                "actions/jobs/80/logs" when scenario == "runner-confirmed-loss-ambiguous-job"
                    => InterruptedLog("", "No logs available for the duplicate job."),
                "actions/jobs/80/logs" when scenario == "combined-partial" => Json("Artifact download failed\n"),
                "actions/jobs/80/logs" when scenario == "combined-upload-failure" => Json("Artifact upload failed\n"),
                "check-runs/88/annotations" when scenario == "runner-missing-diagnostics" => Failure(),
                "check-runs/88/annotations" when scenario.StartsWith("runner-confirmed-loss", StringComparison.Ordinal)
                    => fixture.Pages(request, """[[{"message":"The hosted runner lost communication with the server."}],[]]"""),
                "check-runs/88/annotations" when scenario == "runner-fail-fast" => fixture.Pages(request, """[[{"message":"Cancelled after another matrix job failed"}],[]]"""),
                "check-runs/88/annotations" when scenario.StartsWith("runner-", StringComparison.Ordinal) => fixture.Pages(request, """[[{"message":"Runner lost communication"}],[]]"""),
                "check-runs/88/annotations" => fixture.Pages(request, "[[],[]]"),
                "pulls/42/files" => fixture.Pages(request, """[[{"filename":"first.cs","status":"modified"}],[{"filename":"second.cs","status":"added"}]]"""),
                "pulls/42" when scenario == "missing-pr-metadata" => Json("not JSON"),
                "pulls/42" when scenario == "wrong-pr-metadata" => Json("""{"number":43,"title":"Wrong PR"}"""),
                "pulls/42" => Json("""{"number":42,"title":"PR","state":"open","locked":false,"user":{"login":"user"},"head":{"ref":"feature"},"base":{"ref":"main"}}"""),
                "actions/runs/123/artifacts" => fixture.Pages(request, artifacts),
                "actions/artifacts/10/zip" when scenario is "runner-download-failure" or "combined-fallback-download-failure" => Failure(),
                "actions/artifacts/10/zip" => Archive(Path.Combine(responses, "results.zip")),
                "actions/artifacts/11/zip" => Archive(Path.Combine(responses, "other.zip")),
                "actions/artifacts/12/zip" => Archive(Path.Combine(responses, "combined.zip")),
                var endpoint when scenario == "combined-twenty-uncovered-jobs" && ExtraJobId(endpoint, "actions/jobs/", "/logs") is not null
                    => Json("Extra test failure\n"),
                var endpoint when scenario == "combined-twenty-uncovered-jobs" && ExtraJobId(endpoint, "actions/artifacts/", "/zip") is { } id
                    => Archive(Path.Combine(responses, $"extra-{id}.zip")),
                _ => throw new InvalidOperationException($"Unexpected collection request: {request.Method} {request.RequestUri}"),
            };
        });

    internal static GitHubScenarioFixture CreateAlternate(string responses, string scenario, string run, JsonArray jobs, JsonArray artifacts)
        => new((request, fixture) => Endpoint(request) switch
        {
            "actions/runs/123/attempts/2/jobs" => fixture.Pages(request, jobs),
            "actions/runs/123/attempts/2" => Json(run),
            "actions/runs/123/attempts/1" => PreviousAttempt(passed: false),
            var endpoint when endpoint.StartsWith("actions/jobs/", StringComparison.Ordinal) && endpoint.EndsWith("/logs", StringComparison.Ordinal)
                => Json("Error: alternate failure"),
            "commits/failed-sha/pulls" => Json("[]"),
            "actions/workflows/93/runs" => Json("""{"total_count":1,"workflow_runs":[{"id":100,"created_at":"2026-09-04T11:00:00Z","head_sha":"previous"}]}"""),
            "compare/previous...failed-sha" => Json("""{"status":"ahead","total_commits":0,"commits":[]}"""),
            "actions/runs/123/artifacts" => fixture.Pages(request, artifacts),
            "actions/artifacts/10/zip" when scenario == "download-failure" => Failure(),
            "actions/artifacts/10/zip" => Archive(Path.Combine(responses, "alternate.zip")),
            "actions/artifacts/11/zip" when scenario is "optional-download-failure" or "multi-trx-middle-download-failure" => Failure(),
            "actions/artifacts/11/zip" => Archive(Path.Combine(responses, "secondary.zip")),
            "actions/artifacts/12/zip" => Archive(Path.Combine(responses, "final.zip")),
            _ => throw new InvalidOperationException($"Unexpected alternate collection request: {request.Method} {request.RequestUri}"),
        });

    /// <summary>Reads the ID from an endpoint such as <c>actions/jobs/101/logs</c> when it is one of the extra jobs (101-120).</summary>
    private static int? ExtraJobId(string endpoint, string prefix, string suffix)
        => endpoint.StartsWith(prefix, StringComparison.Ordinal) && endpoint.EndsWith(suffix, StringComparison.Ordinal) &&
            int.TryParse(endpoint[prefix.Length..^suffix.Length], System.Globalization.CultureInfo.InvariantCulture, out var id) && id is >= 101 and <= 120
            ? id : null;

    private static string Endpoint(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method != HttpMethod.Get || !path.StartsWith(RepositoryPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected collection request: {request.Method} {request.RequestUri}");
        }
        return path[RepositoryPrefix.Length..];
    }

    private static HttpResponseMessage PreviousAttempt(bool passed)
        => Json($$"""{"id":123,"run_attempt":1,"status":"completed","conclusion":"{{(passed ? "success" : "failure")}}","head_sha":"failed-sha"}""");

    private static HttpResponseMessage JobLog(string scenario)
    {
        var text = scenario == "failed-noisy-logs"
            ? string.Concat(Enumerable.Range(1, 300).Select(i => $"Build FAILED: earlier failure {i}\n"))
            : "Error: token=collector-secret\n";
        return scenario is "failed-logs" or "failed-noisy-logs" or "runner-missing-diagnostics"
            ? InterruptedLog(text, "fetch failed: token=collector-secret")
            : Json(text);
    }
}
