// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Ats;
using Aspire.Hosting.Cli;
using Aspire.Hosting.Diagnostics;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Lifecycle;
using Aspire.Hosting.Pipelines;
using Aspire.Hosting.Resources;
using Aspire.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting;

/// <summary>
/// Represents a distributed application that implements the <see cref="IHost"/> and <see cref="IAsyncDisposable"/> interfaces.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="DistributedApplication"/> is an implementation of the <see cref="IHost"/> interface that orchestrates
/// an Aspire application. To build an instance of the <see cref="DistributedApplication"/> class, use the
/// <see cref="DistributedApplication.CreateBuilder()"/> method to create an instance of the <see cref="IDistributedApplicationBuilder"/>
/// interface. Using the <see cref="IDistributedApplicationBuilder"/> interface you can configure the resources
/// that comprise the distributed application and describe the dependencies between them.
/// </para>
/// <para>
/// Once the distributed application has been defined use the <see cref="IDistributedApplicationBuilder.Build()"/> method
/// to create an instance of the <see cref="DistributedApplication"/> class. The <see cref="DistributedApplication"/> class
/// exposes a <see cref="DistributedApplication.Run"/> method which then starts the distributed application and its
/// resources.
/// </para>
/// <para>
/// The <see cref="CreateBuilder(Aspire.Hosting.DistributedApplicationOptions)"/> method provides additional options for
/// constructing the <see cref="IDistributedApplicationBuilder"/> including disabling the Aspire dashboard (see <see cref="DistributedApplicationOptions.DisableDashboard"/>) or
/// allowing unsecured communication between the browser and dashboard, and dashboard and app host (see <see cref="DistributedApplicationOptions.AllowUnsecuredTransport"/>.
/// </para>
/// <example>
/// The following example shows creating a PostgreSQL server resource with a database and referencing that
/// database in a .NET project using the <c>Aspire.Hosting.Dotnet</c> package.
/// <code lang="csharp">
/// var builder = DistributedApplication.CreateBuilder(args);
/// var inventoryDatabase = builder.AddPostgres("mypostgres").AddDatabase("inventory");
/// builder.AddDotnetProject("inventoryservice", "../InventoryService/InventoryService.csproj")
///        .WithReference(inventoryDatabase);
///
/// builder.Build().Run();
/// </code>
/// </example>
/// </remarks>
/// <ats-remarks />
/// <ats-summary>Represents a distributed application that implements the <ats-see cref="!:type:IHost" /> and <ats-see cref="!:type:IAsyncDisposable" /> interfaces.</ats-summary>
[DebuggerDisplay("{_host}")]
[DebuggerTypeProxy(typeof(DistributedApplicationDebuggerProxy))]
[AspireExport]
public class DistributedApplication : IHost, IAsyncDisposable
{
    private static readonly IReadOnlyDictionary<string, string?> s_polyglotConfigurationDefaults = new Dictionary<string, string?>
    {
        ["Logging:LogLevel:Default"] = nameof(LogLevel.Information),
        ["Logging:LogLevel:Microsoft.AspNetCore"] = nameof(LogLevel.Warning),
        ["Logging:LogLevel:Aspire.Hosting.Dcp"] = nameof(LogLevel.Warning)
    };

    private readonly IHost _host;
    private ResourceCommandService? _resourceCommands;
    private LocaleOverrideContext? _localeOverrideContext;
    private readonly DistributedApplicationModel _model;
    // Guards _run and _disposal together, so that a run's registration and the disposal's claim are ordered: the disposal
    // shuts down a run that registered before it, and a run that comes after the claim is rejected. See DisposeAsync.
    private readonly Lock _lifecycleLock = new();
    // The run in progress, or null. Its task completes once RunAsync has returned and the cancellation token of the
    // startup hooks has been canceled and disposed, which can be after RunAsync returned. See RunAsync.
    private Task? _run;
    // The disposal that the first DisposeAsync starts, which the other calls share.
    private Task? _disposal;

    /// <summary>
    /// Initializes a new instance of the <see cref="DistributedApplication"/> class.
    /// </summary>
    /// <param name="host">The <see cref="IHost"/> instance.</param>
    public DistributedApplication(IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);

        _host = host;

