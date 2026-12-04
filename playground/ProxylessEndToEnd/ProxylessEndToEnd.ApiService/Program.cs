// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=ProxylessEndToEnd.ApiService
#:property RootNamespace=ProxylessEndToEnd.ApiService
#:property AspirePlaygroundReferences=Aspire.StackExchange.Redis
#:project ../../Playground.ServiceDefaults/Playground.ServiceDefaults.csproj

using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.AddKeyedRedisClient("redis");

var app = builder.Build();

app.MapDefaultEndpoints();
app.MapGet("/", () =>
{
    return Random.Shared.Next();
});

app.MapGet("/redis", ([FromKeyedServices("redis")] IConnectionMultiplexer redis) =>
{
    var db = redis.GetDatabase();
    db.StringAppend("key", "a");
    return (string?)db.StringGet("key");
});

app.Run();
