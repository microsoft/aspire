// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CiHealth;

internal sealed record Population(string Id, string Workflow, string Event, string? Branch, bool Diagnostics)
{
    public JsonObject ToIdentity() => Branch is null
        ? new JsonObject
        {
            ["id"] = Id, ["workflow"] = Workflow, ["event"] = Event,
            ["provider"] = "github-actions", ["source_id"] = SeedConfig.GitHubSourceId, ["attempt_one_population"] = true,
        }
        : new JsonObject
        {
            ["id"] = Id, ["workflow"] = Workflow, ["event"] = Event, ["branch"] = Branch, ["diagnostics"] = Diagnostics,
            ["provider"] = "github-actions", ["source_id"] = SeedConfig.GitHubSourceId, ["definition_id"] = null, ["definition_name"] = null,
            ["eligible_reasons"] = new JsonArray(), ["organization"] = null, ["project"] = null,
        };
}

internal sealed record WorkflowSource(string Id, string Workflow, string Event, string[] Branches, HashSet<string> Diagnostics)
{
    public Population ForBranch(string branch)
    {
        // This ID is part of the released wire format, so retain the original
        // SHA-256 suffix even though it isn't used as a security check.
        var suffix = branch == "main" ? "main" :
            $"{(SeedConfig.IsRelease(branch) ? "release" : "branch")}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(branch)))[..12]}";
        return new Population($"{Id}-{suffix}", Workflow, Event, branch, Diagnostics.Contains(branch));
    }
}

internal sealed record SeedConfig(int HistoryRetentionDays, Population PullRequests, IReadOnlyList<WorkflowSource> Sources)
{
    public const string Repository = "microsoft/aspire";
    public const string GitHubSourceId = "github:" + Repository;
    private const int RollingWindowDays = 7;
    public const int GraphHistoryDays = 21;
    public const string ReleaseSelector = "release/*";
    public int EffectiveRetention => Math.Max(HistoryRetentionDays, Math.Max(RollingWindowDays * 2, GraphHistoryDays + RollingWindowDays - 1));

    public static SeedConfig Read(string path, string? sourceUrl = null)
    {
        SourceLocation.Validate(sourceUrl);
        var config = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException("Missing CI health configuration.");
        if (config["schema_version"]?.GetValue<int>() != 1 || config["repository"]?.GetValue<string>() != Repository)
        {
            throw new InvalidDataException($"CI health only supports schema 1 for {Repository}.");
        }
        var retention = config["history_retention_days"]?.GetValue<int>() ?? 90;
        if (retention < 1 || retention > DateOnly.FromDateTime(DateTime.UtcNow).DayNumber + 1)
        {
            throw new InvalidDataException("CI health retention is not a valid positive UTC day range.");
        }

        var primary = ReadRole(config, "primary_lane");
        var diagnostic = ReadRole(config, "diagnostics_lane");
        var sources = new List<WorkflowSource>();
        foreach (var source in Collection(config, "sources"))
        {
            var item = source?.AsObject() ?? throw new InvalidDataException("Missing workflow source.");
            var provider = String(item, "provider");
            if (provider == "azure-devops")
            {
                _ = SourceLocation.ReadAzure(item);
                throw SourceLocation.AzureNotSupported();
            }
            SourceLocation.Validate(SourceLocation.OptionalString(item, "url"), provider);
            var id = String(item, "id");
            var workflow = String(item, "workflow");
            var @event = String(item, "event");
            var branches = ReadStrings(Collection(item, "branches"));
            var branchesWithDiagnostics = item["diagnostics_branches"] is JsonArray specified ? ReadStrings(specified) : [];
            if (!Matches(id, "[a-z0-9]+(?:-[a-z0-9]+)*") ||
                !IsWorkflow(workflow) || !Matches(@event, "[a-z_]+") || @event == "pull_request" || branches.Length == 0 ||
                branches.Any(branch => branch != ReleaseSelector && !SeedValidation.ValidBranch(branch)) ||
                branchesWithDiagnostics.Any(branch => !branches.Contains(branch) || branch == ReleaseSelector))
            {
                throw new InvalidDataException("Invalid GitHub workflow source.");
            }
            var diagnostics = branchesWithDiagnostics.ToHashSet(StringComparer.Ordinal);
            if (diagnostic.Source == id)
            {
                diagnostics.Add(diagnostic.Branch);
            }
            sources.Add(new WorkflowSource(id, workflow, @event, branches, diagnostics));
        }
        if (sources.Select(source => source.Id).Distinct(StringComparer.Ordinal).Count() != sources.Count ||
            !RoleExists(primary) || !RoleExists(diagnostic))
        {
            throw new InvalidDataException("GitHub source IDs must be unique and both report roles must identify literal GitHub lanes.");
        }

        var prWorkflow = config["pr_ci"]?["workflow"]?.GetValue<string>();
        if (prWorkflow is null || !IsWorkflow(prWorkflow))
        {
            throw new InvalidDataException("Invalid PR CI workflow.");
        }
        return new SeedConfig(retention, new Population("github-pr-ci", prWorkflow, "pull_request", null, false), sources);

        bool RoleExists((string Source, string Branch) role) => role.Branch != ReleaseSelector &&
            sources.Any(source => source.Id == role.Source && source.Branches.Contains(role.Branch));
    }

    public JsonObject SourceIdentity() => new()
    {
        ["rolling_window_days"] = RollingWindowDays,
        ["graph_history_days"] = GraphHistoryDays,
        ["evidence_parser_version"] = 3,
        ["pr_ci"] = PullRequests.ToIdentity(),
    };

    public JsonObject Identity() => new()
    {
        ["repository"] = Repository,
        ["history_retention_days"] = HistoryRetentionDays,
        ["source"] = SourceIdentity(),
    };

    public static bool IsRelease(string branch) => branch.StartsWith("release/", StringComparison.Ordinal) &&
        !branch.AsSpan("release/".Length).Contains('/') && SeedValidation.ValidBranch(branch);
    private static bool IsWorkflow(string workflow) => Matches(workflow, @"[\w.-]+\.ya?ml");
    private static bool Matches(string text, string pattern) =>
        Regex.IsMatch(text, $@"\A(?:{pattern})\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static (string Source, string Branch) ReadRole(JsonObject config, string name)
    {
        var role = config[name]?.AsObject() ?? throw new InvalidDataException($"Missing CI health {name}.");
        return (String(role, "source"), String(role, "branch"));
    }

    private static string String(JsonObject node, string field) =>
        node[field]?.GetValue<string>() ?? throw new InvalidDataException($"Missing CI health {field}.");

    private static JsonArray Collection(JsonObject node, string field) =>
        node[field] as JsonArray ?? throw new InvalidDataException($"Missing CI health {field} array.");

    private static string[] ReadStrings(JsonArray array)
    {
        var values = array.Select(item => item?.GetValue<string>() ?? throw new InvalidDataException("Missing CI health branch name.")).ToArray();
        return values.Distinct(StringComparer.Ordinal).Count() == values.Length ? values : throw new InvalidDataException("Duplicate CI health branch name.");
    }
}
