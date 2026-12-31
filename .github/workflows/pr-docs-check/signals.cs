#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs

using System.CommandLine;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.PrDocsCheck;

var prArgument = new Argument<string>("pr.json") { Description = "Body of GET /repos/microsoft/aspire/pulls/{N}." };
var filesArgument = new Argument<string>("files.json") { Description = "Paginated, JSON-arrayed body of GET .../pulls/{N}/files." };
var outArgument = new Argument<string>("out.json") { Description = "Where to write signals.json." };

var command = new RootCommand("Writes .pr-docs-check/signals.json, the deterministic catalog of user-facing change signals.")
{
    prArgument,
    filesArgument,
    outArgument,
};

command.SetAction(parseResult =>
{
    var signals = Signals.Compute(
        Json.ParseFile(parseResult.GetRequiredValue(prArgument)),
        Json.ParseFile(parseResult.GetRequiredValue(filesArgument)).Items());
    Json.WriteFile(parseResult.GetRequiredValue(outArgument), signals);
});

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();

/// <summary>
/// Computes the user-facing signals in <c>.pr-docs-check/signals.json</c>, a fixed catalog of
/// boolean triggers derived from objective evidence:
/// <list type="bullet">
/// <item>Changed-file paths (Group A)</item>
/// <item>Diff hunk contents, added and/or removed lines (Group B)</item>
/// <item>PR body regexes (Group C)</item>
/// <item>PR labels (Group D)</item>
/// <item>An advisory <c>only_test_or_build_changes</c> flag that never gates</item>
/// </list>
/// The agent treats <c>recommendation == "docs_required"</c> as a hard "draft a docs PR" gate,
/// and each triggered signal carries evidence so the audit trail is reproducible.
/// </summary>
/// <remarks>
/// The catalog is intentionally broad. The worst case for a false positive is a drafted docs PR
/// that a human closes (drafted PRs never auto-merge), while a false negative ships an
/// undocumented user-facing change. Favor recall over precision.
/// </remarks>
internal static class Signals
{
    private const RegexOptions Options = RegexOptions.CultureInvariant;

