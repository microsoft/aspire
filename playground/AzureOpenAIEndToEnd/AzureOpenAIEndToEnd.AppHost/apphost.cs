// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureOpenAIEndToEnd.AppHost
#:property RootNamespace=AzureOpenAIEndToEnd.AppHost
#:property UserSecretsId=55ef4430-77f1-4dfa-9af3-e2e39d665e2a
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure;Aspire.Hosting.Azure.CognitiveServices;Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet

var builder = DistributedApplication.CreateBuilder(args);

var chat = builder.AddAzureOpenAI("openai")
    .AddDeployment("chat", "gpt-4o", "2024-05-13");

builder.AddDotnetProject("webstory", "../AzureOpenAIEndToEnd.WebStory/AzureOpenAIEndToEnd.WebStory.csproj")
       .WithExternalHttpEndpoints()
       .WithReference(chat);

#if !SKIP_DASHBOARD_REFERENCE
// This project is only added in playground projects to support development/debugging
// of the dashboard. It is not required in end developer code. Comment out this code
// or build with `/p:SkipDashboardReference=true`, to test end developer
// dashboard launch experience, Refer to Directory.Build.props for the path to
// the dashboard binary (defaults to the Aspire.Dashboard bin output in the
// artifacts dir).
builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
#endif

builder.Build().Run();
