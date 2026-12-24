// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Aspire.Cli.Acquisition;
using Aspire.Cli.Agents;
using Aspire.Cli.Agents.ClaudeCode;
using Aspire.Cli.Agents.Copilot;
using Aspire.Cli.Agents.OpenCode;
using Aspire.Cli.Agents.Playwright;
using Aspire.Cli.Agents.VsCode;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Bundles;
using Aspire.Cli.Caching;
using Aspire.Cli.Certificates;
using Aspire.Cli.Commands;
using Aspire.Cli.Commands.Sdk;
using Aspire.Cli.Completions;
using Aspire.Cli.Configuration;
using Aspire.Cli.Diagnostics;
using Aspire.Cli.Documentation.ApiDocs;
using Aspire.Cli.Documentation.Docs;
using Aspire.Cli.DotNet;
using Aspire.Cli.Git;
using Aspire.Cli.Interaction;
using Aspire.Cli.Layout;
using Aspire.Cli.Mcp;
using Aspire.Cli.Migrations;
using Aspire.Cli.Npm;
using Aspire.Cli.NuGet;
using Aspire.Cli.Packaging;
using Aspire.Cli.Processes;
using Aspire.Cli.Profiling;
using Aspire.Cli.Projects;
using Aspire.Cli.Resources;
using Aspire.Cli.Scaffolding;
using Aspire.Cli.Secrets;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Templating;
using Aspire.Cli.Utils;
using Aspire.Cli.Utils.EnvironmentChecker;
using Aspire.Hosting;
using Aspire.Shared;
using Microsoft.AspNetCore.Certificates.Generation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sigstore;
using Spectre.Console;
using Tuf;
using RootCommand = Aspire.Cli.Commands.RootCommand;

namespace Aspire.Cli;

public class Program
{
    internal const string RootLoggerName = "Aspire.Cli";

    private static string GetUsersAspirePath(string? processPath = null)
    {
        return CliPathHelper.GetAspireHomeDirectory(processPath ?? Environment.ProcessPath);
    }

    /// <summary>
    /// Contains all logging-related options parsed from command-line arguments.
    /// </summary>
    /// <param name="ConsoleLogLevel">The console log level if specified via --log-level or --debug.</param>
    /// <param name="DebugMode">Whether --debug or -d was specified.</param>
    /// <param name="LogsDirectory">The directory where log files are stored.</param>
    /// <param name="LogFilePath">The full path to the current session's log file.</param>
    /// <param name="IsAutomaticLogFile">Whether the selected path is for an automatic log.</param>
    internal record CliLoggingOptions(LogLevel? ConsoleLogLevel, bool DebugMode, string LogsDirectory, string LogFilePath, bool IsAutomaticLogFile);

