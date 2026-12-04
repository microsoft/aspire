// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=Publishers.DbSetup
#:property RootNamespace=Publishers.DbSetup
#:property UsesNpgsqlEntityFrameworkCore=true
#:project ../../../src/Components/Aspire.Npgsql.EntityFrameworkCore.PostgreSQL/Aspire.Npgsql.EntityFrameworkCore.PostgreSQL.csproj
#:project ../Publishers.Common/Publishers.Common.csproj

using Publishers.Common;

var builder = WebApplication.CreateBuilder(args);
builder.AddNpgsqlDbContext<MyDbContext>("db");
using var app = builder.Build();
using var scope = app.Services.CreateScope();
using var db = scope.ServiceProvider.GetRequiredService<MyDbContext>();

var created = await db.Database.EnsureCreatedAsync();
if (created)
{
    Console.WriteLine("Database created!");
}