    // ============================================================
    // Group A: Path-pattern triggers
    // ============================================================
    // StatusFilter is one of:
    //   "added" - file is brand new in this PR (status == "added")
    //   "any"   - file was added, modified, or renamed
    //
    // Examples of paths these patterns must match:
    //   src/Aspire.Cli/Commands/LogsCommand.cs                -> cli_command_*
    //   src/Aspire.Cli/Mcp/Tools/ListConsoleLogsTool.cs       -> mcp_tool_*
    //   src/Aspire.Hosting.Redis/Aspire.Hosting.Redis.csproj  -> new_hosting_integration_project
    //   src/Components/Aspire.StackExchange.Redis/Aspire.StackExchange.Redis.csproj -> new_client_integration_project
    //   src/Aspire.Hosting/api/Aspire.Hosting.cs              -> public_api_surface_file_changed
    //   src/Aspire.Dashboard/Components/Pages/Resources.razor -> dashboard_user_facing_page_changed
    //   src/Aspire.Hosting.Redis/README.md                    -> integration_readme_changed
    //   src/Aspire.Hosting.Redis/RedisContainerImageTags.cs   -> container_image_tags_file_changed
    //   src/Aspire.ProjectTemplates/templates/...             -> project_template_changed
    //   src/Aspire.Hosting.Analyzers/AppHostAnalyzer.cs       -> analyzer_source_changed
    //   src/Aspire.Hosting.CodeGeneration.Go/...              -> polyglot_code_generator_changed
    //   docs/list-of-diagnostics.md                           -> diagnostic_documentation_changed
    //   src/Aspire.Hosting/ApplicationModel/KnownDefaults.cs  -> defaults_or_constants_file_changed
    private static readonly IReadOnlyList<PathTrigger> s_pathTriggers =
    [
        // New CLI subcommand file.
        new("cli_command_added", "added",
            @"^src/Aspire\.Cli/Commands/(?!BaseCommand\.cs$)(?!.*CommandBase\.cs$).+Command\.cs$"),
        // Any change to an existing CLI subcommand file (option set, behavior, output format,
        // confirmation prompts).
        new("cli_command_file_changed", "any",
            @"^src/Aspire\.Cli/Commands/(?!BaseCommand\.cs$)(?!.*CommandBase\.cs$).+Command\.cs$"),
        // Any change to a CLI resx. These hold help text, option descriptions, prompts, and
        // error messages the CLI prints.
        new("cli_resource_strings_changed", "any",
            @"^src/Aspire\.Cli/Resources/.+\.resx$"),
        // New MCP tool file.
        new("mcp_tool_added", "added",
            @"^src/Aspire\.Cli/Mcp/Tools/(?!CliMcpTool\.cs$).+Tool\.cs$"),
        // Any change to an existing MCP tool file (input schema, output shape, semantics).
        new("mcp_tool_file_changed", "any",
            @"^src/Aspire\.Cli/Mcp/Tools/(?!CliMcpTool\.cs$).+\.cs$"),
        // Any new csproj under src/ - a brand-new shipping NuGet package. Covers integrations,
        // SDKs, analyzers, etc.
        new("new_package_added", "added",
            @"^src/.+/[^/]+\.csproj$"),
        // Subsets of new_package_added kept so the prompt can name the integration type
        // directly in the audit summary.
        new("new_hosting_integration_project", "added",
            @"^src/Aspire\.Hosting\.[^/]+/[^/]+\.csproj$"),
        new("new_client_integration_project", "added",
            @"^src/Components/Aspire\.[^/]+/[^/]+\.csproj$"),
        // Package READMEs ship to nuget.org and are linked from docs.aspire.dev integration pages.
        new("integration_readme_changed", "any",
            @"^src/(Aspire\.Hosting[^/]*|Components/Aspire\.[^/]+)/README\.md$"),
        // api/*.cs is the shipped public-API baseline. AGENTS.md says these are regenerated only
        // at release time, so any committed diff is an explicit shipping-API change. New entries
        // are new APIs; removed entries are breaking removals (caught separately as
        // breaking_api_removal below).
        new("public_api_surface_file_changed", "any",
            @"^src/[^/]+/api/.+\.cs$"),
        // Any dashboard page (razor / razor.cs / .cs codebehind).
        new("dashboard_user_facing_page_changed", "any",
            @"^src/Aspire\.Dashboard/Components/Pages/.+\.(razor|razor\.cs|cs)$"),
        // Aspire integrations follow a `<Name>ContainerImageTags.cs` convention for pinning
        // container image name + tag. Any change here typically means the image version moved.
        new("container_image_tags_file_changed", "any",
            @"^src/.+ContainerImageTags\.cs$"),
        // Aspire project templates ship via `dotnet new aspire-*` and via `aspire init`. Any
        // change is user-facing.
        new("project_template_changed", "any",
            @"^src/Aspire\.ProjectTemplates/.+$"),
        // The user-facing diagnostic catalog page.
        new("diagnostic_documentation_changed", "any",
            @"^docs/list-of-diagnostics\.md$"),
        // Roslyn analyzers - users see new build warnings/errors.
        new("analyzer_source_changed", "any",
            @"^src/Aspire\.(Hosting|AppHost)\.Analyzers/.+\.cs$"),
        // Polyglot code generators. These emit the Go / TypeScript / Python / Rust / Java SDK
        // source that AppHost authors write against, so the generated method and function
        // signatures ARE the public API for polyglot AppHosts. No api/*.cs baseline tracks that
        // generated output, so a signature-shape change (e.g. flattening a wrapper `options` DTO
        // so it is passed directly) is a real, potentially breaking, user-facing change that
        // leaves no fingerprint on any of the C# API surfaces the other signals watch. It also
        // need not touch the RPC payload at all, so the diff can look like a pure internal
        // refactor. Watch both the per-language generator projects and the shared
        // `src/Shared/CodeGeneration/` helpers they build on.
        // (microsoft/aspire#18698: the Go options-DTO flattening breaking change classified as
        // internal_refactor with signal_count == 0 because nothing in the catalog matched these
        // paths - the RPC payload was byte-identical and the PR carried no breaking wording or
        // label.)
        new("polyglot_code_generator_changed", "any",
            @"^src/(Aspire\.Hosting\.CodeGeneration\.[^/]+|Shared/CodeGeneration)/.+$"),
        // Files whose name ends in `Defaults.cs` or `Constants.cs` typically hold shipping
        // default values (timeouts, retry counts, well-known property names, image tags, etc.).
        new("defaults_or_constants_file_changed", "any",
            @"^src/.+(Defaults|Constants)\.cs$"),
    ];

