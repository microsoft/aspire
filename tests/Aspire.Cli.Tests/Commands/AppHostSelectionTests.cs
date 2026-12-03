// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using Aspire.Cli.Commands;
using Aspire.Cli.Resources;
using Aspire.Cli.Telemetry;
using Aspire.Cli.Tests.Telemetry;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.AspNetCore.InternalTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Cli.Tests.Commands;

public class AppHostSelectionTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData("restore")]
    [InlineData("run")]
    [InlineData("test")]
    [InlineData("publish")]
    public async Task WithMultipleAppHostsAndPickerUnavailable_ReturnsMissingRequiredArgument(string command)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var executionContext = workspace.CreateExecutionContext();
        executionContext.HomeDirectory.Create();
        foreach (var name in new[] { "First", "Second" })
        {
            var directory = workspace.WorkspaceRoot.CreateSubdirectory(name);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, $"{name}.AppHost.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        }

        var interaction = new TestInteractionService { SupportsSelectionPrompts = false };
        var telemetryLogger = new FakeLogger<AspireCliTelemetry>();
        using var telemetry = new TelemetryFixture(logger: telemetryLogger, executionContext: executionContext);
        var services = CliTestHelper.CreateServiceCollection(workspace, outputHelper, options =>
        {
            options.EnabledFeatures = [KnownFeatures.TestCommandEnabled];
            // The command requests a picker, but the terminal cannot display it.
            options.CliHostEnvironmentFactory = _ => new TestCliHostEnvironment(supportsInteractiveInput: true);
            options.AppHostProjectFactory = _ => new TestAppHostProjectFactory
            {
                RunAsyncCallback = (_, _) => throw new InvalidOperationException("The AppHost should not run.")
            };
            options.InteractionServiceFactory = _ => interaction;
            options.TelemetryFactory = _ => telemetry.Telemetry;
            options.DotNetCliRunnerFactory = _ => new TestDotNetCliRunner
            {
                RestoreAsyncCallback = (_, _, _) => throw new InvalidOperationException("The AppHost should not be restored.")
            };
        });
        using var provider = services.BuildServiceProvider();

        var exitCode = await provider.GetRequiredService<RootCommand>().Parse(command).InvokeAsync().DefaultTimeout();

        Assert.Equal(CliExitCodes.MissingRequiredArgument, exitCode);
        Assert.Equal(
            string.Format(CultureInfo.CurrentCulture, InteractionServiceStrings.SelectionPromptUnavailableWithAlternative, InteractionServiceStrings.SelectAppHostToUse.Trim(), "'--apphost <path>'"),
            Assert.Single(interaction.DisplayedErrors));
        Assert.DoesNotContain(telemetryLogger.Collector.GetSnapshot(), record => record.Id.Name == TelemetryConstants.Events.Error);
    }
}
