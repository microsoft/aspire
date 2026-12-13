// Directory.Build.targets replaces this package with the repository project.
#:package Aspire.Hosting.AppHost@*
#:property IsAspireHost=true
#:property PublishAot=false
#:property UserSecretsId=aspire-localization-captures-playground

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);

// Use the repository dashboard so the captures show this checkout's dashboard strings.
// capture-dashboard.cs can point DcpPublisher:DashboardPath at another build instead.
if (string.IsNullOrWhiteSpace(builder.Configuration["DcpPublisher:DashboardPath"]))
{
    builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
}

// The built-in Start, Stop, and Restart labels come from Aspire.Hosting's CommandStrings.resx and
// are resolved in this process, so they follow the AppHost culture rather than the dashboard
// language. The custom command shows a confirmation dialog whose buttons come from the dashboard
// and whose message comes from this file.
builder.AddDotnetProject("worker", "worker/worker.cs")
    .WithCommand(
        name: "reset-cache",
        displayName: "Reset cache",
        executeCommand: _ => Task.FromResult(CommandResults.Success()),
        commandOptions: new CommandOptions
        {
            Description = "Clears the worker's cache.",
            ConfirmationMessage = "Reset the worker cache? Cached data will be lost.",
            IconName = "ArrowReset"
        });

builder.Build().Run();
