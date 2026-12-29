// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Aspire.Deployment.EndToEnd.Tests.Helpers;
using Hex1b.Automation;
using Xunit;

namespace Aspire.Deployment.EndToEnd.Tests;

public sealed class AzureWebPubSubDeploymentTests(ITestOutputHelper output)
{
    [Fact]
    public Task DeployWebPubSubCallbackToContainerApps() =>
        DeployAsync(DeploymentTarget.ContainerApps, nameof(DeployWebPubSubCallbackToContainerApps));

    [Fact]
    public Task DeployWebPubSubCallbackToAppService() =>
        DeployAsync(DeploymentTarget.AppService, nameof(DeployWebPubSubCallbackToAppService));

    [Fact]
    public Task DeployWebPubSubCallbackWithExplicitFrontDoorOrigin() =>
        DeployAsync(DeploymentTarget.FrontDoor, nameof(DeployWebPubSubCallbackWithExplicitFrontDoorOrigin));

    private async Task DeployAsync(DeploymentTarget target, string testName)
    {
        var useAppService = target == DeploymentTarget.AppService;
        var useFrontDoor = target == DeploymentTarget.FrontDoor;
        var subscriptionId = DotnetProjectDeploymentHelpers.GetSubscriptionId();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(45));
        using var workspace = TemporaryWorkspace.Create(output);
        var resourceGroupName = DeploymentE2ETestHelpers.GenerateResourceGroupName(target switch
        {
            DeploymentTarget.AppService => "wps-appservice",
            DeploymentTarget.FrontDoor => "wps-frontdoor",
            _ => "wps-aca"
        });
        var startTime = DateTime.UtcNow;
        const string projectName = "WebPubSubCallback";
        var marker = $"webpubsub-{Guid.NewGuid():N}";
        var probeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        // Azure deployment state retains resolved parameters. Deploy only a verifier, never the bearer.
        var probeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"Bearer {probeToken}")));

        try
        {
            using var terminal = DeploymentE2ETestHelpers.CreateTestTerminal(testName: testName);
            var pendingRun = terminal.RunAsync(cts.Token);
            var counter = new SequenceCounter();
            var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));

            await auto.PrepareEnvironmentAsync(workspace, counter);
            await auto.InstallCurrentBuildAspireCliAsync(counter, output);
            await auto.AspireNewAsync(projectName, counter, template: AspireTemplate.EmptyAppHost);
            await auto.RunCommandAsync($"cd {projectName}", counter);
            await DotnetProjectDeploymentHelpers.AddPackageAsync(auto, counter,
                useAppService ? "Aspire.Hosting.Azure.AppService" : "Aspire.Hosting.Azure.AppContainers");
            await DotnetProjectDeploymentHelpers.AddPackageAsync(auto, counter, "Aspire.Hosting.Azure.WebPubSub");
            await DotnetProjectDeploymentHelpers.AddPackageAsync(auto, counter, "Aspire.Hosting.Dotnet");
            await auto.RunCommandAsync("dotnet new web -n Callback --no-restore", counter, TimeSpan.FromMinutes(2));
            await auto.RunCommandAsync(
                "dotnet add Callback/Callback.csproj package Azure.Identity --version 1.21.0 && dotnet add Callback/Callback.csproj package Azure.Messaging.WebPubSub --version 1.7.0",
                counter, TimeSpan.FromMinutes(3));

            var projectDir = Path.Combine(workspace.WorkspaceRoot.FullName, projectName);
            var appHostFile = Path.Combine(projectDir, "apphost.cs");
            var handlerConfiguration = """var handler = callback.GetEndpoint("http");""";
            if (useFrontDoor)
            {
                await DotnetProjectDeploymentHelpers.AddPackageAsync(auto, counter, "Aspire.Hosting.Azure.FrontDoor");
                await auto.RunCommandAsync("dotnet new web -n Original --no-restore", counter, TimeSpan.FromMinutes(2));
                File.Delete(Path.Combine(projectDir, "Original", "Properties", "launchSettings.json"));

                // Both apps are origins. Only the second implements the webhook, so inferring the
                // first app's URL instead of preserving the override cannot pass the delivery probe.
                handlerConfiguration = """
                    var original = builder.AddDotnetProject("original", "Original/Original.csproj")
                        .WithHttpEndpoint(targetPort: 8080)
                        .WithExternalHttpEndpoints();
                    var frontDoor = builder.AddAzureFrontDoor("frontdoor").WithOrigin(original).WithOrigin(callback);
                    var handler = original.GetEndpoint("http");
                    #pragma warning disable ASPIREAZURE003
                    original.WithAnnotation(new Aspire.Hosting.Azure.AzureDeployedEndpointUrlAnnotation("http")
                    {
                        Url = frontDoor.Resource.GetEndpointUrl(callback.Resource.Name)
                    });
                    #pragma warning restore ASPIREAZURE003
                    """;
            }
            var environment = useAppService
                ? "builder.AddAzureAppServiceEnvironment(\"infra\");"
                : "builder.AddAzureContainerAppEnvironment(\"infra\");";
            // The connection and its webhook receipt share in-memory state in the callback app.
            var callbackConfiguration = useAppService
                ? ""
                : "callback.PublishAsAzureContainerApp((_, app) => app.Template.Scale.MaxReplicas = 1);";
            DotnetProjectDeploymentHelpers.ReplaceInFile(appHostFile, "builder.Build().Run();", $$$"""
                {{{environment}}}
                var probeHash = builder.AddParameter("probehash", secret: true);
                var pubsub = builder.AddAzureWebPubSub("pubsub").WithParameter("sku", "Standard_S1");
                var hub = pubsub.AddHub("chat");
                var callback = builder.AddDotnetProject("callback", "Callback/Callback.csproj")
                    .WithHttpEndpoint(targetPort: 8080)
                    .WithExternalHttpEndpoints()
                    .WithReference(hub)
                    .WithEnvironment("PUBSUB_ENDPOINT", pubsub.Resource.ConnectionStringExpression)
                    .WithEnvironment("CALLBACK_PROBE_HASH", probeHash);
                {{{callbackConfiguration}}}
                {{{handlerConfiguration}}}
                hub.AddEventHandler($"{handler}/callbacks/{{hub}}/{{event}}?source=deployment",
                    systemEvents: ["connected"]);
                builder.Build().Run();
                """);
            File.Delete(Path.Combine(projectDir, "Callback", "Properties", "launchSettings.json"));
            var callbackProgramFile = Path.Combine(projectDir, "Callback", "Program.cs");
            File.WriteAllText(callbackProgramFile, $$"""
                using System.Buffers;
                using System.Net.WebSockets;
                using System.Security.Cryptography;
                using System.Text;
                using Azure;
                using Azure.Identity;
                using Azure.Messaging.WebPubSub;

                var builder = WebApplication.CreateBuilder(args);
                var endpoint = builder.Configuration["PUBSUB_ENDPOINT"]
                    ?? throw new InvalidOperationException("The Web PubSub endpoint is missing.");
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                {
                    throw new InvalidOperationException("The Web PubSub endpoint is invalid.");
                }

                var expectedProbeHash = new byte[SHA256.HashSizeInBytes];
                if (builder.Configuration["CALLBACK_PROBE_HASH"] is not { } probeHash ||
                    Convert.FromHexString(probeHash, expectedProbeHash, out _, out var bytesWritten) != OperationStatus.Done ||
                    bytesWritten != expectedProbeHash.Length)
                {
                    throw new InvalidOperationException("The callback probe verifier is missing or invalid.");
                }

                var identityClientId = builder.Configuration["AZURE_CLIENT_ID"]
                    ?? throw new InvalidOperationException("The callback app's managed identity is missing.");
                var credential = new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(identityClientId));
                var pubSub = new WebPubSubServiceClient(uri, "chat", credential);
                var userId = $"callback-{Guid.NewGuid():N}";
                var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                var app = builder.Build();
                // Front Door probes the origin root before forwarding webhook requests.
                app.MapMethods("/", ["GET", "HEAD"], () => Results.Ok());
                // Web PubSub substitutes "validate" for {event} in the CloudEvents OPTIONS request.
                // https://learn.microsoft.com/azure/azure-web-pubsub/howto-develop-eventhandler#upstream-and-validation
                app.MapMethods("/callbacks/chat/{event}", ["OPTIONS"], (HttpContext context) =>
                {
                    var origin = context.Request.Headers["WebHook-Request-Origin"].ToString();
                    if (!string.Equals(origin, uri.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        return Results.BadRequest();
                    }

                    context.Response.Headers["WebHook-Allowed-Origin"] = origin;
                    return Results.Ok();
                });
                app.MapPost("/callbacks/chat/connected", (HttpContext context) =>
                {
                    if (context.Request.Headers["ce-type"] != "azure.webpubsub.sys.connected" ||
                        context.Request.Headers["ce-userId"] != userId ||
                        context.Request.Query["source"] != "deployment")
                    {
                        return Results.BadRequest();
                    }

                    connected.TrySetResult();
                    return Results.Ok();
                });
                app.MapPost("/verify-callback", async (HttpContext context) =>
                {
                    // Keep the client access URI inside the test app and restrict who can start a connection.
                    var authorizationHash = SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Headers.Authorization.ToString()));
                    if (!CryptographicOperations.FixedTimeEquals(authorizationHash, expectedProbeHash))
                    {
                        return Results.Unauthorized();
                    }

                    var cancellationToken = context.RequestAborted;
                    Uri clientUri;
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            clientUri = await pubSub.GetClientAccessUriAsync(
                                expiresAfter: TimeSpan.FromMinutes(2), userId: userId, cancellationToken: cancellationToken);
                            break;
                        }
                        catch (RequestFailedException ex) when (ex.Status == 403 && attempt < 12)
                        {
                            // The role assignment on the newly deployed service can take time to propagate.
                            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                        }
                    }

                    using var socket = new ClientWebSocket();
                    await socket.ConnectAsync(clientUri, cancellationToken);
                    await connected.Task.WaitAsync(cancellationToken);
                    return Results.Text("{{marker}}");
                });
                app.MapGet("/deployment-marker", () => "{{marker}}");
                app.Run();
                """);

            Assert.False(File.ReadAllText(callbackProgramFile).Contains(probeToken, StringComparison.Ordinal),
                "The generated callback source must not contain the probe bearer.");

            // Keep the handoff outside the project and scope the verifier to the deploy command without recording it.
            var probeHashFile = Path.Combine(workspace.WorkspaceRoot.FullName, "callback-probe-hash");
            var probeHashFileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                probeHashFileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (var writer = new StreamWriter(probeHashFile, probeHashFileOptions))
            {
                writer.WriteLine(probeHash);
            }

            await auto.RunCommandAsync(
                $"unset ASPIRE_PLAYGROUND && export AZURE__LOCATION=westus3 AZURE__RESOURCEGROUP={resourceGroupName} AZURE__SUBSCRIPTIONID={subscriptionId}", counter);
            await auto.TypeAsync(
                $"(set +x && IFS= read -r probe_hash < {AspireCliShellCommandHelpers.QuoteBashArg(probeHashFile)} && " +
                "Parameters__probehash=\"$probe_hash\" aspire deploy --clear-cache)");
            await auto.EnterAsync();
            await auto.WaitForPipelineSuccessAsync(TimeSpan.FromMinutes(30), counter: counter);
            await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(2));

            var urlFile = Path.Combine(projectDir, "callback-url.txt");
            var hostCommand = useAppService
                ? $"az webapp list -g {resourceGroupName} --query \"[?starts_with(name, 'callback')].defaultHostName | [0]\" -o tsv"
                : $"az containerapp list -g {resourceGroupName} --query \"[?starts_with(name, 'callback')].properties.configuration.ingress.fqdn | [0]\" -o tsv";
            // Read the expected URL independently of the hub. Publish appends a timestamp to
            // the deployment name (e.g. frontdoor-1798500000). Keep the bearer probe on the app itself.
            var expectedOrigin = useFrontDoor
                ? $$"""
                    deployment=$(az deployment group list -g {{resourceGroupName}} --query "[?starts_with(name, 'frontdoor-')].name | [0]" -o tsv)
                    [ -n "$deployment" ]
                    origin=$(az deployment group show -g {{resourceGroupName}} -n "$deployment" --query properties.outputs.callback_endpointUrl.value -o tsv)
                    [ -n "$origin" ]
                    """
                : "origin=\"https://$host\"";
            await DotnetProjectDeploymentHelpers.RunScriptAsync(auto, counter, $$"""
                set -euo pipefail
                az() { command az "$@" --subscription {{subscriptionId}}; }
                host=$({{hostCommand}})
                [ -n "$host" ]
                pubsub_id=$(az resource list -g {{resourceGroupName}} --resource-type Microsoft.SignalRService/WebPubSub --query '[0].id' -o tsv)
                [ -n "$pubsub_id" ]
                actual=$(az rest --method get --url "https://management.azure.com$pubsub_id/hubs/chat?api-version=2024-03-01" --query 'properties.eventHandlers[0].urlTemplate' -o tsv)
                {{expectedOrigin}}
                expected="$origin/callbacks/{hub}/{event}?source=deployment"
                if [ "$actual" != "$expected" ]; then
                    printf 'Expected callback: %s\nActual callback: %s\n' "$expected" "$actual"
                    exit 1
                fi
                printf 'https://%s\n%s\n' "$host" "$origin" > {{AspireCliShellCommandHelpers.QuoteBashArg(urlFile)}}
                """, TimeSpan.FromMinutes(3));
            var urls = File.ReadAllLines(urlFile);
            var url = urls[0];
            // Front Door routes can take time to propagate after ARM reports success.
            await DotnetProjectDeploymentHelpers.VerifyResponseAsync($"{urls[1]}/deployment-marker", marker, cts.Token);
            using var httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(3) };
            // The deployed verifier is not itself a valid bearer.
            using var rejectedRequest = new HttpRequestMessage(HttpMethod.Post, $"{url}/verify-callback");
            rejectedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", probeHash);
            using var rejectedResponse = await httpClient.SendAsync(rejectedRequest, cts.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, rejectedResponse.StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/verify-callback");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", probeToken);
            using var response = await httpClient.SendAsync(request, cts.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(marker, await response.Content.ReadAsStringAsync(cts.Token));

            await auto.TypeAsync("exit");
            await auto.EnterAsync();
            await pendingRun;

            DeploymentReporter.ReportDeploymentSuccess(testName, resourceGroupName,
                new Dictionary<string, string> { ["callback"] = url }, DateTime.UtcNow - startTime);
        }
        catch (Exception ex)
        {
            DeploymentReporter.ReportDeploymentFailure(testName, resourceGroupName, ex.Message, ex.StackTrace);
            throw;
        }
        finally
        {
            await DotnetProjectDeploymentHelpers.CleanupAsync(resourceGroupName, subscriptionId, output);
        }
    }

    private enum DeploymentTarget
    {
        ContainerApps,
        AppService,
        FrontDoor
    }
}