    // ============================================================
    // Group B: Diff-content triggers
    // ============================================================
    // Direction is one of:
    //   "added"   - scan added lines (those starting with "+")
    //   "removed" - scan removed lines (those starting with "-")
    //   "any"     - scan both directions (for signals where a deletion is equally user-facing,
    //               e.g. "this API surface changed", "this image version changed",
    //               "this TFM changed")
    // All directions skip the diff file headers "+++ b/..." and "--- a/...".
    //
    // Examples of lines these patterns must match:
    //   `+    private static readonly Option<string?> s_searchOption = new("--search")`
    //     -> cli_option_added (C# 9+ target-typed `new(...)`)
    //   `+    [Obsolete("Use AddBar instead.")]`
    //     -> obsolete_attribute_added
    //   `+    [Experimental("ASPIREPREVIEW001")]`
    //     -> experimental_attribute_added
    //   `+public sealed class FooBuilder`
    //     -> new_public_type
    //   `-        public static IResourceBuilder<FooResource> AddFoo(...) { throw null; }`
    //     (inside src/Aspire.Hosting.Foo/api/Aspire.Hosting.Foo.cs)
    //     -> breaking_api_removal
    //   `+    public const string Tag = "8.0";`  (inside *ContainerImageTags.cs)
    //     -> container_image_version_changed
    //   `-    public const string Tag = "8.0";`  (removal of a tag pin without a replacement
    //     line - also gates dashboard / image / TFM)
    //     -> container_image_version_changed
    //   `+    <TargetFramework>net10.0</TargetFramework>`
    //     -> target_framework_changed
    private static readonly IReadOnlyList<DiffTrigger> s_diffTriggers =
    [
        // New CLI option declaration. Covers:
        //   1. Classic explicit         `new Option<T>(...)`
        //   2. Target-typed             `Option<T> x = new(...)`
        //   3. Expression-bodied        `Option<T> M() => new(...)`
        // The second branch requires `\s+\w+` after `Option<...>` so generic nesting like
        // `IEnumerable<Option<T>>` does not match.
        new("cli_option_added", @"^src/Aspire\.Cli/.+\.cs$", "added",
            new Regex(@"(?:\bnew\s+Option<[^>]+>\s*\(|Option<[^>]+>\s+\w+(?:\s*=|\s*\([^)]*\)\s*=>)\s*new\s*\()", Options)),
        // Any non-blank line added or removed in dashboard API surface files. Endpoint removals
        // are equally user-facing - they break callers - so this trigger scans both directions.
        // (See https://github.com/microsoft/aspire/pull/16983 review.)
        new("dashboard_api_endpoint_changed", @"^src/Aspire\.Dashboard/(Api/.+\.cs|DashboardEndpointsBuilder\.cs)$", "any",
            new Regex(@"\S", Options)),
        // [Obsolete(...)] addition anywhere in src/. Tolerates either the shorthand attribute
        // name or the *Attribute form.
        new("obsolete_attribute_added", @"^src/.+\.cs$", "added",
            new Regex(@"\[Obsolete(?:Attribute)?\s*[\(\]]", Options)),
        // [Experimental(...)] addition - marks new preview / experimental APIs that users opt into.
        new("experimental_attribute_added", @"^src/.+\.cs$", "added",
            new Regex(@"\[Experimental(?:Attribute)?\s*[\(\]]", Options)),
        // New public type declaration in non-test source. Matches class / interface / struct /
        // record / record class / record struct / enum / delegate. Excludes paths under
        // *.Tests/, *.UnitTests/, *.IntegrationTests/ so internal test helpers don't trip it.
        new("new_public_type", @"^src/(?!.*\.Tests/)(?!.*\.UnitTests/)(?!.*\.IntegrationTests/).+\.cs$", "added",
            new Regex(
                @"^\s*public\s+(?:static\s+|sealed\s+|abstract\s+|partial\s+|readonly\s+|ref\s+|unsafe\s+|new\s+)*(?:class|interface|struct|record(?:\s+(?:class|struct))?|enum|delegate)\s+\w+",
                Options)),
        // Removed declaration line in an api/*.cs file. Because api/*.cs is append-only between
        // releases, a removed line that declares a public/protected member is a strong
        // breaking-change indicator. A whitespace-only reformat can also trip this - an
        // acceptable false positive under the inverted default.
        new("breaking_api_removal", @"^src/[^/]+/api/.+\.cs$", "removed",
            new Regex(@"^\s*(?:public|protected)\s+", Options)),
        // Tag / Image / Registry / Digest changes inside *ContainerImageTags.cs files. Scanned
        // in both directions so a pure removal of a pin (without an immediate added
        // replacement) still fires.
        // (See https://github.com/microsoft/aspire/pull/16983 review.)
        new("container_image_version_changed", @"^src/.+ContainerImageTags\.cs$", "any",
            new Regex(@"\b(?:Tag|Image|Registry|Digest)\s*=\s*""", Options)),
        // [DefaultValue(...)] anywhere in src/. Captures defaults declared via attribute even
        // when the file isn't named *Defaults.cs / *Constants.cs.
        new("default_value_attribute_changed", @"^src/.+\.cs$", "added",
            new Regex(@"\[DefaultValue(?:Attribute)?\s*\(", Options)),
        // TargetFramework / TargetFrameworks change in a src/ csproj. Moving an integration's
        // TFM affects which consumers can install it. Scanned in both directions so removing
        // the element (or a framework from a multi-target list) without an immediate added
        // replacement still fires.
        // (See https://github.com/microsoft/aspire/pull/16983 review.)
        new("target_framework_changed", @"^src/.+\.csproj$", "any",
            new Regex(@"<TargetFrameworks?>", Options)),
    ];

