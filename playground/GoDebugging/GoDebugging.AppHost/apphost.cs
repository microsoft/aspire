// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=GoDebugging.AppHost
#:property RootNamespace=GoDebugging.AppHost
#:property UserSecretsId=5f2f9a51-df01-40a9-857c-927070ccdf6b
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Go

#pragma warning disable ASPIREGO001

var builder = DistributedApplication.CreateBuilder(args);

builder.AddGoApp("api", "../api", buildTags: ["playground"])
       .WithAppArgs("--message", "hello-from-aspire")
       .WithHttpEndpoint(env: "PORT")
       .WithExternalHttpEndpoints();

builder.Build().Run();
