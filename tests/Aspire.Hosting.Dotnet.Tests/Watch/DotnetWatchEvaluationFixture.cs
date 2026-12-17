// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text.Json;
using Aspire.Hosting.Dotnet.Watch;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

/// <summary>
/// A workspace of fixture projects, pinned to one test SDK, and an evaluator that runs the evaluation adapter from the
/// .NET watch layout that this test assembly records (see the project file). Fixture projects are evaluated, never
/// restored or built.
/// </summary>
internal sealed class DotnetWatchEvaluationFixture : IDisposable
{
    private readonly TemporaryWorkspace _workspace;

    private DotnetWatchEvaluationFixture(ITestOutputHelper output, TestSdk sdk)
    {
        _workspace = TemporaryWorkspace.Create(output);
        Sdk = sdk;
        Output = output;

        // Temporary folders are symbolic links on macOS (/var -> /private/var); evaluated graphs identify projects by their
        // physical paths.
        Path = DotnetWatchProjectGraph.Normalize(_workspace.Path);

        // Nothing above the workspace applies to its projects, and the NuGet SDK resolver can only use the global packages
        // folder: no fixture downloads anything.
        Write("Directory.Build.props", "<Project />");
        Write("Directory.Build.targets", "<Project />");
        Write("Directory.Packages.props", "<Project />");
        Write("NuGet.config", """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
              </packageSources>
            </configuration>
            """);
        PinSdk(Path, sdk.Version);
        output.WriteLine($"Evaluation fixture: SDK {sdk.Version} in '{sdk.DotnetRoot}'.");
    }

    /// <summary>
    /// Gets the SDK that the workspace selects.
    /// </summary>
    public TestSdk Sdk { get; }

    public ITestOutputHelper Output { get; }

    /// <summary>
    /// Gets the normalized workspace path.
    /// </summary>
    public string Path { get; }

    public string SdkDirectory => DotnetWatchProjectGraph.Normalize(Sdk.SdkDirectory);

    public string DotnetExecutablePath => DotnetWatchProjectGraph.Normalize(Sdk.DotnetExecutablePath);

    /// <summary>
    /// Gets an evaluator that runs the adapter of the .NET watch layout that Aspire.Hosting.Dotnet created at build time.
    /// </summary>
    public DotnetWatchProjectEvaluator Evaluator { get; } =
        new(DotnetWatchToolResolver.GetWatchHostDirectory(typeof(DotnetWatchEvaluationFixture).Assembly));