    // ============================================================
    // Group C: PR-body triggers
    // ============================================================
    // Author-supplied prose signals.
    //
    // Examples of bodies these match:
    //   "## User-facing usage\n```bash\naspire logs --search ..."
    //     -> pr_body_has_user_facing_section AND pr_body_has_cli_flag_mention
    //   "Breaking change: removes deprecated AddFoo overload."
    //     -> pr_body_has_breaking_change_marker AND pr_body_has_deprecation_marker
    //   "Fixes CVE-2026-12345 in the dashboard API."
    //     -> pr_body_has_security_marker
    private static readonly IReadOnlyList<(string Name, Regex Regex)> s_bodyTriggers =
    [
        // Common headers in PR bodies that signal user-facing intent.
        ("pr_body_has_user_facing_section", new Regex(
            @"(?im)^\s{0,3}#{1,6}\s*(user[-_ ]?facing|usage|how\s+to\s+use|breaking\s+change)\b", Options)),
        // Any long-form CLI flag mention (e.g. --search, --dashboard-url).
        ("pr_body_has_cli_flag_mention", new Regex(
            @"(?<![A-Za-z0-9])--[a-z][a-z0-9-]+\b", Options)),
        // The literal phrase "breaking change" anywhere in the body.
        ("pr_body_has_breaking_change_marker", new Regex(
            @"(?i)\bbreaking[\s\-]?change\b", Options)),
        // Security advisories: CVE-YYYY-N, GHSA-xxxx-xxxx-xxxx, or explicit "security fix" /
        // "security advisory" / "vulnerability" phrasing.
        ("pr_body_has_security_marker", new Regex(
            @"(?i)(\bCVE-\d{4}-\d+\b|\bGHSA(?:-[a-z0-9]{4,}){3}\b|\bsecurity\s+(?:fix|advisory|patch|issue|update|vulnerab\w+)\b|\bvulnerab\w+)",
            Options)),
        // Deprecation phrasing: `deprecat*`, `obsolet*`, or "<api> has been removed/sunset/retired".
        ("pr_body_has_deprecation_marker", new Regex(
            @"(?i)(\bdeprecat\w+|\bobsolet\w+|\b(?:api|method|class|property|option|flag|package|integration|attribute|extension)s?\s+(?:is|are|has\s+been|have\s+been|were|will\s+be|now)\s+(?:removed|sunset|retired)\b)",
            Options)),
    ];

