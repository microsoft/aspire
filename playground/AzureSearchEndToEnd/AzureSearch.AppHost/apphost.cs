// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureSearch.AppHost
#:property RootNamespace=AzureSearch.AppHost
#:property UserSecretsId=5698624b-26e2-4368-a334-3cc4807a9363
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure;Aspire.Hosting.Azure.Search;Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet

var builder = DistributedApplication.CreateBuilder(args);

var azureSearch = builder.AddAzureSearch("search");

builder.AddDotnetProject("api", "../AzureSearch.ApiService/AzureSearch.ApiService.csproj")
       .WithExternalHttpEndpoints()
       .WithReference(azureSearch);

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
