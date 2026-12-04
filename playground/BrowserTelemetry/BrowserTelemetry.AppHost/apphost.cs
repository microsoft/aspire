// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=BrowserTelemetry.AppHost
#:property RootNamespace=BrowserTelemetry.AppHost
#:property UserSecretsId=80abf314-d3e8-43b1-b0a9-e7cbd8d5c5d2
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Browsers

#pragma warning disable ASPIREBROWSERLOGS001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

var builder = DistributedApplication.CreateBuilder(args);

builder.AddDotnetProject("web", "../BrowserTelemetry.Web/BrowserTelemetry.Web.csproj")
    .WithExternalHttpEndpoints()
    .WithBrowserLogs();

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

#pragma warning restore ASPIREBROWSERLOGS001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