    // ============================================================
    // Group D: PR-label triggers
    // ============================================================
    // Author/maintainer-curated labels are very signal-dense when set.
    // Examples of label names these match:
    //   "breaking-change" / "api: breaking" / "kind:breaking" -> pr_label_breaking_change
    //   "security" / "security/dashboard" / "kind: security"  -> pr_label_security
    private static readonly Regex s_securityLabel = new(@"(?i)(^|[\s\-_/:])security(\b|[\s\-_/:])", Options);

    private static readonly IReadOnlyList<(string Name, Func<string, bool> Matches)> s_labelTriggers =
    [
        ("pr_label_breaking_change", label => label.ToLowerInvariant().Contains("breaking", StringComparison.Ordinal)),
        ("pr_label_security", s_securityLabel.IsMatch),
    ];

    // ============================================================
    // Advisory: only_test_or_build_changes
    // ============================================================
    // True iff EVERY changed file falls in test/build/CI/playground/docs/agent buckets. Used only
    // by the prompt's Step 5 allowlist - it never forces docs_required and is deliberately
    // excluded from `triggered_signals`.
    private static readonly Regex s_onlyTestOrBuild = new(
        @"^(tests/|eng/|playground/|docs/|\.github/|\.agents/|\.editorconfig$|global\.json$|Directory\.(Build|Packages)\.props$|Directory\.Build\.targets$)",
        Options);

    // ============================================================
    // Exclusion: backport PRs
    // ============================================================
    // A backport PR ports an already-merged change onto a release branch. Its user-facing
    // documentation is authored against the original (forward) PR on the default branch, so a
    // backport must NEVER spawn its own aspire.dev docs PR - even when it carries user-facing
    // signals. Re-documenting a backport is pure noise: a duplicate draft PR a human has to close.
    //
    // This matters because the workflow runs on release/* merges as well as main (see `on:` in
    // pr-docs-check.md), so without this guard every merged backport would be analyzed and could
    // draft a redundant docs PR.
    //
    // We detect both the `/backport` bot's PRs (.github/workflows/backport.yml) and explicit or
    // manual backports, which follow the same conventions. The matched reason names are surfaced
    // in `exclusion_reasons` for the audit trail:
    //
    //   reason name              strength  example match
    //   -----------------------  --------  ----------------------------------------
    //   head_branch_is_backport  strong    head.ref = "backport/pr-1234-to-release/13.3"
    //   title_release_prefix     strong    title    = "[release/13.3] Fix the thing"
    //   body_backport_marker     strong    body     = "Backport of #1234 to release/13.3"
    //   backport_label           strong    labels   = ["backport"]  (exact, not substring)
    //   base_branch_is_release   weak      base.ref = "release/13.3"
    //
    // A STRONG marker is positive evidence that the PR is a port of an already-merged change, so
    // any one of them is sufficient to exclude. The `/backport` bot always sets all three of
    // head/title/body (see backport.yml: temp branch `backport/pr-<n>-to-<target>`, title
    // `[%target%] %title%`, body `Backport of #%n% to %target%`), so a real backport is always
    // caught.
    //
    // `base_branch_is_release` is WEAK and is NOT sufficient on its own: the workflow triggers on
    // `release/*` merges (see `on:`), so a release base also matches a direct release-only fix
    // authored straight against `release/*` - and that IS exactly the kind of user-facing change
    // this workflow exists to catch. Excluding on the base ref alone would silently skip docs for
    // it. We therefore only exclude when at least one strong marker is present; the release base
    // is still recorded alongside the strong markers when one fires, but never drives exclusion
    // by itself. (microsoft/aspire#18119 review.)
    private static readonly Regex s_backportBase = new(@"^release/", RegexOptions.IgnoreCase | Options);
    private static readonly Regex s_backportHead = new(@"^backport/", RegexOptions.IgnoreCase | Options);
    private static readonly Regex s_backportTitle = new(@"^\s*\[release/", RegexOptions.IgnoreCase | Options);

