// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using System.Net;
using Aspire.TestTools;
using static AnalyzeCiFailure.CiFailureJson;
using static AnalyzeCiFailure.ValidationRules;

namespace AnalyzeCiFailure;

/// <summary>
/// Publishes validated causes as GitHub issues, records occurrences and issue links on the cause-history
/// branch, and updates applicable PR comments. Fresh history and issue destinations are checked before writes;
/// an artifact claiming to be "validated" is never a publication authority.
/// </summary>
internal sealed partial class AnalysisPublisher
{
    private readonly string _requestDirectory;
    private readonly string _historyDirectory;
    private readonly string _repository;
    private readonly string _observedAt;
    private readonly string _workingDirectory;
    private AnalyzerCommandExecutor _command;
    private readonly AnalysisDiagnostics _diagnostics;
    private readonly GitHubApiClient _githubApi;
    private readonly GitHubApiClient _checksGitHubApi;
    private AnalysisGitHubClient _github;
    private AnalysisGitHubClient _checksGitHub;

    /// <param name="workingDirectory">Repository checkout used for GitHub and Git subprocesses.</param>
    /// <param name="requestDirectory">Directory used for temporary issue bodies and PR comment requests.</param>
    /// <param name="historyDirectory">Local checkout of the cause-history branch.</param>
    /// <param name="repository">GitHub repository in owner/name form.</param>
    /// <param name="observedAt">Timestamp recorded for new run occurrences.</param>
    /// <param name="diagnostics">Caller-owned decisions and confirmed publication receipts.</param>
    /// <param name="github">Client for every GitHub effect except the check run.</param>
    /// <param name="checksGitHub">Client that creates the check run. It can be <paramref name="github"/>.</param>
    internal AnalysisPublisher(
        string workingDirectory,
        string requestDirectory,
        string historyDirectory,
        string repository,
        string observedAt,
        AnalysisDiagnostics diagnostics,
        GitHubApiClient github,
        GitHubApiClient checksGitHub)
    {
        if (!GitHubRepositoryNameRegex().IsMatch(repository))
        {
            throw new ValidationException("Invalid publication repository");
        }
        if (!DateTimeOffset.TryParse(
            observedAt,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out _))
        {
            throw new ValidationException("Invalid observation timestamp");
        }

        _requestDirectory = requestDirectory;
        _historyDirectory = historyDirectory;
        _repository = repository;
        _observedAt = observedAt;
        _workingDirectory = workingDirectory;
        _command = new AnalyzerCommandExecutor(workingDirectory);
        _diagnostics = diagnostics;
        _githubApi = github;
        _checksGitHubApi = checksGitHub;
        _github = new AnalysisGitHubClient(github, CancellationToken.None);
        _checksGitHub = new AnalysisGitHubClient(checksGitHub, CancellationToken.None);
    }

    public async Task PublishAsync(ValidatedAnalysis analysis, CancellationToken cancellationToken, string? adoptIssue)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _command = new AnalyzerCommandExecutor(_workingDirectory, cancellationToken: cancellationToken);
        _github = new AnalysisGitHubClient(_githubApi, cancellationToken);
        _checksGitHub = new AnalysisGitHubClient(_checksGitHubApi, cancellationToken);
        if (adoptIssue is not null)
        {
            _ = TransientJson.ParseId(adoptIssue);
            if (analysis.Run.Scope == RunScope.PullRequest)
            {
                throw new ValidationException("--adopt-issue is not supported for pull-request analyses, which do not publish cause issues.");
            }
            if (analysis.Causes.Length != 1)
            {
                throw new ValidationException("--adopt-issue requires exactly one validated recurring cause.");
            }
        }
        Directory.CreateDirectory(_requestDirectory);

        // Pull-request analyses run concurrently, so they only retry and comment. They never write cause
        // history or cause issues, which are shared state owned by the serialized main-branch analysis.
        if (analysis.Run.Scope == RunScope.PullRequest)
        {
            await PublishPullRequestAsync(analysis, cancellationToken);
            return;
        }

        if (adoptIssue is not null)
        {
            // Adoption repairs issue tracking for existing evidence, not the run's retry decision.
            await PublishMainAsync(analysis, cancellationToken, adoptIssue);
            return;
        }