    /// <summary>
    /// Holds the objects created during early CLI startup, before DI is available.
    /// Disposing it closes logging, finalizes the automatic log, and reports any finalization warnings.
    /// </summary>
    internal sealed record CliStartupContext(
        CliLoggingOptions LoggingOptions,
        IStartupErrorWriter ErrorWriter,
        ILoggerFactory LoggerFactory,
        FileLoggerProvider FileLoggerProvider,
        ConsoleLogBufferContext LogBufferContext,
        ILogger Logger,
        ConsoleCancellationManager CancellationManager,
        IdentityChannelReader IdentityChannelReader) : IDisposable
    {
        private bool _startedLogRetentionSweep;

        internal bool SkipLogRetentionSweep { get; set; }
        internal bool DiscardLogRequested { private get; set; }
        internal TimeProvider RetentionTimeProvider { get; init; } = TimeProvider.System;

        internal Task? StartLogRetentionSweep(CancellationToken cancellationToken)
        {
            if (!ShouldPruneAtStartup())
            {
                return null;
            }

            _startedLogRetentionSweep = true;
            return AutomaticLogFiles.PruneInBackgroundAsync(LoggingOptions.LogsDirectory, cancellationToken);
        }

        // At most one retention sweep runs per invocation. A command that keeps its automatic log sweeps in the
        // background while it runs. Opening a new log can fail when the volume is full, and pruning old logs does
        // not require ownership of the current file, provided the retention lock can still be acquired.
        private bool ShouldPruneAtStartup()
            => FileLoggerProvider is { IsAutomaticLogFile: true, MayDiscardLogOnSuccess: false } && !SkipLogRetentionSweep;

        // A command that may discard its log sweeps at exit only when it retained the log anyway. A startup
        // failure that never opened its automatic log also sweeps at exit, since it didn't sweep at startup.
        private bool ShouldPruneAtShutdown(bool logRetained)
            => !_startedLogRetentionSweep
                && !SkipLogRetentionSweep
                && (logRetained || FileLoggerProvider is { IsAutomaticLogFile: true, OwnsAutomaticLogFile: false });

        public void Dispose()
        {
            // Each member is disposed even if an earlier one throws, so a failure in one cannot leave the others,
            // such as the error writer that prints "See logs at <path>", undisposed.
            List<Exception>? exceptions = null;
            TryDispose(FileLoggerProvider, ref exceptions);
            TryDispose(LoggerFactory, ref exceptions);

            // Finalize the log even after another disposal failed, so retained logs get a completion marker.
            var logRetained = false;
            try
            {
                // The file must survive when it can't record a teardown failure or stderr points to it.
                logRetained = FinalizeCliLog(FileLoggerProvider,
                    DiscardLogRequested && exceptions is null && !ErrorWriter.HasOutput, CancellationManager.Token);
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }

            TryDispose(ErrorWriter, ref exceptions);

            if (ShouldPruneAtShutdown(logRetained))
            {
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1), RetentionTimeProvider);
                    using var pruneBudget = CancellationTokenSource.CreateLinkedTokenSource(CancellationManager.Token, deadline.Token);
                    AutomaticLogFiles.PruneInBackgroundAsync(LoggingOptions.LogsDirectory, pruneBudget.Token).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    (exceptions ??= []).Add(ex);
                }
            }

            if (exceptions is [var exception])
            {
                ExceptionDispatchInfo.Throw(exception);
            }

            if (exceptions is not null)
            {
                throw new AggregateException(exceptions);
            }
        }

        private static void TryDispose(IDisposable disposable, ref List<Exception>? exceptions)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                (exceptions ??= []).Add(ex);
            }
        }
    }

    /// <summary>
    /// Parses logging options from command-line arguments.
    /// Returns all logging configuration including log level, debug mode, and file paths.
    /// </summary>
    internal static CliLoggingOptions ParseLoggingOptions(string[]? args, string? processPath = null)
    {
        var debugMode = ContainsRootOption(args, static arg => arg is CommonOptionNames.Debug or CommonOptionNames.DebugShort);
        var logLevelValue = GetRootOptionValue(args, "--log-level", "-l");
        LogLevel? logLevel = Enum.TryParse<LogLevel>(logLevelValue, ignoreCase: true, out var parsedLevel) ? parsedLevel : null;
        if (debugMode && logLevel is null)
        {
            logLevel = LogLevel.Debug;
        }

        // Match the absolute logs directory the parent uses to generate detached-child paths.
        var logsDirectory = Path.GetFullPath(Path.Combine(GetUsersAspirePath(processPath), "logs"));
        var logFilePath = AutomaticLogFiles.GenerateLogFilePath(logsDirectory, TimeProvider.System);
        return new CliLoggingOptions(logLevel, debugMode, logsDirectory, logFilePath, IsAutomaticLogFile: true);
    }

    // An action that clears parse errors may hide an invalid invocation. Do not open a custom
    // destination unless validation actually succeeded.
    private static string? GetCustomLogFilePath(ParseResult parseResult)
        => parseResult.Errors.Count == 0
            && parseResult.Action is not { ClearsParseErrors: true }
            && parseResult.GetResult(RootCommand.s_logFileOption) is { Implicit: false, IdentifierTokenCount: 1, Tokens.Count: 1 }
            && (parseResult.CommandResult.Command.TreatUnmatchedTokensAsErrors is false || parseResult.UnmatchedTokens.Count == 0)
            ? parseResult.GetValue(RootCommand.s_logFileOption)
            : null;

    private static bool HasExplicitDashPrefixedLogFilePath(string[] args, ParseResult parseResult, string path)
    {
        // System.CommandLine does not expose whether the bound value shared an argument with
        // the option. For "--log-file --version", an out-of-scope flag looks like a filename.
        // Only use the raw spelling to confirm intent; the parser still selects the path.
        var hasSeparator = parseResult.Tokens.Any(static token => token.Type == TokenType.DoubleDash);
        foreach (var arg in args)
        {
            // A response file may contain the separator and turn later raw arguments into
            // forwarded arguments. In this case use a path-qualified filename instead.
            if (arg == "--" || (hasSeparator && arg.Length > 1 && arg[0] == '@'))
            {
                break;
            }

            if (GetOptionValue(arg, null, RootCommand.s_logFileOption.Name) == path)
            {
                return true;
            }
        }

        return false;
    }

    internal static string? ParseLogFileOption(string[]? args)
        => GetRootOptionValue(args, RootCommand.s_logFileOption.Name);

    /// <summary>
    /// Reads the first value of a root option from the raw arguments, before the host and full command tree exist.
    /// </summary>
    /// <remarks>
    /// Arguments after <c>--</c> belong to the AppHost, so scanning stops there. A separated value that starts
    /// with <c>-</c> is treated as another option rather than a value, as in <c>--log-level --debug</c>.
    /// </remarks>
    private static string? GetRootOptionValue(string[]? args, params ReadOnlySpan<string> names)
    {
        if (args is null)
        {
            return null;
        }

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--")
            {
                break;
            }

            var nextArg = i + 1 < args.Length && !args[i + 1].StartsWith('-') ? args[i + 1] : null;
            if (GetOptionValue(args[i], nextArg, names) is { } value)
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads separated and inline values before the host and full command tree exist.
    /// </summary>
    private static string? GetOptionValue(string arg, string? nextArg, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (!arg.StartsWith(name, StringComparison.Ordinal))
            {
                continue;
            }

            if (arg.Length == name.Length)
            {
                return nextArg;
            }

            if (arg[name.Length] is '=' or ':')
            {
                // System.CommandLine treats an empty inline value, as in "--log-level= Error", as no inline value
                // and takes the next token instead. See TrySplitIntoSubtokens in
                // https://github.com/dotnet/command-line-api/blob/main/src/System.CommandLine/Parsing/StringExtensions.cs
                return arg.Length > name.Length + 1 ? arg[(name.Length + 1)..] : nextArg;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the log path a detached child was given by its parent, before the command line is parsed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A detached parent launches the child as <c>run --non-interactive --apphost &lt;path&gt; --log-file &lt;log&gt; ...</c>
    /// and reads that exact log for startup diagnostics, because the child's stderr is not visible to it. The
    /// child must therefore know the path even when building the host or parsing the command line fails, so the
    /// value is read from the raw arguments, like <see cref="ParseLoggingOptions"/> does for <c>--log-level</c>.
    /// </para>
    /// <para>
    /// The value is accepted only if it is a generated detached-child name directly in the dedicated logs
    /// directory. That path is an automatic log, so it is exempt from the reserved-path check and is subject to
    /// retention. Any other <c>--log-file</c> value is ignored here and used only after a successful parse.
    /// </para>
    /// </remarks>
    internal static string? GetDetachedChildLogFilePath(string[] args, string logsDirectory)
    {
        var path = ParseLogFileOption(args);
        var fileName = Path.GetFileName(path);

        return fileName is not null
            && AutomaticLogFiles.IsDetachedChildLogFileName(fileName)
            && string.Equals(path, Path.Combine(logsDirectory, fileName), StringComparisons.FileSystemPath)
            ? path
            : null;
    }

    /// <summary>
    /// Determines whether a successful one-shot command's automatic log can be deleted at exit.
    /// Commands opt in through <see cref="BaseCommand.DiscardsLogOnSuccess"/>. <c>--version</c> runs on the root
    /// command, which is not a <see cref="BaseCommand"/>, so its action is matched directly because tools such as
    /// the VS Code extension poll it. Logs are kept when the user asked for diagnostics (<c>--debug</c>,
    /// <c>--log-level</c>, <c>--log-file</c>, or <c>--capture-profile</c>), when the command does not opt in, such
    /// as follow modes, or when the run was cancelled. Cancellation is checked separately so a cancelled run that
    /// still reports success keeps its log.
    /// </summary>
    /// <remarks>
    /// The diagnostic options are checked in the parse result rather than the raw-argument pre-parse in
    /// <see cref="ParseLoggingOptions"/>, so every form and alias the command parser accepts keeps the log.
    /// Only explicitly passed options count, and their values are never read. The version action sets
    /// <c>ClearsParseErrors</c>, so it still runs and returns
    /// success when parsing fails, and System.CommandLine keeps only the errors reported on <c>--version</c>
    /// itself. <c>--version</c> reports one when it is combined with another option or a subcommand, so those
    /// runs keep their log. Errors for unrecognized extra tokens are cleared too, so those runs are detected by
    /// their unmatched tokens and also keep their log.
    /// Implicit results are skipped because System.CommandLine creates one for options with a default value,
    /// which includes every <c>Option&lt;bool&gt;</c>, such as <c>--debug</c> and <c>--capture-profile</c>.
    /// </remarks>
    internal static bool ShouldDiscardLogOnSuccess(int exitCode, bool cancellationRequested, ParseResult parseResult)
        => exitCode == CliExitCodes.Success
            && !cancellationRequested
            && CanDiscardLogOnSuccess(parseResult);

    private static bool CanDiscardLogOnSuccess(ParseResult parseResult)
    {
        return parseResult.Errors.Count == 0
            && parseResult.UnmatchedTokens.Count == 0
            && !IsExplicit(RootCommand.DebugOption)
            && !IsExplicit(RootCommand.DebugLevelOption)
            && !IsExplicit(RootCommand.s_logFileOption)
            && !IsExplicit(RootCommand.CaptureProfileOption)
            && (parseResult.Action is IdentityVersionAction
                || (parseResult.CommandResult.Command is BaseCommand command && command.DiscardsLogOnSuccess(parseResult)));

        bool IsExplicit(Option option) => parseResult.GetResult(option) is { Implicit: false };
    }

    internal static bool FinalizeCliLog(FileLoggerProvider provider, bool discardRequested, CancellationToken cancellationToken)
    {
        provider.Dispose();
        // Decide after teardown so late diagnostics or cancellation can still keep the log.
        return provider.CompleteLogFile(discardRequested && !provider.HasRetentionReason && !cancellationToken.IsCancellationRequested);
    }

    private static async Task<string> GetGlobalSettingsPathAsync(ILogger logger, bool migrate, CancellationToken cancellationToken)
    {
        var usersAspirePath = GetUsersAspirePath();
        var newPath = Path.Combine(usersAspirePath, Configuration.AspireConfigFile.FileName);

        // TODO: Remove globalsettings.json migration once confident most users have migrated.
        // The old file is intentionally kept so older CLI versions continue to work during
        // the transition period. Tracked by https://github.com/microsoft/aspire/issues/15239
        var legacyPath = Path.Combine(usersAspirePath, "globalsettings.json");
        if (!migrate && !File.Exists(newPath) && File.Exists(legacyPath))
        {
            // Read-only completion still needs legacy feature settings before the user's
            // first normal invocation performs migration.
            return legacyPath;
        }

        if (migrate && !File.Exists(newPath) && File.Exists(legacyPath))
        {
            try
            {
                // Legacy and modern global writers share the modern destination's lock.
                // Recheck both files after waiting so migration reads the latest completed edit.
                using var configLock = await ConfigurationHelper.TryAcquireWorkspaceConfigLockAsync(
                    GetCacheDirectory(), new FileInfo(newPath), logger, cancellationToken)
                    ?? throw new IOException("Could not acquire the global configuration lock.");
                if (!File.Exists(newPath) && File.Exists(legacyPath))
                {
                    var legacyJson = await File.ReadAllTextAsync(legacyPath, cancellationToken);
                    var legacyConfig = JsonSerializer.Deserialize(legacyJson, JsonSourceGenerationContext.Default.AspireJsonConfiguration);
                    var config = AspireConfigFile.FromLegacy(legacyConfig, profiles: null);
                    // Drop the legacy global identity-channel field — the CLI's channel is now
                    // baked into the binary (AspireCliChannel assembly metadata) and never read
                    // from global config. The per-project channel migration in AspireConfigFile.FromLegacy
                    // remains for project-local aspire.config.json files.
                    config.Channel = null;
                    var settings = JsonSerializer.SerializeToNode(config, JsonSourceGenerationContext.Default.AspireConfigFile)!.AsObject();
                    await ConfigurationHelper.WriteSettingsFileAtomicallyAsync(newPath, settings, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to migrate legacy globalsettings.json to {NewPath}.", newPath);
            }
        }

        // If migration fails, preserve the existing recovery path: log the failure
        // and let a subsequent configuration edit create the modern file.
        return newPath;
    }

    internal static void WarnIfGlobalSettingsContainAppHostPath(FileInfo globalSettingsFile, IStartupErrorWriter errorWriter)
    {
        if (ConfigurationHelper.TryLoadSettingsFile(globalSettingsFile.FullName, out var globalSettings) &&
            AppHostPathConfigurationPolicy.TryFindAppHostPathKey(globalSettings, out var key))
        {
            var warning = string.Format(
                CultureInfo.CurrentCulture,
                ErrorStrings.GlobalAppHostPathIgnored,
                globalSettingsFile.FullName,
                key);

            errorWriter.WriteMarkup(warning.EscapeMarkup(), KnownEmojis.PoliceCarLight);
        }
    }

    /// <summary>
    /// Creates and configures an <see cref="ILoggerFactory"/> for the CLI application.
    /// Sets up OpenTelemetry logging, file logging, console logging, log-level filters,
    /// and MCP console logging based on command-line arguments.
    /// </summary>
    internal static ILoggerFactory CreateLoggerFactory(string[] args, CliLoggingOptions loggingOptions, ConsoleLogBufferContext logBufferContext, FileLoggerProvider fileLoggerProvider)
    {
        var consoleLogLevel = loggingOptions.ConsoleLogLevel;

        var isMcpStartCommand = args?.Length >= 2 &&
            ((args[0] == "mcp" && args[1] == "start") || (args[0] == "agent" && args[1] == "mcp"));

        return LoggerFactory.Create(builder =>
        {
            // Always configure OpenTelemetry.
            builder.AddOpenTelemetry(logging =>
            {
                logging.IncludeFormattedMessage = true;
                logging.IncludeScopes = true;
            });

            // Always capture complete CLI session details to disk for diagnostics
            builder.AddProvider(fileLoggerProvider);

            // Configure log-level filters based on --log-level or --debug
            if (consoleLogLevel is not null)
            {
                builder.AddFilter("Aspire.Cli", consoleLogLevel.Value);
                builder.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
            }
            else
            {
                // Default writing debug level logs to file.
                builder.AddFilter<FileLoggerProvider>(null, LogLevel.Debug);

                // These categories are very verbose at Debug; suppress their Debug output by
                // raising the minimum to Information unless an explicit log level is requested.
                builder.AddFilter<FileLoggerProvider>("Microsoft.Extensions.Http.DefaultHttpClientFactory", LogLevel.Information);
                builder.AddFilter<FileLoggerProvider>("Aspire.Cli.Certificates.NativeCertificateToolRunner", LogLevel.Information);
            }

            // Configure console logging based on --verbosity or --debug.
            // When the CLI is hosted by the VS Code extension, stderr is captured line-by-line
            // and surfaced in the Debug Console, so debug logs still need to flow to stderr there;
            // suppressing them only because an extension endpoint is present meant that
            // `--debug` produced no visible output under F5, even though it works in a terminal.
            if (consoleLogLevel is not null && !isMcpStartCommand)
            {
                // Use custom Spectre Console logger for clean debug output to stderr
                builder.AddProvider(new SpectreConsoleLoggerProvider(Console.Error, logBufferContext));
            }

            // For MCP start command, configure console logger to route all logs to stderr
            // This keeps stdout clean for MCP protocol JSON-RPC messages
            if (isMcpStartCommand)
            {
                builder.AddConsole(consoleLogOptions =>
                {
                    // Configure all logs to go to stderr
                    consoleLogOptions.LogToStandardErrorThreshold = LogLevel.Trace;
                });
            }
        });
    }

    internal static async Task<IHost> BuildApplicationAsync(string[] args, CliStartupContext startupContext, Dictionary<string, string?>? configurationValues = null)
    {
        var isCompletion = CompletionInvocation.Matches(args);
        // Source management must not migrate or normalize configuration before a
        // read-only or rejected operation. Existing config commands retain normal startup.
        var deferSettingsWrites = isCompletion ||
            Commands.RootCommand.MatchesCommandPath(args, "template", "source");
        // Check for --non-interactive flag early
        var nonInteractive = HasNonInteractiveOption(args);

        // Check if running MCP start command - all logs should go to stderr to keep stdout clean for MCP protocol
        // Support both old 'mcp start' and new 'agent mcp' commands
        var isMcpStartCommand = args?.Length >= 2 &&
            ((args[0] == "mcp" && args[1] == "start") || (args[0] == "agent" && args[1] == "mcp"));

        var settings = new HostApplicationBuilderSettings
        {
            Configuration = new ConfigurationManager()
        };
        settings.Configuration.AddEnvironmentVariables();

        var builder = Host.CreateEmptyApplicationBuilder(settings);

        // Set up settings with appropriate paths.
        var globalSettingsFilePath = await GetGlobalSettingsPathAsync(
            startupContext.Logger, migrate: !deferSettingsWrites, startupContext.CancellationManager.Token);
        var globalSettingsFile = new FileInfo(globalSettingsFilePath);
        var workingDirectory = new DirectoryInfo(Environment.CurrentDirectory);
        ConfigurationHelper.RegisterSettingsFiles(builder.Configuration, workingDirectory, globalSettingsFile, persistNormalization: !deferSettingsWrites);
        builder.Services.AddSingleton<ConfigSourceService>();

        if (configurationValues is not null)
        {
            // These values are injected by tests and must override ambient user and workspace settings
            // so the test outcome does not depend on configuration files on the developer's machine.
            builder.Configuration.AddInMemoryCollection(configurationValues);
        }

        if (!isCompletion)
        {
            TrySetLocaleOverride(LocaleHelpers.GetLocaleOverride(builder.Configuration), startupContext.Logger, startupContext.ErrorWriter);
            WarnIfGlobalSettingsContainAppHostPath(globalSettingsFile, startupContext.ErrorWriter);
        }

#if !DEBUG
        // Keep general hosted-service shutdown short. Product telemetry has its own awaited budget.
        builder.Services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = TimeSpan.FromMilliseconds(200);
        });
#endif

        // Register the provided logger factory, replacing host defaults
        builder.Services.AddSingleton<ILoggerFactory>(startupContext.LoggerFactory);
        builder.Services.TryAddSingleton(typeof(ILogger<>), typeof(Logger<>));

        // Register the cancellation manager so commands can observe forced-termination signals.
        // It is registered as the existing instance (not a type) so disposal ownership stays with
        // Program.Main, which owns its lifetime via a `using` statement.
        builder.Services.AddSingleton(startupContext.CancellationManager);

        // Register file logger provider for components that write directly to the log file
        builder.Services.AddSingleton(startupContext.FileLoggerProvider);

        // Register the log buffer context so the interaction service can pause logging during prompts
        builder.Services.AddSingleton(startupContext.LogBufferContext);

        // Register logging options so components can read the user's chosen log level
        builder.Services.AddSingleton(startupContext.LoggingOptions);

        // The graceful-shutdown window is the same object as the CCM (CCM owns the OS-signal
        // registration AND the graceful budget/clock/token). Map the consumer-facing interface to
        // the CCM singleton so per-child shutdown ladders depend on the narrow contract rather than
        // the whole signal manager. This is also an existing-instance registration: a factory registration would
        // let the host dispose the CCM, unregistering signal handlers before Program.Main finishes deciding
        // whether cancellation should keep the log.
        builder.Services.AddSingleton<IGracefulShutdownWindow>(startupContext.CancellationManager);

        // Configure OpenTelemetry tracing. TelemetryManager creates separate TracerProvider
        // instances on Initialize(), after command selection:
        // - Azure Monitor provider with filtering (only exports activities with EXTERNAL_TELEMETRY=true)
        // - Profiling provider for explicit startup profiling OTLP export
        // - Diagnostic provider for DEBUG-only diagnostics
        builder.Services.AddSingleton(sp => isCompletion
            ? new TelemetryConfiguration()
            : TelemetryConfiguration.Create(sp.GetRequiredService<IConfiguration>(), args));
        builder.Services.AddSingleton<TelemetryManager>();

        // Shared services.
        builder.Services.AddSingleton<IProcessPathProvider, EnvironmentProcessPathProvider>();
        // Two identity readers coexist by design. `IdentityChannelReader` is constructed early in
        // CliStartupContext so the channel can be logged at startup before DI is fully wired, and it
        // continues to power that early startup log. `IIdentityResolver` is the richer reader that
        // also resolves sidecar/env overrides for version, commit, and the NuGet service index; it
        // powers `CliExecutionContext` identity population.
        builder.Services.AddSingleton<IIdentityChannelReader>(startupContext.IdentityChannelReader);
        builder.Services.AddSingleton<IEnvironment, HostEnvironment>();
        builder.Services.AddSingleton<Aspire.Shared.ITemporaryStorage>(sp => new Aspire.Shared.PrivateTemporaryStorage(
            sp.GetRequiredService<CliExecutionContext>().AspireHomeDirectory.FullName,
            sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddSingleton<IWindowsRegistryReader>(sp =>
        {
            var environment = sp.GetRequiredService<IEnvironment>();
            return environment.IsWindows()
                ? new WindowsRegistryReader()
                : new NullWindowsRegistryReader();
        });
        builder.Services.AddSingleton<WingetFirstRunProbe>();
        builder.Services.AddSingleton<IIdentityResolver>(sp =>
        {
            // Binary dir is the directory containing the running executable.
            // We pass it explicitly because the sidecar reader resolves the
            // sidecar path relative to it (<binaryDir>/.aspire-install.json).
            //
            // This is the right anchor for every shipping install route because
            // IProcessPathProvider resolves to the actual native CLI binary
            // that is running, and each route either co-locates its sidecar next
            // to that binary or intentionally ships none (see
            // docs/specs/install-routes.md):
            //   - dotnet tool: the RID-specific tool nupkg payload-embeds
            //     .aspire-install.json next to the native binary (staged by
            //     Aspire.Cli.csproj _PreparePreBuiltCliBinaryForPackTool), so
            //     ProcessPath points at the payload binary and the sidecar is found.
            //   - npm: eng/clipack/npm/aspire.js spawns the extracted native binary
            //     directly (child_process.spawn), so ProcessPath is that native exe.
            //     The npm package consumes the sidecar-free shared archive and there
            //     is no npm install source, so no sidecar is found and identity falls
            //     back to the assembly stamp — correct for an official npm build.
            //   - managed-host launch (dotnet aspire.dll in tests/dev) or a null
            //     ProcessPath: the resolver simply skips the sidecar layer and the
            //     env → assembly → terminal default fallbacks still apply.
            var processPathProvider = sp.GetRequiredService<IProcessPathProvider>();
            var binaryDir = processPathProvider.ProcessPath is { Length: > 0 } p
                ? Path.GetDirectoryName(p)
                : null;
            return new IdentityResolver(
                sp.GetRequiredService<IInstallSidecarReader>(),
                typeof(Program).Assembly,
                binaryDir,
                sp.GetRequiredService<IEnvironment>());
        });
        builder.Services.AddSingleton(sp =>
        {
            // Use the resolver overload so env/sidecar overrides apply to
            // version, commit, and the nuget service-index URL — not just
            // the channel. The IdentityChannelReader registered above
            // continues to serve callers that only need the channel string.
            var resolver = sp.GetRequiredService<IIdentityResolver>();
            return BuildCliExecutionContext(
                startupContext.LoggingOptions.DebugMode,
                startupContext.LoggingOptions.ConsoleLogLevel,
                startupContext.LoggingOptions.LogsDirectory,
                startupContext.LoggingOptions.LogFilePath,
                resolver,
                fileLoggerProvider: startupContext.FileLoggerProvider);
        });
        builder.Services.AddSingleton(s => new ConsoleEnvironment(
            BuildAnsiConsole(s, Console.Out),
            BuildAnsiConsole(s, Console.Error),
            Console.In));
        builder.Services.AddSingleton(s => s.GetRequiredService<ConsoleEnvironment>().Out);
        builder.Services.AddSingleton<ICliHostEnvironment>(provider =>
        {
            var configuration = provider.GetRequiredService<IConfiguration>();
            return new CliHostEnvironment(configuration, nonInteractive || isCompletion);
        });
        builder.Services.AddSingleton(TimeProvider.System);
        AddInteractionServices(builder, enableExtension: !isCompletion);
        builder.Services.AddSingleton<IAppHostCandidateFinder, AppHostCandidateFinder>();
        builder.Services.AddSingleton<IProjectLocator, ProjectLocator>();
        builder.Services.AddSingleton<ISolutionLocator, SolutionLocator>();
        builder.Services.AddSingleton<ILanguageService, LanguageService>();
        builder.Services.AddSingleton<IScaffoldingService, ScaffoldingService>();
        builder.Services.AddSingleton<FallbackProjectParser>();
        builder.Services.AddSingleton<IProjectUpdater, ProjectUpdater>();
        builder.Services.AddSingleton<RepositoryToolUpdater>();
        builder.Services.AddSingleton<INewCommandPrompter, NewCommandPrompter>();
        builder.Services.AddSingleton<ITemplateVersionPrompter>(sp => (ITemplateVersionPrompter)sp.GetRequiredService<INewCommandPrompter>());
        builder.Services.AddSingleton<IAddCommandPrompter, AddCommandPrompter>();
        builder.Services.AddSingleton<IPublishCommandPrompter, PublishCommandPrompter>();
        builder.Services.AddSingleton<ICertificateService, CertificateService>();
        builder.Services.AddSingleton<IConfigurationService>(sp => new ConfigurationService(
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<CliExecutionContext>(),
            globalSettingsFile,
            sp.GetRequiredService<ILogger<ConfigurationService>>()));
        builder.Services.AddSingleton<IFeatures, Features>();
        builder.Services.AddTelemetryServices();
        builder.Services.AddTransient<IChildProcessFactory, CliChildProcessFactory>();
        // Windows-only crash-time safety net for interactive children spawned by CliChildProcessFactory
        // is ProcessStartInfo.KillOnParentExit: the runtime assigns them to a kill-on-close job that
        // the OS closes on process exit, terminating children that haven't already exited (e.g.
        // orphaned tsx after the CLI crashes). On non-Windows, process-group reparenting + ordinary
        // signal delivery cover the same case, so nothing is needed.
        builder.Services.AddTransient<LayoutProcessRunner>();
        builder.Services.AddTransient<ProcessTreeGracefulShutdownService>();
        builder.Services.AddSingleton<IProcessIdentityProvider, ProcessIdentityProvider>();
        builder.Services.AddSingleton(_ => TrayProtocolOutput.CreateStandardOutput());
        // Forward the interface to the existing concrete service so consumers can depend on the
        // abstraction (used by AppHostServerSession + GuestLaunchOptions in the aspire run path).
        builder.Services.AddTransient<IProcessTreeGracefulShutdownSignaler>(sp => sp.GetRequiredService<ProcessTreeGracefulShutdownService>());
        // Forward the AppHost-stop abstraction to the same concrete service.
        builder.Services.AddTransient<IAppHostStopper>(sp => sp.GetRequiredService<ProcessTreeGracefulShutdownService>());
        // On-demand collector for AppHost trees whose launching CLI has died (used by `aspire ps` and `aspire stop --all`).
        builder.Services.AddTransient<OrphanedAppHostCollector>();

        // Register certificate tool runner - uses native CertificateManager directly (no subprocess needed)
        builder.Services.AddSingleton(sp =>
        {
            var environment = sp.GetRequiredService<IEnvironment>();
            var nssDbOverride = CertificateConfiguration.ResolveNssDbOverride(
                sp.GetRequiredService<IConfiguration>());

            return CertificateManager.Create(
                sp.GetRequiredService<ILogger<NativeCertificateToolRunner>>(),
                environment,
                sp.GetRequiredService<Aspire.Shared.ITemporaryStorage>(),
                nssDbOverride);
        });
        builder.Services.AddSingleton<ICertificateToolRunner, NativeCertificateToolRunner>();

        builder.Services.AddTransient<IDotNetCliRunner, DotNetCliRunner>();
        builder.Services.AddSingleton<IDiskCache, DiskCache>();
        builder.Services.AddSingleton<IAppHostInfoDiskCache, AppHostInfoDiskCache>();
        builder.Services.AddSingleton<IAppHostInfoResolver, AppHostInfoResolver>();
        builder.Services.AddSingleton<IDotNetSdkInstaller, DotNetSdkInstaller>();
        builder.Services.AddTransient<IAppHostCliBackchannel, AppHostCliBackchannel>();

        // Register both NuGetPackageCache implementations - factory chooses based on embedded bundle
        builder.Services.AddSingleton<NuGetPackageCache>();
        builder.Services.AddSingleton<BundleNuGetPackageCache>();
        builder.Services.AddSingleton<INuGetPackageCache>(sp =>
        {
            if (sp.GetRequiredService<IBundleService>().IsBundle)
            {
                return sp.GetRequiredService<BundleNuGetPackageCache>();
            }

            // Fall back to SDK-based cache
            return sp.GetRequiredService<NuGetPackageCache>();
        });

        builder.Services.AddSingleton<NuGetPackagePrefetcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<NuGetPackagePrefetcher>());
        builder.Services.AddSingleton<AuxiliaryBackchannelMonitor>();
        builder.Services.AddSingleton<IAuxiliaryBackchannelMonitor>(sp => sp.GetRequiredService<AuxiliaryBackchannelMonitor>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<AuxiliaryBackchannelMonitor>());
        builder.Services.AddTransient<AppHostConnectionResolver>();
        builder.Services.AddSingleton<ICliUpdateNotifier, CliUpdateNotifier>();
        builder.Services.AddSingleton<IPackagingService, PackagingService>();
        builder.Services.AddSingleton<IBundlePayloadProvider, EmbeddedBundlePayloadProvider>();
        builder.Services.AddSingleton<IInstallSidecarReader, InstallSidecarReader>();
        builder.Services.AddSingleton<InstallSourceDetector>();
        builder.Services.AddSingleton<IPeerInstallProbe, PeerInstallProbe>();
        builder.Services.AddSingleton<IInstallationCandidateSource, PathInstallationCandidateSource>();
        builder.Services.AddSingleton<IInstallationCandidateSource, ReleasePrefixInstallationCandidateSource>();
        builder.Services.AddSingleton<IInstallationCandidateSource, DogfoodInstallationCandidateSource>();
        builder.Services.AddSingleton<IInstallationCandidateSource, DotnetToolStoreInstallationCandidateSource>();
        builder.Services.AddSingleton<IInstallationDiscovery, InstallationDiscovery>();
        builder.Services.AddSingleton<IBundleService, BundleService>();
        builder.Services.AddSingleton<ProfileCaptureState>();
        builder.Services.AddSingleton<ProfileCaptureService>();
        builder.Services.AddSingleton<IAppHostServerProjectFactory, AppHostServerProjectFactory>();
        builder.Services.AddSingleton<IAppHostServerSessionFactory, AppHostServerSessionFactory>();
        builder.Services.AddSingleton<ICliDownloader, CliDownloader>();
        builder.Services.AddSingleton<IFirstTimeUseNoticeSentinel>(_ => new FirstTimeUseNoticeSentinel(GetUsersAspirePath()));
        builder.Services.AddSingleton<IBannerService, BannerService>();
        builder.Services.AddSingleton<ResourceColorMap>();
        builder.Services.AddMemoryCache();

        AddDocumentationServices(builder.Services);

        // Bundle layout services (for polyglot apphost without .NET SDK).
        // Registered before NuGetPackageCache so the factory can choose implementation.
        builder.Services.AddSingleton<ILayoutDiscovery, LayoutDiscovery>();
        builder.Services.AddSingleton<INuGetClient, NuGetClient>();
        builder.Services.AddSingleton<BundleNuGetService>();

        // Git repository operations.
        builder.Services.AddSingleton<IGitRepository, GitRepository>();
        builder.Services.AddSingleton<IGitCommandRunner, GitCommandRunner>();
        builder.Services.AddSingleton<IGitClient, GitClient>();

        // OpenCode CLI operations.
        builder.Services.AddSingleton<IOpenCodeCliRunner, OpenCodeCliRunner>();

        // Claude Code CLI operations.
        builder.Services.AddSingleton<IClaudeCodeCliRunner, ClaudeCodeCliRunner>();

        // VS Code CLI operations.
        builder.Services.AddSingleton<IVsCodeCliRunner, VsCodeCliRunner>();

        // Npm and Playwright CLI operations.
        builder.Services.AddSingleton<INpmRunner, NpmRunner>();
        if (OperatingSystem.IsMacOS())
        {
            // The Sigstore TUF CDN (tuf-repo-cdn.sigstore.dev) only accepts TLS 1.3, and the default
            // macOS TLS backend in .NET 11 fails the handshake with SecureTransport error -9836, which
            // surfaces as an npm provenance AttestationParseFailed. The CDN fronts the public GCS bucket
            // below, which still accepts TLS 1.2. Fetching from the bucket is safe because every TUF
            // metadata file and target is verified against the embedded Sigstore root, not the transport.
            // Remove this once the macOS TLS backend negotiates TLS 1.3. The DI container disposes it,
            // since TufTrustRootProvider does not dispose a repository that it was given.
            // See https://github.com/microsoft/aspire/issues/23026.
            builder.Services.AddSingleton<ITufRepository>(_ =>
            {
                var repositoryUrl = new Uri("https://storage.googleapis.com/sigstore-tuf-root/");
                return new HttpTufRepository(repositoryUrl, new Uri(repositoryUrl, "targets/"));
            });
        }
        builder.Services.AddSingleton<ITrustRootProvider>(serviceProvider =>
        {
            var tufRepository = serviceProvider.GetService<ITufRepository>();
            var executionContext = serviceProvider.GetRequiredService<CliExecutionContext>();
            var logger = serviceProvider.GetRequiredService<ILogger<TufTrustRootProvider>>();
            // Building the command tree resolves this provider even during completion.
            // TUF initialization seeds the cache, so completion must use memory to avoid disk writes.
            try
            {
                ITufCache cache = isCompletion
                    ? new InMemoryTufCache()
                    : new FileSystemTufCache(Path.Combine(executionContext.CacheDirectory.FullName, "tuf"));

                return new TufTrustRootProvider(
                    TufTrustRootProvider.ProductionUrl,
                    new TufTrustRootProviderOptions { Cache = cache, Repository = tufRepository });
            }
            catch (Exception ex) when (!isCompletion && ex is IOException or UnauthorizedAccessException)
            {
                // Work around https://github.com/mitchdenny/sigstore-dotnet/issues/47.
                // Tuf 1.1.0 can throw while seeding an existing Windows cache directory whose ACL
                // denies file creation. Keep verification enabled and lose only disk persistence.
                logger.LogWarning(
                    ex,
                    "Unable to initialize the TUF disk cache. Using an in-memory cache for this process.");

                return new TufTrustRootProvider(
                    TufTrustRootProvider.ProductionUrl,
                    new TufTrustRootProviderOptions { Cache = new InMemoryTufCache(), Repository = tufRepository });
            }
        });
        builder.Services.AddSingleton(serviceProvider =>
            new SigstoreVerifier(serviceProvider.GetRequiredService<ITrustRootProvider>()));
        builder.Services.AddHttpClient<INpmProvenanceChecker, SigstoreNpmProvenanceChecker>();
        builder.Services.AddSingleton<IPlaywrightCliRunner, PlaywrightCliRunner>();
        builder.Services.AddSingleton<PlaywrightCliInstaller>();
        builder.Services.AddSingleton<IAgentClient, CopilotAgentClient>();
        builder.Services.AddSingleton<IAgentClient, ClaudeCodeAgentClient>();
        builder.Services.AddSingleton<IAgentClient, OpenCodeAgentClient>();

        // Agent environment detection.
        builder.Services.AddSingleton<IAgentEnvironmentDetector, AgentEnvironmentDetector>();
        builder.Services.AddSingleton<ICopilotCliRunner, CopilotCliRunner>();
        builder.Services.AddSingleton<ICopilotAppInstallationDetector, CopilotAppInstallationDetector>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentEnvironmentScanner, VsCodeAgentEnvironmentScanner>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentEnvironmentScanner, CopilotAgentEnvironmentScanner>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentEnvironmentScanner, OpenCodeAgentEnvironmentScanner>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentEnvironmentScanner, ClaudeCodeAgentEnvironmentScanner>());

        // Agent telemetry hook configuration.
        builder.Services.AddSingleton<Aspire.Cli.Agents.Hooks.ITelemetryHookConfigurator, Aspire.Cli.Agents.Hooks.TelemetryHookConfigurator>();

        // Template factories.
        builder.Services.AddSingleton<TemplateNuGetConfigService>();
        builder.Services.AddSingleton<ITemplateProvider, TemplateProvider>();
        builder.Services.AddSingleton<TemplateSourceStore>();
        builder.Services.AddSingleton<ConfiguredTemplateSourceService>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITemplateFactory, DotNetTemplateFactory>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITemplateFactory, CliTemplateFactory>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITemplateFactory, TemplateEngineFactory>());

        // Language discovery for polyglot support.
        builder.Services.AddSingleton<ILanguageDiscovery, DefaultLanguageDiscovery>();

        // AppHost project handlers.
        builder.Services.AddSingleton<DotNetAppHostProject>();
        builder.Services.AddSingleton<Func<LanguageInfo, GuestAppHostProject>>(sp =>
        {
            return language => ActivatorUtilities.CreateInstance<GuestAppHostProject>(sp, language);
        });
        builder.Services.AddSingleton<IAppHostProjectFactory, AppHostProjectFactory>();

        // Environment checking services.
        builder.Services.AddSingleton<IEnvironmentCheck, AspireVersionCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, ConfigSourceCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, OperatingSystemCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, WslEnvironmentCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, DotNetSdkCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, TypeScriptAppHostToolingCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, GoAppHostToolingCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, DeprecatedWorkloadCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, DevCertsCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, ContainerRuntimeCheck>();
        builder.Services.AddSingleton<IDcpConnectionChecker, DcpConnectionChecker>();
        builder.Services.AddSingleton<IEnvironmentCheck, DcpConnectionHealthCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, DeprecatedAgentConfigCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, LegacyTelemetryHookCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, LegacySettingsFileCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, PendingMigrationsCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, AspireSkillsCheck>();
        builder.Services.AddSingleton<IEnvironmentCheck, VsCodeExtensionCheck>();
        builder.Services.AddSingleton<IEnvironmentChecker, EnvironmentChecker>();

        // MCP server transport factory - creates transport only when needed to avoid
        // capturing stdin/stdout before the MCP server command is actually executed.
        builder.Services.AddSingleton<IMcpTransportFactory, StdioMcpTransportFactory>();

        // Commands.
        builder.Services.AddSingleton<IProcessExit, EnvironmentProcessExit>();
        builder.Services.AddSingleton<LauncherWatchdog>();
        builder.Services.AddSingleton<CommonCommandServices>();
        builder.Services.AddSingleton<ResourceWaitService>();
        builder.Services.AddSingleton<AppHostConfigurationProjector>();
        builder.Services.AddTransient<AppHostLauncher>();
        builder.Services.AddTransient<DcpWorkloadCleanupService>();
        builder.Services.AddTransient<NewCommand>();
        builder.Services.AddTransient<InitCommand>();
        builder.Services.AddTransient<RunCommand>();
        builder.Services.AddTransient<TestCommand>();
        builder.Services.AddTransient<StopCommand>();
        builder.Services.AddTransient<StartCommand>();
        builder.Services.AddTransient<WaitCommand>();
        builder.Services.AddTransient<LsCommand>();
        builder.Services.AddTransient<ResourceCommand>();
        builder.Services.AddTransient<PsCommand>();
        builder.Services.AddTransient<DescribeCommand>();
        builder.Services.AddTransient<LogsCommand>();
        builder.Services.AddTransient<IntegrationPackageSearchService>();
        builder.Services.AddTransient<IntegrationCommand>();
        builder.Services.AddTransient<IntegrationListCommand>();
        builder.Services.AddTransient<IntegrationSearchCommand>();
        builder.Services.AddTransient<TerminalCommand>();
        builder.Services.AddTransient<TerminalResourceResolver>();
        builder.Services.AddTransient<TerminalAttachCommand>();
        builder.Services.AddTransient<TerminalPsCommand>();
        builder.Services.AddTransient<TerminalTapeCommand>();
        builder.Services.AddTransient<TerminalTapePlayCommand>();
        builder.Services.AddTransient<AddCommand>();
        builder.Services.AddTransient<PublishCommand>();
        builder.Services.AddTransient<ConfigCommand>();
        builder.Services.AddTransient<TemplateManagementCommand>();
        builder.Services.AddTransient<CompletionsCommand>();
        builder.Services.AddTransient<CacheCommand>();
        builder.Services.AddTransient<CertificatesCommand>();
        builder.Services.AddTransient<CertificatesCleanCommand>();
        builder.Services.AddTransient<CertificatesTrustCommand>();
        builder.Services.AddTransient<DoctorCommand>();
        builder.Services.AddTransient<DashboardCommand>();
        builder.Services.AddTransient<DashboardRunCommand>();
        builder.Services.AddTransient<TrayCommand>();
        builder.Services.AddTransient<TrayStartCommand>();
        builder.Services.AddTransient<TrayStopCommand>();
        builder.Services.AddTransient<TrayLifecycleService>();
        builder.Services.AddTransient<UpdateCommand>();
        builder.Services.AddTransient<DeployCommand>();
        builder.Services.AddTransient<DestroyCommand>();
        builder.Services.AddTransient<DoCommand>();
        builder.Services.AddTransient<McpCommand>();
        builder.Services.AddTransient<McpStartCommand>();
        builder.Services.AddTransient<McpInitCommand>();
        builder.Services.AddTransient<McpToolsCommand>();
        builder.Services.AddTransient<McpCallCommand>();
        builder.Services.AddTransient<AgentCommand>();
        builder.Services.AddTransient<AgentMcpCommand>();
        builder.Services.AddTransient<AgentInitCommand>();
        builder.Services.AddTransient<AgentTelemetryCommand>();
        builder.Services.AddSingleton<Agents.Hooks.AgentTelemetryHook>();
        builder.Services.AddTransient<TelemetryCommand>();
        builder.Services.AddTransient<TelemetryLogsCommand>();
        builder.Services.AddTransient<TelemetrySpansCommand>();
        builder.Services.AddTransient<TelemetryTracesCommand>();
        builder.Services.AddTransient<ExportCommand>();
        builder.Services.AddTransient<ApiCommand>();
        builder.Services.AddTransient<ApiListCommand>();
        builder.Services.AddTransient<ApiSearchCommand>();
        builder.Services.AddTransient<ApiGetCommand>();
        builder.Services.AddTransient<DocsCommand>();
        builder.Services.AddTransient<DocsListCommand>();
        builder.Services.AddTransient<DocsSearchCommand>();
        builder.Services.AddTransient<DocsGetCommand>();
        builder.Services.AddTransient<SecretCommand>();
        builder.Services.AddTransient<SecretSetCommand>();
        builder.Services.AddTransient<SecretGetCommand>();
        builder.Services.AddTransient<SecretListCommand>();
        builder.Services.AddTransient<SecretPathCommand>();
        builder.Services.AddTransient<SecretDeleteCommand>();
        builder.Services.AddTransient<AspireSecretsStoreResolver>();
        builder.Services.AddTransient<SdkCommand>();
        builder.Services.AddTransient<SdkGenerateCommand>();
        builder.Services.AddTransient<SdkDumpCommand>();
        builder.Services.AddTransient<SdkExportCommand>();
        builder.Services.AddTransient<RestoreCommand>();
        builder.Services.AddSingleton<IMigration, TypeScriptAppHostMigration>();
        builder.Services.AddTransient<SetupCommand>();
#if DEBUG
        builder.Services.AddTransient<RenderCommand>();
#endif
        builder.Services.AddTransient<RootCommand>();
        builder.Services.AddTransient<ExtensionInternalCommand>();

        var app = builder.Build();
        return app;
    }

    private static DirectoryInfo GetHivesDirectory(string? processPath = null)
    {
        var homeDirectory = GetUsersAspirePath(processPath);
        var hivesDirectory = Path.Combine(homeDirectory, "hives");
        return new DirectoryInfo(hivesDirectory);
    }

    private static DirectoryInfo GetSdksDirectory(string? processPath = null)
    {
        var homeDirectory = GetUsersAspirePath(processPath);
        var sdksPath = Path.Combine(homeDirectory, "sdks");
        return new DirectoryInfo(sdksPath);
    }

    internal static void AddDocumentationServices(IServiceCollection services)
    {
        services.AddSingleton<IDocsCache, DocsCache>();
        services.AddHttpClient<IDocsFetcher, DocsFetcher>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });
        services.AddSingleton<IDocsIndexService, DocsIndexService>();
        services.AddSingleton<IDocsSearchService, DocsSearchService>();
        services.AddSingleton<IApiDocsCache, ApiDocsCache>();
        services.AddHttpClient<IApiDocsFetcher, ApiDocsFetcher>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All });
        services.AddSingleton<IApiDocsIndexService, ApiDocsIndexService>();
    }

    internal static CliExecutionContext BuildCliExecutionContext(bool debugMode, LogLevel? consoleLogLevel, string logsDirectory, string logFilePath, IIdentityResolver identityResolver, string? processPath = null, FileLoggerProvider? fileLoggerProvider = null)
    {
        ArgumentNullException.ThrowIfNull(identityResolver);

        var workingDirectory = new DirectoryInfo(Environment.CurrentDirectory);
        var hivesDirectory = GetHivesDirectory(processPath);
        var cacheDirectory = GetCacheDirectory(processPath);
        var sdksDirectory = GetSdksDirectory(processPath);
        var packagesDirectory = GetPackagesDirectory(processPath);
        var aspireHomeDirectory = new DirectoryInfo(GetUsersAspirePath(processPath));

        var channel = identityResolver.ResolveChannel();
        var version = identityResolver.ResolveVersion();
        var commit = identityResolver.ResolveCommit();
        var nugetServiceIndexOverride = identityResolver.ResolveNuGetServiceIndexOverride();
        var packagesOverride = identityResolver.ResolvePackagesDirectory();

        static bool IsOverride(IdentitySource source) => source is IdentitySource.Environment or IdentitySource.Sidecar;
        var identityOverridden = IsOverride(channel.Source) || IsOverride(version.Source) || IsOverride(commit.Source) || IsOverride(nugetServiceIndexOverride.Source) || IsOverride(packagesOverride.Source);

        // Installer-authored channel/version/commit fields describe the installed CLI and should not
        // be presented as diagnostic emulation. Environment variables always require a notice, as do
        // the sidecar-only package and service-index knobs used to redirect package resolution.
        static bool IsEnvironmentOverride(IdentitySource source) => source is IdentitySource.Environment;
        static bool IsDeveloperSidecarOverride(IdentitySource source) => source is IdentitySource.Sidecar;
        var identityOverrideNoticeRequired =
            IsEnvironmentOverride(channel.Source) ||
            IsEnvironmentOverride(version.Source) ||
            IsEnvironmentOverride(commit.Source) ||
            IsEnvironmentOverride(nugetServiceIndexOverride.Source) ||
            IsEnvironmentOverride(packagesOverride.Source) ||
            IsDeveloperSidecarOverride(nugetServiceIndexOverride.Source) ||
            IsDeveloperSidecarOverride(packagesOverride.Source);

        // A null/whitespace value means "no override"; only materialize a DirectoryInfo when a real
        // path was supplied. PackagingService validates existence + uniqueness when it consumes this.
        var identityPackagesDirectory = string.IsNullOrWhiteSpace(packagesOverride.Value)
            ? null
            : new DirectoryInfo(packagesOverride.Value);

        return new CliExecutionContext(
            workingDirectory,
            hivesDirectory,
            cacheDirectory,
            sdksDirectory,
            new DirectoryInfo(logsDirectory),
            logFilePath,
            identityChannel: channel.Value,
            identityVersion: version.Value,
            identityCommit: commit.Value,
            nugetServiceIndexOverride: nugetServiceIndexOverride.Value,
            identityOverridden: identityOverridden,
            identityPackagesDirectory: identityPackagesDirectory,
            identityOverrideNoticeRequired: identityOverrideNoticeRequired,
            debugMode: debugMode,
            consoleLogLevel: consoleLogLevel,
            packagesDirectory: packagesDirectory,
            aspireHomeDirectory: aspireHomeDirectory)
        {
            FileLoggerProvider = fileLoggerProvider
        };
    }

    private static DirectoryInfo GetCacheDirectory(string? processPath = null)
    {
        var homeDirectory = GetUsersAspirePath(processPath);
        var cacheDirectoryPath = Path.Combine(homeDirectory, "cache");
        return new DirectoryInfo(cacheDirectoryPath);
    }

    private static DirectoryInfo GetPackagesDirectory(string? processPath = null)
    {
        var homeDirectory = GetUsersAspirePath(processPath);
        var packagesDirectoryPath = Path.Combine(homeDirectory, "packages");
        return new DirectoryInfo(packagesDirectoryPath);
    }

    private static void TrySetLocaleOverride(string? localeOverride, ILogger logger, IStartupErrorWriter errorWriter)
    {
        if (localeOverride is not null)
        {
            var result = LocaleHelpers.TrySetLocaleOverride(localeOverride);

            string errorMessage;
            switch (result)
            {
                case SetLocaleResult.Success:
                    return;
                case SetLocaleResult.InvalidLocale:
                    errorMessage = string.Format(CultureInfo.CurrentCulture, ErrorStrings.UnsupportedLocaleProvided, localeOverride, string.Join(", ", LocaleHelpers.SupportedLocales));
                    break;
                case SetLocaleResult.UnsupportedLocale:
                    errorMessage = string.Format(CultureInfo.CurrentCulture, ErrorStrings.InvalidLocaleProvided, localeOverride);
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected result: {result}");
            }

            logger.LogError("Locale override failed: {ErrorMessage}", errorMessage);
            errorWriter.WriteLine(errorMessage);
        }
    }

    internal static async Task DisplayFirstTimeUseNoticeIfNeededAsync(IServiceProvider serviceProvider, string[] args, CancellationToken cancellationToken = default)
    {
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();
        var isInformationalCommand = CommonOptionNames.IsInformationalInvocation(args);
        var isMachineReadableOutput = HasMachineReadableOutput(args);
        var noLogo = ContainsRootOption(args, a => a == CommonOptionNames.NoLogo)
            || configuration.GetBool(CliConfigNames.NoLogo, defaultValue: false)
            || isInformationalCommand
            || isMachineReadableOutput;
        var showBanner = ContainsRootOption(args, a => a == CommonOptionNames.Banner);

        var sentinel = serviceProvider.GetRequiredService<IFirstTimeUseNoticeSentinel>();
        var isFirstRun = !sentinel.Exists();

        var hostEnvironment = serviceProvider.GetRequiredService<ICliHostEnvironment>();

        // Show banner if explicitly requested OR on first run (unless suppressed by noLogo).
        // Always require interactive output support — the animated banner uses Spectre.Console's Live display
        // which manipulates the cursor and fails when console handles are invalid (e.g., stdout is redirected).
        if ((showBanner || (isFirstRun && !noLogo)) && hostEnvironment.SupportsInteractiveOutput && !HasProtocolOutput(args))
        {
            var bannerService = serviceProvider.GetRequiredService<IBannerService>();
            await bannerService.DisplayBannerAsync(cancellationToken);
        }

        // Only show telemetry notice on first run (not when banner is explicitly requested)
        if (isFirstRun)
        {
            if (!noLogo)
            {
                // Write to stderr to avoid interfering with tools that parse stdout
                var consoleEnvironment = serviceProvider.GetRequiredService<ConsoleEnvironment>();
                var interactionService = serviceProvider.GetRequiredService<IInteractionService>();

                const string telemetryUrl = "https://aka.ms/aspire/cli-telemetry";

                consoleEnvironment.Error.WriteLine();
                consoleEnvironment.Error.MarkupLine(string.Format(CultureInfo.CurrentCulture, RootCommandStrings.FirstTimeUseTelemetryNotice, MarkupHelpers.SafeLink(interactionService, telemetryUrl)));
                consoleEnvironment.Error.WriteLine();
            }

            // Don't persist the sentinel for informational commands (--version, --help, etc.)
            // or for machine-readable invocations (--format json, including the hidden
            // `doctor --self --format json` peer probe). Otherwise an automation invocation
            // or peer probe — which deliberately suppressed the user-facing notice — would
            // silently consume the first-run slot, and the next interactive invocation by
            // the same user would never see the telemetry notice.
            if (!isInformationalCommand && !isMachineReadableOutput)
            {
                sentinel.CreateIfNotExists();
            }
        }

        // Surface a notice whenever the CLI is emulating another build via ASPIRE_CLI_* env vars
        // or developer-only sidecar overrides, so a diagnostic run is never mistaken for a real install.
        // This is independent of first-run/banner state but is suppressed for machine-readable
        // output so structured payloads stay clean. Written to stderr for the same reason.
        var executionContext = serviceProvider.GetRequiredService<CliExecutionContext>();
        if (executionContext.IdentityOverrideNoticeRequired && !isMachineReadableOutput)
        {
            var consoleEnvironment = serviceProvider.GetRequiredService<ConsoleEnvironment>();
            var interactionService = serviceProvider.GetRequiredService<IInteractionService>();
            var notice = string.Format(
                CultureInfo.CurrentCulture,
                RootCommandStrings.IdentityOverrideNotice,
                executionContext.IdentityChannel,
                executionContext.IdentityVersion);

            // Route through the interaction service with a warning icon, but force the notice
            // to stderr (ConsoleOutput.Error) so it never contaminates stdout for callers that
            // parse it. The surrounding blank lines stay on the same stderr stream for spacing.
            consoleEnvironment.Error.WriteLine();
            interactionService.DisplayWarning($"[yellow]{notice.EscapeMarkup()}[/]", allowMarkup: true, consoleOverride: ConsoleOutput.Error);
            consoleEnvironment.Error.WriteLine();
        }
    }

    internal static bool HasNonInteractiveOption(string[] args)
    {
        if (!ContainsRootOption(args, static arg =>
                arg == CommonOptionNames.NonInteractive ||
                arg.StartsWith(CommonOptionNames.NonInteractive + "=", StringComparison.Ordinal) ||
                arg.StartsWith(CommonOptionNames.NonInteractive + ":", StringComparison.Ordinal)))
        {
            return false;
        }

        // Use the parser's boolean binding rules before the full command tree is available.
        var option = new Option<bool>(RootCommand.NonInteractiveOption.Name);
        var command = new Command("aspire")
        {
            Options = { option },
            TreatUnmatchedTokensAsErrors = false
        };
        var parseResult = command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        return parseResult.Errors.Count == 0 && parseResult.GetValue(option);
    }

    private static bool ContainsRootOption(string[]? args, Func<string, bool> predicate)
    {
        foreach (var arg in args ?? [])
        {
            if (arg == "--")
            {
                return false;
            }

            if (predicate(arg))
            {
                return true;
            }
        }

        return false;
    }

    // Machine-readable output flags should never have welcome/telemetry text
    // interleaved with the structured payload. Stop at the command argument
    // delimiter so application/resource arguments named like CLI flags don't
    // accidentally suppress the first-run experience.
    private static bool HasMachineReadableOutput(string[] args)
    {
        if (HasProtocolOutput(args))
        {
            return true;
        }

        if (IsLegacyExtensionGetAppHostsCommand(args))
        {
            return true;
        }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                return false;
            }

            if (arg.Equals("--format=json", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--format=mermaid", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // `--load-arguments` is treated as machine-readable specifically because of the
            // `aspire resource <name> <command> --load-arguments` contract: that flag emits the
            // dynamic argument-metadata JSON the VS Code extension parses. If a future command
            // reuses the flag name with different semantics, that command should opt out here
            // explicitly so its output is not silently treated as JSON.
            if (arg.Equals("--json", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("--load-arguments", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (arg.Equals("--format", StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && (args[i + 1].Equals("json", StringComparison.OrdinalIgnoreCase) ||
                    args[i + 1].Equals("mermaid", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasProtocolOutput(string[] args)
    {
        if (ContainsRootOption(args, arg => arg == "--protocol-version" || arg.StartsWith("--protocol-version=", StringComparison.Ordinal)))
        {
            return true;
        }

        var isPs = false;
        for (var i = 0; i < args.Length && args[i] != "--"; i++)
        {
            isPs |= args[i] == "ps";
            if (isPs && (args[i].Equals("--output=snapshot", StringComparison.OrdinalIgnoreCase)
                || (args[i] == "--output" && i + 1 < args.Length && args[i + 1].Equals("snapshot", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLegacyExtensionGetAppHostsCommand(string[] args)
    {
        return args.Length >= 2
            && args[0].Equals("extension", StringComparison.OrdinalIgnoreCase)
            && args[1].Equals("get-apphosts", StringComparison.OrdinalIgnoreCase);
    }

    private static IAnsiConsole BuildAnsiConsole(IServiceProvider serviceProvider, TextWriter writer)
    {
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();
        var hostEnvironment = serviceProvider.GetRequiredService<ICliHostEnvironment>();
        var isPlayground = CliHostEnvironment.IsPlaygroundMode(configuration);
        var supportsAnsi = hostEnvironment.SupportsAnsi;
        var supportsInteractiveOutput = hostEnvironment.SupportsInteractiveOutput;
        var usePlaygroundFormatting = isPlayground && supportsAnsi && supportsInteractiveOutput;

        // Create custom output that handles width detection better in CI environments
        // and encapsulates ASPIRE_CONSOLE_WIDTH environment variable handling
        var output = new AspireAnsiConsoleOutput(writer, configuration);

        var settings = new AnsiConsoleSettings()
        {
            Ansi = supportsAnsi ? AnsiSupport.Yes : AnsiSupport.No,
            Interactive = supportsInteractiveOutput ? InteractionSupport.Detect : InteractionSupport.No,
            ColorSystem = supportsAnsi ? ColorSystemSupport.EightBit : ColorSystemSupport.NoColors,
            Out = output,
        };

        if (usePlaygroundFormatting)
        {
            settings.Interactive = InteractionSupport.Yes;

            // Enrichers interfere with interactive playground experience so
            // this suppresses the default enrichers so that the CLI experience
            // is more like what we would get in an interactive experience.
            settings.Enrichment.UseDefaultEnrichers = false;
            settings.Enrichment.Enrichers = new()
            {
                new AspirePlaygroundEnricher()
            };
        }

        return AnsiConsole.Create(settings);
    }

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (ProcessSupervisor.IsSupervisor)
        {
            await ProcessSupervisor.RunAsync().ConfigureAwait(false);
            return Environment.ExitCode;
        }

        if (CompletionInvocation.Matches(args))
        {
            return await InvokeCompletionAsync(args, Console.Out, Console.Error).ConfigureAwait(false);
        }

        var reportedTelemetryMode = TelemetryManager.ConfigureExporterForProcess(
            AgentTelemetryInvocation.Matches(args),
            CIEnvironmentDetector.IsCIEnvironment(new HostEnvironment()));

        // Re-enable CTRL+C delivery for ourselves and any process we subsequently spawn.
        // Per https://learn.microsoft.com/windows/console/setconsolectrlhandler, the "ignore
        // CTRL+C" state is process-level and inherited across CreateProcess. If our parent was
        // started with CREATE_NEW_PROCESS_GROUP (or otherwise called SetConsoleCtrlHandler(NULL,
        // TRUE)), we inherit "CTRL+C disabled" and the kernel will silently drop CTRL_C_EVENT
        // for both us and our descendants — including the AppHost and DCP-launched services.
        // Calling SetConsoleCtrlHandler(NULL, FALSE) once at startup clears that inherited
        // state so the CLI's signal ladder (CCM → AppHost SIGINT → DCP stop-process-tree)
        // can actually deliver. The runtime/Spectre still own the actual CTRL+C handler chain;
        // we only flip the inherited "ignored" attribute.
        if (OperatingSystem.IsWindows())
        {
            WindowsProcessInterop.SetConsoleCtrlHandler(nint.Zero, false);
        }

        // A detached CLI can be launched from a bundle version that the parent resolved before
        // forking. Acquire the lease immediately from the handoff environment so setup/upgrade
        // cleanup cannot remove the running CLI's layout.
        BundleVersionLease? acquiredBundleLease;
        try
        {
            acquiredBundleLease = AcquireBundleLeaseFromEnvironment(args);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException or ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine($"Failed to acquire Aspire bundle lease: {ex.Message}");
            return CliExitCodes.FailedToStartCli;
        }

        using var bundleLease = acquiredBundleLease;

        // Setup handling of CTRL-C and SIGTERM as early as possible so that if
        // we get a signal anywhere that is not handled by Spectre Console
        // already that we know to trigger cancellation. The cancellation manager
        // owns both the OS-signal registration and the graceful-shutdown budget,
        // clock, and token. It is registered as a DI singleton below via
        // AddSingleton(instance) so the container does not take disposal ownership.
        using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: TimeSpan.FromSeconds(5));

        // Parse this before building the host so TelemetryManager receives the profiling OTEL
        // configuration when resolved from DI. Waiting for System.CommandLine binding would be
        // too late: the CLI profiling ActivitySource would lack its private exporter.
        var profileCaptureOptions = ProfileCaptureOptions.TryCreate(args, TimeProvider.System, new DirectoryInfo(Environment.CurrentDirectory));
        using var profileCaptureEnvironment = profileCaptureOptions is not null
            ? ProfileCaptureEnvironment.Apply(profileCaptureOptions)
            : null;

        var loggingOptions = ParseLoggingOptions(args);
        var detachedChildLogPath = GetDetachedChildLogFilePath(args, loggingOptions.LogsDirectory);
        // Detached stderr is not visible to the parent. Report startup failures at the unique path it reads.
        var startupFailureDestination = detachedChildLogPath is null ? loggingOptions : loggingOptions with { LogFilePath = detachedChildLogPath };
        var fileLoggerProvider = FileLoggerProvider.CreateDeferred(loggingOptions.LogFilePath);
        var errorWriter = new StartupErrorWriter(() => fileLoggerProvider.LogFilePath);
        var logBufferContext = new ConsoleLogBufferContext();
        var loggerFactory = CreateLoggerFactory(args, loggingOptions, logBufferContext, fileLoggerProvider);
        var logger = loggerFactory.CreateLogger(RootLoggerName);
        cancellationManager.SetLogger(logger);
        var identityChannelReader = new IdentityChannelReader(typeof(Program).Assembly);
        using var startupContext = new CliStartupContext(loggingOptions, errorWriter, loggerFactory, fileLoggerProvider, logBufferContext, logger, cancellationManager, identityChannelReader);

        logger.LogInformation("Aspire CLI version: {Version}", AspireCliTelemetry.GetCliVersion());
        logger.LogInformation("Aspire CLI build ID: {BuildId}", AspireCliTelemetry.GetCliBuildId());
        logger.LogInformation("Aspire CLI path: {CliPath}", Environment.ProcessPath);
        if (identityChannelReader.TryReadChannel(out var channel, out var channelError))
        {
            logger.LogInformation("Aspire CLI channel: {Channel}", channel);
        }
        else
        {
            logger.LogWarning("Failed to resolve CLI channel: {Error}", channelError);
        }
        logger.LogInformation("Working directory: {WorkingDirectory}", Environment.CurrentDirectory);
        logger.LogInformation("CLI process ID: {ProcessId}", Environment.ProcessId);

        void StartLogging(CliLoggingOptions destination)
        {
            fileLoggerProvider.StartWriting(destination.LogFilePath, destination.LogsDirectory, errorWriter, destination.IsAutomaticLogFile);
            logger.LogInformation("Log file: {LogFilePath}", fileLoggerProvider.LogFilePath);
        }

        IHost? app = null;
        TelemetryManager? telemetryManager = null;
        ParseResult parseResult;
        string? logPathError = null;
        var selectedDestination = false;
        try
        {
            app = await BuildApplicationAsync(args, startupContext);
            parseResult = app.Services.GetRequiredService<RootCommand>().Parse(args);

            var destination = parseResult.Errors.Count > 0 ? startupFailureDestination : loggingOptions;
            if (GetCustomLogFilePath(parseResult) is { Length: > 0 } customPath)
            {
                var isDetachedChildLog = string.Equals(detachedChildLogPath, customPath, StringComparisons.FileSystemPath);
                if (customPath.StartsWith('-') && !HasExplicitDashPrefixedLogFilePath(args, parseResult, customPath))
                {
                    logPathError = ErrorStrings.InvalidLogFileOption;
                }
                else if (!isDetachedChildLog && AutomaticLogFiles.IsReservedLogFilePath(customPath, loggingOptions.LogsDirectory))
                {
                    logPathError = string.Format(CultureInfo.CurrentCulture, ErrorStrings.ReservedLogFilePath, customPath, "--log-file", "logs", "cli");
                }

                destination = logPathError is null
                    ? loggingOptions with { LogFilePath = customPath, IsAutomaticLogFile = isDetachedChildLog }
                    : startupFailureDestination;
            }

            selectedDestination = true;
            StartLogging(destination);
            if (logPathError is not null)
            {
                fileLoggerProvider.WriteLog(DateTimeOffset.UtcNow, LogLevel.Error, RootLoggerName, logPathError);
            }
            startupContext.SkipLogRetentionSweep = parseResult.CommandResult.Command is CacheCommand.ClearCommand;
            fileLoggerProvider.MayDiscardLogOnSuccess = CanDiscardLogOnSuccess(parseResult);
            telemetryManager = app.Services.GetRequiredService<TelemetryManager>();
            InitializeCommandTelemetry(parseResult.CommandResult.Command, telemetryManager,
                app.Services.GetRequiredService<AspireCliTelemetry>());
            await app.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!selectedDestination)
            {
                StartLogging(startupFailureDestination);
            }

            logger.LogError(ex, "Failed to load configuration or start CLI.");
            errorWriter.WriteLine(ex.Message);
            try
            {
                if (telemetryManager is not null)
                {
                    await telemetryManager.TryShutdownAsync(CliExitCodes.FailedToStartCli, reportedTelemetryMode).ConfigureAwait(false);
                }
            }
            finally
            {
                if (app is not null)
                {
                    await ((IAsyncDisposable)app).DisposeAsync().ConfigureAwait(false);
                }
            }
            return CliExitCodes.FailedToStartCli;
        }

        // Ensure dispose of app when Main exits. The host is disposed asynchronously so services such as the
        // auxiliary backchannel monitor can close AppHost connections gracefully before the process exits.
        await using var appLifetime = (IAsyncDisposable)app;
        using var retentionSweepCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationManager.Token);
        Task? retentionSweepTask = null;

        // Immediately get telemetry so background tag calculation is available to command activities.
        var telemetry = app.Services.GetRequiredService<AspireCliTelemetry>();
        var profilingTelemetry = app.Services.GetRequiredService<ProfilingTelemetry>();
        var profileCaptureState = app.Services.GetRequiredService<ProfileCaptureState>();

        // Log feature state at startup for diagnostics
        app.Services.GetRequiredService<IFeatures>().LogFeatureState();

        // The agent telemetry command emits its own dedicated reported span, so the generic
        // aspire/cli/main span is suppressed below to avoid double-counting CLI usage. The first-run
        // notice is skipped so a background hook cannot consume the interactive user's notice.
        var isAgentTelemetryInvocation = AgentTelemetryInvocation.Matches(args);

        // Display first run experience if this is the first time the CLI is run on this machine
        if (!isAgentTelemetryInvocation)
        {
            await DisplayFirstTimeUseNoticeIfNeededAsync(app.Services, args, cancellationManager.Token);
        }

        var invokeConfig = new InvocationConfiguration()
        {
            // Disable default exception handler so we can log exceptions to telemetry.
            EnableDefaultExceptionHandler = false,
            // Set timeout to null so that System.Commandline doesn't manage cancellation tokens or timeouts for us.
            ProcessTerminationTimeout = null
        };

        app.Services.GetRequiredService<CliExecutionContext>();

        // Agent events must not also count as ordinary CLI invocations.
        using var mainActivity = isAgentTelemetryInvocation
            ? null
            : StartMainActivity(telemetry, app.Services.GetRequiredService<InstallSourceDetector>());
        ProfileCaptureService.ProfileCaptureSession? profileCaptureSession = null;
        var exitCode = CliExitCodes.Success;
        var commandCompleted = false;

        try
        {
            try
            {
                retentionSweepTask = startupContext.StartLogRetentionSweep(retentionSweepCancellation.Token);

                if (profileCaptureOptions is not null)
                {
                    profileCaptureSession = await app.Services.GetRequiredService<ProfileCaptureService>().StartAsync(profileCaptureOptions, cancellationManager.Token).ConfigureAwait(false);
                }

                // Log command invocation details for debugging. Credential-bearing HTTP values and
                // anything forwarded to the AppHost can contain secrets, so they are redacted.
                var loggableArgs = ParseResultHelper.GetLoggableArguments(parseResult);
                var commandLine = loggableArgs.Length > 0 ? $"aspire {loggableArgs}" : "aspire";
                logger.LogInformation("Command: {CommandLine}", commandLine);

                logger.LogDebug("Parsing arguments: {Args}", loggableArgs);

#if DEBUG
                WaitForDebuggerIfRequested(parseResult, app.Services, WaitForDebugger);
#endif

                var commandName = GetCommandName(parseResult);
                logger.LogDebug("Executing command: {CommandName}", commandName);

                telemetry.SetActivityProperty(mainActivity, TelemetryConstants.Tags.CommandName, commandName);

                ProfilingTelemetry.ActivityScope profileCommandActivity = default;
                try
                {
                    if (profileCaptureOptions is not null)
                    {
                        profileCommandActivity = profilingTelemetry.StartCommand(commandName);
                    }

                    if (logPathError is not null)
                    {
                        // The path can only be validated after binding. Report that late error and
                        // use the standard parse-error action instead of running the command.
                        parseResult.InvocationConfiguration.Error.WriteLine(logPathError);
                        exitCode = new ParseErrorAction().Invoke(parseResult);
                    }
                    else
                    {
                        exitCode = await parseResult.InvokeAsync(invokeConfig, cancellationManager.Token).ConfigureAwait(false);
                    }

                    // Set telemetry tags based on how the command completed.
                    profileCommandActivity.SetProcessExitCode(exitCode);
                    if (exitCode != CliExitCodes.Success)
                    {
                        profileCommandActivity.SetError($"Command exited with code {exitCode}.");
                    }
                }
                finally
                {
                    profileCommandActivity.Dispose();
                }

                // Log exit code for debugging
                logger.LogInformation("Exit code: {ExitCode}", exitCode);
            }
            catch (OperationCanceledException)
            {
                // The command observed cancellation and propagated OCE rather than returning a
                // normal exit code. Internal failures `return X` directly from the command, so
                // anything reaching here is user-initiated cancellation (Ctrl+C / SIGTERM).
                exitCode = CliExitCodes.Cancelled;
                logger.LogInformation("Command cancelled. Exit code: {ExitCode}", exitCode);
            }
            catch (Exception ex)
            {
                // Should never get here because RootCommand's handler should catch all exceptions, but log just in case.
                exitCode = CliExitCodes.InvalidCommand;

                logger.LogError(ex, "An unexpected error occurred.");
                telemetry.RecordError("An unexpected error occurred.", ex);
                errorWriter.WriteLine(string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.UnexpectedErrorOccurred, ex.Message));
            }
            finally
            {
                telemetry.SetActivityProperty(mainActivity, TelemetryConstants.Tags.ProcessExitCode, exitCode);
                mainActivity?.Stop();
            }

            // This state is only consulted when the parent started a capture session. A successful
            // extension handoff transfers export to the child, while the parent still disposes its session.
            if (profileCaptureSession is not null && !profileCaptureState.IsTransferred)
            {
                try
                {
                    telemetryManager.Initialize();
                    await telemetryManager.ForceFlushProfilingAsync().ConfigureAwait(false);
                    var exportExitCode = await profileCaptureSession.ExportAsync(cancellationManager.Token).ConfigureAwait(false);
                    if (exitCode == CliExitCodes.Success && exportExitCode != CliExitCodes.Success)
                    {
                        exitCode = exportExitCode;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to export profile capture.");
                    errorWriter.WriteLine(string.Format(CultureInfo.CurrentCulture, ExportCommandStrings.FailedToExport, ex.Message));
                    if (exitCode == CliExitCodes.Success)
                    {
                        exitCode = CliExitCodes.DashboardFailure;
                    }
                }
            }

            commandCompleted = true;
            return exitCode;
        }
        finally
        {
            // Startup pruning is best-effort: a short command can cancel the sweep before it deletes
            // anything. Don't retry during shutdown; leave the backlog for a later invocation.
            retentionSweepCancellation.Cancel();
            try
            {
                try
                {
                    if (profileCaptureSession is not null)
                    {
                        await profileCaptureSession.DisposeAsync().ConfigureAwait(false);
                    }

                    // Finish asynchronously-created detector activities before shutting down their provider.
                    await telemetry.CompleteInternalMicrosoftDiagnosticsAsync().ConfigureAwait(false);
                }
                finally
                {
                    // Await product persistence even if another shutdown operation fails. It runs alongside
                    // host shutdown, but its local/CI budget is independent of the host's shutdown timeout.
                    var shutdownTelemetryTask = telemetryManager.TryShutdownAsync(exitCode, reportedTelemetryMode);
                    try
                    {
                        await app.StopAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        await shutdownTelemetryTask.ConfigureAwait(false);
                    }
                }

                // Only request deletion after the host shuts down cleanly. The startup context makes
                // the final decision after the file logger and logger factory have both been disposed.
                await appLifetime.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (retentionSweepTask is not null)
                {
                    await retentionSweepTask.ConfigureAwait(false);
                }
            }

            startupContext.DiscardLogRequested = commandCompleted
                && ShouldDiscardLogOnSuccess(exitCode, cancellationManager.Token.IsCancellationRequested, parseResult);
        }
    }

    internal static Activity? StartMainActivity(AspireCliTelemetry telemetry, InstallSourceDetector installSourceDetector)
    {
        var activity = telemetry.StartReportedActivity(TelemetryConstants.Activities.Main, ActivityKind.Internal);
        if (activity is not null)
        {
            using var currentProcess = Process.GetCurrentProcess();
            activity.SetStartTime(currentProcess.StartTime);
            telemetry.SetActivityProperties(activity,
            [
                new(TelemetryConstants.Tags.ProcessPid, currentProcess.Id),
                new(TelemetryConstants.Tags.ProcessExecutableName, "aspire"),
                new(TelemetryConstants.Tags.InstallSource, installSourceDetector.Detect())
            ]);
        }

        return activity;
    }

    internal static void InitializeCommandTelemetry(Command command, TelemetryManager manager, AspireCliTelemetry telemetry)
    {
        // Like package prefetching, expensive telemetry startup is command-controlled. A hook may
        // have nothing to report; its handler opts in after classification, through normal dispatch.
        if (command is not BaseCommand { InitializeTelemetryOnStartup: false })
        {
            // Attach listeners before enrichment can emit immediately completed activities.
            manager.Initialize();
            telemetry.Initialize();
        }
    }

    internal static BundleVersionLease? AcquireBundleLeaseFromEnvironment(string[] args)
        => BundleVersionLease.TryAcquireFromEnvironment("aspire-cli", args.FirstOrDefault());

    private static string GetCommandName(ParseResult r)
    {
        // Walk the parent command tree to find the top-level command name and get the full command name for this parseresult.
        var parentNames = new List<string> { r.CommandResult.Command.Name };
        var current = r.CommandResult.Parent;
        while (current is System.CommandLine.Parsing.CommandResult parentCommandResult)
        {
            parentNames.Add(parentCommandResult.Command.Name);
            current = parentCommandResult.Parent;
        }
        parentNames.Reverse();
        return string.Join(' ', parentNames);
    }

#if DEBUG
    /// <summary>
    /// Waits for a debugger to attach if --cli-wait-for-debugger was passed.
    /// </summary>
    /// <remarks>
    /// This is handled here rather than as an option or command validator because:
    /// (1) adding a validator to the static CliWaitForDebuggerOption causes a thread-safety
    ///     race (concurrent List&lt;T&gt;.Add from parallel test classes that each construct a
    ///     Transient RootCommand), and
    /// (2) command-level validators only run for the innermost command — not for RootCommand
    ///     when a subcommand is invoked (e.g. "aspire run --cli-wait-for-debugger").
    /// </remarks>
    internal static void WaitForDebuggerIfRequested(ParseResult parseResult, IServiceProvider services, Action waitAction)
    {
        if (!parseResult.GetValue(RootCommand.CliWaitForDebuggerOption))
        {
            return;
        }

        var interactionService = services.GetRequiredService<IInteractionService>();
        interactionService.ShowStatus(
            string.Format(CultureInfo.CurrentCulture, RootCommandStrings.WaitingForDebugger, Environment.ProcessId),
            waitAction, emoji: KnownEmojis.Bug);
    }

    private static void WaitForDebugger()
    {
        while (!Debugger.IsAttached)
        {
            Thread.Sleep(1000);
        }

        Debugger.Break();
    }
#endif

    internal static async Task<int> InvokeCompletionAsync(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            // Reuse the live command model without starting hosted services, connecting to the
            // extension, consuming the first-run notice, migrating config, or collecting telemetry.
            var loggingOptions = ParseLoggingOptions([]);
            using var cancellationManager = new ConsoleCancellationManager(finalDrainBudget: TimeSpan.Zero);
            using var startupContext = new CliStartupContext(
                loggingOptions,
                new StartupErrorWriter(() => loggingOptions.LogFilePath),
                NullLoggerFactory.Instance,
                FileLoggerProvider.CreateDisabled(loggingOptions.LogFilePath),
                new ConsoleLogBufferContext(),
                NullLogger.Instance,
                cancellationManager,
                new IdentityChannelReader(typeof(Program).Assembly));
            using var app = await BuildApplicationAsync(args, startupContext).ConfigureAwait(false);
            var command = app.Services.GetRequiredService<RootCommand>();
            if (CompletionInvocation.IsSuggestionRequest(args))
            {
                return CompletionInvocation.WriteSuggestions(command, args, output, error);
            }

            // A hidden completion-only copy accepts extension-provided switches without
            // changing the shared option's visibility on actual extension-host commands.
            command.Options.Add(new Option<bool>(CommonOptionNames.StartDebugSession)
            {
                Hidden = true,
                Recursive = true
            });

            return await command.Parse(args).InvokeAsync(new InvocationConfiguration
            {
                Output = output,
                Error = error,
                ProcessTerminationTimeout = null
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or JsonException or FormatException)
        {
            // Bad configuration/path input should fail like normal startup, without creating
            // logs or an unhandled-exception dump on every Tab request.
            error.WriteLine(ex.Message);
            return CliExitCodes.FailedToStartCli;
        }
    }

    private static void AddInteractionServices(HostApplicationBuilder builder, bool enableExtension)
    {
        var extensionEndpoint = enableExtension ? builder.Configuration[KnownConfigNames.ExtensionEndpoint] : null;

        if (extensionEndpoint is not null)
        {
            builder.Services.AddSingleton<IExtensionRpcTarget, ExtensionRpcTarget>();
            builder.Services.AddSingleton<IExtensionBackchannel, ExtensionBackchannel>();
            var extensionPromptEnabled = builder.Configuration[KnownConfigNames.ExtensionPromptEnabled] is "true";
            builder.Services.AddSingleton<IInteractionService>(provider =>
            {
                var consoleEnvironment = provider.GetRequiredService<ConsoleEnvironment>();
                consoleEnvironment.Out.Profile.Width = 256; // VS code terminal will handle wrapping so set a large width here.
                var executionContext = provider.GetRequiredService<CliExecutionContext>();
                var hostEnvironment = provider.GetRequiredService<ICliHostEnvironment>();
                var processPathProvider = provider.GetRequiredService<IProcessPathProvider>();
                var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
                var logBufferCtx = provider.GetRequiredService<ConsoleLogBufferContext>();
                var fileLoggerProvider = provider.GetRequiredService<FileLoggerProvider>();
                var consoleInteractionService = new ConsoleInteractionService(consoleEnvironment, executionContext, hostEnvironment, processPathProvider, loggerFactory, logBufferCtx, fileLoggerProvider, provider.GetRequiredService<TimeProvider>());
                return new ExtensionInteractionService(consoleInteractionService,
                    provider.GetRequiredService<IExtensionBackchannel>(),
                    extensionPromptEnabled,
                    logger: provider.GetRequiredService<ILogger<ExtensionInteractionService>>());
            });
        }
        else
        {
            // The detached `aspire start` child is always on this branch because the launcher strips
            // ASPIRE_EXTENSION_* from its environment.
            var startupStatusFile = builder.Configuration.GetBool(KnownConfigNames.CliRunDetached) is true
                ? builder.Configuration[KnownConfigNames.CliStartupStatusFile]
                : null;

            builder.Services.AddSingleton<IInteractionService>(provider =>
            {
                var consoleEnvironment = provider.GetRequiredService<ConsoleEnvironment>();
                var executionContext = provider.GetRequiredService<CliExecutionContext>();
                var hostEnvironment = provider.GetRequiredService<ICliHostEnvironment>();
                var processPathProvider = provider.GetRequiredService<IProcessPathProvider>();
                var loggerFactory = provider.GetRequiredService<ILoggerFactory>();
                var logBufferCtx = provider.GetRequiredService<ConsoleLogBufferContext>();
                var fileLoggerProvider = provider.GetRequiredService<FileLoggerProvider>();
                var statusWriter = string.IsNullOrEmpty(startupStatusFile)
                    ? null
                    : new DetachedStartupStatusWriter(startupStatusFile, loggerFactory.CreateLogger<DetachedStartupStatusWriter>());
                return new ConsoleInteractionService(consoleEnvironment, executionContext, hostEnvironment, processPathProvider, loggerFactory, logBufferCtx, fileLoggerProvider, provider.GetRequiredService<TimeProvider>())
                {
                    StatusTextChanged = statusWriter is null ? null : statusWriter.Write
                };
            });
        }
    }
}

internal class AspirePlaygroundEnricher : IProfileEnricher
{
    public string Name => "Aspire Playground";

    public bool Enabled(IDictionary<string, string> environmentVariables)
    {
        if (!environmentVariables.TryGetValue("ASPIRE_PLAYGROUND", out var value))
        {
            return false;
        }

        if (!bool.TryParse(value, out var isEnabled))
        {
            return false;
        }

        return isEnabled;
    }

    public void Enrich(Profile profile)
    {
        profile.Capabilities.Interactive = true;
    }
}
