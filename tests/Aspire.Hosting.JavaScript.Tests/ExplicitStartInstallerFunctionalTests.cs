// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.JavaScript.Tests;

[RequiresTools(["node", "npm"])]
public class ExplicitStartInstallerFunctionalTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task ManualStartBypassesUnavailableInstallerDependency()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var appPath = workspace.Path;
        var installMarkerPath = Path.Combine(appPath, "installs.txt");

        File.WriteAllText(Path.Combine(appPath, "app.js"),
            """
            const http = require('http');
            http.createServer((req, res) => res.end('Hello from npm!')).listen(process.env.PORT);
            """);

        File.WriteAllText(Path.Combine(appPath, "package.json"),
            """
            {
                "name": "explicit-start-installer-dependency-test",
                "version": "1.0.0",
                "scripts": {
                    "start": "node app.js",
                    "postinstall": "node -e \"require('fs').appendFileSync('installs.txt', 'x')\""
                }
            }
            """);

        using var builder = TestDistributedApplicationBuilder.Create()
            .WithTestAndResourceLogging(testOutputHelper);

        var dependency = builder.AddJavaScriptApp("unavailable-dependency", appPath, "start")
            .WithNpm(install: false)
            .WithExplicitStart();
        var npmApp = builder.AddJavaScriptApp("npmapp", appPath, "start")
            .WithNpm(install: true, installArgs: ["--no-audit", "--no-fund"])
            .WithExplicitStart();
        var installer = Assert.Single(builder.Resources.OfType<JavaScriptInstallerResource>(), resource => resource.Name == "npmapp-installer");
        builder.CreateResourceBuilder(installer).WaitFor(dependency);

        await using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;

        try
        {
            await app.StartAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
            await notifications.WaitForResourceAsync("npmapp", KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
            await notifications.WaitForResourceAsync(installer.Name, KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
            await notifications.WaitForResourceAsync("unavailable-dependency", KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

            var parentStart = app.ResourceCommands.ExecuteCommandAsync(npmApp.Resource, KnownResourceCommands.StartCommand, token);
            await notifications.WaitForResourceAsync(installer.Name, KnownResourceStates.Waiting, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

            var installerStart = await app.ResourceCommands.ExecuteCommandAsync(installer, KnownResourceCommands.StartCommand, token)
                .DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

            Assert.True(installerStart.Success, installerStart.Message);
            await notifications.WaitForResourceAsync(installer.Name, e => e.Snapshot.State?.Text == KnownResourceStates.Finished && e.Snapshot.ExitCode == 0, token)
                .DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
            await notifications.WaitForResourceAsync("npmapp", KnownResourceStates.Running, token)
                .DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
            Assert.Equal("x", File.ReadAllText(installMarkerPath));

            await parentStart.DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        }
        finally
        {
            await app.StopAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        }
    }

    [Fact]
    public async Task ExplicitStartAppDefersInstallerUntilAppIsStarted()
    {
        using var workspace = TemporaryWorkspace.Create(testOutputHelper);
        var appPath = workspace.Path;
        var installMarkerPath = Path.Combine(appPath, "installs.txt");

        File.WriteAllText(Path.Combine(appPath, "app.js"),
            """
            const http = require('http');
            http.createServer((req, res) => res.end('Hello from npm!')).listen(process.env.PORT);
            """);

        // npm runs the root package's postinstall script, which records each installer run.
        File.WriteAllText(Path.Combine(appPath, "package.json"),
            """
            {
                "name": "explicit-start-installer-test",
                "version": "1.0.0",
                "scripts": {
                    "start": "node app.js",
                    "postinstall": "node -e \"require('fs').appendFileSync('installs.txt', 'x')\""
                }
            }
            """);

        using var builder = TestDistributedApplicationBuilder.Create()
            .WithTestAndResourceLogging(testOutputHelper);

        const string appName = "npmapp";
        const string installerName = $"{appName}-installer";

        // A BeforeResourceStartedEvent subscriber registered before the app, which waits for the installer.
        // Subscribers run sequentially, so the deferred installer must be started independently of them.
        builder.Eventing.Subscribe<BeforeResourceStartedEvent>(async (e, ct) =>
        {
            if (e.Resource.Name == appName)
            {
                var notificationService = e.Services.GetRequiredService<ResourceNotificationService>();
                await notificationService.WaitForResourceAsync(installerName, KnownResourceStates.Finished, ct);
            }
        });

        var npmApp = builder.AddJavaScriptApp(appName, appPath, "start")
            .WithNpm(install: true, installArgs: ["--no-audit", "--no-fund"])
            .WithHttpEndpoint(env: "PORT")
            .WithExplicitStart();

        await using var app = builder.Build();
        var notifications = app.ResourceNotifications;
        var token = TestContext.Current.CancellationToken;

        await app.StartAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        await notifications.WaitForResourceAsync(appName, KnownResourceStates.NotStarted, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        var installerEvent = await notifications.WaitForResourceAsync(installerName, e => !string.IsNullOrEmpty(e.Snapshot.State?.Text), token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Equal(KnownResourceStates.NotStarted, installerEvent.Snapshot.State?.Text);
        Assert.False(File.Exists(installMarkerPath));

        var startResult = await app.ResourceCommands.ExecuteCommandAsync(npmApp.Resource, KnownResourceCommands.StartCommand, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.True(startResult.Success, startResult.Message);

        await notifications.WaitForResourceAsync(installerName, e => e.Snapshot.State?.Text == KnownResourceStates.Finished && e.Snapshot.ExitCode == 0, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        await notifications.WaitForResourceAsync(appName, KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Equal("x", File.ReadAllText(installMarkerPath));

        using (var client = app.CreateHttpClient(appName, "http"))
        {
            Assert.Equal("Hello from npm!", await client.GetStringAsync("/", token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan));
        }

        // Restarting the app must not rerun the installer that already completed.
        var stopResult = await app.ResourceCommands.ExecuteCommandAsync(npmApp.Resource, KnownResourceCommands.StopCommand, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.True(stopResult.Success, stopResult.Message);
        await notifications.WaitForResourceAsync(appName, e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text), token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);

        startResult = await app.ResourceCommands.ExecuteCommandAsync(npmApp.Resource, KnownResourceCommands.StartCommand, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.True(startResult.Success, startResult.Message);
        await notifications.WaitForResourceAsync(appName, KnownResourceStates.Running, token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
        Assert.Equal("x", File.ReadAllText(installMarkerPath));

        await app.StopAsync(token).DefaultTimeout(TestConstants.LongTimeoutTimeSpan);
    }
}
