// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Invocation;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.TestTools;

namespace CiHealth;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var config = new Option<string>("--config") { Required = true };
        var remote = new Option<string>("--remote") { DefaultValueFactory = _ => "origin" };
        var diagnostic = new Option<string?>("--diagnostics-file");
        var output = new Option<string>("--out-dir") { Required = true };
        var rebuild = new Option<bool>("--rebuild");
        var file = new Option<string>("--seed-file") { Required = true };
        var head = new Option<string>("--expected-head") { Required = true };
        var collect = new Command("collect", "Collect a validated GitHub CI health snapshot without pushing.");
        var publish = new Command("publish", "Publish a validated snapshot only if the remote ref has not changed.");
        foreach (var command in new[] { collect, publish })
        {
            command.Options.Add(config);
            command.Options.Add(remote);
            command.Options.Add(diagnostic);
        }
        collect.Options.Add(output);
        collect.Options.Add(rebuild);
        publish.Options.Add(file);
        publish.Options.Add(head);
        collect.SetAction((parse, cancellationToken) => RunAsync("collect", parse.GetValue(diagnostic),
            progress => CollectAsync(parse.GetRequiredValue(config), parse.GetRequiredValue(remote), parse.GetRequiredValue(output),
                parse.GetValue(rebuild), progress, cancellationToken)));
        publish.SetAction((parse, cancellationToken) => RunAsync("publish", parse.GetValue(diagnostic),
            progress => PublishAsync(parse.GetRequiredValue(config), parse.GetRequiredValue(remote), parse.GetRequiredValue(file),
                parse.GetRequiredValue(head), progress, cancellationToken)));

        var root = new RootCommand("Refresh Aspire's GitHub Actions health history.") { collect, publish };
        var result = root.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        var code = await result.InvokeAsync(new InvocationConfiguration { EnableDefaultExceptionHandler = false }).ConfigureAwait(false);
        return result.Action is ParseErrorAction ? 2 : code;
    }

    private static async Task CollectAsync(string configPath, string remote, string output, bool rebuild,
        Progress progress, CancellationToken cancellationToken)
    {
        var actions = CheckActionsRef(rebuild);
        var duration = TimeSpan.FromMinutes(rebuild ? 330 : 150);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(duration);
        var token = deadline.Token;
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var config = SeedConfig.Read(configPath);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            throw new InvalidDataException("Output directory must be new or empty.");
        }
        progress.Stage = "lookup-seed-ref";
        var store = new SeedStore(remote, githubCredentials: actions);
        var expected = await store.LookupAsync(token).ConfigureAwait(false);
        progress.Stage = "read-prior-snapshot";
        JsonObject? prior;
        if (rebuild)
        {
            Console.Error.WriteLine("Full CI seed rebuild explicitly requested via manual dispatch.");
            prior = null;
        }
        else
        {
            using var raw = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            raw.DefaultRequestHeaders.UserAgent.ParseAdd("Aspire-CiHealth");
            var seedRepository = expected.Length == 0 ? SeedConfig.Repository :
                await store.ResolveSeedRepositoryAsync(Environment.CurrentDirectory, token).ConfigureAwait(false);
            prior = await PriorSeed.ReadAsync(expected, ct => PriorSeed.DownloadAsync(raw, seedRepository, expected, ct),
                SeedConfig.Repository, now, token).ConfigureAwait(false);
        }

        var waitBudget = GetWaitBudget(rebuild);
        using var quota = new GitHubQuotaHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false },
            TimeProvider.System, waitBudget, duration - progress.Elapsed);
        progress.Quota = quota;
        using var http = new HttpClient(quota, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using var client = new GitHubApiClient(http, GitHubApiClient.GetDefaultTokenAsync, new Uri("https://api.github.com/"));
        var source = new GitHubSource(client, quota);
        progress.Stage = "discover-github-lanes";
        var lanes = await source.DiscoverLanesAsync(config, now, prior, token).ConfigureAwait(false);
        var plan = new RefreshPlan(config, lanes, prior, now);
        var delivery = new List<JsonObject>();
        var evidence = new JsonObject();
        foreach (var lane in plan.Lanes)
        {
            progress.Stage = "collect-delivery-runs";
            Console.Error.WriteLine($"Collecting {lane.Lane.Id}: {lane.Days.Count} days ({(lane.Reuse ? "incremental" : "new population")}).");
            var observed = await source.CollectLaneAsync(lane, now, token).ConfigureAwait(false);
            var runs = plan.MergeLane(lane, observed);
            delivery.AddRange(runs);
            if (lane.Lane.Diagnostics)
            {
                progress.Stage = "collect-failure-evidence";
                await CollectEvidenceAsync(plan, lane, runs, evidence, source, now, token).ConfigureAwait(false);
            }
        }

        progress.Stage = "collect-pr-runs";
        var pullRequests = plan.MergeLane(plan.PullRequests,
            await source.CollectLaneAsync(plan.PullRequests, now, token).ConfigureAwait(false));
        progress.Stage = "validate-and-write-snapshot";
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(output);
        var path = Path.Combine(output, SeedStore.FileName);
        using (var stream = File.Open(path, FileMode.CreateNew))
        {
            SeedCodec.Write(stream, SeedConfig.Repository, now, plan.Build(delivery, pullRequests, evidence));
        }
        token.ThrowIfCancellationRequested();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            expected_head = expected, cutoff = SeedConfig.FormatTime(now), mode = rebuild ? "manual-rebuild" : prior is null ? "bootstrap" : "incremental",
            http_requests = quota.Requests, api_requests = quota.ApiRequests, gzip_bytes = new FileInfo(path).Length,
            seconds = Math.Round(progress.Elapsed.TotalSeconds, 1),
            delivery_runs = delivery.Count, pr_runs = pullRequests.Count, evidence_attempts = evidence.Count,
        }));
    }

    private static async Task CollectEvidenceAsync(RefreshPlan plan, LaneRefresh lane, IReadOnlyList<JsonObject> runs, JsonObject output,
        GitHubSource source, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var run in runs.Where(run => run["counted"]!.GetValue<bool>() && run["initial_conclusion"]?.GetValue<string>() == "failure"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = RefreshPlan.EvidenceKey(run);
            var existing = plan.PriorEvidence[key]?.AsObject();
            var untouched = lane.Reuse && !lane.Days.Contains(RefreshPlan.RunDay(run));
            var record = untouched && existing is not null ? (JsonObject)existing.DeepClone() :
                await GitHubEvidence.CollectAsync(run, existing, SeedConfig.FormatTime(now), source.ListArtifactsAsync,
                    source.DownloadArtifactAsync, cancellationToken).ConfigureAwait(false);
            if (record is not null)
            {
                output.Add(key, record);
            }
        }
    }

    private static async Task PublishAsync(string configPath, string remote, string file, string expectedHead,
        Progress progress, CancellationToken cancellationToken)
    {
        var actions = CheckActionsRef(rebuild: false);
        if (!actions && remote == "origin")
        {
            throw new SeedUsageException("Local publication requires an explicit destination other than origin.");
        }
        if (expectedHead.Length != 0 && !SeedStore.IsHead(expectedHead))
        {
            throw new SeedUsageException("Expected head must be empty or a full commit SHA.");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var now = DateTimeOffset.UtcNow;
        var config = SeedConfig.Read(configPath);
        progress.Stage = "validate-publication-snapshot";
        var destination = new SeedStore(remote, githubCredentials: actions);
        var commit = await destination.PublishAsync(file, expectedHead, SeedConfig.Repository, now, deadline.Token,
            snapshot => RequireConfiguredLanes(config, snapshot)).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new { head = commit }));
    }

    private static void RequireConfiguredLanes(SeedConfig config, JsonObject snapshot)
    {
        var lanes = snapshot["state"]!["identity"]!["lanes"]!.AsArray();
        var required = config.Sources.SelectMany(source => source.Branches.Where(branch => branch != SeedConfig.ReleaseSelector).Select(source.ForBranch));
        if (!JsonNode.DeepEquals(snapshot["identity"], config.Identity()) ||
            required.Any(lane => !lanes.Any(node => JsonNode.DeepEquals(node, lane.ToIdentity()))))
        {
            throw new InvalidDataException("Seed is missing compatible configured GitHub populations.");
        }
    }

    private static TimeSpan GetWaitBudget(bool rebuild)
    {
        var maximum = rebuild ? 18000 : 120;
        var value = Environment.GetEnvironmentVariable("CI_HEALTH_RATE_LIMIT_WAIT_SECONDS");
        if (value is null)
        {
            return TimeSpan.Zero;
        }
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds > maximum)
        {
            throw new SeedUsageException($"CI_HEALTH_RATE_LIMIT_WAIT_SECONDS must be between 0 and {maximum}.");
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private static bool CheckActionsRef(bool rebuild)
    {
        var inActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
        ValidateActionsRef(inActions, rebuild, Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME"),
            Environment.GetEnvironmentVariable("GITHUB_REF"), Environment.GetEnvironmentVariable("CI_HEALTH_DEFAULT_BRANCH"),
            Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"));
        return inActions;
    }

    internal static void ValidateActionsRef(bool inActions, bool rebuild, string? @event, string? reference, string? defaultBranch, string? repository)
    {
        if (rebuild && (!inActions || @event != "workflow_dispatch"))
        {
            throw new SeedUsageException("A full rebuild requires explicit manual workflow dispatch.");
        }
        // Schedule events have no default-branch field. GitHub runs them on
        // the default branch; manual dispatch must match the full ref.
        if (inActions && (string.IsNullOrWhiteSpace(repository) ||
            reference?.StartsWith("refs/heads/", StringComparison.Ordinal) != true ||
            (@event != "schedule" && (@event != "workflow_dispatch" || string.IsNullOrEmpty(defaultBranch) || reference != $"refs/heads/{defaultBranch}"))))
        {
            throw new SeedUsageException("CI seed collection and publication in Actions require the repository default branch.");
        }
    }

    private static async Task<int> RunAsync(string operation, string? diagnosticsPath, Func<Progress, Task> run)
    {
        var progress = new Progress();
        try
        {
            await run(progress).ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or
            JsonException or InvalidOperationException or FormatException or System.ComponentModel.Win32Exception or
            HttpRequestException or GitHubApiException or OperationCanceledException or TimeoutException)
        {
            // Only include messages produced by the tool or shared GitHub
            // client with bounded diagnostics. OS errors may include local paths
            // and provider exception chains may contain request URLs or tokens.
            var message = error is SeedUsageException or InvalidDataException or GitHubApiException or SeedGitException or TimeoutException
                ? error.Message : error.GetType().Name;
            if (message.Length > 512)
            {
                message = message[..512];
            }

            var receipt = JsonSerializer.Serialize(new
            {
                operation, stage = progress.Stage, exit_code = 1, message,
                http_requests = progress.Quota?.Requests ?? 0, api_requests = progress.Quota?.ApiRequests ?? 0,
                seconds = Math.Round(progress.Elapsed.TotalSeconds, 1),
            });
            Console.Error.WriteLine(receipt);
            if (diagnosticsPath is not null)
            {
                try
                {
                    await File.WriteAllTextAsync(diagnosticsPath, receipt).ConfigureAwait(false);
                }
                catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Could not save the CI health failure receipt: {writeError.GetType().Name}.");
                }
            }
            return 1;
        }
    }

    private sealed class Progress
    {
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        public string Stage { get; set; } = "configuration";
        public GitHubQuotaHandler? Quota { get; set; }
        public TimeSpan Elapsed => _timer.Elapsed;
    }
}

internal sealed class SeedUsageException(string message) : ArgumentException(message);
