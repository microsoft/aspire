// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=FoundryEndToEnd.AppHost
#:property RootNamespace=FoundryEndToEnd.AppHost
#:property UserSecretsId=232bfcff-4739-4857-9b6f-6d7681cb0980
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure;Aspire.Hosting.Foundry;Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet

using Aspire.Hosting.Foundry;

var builder = DistributedApplication.CreateBuilder(args);

var foundry = builder.AddFoundry("foundry")
    .RunAsFoundryLocal();

var model = foundry.Resource.IsEmulator
    ? FoundryModel.Local.Phi4Mini
    : FoundryModel.OpenAI.Gpt5Mini;

var chat = foundry.AddDeployment("chat", model);

builder.AddDotnetProject("webstory", "../FoundryEndToEnd.WebStory/FoundryEndToEnd.WebStory.csproj")
       .WithExternalHttpEndpoints()
       .WithReference(chat)
       .WaitFor(chat);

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