        // Model and ResourceNotifications need to be set up front
        // If the Debugger Proxy tries to lazy load them, VS fails with the error:
        // > calls into native method System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()
        // > Evaluation of native methods in this context is not supported.
        _model = host.Services.GetRequiredService<DistributedApplicationModel>();
        ResourceNotifications = host.Services.GetRequiredService<ResourceNotificationService>();

    }

    /// <summary>
    /// Creates a new instance of the <see cref="IDistributedApplicationBuilder"/> interface.
    /// </summary>
    /// <returns>A new instance of the <see cref="IDistributedApplicationBuilder"/> interface.</returns>
    /// <remarks>
    /// This overload of the <see cref="CreateBuilder()"/> method should only be
    /// used when the app host is not intended to be used with a deployment tool. Because no arguments are
    /// passed to the <see cref="CreateBuilder()"/> method the app host has no
    /// way to be put into publish mode. Refer to <see cref="CreateBuilder(string[])"/> or <see cref="CreateBuilder(DistributedApplicationOptions)"/>
    /// when more control is needed over the behavior of the distributed application at runtime.
    /// <example>
    /// The following example is creating a Postgres server resource with a database and referencing that
    /// database in a .NET project using the <c>Aspire.Hosting.Dotnet</c> package.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder();
    /// var inventoryDatabase = builder.AddPostgres("mypostgres").AddDatabase("inventory");
    /// builder.AddDotnetProject("inventoryservice", "../InventoryService/InventoryService.csproj")
    ///        .WithReference(inventoryDatabase);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    public static IDistributedApplicationBuilder CreateBuilder() => CreateBuilder([]);

    /// <summary>
    /// Creates a new instance of <see cref="IDistributedApplicationBuilder"/> with the specified command-line arguments.
    /// </summary>
    /// <param name="args">The command-line arguments to use when building the distributed application.</param>
    /// <returns>A new instance of <see cref="IDistributedApplicationBuilder"/>.</returns>
    /// <remarks>
    /// <para>
    /// The <see cref="DistributedApplication.CreateBuilder(string[])"/> method is the most common way to
    /// create an instance of the <see cref="IDistributedApplicationBuilder"/> interface. Typically this
    /// method will be called as a top-level statement in the application's entry-point.
    /// </para>
    /// <para>
    /// Note that the <paramref name="args"/> parameter is a <see langword="string"/> and is essential in allowing the application
    /// host to work with deployment tools because arguments are used to tell the application host that it
    /// is in publish mode. If <paramref name="args"/> is not provided the application will not work with
    /// deployment tools. It is also possible to provide arguments using the <see cref="CreateBuilder(Aspire.Hosting.DistributedApplicationOptions)"/>
    /// overload of this method.
    /// </para>
    /// <example>
    /// The following example shows creating a Postgres server resource with a database and referencing that
    /// database in a .NET project using the <c>Aspire.Hosting.Dotnet</c> package.
    /// <code lang="csharp">
    /// var builder = DistributedApplication.CreateBuilder(args);
    /// var inventoryDatabase = builder.AddPostgres("mypostgres").AddDatabase("inventory");
    /// builder.AddDotnetProject("inventoryservice", "../InventoryService/InventoryService.csproj")
    ///        .WithReference(inventoryDatabase);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// <example>
    /// The following example is equivalent to the previous example except that it does not use top-level statements.
    /// <code lang="csharp">
    /// public class Program
    /// {
    ///     public static void Main(string[] args)
    ///     {
    ///         var builder = DistributedApplication.CreateBuilder(args);
    ///         var inventoryDatabase = builder.AddPostgres("mypostgres").AddDatabase("inventory");
    ///         builder.AddDotnetProject("inventoryservice", "../InventoryService/InventoryService.csproj")
    ///                .WithReference(inventoryDatabase);
    ///
    ///         builder.Build().Run();
    ///     }
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal createBuilder dispatcher export.")]
    public static IDistributedApplicationBuilder CreateBuilder(string[] args)
    {
        ProfilingTelemetry.RecordAppHostStartupEvent(ProfilingTelemetry.Events.AppHostCreateBuilderEntered);
        WaitForDebugger();

        ArgumentNullException.ThrowIfNull(args);

        var builder = new DistributedApplicationBuilder(new DistributedApplicationOptions() { Args = args });
        return builder;
    }

    /// <summary>
    /// Creates a new instance of the <see cref="IDistributedApplicationBuilder"/> interface with the specified <paramref name="options"/>.
    /// </summary>
    /// <param name="options">The <see cref="DistributedApplicationOptions"/> to use for configuring the builder.</param>
    /// <returns>A new instance of the <see cref="IDistributedApplicationBuilder"/> interface.</returns>
    /// <remarks>
    /// <para>
    /// The <see cref="DistributedApplication.CreateBuilder(DistributedApplicationOptions)"/> method provides
    /// greater control over the behavior of the distributed application at runtime. For example providing
    /// an <paramref name="options"/> argument allows developers to force all container images to be loaded
    /// from a specified container registry by using the <see cref="DistributedApplicationOptions.ContainerRegistryOverride"/>
    /// property, or disabling the dashboard by using the <see cref="DistributedApplicationOptions.DisableDashboard"/>
    /// property. Refer to the <see cref="DistributedApplicationOptions"/> class for more details on
    /// each option that may be provided.
    /// </para>
    /// <para>
    /// When supplying a custom <see cref="DistributedApplicationOptions"/> it is recommended to populate the
    /// <see cref="DistributedApplicationOptions.Args"/> property to ensure that the app host continues to function
    /// correctly when used with deployment tools that need to enable publish mode.
    /// </para>
    /// <example>
    /// Override the container registry used by the distributed application. The .NET project example
    /// requires the <c>Aspire.Hosting.Dotnet</c> package.
    /// <code lang="csharp">
    /// var options = new DistributedApplicationOptions
    /// {
    ///     Args = args, // Important for deployment tools
    ///     ContainerRegistryOverride = "registry.example.com"
    /// };
    /// var builder = DistributedApplication.CreateBuilder(options);
    /// var inventoryDatabase = builder.AddPostgres("mypostgres").AddDatabase("inventory");
    /// builder.AddDotnetProject("inventoryservice", "../InventoryService/InventoryService.csproj")
    ///        .WithReference(inventoryDatabase);
    ///
    /// builder.Build().Run();
    /// </code>
    /// </example>
    /// </remarks>
    public static IDistributedApplicationBuilder CreateBuilder(DistributedApplicationOptions options)
    {
        ProfilingTelemetry.RecordAppHostStartupEvent(ProfilingTelemetry.Events.AppHostCreateBuilderEntered);
        WaitForDebugger();

        ArgumentNullException.ThrowIfNull(options);

        var builder = new DistributedApplicationBuilder(options);
        return builder;
    }

    /// <summary>
    /// Creates a new instance of the <see cref="IDistributedApplicationBuilder"/> interface with the specified options.
    /// This overload is designed for polyglot apphosts (TypeScript, Python, etc.) and exposes a simplified options DTO.
    /// </summary>
    /// <param name="options">The <see cref="CreateBuilderOptions"/> to use for configuring the builder.</param>
    /// <returns>A new instance of the <see cref="IDistributedApplicationBuilder"/> interface.</returns>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use the internal createBuilder dispatcher export.")]
    internal static IDistributedApplicationBuilder CreateBuilder(CreateBuilderOptions options)
    {
        ProfilingTelemetry.RecordAppHostStartupEvent(ProfilingTelemetry.Events.AppHostCreateBuilderEntered);
        WaitForDebugger();

        ArgumentNullException.ThrowIfNull(options);

        var realOptions = new DistributedApplicationOptions
        {
            Args = options.Args ?? [],
            DisableDashboard = options.DisableDashboard,
            AllowUnsecuredTransport = options.AllowUnsecuredTransport,
            EnableResourceLogging = options.EnableResourceLogging,
#pragma warning disable ASPIREWATCH001 // The resource-watch default is experimental.
            DefaultResourceWatchEnabled = options.DefaultResourceWatchEnabled,
#pragma warning restore ASPIREWATCH001
            ContainerRegistryOverride = options.ContainerRegistryOverride,
            DashboardApplicationName = options.DashboardApplicationName,
            IsGuestAppHost = true,
            // These values came from the managed server's appsettings.json before polyglot AppHosts
            // used their own content root. Keep them as fallbacks so every user configuration source
            // can override them while existing AppHosts retain the same logging behavior.
            DefaultConfiguration = s_polyglotConfigurationDefaults
        };

        if (!string.IsNullOrEmpty(options.ProjectDirectory))
        {
            realOptions.ProjectDirectory = options.ProjectDirectory;
            // The polyglot AppHost runs in a separate guest process, so the managed server's
            // working directory does not point at the user's appsettings files.
            realOptions.ContentRootPath = options.ProjectDirectory;
        }

        if (!string.IsNullOrEmpty(options.AppHostFilePath))
        {
            realOptions.AppHostFilePath = options.AppHostFilePath;
        }

        return new DistributedApplicationBuilder(realOptions);
    }

    /// <summary>
    /// Creates a new distributed application builder
    /// </summary>
    [AspireExport("createBuilder")]
    internal static IDistributedApplicationBuilder CreateBuilderForPolyglot(
        [AspireUnion(typeof(string[]), typeof(CreateBuilderOptions))] object? argsOrOptions = null)
    {
        return argsOrOptions switch
        {
            // Every dispatcher form is a guest AppHost, so route all of them through CreateBuilderOptions.
            null => CreateBuilder(new CreateBuilderOptions()),
            string[] args => CreateBuilder(new CreateBuilderOptions { Args = args }),
            CreateBuilderOptions options => CreateBuilder(options),
            _ => throw new ArgumentException("Options must be omitted, a string array, or a CreateBuilderOptions instance.", nameof(argsOrOptions))
        };
    }

    private static void WaitForDebugger()
    {
        if (Environment.GetEnvironmentVariable(KnownConfigNames.WaitForDebugger) == "true")
        {
            var startedWaiting = DateTimeOffset.UtcNow;
            var timeout = TimeSpan.FromSeconds(30);

            if (Environment.GetEnvironmentVariable(KnownConfigNames.WaitForDebuggerTimeout) is string timeoutString && int.TryParse(timeoutString, out var timeoutSeconds))
            {
                timeout = TimeSpan.FromSeconds(timeoutSeconds);
            }

            Console.WriteLine($"AppHost PID: {Environment.ProcessId}");

            while (Debugger.IsAttached == false)
            {
                Console.WriteLine($"Waiting for debugger to attach to process: {Environment.ProcessId}");

                if (DateTimeOffset.UtcNow - startedWaiting > timeout)
                {
                    Console.WriteLine($"Timeout waiting for debugger to attach to process: {Environment.ProcessId}");
                    break;
                }
                else
                {
                    Thread.Sleep(1000);
                }
            }
        }
    }

    /// <summary>
    /// Gets the <see cref="IServiceProvider"/> instance configured for the application.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <see cref="DistributedApplication"/> is an <see cref="IHost"/> implementation and as such
    /// exposes a <see cref="Services"/> property which allows developers to get services from the
    /// dependency injection container after <see cref="DistributedApplication" /> instance has been
    /// built using the <see cref="IDistributedApplicationBuilder.Build"/> method.
    /// </para>
    /// <para>
    /// To add services to the dependency injection container developers should use the <see cref="IDistributedApplicationBuilder.Services"/>
    /// property to access the <see cref="IServiceCollection"/> instance.
    /// </para>
    /// </remarks>
    public IServiceProvider Services => _host.Services;

    /// <summary>
    /// Gets the service for monitoring and responding to resource state changes in the distributed application.
    /// </summary>
    /// <remarks>
    /// Two common use cases for the <see cref="ResourceNotificationService"/> are:
    /// <list type="bullet">
    /// <item>Database seeding.</item>
    /// <item>Integration test readiness checks.</item>
    /// </list>
    /// <example>
    /// Wait for resource readiness:
    /// <code>
    /// await app.ResourceNotifications.WaitForResourceHealthyAsync("postgres");
    /// </code>
    /// </example>
    /// <example>
    /// Monitor state changes:
    /// <code>
    /// await foreach (var update in app.ResourceNotifications.WatchAsync(cancellationToken))
    /// {
    ///     Console.WriteLine($"Resource {update.Resource.Name} state: {update.Snapshot.State?.Text}");
    /// }
    /// </code>
    /// </example>
    /// <example>
    /// Wait for a specific state:
    /// <code>
    /// await app.ResourceNotifications.WaitForResourceAsync("worker", KnownResourceStates.Running);
    /// </code>
    /// </example>
    /// <example>
    /// Seed a database once it becomes available:
    /// <code>
    /// // Wait for the database to be healthy before seeding
    /// await app.ResourceNotifications.WaitForResourceHealthyAsync("postgres");
    /// using var scope = app.Services.CreateScope();
    /// var dbContext = scope.ServiceProvider.GetRequiredService&lt;ApplicationDbContext&gt;();
    /// await dbContext.Database.EnsureCreatedAsync();
    /// if (!dbContext.Products.Any())
    /// {
    ///     await dbContext.Products.AddRangeAsync(
    ///     [
    ///         new Product { Name = "Product 1", Price = 10.99m },
    ///         new Product { Name = "Product 2", Price = 20.99m }
    ///     ]);
    ///     await dbContext.SaveChangesAsync();
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    public ResourceNotificationService ResourceNotifications { get; }

    /// <summary>
    /// Gets the service for executing resource commands.
    /// </summary>
    /// <remarks>
    /// Two common use cases for the <see cref="ResourceCommandService"/> are:
    /// <list type="bullet">
    /// <item>Progamatically executing resource commands in a running app host.</item>
    /// <item>Unit or integration testing resource commands.</item>
    /// </list>
    /// </remarks>
    public ResourceCommandService ResourceCommands => _resourceCommands ??= _host.Services.GetRequiredService<ResourceCommandService>();

    /// <summary>
    /// Disposes the distributed application by disposing the <see cref="IHost"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Typically developers do not need to worry about calling the Dispose method on the <see cref="DistributedApplication"/>
    /// instance because it is typically used in the entry point of the application and all resources
    /// used by the application are destroyed when the application exists.
    /// </para>
    /// <para>
    /// If you are using the <see cref="DistributedApplication"/> and <see cref="IDistributedApplicationBuilder"/> inside
    /// unit test code then you should correctly dispose of the <see cref="DistributedApplication"/> instance. This is
    /// because the <see cref="IDistributedApplicationBuilder" /> instance initializes configuration providers which
    /// make use of file watchers which are a finite resource.
    /// </para>
    /// <para>
    /// Without disposing of the <see cref="DistributedApplication"/>
    /// correctly projects with a large number of functional/integration tests may see a "The configured user limit (128) on
    /// the number of inotify instances has been reached, or the per-process limit on the number of open file descriptors
    /// has been reached." error.
    /// </para>
    /// <para>
    /// Refer to the <see href="https://aka.ms/aspire/testing" >Aspire testing page</see> for more information
    /// on how to use Aspire APIs for functional an integrating testing.
    /// </para>
    /// <para>
    /// Unlike <see cref="DisposeAsync"/>, this method doesn't shut down a <see cref="RunAsync"/> that is in progress; it
    /// disposes the host right away.
    /// </para>
    /// </remarks>
    public virtual void Dispose()
    {
        _host.Dispose();
    }

    /// <summary>
    /// Asynchronously disposes the distributed application by disposing the <see cref="IHost"/>.
    /// </summary>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous operation.</returns>
    /// <remarks>
    /// <para>
    /// Typically developers do not need to worry about calling the Dispose method on the <see cref="DistributedApplication"/>
    /// instance because it is typically used in the entry point of the application and all resources
    /// used by the application are destroyed when the application exists.
    /// </para>
    /// <para>
    /// If you are using the <see cref="DistributedApplication"/> and <see cref="IDistributedApplicationBuilder"/> inside
    /// unit test code then you should correctly dispose of the <see cref="DistributedApplication"/> instance. This is
    /// because the <see cref="IDistributedApplicationBuilder" /> instance initializes configuration providers which
    /// make use of file watchers which are a finite resource.
    /// </para>
    /// <para>
    /// Without disposing of the <see cref="DistributedApplication"/>
    /// correctly projects with a large number of functional/integration tests may see a "The configured user limit (128) on
    /// the number of inotify instances has been reached, or the per-process limit on the number of open file descriptors
    /// has been reached." error.
    /// </para>
    /// <para>
    /// Refer to the <see href="https://aka.ms/aspire/testing" >Aspire testing page</see> for more information
    /// on how to use Aspire APIs for functional an integrating testing.
    /// </para>
    /// <para>
    /// If <see cref="RunAsync"/> is in progress, for example when the application's owner disposes it while the
    /// application runs, the application is shut down first: <see cref="RunAsync"/> is asked to stop the application, as
    /// when shutdown is triggered, and the host is disposed once the application has stopped, that is, once
    /// <see cref="RunAsync"/> has returned, the callbacks that the request to stop runs have returned, and the hosted
    /// services have stopped. A run counts as in progress until the callbacks registered on the cancellation token that
    /// its startup hooks received have returned, also when that is after <see cref="RunAsync"/> returned, for example
    /// when such a callback blocks after a startup hook failed. The host's services therefore aren't disposed while the
    /// application still uses them. This method waits for the application to stop for at most
    /// <see cref="HostOptions.ShutdownTimeout"/> from the request to stop. Code that ignores the shutdown's cancellation,
    /// such as a <see cref="BeforeStartEvent"/> handler that doesn't observe its token, or a callback that blocks when the
    /// token that it's registered on is canceled, doesn't hold the disposal: once that time has passed, a warning is logged
    /// and this method returns, and the host is disposed once the application has stopped.
    /// </para>
    /// <para>
    /// The application is disposed once. A call made while the disposal is in progress waits for it to complete, and
    /// throws the exception that the disposal failed with, if any. A call made after the disposal completed does nothing.
    /// A call to <see cref="RunAsync"/> made after this method was called throws <see cref="ObjectDisposedException"/>.
    /// </para>
    /// </remarks>
    public virtual ValueTask DisposeAsync()
    {
        // A call that ran a disposal of its own could stop the host a second time, concurrently, because the host's
        // StopAsync runs the hosted services' shutdown on every call, or dispose the host's services while another call's
        // stop still uses them. The first call therefore claims the disposal, and the other calls wait for it. A call from
        // code that the disposal waits for, such as a service's DisposeAsync that disposes this application, would wait for
        // itself; Aspire doesn't dispose an application from its own services.
        //
        // The claim and the run's registration in RunAsync take the same lock, so the disposal either sees a run that
        // registered before it and shuts that run down, or the run sees the claim and doesn't start.
        TaskCompletionSource claim;
        Task? run;
        lock (_lifecycleLock)
        {
            if (_disposal is { } disposal)
            {
                // A call made after the disposal completed does nothing, as a repeated Dispose should, so it doesn't
                // report the disposal's failure a second time.
                return disposal.IsCompleted ? default : new ValueTask(disposal);
            }

            claim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = claim.Task;
            run = _run;
        }

        return new ValueTask(DisposeCoreAsync(claim, run));
    }

    private async Task DisposeCoreAsync(TaskCompletionSource claim, Task? run)
    {
        try
        {
            if (run is null)
            {
                await ((IAsyncDisposable)_host).DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await ShutDownRunAsync(run).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            claim.SetException(ex);
            // The first call reports the failure through the task that this method returns, and the calls that wait for
            // the claim report it as well. There may be no such call, so the claim's exception counts as observed.
            _ = claim.Task.Exception;
            throw;
        }

        claim.SetResult();
    }

    private async Task ShutDownRunAsync(Task run)
    {
        // RunAsync stops the host when the application stops, so stopping the host here as well would run the hosted
        // services' shutdown concurrently with that stop, and disposing the host before RunAsync returns would dispose
        // services that the run still uses. Ask the run to stop the application, and dispose the host once the
        // application has stopped.
        //
        // StopApplication runs the callbacks registered on ApplicationStopping synchronously, under a lock, including
        // those that startup code registers on the tokens linked to it: the startup hooks' token, and the token of the
        // hosted services' StartAsync. Request the stop on the thread pool, so that a callback that blocks can't block
        // this call, and wait for the request along with the run.
        var lifetime = _host.Services.GetRequiredService<IHostApplicationLifetime>();
        var shutdownTimeout = _host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
        var stopRequested = Task.Run(lifetime.StopApplication);
        // Start the wait for the run on the thread pool as well. The run and the request to stop can both have completed
        // by the time it starts, and the host's stop that it then calls runs the hosted services' StoppingAsync and
        // StopAsync, the ApplicationStopped callbacks, and the host lifetime's StopAsync on the calling thread until one
        // of them yields. Code that blocks there mustn't block this call before the wait below is bounded.
        var stopped = Task.Run(() => StopOnceRunReturnsAsync(run, stopRequested, lifetime));

        // Code that the application runs can ignore the shutdown's cancellation, or block in a callback registered on
        // its token, so the wait is bounded by the time that the host gives the application to shut down. Disposing the
        // host then would dispose services that the code still uses, so the host is disposed once the application has
        // stopped instead.
        await stopped.WaitAsync(shutdownTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (stopped.IsCompleted)
        {
            try
            {
                // Report a failure of the host's stop, as DisposeAsync does when it stops the host itself.
                await stopped.ConfigureAwait(false);
            }
            finally
            {
                await ((IAsyncDisposable)_host).DisposeAsync().ConfigureAwait(false);
            }

            return;
        }

        var logger = _host.Services.GetRequiredService<ILogger<DistributedApplication>>();
        logger.LogWarning(
            "The application didn't stop within {ShutdownTimeout} of the request to shut down, so DisposeAsync returns, and the application is disposed once it has stopped. Code that the application runs, such as a BeforeStartEvent handler or a hosted service, may ignore the cancellation of its token, block in a callback registered on it, or need the whole shutdown timeout to stop.",
            shutdownTimeout);
        _ = DisposeOnceStoppedAsync(stopped, logger);
    }

    // Completes once the run and the request to stop have returned, and the host has stopped.
    private async Task StopOnceRunReturnsAsync(Task run, Task stopRequested, IHostApplicationLifetime lifetime)
    {
        // Wait for the request to stop too. When the run ends without stopping the host, as after an aborted or failed
        // start, a callback that the request runs can still block once the run's task has completed, such as one
        // registered directly on ApplicationStopping, and the host's stop below mustn't start its shutdown timeout and its
        // services' StoppingAsync, and the host mustn't be disposed, before the request has returned. The run's task
        // completes once RunAsync has returned and the startup hooks' token has been canceled and disposed, whatever the
        // run's outcome, which is RunAsync's to report.
        await Task.WhenAll(run, stopRequested).ConfigureAwait(false);

        // The run stops the host once the application stops, unless the shutdown aborted the run's start or the start
        // failed, and then the hosted services that started must still stop. Only the host's stop signals
        // ApplicationStopped, and it does so even when a hosted service's stop fails.
        if (!lifetime.ApplicationStopped.IsCancellationRequested)
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task DisposeOnceStoppedAsync(Task stopped, ILogger logger)
    {
        // DisposeAsync has already returned, so nothing else reports these failures.
        try
        {
            await stopped.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The application failed to stop after DisposeAsync stopped waiting for it.");
        }

        try
        {
            await ((IAsyncDisposable)_host).DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The application failed to be disposed after DisposeAsync stopped waiting for it.");
        }
    }

    /// <inheritdoc cref="IHost.StartAsync" />
    public virtual async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // Apply locale override before starting the host.
        _localeOverrideContext = _host.Services.GetRequiredService<LocaleOverrideContext>();
        var configuration = _host.Services.GetRequiredService<IConfiguration>();
        ProfilingTelemetry.EnsureInitialized(_host.Services);
        ProfilingTelemetry.RecordAppHostStartupEvent(ProfilingTelemetry.Events.AppHostStartAsyncEntered, configuration);
        ProfilingTelemetry.RecordAppHostProcessStartup(configuration);

        using var appHostStartActivity = ProfilingTelemetry.StartAppHostStart(configuration, nameof(StartAsync));

        try
        {
            ApplyLocaleOverride(configuration, _localeOverrideContext);
            LogStartupInformation();

            // We only run the start lifecycle hook if we are in run mode or
            // publish mode. In inspect mode we try to avoid lifecycle hooks
            // kickings. Eventing will still work generally since they are more
            // targetted.
            if (!IsInspectMode(configuration))
            {
                await ExecuteBeforeStartHooksAsync(cancellationToken).ConfigureAwait(false);
            }

            await _host.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            appHostStartActivity.SetError(ex);
            throw;
        }
    }

    /// <inheritdoc cref="IHost.StopAsync" />
    public virtual async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _host.StopAsync(cancellationToken).ConfigureAwait(false);

        // Reset locale override after stopping the host.
        if (_localeOverrideContext is not null)
        {
            ResetLocaleOverride(_localeOverrideContext);
        }
    }

    /// <summary>
    /// Runs an application and returns a Task that only completes when the token is triggered or shutdown is
    /// triggered and all <see cref="IHostedService" /> instances are stopped.
    /// </summary>
    /// <ats-summary>Runs the distributed application</ats-summary>
    /// <param name="cancellationToken">The token to trigger shutdown.</param>
    /// <returns>The <see cref="Task"/> that represents the asynchronous operation.</returns>
    /// <exception cref="InvalidOperationException">Thrown when the application is already running, or when its previous
    /// run is still ending because a callback registered on the cancellation token that its startup hooks received
    /// hasn't returned.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when <see cref="DisposeAsync"/> has been called.</exception>
    /// <remarks>
    /// <para>
    /// When the Aspire app host is launched via <see cref="DistributedApplication.RunAsync"/> there are
    /// two possible modes that it is running in:
    /// </para>
    /// <list type="number">
    /// <item>Run mode; in run mode the app host runs until a shutdown of the app is triggered
    /// either by the users pressing <c>Ctrl-C</c>, the debugger detaching, or the browser associated
    /// with the dashboard being closed.</item>
    /// <item>Publish mode; in publish mode the app host runs just long enough to generate a
    /// manifest file that is used by deployment tool.</item>
    /// </list>
    /// <para>
    /// Developers extending the Aspire application model should consider the lifetime
    /// of <see cref="IHostedService"/> instances which are added to the dependency injection
    /// container. For more information on determining the mode that the app host is running
    /// in refer to <see cref="DistributedApplicationExecutionContext" />.
    /// </para>
    /// </remarks>
    [AspireExport("run", RunSyncOnBackgroundThread = true)]
    public virtual async Task RunAsync(CancellationToken cancellationToken = default)
    {
        // Register the run before anything awaits, under the lock that DisposeAsync claims the disposal under: a disposal
        // that comes at any point of the run shuts it down through the run instead of disposing the host under it, and a
        // disposal that came first disposes the host without waiting for a run, so the run mustn't start. One run is
        // registered at a time: another one would start the hosted services again, and a disposal would only wait for
        // one of them, so it could dispose the host under the other.
        var run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_run is not null)
            {
                throw new InvalidOperationException(MessageStrings.ApplicationAlreadyRunningExceptionMessage);
            }

            _run = run.Task;
        }

        var tokenCleanup = new StrongBox<Task?>();
        try
        {
            await RunCoreAsync(cancellationToken, tokenCleanup).ConfigureAwait(false);
        }
        finally
        {
            // A callback registered on the startup hooks' token can still run after RunAsync returns (see
            // CancelAndDisposeRunTokenAsync), and it can use the host's services. The run therefore stays registered until
            // the token's cleanup has completed, so that a disposal waits for it as for any run instead of disposing the
            // host under the callback. The cleanup has usually completed by now: the run then ends before RunAsync
            // returns, so that a disposal that follows disposes the host right away.
            if (tokenCleanup.Value is { IsCompleted: false } pendingCleanup)
            {
                _ = EndRunOnceCompletedAsync(run, pendingCleanup);
            }
            else
            {
                EndRun(run);
            }
        }
    }

    private void EndRun(TaskCompletionSource run)
    {
        lock (_lifecycleLock)
        {
            _run = null;
        }

        run.SetResult();
    }

    private async Task EndRunOnceCompletedAsync(TaskCompletionSource run, Task tokenCleanup)
    {
        // The cleanup logs the failures of the callbacks that it runs; only its completion matters here.
        await tokenCleanup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        EndRun(run);
    }

    // Reports the task that cancels and disposes the startup hooks' token through tokenCleanup, also when the run fails.
    private async Task RunCoreAsync(CancellationToken cancellationToken, StrongBox<Task?> tokenCleanup)
    {
        ProfilingTelemetry.EnsureInitialized(_host.Services);
        var configuration = _host.Services.GetRequiredService<IConfiguration>();
        ProfilingTelemetry.RecordAppHostStartupEvent(ProfilingTelemetry.Events.AppHostRunAsyncEntered, configuration);
        ProfilingTelemetry.RecordAppHostProcessStartup(configuration);
        var lifetime = _host.Services.GetRequiredService<IHostApplicationLifetime>();
        var logger = _host.Services.GetRequiredService<ILogger<DistributedApplication>>();
        // Read it up front: the run uses it when it ends, and a synchronous Dispose can dispose the host's services while
        // the run is in progress.
        var shutdownTimeout = _host.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;
        // The startup hooks observe a shutdown as well as the caller's token: the application's owner can shut it down
        // while they run, for example by disposing it, and the shutdown waits for this run to return. Startup code can
        // keep the token, for example to cancel work that it starts in the background when the application stops, so
        // the token lives as long as the run.
        var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);

        try
        {
            using (var appHostStartActivity = ProfilingTelemetry.StartAppHostStart(configuration, nameof(RunAsync)))
            {
                try
                {
                    LogStartupInformation();

                    // We only run the start lifecycle hook if we are in run mode or
                    // publish mode. In inspect mode we try to avoid lifecycle hooks
                    // kickings. Eventing will still work generally since they are more
                    // targetted.
                    if (!IsInspectMode(configuration))
                    {
                        try
                        {
                            await ExecuteBeforeStartHooksAsync(runCancellation.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && lifetime.ApplicationStopping.IsCancellationRequested)
                        {
                            // Code that the hooks run can report the shutdown's cancellation as a failure of its own: a
                            // canceled pipeline step fails with an exception that wraps the cancellation, for example. The
                            // application is stopping, so the run ends as it does when a hook throws the cancellation.
                            logger.LogDebug(ex, "A startup hook failed while the application was stopping.");
                            throw new OperationCanceledException("The application stopped while its startup hooks ran.", ex, lifetime.ApplicationStopping);
                        }
                    }

                    // Call StartAsync directly so the startup span closes when startup completes,
                    // not when the application eventually shuts down.
                    await _host.StartAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    appHostStartActivity.SetError(ex);
                    throw;
                }
            }

            await _host.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // Do nothing
        }
        finally
        {
            // Disposing a linked source that wasn't canceled unlinks it from the caller's token and from
            // ApplicationStopping, so work that a startup hook started in the background with the token could never be
            // canceled, for example after a later hook or the host's start failed. The run is over, so cancel the token
            // before disposing it. When the run ends because the application stopped, it's already canceled.
            tokenCleanup.Value = await CancelAndDisposeRunTokenAsync(runCancellation, shutdownTimeout, logger).ConfigureAwait(false);
        }
    }

    // Returns the cleanup of the token, which still runs when a callback registered on the token outlives the wait.
    private static async Task<Task> CancelAndDisposeRunTokenAsync(CancellationTokenSource runCancellation, TimeSpan shutdownTimeout, ILogger logger)
    {
        // Canceling the token runs the callbacks that startup code registered on it, synchronously. Disposing it can wait
        // for those callbacks too: when the caller's token or ApplicationStopping is canceled, the canceling thread runs
        // the token's callbacks, and disposing a linked source waits for its registrations on those tokens to return,
        // even when the token already reports the cancellation. See
        // https://github.com/dotnet/runtime/blob/c3fbb8d0f4161c999d91fbc4c3c205ec8be5d380/src/libraries/System.Private.CoreLib/src/System/Threading/CancellationTokenRegistration.cs#L26-L58
        // A callback that blocks mustn't keep the run from ending and reporting why, such as a later hook's failure: a
        // caller that awaits the run before it disposes the application couldn't even dispose it. Cancel and dispose the
        // token on the thread pool instead, and wait no longer than the host gives the application to shut down. The
        // cleanup completes only once every callback has returned, so RunAsync keeps the run registered until then.
        var cleanup = Task.Run(() =>
        {
            CancelRunToken(runCancellation, logger);
            runCancellation.Dispose();
        });
        await cleanup.WaitAsync(shutdownTimeout).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!cleanup.IsCompleted)
        {
            // The source is disposed once the callback returns, rather than while it runs.
            logger.LogWarning(
                "A callback registered on the startup hooks' cancellation token didn't return within {ShutdownTimeout} when the run ended, so the run returns while the callback still runs, and DisposeAsync doesn't dispose the application before the callback returns.",
                shutdownTimeout);
        }

        return cleanup;
    }

    private static void CancelRunToken(CancellationTokenSource runCancellation, ILogger logger)
    {
        try
        {
            // This does nothing when the token is already canceled, for example when the run ends because the application
            // stopped.
            runCancellation.Cancel();
        }
        catch (AggregateException ex)
        {
            // The callbacks that startup code registered on the token run here. A failing callback mustn't replace the
            // run's own outcome.
            logger.LogWarning(ex, "A callback registered on the startup hooks' cancellation token failed when the run ended.");
        }
    }

    // Log startup information before BeforeStartEvent so it is visible even if a subscriber blocks.
    private void LogStartupInformation()
        => _host.Services.GetService<DistributedApplicationLifecycle>()?.LogStartupInformation();

    private static bool IsInspectMode(IConfiguration configuration)
        => string.Equals(configuration["AppHost:Operation"], "inspect", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs an application and blocks the calling thread until host shutdown is triggered and all
    /// <see cref="IHostedService"/> instances are stopped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When the Aspire app host is launched via <see cref="DistributedApplication.RunAsync"/> there are
    /// two possible modes that it is running in:
    /// </para>
    /// <list type="number">
    /// <item>Run mode; in run mode the app host runs until a shutdown of the app is triggered
    /// either by the users pressing <c>Ctrl-C</c>, the debugger detaching, or the browser associated
    /// with the dashboard being closed.</item>
    /// <item>Publish mode; in publish mode the app host runs just long enough to generate a
    /// manifest file that is used by deployment tool.</item>
    /// </list>
    /// <para>
    /// Developers extending the Aspire application model should consider the lifetime
    /// of <see cref="IHostedService"/> instances which are added to the dependency injection
    /// container. For more information on determining the mode that the app host is running
    /// in refer to <see cref="DistributedApplicationExecutionContext" />.
    /// </para>
    /// </remarks>
    public void Run()
    {
        RunAsync().Wait();
    }

    // Internal for testing
    internal async Task ExecuteBeforeStartHooksAsync(CancellationToken cancellationToken)
    {
        var configuration = _host.Services.GetRequiredService<IConfiguration>();
        using var beforeStartActivity = ProfilingTelemetry.StartAppHostBeforeStart(configuration);

        try
        {
            var eventSubscribers = _host.Services.GetServices<IDistributedApplicationEventingSubscriber>().ToArray();
            var eventing = _host.Services.GetRequiredService<IDistributedApplicationEventing>();
            var execContext = _host.Services.GetRequiredService<DistributedApplicationExecutionContext>();
            using (var eventSubscribersActivity = ProfilingTelemetry.StartAppHostEventingSubscribers(configuration, eventSubscribers.Length))
            {
                foreach (var subscriber in eventSubscribers)
                {
                    using var eventSubscriberActivity = ProfilingTelemetry.StartAppHostEventingSubscriber(configuration, subscriber.GetType());
                    try
                    {
                        await subscriber.SubscribeAsync(eventing, execContext, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        eventSubscriberActivity.SetError(ex);
                        eventSubscribersActivity.SetError(ex);
                        throw;
                    }
                }
            }

            var logger = _host.Services.GetRequiredService<ILogger<DistributedApplication>>();
#pragma warning disable CS0618 // Type or member is obsolete
            if (eventing is DistributedApplicationEventing { } eventingImpl && eventingImpl.HasSubscriptions<AfterEndpointsAllocatedEvent>())
            {
                logger.LogWarning("{EventName} is obsolete and is no longer raised by the DCP executor. Use {ResourceEventName} to observe per-resource endpoint allocation.", nameof(AfterEndpointsAllocatedEvent), nameof(ResourceEndpointsAllocatedEvent));
            }
#pragma warning restore CS0618 // Type or member is obsolete

            var beforeStartEvent = new BeforeStartEvent(_host.Services, _host.Services.GetRequiredService<DistributedApplicationModel>());
            using (var publishEventActivity = ProfilingTelemetry.StartAppHostPublishEvent(configuration, typeof(BeforeStartEvent)))
            {
                try
                {
                    await eventing.PublishAsync(beforeStartEvent, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    publishEventActivity.SetError(ex);
                    throw;
                }
            }

#pragma warning disable CS0618 // Hooks are obsolete, but still need to be supported until fully removed.
            var lifecycleHooks = _host.Services.GetServices<IDistributedApplicationLifecycleHook>().ToArray();
#pragma warning restore CS0618 // Hooks are obsolete, but still need to be supported until fully removed.
            var appModel = _host.Services.GetRequiredService<DistributedApplicationModel>();

            using (var lifecycleHooksActivity = ProfilingTelemetry.StartAppHostLifecycleHooks(configuration, lifecycleHooks.Length))
            {
                foreach (var lifecycleHook in lifecycleHooks)
                {
                    using var lifecycleHookActivity = ProfilingTelemetry.StartAppHostLifecycleHook(configuration, lifecycleHook.GetType());
                    try
                    {
                        await lifecycleHook.BeforeStartAsync(appModel, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        lifecycleHookActivity.SetError(ex);
                        lifecycleHooksActivity.SetError(ex);
                        throw;
                    }
                }
            }

            EnsureComputeEnvironmentAnnotationsApplied(appModel);

            // Execute the before-start pipeline step
            var pipeline = _host.Services.GetRequiredService<IDistributedApplicationPipeline>();
            // Cast to internal implementation to access ExecuteStepSequentiallyAsync
            if (pipeline is not DistributedApplicationPipeline pipelineImpl)
            {
                throw new InvalidOperationException($"The registered {nameof(IDistributedApplicationPipeline)} implementation '{pipeline.GetType().FullName}' does not support executing the '{WellKnownPipelineSteps.BeforeStart}' step during startup.");
            }

            var pipelineContext = new PipelineContext(
                appModel,
                execContext,
                _host.Services,
                logger,
                cancellationToken);

            // Run before-start steps sequentially (rather than as a parallel DAG) because they
            // mutate the shared DistributedApplicationModel — adding DeploymentTargetAnnotations
            // and ComputeEnvironmentAnnotations onto compute resources, removing default
            // container registries from the model, etc. The model and its resource annotation
            // collections are not thread-safe, so concurrent step execution would race on those
            // mutations.
            //
            // We also run BeforeStart against a clone of the pipeline so that step-graph
            // mutations performed during step resolution (e.g. NormalizeRequiredByToDependsOn
            // appending entries to built-in steps' DependsOnSteps) don't leak into the
            // singleton pipeline. Without the clone, model changes made by BeforeStart
            // steps (such as removing an unused default container registry) leave behind
            // stale dependency edges on the singleton, causing a later publish-time
            // ResolveStepsAsync to fail with "depends on unknown step" errors.
            using (var pipelineActivity = ProfilingTelemetry.StartAppHostBeforeStartPipeline(configuration, WellKnownPipelineSteps.BeforeStart))
            {
                try
                {
                    var beforeStartPipeline = pipelineImpl.Clone();
                    await beforeStartPipeline.ExecuteStepSequentiallyAsync(WellKnownPipelineSteps.BeforeStart, pipelineContext).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    pipelineActivity.SetError(ex);
                    throw;
                }
            }

            if (execContext.IsRunMode && configuration[KnownConfigNames.TestOutputPath] is not null)
            {
                // Discover tests only after events, legacy hooks, and the complete before-start
                // pipeline have finished mutating the model. Start collectors before hosted
                // services execute resources, without waiting for a CLI backchannel connection.
                cancellationToken.ThrowIfCancellationRequested();
                _host.Services.GetRequiredService<TestRunCoordinator>().Start(
                    _host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
            }
        }
        catch (Exception ex)
        {
            beforeStartActivity.SetError(ex);
            throw;
        }
        finally
        {
            if (_host.Services.GetService<InteractionServiceConsumerState>() is { } consumerState)
            {
                consumerState.Ready = true;
            }
        }
    }

    /// <summary>
    /// When the model contains exactly one compute environment, applies a
    /// <see cref="ComputeEnvironmentAnnotation"/> pointing to that environment to every
    /// <see cref="IComputeResource"/> that doesn't already have one.
    /// </summary>
    /// <remarks>
    /// This implements the "single compute environment is the default" convention: when only one
    /// compute environment is present (e.g., a single <c>AzureContainerAppEnvironmentResource</c>),
    /// developers don't need to call <c>WithComputeEnvironment(...)</c> on every compute resource —
    /// the unique environment is auto-assigned here. Resources that have been explicitly bound to a
    /// compute environment (via <c>WithComputeEnvironment</c> or otherwise) are left untouched.
    ///
    /// When zero or more than one compute environment is present we deliberately do nothing.
    /// - With zero compute environments there is no default to apply.
    /// - With multiple compute environments there is no unambiguous default; the developer must pick one explicitly per
    /// resource.
    ///
    /// Doing this once here, before the before-start pipeline runs, guarantees downstream
    /// consumers (per-environment prepare steps, deployment-target inspection helpers, etc.) see
    /// a consistent <see cref="ComputeEnvironmentAnnotation"/> on every compute resource that has
    /// a target environment — without each consumer needing to re-implement the "single env wins"
    /// fallback.
    /// </remarks>
    private static void EnsureComputeEnvironmentAnnotationsApplied(DistributedApplicationModel appModel)
    {
        var computeEnvironments = appModel.Resources.OfType<IComputeEnvironmentResource>().ToList();
        if (computeEnvironments.Count == 1)
        {
            var environment = computeEnvironments[0];
            foreach (var computeResource in appModel.Resources.OfType<IComputeResource>())
            {
                // Skip resources that already have an explicit compute environment binding so we
                // never override a developer's intentional choice.
                if (computeResource.GetComputeEnvironment() is null)
                {
                    computeResource.Annotations.Add(new ComputeEnvironmentAnnotation(environment));
                }
            }
        }
    }

    /// <summary>
    /// Apply locale from configuration early. At this point it is too early to write to the console so
    /// any error from applying the locale is saved to configuration and written once the host is built.
    /// </summary>
    private static void ApplyLocaleOverride(IConfiguration configuration, LocaleOverrideContext context)
    {
        context.LocaleOverride = LocaleHelpers.GetLocaleOverride(configuration);
        if (!string.IsNullOrEmpty(context.LocaleOverride))
        {
            context.OriginalCurrentCulture = CultureInfo.CurrentCulture;
            context.OriginalCurrentUICulture = CultureInfo.CurrentUICulture;
            context.OriginalDefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentCulture;
            context.OriginalDefaultThreadCurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture;

            var result = LocaleHelpers.TrySetLocaleOverride(context.LocaleOverride);

            context.OverrideErrorMessage = result switch
            {
                SetLocaleResult.InvalidLocale => $"Invalid locale '{context.LocaleOverride}' specified.",
                SetLocaleResult.UnsupportedLocale => $"Unsupported locale '{context.LocaleOverride}' specified. Supported locales are: {string.Join(", ", LocaleHelpers.SupportedLocales)}.",
                _ => null
            };
        }
    }

    private static void ResetLocaleOverride(LocaleOverrideContext context)
    {
        if (!string.IsNullOrEmpty(context.LocaleOverride))
        {
            CultureInfo.CurrentCulture = context.OriginalCurrentCulture!;
            CultureInfo.CurrentUICulture = context.OriginalCurrentUICulture!;
            CultureInfo.DefaultThreadCurrentCulture = context.OriginalDefaultThreadCurrentCulture!;
            CultureInfo.DefaultThreadCurrentUICulture = context.OriginalDefaultThreadCurrentUICulture!;
        }
    }

    Task IHost.StartAsync(CancellationToken cancellationToken) => StartAsync(cancellationToken);

    Task IHost.StopAsync(CancellationToken cancellationToken) => StopAsync(cancellationToken);

    internal struct DistributedApplicationDebuggerProxy(DistributedApplication app)
    {
        public readonly IHost Host => app._host;

        public List<ResourceStateDebugView> Resources
        {
            get
            {
                if (app._model == null)
                {
                    return [];
                }

                var results = new List<ResourceStateDebugView>(app._model.Resources.Count);
                foreach (var resource in app._model.Resources)
                {
                    foreach (var instanceName in resource.GetResolvedResourceNames())
                    {
                        app.ResourceNotifications.TryGetCurrentState(instanceName, out var resourceEvent);
                        results.Add(new() { Resource = resource, Snapshot = resourceEvent?.Snapshot });
                    }
                }

                return results;
            }
        }

        [DebuggerDisplay("{DebuggerToString(),nq}", Name = "{Resource.Name}", Type = "{Resource.GetType().FullName,nq}")]
        internal class ResourceStateDebugView
        {
            public required IResource Resource { get; init; }

            public required CustomResourceSnapshot? Snapshot { get; init; }

            private string DebuggerToString()
            {
                var value = $@"Type = {Resource.GetType().Name}, Name = ""{Resource.Name}"", State = {Snapshot?.State?.Text ?? "(null)"}";

                if (Snapshot?.HealthStatus is { } healthStatus)
                {
                    value += $", HealthStatus = {healthStatus}";
                }

                if (KnownResourceStates.TerminalStates.Contains(Snapshot?.State?.Text, StringComparers.ResourceState))
                {
                    if (Snapshot?.ExitCode is { } exitCode)
                    {
                        value += $", ExitCode = {exitCode}";
                    }
                }

                return value;
            }
        }
    }
}
