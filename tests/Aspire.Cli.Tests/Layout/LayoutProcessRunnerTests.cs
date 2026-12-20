// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Layout;
using Aspire.Cli.Tests.TestServices;
using Aspire.Shared;

namespace Aspire.Cli.Tests.LayoutTests;

public class LayoutProcessRunnerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HelpersUseOwnedTreeWithoutCooperativeWatchdog(bool background)
    {
        IDictionary<string, string>? capturedEnvironment = null;
        ChildProcessOptions? capturedOptions = null;
        var factory = new TestChildProcessFactory
        {
            AssertionCallback = (_, environment, _, options) =>
            {
                capturedEnvironment = environment;
                capturedOptions = options;
            }
        };
        var runner = new LayoutProcessRunner(factory);

        if (background)
        {
            await using var execution = await runner.StartAsync("tool", ["arg"]);
        }
        else
        {
            await runner.RunAsync("tool", ["arg"], ct: TestContext.Current.CancellationToken);
        }

        Assert.NotNull(capturedOptions);
        Assert.Equal(ChildProcessLifetime.OwnedTree, capturedOptions.Lifetime);
        Assert.NotNull(capturedEnvironment);
        Assert.Empty(capturedEnvironment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HelpersPreserveCallerEnvironmentWithoutMutatingIt(bool background)
    {
        IDictionary<string, string>? capturedEnvironment = null;
        var factory = new TestChildProcessFactory
        {
            AssertionCallback = (_, environment, _, _) => capturedEnvironment = environment
        };
        var runner = new LayoutProcessRunner(factory);
        var environment = new Dictionary<string, string> { ["CUSTOM"] = "value" };

        if (background)
        {
            await using var execution = await runner.StartAsync("tool", ["arg"], environmentVariables: environment);
        }
        else
        {
            await runner.RunAsync("tool", ["arg"], environmentVariables: environment, ct: TestContext.Current.CancellationToken);
        }

        Assert.NotNull(capturedEnvironment);
        Assert.Equal(new KeyValuePair<string, string>("CUSTOM", "value"), Assert.Single(capturedEnvironment));
        Assert.Equal(new KeyValuePair<string, string>("CUSTOM", "value"), Assert.Single(environment));
        Assert.NotSame(environment, capturedEnvironment);
    }

    [Fact]
    public async Task StartAsync_PreservesOptionsEnvironmentAndOverlaysExplicitVariables()
    {
        IDictionary<string, string>? capturedEnvironment = null;
        var factory = new TestChildProcessFactory
        {
            AssertionCallback = (_, environment, _, _) => capturedEnvironment = environment
        };
        var runner = new LayoutProcessRunner(factory);
        var optionsEnvironment = new Dictionary<string, string>
        {
            ["FROM_OPTIONS"] = "kept",
            ["SHARED"] = "from-options"
        };
        var explicitEnvironment = new Dictionary<string, string>
        {
            ["SHARED"] = "from-parameter"
        };

        await using var fromOptionsOnly = await runner.StartAsync(
            "tool",
            ["arg"],
            options: new ChildProcessOptions { EnvironmentVariables = optionsEnvironment });

        Assert.NotNull(capturedEnvironment);
        Assert.Equal("kept", capturedEnvironment["FROM_OPTIONS"]);
        Assert.Equal("from-options", capturedEnvironment["SHARED"]);

        await using var merged = await runner.StartAsync(
            "tool",
            ["arg"],
            environmentVariables: explicitEnvironment,
            options: new ChildProcessOptions { EnvironmentVariables = optionsEnvironment });

        Assert.NotNull(capturedEnvironment);
        Assert.Equal("kept", capturedEnvironment["FROM_OPTIONS"]);
        Assert.Equal("from-parameter", capturedEnvironment["SHARED"]);
        Assert.Equal("from-options", optionsEnvironment["SHARED"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_ClonesOptionsAndPreservesParentExitOptIn(bool optInArgument)
    {
        ChildProcessOptions? capturedOptions = null;
        var factory = new TestChildProcessFactory
        {
            AssertionCallback = (_, _, _, options) => capturedOptions = options
        };
        var runner = new LayoutProcessRunner(factory);
        var callerOptions = new ChildProcessOptions { KillOnParentExit = !optInArgument };

        await using var execution = await runner.StartAsync("tool", ["arg"], options: callerOptions, killOnParentExit: optInArgument);

        Assert.NotNull(capturedOptions);
        Assert.True(capturedOptions.KillOnParentExit);
        Assert.Equal(ChildProcessLifetime.OwnedTree, capturedOptions.Lifetime);
        Assert.NotSame(callerOptions, capturedOptions);
        Assert.Equal(!optInArgument, callerOptions.KillOnParentExit);
        Assert.Equal(ChildProcessLifetime.CallerManaged, callerOptions.Lifetime);
    }

    [Fact]
    public async Task StartAsync_DetachedChildDoesNotBecomeAnOwnedTree()
    {
        ChildProcessOptions? capturedOptions = null;
        var factory = new TestChildProcessFactory
        {
            AssertionCallback = (_, _, _, options) => capturedOptions = options
        };
        var runner = new LayoutProcessRunner(factory);

        await using var execution = await runner.StartAsync("tool", ["arg"], options: new ChildProcessOptions { Detached = true });

        Assert.NotNull(capturedOptions);
        Assert.True(capturedOptions.Detached);
        Assert.Equal(ChildProcessLifetime.CallerManaged, capturedOptions.Lifetime);
    }

    [Fact]
    public async Task StartAsync_AppHostKeepsItsDistinctCleanupPolicy()
    {
        ChildProcessOptions? capturedOptions = null;
        var factory = new TestChildProcessFactory
        {
            AssertionCallback = (_, _, _, options) => capturedOptions = options
        };
        var runner = new LayoutProcessRunner(factory);

        await using var execution = await runner.StartAsync("tool", ["arg"],
            options: new ChildProcessOptions { Lifetime = ChildProcessLifetime.AppHost }, killOnParentExit: true);

        Assert.NotNull(capturedOptions);
        Assert.True(capturedOptions.KillOnParentExit);
        Assert.Equal(ChildProcessLifetime.AppHost, capturedOptions.Lifetime);
    }
}
