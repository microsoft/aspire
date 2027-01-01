var builder = DistributedApplication.CreateBuilder(args);

var computeParam = builder.AddParameter("computeParam");
var secretParam = builder.AddParameter("secretParam", secret: true);
var parameterWithDefault = builder.AddParameter("parameterWithDefault", "default");

// Parameters for build args and secrets testing
var buildVersionParam = builder.AddParameter("buildVersion", "1.0.0");
var buildSecretParam = builder.AddParameter("buildSecret", secret: true);

var aca = builder.AddAzureContainerAppEnvironment("aca-env");
var aas = builder.AddAzureAppServiceEnvironment("aas-env");

var storage = builder.AddAzureStorage("storage");

var queue = storage.AddQueues("queue");
var blob = storage.AddBlobs("foobarbaz");
var myBlobContainer = storage.AddBlobContainer("myblobcontainer");

var ehName = builder.AddParameter("existingEventHubName");
var ehRg = builder.AddParameter("existingEventHubResourceGroup");
var eventHub = builder.AddAzureEventHubs("eventhubs")
    .PublishAsExisting(ehName, ehRg)
    .RunAsEmulator()
    .AddHub("myhub");
var serviceBus = builder.AddAzureServiceBus("messaging")
    .RunAsEmulator();
serviceBus.AddServiceBusQueue("myqueue");
var cosmosDb = builder.AddAzureCosmosDB("cosmosdb")
    .RunAsEmulator();
var database = cosmosDb.AddCosmosDatabase("mydatabase");
database.AddContainer("mycontainer", "/id");

builder.AddRedis("cache")
    .WithComputeEnvironment(aca);

builder.AddDotnetProject("functions-api-service", "../../AzureFunctionsEndToEnd/AzureFunctionsEndToEnd.ApiService/AzureFunctionsEndToEnd.ApiService.csproj")
    .WithExternalHttpEndpoints()
    .WithComputeEnvironment(aas)
    .WithReference(eventHub).WaitFor(eventHub)
    .WithReference(serviceBus).WaitFor(serviceBus)
    .WithReference(cosmosDb).WaitFor(cosmosDb)
    .WithReference(queue)
    .WithReference(blob);

builder.AddDotnetProject("api-service", "../Deployers.ApiService/Deployers.ApiService.csproj")
    .WithExternalHttpEndpoints()
    .WithComputeEnvironment(aas);

builder.AddDockerfile("python-app", "../Deployers.Dockerfile")
    .WithHttpEndpoint(targetPort: 80)
    .WithExternalHttpEndpoints()
    .WithEnvironment("P0", computeParam)
    .WithEnvironment("P1", secretParam)
    .WithEnvironment("P3", parameterWithDefault)
    .WithBuildArg("BUILD_VERSION", buildVersionParam)
    .WithBuildArg("CUSTOM_MESSAGE", "Built with Aspire WithBuildArgs!")
    .WithBuildSecret("BUILD_SECRET", buildSecretParam)
    .WithEnvironment("TEST_SCENARIO", "build-args-and-secrets")
    .WithComputeEnvironment(aca);

builder.AddDotnetAzureFunction("func-app", "../../AzureFunctionsEndToEnd/AzureFunctionsEndToEnd.Functions/AzureFunctionsEndToEnd.Functions.csproj")
    .WithExternalHttpEndpoints()
    .WithComputeEnvironment(aca)
    .WithReference(eventHub).WaitFor(eventHub)
    .WithReference(serviceBus).WaitFor(serviceBus)
    .WithReference(cosmosDb).WaitFor(cosmosDb)
    .WithReference(myBlobContainer).WaitFor(myBlobContainer)
    .WithReference(blob)
    .WithReference(queue);

#if !SKIP_DASHBOARD_REFERENCE
// This project is only added in playground projects to support development/debugging
// of the dashboard. It is not required in end developer code. Comment out this code
// or build with `/p:SkipDashboardReference=true`, to test end developer
// dashboard launch experience, Refer to Directory.Build.props for the path to
// the dashboard binary (defaults to the Aspire.Dashboard bin output in the
// artifacts dir).
// Only add it in run mode: this AppHost has multiple compute environments, so a publish
// would otherwise fail validation because the dashboard is not bound to any of them.
if (builder.ExecutionContext.IsRunMode)
{
    builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
}
#endif

builder.Build().Run();
