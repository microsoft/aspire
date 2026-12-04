#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=OrleansClient
#:property RootNamespace=OrleansClient
#:property AspirePlaygroundReferences=Aspire.Azure.Data.Tables
#:package Microsoft.Extensions.Hosting
#:package Microsoft.Orleans.Client
#:package Microsoft.Orleans.Clustering.AzureStorage
#:project ../OrleansContracts/OrleansContracts.csproj
#:project ../OrleansServiceDefaults/OrleansServiceDefaults.csproj

using OrleansContracts;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddKeyedAzureTableServiceClient("clustering");
builder.UseOrleansClient();

var app = builder.Build();

app.MapGet("/counter/{grainId}", async (IClusterClient client, string grainId) =>
{
    var grain = client.GetGrain<ICounterGrain>(grainId);
    return await grain.Get();
});

app.MapPost("/counter/{grainId}", async (IClusterClient client, string grainId) =>
{
    var grain = client.GetGrain<ICounterGrain>(grainId);
    return await grain.Increment();
});

app.UseFileServer();

await app.RunAsync();
