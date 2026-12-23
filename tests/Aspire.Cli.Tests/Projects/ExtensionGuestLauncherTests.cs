// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Backchannel;
using Aspire.Cli.Interaction;
using Aspire.Cli.Projects;
using Aspire.Cli.Tests.Acquisition;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Utils;

namespace Aspire.Cli.Tests.Projects;

[Collection(EnvVarMutatingTestCollection.Name)]
public class ExtensionGuestLauncherTests
{
    [Fact]
    public async Task LaunchAsync_PrependsCommandAsFirstArg()
    {
        string? capturedProjectFile = null;
        List<string>? capturedArgs = null;
        var service = new FakeLaunchExtensionService((projectFile, args, _, _) =>
        {
            capturedProjectFile = projectFile;
            capturedArgs = args;
        });

        var launcher = new ExtensionGuestLauncher(
            service,
            new FileInfo("/tmp/apphost.ts"),
            debug: false);

        var command = Path.Combine(Path.GetTempPath(), "npx");

        await launcher.LaunchAsync(
            command,
            ["tsx", "/tmp/apphost.ts"],
            new DirectoryInfo("/tmp"),
            new Dictionary<string, string>(),
            afterLaunchAsync: null,
            options: null,
            CancellationToken.None);

        Assert.NotNull(capturedArgs);
        Assert.Equal(command, capturedArgs[0]);
        Assert.Equal("tsx", capturedArgs[1]);
        Assert.Equal("/tmp/apphost.ts", capturedArgs[2]);
    }

