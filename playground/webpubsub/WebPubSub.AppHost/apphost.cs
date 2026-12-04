// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=WebPubSub.AppHost
#:property RootNamespace=WebPubSub.AppHost
#:property UserSecretsId=b51e0e93-326b-4371-920f-d41742849af2
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Azure;Aspire.Hosting.Azure.WebPubSub

var builder = DistributedApplication.CreateBuilder(args);

var wps = builder.AddAzureWebPubSub("wps1").RunAsEmulator();
var chat = wps.AddHub("ChatForAspire");
var notification = wps.AddHub("NotificationForAspire");
var web = builder.AddDotnetProject("webfrontend", "../WebPubSubWeb/WebPubSubWeb.csproj", options => options.LaunchProfileName = "https")
    .WithExternalHttpEndpoints()
    .WithReference(chat)
    .WithReference(notification)
    .WaitFor(wps);

var callbackEndpoint = web.GetEndpoint("https");
chat.AddEventHandler($"{callbackEndpoint}/eventhandler/{chat.Resource.HubName}", systemEvents: ["connected"]);

builder.Build().Run();
