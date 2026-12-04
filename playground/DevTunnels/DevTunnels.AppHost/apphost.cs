// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=DevTunnels.AppHost
#:property RootNamespace=DevTunnels.AppHost
#:property UserSecretsId=f06669fd-2612-489e-a971-1ff9e9cda2a2
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.DevTunnels

var builder = DistributedApplication.CreateBuilder(args);

var api = builder.AddDotnetProject("api", "../DevTunnels.ApiService/Program.cs");
var frontend = builder.AddDotnetProject("frontend", "../DevTunnels.WebFrontEnd/DevTunnels.WebFrontEnd.csproj");

var publicDevTunnel = builder.AddDevTunnel("devtunnel-public")
    .WithAnonymousAccess() // All ports on this tunnel default to allowing anonymous access
    .WithReference(frontend.GetEndpoint("https"));

var privateDevTunnel = builder.AddDevTunnel("devtunnel")
    .WithReference(frontend.GetEndpoint("https"))
    .WithReference(api.GetEndpoint("https"));

// Use the GetEndpoint API to get the tunnel endpoint for the API service
var devTunnelPortEndpoint = privateDevTunnel.GetEndpoint(api, "https");

// Inject the private dev tunnel endpoint for API into the frontend service
frontend.WithEnvironment("TUNNEL_URL", devTunnelPortEndpoint);

// Inject the public dev tunnel endpoint for frontend into the API service
api.WithReference(frontend, publicDevTunnel);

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
