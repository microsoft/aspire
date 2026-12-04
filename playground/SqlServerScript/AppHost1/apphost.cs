// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=AppHost1
#:property RootNamespace=AppHost1
#:property UserSecretsId=f6d0abe5-33e8-4825-861a-35b3767a490b
#:property AspirePlaygroundReferences=Aspire.Hosting.Azure;Aspire.Hosting.Azure.Sql;Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.Azure.AppContainers

var builder = DistributedApplication.CreateBuilder(args);

builder.AddAzureContainerAppEnvironment("env");

var dbServer = builder.AddAzureSqlServer("mysqlserver");

var todosDb = dbServer.AddDatabase("todosdb");

builder.AddDotnetProject("api1", "../WebApplication1/Program.cs")
    .WithExternalHttpEndpoints()
    .WithReference(todosDb).WaitFor(todosDb);

builder.AddDotnetProject("api2", "../WebApplication2/Program.cs")
    .WithExternalHttpEndpoints()
    .WithReference(todosDb).WaitFor(todosDb);

builder.Build().Run();
