#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:package xunit.v3
#:ref ../signals.cs

using System.Text.Json.Nodes;
using Xunit;

namespace PrDocsCheck.Tests;

/// <summary>
/// Tests for the pr-docs-check <c>signals</c> command, which classifies a source PR and its
/// changed files into the gating signals the documentation agent reads from signals.json.
/// </summary>
public sealed class SignalsTests
{
    [Fact]
    public void NewCliCommandWithOptionAndResxRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Adds aspire logs --search flag."),
            ChangedFile(
                "src/Aspire.Cli/Commands/LogsCommand.cs",
                status: "added",
                patch: "@@ +0,0 @@\n+    private static readonly Option<string?> s_searchOption = new(\"--search\");\n"),
            ChangedFile(
                "src/Aspire.Cli/Resources/LogsCommandStrings.resx",
                patch: "@@ +0,0 @@\n+  <data name=\"SearchOptionDescription\" xml:space=\"preserve\">\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "cli_command_added"));
        Assert.True(Signal(result, "cli_command_file_changed"));
        Assert.True(Signal(result, "cli_resource_strings_changed"));
        Assert.True(Signal(result, "cli_option_added"));
        Assert.True(Signal(result, "pr_body_has_cli_flag_mention"));
    }

    [Fact]
    public void ContainerImageTagBumpRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Bumps Redis image to 8.0."),
            ChangedFile(
                "src/Aspire.Hosting.Redis/RedisContainerImageTags.cs",
                patch: "@@ +0,0 @@\n-    public const string Tag = \"7.4\";\n+    public const string Tag = \"8.0\";\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "container_image_tags_file_changed"));
        Assert.True(Signal(result, "container_image_version_changed"));
    }

    [Fact]
    public void NewHostingIntegrationPackageRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Adds Aspire.Hosting.Foo."),
            ChangedFile("src/Aspire.Hosting.Foo/Aspire.Hosting.Foo.csproj", status: "added", patch: "@@ +0,0 @@\n+<Project>\n"),
            ChangedFile("src/Aspire.Hosting.Foo/README.md", status: "added", patch: "@@ +0,0 @@\n+# Foo\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "new_package_added"));
        Assert.True(Signal(result, "new_hosting_integration_project"));
        Assert.True(Signal(result, "integration_readme_changed"));
    }

    [Fact]
    public void PublicApiChangeWithObsoleteAttributeRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Marks AddFoo overload as obsolete; users should use AddFoo2."),
            ChangedFile(
                "src/Aspire.Hosting/api/Aspire.Hosting.cs",
                patch: "@@ +0,0 @@\n"
                    + "-        public static IResourceBuilder<FooResource> AddFoo(this IDistributedApplicationBuilder builder) { throw null; }\n"
                    + "+        [Obsolete(\"Use AddFoo2 instead.\")]\n"
                    + "+        public static IResourceBuilder<FooResource> AddFoo(this IDistributedApplicationBuilder builder) { throw null; }\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "public_api_surface_file_changed"));
        Assert.True(Signal(result, "obsolete_attribute_added"));
        Assert.True(Signal(result, "breaking_api_removal"));
        Assert.True(Signal(result, "pr_body_has_deprecation_marker"));
    }

    [Fact]
    public void SecurityFixWithSecurityLabelRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Fixes CVE-2026-12345 in dashboard auth.", labels: ["security", "area-dashboard"]),
            ChangedFile(
                "src/Aspire.Dashboard/Api/AuthEndpoints.cs",
                patch: "@@ +0,0 @@\n+        if (Request.IsAuthenticated())\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "dashboard_api_endpoint_changed"));
        Assert.True(Signal(result, "pr_body_has_security_marker"));
        Assert.True(Signal(result, "pr_label_security"));
    }