    /// <summary>
    /// Gets the variables of this process that evaluations do not inherit: the MSBuild locations that `dotnet test` gives
    /// the test process point at the repository's SDK, not at the fixture's.
    /// </summary>
    public static IReadOnlyList<string> RemovedEnvironmentVariables { get; } =
    [
        .. Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(static name =>
            name.StartsWith("MSBuild", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("DOTNET_HOST_PATH", StringComparison.OrdinalIgnoreCase)),
    ];

    /// <summary>
    /// Creates a fixture with the test SDK of <paramref name="sdkMajor"/>; skips the test when it is missing (fails on
    /// GitHub Actions).
    /// </summary>
    public static DotnetWatchEvaluationFixture Create(ITestOutputHelper output, int sdkMajor) => new(output, TestSdkLocator.Require(sdkMajor));

    public static DotnetWatchEvaluationFixture Create(ITestOutputHelper output, TestSdk sdk) => new(output, sdk);

    public string Write(string relativePath, string content)
    {
        var path = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return DotnetWatchProjectGraph.Normalize(path);
    }

    /// <summary>
    /// Writes <c>&lt;name&gt;/&lt;name&gt;.csproj</c>. Projects target net10.0 for every SDK major, so the same expectations
    /// hold for each.
    /// </summary>
    public string Project(string name, string content = "", string sdk = "Microsoft.NET.Sdk", string targetFramework = "<TargetFramework>net10.0</TargetFramework>") =>
        Write(System.IO.Path.Combine(name, name + ".csproj"), $$"""
            <Project Sdk="{{sdk}}">
              <PropertyGroup>
                {{targetFramework}}
                <OutputType>Exe</OutputType>
              </PropertyGroup>
              {{content}}
            </Project>
            """);

    /// <summary>
    /// Writes a <c>global.json</c> into <paramref name="directory"/> that selects exactly <paramref name="version"/>, also
    /// from the installations in <paramref name="sdkRoots"/>.
    /// </summary>
    public static void PinSdk(string directory, string version, params string[] sdkRoots)
    {
        Directory.CreateDirectory(directory);
        var sdk = new Dictionary<string, object> { ["version"] = version, ["rollForward"] = "disable", ["allowPrerelease"] = true };
        if (sdkRoots.Length > 0)
        {
            sdk["paths"] = sdkRoots.Append("$host$").ToArray();
        }

        File.WriteAllText(System.IO.Path.Combine(directory, "global.json"), JsonSerializer.Serialize(new { sdk }));
    }

    public DotnetWatchEvaluationRequest CreateRequest(
        DotnetWatchEvaluationContext context,
        IReadOnlyList<string> roots,
        string? configuration = null,
        IReadOnlyDictionary<string, string>? properties = null,
        string? workingDirectory = null,
        string? sdkSelectionDirectory = null,
        string? targetFramework = null) =>
        new()
        {
            Context = context,
            Roots = roots,
            WorkingDirectory = workingDirectory ?? System.IO.Path.GetDirectoryName(roots[0])!,
            SdkSelectionDirectory = sdkSelectionDirectory ?? System.IO.Path.GetDirectoryName(roots[0])!,
            Configuration = configuration,
            TargetFramework = targetFramework,
            Properties = properties ?? new Dictionary<string, string>(),
            RemovedEnvironmentVariables = RemovedEnvironmentVariables,
            DotnetExecutablePath = Sdk.DotnetExecutablePath,
        };

    public Task<DotnetWatchProjectGraphResult> EvaluateAsync(DotnetWatchEvaluationRequest request) =>
        Evaluator.EvaluateAsync(request, TestContext.Current.CancellationToken);

    public Task<DotnetWatchProjectGraphResult> EvaluateAsync(
        string project,
        DotnetWatchEvaluationContext context = DotnetWatchEvaluationContext.Ordinary,
        string? configuration = null,
        IReadOnlyDictionary<string, string>? properties = null,
        string? workingDirectory = null,
        string? targetFramework = null) =>
        EvaluateAsync(CreateRequest(context, [project], configuration, properties, workingDirectory, targetFramework: targetFramework));

    /// <summary>
    /// Asks the .NET CLI of the fixture's SDK for evaluated properties, independently of the adapter:
    /// <c>dotnet build &lt;project&gt; --no-restore -getProperty:...</c>, which evaluates without building.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> QueryPropertiesAsync(
        string project,
        IReadOnlyList<string> names,
        string? configuration = null,
        string? targetFramework = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(Sdk.DotnetExecutablePath)
        {
            WorkingDirectory = System.IO.Path.GetDirectoryName(project)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "build", project, "--no-restore", "-nologo" }.Concat(names.Select(static name => $"-getProperty:{name}")))
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (configuration is not null)
        {
            startInfo.ArgumentList.Add($"-property:Configuration={configuration}");
        }

        if (targetFramework is not null)
        {
            startInfo.ArgumentList.Add($"-property:TargetFramework={targetFramework}");
        }

        Sdk.ApplyTo(startInfo.Environment);
        startInfo.Environment["MSBUILDUSESERVER"] = "0";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[name] = value;
        }

        using var process = Process.Start(startInfo)!;
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var text = await output;
        Assert.True(process.ExitCode == 0, $"{text}{Environment.NewLine}{await error}");
        using var document = JsonDocument.Parse(text[text.IndexOf('{')..]);
        return document.RootElement.GetProperty("Properties").EnumerateObject()
            .ToDictionary(static property => property.Name, static property => property.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns the normalized full path of <paramref name="relativePath"/> under the directory of <paramref name="project"/>.
    /// </summary>
    public static string InProjectDirectory(string project, string relativePath) =>
        DotnetWatchProjectGraph.Normalize(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(project)!, relativePath));

    public void Dispose() => _workspace.Dispose();
}

/// <summary>
/// Sets an environment variable of the test process with a name that no other test uses, for the lifetime of the scope.
/// </summary>
internal sealed class TestEnvironmentVariable : IDisposable
{
    public TestEnvironmentVariable(string prefix, string value)
    {
        Name = $"{prefix}_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(Name, value);
    }

    public string Name { get; }

    public void Dispose() => Environment.SetEnvironmentVariable(Name, null);
}
