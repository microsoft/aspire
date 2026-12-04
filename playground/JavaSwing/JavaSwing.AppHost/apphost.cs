// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=JavaSwing.AppHost
#:property RootNamespace=JavaSwing.AppHost
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Java

var builder = DistributedApplication.CreateBuilder(args);

builder.AddJavaApp("swing", "../desktop", "target/swing-desktop-1.0.0.jar")
    .WithMavenBuild("-B", "-ntp", "-DskipTests", "package")
    .WithMainClass("com.example.swing.SwingLauncher");

#if !SKIP_DASHBOARD_REFERENCE
builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
#endif

builder.Build().Run();
