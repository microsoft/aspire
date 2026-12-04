#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=ApiGateway
#:property RootNamespace=ApiGateway
#:property ContainerRegistry=localhost:5001
#:property ContainerRepository=api-gateway
#:property ContainerBaseImage=mcr.microsoft.com/dotnet/aspnet:10.0
#:package Microsoft.Extensions.ServiceDiscovery.Yarp
#:project ../TestShop.ServiceDefaults/TestShop.ServiceDefaults.csproj

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddReverseProxy()
                .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"))
                .AddServiceDiscoveryDestinationResolver();

var app = builder.Build();

app.MapReverseProxy();

app.Run();