    [Fact]
    public async Task LaunchAsync_ResolvesCommandFromEffectiveEnvironmentBeforePassingItToTheExtension()
    {
        var root = Directory.CreateTempSubdirectory("aspire-extension-java-path-");
        try
        {
            var ambientJava = CreateExecutable(root, "jdk-21", "java");
            var effectiveJava = CreateExecutable(root, "jdk-25", "java");
            var effectivePath = Path.GetDirectoryName(effectiveJava)!;
            using var ambientPath = new EnvVarOverride("PATH", Path.GetDirectoryName(ambientJava));
            using var ambientPathExtensions = OperatingSystem.IsWindows() ? new EnvVarOverride("PATHEXT", ".EXE") : null;
            List<string>? capturedArgs = null;
            var service = new FakeLaunchExtensionService((_, args, _, _) => capturedArgs = args);
            var launcher = new ExtensionGuestLauncher(
                service,
                new FileInfo(Path.Combine(root.FullName, "AppHost.java")),
                debug: true);

            await launcher.LaunchAsync(
                "java",
                ["-cp", ".java-build", "AppHost"],
                root,
                new Dictionary<string, string> { ["PATH"] = effectivePath },
                afterLaunchAsync: null,
                options: null,
                CancellationToken.None);

            Assert.NotNull(capturedArgs);
            Assert.Equal(
                effectiveJava,
                capturedArgs[0],
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LaunchAsync_PassesAppHostFileAsProjectFile()
    {
        string? capturedProjectFile = null;
        var service = new FakeLaunchExtensionService((projectFile, _, _, _) =>
        {
            capturedProjectFile = projectFile;
        });

        var appHostFile = new FileInfo("/home/user/project/apphost.ts");
        var launcher = new ExtensionGuestLauncher(service, appHostFile, debug: true);

        await launcher.LaunchAsync(Path.Combine(Path.GetTempPath(), "npx"), ["tsx"], new DirectoryInfo("/tmp"), new Dictionary<string, string>(), afterLaunchAsync: null, options: null, CancellationToken.None);

        Assert.Equal(appHostFile.FullName, capturedProjectFile);
    }

    [Fact]
    public async Task LaunchAsync_PassesDebugFlag()
    {
        bool? capturedDebug = null;
        var service = new FakeLaunchExtensionService((_, _, _, debug) =>
        {
            capturedDebug = debug;
        });

        var launcher = new ExtensionGuestLauncher(service, new FileInfo("/tmp/apphost.ts"), debug: true);
        await launcher.LaunchAsync(Path.Combine(Path.GetTempPath(), "npx"), [], new DirectoryInfo("/tmp"), new Dictionary<string, string>(), afterLaunchAsync: null, options: null, CancellationToken.None);

        Assert.True(capturedDebug);
    }

    [Fact]
    public async Task LaunchAsync_PassesEnvironmentAsEnvVars()
    {
        List<EnvVar>? capturedEnv = null;
        var service = new FakeLaunchExtensionService((_, _, env, _) =>
        {
            capturedEnv = env;
        });

        var launcher = new ExtensionGuestLauncher(service, new FileInfo("/tmp/apphost.ts"), debug: false);
        var envVars = new Dictionary<string, string>
        {
            ["SOCKET_PATH"] = "/tmp/socket",
            ["NODE_ENV"] = "development"
        };

        await launcher.LaunchAsync(Path.Combine(Path.GetTempPath(), "npx"), ["tsx"], new DirectoryInfo("/tmp"), envVars, afterLaunchAsync: null, options: null, CancellationToken.None);

        Assert.NotNull(capturedEnv);
        Assert.Equal(2, capturedEnv.Count);
        Assert.Contains(capturedEnv, e => e.Name == "SOCKET_PATH" && e.Value == "/tmp/socket");
        Assert.Contains(capturedEnv, e => e.Name == "NODE_ENV" && e.Value == "development");
    }

    [Fact]
    public async Task LaunchAsync_ReturnsZeroExitCodeAndNullOutput()
    {
        var service = new FakeLaunchExtensionService((_, _, _, _) => { });
        var launcher = new ExtensionGuestLauncher(service, new FileInfo("/tmp/apphost.ts"), debug: false);

        var (exitCode, output) = await launcher.LaunchAsync(Path.Combine(Path.GetTempPath(), "cmd"), [], new DirectoryInfo("/tmp"), new Dictionary<string, string>(), afterLaunchAsync: null, options: null, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Null(output);
    }

    [Fact]
    public async Task LaunchAsync_WithEmptyArgs_OnlyContainsCommand()
    {
        List<string>? capturedArgs = null;
        var service = new FakeLaunchExtensionService((_, args, _, _) =>
        {
            capturedArgs = args;
        });

        var launcher = new ExtensionGuestLauncher(service, new FileInfo("/tmp/apphost.ts"), debug: false);
        var command = Path.Combine(Path.GetTempPath(), "python");
        await launcher.LaunchAsync(command, [], new DirectoryInfo("/tmp"), new Dictionary<string, string>(), afterLaunchAsync: null, options: null, CancellationToken.None);

        Assert.NotNull(capturedArgs);
        Assert.Single(capturedArgs);
        Assert.Equal(command, capturedArgs[0]);
    }

    /// <summary>
    /// Minimal fake that only implements LaunchAppHostAsync for testing ExtensionGuestLauncher.
    /// </summary>
    private static string CreateExecutable(DirectoryInfo root, string runtimeDirectory, string command)
    {
        var binDirectory = Directory.CreateDirectory(Path.Combine(root.FullName, runtimeDirectory, "bin"));
        var executable = Path.Combine(binDirectory.FullName, OperatingSystem.IsWindows() ? $"{command}.exe" : command);
        File.WriteAllText(executable, string.Empty);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        return executable;
    }

    private sealed class FakeLaunchExtensionService : IExtensionInteractionService
    {
        private readonly Action<string, List<string>, List<EnvVar>, bool> _onLaunch;

        public FakeLaunchExtensionService(Action<string, List<string>, List<EnvVar>, bool> onLaunch)
        {
            _onLaunch = onLaunch;
        }

        public IExtensionBackchannel Backchannel => throw new NotImplementedException();

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> TryDisplayCommandFailureAsync(string? errorMessage, string cliLogFilePath, string? appHostCliLogFilePath, bool allowMarkup, CancellationToken cancellationToken) => throw new NotImplementedException();
        public void DisplayError(string errorMessage, IReadOnlyList<InteractionMessageAction> actions, bool allowMarkup = false) => throw new NotImplementedException();
        public void DisplayMessage(KnownEmoji emoji, string message, IReadOnlyList<InteractionMessageAction> actions, bool allowMarkup = false, ConsoleOutput? consoleOverride = null) => throw new NotImplementedException();

        public Task LaunchAppHostAsync(string projectFile, List<string> arguments, List<EnvVar> environment, bool debug)
        {
            _onLaunch(projectFile, arguments, environment, debug);
            return Task.CompletedTask;
        }

        // Remaining IExtensionInteractionService members - not used by ExtensionGuestLauncher
        public void OpenEditor(string projectPath) => throw new NotImplementedException();
        public void LogMessage(Microsoft.Extensions.Logging.LogLevel logLevel, string message) => throw new NotImplementedException();
        public void DisplayDashboardUrls(DashboardUrlsState dashboardUrls) => throw new NotImplementedException();
        public void NotifyAppHostStartupCompleted() => throw new NotImplementedException();
        public void DisplayConsolePlainText(string message) => throw new NotImplementedException();
        public Task StartDebugSessionAsync(string workingDirectory, string? projectFile, bool debug, DebugSessionOptions? options = null) => throw new NotImplementedException();
        public void WriteDebugSessionMessage(string message, bool stdout, string? textStyle) => throw new NotImplementedException();
        public void WriteAppHostLogEntry(ExtensionAppHostLogEntry entry) => throw new NotImplementedException();
        public Task RequestAppHostAttachAsync(int processId, string projectName) => throw new NotImplementedException();
        public void ConsoleDisplaySubtleMessage(string message, bool allowMarkup = false) => throw new NotImplementedException();
        public void WriteConsoleLog(string message, int? lineNumber = null, string? type = null, bool isErrorMessage = false) => throw new NotImplementedException();
        public ConsoleOutput Console { get; set; }
        public bool SupportsLinks { get; set; }
        public bool SupportsConfirmationPrompts => false;
        public bool SupportsSelectionPrompts => false;
        public Task<T> ShowStatusAsync<T>(string statusText, Func<Task<T>> action, KnownEmoji? emoji = null, bool allowMarkup = false, bool showElapsedTime = false) => throw new NotImplementedException();
        public Task<T> ShowDynamicStatusAsync<T>(string initialStatusText, Func<UpdateStatus, bool, Task<T>> action, KnownEmoji? emoji = null, bool showElapsedTime = false) => throw new NotImplementedException();
        public void ShowStatus(string statusText, Action action, KnownEmoji? emoji = null, bool allowMarkup = false) => throw new NotImplementedException();
        public Task<string> PromptForStringAsync(string promptText, Func<string, Spectre.Console.ValidationResult>? validator = null, bool isSecret = false, bool required = false, PromptBinding<string?>? binding = null, bool logResponse = true, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string> PromptForFilePathAsync(string promptText, Func<string, Spectre.Console.ValidationResult>? validator = null, bool directory = false, bool required = false, PromptBinding<string?>? binding = null, bool retryOnValidationFailure = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<T> PromptForSelectionAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, PromptBinding<string?>? binding = null, bool echoSelected = true, CancellationToken cancellationToken = default) where T : notnull => throw new NotImplementedException();
        public Task<IReadOnlyList<T>> PromptForSelectionsAsync<T>(string promptText, IEnumerable<T> choices, Func<T, string> choiceFormatter, IEnumerable<T>? preSelected = null, bool optional = false, PromptBinding<string?>? binding = null, bool echoSelected = true, IEnumerable<T>? bindingChoices = null, CancellationToken cancellationToken = default) where T : notnull => throw new NotImplementedException();
        public int DisplayIncompatibleVersionError(AppHostIncompatibleException ex, string appHostHostingVersion) => throw new NotImplementedException();
        public void DisplayError(string errorMessage, bool allowMarkup = false) => throw new NotImplementedException();
        public void DisplayWarning(string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null) => throw new NotImplementedException();
        public void DisplayMessage(KnownEmoji emoji, string message, bool allowMarkup = false, ConsoleOutput? consoleOverride = null) => throw new NotImplementedException();
        public void DisplaySuccess(string message, bool allowMarkup = false) => throw new NotImplementedException();
        public void DisplayLines(IEnumerable<(OutputLineStream Stream, string Line)> lines) => throw new NotImplementedException();
        public void DisplayCancellationMessage(string? message = null, ConsoleOutput? consoleOverride = null) => throw new NotImplementedException();
        public Task<bool> PromptConfirmAsync(string promptText, PromptBinding<bool>? binding = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void DisplaySubtleMessage(string message, bool allowMarkup = false) => throw new NotImplementedException();
        public void DisplayEmptyLine() => throw new NotImplementedException();
        public void DisplayPlainText(string text) => throw new NotImplementedException();
        public void DisplayRawText(string text, ConsoleOutput? consoleOverride = null) => throw new NotImplementedException();
        public void DisplayMarkdown(string markdown, ConsoleOutput? consoleOverride = null, int? maxWidth = null) => throw new NotImplementedException();
        public void DisplayMarkupLine(string markup, bool expandEmoji = true) => throw new NotImplementedException();
        public void DisplayVersionUpdateNotification(string newerVersion, string? updateCommand = null) => throw new NotImplementedException();
        public void DisplayRenderable(Spectre.Console.Rendering.IRenderable renderable) => throw new NotImplementedException();
        public Task DisplayLiveAsync(Spectre.Console.Rendering.IRenderable initialRenderable, Func<Action<Spectre.Console.Rendering.IRenderable>, Task> callback) => throw new NotImplementedException();
    }
}