    // Anchor the body marker to the start of a line so ordinary prose like "we should backport
    // this later" does NOT trip it. The bot/explicit body starts with "Backport of #<N> to release/X.Y".
    private static readonly Regex s_backportBody = new(@"(?im)^\s*backport(?:ed|ing)?\s+of\s+#?\d+", Options);

    // Exact label names that mark a completed backport. Matched case-insensitively but as a WHOLE
    // label, never a substring: `backport_label` is a strong marker that excludes on its own, so
    // a future intent-to-port label such as `needs-backport` or `backport-candidate` - which flags
    // a *forward* PR that still needs documenting - must NOT be mistaken for a real backport.
    // (microsoft/aspire#18119 review.)
    private static readonly HashSet<string> s_backportLabels = new(["backport"], StringComparer.Ordinal);

    // Strong backport markers are positive evidence of a port; any one of them is sufficient to
    // exclude. `base_branch_is_release` is intentionally absent - it is a weak indicator that only
    // counts as supporting context, never on its own.
    private static readonly HashSet<string> s_strongBackportReasons = new(
        ["head_branch_is_backport", "title_release_prefix", "body_backport_marker", "backport_label"],
        StringComparer.Ordinal);

    // Meta signals that describe the change but must never gate doc generation:
    // `only_test_or_build_changes` is advisory; `is_backport` drives the exclusion.
    // Both are excluded from `triggered_signals`.
    private static readonly HashSet<string> s_nonGatingSignals = new(
        ["only_test_or_build_changes", "is_backport"],
        StringComparer.Ordinal);

    /// <summary>
    /// Returns the backport reasons that matched (empty means no markers). A non-empty list does
    /// not by itself mean the PR is excluded: <c>base_branch_is_release</c> can match a direct
    /// release-only fix, so exclusion requires at least one strong marker.
    /// </summary>
    public static List<string> DetectBackport(JsonNode? pr)
    {
        var reasons = new List<string>();
        if (s_backportBase.IsMatch(pr.Get("base").GetString("ref")))
        {
            reasons.Add("base_branch_is_release");
        }

        if (s_backportHead.IsMatch(pr.Get("head").GetString("ref")))
        {
            reasons.Add("head_branch_is_backport");
        }

        if (s_backportTitle.IsMatch(pr.GetString("title")))
        {
            reasons.Add("title_release_prefix");
        }

        if (s_backportBody.IsMatch(pr.GetString("body")))
        {
            reasons.Add("body_backport_marker");
        }

        if (Labels(pr).Any(label => s_backportLabels.Contains(label.Trim().ToLowerInvariant())))
        {
            reasons.Add("backport_label");
        }

        return reasons;
    }

