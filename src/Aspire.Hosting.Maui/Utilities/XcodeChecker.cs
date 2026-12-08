// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Xml.Linq;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Maui.Utilities;

/// <summary>
/// Checks whether full Xcode is available for iOS and Mac Catalyst resources.
/// </summary>
internal sealed class XcodeChecker(
    IProcessRunner processRunner,
    Func<bool> isMacOS,
    Func<string, string?> getEnvironmentVariable,
    string homeDirectory) : IMauiPrerequisiteChecker
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);
    private static readonly string[] s_xcodeLocationEnvironmentVariables = ["XcodeLocation", "MD_APPLE_SDK_ROOT"];
    private static readonly string[] s_settingsDirectories = ["maui", "Xamarin"];

    public XcodeChecker(IProcessRunner processRunner)
        : this(processRunner, OperatingSystem.IsMacOS)
    {
    }

    internal XcodeChecker(IProcessRunner processRunner, Func<bool> isMacOS)
        : this(processRunner, isMacOS, Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
    {
    }

    public string Name => "Xcode";

    public string InstallHint => "Install Xcode from the Mac App Store, then run `sudo xcode-select -s /Applications/Xcode.app/Contents/Developer` or set `MD_APPLE_SDK_ROOT` to the Xcode path.";

    public string DocumentationUrl => "https://developer.apple.com/xcode/";

    public bool AppliesTo(IResource resource)
    {
        return isMacOS() &&
            resource is MauiiOSSimulatorResource or MauiiOSDeviceResource or MauiMacCatalystPlatformResource;
    }

    public string GetCacheKey(IResource resource)
    {
        return Name;
    }

    public async Task<MauiPrerequisiteCheckResult> CheckAsync(IResource resource, ILogger logger, CancellationToken cancellationToken)
    {
        // Follow the Xcode resolution order used by .NET for iOS/Mac Catalyst builds so a setup that
        // builds successfully is not blocked here. Overrides are consulted before `xcode-select`:
        // https://github.com/dotnet/macios/blob/main/docs/building-apps/build-properties.md#xcodelocation
        foreach (var (source, path) in GetConfiguredXcodeLocations())
        {
            if (TryGetFullXcodeDeveloperPath(path) is { } configuredDeveloperPath)
            {
                logger.LogDebug("Full Xcode developer directory found at '{DeveloperPath}' from {Source}.", configuredDeveloperPath, source);
                return MauiPrerequisiteCheckResult.Available;
            }

            logger.LogDebug("Ignoring Xcode location '{Path}' from {Source} because it is not a full Xcode installation.", path, source);
        }

        ProcessResult result;
        try
        {
            result = await processRunner.RunAsync(
                "xcode-select",
                ["-p"],
                workingDirectory: null,
                s_timeout,
                environmentVariables: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return MauiPrerequisiteCheckResult.Inconclusive($"Unable to run `xcode-select -p`: {ex.Message}");
        }

        if (result.ExitCode != 0)
        {
            var details = string.IsNullOrWhiteSpace(result.StandardError)
                ? $"`xcode-select -p` exited with code {result.ExitCode}."
                : $"`xcode-select -p` exited with code {result.ExitCode}: {result.StandardError.Trim()}";
            return MauiPrerequisiteCheckResult.Inconclusive(details);
        }

        var developerPath = result.StandardOutput.Trim();
        if (IsFullXcodePath(developerPath))
        {
            logger.LogDebug("Full Xcode developer directory found at '{DeveloperPath}'.", developerPath);
            return MauiPrerequisiteCheckResult.Available;
        }

        return MauiPrerequisiteCheckResult.Missing(
            string.IsNullOrWhiteSpace(developerPath)
                ? "`xcode-select -p` did not return a developer directory."
                : $"The selected developer directory '{developerPath}' is not a full Xcode installation.");
    }

    private IEnumerable<(string Source, string Path)> GetConfiguredXcodeLocations()
    {
        // MSBuild exposes environment variables as properties, so the `XcodeLocation` environment variable
        // covers both forms the build honors when it is set for the AppHost process.
        foreach (var name in s_xcodeLocationEnvironmentVariables)
        {
            if (getEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value))
            {
                yield return ($"the {name} environment variable", value.Trim());
            }
        }

        foreach (var settingsDirectory in s_settingsDirectories)
        {
            var settingsPath = Path.Combine(homeDirectory, "Library", "Preferences", settingsDirectory, "Settings.plist");
            if (ReadAppleSdkRoot(settingsPath) is { } appleSdkRoot)
            {
                yield return (settingsPath, appleSdkRoot);
            }
        }
    }

    internal static string? ReadAppleSdkRoot(string settingsPath)
    {
        if (!File.Exists(settingsPath))
        {
            return null;
        }

        // IDEs write an XML property list such as:
        //   <plist version="1.0">
        //     <dict>
        //       <key>AppleSdkRoot</key>
        //       <string>/Applications/Xcode-beta.app</string>
        //     </dict>
        //   </plist>
        // Binary or malformed plists are ignored and resolution falls back to `xcode-select`.
        try
        {
            var dict = XDocument.Load(settingsPath).Root?.Element("dict");
            if (dict is null)
            {
                return null;
            }

            var key = dict.Elements("key").FirstOrDefault(static key => key.Value == "AppleSdkRoot");
            return key?.ElementsAfterSelf().FirstOrDefault() is { Name.LocalName: "string" } value &&
                !string.IsNullOrWhiteSpace(value.Value)
                ? value.Value.Trim()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    internal static string? TryGetFullXcodeDeveloperPath(string path)
    {
        // Overrides may name either the app bundle (/Applications/Xcode.app) or its developer
        // directory (/Applications/Xcode.app/Contents/Developer).
        if (IsFullXcodePath(path))
        {
            return path;
        }

        var developerPath = Path.Combine(path, "Contents", "Developer");
        return IsFullXcodePath(developerPath) ? developerPath : null;
    }

    internal static bool IsFullXcodePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (path.Contains("CommandLineTools", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Directory.Exists(Path.Combine(path, "Platforms"));
    }
}