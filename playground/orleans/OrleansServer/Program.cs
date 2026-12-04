#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=OrleansServer
#:property RootNamespace=OrleansServer
#:property AspirePlaygroundReferences=Aspire.Azure.Data.Tables;Aspire.Azure.Storage.Blobs
#:package Microsoft.Extensions.Hosting
#:package Microsoft.Orleans.Server
#:package Microsoft.Orleans.Persistence.AzureStorage
#:package Microsoft.Orleans.Clustering.AzureStorage
#:project ../OrleansContracts/OrleansContracts.csproj
#:project ../OrleansServiceDefaults/OrleansServiceDefaults.csproj

using OrleansContracts;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddKeyedAzureTableServiceClient("clustering");
builder.AddKeyedAzureBlobServiceClient("grainstate");
builder.UseOrleans();

var app = builder.Build();

app.MapGet("/", () => "OK");

await app.RunAsync();

public sealed class CounterGrain(
    [PersistentState("count")] IPersistentState<int> count) : ICounterGrain
{
    public ValueTask<int> Get()
    {
        return ValueTask.FromResult(count.State);
    }

    public async ValueTask<int> Increment()
    {
        var result = ++count.State;
        await count.WriteStateAsync();
        return result;
    }
}

