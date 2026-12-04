// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AzureAppConfiguration.AppHost
#:property RootNamespace=AzureAppConfiguration.AppHost
#:property UserSecretsId=46387d6e-1b69-4a93-95b9-d9cbeee8bbec
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Azure.AppConfiguration

var builder = DistributedApplication.CreateBuilder(args);

var appConfig =
    builder.AddAzureAppConfiguration("appconfig")
    .RunAsEmulator(emulator =>
    {
        emulator.WithDataBindMount();
    });

builder.AddDotnetProject("web", "../AzureAppConfiguration.Web/Program.cs")
    .WithReference(appConfig);

builder.Build().Run();
