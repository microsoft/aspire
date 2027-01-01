// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnalyzeCiFailure;

internal static partial class AzureBuildAnalysis
{
    private const int MaxLogs = 8;
    private const int MaxFindings = 200;

    internal static Command CreateCommand(Func<HttpClient> createHttpClient, Func<AzureDevOpsCredential?> getToken)
    {
        var command = new Command("analyze-azure", "Diagnose a failed Azure DevOps build locally without publishing anything.");
        var url = CommandLineOptions.CreateSingleUseStringOption("--build-url", "Canonical Azure DevOps Services build-result URL.");
        url.Required = true;
        command.Options.Add(url);
        command.SetAction((result, ct) => AnalysisCommands.ExecuteLocalAsync(null, result.InvocationConfiguration.Error, _ =>
            WriteReportAsync(AzureBuildLink.Parse(result.GetValue(url)!), result.InvocationConfiguration.Output,
                createHttpClient, getToken, ct)));
        return command;
    }

    internal static async Task<int> WriteReportAsync(
        AzureBuildLink link, TextWriter output, Func<HttpClient> createHttpClient, Func<AzureDevOpsCredential?> getToken,
        CancellationToken cancellationToken)
    {
        var credential = getToken();
        using var http = createHttpClient();
        var analysis = await AnalyzeAsync(http, link, credential, cancellationToken);
        // Use JSON's default escaping so upstream text is inert, including on stdout.
        output.WriteLine(JsonSerializer.Serialize(analysis, JsonSerializerOptions.Web));
        return analysis.UnexaminedDetailTimelines == 0 && analysis.MissingDiagnosticRecords == 0 && analysis.OmittedFindings == 0 ? 0 : 1;
    }

    internal static async Task<AzureFailureReport> AnalyzeAsync(HttpClient http, AzureBuildLink link, AzureDevOpsCredential? credential, CancellationToken cancellationToken)
    {
        var token = credential?.Token;
        if (credential is null || string.IsNullOrWhiteSpace(token) || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_' and not '~' and not '+' and not '/' and not '='))
        {
            throw new ValidationException($"Azure DevOps evidence unavailable: the access token is empty or not a bearer token. Set {AzureBuildEvidenceClient.TokenVariable} to an Azure DevOps Microsoft Entra access token, or leave it unset and sign in with 'az login'.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var client = new AzureBuildEvidenceClient(http, link, credential);
            using var build = await client.ReadMetadataAsync(null, deadline.Token);
            var (projectId, result) = ValidateBuild(build.RootElement, link);
            using var timeline = await client.ReadMetadataAsync("/timeline", deadline.Token);
            var records = ReadTimeline(timeline.RootElement, link, projectId);
            var unexamined = records.Values.Count(record => record.HasSubTimeline && record.Result is not ("succeeded" or "skipped"));
            var (findings, missingDiagnostics, omittedFindings) = await DiagnoseAsync(records, client, projectId, unexamined, deadline.Token);
            return new(link.ResultsUrl, result, unexamined, missingDiagnostics, omittedFindings, findings);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ValidationException("Azure DevOps analysis exceeded its 60-second evidence deadline.");
        }
    }

    private static (Guid ProjectId, string Result) ValidateBuild(JsonElement build, AzureBuildLink link)
    {
        var project = Property(build, "project");
        if (PositiveInt(Property(build, "id")) != link.Id ||
            GuidValue(project, "id") is not { } projectId ||
            !(Guid.TryParse(link.Project, out var requestedProjectId) ? requestedProjectId == projectId :
                link.Project.Equals(Text(project, "name"), StringComparison.OrdinalIgnoreCase)) ||
            !link.MatchesApiUrl(Text(build, "url"), projectId, ""))
        {
            throw new ValidationException("Azure DevOps build metadata does not match the requested organization, project, and build.");
        }

        var result = Text(build, "result");
        if (Text(build, "status") != "completed" || result is not ("failed" or "partiallySucceeded" or "canceled"))
        {
            throw new ValidationException("Azure DevOps analysis requires a completed build with a failure or cancellation.");
        }
        return (projectId, result);
    }

    private static Dictionary<Guid, TimelineRecord> ReadTimeline(JsonElement timeline, AzureBuildLink link, Guid projectId)
    {
        var url = Text(timeline, "url");
        if (GuidValue(timeline, "id") is not { } timelineId ||
            !(link.MatchesApiUrl(url, projectId, $"/timeline/{timelineId:D}") || link.MatchesApiUrl(url, projectId, "/timeline")) ||
            Property(timeline, "records") is not { ValueKind: JsonValueKind.Array } items ||
            items.GetArrayLength() is 0 or > 10_000)
        {
            throw new ValidationException("Azure DevOps returned a missing, mismatched, or oversized build timeline.");
        }

        var records = new Dictionary<Guid, TimelineRecord>();
        foreach (var item in items.EnumerateArray())
        {
            var parent = Property(item, "parentId");
            var parentId = GuidValue(item, "parentId");
            if (GuidValue(item, "id") is not { } id || Text(item, "name") is not { Length: > 0 } name ||
                Text(item, "type") is not { Length: > 0 } type ||
                (parent.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) && parentId is null) ||
                !records.TryAdd(id, new(id, parentId, name, type, Text(item, "state"), Text(item, "result"),
                    PositiveInt(Property(Property(item, "log"), "id")), ReadErrors(item), Property(item, "details").ValueKind == JsonValueKind.Object)))
            {
                throw new ValidationException("Azure DevOps returned an invalid or duplicate timeline record.");
            }
        }

        return records;
    }

    private static string[] ReadErrors(JsonElement record)
    {
        var issues = Property(record, "issues");
        return issues.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => [],
            JsonValueKind.Array => issues.EnumerateArray()
                .Where(issue => Text(issue, "type") == "error")
                .Select(issue => Text(issue, "message") ??
                    throw new ValidationException("Azure DevOps returned a timeline error without a message."))
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .ToArray(),
            _ => throw new ValidationException("Azure DevOps returned invalid timeline issues."),
        };
    }

