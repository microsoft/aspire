// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=OpenAIEndToEnd.AppHost
#:property RootNamespace=OpenAIEndToEnd.AppHost
#:property UserSecretsId=3306d5c7-aace-4d7d-9baf-dad72bd7899a
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.OpenAI

var builder = DistributedApplication.CreateBuilder(args);

var chat = builder.AddOpenAI("openai").AddModel("chat", "gpt-4o-mini").WithHealthCheck();

builder.AddDotnetProject("webstory", "../OpenAIEndToEnd.WebStory/OpenAIEndToEnd.WebStory.csproj")
       .WithExternalHttpEndpoints()
       .WithReference(chat).WaitFor(chat);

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
