// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Configuration;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Projects;

/// <summary>
/// Default implementation of <see cref="ILanguageDiscovery"/>.
/// Maps language identifiers to their NuGet packages and detection patterns.
/// </summary>
/// <remarks>
/// This implementation provides a static list of supported languages.
/// Experimental languages (Python, Java, Rust) are filtered based on per-language feature flags.
/// </remarks>
internal sealed class DefaultLanguageDiscovery(IFeatures features) : ILanguageDiscovery
{
    /// <summary>
    /// Every supported language, including the ones whose feature flag is off.
    /// </summary>
    internal static IReadOnlyList<LanguageInfo> AllLanguages => s_allLanguages;

    // A language lists DefaultHostingPackages only when its hosting package ships stable. A package marked
    // SuppressFinalPackageVersion publishes only X.Y.Z-preview.* versions, which never satisfy the stable
    // CLI version X.Y.Z that the scaffolder pins, so restoring it would fail.
    private static readonly LanguageInfo[] s_allLanguages =
    [
        // C# AppHosts reference their hosting packages as `#:package` directives in apphost.cs (or as
        // PackageReference items in a project), never in aspire.config.json, so it gets no default packages
        // here. Its defaults come from CliTemplateFactory.GetCSharpAppHostDirectives, which `aspire new`
        // and `aspire init` share.
        new LanguageInfo(
            LanguageId: new LanguageId(KnownLanguageId.CSharp),
            DisplayName: KnownLanguageId.CSharpDisplayName,
            PackageName: "", // C# doesn't need a code generation package
            DetectionPatterns: ["*.csproj", "*.fsproj", "*.vbproj", "apphost.cs"],
            CodeGenerator: "", // C# doesn't use code generation
            AppHostFileName: null), // C# uses .csproj
        new LanguageInfo(
            LanguageId: new LanguageId("typescript/nodejs"),
            DisplayName: "TypeScript (Node.js)",
            PackageName: "Aspire.Hosting.CodeGeneration.TypeScript",
            DetectionPatterns: ["apphost.mts", "apphost.ts"],
            CodeGenerator: "TypeScript", // Matches ICodeGenerator.Language
            AppHostFileName: "apphost.mts")
        {
            DefaultHostingPackages = ["Aspire.Hosting.JavaScript"]
        },
        new LanguageInfo(
            LanguageId: new LanguageId(KnownLanguageId.Python),
            DisplayName: KnownLanguageId.PythonDisplayName,
            PackageName: "Aspire.Hosting.CodeGeneration.Python",
            DetectionPatterns: ["apphost.py"],
            CodeGenerator: "Python",
            AppHostFileName: "apphost.py",
            IsExperimental: true)
        {
            DefaultHostingPackages = ["Aspire.Hosting.Python"]
        },
        new LanguageInfo(
            LanguageId: new LanguageId(KnownLanguageId.Go),
            DisplayName: KnownLanguageId.GoDisplayName,
            PackageName: "Aspire.Hosting.CodeGeneration.Go",
            DetectionPatterns: ["apphost.go"],
            CodeGenerator: "Go",
            AppHostFileName: "apphost.go")
        {
            DefaultHostingPackages = ["Aspire.Hosting.Go"]
        },
        new LanguageInfo(
            LanguageId: new LanguageId(KnownLanguageId.Java),
            DisplayName: KnownLanguageId.JavaDisplayName,
            PackageName: "Aspire.Hosting.CodeGeneration.Java",
            DetectionPatterns: ["AppHost.java"],
            CodeGenerator: "Java",
            AppHostFileName: "AppHost.java",
            IsExperimental: true,
            PreserveUnchangedGeneratedFiles: true),
        new LanguageInfo(
            LanguageId: new LanguageId(KnownLanguageId.Rust),
            DisplayName: KnownLanguageId.RustDisplayName,
            PackageName: "Aspire.Hosting.CodeGeneration.Rust",
            DetectionPatterns: ["apphost.rs"],
            CodeGenerator: "Rust",
            AppHostFileName: "apphost.rs",
            IsExperimental: true),
    ];

