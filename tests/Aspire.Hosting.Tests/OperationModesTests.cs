// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREWATCH001

using Aspire.Hosting.Ats;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Aspire.Shared;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class OperationModesTests(ITestOutputHelper outputHelper)
{
    [Fact]
    public async Task VerifyBackwardsCompatibleRunModeInvocation()
    {
        // The purpose of this test is to verify that the apphost executable will continue
        // to enter run mode if executed without any arguments.

        using var builder = TestDistributedApplicationBuilder.Create().WithTestAndResourceLogging(outputHelper);
        
        var tcs = new TaskCompletionSource<DistributedApplicationExecutionContext>();
        builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((e, ct) => {
            var context = e.Services.GetRequiredService<DistributedApplicationExecutionContext>();
            tcs.SetResult(context);
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        
        await app.StartAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        var context = await tcs.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        await app.StopAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.Equal(DistributedApplicationOperation.Run, context.Operation);
        Assert.True(context.IsRunMode);
    }

    [Fact]
    public async Task VerifyExplicitRunModeInvocation()
    {
        // The purpose of this test is to verify that the apphost executable will enter
        // run mode if executed with the "--operation run" argument.

        using var builder = TestDistributedApplicationBuilder
            .Create(["--operation", "run"])
            .WithTestAndResourceLogging(outputHelper);
        
        var tcs = new TaskCompletionSource<DistributedApplicationExecutionContext>();
        builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((e, ct) => {
            var context = e.Services.GetRequiredService<DistributedApplicationExecutionContext>();
            tcs.SetResult(context);
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        
        await app.StartAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        var context = await tcs.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        await app.StopAsync().WaitAsync(TestConstants.LongTimeoutTimeSpan);

        Assert.Equal(DistributedApplicationOperation.Run, context.Operation);
        Assert.True(context.IsRunMode);
    }

    [Fact]
    public async Task VerifyExplicitRunModeWithPublisherInvocation()
    {
        // The purpose of this test is to verify that the apphost executable will enter
        // run mode if executed with the "--operation run" argument.

        using var builder = TestDistributedApplicationBuilder
            .Create(["--operation", "run", "--publisher", "manifest"])
            .WithTestAndResourceLogging(outputHelper);
        
        var tcs = new TaskCompletionSource<DistributedApplicationExecutionContext>();
        builder.Eventing.Subscribe<AfterResourcesCreatedEvent>((e, ct) => {
            var context = e.Services.GetRequiredService<DistributedApplicationExecutionContext>();
            tcs.SetResult(context);
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        
        await app.StartAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        var context = await tcs.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        await app.StopAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.Equal(DistributedApplicationOperation.Run, context.Operation);
        Assert.True(context.IsRunMode);
    }

    [Fact]
    public async Task VerifyBackwardsCompatiblePublishModeInvocation()
    {
        // The purpose of this test is to verify that the apphost executable will continue
        // to enter publish mode if the --publisher argument is specified.

        using var builder = TestDistributedApplicationBuilder
            .Create(["--publisher", "manifest", "--output-path", "test-output-path"])
            .WithTestAndResourceLogging(outputHelper);

        // TOOD: This won't work because this event does not fire in publish mode. We need
        //       another way to get at this internal state.
        var tcs = new TaskCompletionSource<DistributedApplicationExecutionContext>();
        builder.Eventing.Subscribe<BeforeStartEvent>((e, ct) => {
            var context = e.Services.GetRequiredService<DistributedApplicationExecutionContext>();
            tcs.SetResult(context);
            return Task.CompletedTask;
        });

        using var app = builder.Build();
        
        await app.StartAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        var context = await tcs.Task.WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        await app.StopAsync().WaitAsync(TestConstants.DefaultTimeoutTimeSpan);

        Assert.Equal(DistributedApplicationOperation.Publish, context.Operation);
        Assert.True(context.IsPublishMode);
    }

    [Fact]
    public void VerifyExplicitPublishModeInvocation()
    {
        // The purpose of this test is to verify that the apphost executable will continue
        // to enter publish mode if the --publisher argument is specified.

        using var builder = TestDistributedApplicationBuilder
            .Create(["--operation", "publish", "--publisher", "manifest", "--output-path", "test-output-path"])
            .WithTestAndResourceLogging(outputHelper);
        Assert.Equal(DistributedApplicationOperation.Publish, builder.ExecutionContext.Operation);
    }

    [Fact]
    public void ResourceWatchIsOffByDefaultInRunMode()
    {
        using var builder = TestDistributedApplicationBuilder
            .Create()
            .WithTestAndResourceLogging(outputHelper);

        Assert.True(builder.ExecutionContext.IsRunMode);
        Assert.False(builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("1", true)]
    [InlineData("2", true)]
    [InlineData("0", false)]
    public void ConfiguredResourceWatchDefaultAcceptsBooleansAndIntegers(string value, bool expected)
    {
        // The code option is the opposite of the expected value, so the result shows that configuration won.
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.DefaultResourceWatchEnabled = !expected,
            outputHelper,
            $"AppHost:Run:DefaultResourceWatchEnabled={value}");

        Assert.Equal(expected, builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CodeOptionAppliesWhenResourceWatchDefaultIsNotConfigured(bool codeDefault)
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.DefaultResourceWatchEnabled = codeDefault,
            outputHelper);

        Assert.Equal(codeDefault, builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("1")]
    public void PerRunSwitchTurnsResourceWatchDefaultOffAheadOfConfigurationAndCode(string switchValue)
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.DefaultResourceWatchEnabled = true,
            outputHelper,
            "AppHost:Run:DefaultResourceWatchEnabled=true",
            $"ASPIRE_RESOURCE_WATCH_DISABLE_DEFAULT={switchValue}");

        Assert.False(builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Fact]
    public void PerRunSwitchCannotBeTurnedBackOnByALaterConfigurationSource()
    {
        // Arguments passed to the AppHost are added to configuration after environment variables. A false value from
        // a later source must not cancel the switch that an earlier source turned on.
        using var builder = DistributedApplicationTestingBuilder.Create(
            ["ASPIRE_RESOURCE_WATCH_DISABLE_DEFAULT=false"],
            (options, settings) =>
            {
                options.DefaultResourceWatchEnabled = true;
                settings.Configuration!.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ASPIRE_RESOURCE_WATCH_DISABLE_DEFAULT"] = "true"
                });
            });

        Assert.False(builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Fact]
    public void PerRunSwitchSetToFalseLeavesResourceWatchDefaultUnchanged()
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.DefaultResourceWatchEnabled = true,
            outputHelper,
            "ASPIRE_RESOURCE_WATCH_DISABLE_DEFAULT=false");

        Assert.True(builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData("yes", false)]
    [InlineData("yes", null)]
    [InlineData("", true)]
    public async Task InvalidResourceWatchDefaultIsIgnoredWithOneWarning(string value, bool? codeDefault)
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            options => options.DefaultResourceWatchEnabled = codeDefault,
            outputHelper,
            $"AppHost:Run:DefaultResourceWatchEnabled={value}");
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.Equal(codeDefault ?? false, builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
        var warning = Assert.Single(app.Services.GetFakeLogCollector().GetSnapshot(),
            record => record.Category == ResourceWatch.NoticeCategory);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal((int)ResourceWatchNotice.InvalidDefaultEnabled, warning.Id.Id);
        Assert.Equal(
            $"Ignoring 'AppHost:Run:DefaultResourceWatchEnabled' value '{value}': it must be 'true', 'false', or an integer. " +
            "The AppHost's DefaultResourceWatchEnabled option or the built-in default applies instead.",
            warning.Message);
    }

    [Fact]
    public async Task ValidResourceWatchDefaultLogsNoWarning()
    {
        using var builder = TestDistributedApplicationBuilder.Create(
            outputHelper,
            "AppHost:Run:DefaultResourceWatchEnabled=1");
        builder.Services.AddLogging(logging => logging.AddFakeLogging());
        using var app = builder.Build();

        await app.ExecuteBeforeStartHooksAsync(TestContext.Current.CancellationToken).DefaultTimeout();

        Assert.DoesNotContain(app.Services.GetFakeLogCollector().GetSnapshot(), record => record.Category == ResourceWatch.NoticeCategory);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PolyglotBuilderOptionsPassTheResourceWatchDefault(bool codeDefault)
    {
        var builder = DistributedApplication.CreateBuilder(new CreateBuilderOptions
        {
            DisableDashboard = true,
            DefaultResourceWatchEnabled = codeDefault
        });
        using var app = builder.Build();

        Assert.Equal(codeDefault, builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Fact]
    public void ResourceWatchDefaultIsOffInPublishModeEvenWhenConfigured()
    {
        // The run configuration is only meaningful in run mode; publish mode always reports defaults.

        using var builder = TestDistributedApplicationBuilder
            .Create(["--operation", "publish", "--publisher", "manifest", "--output-path", "test-output-path", "AppHost:Run:DefaultResourceWatchEnabled=true"])
            .WithTestAndResourceLogging(outputHelper);

        Assert.True(builder.ExecutionContext.IsPublishMode);
        Assert.False(builder.ExecutionContext.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Fact]
    public void RunConfigurationIsDefaultWhenExecutionContextConstructedForPublish()
    {
        // The run configuration only applies to run mode. Even if a caller constructs options with watch
        // enabled and a Publish operation, the execution context must report defaults (publish never watches).

        var options = new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Publish)
        {
            RunConfiguration = new RunConfiguration { DefaultResourceWatchEnabled = true }
        };

        var context = new DistributedApplicationExecutionContext(options);

        Assert.True(context.IsPublishMode);
        Assert.False(context.RunConfiguration.DefaultResourceWatchEnabled);
    }

    [Fact]
    public void RunConfigurationIsNeverNull()
    {
        // Every constructor must produce a usable run configuration so integrations never have to null-check it.

        Assert.NotNull(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run).RunConfiguration);
        Assert.NotNull(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Publish, "manifest").RunConfiguration);
        Assert.NotNull(new DistributedApplicationExecutionContext(new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Run)).RunConfiguration);
    }
}