    private static async Task<(List<AzureFailureFinding> Findings, int MissingDiagnostics, int OmittedFindings)> DiagnoseAsync(
        Dictionary<Guid, TimelineRecord> records, AzureBuildEvidenceClient client,
        Guid projectId, int unexaminedDetailTimelines, CancellationToken cancellationToken)
    {
        var failedDescendants = new HashSet<Guid>();
        var continuedDescendants = new HashSet<Guid>();
        var ancestors = new Dictionary<Guid, List<Guid>>();
        var jobs = new Dictionary<Guid, TimelineRecord>();
        var timedOutJobs = records.Values.Where(record => record.IsJobTimeout).Select(record => record.Id).ToHashSet();
        foreach (var record in records.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // An unexamined detail timeline alone cannot explain its parent's failure.
            var detailOnly = record.HasSubTimeline && record.LogId is null && record.Errors.Length == 0;
            var chain = ancestors[record.Id] = [];
            var parentId = record.ParentId;
            for (var depth = 0; parentId is { } id; depth++)
            {
                if (depth == 64 || !records.TryGetValue(id, out var parent))
                {
                    throw new ValidationException("Azure DevOps returned an incomplete or cyclic timeline hierarchy.");
                }
                chain.Add(id);
                if (!detailOnly && ExplainsFailure(record))
                {
                    failedDescendants.Add(id);
                }
                if (!detailOnly && record.Result == "succeededWithIssues")
                {
                    continuedDescendants.Add(id);
                }
                if (parent.Type.Equals("Job", StringComparison.OrdinalIgnoreCase))
                {
                    jobs.TryAdd(record.Id, parent);
                }
                parentId = parent.ParentId;
            }
        }

        // A parent is only a rollup once a descendant has produced usable evidence (errors or a log excerpt).
        // Until then its own scoped log is the remaining diagnosis, e.g. when every failed child's log returns 404.
        var failureEvidence = new HashSet<Guid>();
        var continuedEvidence = new HashSet<Guid>();
        var findings = new List<(int Order, AzureFailureFinding Finding)>();
        var logCount = 0;
        var missingDiagnostics = 0;
        var omittedFindings = 0;
        var hasDirectEvidence = false;
        var ordered = records.Values.Select((record, order) => (Record: record, Order: order)).ToList();
        // Diagnose possible rollups after other records, deepest first, so descendant evidence is known
        // before deciding whether a parent's log is needed. Findings keep timeline order.
        var possibleRollups = ordered.Where(item => IsPossibleRollup(item.Record)).ToList();
        foreach (var (record, order) in ordered.Where(item => !IsPossibleRollup(item.Record))
            .Concat(possibleRollups.OrderByDescending(item => ancestors[item.Record.Id].Count)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            jobs.TryGetValue(record.Id, out var job);
            var timeout = timedOutJobs.Contains(record.Id);
            var continued = record.Result == "succeededWithIssues";
            var interrupted = record.Result is "canceled" or "abandoned";
            var fallout = interrupted && job is not null && timedOutJobs.Contains(job.Id);
            var interruptedJobWithLog = interrupted && record.Type.Equals("Job", StringComparison.OrdinalIgnoreCase) && record.LogId is not null;
            if (record.Result != "failed" && !continued && !timeout && !fallout && !interruptedJobWithLog &&
                !(interrupted && record.Errors.Length > 0))
            {
                continue;
            }
            if (record.State != "completed")
            {
                throw new ValidationException("Azure DevOps timeline failure evidence is incomplete.");
            }

            var errors = record.Errors.Select(error => client.Sanitize(error, 1024)).Where(error => !string.IsNullOrWhiteSpace(error)).Take(10).ToArray();
            var summary = errors.Length == 0 && !timeout && !fallout &&
                (failureEvidence.Contains(record.Id) || continued && continuedEvidence.Contains(record.Id));
            var kind = timeout ? "job_timeout_reported" :
                fallout ? "interrupted_under_timed_out_job" :
                summary ? "parent_rollup" :
                continued ? "succeeded_with_issues" :
                interrupted ? "interruption_reported" : "failed";
            var needsLog = !fallout && !summary && errors.Length == 0;
            if (needsLog && record.LogId is null)
            {
                if (!record.HasSubTimeline)
                {
                    missingDiagnostics++;
                }
                // Other records may still have evidence; detail-only records are counted separately.
                continue;
            }
            string? logExcerpt = null;
            if (needsLog && record.LogId is { } logId)
            {
                if (logCount == MaxLogs)
                {
                    missingDiagnostics++;
                    continue;
                }
                logCount++;
                var log = await client.ReadLogAsync(projectId, logId, cancellationToken);
                if (log is null)
                {
                    missingDiagnostics++;
                    continue;
                }
                var safeLog = client.Sanitize(log, int.MaxValue, multiline: true).Trim();
                // Failure messages usually follow setup output. Redact the entire log before taking its tail.
                var start = Math.Max(0, safeLog.Length - 4096);
                logExcerpt = safeLog[(start > 0 && char.IsLowSurrogate(safeLog[start]) ? start + 1 : start)..];
                if (logExcerpt.Length == 0)
                {
                    missingDiagnostics++;
                    continue;
                }
            }

            if (errors.Length > 0 || logExcerpt is not null)
            {
                if (ExplainsFailure(record))
                {
                    failureEvidence.UnionWith(ancestors[record.Id]);
                }
                if (continued)
                {
                    continuedEvidence.UnionWith(ancestors[record.Id]);
                }
            }
            if (findings.Count == MaxFindings)
            {
                omittedFindings++;
                // Prefer a directly evidenced failure over a rollup or timeout fallout.
                var replace = !summary && !fallout
                    ? findings.FindLastIndex(finding => finding.Finding.Kind is "parent_rollup" or "interrupted_under_timed_out_job")
                    : -1;
                if (replace < 0)
                {
                    continue;
                }
                findings.RemoveAt(replace);
            }
            hasDirectEvidence |= !summary && !fallout;
            findings.Add((order, new(record.Id, record.ParentId, client.Sanitize(record.Name, 256), client.Sanitize(record.Type, 64),
                record.Result!, kind, errors, logExcerpt)));
        }

        return hasDirectEvidence || unexaminedDetailTimelines > 0 || missingDiagnostics > 0
            ? (findings.OrderBy(finding => finding.Order).Select(finding => finding.Finding).ToList(), missingDiagnostics, omittedFindings)
            : throw new ValidationException("Azure DevOps timeline has no supported failure evidence for this build.");

        bool ExplainsFailure(TimelineRecord record)
            => record.Result == "failed" || timedOutJobs.Contains(record.Id) ||
                (record.Result is "canceled" or "abandoned" && record.Errors.Length > 0);

        bool IsPossibleRollup(TimelineRecord record)
            => failedDescendants.Contains(record.Id) || continuedDescendants.Contains(record.Id);
    }

    private static JsonElement Property(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static Guid? GuidValue(JsonElement value, string name)
        => Guid.TryParseExact(Text(value, name), "D", out var id) && id != Guid.Empty ? id : null;

    private static int? PositiveInt(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var id) && id > 0 ? id : null;

    // Example: "The job running on agent ... ran longer than the maximum time of 60 minutes."
    // Only a Job-level timeline error is a timeout signal; arbitrary task log text isn't.
    [GeneratedRegex(@"\AThe job running on agent .+ ran longer than the maximum time of [0-9]+ minutes?\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JobTimeoutMessage();

    private sealed record TimelineRecord(Guid Id, Guid? ParentId, string Name, string Type, string? State, string? Result, int? LogId, string[] Errors, bool HasSubTimeline)
    {
        internal bool IsJobTimeout => Type.Equals("Job", StringComparison.OrdinalIgnoreCase) &&
            Result is "failed" or "canceled" or "abandoned" && Errors.Any(error => JobTimeoutMessage().IsMatch(error));
    }
}

internal sealed record AzureFailureReport(
    string BuildUrl, string Result, int UnexaminedDetailTimelines, int MissingDiagnosticRecords, int OmittedFindings,
    List<AzureFailureFinding> Findings);

internal sealed record AzureFailureFinding(Guid RecordId, Guid? ParentId, string Name, string Type, string Result, string Kind, string[] Errors, string? LogExcerpt);
