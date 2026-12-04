// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=DatabaseMigration.AppHost
#:property RootNamespace=DatabaseMigration.AppHost
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Dotnet;Aspire.Hosting.SqlServer;Aspire.Hosting.PostgreSQL;Aspire.Hosting.MySql

var builder = DistributedApplication.CreateBuilder(args);

IResourceBuilder<IResourceWithConnectionString> database;

if (args.Contains("--postgres"))
{
    database = builder.AddPostgres("sql1").AddDatabase("db1");
}
else
{
    database = builder.AddSqlServer("sql1").AddDatabase("db1");
}

builder.AddDotnetProject("api", "../DatabaseMigration.ApiService/DatabaseMigration.ApiService.csproj")
       .WithExternalHttpEndpoints()
       .WithReference(database);

builder.AddDotnetProject("migration", "../DatabaseMigration.MigrationService/DatabaseMigration.MigrationService.csproj")
       .WithReference(database);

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