    private static readonly Dictionary<string, string> s_experimentalFeatureFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        [KnownLanguageId.Python] = KnownFeatures.ExperimentalPolyglotPython,
        [KnownLanguageId.Java] = KnownFeatures.ExperimentalPolyglotJava,
        [KnownLanguageId.Rust] = KnownFeatures.ExperimentalPolyglotRust,
    };

    /// <inheritdoc />
    public Task<IEnumerable<LanguageInfo>> GetAvailableLanguagesAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(s_allLanguages.Where(IsLanguageEnabled));
    }

    /// <inheritdoc />
    public Task<string?> GetPackageForLanguageAsync(LanguageId languageId, CancellationToken cancellationToken = default)
    {
        var language = s_allLanguages.FirstOrDefault(l =>
            string.Equals(l.LanguageId.Value, languageId.Value, StringComparison.OrdinalIgnoreCase));

        return Task.FromResult(language?.PackageName);
    }

    /// <inheritdoc />
    public Task<LanguageId?> DetectLanguageAsync(DirectoryInfo directory, CancellationToken cancellationToken = default)
    {
        foreach (var language in s_allLanguages.Where(IsLanguageEnabled))
        {
            // Flat scan — only checks the immediate directory using
            // Directory.EnumerateFiles so glob patterns like *.csproj work.
            var match = FileSystemHelper.FindFirstFile(
                directory.FullName,
                recurseLimit: 0,
                language.DetectionPatterns);

            if (match is not null)
            {
                return Task.FromResult<LanguageId?>(language.LanguageId);
            }
        }

        return Task.FromResult<LanguageId?>(null);
    }

    /// <inheritdoc />
    public Task<LanguageId?> DetectLanguageRecursiveAsync(DirectoryInfo directory, CancellationToken cancellationToken = default)
    {
        foreach (var language in s_allLanguages.Where(IsLanguageEnabled))
        {
            if (language.FindInDirectory(directory.FullName) is not null)
            {
                return Task.FromResult<LanguageId?>(language.LanguageId);
            }
        }

        return Task.FromResult<LanguageId?>(null);
    }

    /// <inheritdoc />
    public LanguageInfo? GetLanguageById(LanguageId languageId)
    {
        // First try exact match
        var match = s_allLanguages.FirstOrDefault(l =>
            string.Equals(l.LanguageId.Value, languageId.Value, StringComparison.OrdinalIgnoreCase));

        // Try alias match (e.g., "typescript" -> "typescript/nodejs")
        match ??= languageId.Value switch
        {
            KnownLanguageId.TypeScriptAlias => s_allLanguages.FirstOrDefault(l =>
                string.Equals(l.LanguageId.Value, KnownLanguageId.TypeScript, StringComparison.OrdinalIgnoreCase)),
            _ => null
        };

        if (match is not null && !IsLanguageEnabled(match))
        {
            return null;
        }

        return match;
    }

    /// <inheritdoc />
    public LanguageInfo? GetLanguageByFile(FileInfo file)
    {
        var match = s_allLanguages.FirstOrDefault(l => l.MatchesFile(file.Name));

        if (match is not null && !IsLanguageEnabled(match))
        {
            return null;
        }

        return match;
    }

    /// <summary>
    /// Gets the feature flag that enables an experimental language, or <see langword="null"/> when the
    /// language isn't experimental.
    /// </summary>
    internal static string? GetExperimentalFeatureFlag(string languageId)
        => s_experimentalFeatureFlags.GetValueOrDefault(languageId);

    private bool IsLanguageEnabled(LanguageInfo language)
    {
        if (!language.IsExperimental)
        {
            return true;
        }

        if (s_experimentalFeatureFlags.TryGetValue(language.LanguageId.Value, out var featureFlag))
        {
            return features.IsFeatureEnabled(featureFlag, false);
        }

        return true;
    }
}
