// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable OPENAI001 // Conversations and response items are evaluation-only in the OpenAI SDK.

using System.ClientModel;
using System.Net.Http.Headers;
using System.Text.Json;
using Aspire.Deployment.EndToEnd.Tests.Helpers;
using Azure.AI.Projects;
using Azure.Core;
using Hex1b.Automation;
using OpenAI.Responses;
using Xunit;

namespace Aspire.Deployment.EndToEnd.Tests;

/// <summary>
/// Deploys a Foundry project whose capability host keeps agent data in the app's own Cosmos DB, Storage and Search resources.
/// </summary>
public sealed class FoundryCapabilityHostDeploymentTests(ITestOutputHelper output)
{
    private const string CosmosDBOperatorRoleId = "230815da-be43-4aae-9cb4-875f7bd000aa";
    private const string CosmosDBDataContributorRoleId = "00000000-0000-0000-0000-000000000002";

    [Fact]
    public async Task DeployCapabilityHostWithCosmosDBThreadStorage()
    {
        var subscriptionId = DotnetProjectDeploymentHelpers.GetSubscriptionId();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMinutes(60));
        using var workspace = TemporaryWorkspace.Create(output);
        var resourceGroupName = DeploymentE2ETestHelpers.GenerateResourceGroupName("foundry-caphost");
        var startTime = DateTime.UtcNow;
        const string projectName = "FoundryCapabilityHost";