        await PublishMainWithRetryAsync(analysis, cancellationToken);
    }

    /// <summary>
    /// Retries a main run whose failures are all transient infrastructure failures, according to the retry policy, and
    /// records the causes in history and cause issues only when the run is not retried.
    /// </summary>
    /// <remarks>
    /// History and cause issues track failures that automatic retries don't fix, so a retried run defers them to the
    /// analysis of its next attempt. A run that isn't retried records them now when the verdict isn't retryable, the
    /// retry budget is spent, or main moved and the newer commit's CI supersedes it. An attempt superseded by a newer
    /// attempt of the same run, such as a manual rerun, records nothing and creates no check run, because the newer
    /// attempt's analysis owns the outcome.
    /// </remarks>
    private async Task PublishMainWithRetryAsync(ValidatedAnalysis analysis, CancellationToken cancellationToken)
    {
        var run = analysis.Bundle.Run;
        var verdict = analysis.Report.Verdict!.Value;
        MainRetryOutcome retry;
        try
        {
            retry = await new MainBranchEffects(_github, _diagnostics).RetryAsync(run, verdict, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The staleness checks or the rerun request failed, so the rerun may not have started. Record the causes
            // before failing the job visibly. If the rerun did start, the next attempt's analysis records the same run
            // again, and history keeps one occurrence per run, so its cause issues get no duplicate rows.
            var recordedIssueUrls = await PublishMainAsync(analysis, cancellationToken, adoptIssue: null);
            await RecordMainDecisionAsync(
                analysis,
                "retry not completed; see the analysis run",
                "recorded in history and cause issues",
                recordedIssueUrls,
                superseded: false,
                cancellationToken);
            throw;
        }

        var issueUrls = retry.RecordCauses ? await PublishMainAsync(analysis, cancellationToken, adoptIssue: null) : null;
        var causes = issueUrls is not null ? "recorded in history and cause issues"
            : retry.Retried ? "not recorded until the run is no longer retried"
            : retry.Superseded ? "not recorded because the run attempt is superseded"
            : "not recorded because the run is not a current main CI failure";
        await RecordMainDecisionAsync(analysis, retry.Description, causes, issueUrls, retry.Superseded, cancellationToken);
    }

    /// <param name="issueUrls">The cause issues created or updated, or <see langword="null"/> when causes weren't recorded.</param>
    /// <param name="superseded">Whether a newer attempt's analysis owns the outcome, so no check run is created.</param>
    private async Task RecordMainDecisionAsync(
        ValidatedAnalysis analysis,
        string decision,
        string causes,
        IReadOnlyList<string>? issueUrls,
        bool superseded,
        CancellationToken cancellationToken)
    {
        var markdown = FormatDecision(
            analysis,
            decision,
            [
                $"- Causes: {causes}",
                .. (issueUrls ?? []).Select(url => $"- Cause issue: {url}"),
            ]);
        await GitHubActionsIntegration.AppendStepSummaryAsync("### Main CI failure decision\n\n" + markdown, cancellationToken);
        if (!superseded)
        {
            await AnalysisCheckRun.CreateAsync(_checksGitHub, _diagnostics, analysis, decision, markdown, cancellationToken);
        }
    }

    /// <summary>Records the causes in history and cause issues, and returns the URLs of the issues created or updated.</summary>
    private async Task<IReadOnlyList<string>> PublishMainAsync(
        ValidatedAnalysis analysis, CancellationToken cancellationToken, string? adoptIssue)
    {
        _diagnostics.Record("publication", "recurring-history", new { verdict = analysis.Report.Verdict, causes = analysis.Causes.Length });

        // Preflight every cause and destination against fresh history before persistent writes.
        var history = new CauseHistoryStore(_command, _repository, _historyDirectory, _diagnostics);
        await history.OpenForPublicationAsync();

        var runId = JsonNode.Parse(analysis.Evidence.Context.RunId!.Value.GetRawText())!;
        var prepared = PrepareCauses(analysis, runId, history);
        if (UsesAggregatePublication(prepared.Count))
        {
            var storedRunPath = history.RunPath(GetValueText(runId));
            var aggregate = await PrepareOverflowAsync(
                analysis,
                prepared,
                File.Exists(storedRunPath) ? Read(storedRunPath) as JsonObject : null);
            await PersistOccurrencesAsync(analysis, analysis.CapturedPublication, runId, prepared, history);
            var overflowIssueUrl = await PublishOverflowAsync(aggregate);
            var runPath = history.RunPath(GetValueText(runId));
            var record = (JsonObject)Read(runPath)!;
            record["overflow_issue_url"] = overflowIssueUrl;
            Write(runPath, record);
            await history.CommitAndPushAsync(GetValueText(runId), prepared.Select(item => item.Path).Append(runPath));
            return [overflowIssueUrl];
        }
        var destinations = adoptIssue is null
            ? await ResolveDestinationsAsync(prepared)
            : await ResolveAdoptionAsync(prepared.Single(), history, adoptIssue);
        var evidence = analysis.CapturedPublication;
        CauseIssueRenderer.IssueDraft? adoptionDraft = null;
        if (adoptIssue is not null)
        {
            var item = prepared.Single();
            var issue = destinations[item.Cause.Id]!;
            var unmanaged = !HasIssueIdentity(issue, item.Cause);
            adoptionDraft = BuildIssueUpdate(analysis, evidence, item.Cause, item.History, unmanaged ? null : issue, runId, item.Replayed);
            if (unmanaged && adoptionDraft.Body is not null)
            {
                adoptionDraft = adoptionDraft with
                {
                    Body = CauseIssueRenderer.AdoptBody(adoptionDraft.Body!, Text(issue["body"]) ?? "")
                };
            }
            if (adoptionDraft.Body is null || System.Text.Encoding.UTF8.GetByteCount(adoptionDraft.Body) > MaximumCommentBytes)
            {
                throw new ValidationException("Adoption target has unsupported managed sections or exceeds the publication budget; no history or issue was updated.");
            }
            // Reserve the explicitly validated destination with the occurrence.
            // If either issue effect fails, retries must not create another issue
            // or let a later adoption redirect this cause elsewhere.
            item.History["issue_url"] = $"https://github.com/{_repository}/issues/{adoptIssue}";
        }

        // Persist occurrences before issue effects so retries can recover from partial publication.
        cancellationToken.ThrowIfCancellationRequested();
        await PersistOccurrencesAsync(analysis, evidence, runId, prepared, history);
        var issueUrls = await PublishIssuesAsync(analysis, evidence, runId, prepared, destinations, adoptionDraft);

        // Save resolved issue links.
        await history.CommitAndPushAsync(GetValueText(runId), prepared.Select(p => p.Path));
        return issueUrls;
    }

    /// <summary>Retries a transient PR failure or posts the final report, according to the retry policy and mode.</summary>
    private async Task PublishPullRequestAsync(ValidatedAnalysis analysis, CancellationToken cancellationToken)
    {
        var bundle = analysis.Bundle;
        var report = analysis.Report;
        var decision = CiRetryPolicy.Decide(RunScope.PullRequest, report.Verdict!.Value, bundle.Run.Attempt);
        var enforced = PullRequestAnalysisMode.IsEnforced();
        _diagnostics.Record("publication", "pull-request", new
        {
            verdict = report.Verdict,
            attempt = bundle.Run.Attempt,
            retry = decision.Retry,
            reason = decision.Reason,
            mode = enforced ? "enforce" : "shadow",
        });
        string Describe(bool applied) => decision.Retry
            ? CiRetryPolicy.DescribeRetry(RunScope.PullRequest, decision.RetryNumber, applied)
            : $"{(applied ? "posted" : "post")} the final report without retrying: {decision.Reason}";
        var described = Describe(applied: false);
        await GitHubActionsIntegration.AppendStepSummaryAsync(
            "### Pull request CI failure decision\n\n" +
            FormatDecision(analysis, described, [$"- Mode: {(enforced ? "enforce" : "shadow")}"]),
            cancellationToken);
        if (!enforced)
        {
            // Shadow mode has no PR-visible effects, and a check run on the PR's head commit would be one.
            _diagnostics.Receipt("pr-effects", "skipped", new { reason = "shadow-mode" });
            AnalysisCommandContext.Output.WriteLine($"::notice::Shadow mode: would {Display(described)} for {bundle.Run.Url} attempt={bundle.Run.Attempt}.");
            return;
        }
        if (!PullRequestEffects.PullRequestNumberRegex().IsMatch(analysis.Run.PrNumbers))
        {
            var current = await WorkflowRunEffects.GetCurrentRunAsync(_github, _repository, bundle.Run.Id, bundle.Run.Attempt, bundle.Run.Url);
            if (current.Stale is { Superseded: true } stale)
            {
                await ReportStaleAttemptAsync(stale);
                return;
            }

            _diagnostics.Receipt("pr-effects", "skipped", new { reason = "no-subject-pr" });
            AnalysisCommandContext.Output.WriteLine($"::notice::No unambiguous subject PR for {bundle.Run.Url}; skipping retry and comment.");
            await RecordPullRequestDecisionAsync(analysis, "skipped retry and comment: no unambiguous subject PR", commentUrl: null, cancellationToken);
            return;
        }
        var run = new PullRequestRun(_repository, bundle.Run.Id, bundle.Run.Attempt, bundle.Run.Url, analysis.Run.PrNumbers);
        var effects = new PullRequestEffects(_github, _diagnostics);
        if (decision.Retry)
        {
            if (await SkipStaleAttemptAsync())
            {
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();

            // Confirm the rerun before spending time on optional comment metadata.
            await effects.RerunFailedJobsAsync(run);
        }

        var details = PrCommentDetails.From(analysis, "**Not retried automatically**: " + decision.Reason) with
        {
            TrackedCauses = await AnalysisPublicationQueries.WithCauseIssueTitlesAsync(
                _githubApi, _repository, analysis.TrackedCauses, PrCommentRenderer.ListedCauseIssues(report, analysis.TrackedCauses), cancellationToken),
        };
        var body = decision.Retry
            ? PrCommentRenderer.RenderRetry(report, analysis.Evidence.Jobs, run.RunUrl, details, decision.RetryNumber)
            : PrCommentRenderer.RenderFinalReport(report, analysis.Evidence.Jobs, run.RunUrl, details);

        // An accepted rerun advances the attempt by design, so check here only for final reports.
        if (!decision.Retry && await SkipStaleAttemptAsync())
        {
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var commentUrl = await effects.UpsertCommentAsync(run, body, decision.Retry ? AttemptOutcome.Retried : AttemptOutcome.Reported, report.Verdict);
        await RecordPullRequestDecisionAsync(analysis, Describe(applied: true), commentUrl, cancellationToken);

        async Task<bool> SkipStaleAttemptAsync()
        {
            if (await effects.GetStaleReasonAsync(run) is not { } stale)
            {
                return false;
            }

            await ReportStaleAttemptAsync(stale);
            return true;
        }

        async Task ReportStaleAttemptAsync(StaleReason stale)
        {
            _diagnostics.Receipt("pr-effects", "skipped", new { reason = "stale", detail = stale.Description, superseded = stale.Superseded });
            AnalysisCommandContext.Output.WriteLine($"::notice::Skipping retry and comment for {bundle.Run.Url} attempt={bundle.Run.Attempt}: {Display(stale.Description)}.");
            // A skipped check would hide the newer attempt's decision in GitHub's latest-check view.
            if (!stale.Superseded)
            {
                await RecordPullRequestDecisionAsync(analysis, $"skipped retry and comment: {stale.Description}", commentUrl: null, cancellationToken);
            }
        }
    }

    private Task RecordPullRequestDecisionAsync(ValidatedAnalysis analysis, string decision, string? commentUrl, CancellationToken cancellationToken)
        => AnalysisCheckRun.CreateAsync(
            _checksGitHub,
            _diagnostics,
            analysis,
            decision,
            FormatDecision(analysis, decision, commentUrl is null ? [] : [$"- PR comment: {commentUrl}"]),
            cancellationToken);

    /// <summary>Formats the decision lines shared by step summaries and check run summaries.</summary>
    private static string FormatDecision(ValidatedAnalysis analysis, string decision, IEnumerable<string> details)
    {
        var lines = new List<string>
        {
            $"- Verdict: {AnalysisCheckRun.DescribeVerdict(analysis.Report.Verdict!.Value)}",
            $"- Attempt: {analysis.Bundle.Run.Attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
        };
        if (analysis.Summary is { } summary)
        {
            lines.Add($"- Summary: {MarkdownFormatting.PlainText(summary)}");
        }
        lines.Add($"- Decision: {decision}");
        lines.AddRange(details);

        return string.Join('\n', lines) + "\n";
    }

    private async Task<Dictionary<string, JsonObject?>> ResolveAdoptionAsync(PreparedCause item, CauseHistoryStore store, string number)
    {
        var cause = item.Cause;
        var url = $"https://github.com/{_repository}/issues/{number}";
        if (Text(item.History["issue_url"]) is { } linked && linked != url)
        {
            throw new ValidationException("Adoption conflicts with the cause's existing issue linkage.");
        }
        foreach (var path in store.EnumerateCauseFiles().Where(path => path != item.Path))
        {
            var stored = Read(path) as JsonObject ?? throw new ValidationException("Cannot check adoption against unreadable cause history.");
            if (Text(stored["issue_url"]) == url)
            {
                throw new ValidationException("Adoption target is already linked to a different cause in history.");
            }
        }
        var issue = await _github.GetAsync($"repos/{_repository}/issues/{number}") as JsonObject;
        if (issue is null || GetValueText(issue["number"]) != number || Text(issue["html_url"]) != url ||
            issue["pull_request"] is not null || Text(issue["state"]) != "open" || !IsFalse(issue["locked"]) ||
            issue["body"] is { } rawBody && (rawBody is not JsonValue value || !value.TryGetValue<string>(out _)))
        {
            throw new ValidationException("Adoption target must be an open, unlocked ordinary issue in the publication repository.");
        }
        var body = Text(issue["body"]) ?? "";
        var lines = body.ReplaceLineEndings("\n").Split('\n');
        var identity = HasIssueIdentity(issue, cause);
        // Whole-line markers own analyzer sections; legacy CIF fingerprints and
        // ordinary human text are retained verbatim, not interpreted as authority.
        var markers = lines.Where(line => line.StartsWith("<!-- ci-failure-", StringComparison.Ordinal)).ToArray();
        if (identity)
        {
            var typeMarker = $"<!-- ci-failure-cause-type:{EnumText(cause.Type)} -->";
            var hasCanonicalTypeMarker = lines[1] == typeMarker;
            // Legacy issues may have a **Type** line but no marker. Do not insert
            // a second marker when one already exists outside the canonical header.
            if (markers.Count(line => line.StartsWith("<!-- ci-failure-cause:", StringComparison.Ordinal)) != 1 ||
                markers.Count(line => line.StartsWith("<!-- ci-failure-cause-type:", StringComparison.Ordinal)) != (hasCanonicalTypeMarker ? 1 : 0) ||
                markers.Any(line => line.StartsWith("<!-- ci-failure-overflow", StringComparison.Ordinal)) ||
                lines.Any(line => line.StartsWith("**Type**: ", StringComparison.Ordinal) && line != $"**Type**: {EnumText(cause.Type)}"))
            {
                throw new ValidationException("Adoption target has conflicting analyzer identity or type markers.");
            }
            CauseIssueRenderer.ValidateManagedSections(body);
            if (!hasCanonicalTypeMarker)
            {
                var headerEnd = lines[0].Length;
                var newline = body.AsSpan(headerEnd).StartsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                issue["body"] = body[..headerEnd] + newline + typeMarker + body[headerEnd..];
            }
        }
        else if (markers.Length > 0 || lines.Any(line => line.StartsWith("**Type**: ", StringComparison.Ordinal)))
        {
            throw new ValidationException("Adoption target has conflicting analyzer identity, type or managed sections.");
        }
        var inventory = await LoadIssueInventoryAsync();
        if (inventory.OfType<JsonObject>().Any(candidate =>
            GetValueText(candidate["number"]) != number &&
            (Text(candidate["body"]) ?? "").ReplaceLineEndings("\n").Split('\n')
                .Contains($"<!-- ci-failure-cause:{cause.Id} -->", StringComparer.Ordinal)))
        {
            throw new ValidationException("A different managed issue already owns this cause; adoption cannot redirect it.");
        }

        return new Dictionary<string, JsonObject?>(StringComparer.Ordinal) { [cause.Id] = issue };
    }

    private List<PreparedCause> PrepareCauses(ValidatedAnalysis analysis, JsonNode runId, CauseHistoryStore store)
    {
        var prepared = new List<PreparedCause>();
        // Check every cause against fresh history before pushing conflicting identities.
        // Resolve every destination before persisting history or mutating any issue.
        foreach (var cause in analysis.Causes)
        {
            var path = store.CausePath(cause.FileName);
            var occurrence = CreateOccurrence(analysis, cause, runId, _observedAt);
            JsonObject? existing = null;
            var replayed = false;
            if (File.Exists(path))
            {
                existing = Read(path) as JsonObject ?? throw new ValidationException($"Stored cause is not readable: {cause.FileName}");
                if (!TryReadEnum<CauseType>(Text(existing["type"]), out var storedType))
                {
                    throw new ValidationException($"Stored cause type is not readable: {cause.FileName}");
                }
                var stored = ToContract<PriorCauseRecord>(existing) ?? throw new ValidationException($"Stored cause is not readable: {cause.FileName}");
                stored.RequireReadableCollections();
                var identity = new StoredCauseIdentity(storedType, stored.TestName) { Id = stored.Id };
                if (!(identity.Id == cause.Id))
                {
                    throw new ValidationException($"Stored cause ID must match its filename: {cause.FileName}");
                }
                RequireUnchangedCauseType(cause, identity);
                replayed = (existing["occurrences"] as JsonArray ?? []).Any(o => ReadNormalizedNumber(Field(o, "run_id")) == ReadNormalizedNumber(runId));
                if (!cause.IsExistingProposal && !replayed)
                {
                    throw new ValidationException($"New cause ID already exists in fresh history: {cause.FileName}");
                }
            }
            else if (cause.IsExistingProposal)
            {
                throw new ValidationException($"Existing cause is missing from fresh history: {cause.FileName}");
            }
            var definition = existing ?? (JsonObject?)ToNode(cause.Definition)
                ?? throw new ValidationException($"New cause is missing its definition: {cause.FileName}");
            var history = MergeCause(definition, existing, occurrence);
            prepared.Add(new PreparedCause(cause, history, path, replayed));
        }

        return prepared;
    }

    private async Task<Dictionary<string, JsonObject?>> ResolveDestinationsAsync(List<PreparedCause> prepared)
    {
        JsonArray? issueInventory = null;
        var destinations = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        foreach (var (cause, history, _, _) in prepared)
        {
            JsonObject? issue = null;
            var linked = Text(history["issue_url"]);
            if (linked is not null && Regex.IsMatch(linked, $@"^https://github\.com/{Regex.Escape(_repository)}/issues/[1-9][0-9]*\z"))
            {
                _ = TransientJson.ParseId(linked.Split('/')[^1]);
                issue = await _github.GetAsync($"repos/{_repository}/issues/{linked.Split('/')[^1]}") as JsonObject;
                if (!(issue is not null && GetValueText(issue["number"]) == linked.Split('/')[^1] && MatchesIssue(issue, cause)))
                {
                    throw new ValidationException(
                        "Linked cause issue detail does not match the cause; review its destination before retrying. " +
                        $"For an interrupted explicit adoption, retry publish --adopt-issue {linked.Split('/')[^1]} for this same destination.");
                }
            }
            if (issue is null)
            {
                issueInventory ??= await LoadIssueInventoryAsync();
                issue = issueInventory.OfType<JsonObject>().Where(i => MatchesIssue(i, cause))
                    .OrderBy(i => Text(i["state"]) == "closed").FirstOrDefault();
                if (issue is not null)
                {
                    // Inventory identifies the issue, but only a fresh detail response
                    // can check its current disposition before history or issue writes.
                    var number = GitHubJson.ReadRequiredId(issue["number"]).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    issue = await _github.GetAsync($"repos/{_repository}/issues/{number}") as JsonObject;
                    if (!(issue is not null && GetValueText(issue["number"]) == number && MatchesIssue(issue, cause)))
                    {
                        throw new ValidationException("Cause issue detail lookup returned invalid results");
                    }
                }
            }
            if (!(issue is null || GitHubJson.TryReadId(issue["number"], out _) && Text(issue["state"]) is "open" or "closed"))
            {
                throw new ValidationException("Cause issue detail lookup returned invalid results");
            }
            if (!(issue is null || GetValueText(issue["locked"]) != "true"))
            {
                throw new ValidationException($"Cause {cause.Id} destination is locked; review its destination before retrying");
            }
            if (!(issue is null || Text(issue["state"]) != "closed" || Text(issue["state_reason"]) != "duplicate"))
            {
                throw new ValidationException($"Cause {cause.Id} destination is closed as a duplicate; review its destination before retrying");
            }
            destinations.Add(cause.Id, issue);
        }

        return destinations;
    }

    private async Task PersistOccurrencesAsync(
        ValidatedAnalysis analysis,
        PublicationEvidence evidence,
        JsonNode runId,
        List<PreparedCause> prepared,
        CauseHistoryStore store)
    {
        store.CreateRecordDirectories();
        var runPath = store.RunPath(GetValueText(runId));
        var storedRun = File.Exists(runPath) ? Read(runPath) as JsonObject : null;
        var record = (JsonObject)ToNode(RunSummaryBuilder.Create(analysis.Report, analysis.Evidence, evidence, _observedAt))!;
        if (storedRun?["overflow_issue_url"] is { } overflow)
        {
            record["overflow_issue_url"] = overflow.DeepClone();
        }
        Write(runPath, record);
        foreach (var item in prepared)
        {
            Write(item.Path, item.History);
        }
        await store.CommitAndPushAsync(GetValueText(runId), prepared.Select(p => p.Path).Append(runPath));
    }

    private async Task<IReadOnlyList<string>> PublishIssuesAsync(
        ValidatedAnalysis analysis,
        PublicationEvidence evidence,
        JsonNode runId,
        List<PreparedCause> prepared,
        Dictionary<string, JsonObject?> destinations,
        CauseIssueRenderer.IssueDraft? adoptionDraft)
    {
        var issueUrls = new List<string>();
        foreach (var (cause, history, path, replayed) in prepared)
        {
            var issue = destinations[cause.Id];
            var (body, title, labels) = adoptionDraft ?? BuildIssueUpdate(analysis, evidence, cause, history, issue, runId, replayed);
            if (body is null)
            {
                _diagnostics.Receipt("issue-body", "skipped", new { cause = cause.Id, reason = "unsupported-section-or-budget" });
                AnalysisCommandContext.Output.WriteLine($"::warning::Cause {cause.Id} has an unsupported managed section or exceeds the publication budget. Skipping body update.");
                if (issue is null)
                {
                    continue;
                }
            }
            var bodyPath = Path.Combine(_requestDirectory, $"{cause.Id}.issue-body.md");
            if (body is not null)
            {
                await File.WriteAllTextAsync(bodyPath, body);
            }
            var main = cause.Type == CauseType.MainRepositoryBreakage;
            if (main)
            {
                await UpsertMainLabelAsync(cause.Id);
            }
            if (issue is not null)
            {
                var number = GetValueText(issue["number"]);
                var request = new JsonObject();
                if (body is not null)
                {
                    request["body"] = body;
                }
                if (main)
                {
                    request["title"] = title;
                }
                if (body is not null || main)
                {
                    await ExecuteEffectAsync(
                        "issue-edit",
                        cause.Id,
                        $"https://github.com/{_repository}/issues/{number}",
                        HttpMethod.Patch,
                        $"repos/{_repository}/issues/{number}",
                        request,
                        HttpStatusCode.OK);
                }
                if (main || adoptionDraft is not null)
                {
                    // PATCH labels replaces the complete set. The additive endpoint
                    // preserves operator-owned labels when updating a recurring cause.
                    // https://docs.github.com/en/rest/issues/labels#add-labels-to-an-issue
                    await ExecuteEffectAsync(
                        "issue-label-add",
                        cause.Id,
                        $"https://github.com/{_repository}/issues/{number}",
                        HttpMethod.Post,
                        $"repos/{_repository}/issues/{number}/labels",
                        new JsonObject { ["labels"] = new JsonArray(labels.Split(',').Select(label => JsonValue.Create(label)).ToArray()) },
                        HttpStatusCode.OK);
                }
                if (Text(issue["state"]) == "closed")
                {
                    await ExecuteEffectAsync(
                        "issue-reopen",
                        cause.Id,
                        $"https://github.com/{_repository}/issues/{number}",
                        HttpMethod.Patch,
                        $"repos/{_repository}/issues/{number}",
                        new JsonObject { ["state"] = "open" },
                        HttpStatusCode.OK);
                }
                history["issue_url"] = $"https://github.com/{_repository}/issues/{number}";
            }
            else
            {
                var url = await ExecuteEffectAsync(
                    "issue-create",
                    cause.Id,
                    destination: null,
                    HttpMethod.Post,
                    $"repos/{_repository}/issues",
                    new JsonObject
                    {
                        ["title"] = title,
                        ["body"] = body,
                        ["labels"] = new JsonArray(labels.Split(',').Select(label => JsonValue.Create(label)).ToArray()),
                    },
                    HttpStatusCode.Created);
                history["issue_url"] = url;
            }
            Write(path, history);
            var issueUrl = Text(history["issue_url"])!;
            if (!issueUrls.Contains(issueUrl, StringComparer.Ordinal))
            {
                issueUrls.Add(issueUrl);
            }
        }

        return issueUrls;
    }

    private static CauseIssueRenderer.IssueDraft BuildIssueUpdate(
        ValidatedAnalysis analysis,
        PublicationEvidence evidence,
        FailureCause cause,
        JsonObject history,
        JsonObject? issue,
        JsonNode runId,
        bool replayed)
    {
        var occurrence = ((JsonArray)history["occurrences"]!).First(o => ReadNormalizedNumber(Field(o, "run_id")) == ReadNormalizedNumber(runId))!;
        var date = Text(occurrence["observed_at"])!.Split('T')[0];
        var jobs = cause.JobIds.Select(id => analysis.Jobs.First(job => job.Id == id).Name).ToArray();
        var displayJobs = CauseIssueRenderer.JobNames(jobs, "display");
        var tableJobs = CauseIssueRenderer.JobNames(jobs, "table");
        if (replayed)
        {
            // History stores an authenticated aggregate, not a reversible list of
            // job names. Do not infer its members from a later cause or analysis.
            var storedJob = DiagnosticTextSanitizer.Sanitize(Text(occurrence["job"]) ?? "");
            displayJobs = MarkdownFormatting.CodeSpan(storedJob);
            tableJobs = MarkdownFormatting.CodeSpan(storedJob.Replace("|", "\\|", StringComparison.Ordinal));
        }
        var pr = GetValueText(occurrence["pr_number"]);
        var scope = pr != "0" ? $"#{pr}" : analysis.Run.Scope == RunScope.Main ? "main" : "unavailable";
        var row = CauseIssueRenderer.OccurrenceRow(date, GetValueText(runId), Text(occurrence["run_url"])!, tableJobs, scope);
        var canonical = CauseIssueRenderer.RenderCanonicalIssue(
            history,
            analysis.Evidence.Context,
            evidence,
            analysis.Run.Url,
            EnumText(analysis.Run.Scope),
            pr,
            displayJobs,
            row);
        var body = canonical.Body!;
        if (issue is not null)
        {
            body = Text(issue["body"]) ?? "";
            try
            {
                if (!CauseIssueRenderer.HasOccurrence(body, GetValueText(runId)))
                {
                    body = CauseIssueRenderer.AppendOccurrence(body, row, ((JsonArray)history["occurrences"]!).Count);
                }
            }
            catch (ValidationException ex)
            {
                AnalysisCommandContext.Output.WriteLine($"::warning::Cause {cause.Id} has an unsupported occurrence section. Keeping existing body: {Display(ex.Message)}");
                if (cause.Type != CauseType.MainRepositoryBreakage)
                {
                    return canonical with { Body = null };
                }
            }
            if (cause.Type == CauseType.MainRepositoryBreakage)
            {
                try
                {
                    body = CauseIssueRenderer.MigrateMainBody(body, canonical.Body!);
                }
                catch (ValidationException ex)
                {
                    AnalysisCommandContext.Output.WriteLine($"::warning::Unable to migrate main issue body for {cause.Id}: {Display(ex.Message)}");
                }
            }
        }

        return canonical with { Body = CauseIssueRenderer.FitIssue(body, CauseIssueRenderer.Observations(history)) };
    }

    internal static JsonObject MergeCause(JsonObject definition, JsonObject? existing, JsonObject occurrence)
    {
        var history = (JsonObject)(existing ?? definition).DeepClone();
        history.Remove("job_ids");
        history.Remove("job_names");
        history.Remove("tests");
        // Preserve first-stored cause/run authority. Legacy rows have no attempt:
        // neither attempts nor a new replay/conflict policy are inferred here.
        var occurrences = ((history["occurrences"] as JsonArray ?? []).Append(occurrence))
            .DistinctBy(o => (ReadNormalizedNumber(Field(o, "run_id")), Text(Field(o, "run_id"))))
            .OrderBy(o => Text(Field(o, "observed_at")), StringComparer.Ordinal);
        history["occurrences"] = new JsonArray(occurrences.Select(o => o!.DeepClone()).ToArray());

        return history;
    }

    internal static JsonObject CreateOccurrence(ValidatedAnalysis analysis, FailureCause cause, JsonNode runId, string observedAt)
    {
        var jobNames = cause.JobIds.Select(id => analysis.Jobs.First(j => j.Id == id).Name);
        var occurrence = new CauseOccurrence
        {
            RunId = ToContract<System.Text.Json.JsonElement?>(runId),
            RunUrl = analysis.Run.Url,
            Job = CauseIssueRenderer.JobNames(jobNames, "plain"),
            ObservedAt = observedAt,
            PrNumber = ToContract<System.Text.Json.JsonElement?>(analysis.Run.Scope == RunScope.PullRequest &&
                PullRequestNumberRegex().IsMatch(analysis.Run.PrNumbers)
                ? JsonNode.Parse(analysis.Run.PrNumbers) : JsonValue.Create(value: 0)),
        };
        if (!cause.Tests.IsDefault)
        {
            var collectedTests = analysis.Tests;
            var tests = cause.Tests.Select(observation =>
            {
                var evidence = collectedTests.First(test => test.Name == observation.Name &&
                    AsNormalizedNumber(test.JobId) == observation.JobId &&
                    test.ObservationId == observation.ObservationId);
                // Evidence is rebound by validation. Copy diagnostics and provenance only
                // from the collector, never from the cause's agent-authored references.
                return new OccurrenceTest
                {
                    Name = evidence.DisplayName,
                    JobId = evidence.JobId,
                    Job = evidence.Job,
                    Error = evidence.Error,
                    StackTrace = evidence.StackTrace,
                    StandardOutput = evidence.StandardOutput,
                    StandardError = evidence.StandardError,
                    ResultFile = evidence.ResultFile,
                    ResultFormat = evidence.ResultFormat,
                    ObservationId = evidence.ObservationId,
                    ExecutionId = evidence.ExecutionId,
                };
            }).ToImmutableArray();
            occurrence = occurrence with { Tests = tests };
        }

        return (JsonObject)ToNode(occurrence)!;
    }

    private static bool MatchesIssue(JsonObject issue, FailureCause cause)
        => HasIssueIdentity(issue, cause) && issue["labels"] is JsonArray labels &&
            labels.Any(l => Text(Field(l, "name")) == "ci-failure-cause");

    private static bool HasIssueIdentity(JsonObject issue, FailureCause cause)
    {
        var lines = (Text(issue["body"]) ?? "").ReplaceLineEndings("\n").Split('\n');
        return issue["pull_request"] is null &&
            lines.Length > 1 && lines[0] == $"<!-- ci-failure-cause:{cause.Id} -->" &&
            (lines[1] == $"<!-- ci-failure-cause-type:{EnumText(cause.Type)} -->" ||
                lines.Where(l => l.StartsWith("**Type**: ", StringComparison.Ordinal)).SequenceEqual([$"**Type**: {EnumText(cause.Type)}"]));
    }

    private async Task<JsonArray> LoadIssueInventoryAsync()
    {
        var (open, closed) = await new AnalysisPublicationQueries(_github).GetCauseIssuesAsync(_repository);
        return new JsonArray(open.Concat(closed).Select(issue => issue?.DeepClone()).ToArray());
    }

    private async Task UpsertMainLabelAsync(string cause)
    {
        var endpoint = $"repos/{_repository}/labels/main-ci-break";
        var exists = true;
        try
        {
            _ = await _github.GetAsync(endpoint);
        }
        catch (ValidationException error) when (error.InnerException is GitHubApiException { StatusCode: HttpStatusCode.NotFound })
        {
            exists = false;
        }
        await ExecuteEffectAsync(
            "label-upsert",
            cause,
            destination: null,
            exists ? HttpMethod.Patch : HttpMethod.Post,
            exists ? endpoint : $"repos/{_repository}/labels",
            new JsonObject
            {
                ["name"] = "main-ci-break",
                ["color"] = "b60205",
                ["description"] = "Deterministic repository breakage on the main branch",
            },
            exists ? HttpStatusCode.OK : HttpStatusCode.Created);
    }

    private async Task<string> ExecuteEffectAsync(
        string action,
        string? cause,
        string? destination,
        HttpMethod method,
        string endpoint,
        JsonNode? request,
        HttpStatusCode expectedStatus)
    {
        try
        {
            var response = await _github.SendJsonAsync(method, endpoint, request, expectedStatus);
            var createsComment = action == "overflow-comment-create";
            var returnsCreatedUrl = action == "issue-create" || createsComment;
            var result = "";
            if (returnsCreatedUrl)
            {
                result = Text(Field(response, "html_url")) ?? "";
                var idField = createsComment ? "id" : "number";
                var validId = GitHubJson.TryReadId(Field(response, idField), out var id);
                var pattern = createsComment
                    ? "^" + Regex.Escape(destination!).Replace("/pull/", "/(?:pull|issues)/", StringComparison.Ordinal) +
                        "#issuecomment-" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + @"\z"
                    : "^" + Regex.Escape($"https://github.com/{_repository}/issues/{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}") + @"\z";
                if (!validId || !Regex.IsMatch(result, pattern))
                {
                    throw new ValidationException(createsComment
                        ? "Comment creation did not return a canonical comment URL"
                        : "Issue creation did not return a canonical issue URL");
                }
            }
            _diagnostics.Receipt(action, "confirmed", new { cause, url = returnsCreatedUrl ? result : destination });
            return result;
        }
        catch (Exception error)
        {
            // A failed response or cancellation cannot establish whether the remote accepted
            // the mutation. Receipts describe observations, never authorize retries or effects.
            _diagnostics.Receipt(action, "unknown", new { cause, url = destination, reason = error.Message });
            throw;
        }
    }

    /// <summary>Holds a preflighted cause, its merged history, storage destination and occurrence replay state.</summary>
    private sealed record PreparedCause(FailureCause Cause, JsonObject History, string Path, bool Replayed);

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+\z")]
    private static partial Regex GitHubRepositoryNameRegex();

    [GeneratedRegex(@"^[0-9]+\z")]
    private static partial Regex PullRequestNumberRegex();
}
