// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Deployment.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Deployment.EndToEnd.Tests;

/// <summary>
/// End-to-end tests for Azure Container Registry provisioning under <c>aspire start</c>.
/// </summary>
public sealed class AzureContainerRegistryRunModeTests(ITestOutputHelper output)
{
    // Timeout set to 30 minutes for Azure resource provisioning.
    private static readonly TimeSpan s_testTimeout = TimeSpan.FromMinutes(30);

    [Fact]
    public async Task ReferencedContainerRegistryIsProvisionedInRunMode()
    {
        using var cts = new CancellationTokenSource(s_testTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            cts.Token, TestContext.Current.CancellationToken);
        var cancellationToken = linkedCts.Token;

        await ReferencedContainerRegistryIsProvisionedInRunModeCore(cancellationToken);
    }

    private async Task ReferencedContainerRegistryIsProvisionedInRunModeCore(CancellationToken cancellationToken)
    {
        var subscriptionId = AzureAuthenticationHelpers.TryGetSubscriptionId();
        if (string.IsNullOrEmpty(subscriptionId))
        {
            Assert.Skip("Azure subscription not configured. Set ASPIRE_DEPLOYMENT_TEST_SUBSCRIPTION.");
        }

        if (!AzureAuthenticationHelpers.IsAzureAuthAvailable())
        {
            if (DeploymentE2ETestHelpers.IsRunningInCI)
            {
                Assert.Fail("Azure authentication not available in CI. Check OIDC configuration.");
            }
            else
            {
                Assert.Skip("Azure authentication not available. Run 'az login' to authenticate.");
            }
        }

        using var workspace = TemporaryWorkspace.Create(output);
        var startTime = DateTime.UtcNow;
        var resourceGroupName = DeploymentE2ETestHelpers.GenerateResourceGroupName("acr-run");
        var tenantId = AzureAuthenticationHelpers.GetTenantId();

        output.WriteLine($"Test: {nameof(ReferencedContainerRegistryIsProvisionedInRunMode)}");
        output.WriteLine($"Resource Group: {resourceGroupName}");
        output.WriteLine($"Subscription: {subscriptionId[..8]}...");
        output.WriteLine($"Workspace: {workspace.WorkspaceRoot.FullName}");

        using var terminal = DeploymentE2ETestHelpers.CreateTestTerminal();
        var pendingRun = terminal.RunAsync(cancellationToken);
        var counter = new SequenceCounter();
        var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
        var appHostStarted = false;

        try
        {
            output.WriteLine("Step 1: Preparing environment...");
            await auto.PrepareEnvironmentAsync(workspace, counter);

            await auto.InstallCurrentBuildAspireCliAsync(counter, output);

            output.WriteLine("Step 3: Creating single-file AppHost with aspire init...");
            await auto.AspireInitAsync(counter);

            output.WriteLine("Step 4: Adding Azure Container Registry hosting package...");
            await auto.TypeAsync("aspire add Aspire.Hosting.Azure.ContainerRegistry");
            await auto.EnterAsync();
            await auto.WaitForAspireAddCompletionAsync(counter);

            output.WriteLine("Step 5: Modifying apphost.cs to reference a container registry...");
            var appHostFilePath = Path.Combine(workspace.WorkspaceRoot.FullName, "apphost.cs");
            var appHostContent = File.ReadAllText(appHostFilePath);
            appHostContent = appHostContent.Replace(
                "builder.Build().Run();",
                """
                // A registry is only provisioned in run mode when a resource references it.
                // "unused" is declared but never referenced, so it must stay out of the model
                // and must not be created in Azure.
                var registry = builder.AddAzureContainerRegistry("registry");
                builder.AddAzureContainerRegistry("unused");

                // A long-lived executable is the lightest consumer that can receive the
                // registry's environment variables without building or pulling an image.
                builder.AddExecutable("consumer", "sleep", ".", "3600")
                    .WithReference(registry);

                builder.Build().Run();
                """);
            File.WriteAllText(appHostFilePath, appHostContent);

            // The checks are scripted rather than expressed as shell one-liners because the terminal
            // automator types commands into an interactive prompt, where nested quoting is fragile.
            var validateScriptPath = Path.Combine(workspace.WorkspaceRoot.FullName, "validate-registry.py");
            File.WriteAllText(validateScriptPath, """
                import json
                import sys
                from pathlib import Path

                def load_json(path):
                    # `aspire describe` can print launch/build preamble text before the payload
                    # when run locally:
                    #   Building...
                    #   { "resources": [ ... ] }
                    # Parse from the first JSON token so the check works in both CI and local runs.
                    text = Path(path).read_text(encoding="utf-8")
                    starts = [i for i in (text.find("{"), text.find("[")) if i >= 0]
                    assert starts, f"{path} did not contain JSON"
                    return json.JSONDecoder().raw_decode(text[min(starts):])[0]

                registries = load_json(sys.argv[1])
                describe = load_json(sys.argv[2])

                # `az acr list -g <rg>` shape:
                #   [ { "name": "registryabc123", "loginServer": "registryabc123.azurecr.io",
                #       "provisioningState": "Succeeded", ... } ]
                # Only the referenced registry may exist; a second entry means the unreferenced
                # registry was provisioned too.
                assert len(registries) == 1, f"expected exactly one registry, got {[r['name'] for r in registries]}"
                acr = registries[0]
                assert acr["provisioningState"] == "Succeeded", acr
                assert acr["name"].startswith("registry"), acr
                login_server = acr["loginServer"]

                # `aspire describe <name> --format json` shape:
                #   { "resources": [ { "name": "consumer", "environment": { "KEY": "value", ... } } ] }
                resources = [r for r in describe["resources"] if r.get("displayName", r["name"]) == "consumer"]
                assert len(resources) == 1, f"expected one consumer resource, got {describe}"
                env = resources[0]["environment"]

                expected = {
                    "ConnectionStrings__registry": login_server,
                    "REGISTRY_HOST": login_server,
                    "REGISTRY_URI": f"https://{login_server}",
                }
                for key, value in expected.items():
                    assert env.get(key) == value, f"{key} was {env.get(key)!r}, expected {value!r}"

                Path(sys.argv[3]).write_text(acr["id"], encoding="utf-8")
                print(f"registry {login_server} provisioned and injected into consumer")
                """);

            File.WriteAllText(Path.Combine(workspace.WorkspaceRoot.FullName, "validate-acrpull.py"), """
                import json
                import sys
                from pathlib import Path

                deployment = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
                assignments = json.loads(Path(sys.argv[2]).read_text(encoding="utf-8"))

                properties = deployment["properties"]
                assert properties["provisioningState"] == "Succeeded", properties["provisioningState"]
                principal_id = properties["parameters"]["principalId"]["value"]

                # `az role assignment list --role AcrPull` shape:
                #   [ { "principalId": "<object id>", "roleDefinitionName": "AcrPull", ... } ]
                principals = [a["principalId"] for a in assignments]
                assert principal_id in principals, f"AcrPull not granted to {principal_id}; found {principals}"
                print(f"AcrPull granted to {principal_id}")
                """);

            output.WriteLine("Step 6: Setting Azure run-mode context...");
            // When Azure:ResourceGroup is supplied explicitly, run mode treats it as an existing
            // group unless Azure:AllowResourceGroupCreation is enabled. This test owns a unique
            // group name, so allow provisioning to create it instead of waiting on a non-existent group.
            // Pin the credential source to AzureCli so the principal that receives AcrPull is the same
            // one `az account show` reports when the role assignment is verified below.
            // Azure resource provisioning happens during AppHost startup, so the CLI startup timeout must allow
            // for the same duration as the command timeout below.
            var contextCommand = $"unset ASPIRE_PLAYGROUND && export AZURE__SUBSCRIPTIONID={subscriptionId} && export AZURE__LOCATION=westus3 && export AZURE__RESOURCEGROUP={resourceGroupName} && export AZURE__ALLOWRESOURCEGROUPCREATION=true && export AZURE__CREDENTIALSOURCE=AzureCli && export ASPIRE_CLI_START_TIMEOUT=1200";
            if (!string.IsNullOrEmpty(tenantId))
            {
                contextCommand += $" && export AZURE__TENANTID={tenantId}";
            }
            await auto.RunCommandAsync(contextCommand, counter);

            output.WriteLine("Step 7: Starting AppHost with live Azure provisioning...");
            // Set before starting, not after: `aspire start` detaches the AppHost before it finishes
            // waiting for startup, so a failure here can still leave a live AppHost provisioning into
            // the resource group that `finally` is about to delete. StopAppHostAsync swallows and logs
            // its own failures, so claiming a session that was never created is harmless.
            appHostStarted = true;
            await auto.RunCommandAsync("aspire start --non-interactive --format Json", counter, TimeSpan.FromMinutes(20));

            output.WriteLine("Step 8: Waiting for the registry and its role assignments to be running...");
            // `aspire start` returns once the AppHost is detached; run-mode Azure provisioning continues
            // inside it, so wait on resource state rather than on the start command.
            await auto.RunCommandAsync("aspire wait registry --status up --timeout 1500 --non-interactive", counter, TimeSpan.FromMinutes(26));
            await auto.RunCommandAsync("aspire wait registry-roles --status up --timeout 1500 --non-interactive", counter, TimeSpan.FromMinutes(26));
            await auto.RunCommandAsync("aspire wait consumer --status up --timeout 300 --non-interactive", counter, TimeSpan.FromMinutes(6));

            output.WriteLine("Step 9: Verifying the registry in Azure and the consumer's environment...");
            // Local Azure CLI users can have a different default subscription than the one configured for
            // the AppHost, so scope verification commands to the provisioning subscription explicitly.
            await auto.RunCommandAsync($"az acr list --subscription {subscriptionId} --resource-group {resourceGroupName} -o json > acr-list.json", counter, TimeSpan.FromMinutes(2));
            await auto.RunCommandAsync("aspire describe consumer --format json > consumer.json", counter, TimeSpan.FromMinutes(2));
            await auto.RunCommandAsync("python3 validate-registry.py acr-list.json consumer.json registry-id.txt", counter, TimeSpan.FromSeconds(30));

            output.WriteLine("Step 10: Verifying AcrPull was granted to the AppHost's principal...");
            // In run mode BicepProvisioner names the ARM deployment after the resource, so the role
            // deployment is literally "registry-roles". Its principalId parameter is the object ID of the
            // ambient credential, which avoids a Microsoft Graph lookup that a CI service principal may
            // not be permitted to make.
            await auto.RunCommandAsync($"az deployment group show --subscription {subscriptionId} --resource-group {resourceGroupName} --name registry-roles -o json > roles-deployment.json", counter, TimeSpan.FromMinutes(2));
            await auto.RunCommandAsync($"az role assignment list --subscription {subscriptionId} --scope \"$(cat registry-id.txt)\" --role AcrPull -o json > acrpull.json", counter, TimeSpan.FromMinutes(2));
            await auto.RunCommandAsync("python3 validate-acrpull.py roles-deployment.json acrpull.json", counter, TimeSpan.FromSeconds(30));

            var duration = DateTime.UtcNow - startTime;
            output.WriteLine($"Run-mode container registry test completed in {duration}");

            DeploymentReporter.ReportDeploymentSuccess(
                nameof(ReferencedContainerRegistryIsProvisionedInRunMode),
                resourceGroupName,
                new Dictionary<string, string>(),
                duration);
        }
        catch (Exception ex)
        {
            output.WriteLine($"Test failed: {ex.Message}");

            DeploymentReporter.ReportDeploymentFailure(
                nameof(ReferencedContainerRegistryIsProvisionedInRunMode),
                resourceGroupName,
                ex.Message);

            throw;
        }
        finally
        {
            if (appHostStarted)
            {
                output.WriteLine("Stopping AppHost...");
                await DeploymentE2ETestHelpers.StopAppHostAsync(workspace.WorkspaceRoot.FullName, output.WriteLine);
            }

            try
            {
                await auto.TypeAsync("exit");
                await auto.EnterAsync();
                await pendingRun;
            }
            catch (Exception ex)
            {
                output.WriteLine($"Failed to exit terminal cleanly: {ex.Message}");
            }

            output.WriteLine($"Cleaning up resource group: {resourceGroupName}");
            await CleanupResourceGroupAsync(resourceGroupName, subscriptionId);
        }
    }

    private async Task CleanupResourceGroupAsync(string resourceGroupName, string subscriptionId)
    {
        try
        {
            using var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "az",
                    // The AppHost provisions into AZURE__SUBSCRIPTIONID, which can differ from the
                    // local Azure CLI default. Scope cleanup explicitly so failed local runs do not
                    // leave billable resources in the configured test subscription.
                    Arguments = $"group delete --subscription {subscriptionId} --name {resourceGroupName} --yes --no-wait",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                }
            };

            process.Start();
            await process.WaitForExitAsync();

            if (process.ExitCode == 0)
            {
                output.WriteLine($"Resource group deletion initiated: {resourceGroupName}");
            }
            else
            {
                var error = await process.StandardError.ReadToEndAsync();
                output.WriteLine($"Resource group deletion may have failed (exit code {process.ExitCode}): {error}");
            }
        }
        catch (Exception ex)
        {
            output.WriteLine($"Failed to cleanup resource group: {ex.Message}");
        }
    }
}
