// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailureBranchHistoryTests
{
    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunUsesExplicitOrderingForShuffledResults()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            cat <<'JSON'
            {
              "total_count": 3,
              "workflow_runs": [
                {"id": 30, "created_at": "2026-08-30T11:00:00Z", "head_sha": "after"},
                {"id": 20, "created_at": "2026-08-30T09:00:00Z", "head_sha": "latest"},
                {"id": 20, "created_at": "2026-08-30T09:00:00Z", "head_sha": "latest"},
                {"id": 10, "created_at": "2026-08-30T08:00:00Z", "head_sha": "older"}
              ]
            }
            JSON
            """;

        var result = await RunHistoryScriptAsync(
            fakeGh,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "last-success.json")));
        Assert.Equal(20, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("latest", output.RootElement.GetProperty("head_sha").GetString());
        Assert.Contains("per_page=100", await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "gh-calls.log")), StringComparison.Ordinal);
        Assert.All(
            await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log")),
            call =>
            {
                Assert.Contains("branch=main", call, StringComparison.Ordinal);
                Assert.Contains("event=push", call, StringComparison.Ordinal);
                Assert.Contains("status=success", call, StringComparison.Ordinal);
            });
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunOrdersRunsCreatedInTheSameSecond()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            cat <<'JSON'
            {
              "total_count": 3,
              "workflow_runs": [
                {"id": 26, "created_at": "2026-08-30T10:00:00Z", "head_sha": "later"},
                {"id": 24, "created_at": "2026-08-30T10:00:00Z", "head_sha": "earlier"},
                {"id": 20, "created_at": "2026-08-30T09:00:00Z", "head_sha": "older"}
              ]
            }
            JSON
            """;
        var outputPath = Path.Combine(_workspace.Path, "last-success.json");

        var result = await RunHistoryScriptAsync(
            fakeGh,
            "2026-08-30T10:00:00Z",
            outputPath,
            failedRunId: 25);

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(24, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("earlier", output.RootElement.GetProperty("head_sha").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunKeepsPushFilterAcrossPages()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            if [[ "$*" == *"page=2"* ]]; then
              echo '{"total_count":101,"workflow_runs":[{"id":101,"created_at":"2026-08-30T09:30:00Z","head_sha":"page-two"}]}'
            else
              jq -n '{
                total_count: 101,
                workflow_runs: [range(100; 0; -1) | {
                  id: .,
                  created_at: "2026-08-30T09:00:00Z",
                  head_sha: "page-one"
                }]
              }'
            fi
            """;

        var outputPath = Path.Combine(_workspace.Path, "last-success.json");
        var result = await RunHistoryScriptAsync(fakeGh, "2026-08-30T10:00:00Z", outputPath);

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(101, output.RootElement.GetProperty("id").GetInt64());
        Assert.All(
            await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log")),
            call =>
            {
                Assert.Contains("branch=main", call, StringComparison.Ordinal);
                Assert.Contains("event=push", call, StringComparison.Ordinal);
                Assert.Contains("status=success", call, StringComparison.Ordinal);
            });
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunContinuesPastStaleTotalCount()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            if [[ "$*" == *"page=3"* ]]; then
              echo '{"total_count":150,"workflow_runs":[{"id":301,"created_at":"2026-08-30T09:45:00Z","head_sha":"page-three"}]}'
            elif [[ "$*" == *"page=2"* ]]; then
              jq -n '{total_count: 150, workflow_runs: [range(201; 101; -1) | {
                id: ., created_at: "2026-08-30T09:30:00Z", head_sha: "page-two"
              }]}'
            else
              jq -n '{total_count: 150, workflow_runs: [range(101; 1; -1) | {
                id: ., created_at: "2026-08-30T09:00:00Z", head_sha: "page-one"
              }]}'
            fi
            """;
        var outputPath = Path.Combine(_workspace.Path, "last-success.json");

        var result = await RunHistoryScriptAsync(fakeGh, "2026-08-30T10:00:00Z", outputPath);

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(outputPath));
        Assert.Equal(301, output.RootElement.GetProperty("id").GetInt64());
        Assert.Contains(
            await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log")),
            call => call.Contains("page=3", StringComparison.Ordinal));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunRejectsPartialPagination()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            if [[ "$*" == *"page=2"* ]]; then
              echo '{"total_count":150,"workflow_runs":[{"id":101,"created_at":"2026-08-30T09:30:00Z","head_sha":"partial"}]}'
            else
              jq -n '{total_count: 150, workflow_runs: [range(100; 0; -1) | {
                id: ., created_at: "2026-08-30T09:00:00Z", head_sha: "page-one"
              }]}'
            fi
            """;

        var result = await RunHistoryScriptAsync(
            fakeGh,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("GitHub returned only 101 of 150 unique workflow runs.", result.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"workflow_runs":[{"id":20,"created_at":"2026-08-30T09:00:00Z","head_sha":"latest"}]}""")]
    [InlineData("""{"total_count":"1","workflow_runs":[{"id":20,"created_at":"2026-08-30T09:00:00Z","head_sha":"latest"}]}""")]
    [InlineData("""{"total_count":1,"workflow_runs":[{"id":20,"created_at":"2026-08-30T09:00:00Z"}]}""")]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunRejectsMalformedMetadata(string response)
    {
        var fakeGh = $"#!/usr/bin/env bash\nprintf '%s\\n' '{response}'";

        var result = await RunHistoryScriptAsync(
            fakeGh,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("GitHub returned invalid workflow-run metadata.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunSubdividesCappedWindows()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            call_count_file="${GH_CALL_COUNT_FILE}"
            call_count=$(cat "$call_count_file" 2>/dev/null || echo 0)
            call_count=$((call_count + 1))
            echo "$call_count" > "$call_count_file"
            if [ "$call_count" -eq 1 ]; then
              echo '{"total_count":1000,"workflow_runs":[]}'
            else
              echo '{"total_count":1,"workflow_runs":[{"id":77,"created_at":"2026-08-30T09:30:00Z","head_sha":"subdivided"}]}'
            fi
            """;

        var result = await RunHistoryScriptAsync(
            fakeGh,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "last-success.json")));
        Assert.Equal(77, output.RootElement.GetProperty("id").GetInt64());
        Assert.True(int.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "gh-call-count"))) >= 2);
        Assert.True(
            (await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log")))
                .Select(line => line[(line.IndexOf("created=", StringComparison.Ordinal))..])
                .Distinct(StringComparer.Ordinal)
                .Count() >= 2);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunFallsBackToOlderWindow()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            call_count_file="${GH_CALL_COUNT_FILE}"
            call_count=$(cat "$call_count_file" 2>/dev/null || echo 0)
            call_count=$((call_count + 1))
            echo "$call_count" > "$call_count_file"
            if [ "$call_count" -eq 1 ]; then
              echo '{"total_count":0,"workflow_runs":[]}'
            else
              echo '{"total_count":1,"workflow_runs":[{"id":55,"created_at":"2026-08-28T09:00:00Z","head_sha":"older-window"}]}'
            fi
            """;

        var result = await RunHistoryScriptAsync(
            fakeGh,
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.Equal(0, result.ExitCode);
        using var output = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "last-success.json")));
        Assert.Equal(55, output.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(2, int.Parse(await File.ReadAllTextAsync(Path.Combine(_workspace.Path, "gh-call-count"))));
        Assert.Equal(
            2,
            (await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log")))
                .Select(line => line[(line.IndexOf("created=", StringComparison.Ordinal))..])
                .Distinct(StringComparer.Ordinal)
                .Count());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task LastSuccessfulMainRunSurfacesApiFailure()
    {
        var result = await RunHistoryScriptAsync(
            "#!/usr/bin/env bash\nexit 1",
            "2026-08-30T10:00:00Z",
            Path.Combine(_workspace.Path, "last-success.json"));

        Assert.NotEqual(0, result.ExitCode);
    }

    [Theory]
    [InlineData("""[{"commits":[]}]""")]
    [InlineData("""[{"total_commits":"0","commits":[]}]""")]
    [InlineData("""[{"total_commits":1,"commits":[{"sha":"broken"}]}]""")]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionRejectsMalformedComparisonMetadata(string response)
    {
        var fakeGh = $"#!/usr/bin/env bash\nprintf '%s\\n' '{response}'";
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]" + Environment.NewLine, await File.ReadAllTextAsync(candidatesPath));
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("unavailable", status.RootElement.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("""[{"status":"identical","total_commits":0,"commits":[]}]""")]
    [InlineData("""[{"status":"behind","total_commits":0,"commits":[]}]""")]
    [InlineData("""[{"status":"diverged","total_commits":1,"commits":[{"sha":"diverged","commit":{"message":"Diverged commit"},"html_url":"https://github.com/microsoft/aspire/commit/diverged"}]}]""")]
    [InlineData("""[{"status":"unknown","total_commits":0,"commits":[]}]""")]
    [InlineData("""[{"status":"ahead","total_commits":0,"commits":[]}]""")]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionRequiresAheadComparison(string response)
    {
        var fakeGh = $"#!/usr/bin/env bash\nprintf '%s\\n' '{response}'";
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]" + Environment.NewLine, await File.ReadAllTextAsync(candidatesPath));
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("unavailable", status.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionRequiresEveryUniqueCommit()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            case "$*" in
              *"compare/trusted-success...trusted-failure"*)
                cat <<'JSON'
            [
              {
                "status": "ahead",
                "total_commits": 2,
                "commits": [
                  {"sha":"duplicate","commit":{"message":"Duplicate commit"},"html_url":"https://github.com/microsoft/aspire/commit/duplicate"}
                ]
              },
              {
                "commits": [
                  {"sha":"duplicate","commit":{"message":"Duplicate commit"},"html_url":"https://github.com/microsoft/aspire/commit/duplicate"}
                ]
              }
            ]
            JSON
                ;;
              *"commits/duplicate/pulls"*)
                echo '[[{"number":41,"title":"Associated PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}]]'
                ;;
              *)
                exit 99
                ;;
            esac
            """;
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        using var candidates = JsonDocument.Parse(await File.ReadAllTextAsync(candidatesPath));
        Assert.Single(candidates.RootElement.EnumerateArray());
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("incomplete", status.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionPreservesResultsWhenAssociationIsIncomplete()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            case "$*" in
              *"compare/trusted-success...trusted-failure"*)
                cat <<'JSON'
            [
              {
                "status": "ahead",
                "total_commits": 2,
                "commits": [
                  {"sha":"unavailable","commit":{"message":"Unavailable commit"},"html_url":"https://github.com/microsoft/aspire/commit/unavailable"}
                ]
              },
              {
                "commits": [
                  {"sha":"associated","commit":{"message":"Associated commit"},"html_url":"https://github.com/microsoft/aspire/commit/associated"}
                ]
              }
            ]
            JSON
                ;;
              *"commits/associated/pulls"*)
                echo '[[{"number":41,"title":"Associated PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}]]'
                ;;
              *"commits/unavailable/pulls"*)
                exit 1
                ;;
              *)
                exit 99
                ;;
            esac
            """;
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        using var candidates = JsonDocument.Parse(await File.ReadAllTextAsync(candidatesPath));
        var candidate = Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal("associated", candidate.GetProperty("sha").GetString());
        Assert.Equal(41, candidate.GetProperty("pull_request").GetProperty("number").GetInt32());
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("incomplete", status.RootElement.GetProperty("state").GetString());
        var ghCalls = await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log"));
        Assert.Contains(
            ghCalls,
            call => call.Contains("compare/trusted-success...trusted-failure", StringComparison.Ordinal)
                && call.Contains("--paginate", StringComparison.Ordinal)
                && call.Contains("--slurp", StringComparison.Ordinal));
        Assert.Contains(ghCalls, call => call.Contains("commits/unavailable/pulls", StringComparison.Ordinal));
        Assert.Contains(ghCalls, call => call.Contains("commits/associated/pulls", StringComparison.Ordinal));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionFindsAssociationOnLaterPage()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            echo "$*" >> "${GH_CALL_LOG}"
            case "$*" in
              *"compare/trusted-success...trusted-failure"*)
                cat <<'JSON'
            [
              {
                "status": "ahead",
                "total_commits": 1,
                "commits": [
                  {"sha":"associated","commit":{"message":"Associated commit"},"html_url":"https://github.com/microsoft/aspire/commit/associated"}
                ]
              }
            ]
            JSON
                ;;
              *"commits/associated/pulls"*)
                if [[ "$*" == *"--paginate"* && "$*" == *"--slurp"* && "$*" == *"per_page=100"* ]]; then
                  cat <<'JSON'
            [
              [{"number":17,"merged_at":null,"base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}],
              [{"number":41,"title":"Associated PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}]
            ]
            JSON
                else
                  echo 'null'
                fi
                ;;
              *)
                exit 99
                ;;
            esac
            """;
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        using var candidates = JsonDocument.Parse(await File.ReadAllTextAsync(candidatesPath));
        var candidate = Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal(41, candidate.GetProperty("pull_request").GetProperty("number").GetInt32());
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("available", status.RootElement.GetProperty("state").GetString());
        Assert.Contains(
            await File.ReadAllLinesAsync(Path.Combine(_workspace.Path, "gh-calls.log")),
            call => call.Contains("commits/associated/pulls?per_page=100", StringComparison.Ordinal)
                && call.Contains("--paginate", StringComparison.Ordinal)
                && call.Contains("--slurp", StringComparison.Ordinal));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionReportsIncompleteWhenAssociationIsAmbiguous()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            case "$*" in
              *"compare/trusted-success...trusted-failure"*)
                echo '[{"status":"ahead","total_commits":1,"commits":[{"sha":"ambiguous","commit":{"message":"Ambiguous commit"},"html_url":"https://github.com/microsoft/aspire/commit/ambiguous"}]}]'
                ;;
              *"commits/ambiguous/pulls"*)
                cat <<'JSON'
            [[
              {"number":41,"title":"First PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}},
              {"number":42,"title":"Second PR","html_url":"https://github.com/microsoft/aspire/pull/42","merged_at":"2026-08-30T00:01:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}
            ]]
            JSON
                ;;
              *)
                exit 99
                ;;
            esac
            """;
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        using var candidates = JsonDocument.Parse(await File.ReadAllTextAsync(candidatesPath));
        Assert.Empty(candidates.RootElement.EnumerateArray());
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("incomplete", status.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionReportsIncompleteWhenAssociationIsMissing()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            case "$*" in
              *"compare/trusted-success...trusted-failure"*)
                cat <<'JSON'
            [
              {
                "status": "ahead",
                "total_commits": 1,
                "commits": [
                  {"sha":"direct","commit":{"message":"Direct commit"},"html_url":"https://github.com/microsoft/aspire/commit/direct"}
                ]
              }
            ]
            JSON
                ;;
              *"commits/direct/pulls"*)
                if [[ "$*" == *"--paginate"* && "$*" == *"--slurp"* ]]; then
                  echo '[[]]'
                else
                  echo 'null'
                fi
                ;;
              *)
                exit 99
                ;;
            esac
            """;
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        using var candidates = JsonDocument.Parse(await File.ReadAllTextAsync(candidatesPath));
        Assert.Empty(candidates.RootElement.EnumerateArray());
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("incomplete", status.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task CandidateMergeCollectionReportsIncompleteWhenCompareRangeIsTruncated()
    {
        var fakeGh = """
            #!/usr/bin/env bash
            case "$*" in
              *"compare/trusted-success...trusted-failure"*)
                cat <<'JSON'
            [
              {
                "status": "ahead",
                "total_commits": 5,
                "commits": [
                  {"sha":"associated","commit":{"message":"Associated commit"},"html_url":"https://github.com/microsoft/aspire/commit/associated"}
                ]
              }
            ]
            JSON
                ;;
              *"commits/associated/pulls"*)
                echo '[[{"number":41,"title":"Associated PR","html_url":"https://github.com/microsoft/aspire/pull/41","merged_at":"2026-08-30T00:00:00Z","base":{"repo":{"full_name":"microsoft/aspire"},"ref":"main"}}]]'
                ;;
              *)
                exit 99
                ;;
            esac
            """;
        var candidatesPath = Path.Combine(_workspace.Path, "candidate-merges.json");
        var statusPath = Path.Combine(_workspace.Path, "candidate-merge-history-status.json");

        var result = await RunCandidateScriptAsync(fakeGh, candidatesPath, statusPath);

        Assert.Equal(0, result.ExitCode);
        using var candidates = JsonDocument.Parse(await File.ReadAllTextAsync(candidatesPath));
        var candidate = Assert.Single(candidates.RootElement.EnumerateArray());
        Assert.Equal("associated", candidate.GetProperty("sha").GetString());
        using var status = JsonDocument.Parse(await File.ReadAllTextAsync(statusPath));
        Assert.Equal("incomplete", status.RootElement.GetProperty("state").GetString());
    }
}
