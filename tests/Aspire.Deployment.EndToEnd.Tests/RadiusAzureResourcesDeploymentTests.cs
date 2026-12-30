// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Deployment.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Deployment.EndToEnd.Tests;

/// <summary>
/// Tests the diagnostic for unsupported Azure resource references when publishing to Radius.
/// </summary>
public sealed class RadiusAzureResourcesDeploymentTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PublishWithAzureKeyVaultReferenceFailsFast()
    {
        if (!DeploymentE2ETestHelpers.IsRunningInCI)
        {
            var localCurrentBuildStrategy = DeploymentE2ETestHelpers.GetCurrentBuildCliInstallStrategy();
            if (localCurrentBuildStrategy.Mode is CliInstallMode.InstallScript &&
                localCurrentBuildStrategy.Quality is null &&
                localCurrentBuildStrategy.Version is null)
            {
                Assert.Skip("Local Radius/Azure gap testing requires an explicit current-build CLI strategy. Set ASPIRE_E2E_ARCHIVE to a localhive archive or configure ASPIRE_E2E_QUALITY, ASPIRE_E2E_VERSION, or GITHUB_PR_NUMBER.");
            }
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cts.Token, TestContext.Current.CancellationToken);
        var cancellationToken = linkedCts.Token;

        using var workspace = TemporaryWorkspace.Create(output);
        const string projectName = "RadiusAzureGap";

        using var terminal = DeploymentE2ETestHelpers.CreateTestTerminal();
        var pendingRun = terminal.RunAsync(cancellationToken);

        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));

        await auto.PrepareEnvironmentAsync(workspace, counter);
        await auto.InstallCurrentBuildAspireCliAsync(counter, output);

        output.WriteLine("Creating an AppHost with a Radius workload that references Azure Key Vault...");
        await auto.AspireNewAsync(projectName, counter, template: AspireTemplate.EmptyAppHost);

        await auto.TypeAsync($"cd {projectName}");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        await auto.TypeAsync("aspire add Aspire.Hosting.Radius --all --non-interactive");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(3));

        await auto.TypeAsync("aspire add Aspire.Hosting.Azure.KeyVault --all --non-interactive");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(3));

        var appHostFilePath = Path.Combine(
            workspace.WorkspaceRoot.FullName,
            projectName,
            $"{projectName}.AppHost",
            "AppHost.cs");

        File.WriteAllText(appHostFilePath,
            """
            // Licensed to the .NET Foundation under one or more agreements.
            // The .NET Foundation licenses this file to you under the MIT license.

            #pragma warning disable ASPIRERADIUS003

            var builder = DistributedApplication.CreateBuilder(args);

            var radius = builder.AddRadiusEnvironment("radius")
                .WithAzureProvider(
                    subscriptionId: "11111111-1111-1111-1111-111111111111",
                    resourceGroup: "rg-radius-gap",
                    azure => azure.WithWorkloadIdentity(
                        tenantId: "22222222-2222-2222-2222-222222222222",
                        clientId: "33333333-3333-3333-3333-333333333333"));

            var vault = builder.AddAzureKeyVault("vault");

            builder.AddContainer("consumer", "mcr.microsoft.com/azuredocs/aci-helloworld", "latest")
                .WithImageSHA256("456a1150aa41340a14c7be1342deda2cde9e6e7df9fde6b8a69de0ae04f92fad")
                .WithReference(vault)
                .WithComputeEnvironment(radius);

            builder.Build().Run();
            """);

        await auto.TypeAsync($"cd {projectName}.AppHost");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter);

        // Bound the command so a regression to waiting on Azure provisioning fails the test.
        await auto.TypeAsync(
            "set +e; " +
            "ASPIRE_LOCALE_OVERRIDE=en timeout 120s aspire publish --output-path ../out --non-interactive > ../publish.log 2>&1; " +
            "echo \"$?\" > ../publish.exitcode");
        await auto.EnterAsync();
        await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(3));

        await auto.TypeAsync("exit");
        await auto.EnterAsync();

        await pendingRun;

        var projectPath = Path.Combine(workspace.WorkspaceRoot.FullName, projectName);
        var publishOutput = await File.ReadAllTextAsync(Path.Combine(projectPath, "publish.log"), cancellationToken);
        output.WriteLine(publishOutput);
        var exitCode = await File.ReadAllTextAsync(Path.Combine(projectPath, "publish.exitcode"), cancellationToken);
        Assert.NotEqual("124", exitCode.Trim());
        Assert.NotEqual("0", exitCode.Trim());
        Assert.Contains("Radius does not support cloud-managed Azure resources", publishOutput, StringComparison.Ordinal);
        var outputPath = Path.Combine(projectPath, "out");
        Assert.Empty(Directory.Exists(outputPath) ? Directory.EnumerateFiles(outputPath, "app.bicep", SearchOption.AllDirectories) : []);
    }
}