    /// <summary>Computes the full signals.json document for a PR and its changed files.</summary>
    /// <param name="pr">The body of <c>GET /repos/microsoft/aspire/pulls/{N}</c>.</param>
    /// <param name="files">The paginated, flattened body of <c>GET .../files?per_page=100</c>.</param>
    public static JsonObject Compute(JsonNode? pr, IReadOnlyList<JsonNode?> files)
    {
        var body = pr.GetString("body");
        var labels = Labels(pr);

        var signals = new Dictionary<string, bool>(StringComparer.Ordinal);
        var evidence = new Dictionary<string, JsonArray>(StringComparer.Ordinal);

        void Record(string signal, string file, string hint)
        {
            if (!evidence.TryGetValue(signal, out var entries))
            {
                evidence[signal] = entries = [];
            }

            entries.Add(new JsonObject { ["file"] = file, ["hint"] = hint });
        }

        // ---- Group A: path triggers ----
        foreach (var trigger in s_pathTriggers)
        {
            signals.TryAdd(trigger.Name, false);
            foreach (var file in files)
            {
                var filename = file.GetString("filename");
                var status = file.GetString("status");
                if (trigger.StatusFilter == "added" && status != "added")
                {
                    continue;
                }

                // GitHub reports a rename with the destination in `filename` and the source in
                // `previous_filename` (status == "renamed"). Matching only `filename` misses
                // *outbound* renames - a watched file moved to an untracked path - which would
                // otherwise slip through as signal_count == 0 even though a status filter of
                // "any" is meant to include renames. Check the source path too so a generator
                // source relocated out of the watched tree still gates. Inbound renames are
                // already covered because the destination lands under `filename`.
                // See https://docs.github.com/rest/pulls/pulls#list-pull-requests-files
                List<string> candidates = [filename];
                if (status == "renamed")
                {
                    var previousFilename = file.GetString("previous_filename");
                    if (previousFilename.Length > 0)
                    {
                        candidates.Add(previousFilename);
                    }
                }

                foreach (var candidate in candidates)
                {
                    if (trigger.Path.IsMatch(candidate))
                    {
                        signals[trigger.Name] = true;
                        // Record the path that actually matched (the source for an outbound
                        // rename) so the evidence points at the watched file.
                        Record(trigger.Name, candidate, $"path matched {trigger.Path}");
                        break;
                    }
                }
            }
        }

        // ---- Group B: diff-content triggers ----
        //
        // The GitHub API omits the `patch` field for very large files. Silently skipping those
        // files is a false-negative risk under the "favor recall" policy: a path that matched a
        // diff trigger but whose patch wasn't available would never gate, even when the filename
        // strongly suggests a user-facing change. Record those skips as the global
        // `diff_scan_skipped_due_to_missing_patch` signal so the agent treats them as
        // conservative gating evidence.
        // (See https://github.com/microsoft/aspire/pull/16983 review.)
        signals.TryAdd("diff_scan_skipped_due_to_missing_patch", false);

        foreach (var trigger in s_diffTriggers)
        {
            signals.TryAdd(trigger.Name, false);
            foreach (var file in files)
            {
                var filename = file.GetString("filename");
                if (!trigger.Path.IsMatch(filename))
                {
                    continue;
                }

                var patch = file.GetString("patch");
                if (patch.Length == 0)
                {
                    signals["diff_scan_skipped_due_to_missing_patch"] = true;
                    Record(
                        "diff_scan_skipped_due_to_missing_patch",
                        filename,
                        $"would have scanned for {trigger.Name} (path matched {trigger.Path})");
                    continue;
                }

                foreach (var line in Text.SplitLines(patch))
                {
                    // Always skip the diff file headers "+++ b/path" and "--- a/path"; they would
                    // otherwise match many regexes spuriously, especially "any non-blank line".
                    if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var added = line.StartsWith('+');
                    var removed = line.StartsWith('-');
                    var inScope = trigger.Direction switch
                    {
                        "added" => added,
                        "removed" => removed,
                        "any" => added || removed,
                        _ => throw new InvalidOperationException(
                            $"Unknown direction '{trigger.Direction}' for signal '{trigger.Name}'."),
                    };
                    if (!inScope)
                    {
                        continue;
                    }

                    var content = line[1..];
                    if (trigger.Line.IsMatch(content))
                    {
                        signals[trigger.Name] = true;
                        // Keep the sign so a removed-line match is distinguishable from an
                        // added-line one in the audit trail.
                        Record(trigger.Name, filename, TrimHint($"{line[0]}{content}"));
                        // One match per file is enough evidence.
                        break;
                    }
                }
            }
        }

        // ---- Group C: PR-body triggers ----
        foreach (var (name, regex) in s_bodyTriggers)
        {
            var match = regex.Match(body);
            signals[name] = match.Success;
            if (match.Success)
            {
                // Capture a small surrounding window so the evidence helps a human auditor
                // understand why the regex matched.
                var hint = Text.Slice(body, match.Index - 20, match.Index + match.Length + 60)
                    .Replace('\n', ' ')
                    .Replace('\r', ' ');
                Record(name, "<pr-body>", TrimHint(hint));
            }
        }

        // ---- Group D: PR-label triggers ----
        foreach (var (name, matches) in s_labelTriggers)
        {
            var matchedLabels = labels.Where(matches).ToList();
            signals[name] = matchedLabels.Count > 0;
            if (matchedLabels.Count > 0)
            {
                Record(name, "<pr-labels>", TrimHint(string.Join(", ", matchedLabels)));
            }
        }

        // ---- Advisory: only_test_or_build_changes ----
        signals["only_test_or_build_changes"] = files.Count > 0
            && files.All(file => s_onlyTestOrBuild.IsMatch(file.GetString("filename")));

        // ---- Exclusion: backport PRs ----
        // A backport is documented via its forward PR, so it is hard-excluded below. Exclusion
        // requires at least one STRONG marker; a release base alone also matches a direct
        // release-only fix, so it never excludes by itself.
        var backportReasons = DetectBackport(pr);
        var excluded = backportReasons.Any(s_strongBackportReasons.Contains);
        signals["is_backport"] = excluded;

        // `only_test_or_build_changes` and `is_backport` are meta signals; keep them out of
        // triggered_signals so they can't be mistaken for gating signals.
        var gatingSignals = signals
            .Where(pair => pair.Value && !s_nonGatingSignals.Contains(pair.Key))
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        // A backport's docs are handled against its forward PR on the default branch, so never
        // recommend a separate docs PR for it, even when gating signals fired. The triggered
        // signals are still reported for the audit trail; the prompt's Step 5 exclusion branch
        // explains the skip and cites `exclusion_reasons`.
        var recommendation = !excluded && gatingSignals.Count > 0 ? "docs_required" : "docs_optional";

        var signalsObject = new JsonObject();
        foreach (var (name, value) in signals)
        {
            signalsObject[name] = value;
        }

        var evidenceObject = new JsonObject();
        foreach (var (name, entries) in evidence)
        {
            // Evidence is only emitted for triggered signals to keep the file small and to avoid
            // confusing the agent with empty arrays.
            if (signals.GetValueOrDefault(name))
            {
                evidenceObject[name] = entries;
            }
        }

        pr.Get("number").TryGetInteger(out var number);
        return (JsonObject)Json.SortKeys(new JsonObject
        {
            ["source_pr_number"] = number,
            ["triggered_signals"] = new JsonArray([.. gatingSignals.Select(name => (JsonNode)name)]),
            ["signal_count"] = gatingSignals.Count,
            ["recommendation"] = recommendation,
            // `excluded` overrides `recommendation`: when true the PR is out of scope for docs
            // generation (e.g. a backport) and the agent must skip.
            ["excluded"] = excluded,
            // Report all matched reasons when excluded (including the weak release base, as
            // supporting context); empty when a release base matched but no strong marker did,
            // since that PR is NOT excluded.
            ["exclusion_reasons"] = new JsonArray([.. (excluded ? backportReasons : []).Select(reason => (JsonNode)reason)]),
            ["signals"] = signalsObject,
            ["evidence"] = evidenceObject,
        })!;
    }

    private static List<string> Labels(JsonNode? pr)
        => [.. pr.GetArray("labels").Select(label => label.GetString("name"))];

    /// <summary>Trims a single-line evidence hint so signals.json stays readable.</summary>
    private static string TrimHint(string text, int limit = 200)
    {
        text = text.Trim();
        return text.Length > limit ? Text.Slice(text, 0, limit - 3) + "..." : text;
    }

    private sealed record PathTrigger(string Name, string StatusFilter, Regex Path)
    {
        public PathTrigger(string name, string statusFilter, string path)
            : this(name, statusFilter, new Regex(path, Options))
        {
        }
    }

    private sealed record DiffTrigger(string Name, Regex Path, string Direction, Regex Line)
    {
        public DiffTrigger(string name, string path, string direction, Regex line)
            : this(name, new Regex(path, Options), direction, line)
        {
        }
    }
}