    [Fact]
    public void AnalyzerAndDiagnosticsCatalogRequireDocs()
    {
        var result = Compute(
            Pr(body: "Adds new analyzer ASPIRE001 for invalid resource names."),
            ChangedFile(
                "src/Aspire.Hosting.Analyzers/InvalidResourceNameAnalyzer.cs",
                status: "added",
                patch: "@@ +0,0 @@\n+public sealed class InvalidResourceNameAnalyzer : DiagnosticAnalyzer { }\n"),
            ChangedFile("docs/list-of-diagnostics.md", patch: "@@ +0,0 @@\n+| ASPIRE001 | Invalid resource name |\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "analyzer_source_changed"));
        Assert.True(Signal(result, "diagnostic_documentation_changed"));
        Assert.True(Signal(result, "new_public_type"));
    }

    [Fact]
    public void TestOnlyChangeIsOptional()
    {
        var result = Compute(
            Pr(body: "Adds a flaky test fix."),
            ChangedFile("tests/Aspire.Hosting.Tests/Foo.cs", patch: "@@ +0,0 @@\n+        Assert.True(true);\n"));

        Assert.Equal("docs_optional", Recommendation(result));
        Assert.True(Signal(result, "only_test_or_build_changes"));
    }

    [Fact]
    public void BuildConfigOnlyChangeIsOptional()
    {
        var result = Compute(
            Pr(body: "Updates SDK pin."),
            ChangedFile(
                "global.json",
                patch: "@@ +0,0 @@\n-    \"version\": \"10.0.100-rc.1\"\n+    \"version\": \"10.0.100-rc.2\"\n"));

        Assert.Equal("docs_optional", Recommendation(result));
        Assert.True(Signal(result, "only_test_or_build_changes"));
    }

    [Fact]
    public void BreakingChangeLabelAndApiRemovalRequireDocs()
    {
        var result = Compute(
            Pr(body: "Removes deprecated AddFoo overload.", labels: ["kind/breaking-change"]),
            ChangedFile(
                "src/Aspire.Hosting/api/Aspire.Hosting.cs",
                patch: "@@ +0,0 @@\n-        public static IResourceBuilder<FooResource> AddFoo(this IDistributedApplicationBuilder builder) { throw null; }\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "public_api_surface_file_changed"));
        Assert.True(Signal(result, "breaking_api_removal"));
        Assert.True(Signal(result, "pr_label_breaking_change"));
    }

    [Fact]
    public void ProjectTemplateChangeRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Adds aspire-mcp template."),
            ChangedFile(
                "src/Aspire.ProjectTemplates/templates/aspire-mcp/Program.cs",
                status: "added",
                patch: "@@ +0,0 @@\n+Console.WriteLine(\"hi\");\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "project_template_changed"));
    }

    [Fact]
    public void DefaultsFileChangeRequiresDocs()
    {
        var result = Compute(
            Pr(body: "Adjusts default startup timeout."),
            ChangedFile(
                "src/Aspire.Hosting/ApplicationModel/KnownDefaults.cs",
                patch: "@@ +0,0 @@\n-    public const int StartupTimeoutSeconds = 30;\n+    public const int StartupTimeoutSeconds = 60;\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "defaults_or_constants_file_changed"));
    }

    [Fact]
    public void PolyglotCodeGeneratorChangeRequiresDocs()
    {
        // Reproduces microsoft/aspire#18698: the Go generator flattened a single optional
        // `options` DTO, changing the generated Go method signature while the RPC payload stayed
        // byte-identical. Only an area label was present, so body, diff, and label signals stayed
        // silent; the path signal is the sole rescue. The shared helper is `internal`, so
        // `new_public_type` must not fire.
        var result = Compute(
            Pr(
                body: "Flatten the single optional options DTO in the Go generator. "
                    + "The RPC payload is unchanged — byte-identical to the previous wrapped form.",
                labels: ["area-integrations"]),
            ChangedFile(
                "src/Aspire.Hosting.CodeGeneration.Go/AtsGoCodeGenerator.cs",
                patch: "@@ +0,0 @@\n+        // emit the DTO type directly\n"),
            ChangedFile(
                "src/Shared/CodeGeneration/AtsOptionsFlattening.cs",
                status: "added",
                patch: "@@ +0,0 @@\n+internal static class AtsOptionsFlattening { }\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.Equal(["polyglot_code_generator_changed"], TriggeredSignals(result));
        Assert.False(Signal(result, "pr_label_breaking_change"));
        Assert.False(Signal(result, "pr_body_has_breaking_change_marker"));
        Assert.False(Signal(result, "new_public_type"));
    }

    [Fact]
    public void TypeScriptGeneratorChangeAlsoFires()
    {
        var result = Compute(
            Pr(body: "Tweak TypeScript emitter output shape."),
            ChangedFile(
                "src/Aspire.Hosting.CodeGeneration.TypeScript/AtsTypeScriptCodeGenerator.cs",
                patch: "@@ +0,0 @@\n+        // change the emitted call shape\n"));

        Assert.Equal("docs_required", Recommendation(result));
        Assert.True(Signal(result, "polyglot_code_generator_changed"));
    }

    [Fact]
    public void OutboundRenameOfGeneratorFileStillFires()
    {
        // GitHub reports a rename with the destination in `filename` and the source in
        // `previous_filename`. The destination is deliberately outside every watched path, so the
        // source-path match must be the sole trigger and its evidence must cite the source path.
        const string source = "src/Aspire.Hosting.CodeGeneration.Go/AtsGoCodeGenerator.cs";
        var result = Compute(
            Pr(body: "Relocate the Go generator entry point."),
            ChangedFile("eng/codegen/AtsGoCodeGenerator.cs", status: "renamed", previousFilename: source));

        Assert.True(Signal(result, "polyglot_code_generator_changed"));
        Assert.Equal(["polyglot_code_generator_changed"], TriggeredSignals(result));
        Assert.Equal("docs_required", Recommendation(result));
        Assert.Equal(source, Evidence(result, "polyglot_code_generator_changed")[0]!["file"]!.GetValue<string>());
    }

    [Fact]
    public void DashboardEndpointRemovalOnlyFires()
    {
        // Diff-content signals that mean "something changed" must also fire on pure deletions.
        // See https://github.com/microsoft/aspire/pull/16983.
        var result = Compute(
            Pr(body: "Removes the deprecated /api/legacy endpoint."),
            ChangedFile(
                "src/Aspire.Dashboard/DashboardEndpointsBuilder.cs",
                patch: "@@ +0,0 @@\n-        app.MapGet(\"/api/legacy\", ctx => ...);\n"));

        Assert.True(Signal(result, "dashboard_api_endpoint_changed"));
        Assert.Equal("docs_required", Recommendation(result));
        var hint = Evidence(result, "dashboard_api_endpoint_changed")[0]!["hint"]!.GetValue<string>();
        Assert.StartsWith("-", hint, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerImageTagRemovalOnlyFires()
    {
        var result = Compute(
            Pr(body: "Removes obsolete Redis tag pin."),
            ChangedFile(
                "src/Aspire.Hosting.Redis/RedisContainerImageTags.cs",
                patch: "@@ +0,0 @@\n-    public const string Tag = \"7.4\";\n"));

        Assert.True(Signal(result, "container_image_version_changed"));
        Assert.Equal("docs_required", Recommendation(result));
    }

    [Fact]
    public void TargetFrameworkRemovalOnlyFires()
    {
        var result = Compute(
            Pr(body: "Drops net9.0 from multi-target."),
            ChangedFile(
                "src/Aspire.Hosting.Foo/Aspire.Hosting.Foo.csproj",
                patch: "@@ +0,0 @@\n-    <TargetFrameworks>net9.0;net10.0</TargetFrameworks>\n"));

        Assert.True(Signal(result, "target_framework_changed"));
        Assert.Equal("docs_required", Recommendation(result));
    }

    [Fact]
    public void MissingPatchForDiffTriggerPathEmitsSignal()
    {
        // GitHub omits `patch` for very large files. A C# file under src/ would normally be
        // scanned for several diff triggers, so a missing patch must conservatively gate.
        var result = Compute(
            Pr(body: "Big refactor; diff too large to render."),
            ChangedFile("src/Aspire.Hosting/SomeHugeFile.cs"));

        Assert.True(Signal(result, "diff_scan_skipped_due_to_missing_patch"));
        Assert.Equal("docs_required", Recommendation(result));
        Assert.Contains(
            Evidence(result, "diff_scan_skipped_due_to_missing_patch"),
            entry => entry!["file"]!.GetValue<string>() == "src/Aspire.Hosting/SomeHugeFile.cs");
    }

    [Fact]
    public void MissingPatchForNonMatchingPathDoesNotEmitSignal()
    {
        var result = Compute(
            Pr(body: "Renames a large test file."),
            ChangedFile("tests/Aspire.Hosting.Tests/HugeTest.cs"));

        Assert.False(Signal(result, "diff_scan_skipped_due_to_missing_patch"));
        Assert.Equal("docs_optional", Recommendation(result));
    }

    [Fact]
    public void BaseCommandIsExcludedFromCliCommandAdded()
    {
        var result = Compute(Pr(), ChangedFile("src/Aspire.Cli/Commands/BaseCommand.cs", status: "added"));

        Assert.False(Signal(result, "cli_command_added"));
    }

    [Fact]
    public void TestCsprojDoesNotTriggerNewPackageAdded()
    {
        // `new_package_added` is scoped to src/, so a new test project must not gate.
        var result = Compute(Pr(), ChangedFile("tests/Aspire.Foo.Tests/Aspire.Foo.Tests.csproj", status: "added"));

        Assert.False(Signal(result, "new_package_added"));
        Assert.Equal("docs_optional", Recommendation(result));
    }

    [Fact]
    public void CodegenTestsAndFixturesDoNotTriggerPolyglotSignal()
    {
        var result = Compute(
            Pr(),
            ChangedFile("tests/Aspire.Hosting.CodeGeneration.Go.Tests/AtsGoCodeGeneratorTests.cs"),
            ChangedFile("tests/PolyglotAppHosts/Aspire.Hosting/Go/apphost.go"));

        Assert.False(Signal(result, "polyglot_code_generator_changed"));
        Assert.Equal("docs_optional", Recommendation(result));
    }

    [Fact]
    public void EmptyInputIsDocsOptional()
    {
        var result = Compute(Pr());

        Assert.Equal("docs_optional", Recommendation(result));
        Assert.Equal(0, result["signal_count"]!.GetValue<int>());
        Assert.Empty(TriggeredSignals(result));
        // Not vacuously true when there are no files.
        Assert.False(Signal(result, "only_test_or_build_changes"));
    }

    [Fact]
    public void TriggeredSignalsAreSortedAndExcludeAdvisory()
    {
        var result = Compute(
            Pr(body: "Breaking change: removes the legacy /api/legacy endpoint.", labels: ["breaking-change"]),
            ChangedFile(
                "src/Aspire.Dashboard/DashboardEndpointsBuilder.cs",
                patch: "@@ +0,0 @@\n-        app.MapGet(\"/api/legacy\", ...);\n"));

        var triggered = TriggeredSignals(result);
        Assert.Equal(triggered.Order(StringComparer.Ordinal), triggered);
        Assert.DoesNotContain("only_test_or_build_changes", triggered);
        Assert.Equal(triggered.Count, result["signal_count"]!.GetValue<int>());
    }

    [Fact]
    public void ReleaseBaseBranchAloneIsNotExcluded()
    {
        // A direct release-only fix has the same base ref as a backport, so the weak reason is
        // detected but must not drive exclusion.
        var pr = BackportPr(baseRef: "release/13.3");
        var result = Compute(pr);

        Assert.False(Excluded(result));
        Assert.False(Signal(result, "is_backport"));
        Assert.Empty(ExclusionReasons(result));
        Assert.Contains("base_branch_is_release", Signals.DetectBackport(pr));
    }

    [Fact]
    public void ReleaseBaseWithUserFacingSignalIsAnalyzed()
    {
        var result = Compute(
            BackportPr(baseRef: "release/13.3", headRef: "fix/hotfix-thing", title: "Fix the thing on release"),
            ChangedFile(
                "src/Aspire.Hosting/api/Aspire.Hosting.cs",
                patch: "@@ +1,1 @@\n+public static IResourceBuilder<T> WithThing<T>(...)\n"));

        Assert.False(Excluded(result));
        Assert.Equal("docs_required", Recommendation(result));
        Assert.Contains("public_api_surface_file_changed", TriggeredSignals(result));
    }

    [Fact]
    public void BackportHeadBranchIsExcluded()
    {
        var result = Compute(BackportPr(headRef: "backport/pr-1234-to-release/13.3"));

        Assert.True(Excluded(result));
        Assert.Contains("head_branch_is_backport", ExclusionReasons(result));
    }

    [Fact]
    public void ReleaseTitlePrefixIsExcluded()
    {
        var result = Compute(BackportPr(title: "[release/13.3] Fix the thing"));

        Assert.True(Excluded(result));
        Assert.Contains("title_release_prefix", ExclusionReasons(result));
    }

    [Fact]
    public void BodyBackportMarkerIsExcluded()
    {
        var result = Compute(BackportPr(body: "Backport of #1234 to release/13.3\n\nDetails..."));

        Assert.True(Excluded(result));
        Assert.Contains("body_backport_marker", ExclusionReasons(result));
    }

    [Fact]
    public void BackportLabelIsExcluded()
    {
        var result = Compute(BackportPr(labels: ["area-engineering", "backport"]));

        Assert.True(Excluded(result));
        Assert.Contains("backport_label", ExclusionReasons(result));
    }

    [Fact]
    public void NeedsBackportLabelIsNotExcluded()
    {
        // `backport_label` matches the whole label: `needs-backport` flags a forward PR that
        // still needs documenting.
        var pr = BackportPr(labels: ["area-dashboard", "needs-backport"]);
        var result = Compute(pr);

        Assert.False(Excluded(result));
        Assert.False(Signal(result, "is_backport"));
        Assert.Empty(Signals.DetectBackport(pr));
    }

    [Fact]
    public void ReleaseBaseWithStrongMarkerRecordsBaseReason()
    {
        var result = Compute(BackportPr(baseRef: "release/13.3", headRef: "backport/pr-1234-to-release/13.3"));

        Assert.True(Excluded(result));
        Assert.Contains("base_branch_is_release", ExclusionReasons(result));
        Assert.Contains("head_branch_is_backport", ExclusionReasons(result));
    }

    [Fact]
    public void ExclusionOverridesGatingSignals()
    {
        var result = Compute(
            BackportPr(baseRef: "release/13.3", title: "[release/13.3] Add a public extension method"),
            ChangedFile(
                "src/Aspire.Hosting/api/Aspire.Hosting.cs",
                patch: "@@ +1,1 @@\n+public static IResourceBuilder<T> WithThing<T>(...)\n"));

        Assert.True(Excluded(result));
        Assert.Equal("docs_optional", Recommendation(result));
        // The gating signal is still reported for the audit trail, but is_backport never gates.
        Assert.Equal(["public_api_surface_file_changed"], TriggeredSignals(result));
    }

    [Fact]
    public void MultipleExclusionReasonsAreAllRecorded()
    {
        var result = Compute(BackportPr(
            baseRef: "release/13.3",
            headRef: "backport/pr-1234-to-release/13.3",
            title: "[release/13.3] Fix the thing",
            body: "Backport of #1234 to release/13.3",
            labels: ["backport"]));

        Assert.Equal(
            ["backport_label", "base_branch_is_release", "body_backport_marker", "head_branch_is_backport", "title_release_prefix"],
            ExclusionReasons(result).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void NormalMainPrIsNotExcluded()
    {
        var result = Compute(BackportPr(
            baseRef: "main",
            headRef: "feature/add-widget",
            title: "Add a widget",
            body: "This adds a widget. We might backport it later.",
            labels: ["area-dashboard"]));

        Assert.False(Excluded(result));
        Assert.Empty(ExclusionReasons(result));
        Assert.False(Signal(result, "is_backport"));
    }

    [Fact]
    public void MissingBaseHeadAndTitleDefaultToNotBackport()
    {
        var result = Compute(Pr());

        Assert.False(Excluded(result));
        Assert.Empty(ExclusionReasons(result));
    }

    [Fact]
    public void DetectBackportReturnsEmptyForPlainPr()
    {
        Assert.Empty(Signals.DetectBackport(Pr()));
    }

    private static JsonObject Compute(JsonObject pr, params JsonObject[] files) => Signals.Compute(pr, files);

    private static JsonObject Pr(string body = "", string[]? labels = null, long number = 1) => new()
    {
        ["number"] = number,
        ["body"] = body,
        ["labels"] = Labels(labels),
    };

    private static JsonObject BackportPr(
        string? baseRef = null,
        string? headRef = null,
        string? title = null,
        string body = "",
        string[]? labels = null)
    {
        var pr = new JsonObject
        {
            ["number"] = 42,
            ["body"] = body,
            ["labels"] = Labels(labels),
        };
        if (baseRef is not null)
        {
            pr["base"] = new JsonObject { ["ref"] = baseRef };
        }

        if (headRef is not null)
        {
            pr["head"] = new JsonObject { ["ref"] = headRef };
        }

        if (title is not null)
        {
            pr["title"] = title;
        }

        return pr;
    }

    private static JsonArray Labels(string[]? labels)
        => new([.. (labels ?? []).Select(label => (JsonNode)new JsonObject { ["name"] = label })]);

    /// <summary>Builds a PR files entry; a null <paramref name="patch"/> models GitHub omitting it.</summary>
    private static JsonObject ChangedFile(string filename, string status = "modified", string? patch = null, string? previousFilename = null)
    {
        var file = new JsonObject { ["filename"] = filename, ["status"] = status };
        if (patch is not null)
        {
            file["patch"] = patch;
        }

        if (previousFilename is not null)
        {
            file["previous_filename"] = previousFilename;
        }

        return file;
    }

    private static string Recommendation(JsonObject result) => result["recommendation"]!.GetValue<string>();

    private static bool Signal(JsonObject result, string name) => result["signals"]![name]!.GetValue<bool>();

    private static bool Excluded(JsonObject result) => result["excluded"]!.GetValue<bool>();

    private static JsonArray Evidence(JsonObject result, string name) => result["evidence"]![name]!.AsArray();

    private static List<string> TriggeredSignals(JsonObject result) => Strings(result["triggered_signals"]);

    private static List<string> ExclusionReasons(JsonObject result) => Strings(result["exclusion_reasons"]);

    private static List<string> Strings(JsonNode? array) => [.. array!.AsArray().Select(item => item!.GetValue<string>())];
}