        try
        {
            using var terminal = DeploymentE2ETestHelpers.CreateTestTerminal();
            var pendingRun = terminal.RunAsync(cts.Token);
            var counter = new SequenceCounter();
            var auto = new Hex1bTerminalAutomator(terminal, defaultTimeout: TimeSpan.FromSeconds(500));
            await auto.PrepareEnvironmentAsync(workspace, counter);
            await auto.InstallCurrentBuildAspireBundleAsync(counter, output);
            await auto.AspireNewAsync(projectName, counter, template: AspireTemplate.EmptyAppHost);
            await auto.RunCommandAsync($"cd {projectName}", counter);
            await DotnetProjectDeploymentHelpers.AddPackageAsync(auto, counter, "Aspire.Hosting.Foundry");

            var appHostFile = Path.Combine(workspace.WorkspaceRoot.FullName, projectName, "apphost.cs");
            var directives = string.Join(Environment.NewLine,
                File.ReadLines(appHostFile).Where(line => line.StartsWith("#:", StringComparison.Ordinal)));
            // No model is deployed: storing a conversation doesn't need one, and leaving it out avoids TPM quota.
            File.WriteAllText(appHostFile, $$"""
                {{directives}}
                using Aspire.Hosting.Foundry;

                var builder = DistributedApplication.CreateBuilder(args);
                var project = builder.AddFoundry("foundry").AddProject("project");
                project.AddCapabilityHost("capability-host")
                    .WithCosmosDB(builder.AddAzureCosmosDB("cosmos"))
                    .WithStorage(builder.AddAzureStorage("storage"))
                    .WithSearch(builder.AddAzureSearch("search"));
                builder.Build().Run();
                """);

            await auto.RunCommandAsync(
                $"unset ASPIRE_PLAYGROUND && export AZURE__LOCATION=swedencentral AZURE__RESOURCEGROUP={resourceGroupName} AZURE__SUBSCRIPTIONID={subscriptionId}" +
                " && export AZURE__TENANTID=$(az account show --query tenantId -o tsv)", counter);
            await auto.TypeAsync("aspire deploy --clear-cache");
            await auto.EnterAsync();
            await auto.WaitForPipelineSuccessAsync(TimeSpan.FromMinutes(40), counter: counter);
            await auto.WaitForSuccessPromptAsync(counter, TimeSpan.FromMinutes(2));

            using var arm = await CreateArmClientAsync(cts.Token);
            var resources = await GetArmListAsync(arm,
                $"/subscriptions/{subscriptionId}/resourceGroups/{resourceGroupName}/resources?api-version=2021-04-01", cts.Token);
            var projectId = GetSingleResourceId(resources, "Microsoft.CognitiveServices/accounts/projects");
            var cosmosId = GetSingleResourceId(resources, "Microsoft.DocumentDB/databaseAccounts");

            var project = await GetArmAsync(arm, $"{projectId}?api-version=2025-06-01", cts.Token);
            var projectPrincipalId = project.GetProperty("identity").GetProperty("principalId").GetString();
            Assert.NotNull(projectPrincipalId);
            var projectEndpoint = project.GetProperty("properties").GetProperty("endpoints").GetProperty("AI Foundry API").GetString();
            Assert.NotNull(projectEndpoint);

            // Control plane: lets the Agent Service create its database while the capability host is provisioned.
            var rbacAssignments = await GetArmListAsync(arm,
                $"{cosmosId}/providers/Microsoft.Authorization/roleAssignments?api-version=2022-04-01&$filter=atScope()", cts.Token);
            Assert.Single(rbacAssignments, assignment =>
                HasPrincipalAndRole(assignment, projectPrincipalId, CosmosDBOperatorRoleId) &&
                HasScope(assignment, cosmosId));

            // Data plane: lets the project read and write conversations, only in the Agent Service's database.
            var dataAssignments = await GetArmListAsync(arm,
                $"{cosmosId}/sqlRoleAssignments?api-version=2024-08-15", cts.Token);
            Assert.Single(dataAssignments, assignment =>
                HasPrincipalAndRole(assignment, projectPrincipalId, CosmosDBDataContributorRoleId) &&
                HasScope(assignment, $"{cosmosId}/dbs/enterprise_memory"));

            await VerifyConversationRoundTripAsync(new Uri(projectEndpoint), cts.Token);

            // The round trip alone would also pass if Foundry fell back to its own managed storage. Containers in the
            // app's Cosmos DB account show that the capability host is really using it.
            var containers = await GetArmListAsync(arm,
                $"{cosmosId}/sqlDatabases/enterprise_memory/containers?api-version=2024-08-15", cts.Token);
            Assert.NotEmpty(containers);

            await auto.TypeAsync("exit");
            await auto.EnterAsync();
            await pendingRun;
            DeploymentReporter.ReportDeploymentSuccess(nameof(DeployCapabilityHostWithCosmosDBThreadStorage),
                resourceGroupName, new Dictionary<string, string> { ["project"] = projectEndpoint }, DateTime.UtcNow - startTime);
        }
        catch (Exception ex)
        {
            DeploymentReporter.ReportDeploymentFailure(nameof(DeployCapabilityHostWithCosmosDBThreadStorage),
                resourceGroupName, ex.Message, ex.StackTrace);
            throw;
        }
        finally
        {
            await DotnetProjectDeploymentHelpers.CleanupAsync(resourceGroupName, subscriptionId, output);
        }
    }

    private static async Task VerifyConversationRoundTripAsync(Uri projectEndpoint, CancellationToken cancellationToken)
    {
        var client = new AIProjectClient(projectEndpoint, AzureAuthenticationHelpers.GetAzureCredential());
        var conversations = client.ProjectOpenAIClient.GetProjectConversationsClient();
        var marker = Guid.NewGuid().ToString("N");
        string? lastFailure = null;

        // New role assignments can take several minutes to reach Cosmos DB and Foundry, so retry service errors.
        for (var attempt = 0; attempt < 30; attempt++)
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                var conversation = await conversations.CreateProjectConversationAsync(cancellationToken: requestCts.Token);
                await conversations.CreateProjectConversationItemsAsync(
                    conversation.Value.Id,
                    [ResponseItem.CreateUserMessageItem(marker)],
                    cancellationToken: requestCts.Token);

                var texts = new List<string>();
                await foreach (var item in conversations.GetProjectConversationItemsAsync(conversation.Value.Id, cancellationToken: requestCts.Token))
                {
                    if (item is MessageResponseItem message)
                    {
                        texts.AddRange(message.Content.Select(part => part.Text));
                    }
                }

                Assert.Equal([marker], texts);
                return;
            }
            catch (Exception ex) when (ex is ClientResultException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                lastFailure = ex.Message;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        }

        Assert.Fail($"The project could not store and read back a conversation: {lastFailure}");
    }

    private static async Task<HttpClient> CreateArmClientAsync(CancellationToken cancellationToken)
    {
        var token = await AzureAuthenticationHelpers.GetAzureCredential().GetTokenAsync(
            new TokenRequestContext(["https://management.azure.com/.default"]), cancellationToken);
        var client = new HttpClient { BaseAddress = new Uri("https://management.azure.com") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return client;
    }

    private static async Task<JsonElement> GetArmAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement[]> GetArmListAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        var result = await GetArmAsync(client, path, cancellationToken);
        return [.. result.GetProperty("value").EnumerateArray()];
    }

    private static string GetSingleResourceId(JsonElement[] resources, string type)
    {
        var resource = Assert.Single(resources, resource =>
            string.Equals(resource.GetProperty("type").GetString(), type, StringComparison.OrdinalIgnoreCase));
        return resource.GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"The deployed {type} resource has no ID.");
    }

    // Azure RBAC and Cosmos DB role assignments share this shape, but ARM doesn't preserve the casing of IDs:
    //   { "properties": { "principalId": "<guid>", "roleDefinitionId": "/subscriptions/.../<role guid>", "scope": "/subscriptions/..." } }
    private static bool HasPrincipalAndRole(JsonElement assignment, string principalId, string roleId)
    {
        var properties = assignment.GetProperty("properties");
        return string.Equals(properties.GetProperty("principalId").GetString(), principalId, StringComparison.OrdinalIgnoreCase)
            && properties.GetProperty("roleDefinitionId").GetString()?.EndsWith($"/{roleId}", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool HasScope(JsonElement assignment, string scope)
    {
        return string.Equals(assignment.GetProperty("properties").GetProperty("scope").GetString(), scope, StringComparison.OrdinalIgnoreCase);
    }
}
