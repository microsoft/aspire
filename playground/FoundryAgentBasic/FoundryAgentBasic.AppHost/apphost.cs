// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=FoundryAgentBasic.AppHost
#:property RootNamespace=FoundryAgentBasic.AppHost
#:property UserSecretsId=ca78455c-cd68-43fd-aed3-af99bb533e7a
#:property NoWarn=$(NoWarn);ASPIRECOMPUTE001;ASPIREPIPELINES003
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Foundry;Aspire.Hosting.Azure.ContainerRegistry;Aspire.Hosting.Python

using Aspire.Hosting.Foundry;

var builder = DistributedApplication.CreateBuilder(args);

var project = builder.AddFoundry("proj-foundry")
    .AddProject("proj");

project.AddModelDeployment("chat", FoundryModel.OpenAI.Gpt41Mini);

// Add a Foundry Toolbox with a single WebSearch tool. Aspire reconciles the Toolbox on the Foundry
// data plane during local runs and deployments.
project.AddToolbox("field-tools")
    .WithWebSearchTool();

builder.Build().Run();
