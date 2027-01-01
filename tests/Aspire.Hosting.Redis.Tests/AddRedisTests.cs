// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.Utils;
using Aspire.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable ASPIRECERTIFICATES001

#pragma warning disable ASPIRECONNECT001 // Connect command APIs are experimental.

namespace Aspire.Hosting.Redis.Tests;

public class AddRedisTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task AddRedisDeclaresRedisCliConnectCommandLineOnPlainPort()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var redis = builder.AddRedis("redis", port: 16379);

        var connect = Assert.Single(redis.Resource.Annotations.OfType<ConnectCommandLineAnnotation>());
        Assert.Equal("redis-cli", connect.Tool);
        Assert.Equal(ConnectCommandLineLocation.Container, connect.Location);
        Assert.Equal("""[ -n "$REDIS_PASSWORD" ] && export REDISCLI_AUTH="$REDIS_PASSWORD"; exec redis-cli -h 127.0.0.1 -p 6379""",
            await connect.Command.GetValueAsync(TestContext.Current.CancellationToken));
        Assert.Equal("<command>, for example INFO", connect.Append);
        Assert.Equal(RedisResource.PrimaryEndpointName, GetConnectEndpointName(connect));
    }

    [Fact]
    public async Task RedisWithCertificateConnectCommandLineUsesNonTlsPort()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        using var cert = CreateTestCertificate();
        var redis = builder.AddRedis("redis").WithHttpsCertificate(cert);

        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));

        // The primary endpoint now requires TLS on 6380, so redis-cli must use the secondary plain-protocol endpoint.
        Assert.True(redis.Resource.TlsEnabled);
        var connect = Assert.Single(redis.Resource.Annotations.OfType<ConnectCommandLineAnnotation>());
        Assert.Equal(RedisResource.SecondaryEndpointName, GetConnectEndpointName(connect));
        Assert.Equal("""[ -n "$REDIS_PASSWORD" ] && export REDISCLI_AUTH="$REDIS_PASSWORD"; exec redis-cli -h 127.0.0.1 -p 6379""",
            await connect.Command.GetValueAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RedisWithCertificateKeepsAppDeclaredConnectCommandLine()
    {
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        using var cert = CreateTestCertificate();
        var redis = builder.AddRedis("redis").WithHttpsCertificate(cert)
            .WithConnectCommandLine("my-client", ConnectCommandLineLocation.Host, ReferenceExpression.Create($"my-client"));

        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));

        Assert.True(redis.Resource.TlsEnabled);
        var connect = Assert.Single(redis.Resource.Annotations.OfType<ConnectCommandLineAnnotation>());
        Assert.Equal("my-client", connect.Tool);
        Assert.Equal(ConnectCommandLineLocation.Host, connect.Location);
    }

    [Fact]
    public async Task RedisWithCertificateDoesNotRestoreConnectCommandLineTheAppRemoved()
    {
        // Enabling TLS at BeforeStart refreshes the integration's default, which must not bring back a command the app
        // removed so that tooling does not show it.
        using var builder = TestDistributedApplicationBuilder.Create(testOutputHelper);
        using var cert = CreateTestCertificate();
        var redis = builder.AddRedis("redis").WithHttpsCertificate(cert);
        redis.Resource.Annotations.Remove(Assert.Single(redis.Resource.Annotations.OfType<ConnectCommandLineAnnotation>()));

        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));

        Assert.True(redis.Resource.TlsEnabled);
        Assert.Empty(redis.Resource.Annotations.OfType<ConnectCommandLineAnnotation>());
    }

    private static string GetConnectEndpointName(ConnectCommandLineAnnotation connect)
        => Assert.IsType<EndpointReferenceExpression>(Assert.Single(connect.Command.ValueProviders)).Endpoint.EndpointName;

    [Fact]
    public void AddRedisAddsHealthCheckAnnotationToResource()
    {
        var builder = DistributedApplication.CreateBuilder();
        var redis = builder.AddRedis("redis");
        Assert.Single(redis.Resource.Annotations, a => a is HealthCheckAnnotation hca && hca.Key == "redis_check");
    }

    [Fact]
    public void AddRedisContainerWithDefaultsAddsAnnotationMetadata()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        appBuilder.AddRedis("myRedis").PublishAsContainer();

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var containerResource = Assert.Single(appModel.Resources.OfType<RedisResource>());
        Assert.Equal("myRedis", containerResource.Name);

        var endpoint = Assert.Single(containerResource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(6379, endpoint.TargetPort);
        Assert.False(endpoint.IsExternal);
        Assert.Equal("tcp", endpoint.Name);
        Assert.Null(endpoint.Port);
        Assert.Equal(ProtocolType.Tcp, endpoint.Protocol);
        Assert.Equal("tcp", endpoint.Transport);
        Assert.Equal("redis", endpoint.UriScheme);

        var containerAnnotation = Assert.Single(containerResource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal(RedisContainerImageTags.Tag, containerAnnotation.Tag);
        Assert.Equal(RedisContainerImageTags.Image, containerAnnotation.Image);
        Assert.Equal(RedisContainerImageTags.Registry, containerAnnotation.Registry);
    }

    [Fact]
    public void AddRedisContainerAddsAnnotationMetadata()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        appBuilder.AddRedis("myRedis", port: 9813);

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var containerResource = Assert.Single(appModel.Resources.OfType<RedisResource>());
        Assert.Equal("myRedis", containerResource.Name);

        var endpoint = Assert.Single(containerResource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(6379, endpoint.TargetPort);
        Assert.False(endpoint.IsExternal);
        Assert.Equal("tcp", endpoint.Name);
        Assert.Equal(9813, endpoint.Port);
        Assert.Equal(ProtocolType.Tcp, endpoint.Protocol);
        Assert.Equal("tcp", endpoint.Transport);
        Assert.Equal("redis", endpoint.UriScheme);

        var containerAnnotation = Assert.Single(containerResource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal(RedisContainerImageTags.Tag, containerAnnotation.Tag);
        Assert.Equal(RedisContainerImageTags.Image, containerAnnotation.Image);
        Assert.Equal(RedisContainerImageTags.Registry, containerAnnotation.Registry);
    }

    [Fact]
    public void RedisCreatesConnectionStringWithPassword()
    {
        var appBuilder = DistributedApplication.CreateBuilder();

        var password = "p@ssw0rd1";
        var pass = appBuilder.AddParameter("pass", password);
        appBuilder.AddRedis("myRedis", password: pass);

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var connectionStringResource = Assert.Single(appModel.Resources.OfType<IResourceWithConnectionString>());
        var valueExpression = connectionStringResource.ConnectionStringExpression.ValueExpression;
        Assert.StartsWith("{myRedis.bindings.tcp.host}:{myRedis.bindings.tcp.port},password={pass.value}", valueExpression);
        AssertContainsConditionalReference(valueExpression);
    }

    [Fact]
    public void RedisCreatesConnectionStringWithPasswordAndPort()
    {
        var appBuilder = DistributedApplication.CreateBuilder();

        var password = "p@ssw0rd1";
        var pass = appBuilder.AddParameter("pass", password);
        appBuilder.AddRedis("myRedis", port: 3000, password: pass);

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var connectionStringResource = Assert.Single(appModel.Resources.OfType<IResourceWithConnectionString>());
        var valueExpression = connectionStringResource.ConnectionStringExpression.ValueExpression;
        Assert.StartsWith("{myRedis.bindings.tcp.host}:{myRedis.bindings.tcp.port},password={pass.value}", valueExpression);
        AssertContainsConditionalReference(valueExpression);
    }

    [Fact]
    public async Task RedisCreatesConnectionStringWithDefaultPassword()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        appBuilder.AddRedis("myRedis")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 2000));

        using var app = appBuilder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var connectionStringResource = Assert.Single(appModel.Resources.OfType<RedisResource>());
        var connectionString = await connectionStringResource.GetConnectionStringAsync(new ValueProviderContext(), TestContext.Current.CancellationToken);
        var valueExpression = connectionStringResource.ConnectionStringExpression.ValueExpression;
        Assert.StartsWith("{myRedis.bindings.tcp.host}:{myRedis.bindings.tcp.port},password={myRedis-password.value}", valueExpression);
        AssertContainsConditionalReference(valueExpression);
        Assert.StartsWith("localhost:2000", connectionString);
    }

    [Fact]
    public async Task VerifyDefaultManifest()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("redis");

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var fullManifest = await ManifestUtils.GetManifestForModel(model);
        var resources = fullManifest["resources"]!;
        var manifest = resources["redis"]!;

        Assert.Equal("container.v0", manifest["type"]!.GetValue<string>());
        var connectionString = manifest["connectionString"]!.GetValue<string>();
        Assert.StartsWith("{redis.bindings.tcp.host}:{redis.bindings.tcp.port},password={redis-password.value}", connectionString);
        var creName = AssertContainsConditionalReference(connectionString);
        AssertConditionalExpressionInManifest(resources, creName);

        Assert.Equal($"{RedisContainerImageTags.Registry}/{RedisContainerImageTags.Image}:{RedisContainerImageTags.Tag}", manifest["image"]!.GetValue<string>());
        Assert.Equal("/bin/sh", manifest["entrypoint"]!.GetValue<string>());
        Assert.Equal("{redis-password.value}", manifest["env"]!["REDIS_PASSWORD"]!.GetValue<string>());
        Assert.Equal("redis", manifest["bindings"]!["tcp"]!["scheme"]!.GetValue<string>());
        Assert.Equal(6379, manifest["bindings"]!["tcp"]!["targetPort"]!.GetValue<int>());
    }

    [Fact]
    public async Task VerifyWithoutPasswordManifest()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("redis").WithPassword(null);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var fullManifest = await ManifestUtils.GetManifestForModel(model);
        var resources = fullManifest["resources"]!;
        var manifest = resources["redis"]!;

        Assert.Equal("container.v0", manifest["type"]!.GetValue<string>());
        var connectionString = manifest["connectionString"]!.GetValue<string>();
        Assert.StartsWith("{redis.bindings.tcp.host}:{redis.bindings.tcp.port}", connectionString);
        var creName = AssertContainsConditionalReference(connectionString);
        AssertConditionalExpressionInManifest(resources, creName);

        Assert.Equal($"{RedisContainerImageTags.Registry}/{RedisContainerImageTags.Image}:{RedisContainerImageTags.Tag}", manifest["image"]!.GetValue<string>());
        Assert.Equal("/bin/sh", manifest["entrypoint"]!.GetValue<string>());
        Assert.Equal("redis", manifest["bindings"]!["tcp"]!["scheme"]!.GetValue<string>());
        Assert.Equal(6379, manifest["bindings"]!["tcp"]!["targetPort"]!.GetValue<int>());
    }

    [Fact]
    public async Task VerifyWithPasswordManifest()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var password = "p@ssw0rd1";
        builder.Configuration["Parameters:pass"] = password;

        var pass = builder.AddParameter("pass");
        var redis = builder.AddRedis("redis", password: pass);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var fullManifest = await ManifestUtils.GetManifestForModel(model);
        var resources = fullManifest["resources"]!;
        var manifest = resources["redis"]!;

        Assert.Equal("container.v0", manifest["type"]!.GetValue<string>());
        var connectionString = manifest["connectionString"]!.GetValue<string>();
        Assert.StartsWith("{redis.bindings.tcp.host}:{redis.bindings.tcp.port},password={pass.value}", connectionString);
        var creName = AssertContainsConditionalReference(connectionString);
        AssertConditionalExpressionInManifest(resources, creName);

        Assert.Equal($"{RedisContainerImageTags.Registry}/{RedisContainerImageTags.Image}:{RedisContainerImageTags.Tag}", manifest["image"]!.GetValue<string>());
        Assert.Equal("{pass.value}", manifest["env"]!["REDIS_PASSWORD"]!.GetValue<string>());
        Assert.Equal("redis", manifest["bindings"]!["tcp"]!["scheme"]!.GetValue<string>());
        Assert.Equal(6379, manifest["bindings"]!["tcp"]!["targetPort"]!.GetValue<int>());
    }

    [Fact]
    public async Task VerifyWithPasswordValueNotProvidedManifest()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var pass = builder.AddParameter("pass");
        var redis = builder.AddRedis("redis", password: pass);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var fullManifest = await ManifestUtils.GetManifestForModel(model);
        var resources = fullManifest["resources"]!;
        var manifest = resources["redis"]!;

        Assert.Equal("container.v0", manifest["type"]!.GetValue<string>());
        var connectionString = manifest["connectionString"]!.GetValue<string>();
        Assert.StartsWith("{redis.bindings.tcp.host}:{redis.bindings.tcp.port},password={pass.value}", connectionString);
        var creName = AssertContainsConditionalReference(connectionString);
        AssertConditionalExpressionInManifest(resources, creName);

        Assert.Equal($"{RedisContainerImageTags.Registry}/{RedisContainerImageTags.Image}:{RedisContainerImageTags.Tag}", manifest["image"]!.GetValue<string>());
        Assert.Equal("{pass.value}", manifest["env"]!["REDIS_PASSWORD"]!.GetValue<string>());
        Assert.Equal("redis", manifest["bindings"]!["tcp"]!["scheme"]!.GetValue<string>());
        Assert.Equal(6379, manifest["bindings"]!["tcp"]!["targetPort"]!.GetValue<int>());
    }

    [Fact]
    public void WithRedisCommanderAddsRedisCommanderResource()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis1").WithRedisCommander();
        builder.AddRedis("myredis2").WithRedisCommander();

        Assert.Single(builder.Resources.OfType<RedisCommanderResource>());
    }

    [Fact]
    public void WithRedisInsightAddsWithRedisInsightResource()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis1").WithRedisInsight();
        builder.AddRedis("myredis2").WithRedisInsight();

        var redisinsight = builder.Resources.Single(r => r.Name.Equals("redisinsight"));

        Assert.NotNull(redisinsight);
    }

    [Fact]
    public void WithRedisCommanderHidesTheCommanderResource()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis").WithRedisCommander();

        var commander = Assert.Single(builder.Resources.OfType<RedisCommanderResource>());
        var hidden = Assert.Single(commander.Annotations.OfType<HiddenAnnotation>());
        Assert.Equal(HiddenBehavior.Always, hidden.Behavior);
    }

    [Fact]
    public void WithRedisInsightHidesTheInsightResource()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis").WithRedisInsight();

        var insight = Assert.Single(builder.Resources.OfType<RedisInsightResource>());
        var hidden = Assert.Single(insight.Annotations.OfType<HiddenAnnotation>());
        Assert.Equal(HiddenBehavior.Always, hidden.Behavior);
    }

    [Fact]
    public async Task WithRedisInsightAddsManagementLinkToEveryRedisResourceInTheApp()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis1 = builder.AddRedis("myredis1").WithRedisInsight();
        var redis2 = builder.AddRedis("myredis2");

        using var app = builder.Build();
        var eventing = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var insight = Assert.Single(model.Resources.OfType<RedisInsightResource>());

        await eventing.PublishAsync(new BeforeStartEvent(app.Services, model));

        foreach (var redis in new[] { redis1.Resource, redis2.Resource })
        {
            var managementUrl = await GetManagementUrlAsync(redis, "Manage (Insights)");
            Assert.Equal(insight.Name, managementUrl.Endpoint?.Resource.Name);
            Assert.Equal("http", managementUrl.Endpoint?.EndpointName);
            Assert.Equal("/", managementUrl.Url);
            Assert.Single(insight.Annotations.OfType<ResourceRelationshipAnnotation>(), r => r.Type == "Manages" && r.Resource == redis);
        }
    }

    [Fact]
    public async Task WithRedisCommanderAddsManagementLinkToEveryRedisResourceInTheApp()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis1 = builder.AddRedis("myredis1").WithRedisCommander();
        var redis2 = builder.AddRedis("myredis2").WithRedisCommander();
        // redis3 never calls WithRedisCommander() itself, but Commander manages every Redis resource in the app.
        var redis3 = builder.AddRedis("myredis3");

        using var app = builder.Build();
        var eventing = app.Services.GetRequiredService<IDistributedApplicationEventing>();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var commander = Assert.Single(model.Resources.OfType<RedisCommanderResource>());

        await eventing.PublishAsync(new BeforeStartEvent(app.Services, model));

        foreach (var redis in new[] { redis1.Resource, redis2.Resource, redis3.Resource })
        {
            var managementUrl = await GetManagementUrlAsync(redis, "Manage (Commander)");
            Assert.Equal(commander.Name, managementUrl.Endpoint?.Resource.Name);
            Assert.Equal("http", managementUrl.Endpoint?.EndpointName);
            Assert.Equal("/", managementUrl.Url);
            Assert.Single(commander.Annotations.OfType<ResourceRelationshipAnnotation>(), r => r.Type == "Manages" && r.Resource == redis);
        }
    }

    [Fact]
    public async Task WithRedisInsightProducesCorrectEnvironmentVariables()
    {
        var builder = DistributedApplication.CreateBuilder();
        var redis1 = builder.AddRedis("myredis1").WithRedisInsight();
        var redis2 = builder.AddRedis("myredis2").WithRedisInsight();
        var redis3 = builder.AddRedis("myredis3").WithRedisInsight().WithPassword(null);
        using var app = builder.Build();

        // Add fake allocated endpoints.
        redis1.WithEndpoint("tcp", e =>
        {
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5001);
            e.AllAllocatedEndpoints.AddOrUpdateAllocatedEndpoint(KnownNetworkIdentifiers.DefaultAspireContainerNetwork, new AllocatedEndpoint(e, "myredis1.dev.internal", 5001, EndpointBindingMode.SingleAddress, targetPortExpression: null, networkId: KnownNetworkIdentifiers.DefaultAspireContainerNetwork));
        });
        redis2.WithEndpoint("tcp", e =>
        {
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5002);
            e.AllAllocatedEndpoints.AddOrUpdateAllocatedEndpoint(KnownNetworkIdentifiers.DefaultAspireContainerNetwork, new AllocatedEndpoint(e, "myredis2.dev.internal", 5002, EndpointBindingMode.SingleAddress, targetPortExpression: null, networkId: KnownNetworkIdentifiers.DefaultAspireContainerNetwork));
        });
        redis3.WithEndpoint("tcp", e =>
        {
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5003);
            e.AllAllocatedEndpoints.AddOrUpdateAllocatedEndpoint(KnownNetworkIdentifiers.DefaultAspireContainerNetwork, new AllocatedEndpoint(e, "myredis3.dev.internal", 5003, EndpointBindingMode.SingleAddress, targetPortExpression: null, networkId: KnownNetworkIdentifiers.DefaultAspireContainerNetwork));
        });

        var redisInsight = Assert.Single(builder.Resources.OfType<RedisInsightResource>());
        var envs = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(redisInsight);

        Assert.Collection(envs,
            (item) =>
            {
                Assert.Equal("RI_REDIS_HOST1", item.Key);
                Assert.Equal($"{redis1.Resource.Name}.dev.internal", item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_PORT1", item.Key);
                Assert.Equal($"{redis1.Resource.PrimaryEndpoint.TargetPort!.Value}", item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_ALIAS1", item.Key);
                Assert.Equal(redis1.Resource.Name, item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_PASSWORD1", item.Key);
#pragma warning disable CS0618 // Type or member is obsolete
                Assert.Equal(redis1.Resource.PasswordParameter!.Value, item.Value);
#pragma warning restore CS0618 // Type or member is obsolete
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_HOST2", item.Key);
                Assert.Equal($"{redis2.Resource.Name}.dev.internal", item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_PORT2", item.Key);
                Assert.Equal($"{redis2.Resource.PrimaryEndpoint.TargetPort!.Value}", item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_ALIAS2", item.Key);
                Assert.Equal(redis2.Resource.Name, item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_PASSWORD2", item.Key);
#pragma warning disable CS0618 // Type or member is obsolete
                Assert.Equal(redis2.Resource.PasswordParameter!.Value, item.Value);
#pragma warning restore CS0618 // Type or member is obsolete
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_HOST3", item.Key);
                Assert.Equal($"{redis3.Resource.Name}.dev.internal", item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_PORT3", item.Key);
                Assert.Equal($"{redis3.Resource.PrimaryEndpoint.TargetPort!.Value}", item.Value);
            },
            (item) =>
            {
                Assert.Equal("RI_REDIS_ALIAS3", item.Key);
                Assert.Equal(redis3.Resource.Name, item.Value);
            });
    }

    [Fact]
    public void WithRedisCommanderSupportsChangingContainerImageValues()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis").WithRedisCommander(c =>
        {
            c.WithImageRegistry("example.mycompany.com");
            c.WithImage("customrediscommander");
            c.WithImageTag("someothertag");
        });

        var resource = Assert.Single(builder.Resources.OfType<RedisCommanderResource>());
        var containerAnnotation = Assert.Single(resource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("example.mycompany.com", containerAnnotation.Registry);
        Assert.Equal("customrediscommander", containerAnnotation.Image);
        Assert.Equal("someothertag", containerAnnotation.Tag);
    }

    [Fact]
    public void WithRedisInsightSupportsChangingContainerImageValues()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis").WithRedisInsight(c =>
        {
            c.WithImageRegistry("example.mycompany.com");
            c.WithImage("customrediscommander");
            c.WithImageTag("someothertag");
        });

        var resource = Assert.Single(builder.Resources.OfType<RedisInsightResource>());
        var containerAnnotation = Assert.Single(resource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("example.mycompany.com", containerAnnotation.Registry);
        Assert.Equal("customrediscommander", containerAnnotation.Image);
        Assert.Equal("someothertag", containerAnnotation.Tag);
    }

    [Fact]
    public void WithRedisCommanderSupportsChangingHostPort()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis").WithRedisCommander(c =>
        {
            c.WithHostPort(1000);
        });

        var resource = Assert.Single(builder.Resources.OfType<RedisCommanderResource>());
        var endpoint = Assert.Single(resource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(1000, endpoint.Port);
    }

    [Fact]
    public void WithRedisInsightSupportsChangingHostPort()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis").WithRedisInsight(c =>
        {
            c.WithHostPort(1000);
        });

        var resource = Assert.Single(builder.Resources.OfType<RedisInsightResource>());
        var endpoint = Assert.Single(resource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(1000, endpoint.Port);
    }

    [Fact]
    public void VerifyRedisResourceWithHostPort()
    {
        var builder = DistributedApplication.CreateBuilder();
        builder.AddRedis("myredis")
            .WithHostPort(1000);

        var resource = Assert.Single(builder.Resources.OfType<RedisResource>());
        var endpoint = Assert.Single(resource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(1000, endpoint.Port);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyRedisResourceWithPassword(bool withPassword)
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var redis = builder
            .AddRedis("myRedis")
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5001));

        var password = "p@ssw0rd1";
        if (withPassword)
        {
            var pass = builder.AddParameter("pass", password);
            redis.WithPassword(pass);
        }
        else
        {
            redis.WithPassword(null);
        }

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var containerResource = Assert.Single(appModel.Resources.OfType<RedisResource>());

        var connectionStringResource = Assert.Single(appModel.Resources.OfType<IResourceWithConnectionString>());
        var connectionString = await connectionStringResource.GetConnectionStringAsync();
        var valueExpression = connectionStringResource.ConnectionStringExpression.ValueExpression;
        AssertContainsConditionalReference(valueExpression);
        if (withPassword)
        {
            Assert.StartsWith("{myRedis.bindings.tcp.host}:{myRedis.bindings.tcp.port},password={pass.value}", valueExpression);
            Assert.Equal($"localhost:5001,password={password}", connectionString);
        }
        else
        {
            Assert.StartsWith("{myRedis.bindings.tcp.host}:{myRedis.bindings.tcp.port}", valueExpression);
            Assert.Equal($"localhost:5001", connectionString);
        }
    }

    [Fact]
    public async Task SingleRedisInstanceWithoutPasswordProducesCorrectRedisHostsVariable()
    {
        var builder = DistributedApplication.CreateBuilder();
        var redis = builder.AddRedis("myredis1").WithRedisCommander();
        using var app = builder.Build();

        // Add fake allocated endpoints.
        redis.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5001));

        var commander = builder.Resources.Single(r => r.Name.Equals("rediscommander"));

        await builder.Eventing.PublishAsync<BeforeResourceStartedEvent>(new(commander, app.Services));

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            commander,
            DistributedApplicationOperation.Run,
            TestServiceProvider.Instance);

#pragma warning disable CS0618 // Type or member is obsolete
        Assert.Equal($"myredis1:{redis.Resource.Name}:6379:0:{redis.Resource.PasswordParameter?.Value}", config["REDIS_HOSTS"]);
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Fact]
    public async Task SingleRedisInstanceWithPasswordProducesCorrectRedisHostsVariable()
    {
        var builder = DistributedApplication.CreateBuilder();
        var password = "p@ssw0rd1";
        var pass = builder.AddParameter("pass", password);
        var redis = builder.AddRedis("myredis1", password: pass).WithRedisCommander();
        using var app = builder.Build();

        // Add fake allocated endpoints.
        redis.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5001));

        var commander = builder.Resources.Single(r => r.Name.Equals("rediscommander"));

        await builder.Eventing.PublishAsync<BeforeResourceStartedEvent>(new(commander, app.Services));

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(commander);

        Assert.Equal($"myredis1:{redis.Resource.Name}:6379:0:{password}", config["REDIS_HOSTS"]);
    }

    [Fact]
    public async Task MultipleRedisInstanceProducesCorrectRedisHostsVariable()
    {
        var builder = DistributedApplication.CreateBuilder();
        var redis1 = builder.AddRedis("myredis1").WithRedisCommander();
        var redis2 = builder.AddRedis("myredis2").WithRedisCommander();
        using var app = builder.Build();

        // Add fake allocated endpoints.
        redis1.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5001));
        redis2.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5002, "host2"));

        var commander = builder.Resources.Single(r => r.Name.Equals("rediscommander"));

        await builder.Eventing.PublishAsync<BeforeResourceStartedEvent>(new(commander, app.Services));

        var config = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(
            commander,
            DistributedApplicationOperation.Run,
            TestServiceProvider.Instance);

#pragma warning disable CS0618 // Type or member is obsolete
        Assert.Equal($"myredis1:{redis1.Resource.Name}:6379:0:{redis1.Resource.PasswordParameter?.Value},myredis2:myredis2:6379:0:{redis2.Resource.PasswordParameter?.Value}", config["REDIS_HOSTS"]);
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void WithDataVolumeAddsVolumeAnnotation(bool? isReadOnly)
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis");
        if (isReadOnly.HasValue)
        {
            redis.WithDataVolume(isReadOnly: isReadOnly.Value);
        }
        else
        {
            redis.WithDataVolume();
        }

        var volumeAnnotation = redis.Resource.Annotations.OfType<ContainerMountAnnotation>().Single();

        Assert.Equal($"{builder.GetVolumePrefix()}-myRedis-data", volumeAnnotation.Source);
        Assert.Equal("/data", volumeAnnotation.Target);
        Assert.Equal(ContainerMountType.Volume, volumeAnnotation.Type);
        Assert.Equal(isReadOnly ?? false, volumeAnnotation.IsReadOnly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void WithDataBindMountAddsMountAnnotation(bool? isReadOnly)
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis");
        if (isReadOnly.HasValue)
        {
            redis.WithDataBindMount("mydata", isReadOnly: isReadOnly.Value);
        }
        else
        {
            redis.WithDataBindMount("mydata");
        }

        var volumeAnnotation = redis.Resource.Annotations.OfType<ContainerMountAnnotation>().Single();

        Assert.Equal(Path.Combine(builder.AppHostDirectory, "mydata"), volumeAnnotation.Source);
        Assert.Equal("/data", volumeAnnotation.Target);
        Assert.Equal(ContainerMountType.BindMount, volumeAnnotation.Type);
        Assert.Equal(isReadOnly ?? false, volumeAnnotation.IsReadOnly);
    }

    [Fact]
    public async Task WithDataVolumeAddsPersistenceAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
                              .WithDataVolume();

        var args = await GetCommandLineArgs(redis);
        Assert.Contains("--save 60 1", args);
    }

    [Fact]
    public async Task WithDataVolumeDoesNotAddPersistenceAnnotationIfIsReadOnly()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
                           .WithDataVolume(isReadOnly: true);

        var args = await GetCommandLineArgs(redis);
        Assert.DoesNotContain("--save", args);
    }

    [Fact]
    public async Task WithDataBindMountAddsPersistenceAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
                           .WithDataBindMount("myredisdata");

        var args = await GetCommandLineArgs(redis);
        Assert.Contains("--save 60 1", args);
    }

    [Fact]
    public async Task WithDataBindMountDoesNotAddPersistenceAnnotationIfIsReadOnly()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
                           .WithDataBindMount("myredisdata", isReadOnly: true);

        var args = await GetCommandLineArgs(redis);
        Assert.DoesNotContain("--save", args);
    }

    [Fact]
    public async Task WithPersistenceReplacesPreviousAnnotationInstances()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
                           .WithDataVolume()
                           .WithPersistence(TimeSpan.FromSeconds(10), 2);

        var args = await GetCommandLineArgs(redis);
        Assert.Contains("--save 10 2", args);

        // ensure `--save` is not added twice
        var saveIndex = args.IndexOf("--save");
        Assert.DoesNotContain("--save", args.Substring(saveIndex + 1));
    }

    [Fact]
    public async Task WithModuleAddsCommandLineArgsForWellKnownModule()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
            .WithModule(RedisModules.Json);

        var args = await GetCommandLineArgs(redis);

        Assert.Contains("--loadmodule /usr/local/lib/redis/modules/rejson.so", args);
    }

    [Fact]
    public async Task WithModuleAddsCommandLineArgsForModulePath()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
            .WithModule("/opt/redis/custom-module");

        var args = await GetCommandLineArgs(redis);

        Assert.Contains("--loadmodule /opt/redis/custom-module", args);
    }

    [Fact]
    public async Task WithModuleAddsCommandLineArgsForMultipleModules()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
            .WithModule(RedisModules.Search)
            .WithModule("/opt/redis/custom-module.so");

        var args = await GetCommandLineArgs(redis);

        Assert.Contains("--loadmodule /usr/local/lib/redis/modules/redisearch.so --loadmodule /opt/redis/custom-module.so", args);
    }

    [Fact]
    public async Task WithModuleDeduplicatesCommandLineArgsForSameModule()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
            .WithModule(RedisModules.Json)
            .WithModule("/usr/local/lib/redis/modules/rejson.so");

        var args = await ArgumentEvaluator.GetArgumentListAsync(redis.Resource);

        Assert.Equal(1, args.Count(arg => arg == "--loadmodule"));
        Assert.Equal(1, args.Count(arg => arg == "/usr/local/lib/redis/modules/rejson.so"));
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Windows, "Executes the published /bin/sh command line.")]
    public async Task PublishModeArgsPassWithArgsValuesToRedisServer()
    {
        // https://github.com/microsoft/aspire/issues/21400
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        var redis = builder.AddRedis("myRedis")
            .WithDataVolume()
            .WithArgs("--dir", "/data", "--appendonly", "yes", "--save", "");

        Assert.Equal("/bin/sh", redis.Resource.Entrypoint);

        var executionContext = new DistributedApplicationExecutionContext(
            new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Publish));
        var configuration = await ExecutionConfigurationBuilder.Create(redis.Resource)
            .WithArgumentsConfig()
            .BuildAsync(executionContext, NullLogger.Instance, CancellationToken.None);
        Assert.Null(configuration.Exception);
        var args = configuration.Arguments.Select(a => a.Value).ToList();

        // Run the published command line through the real shell with a stub redis-server that
        // reports the arguments it receives, one per line.
        var binDirectory = Directory.CreateTempSubdirectory("aspire-redis-args");
        try
        {
            var stubPath = Path.Combine(binDirectory.FullName, "redis-server");
            File.WriteAllText(stubPath, "#!/bin/sh\nfor arg in \"$@\"; do printf '[%s]\\n' \"$arg\"; done\n");
            // The analyzer cannot see through [SkipOnPlatform].
#pragma warning disable CA1416
            File.SetUnixFileMode(stubPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416

            var startInfo = new ProcessStartInfo(redis.Resource.Entrypoint!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }
            startInfo.Environment["PATH"] = $"{binDirectory.FullName}:{Environment.GetEnvironmentVariable("PATH")}";
            startInfo.Environment["REDIS_PASSWORD"] = "p@ss";

            using var process = Process.Start(startInfo)!;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.True(process.ExitCode == 0, $"Shell exited with {process.ExitCode}: {stderr}");
            Assert.Equal(
                ["[--requirepass]", "[p@ss]", "[--save]", "[60]", "[1]", "[--dir]", "[/data]", "[--appendonly]", "[yes]", "[--save]", "[]"],
                stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            binDirectory.Delete(recursive: true);
        }
    }

    private static async Task<string> GetCommandLineArgs(IResourceBuilder<RedisResource> builder)
    {
        var args = await ArgumentEvaluator.GetArgumentListAsync(builder.Resource);
        return string.Join(" ", args);
    }

    [Fact]
    public void WithPersistenceAddsCommandLineArgsAnnotation()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        var redis = builder.AddRedis("myRedis")
                           .WithPersistence(TimeSpan.FromSeconds(60));

        Assert.True(redis.Resource.TryGetAnnotationsOfType<CommandLineArgsCallbackAnnotation>(out var argsAnnotations));
        Assert.NotNull(argsAnnotations.SingleOrDefault());
    }

    [Fact]
    public async Task AddRedisContainerWithPasswordAnnotationMetadata()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var password = "p@ssw0rd1";
        var pass = builder.AddParameter("pass", password);
        var redis = builder.
            AddRedis("myRedis", password: pass)
           .WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5001));

        using var app = builder.Build();

        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        var containerResource = Assert.Single(appModel.Resources.OfType<RedisResource>());

        var connectionStringResource = Assert.Single(appModel.Resources.OfType<IResourceWithConnectionString>());
        var connectionString = await connectionStringResource.GetConnectionStringAsync();
        var valueExpression = connectionStringResource.ConnectionStringExpression.ValueExpression;
        Assert.StartsWith("{myRedis.bindings.tcp.host}:{myRedis.bindings.tcp.port},password={pass.value}", valueExpression);
        AssertContainsConditionalReference(valueExpression);
        Assert.StartsWith($"localhost:5001,password={password}", connectionString);
    }

    [Fact]
    public async Task RedisInsightEnvironmentCallbackIsIdempotent()
    {
        using var appBuilder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var redis = appBuilder.AddRedis("redis")
            .WithEndpoint("tcp", e =>
            {
                e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 6379);
                e.AllAllocatedEndpoints.AddOrUpdateAllocatedEndpoint(KnownNetworkIdentifiers.DefaultAspireContainerNetwork, new AllocatedEndpoint(e, "redis.dev.internal", 6379, EndpointBindingMode.SingleAddress, targetPortExpression: null, networkId: KnownNetworkIdentifiers.DefaultAspireContainerNetwork));
            })
            .WithRedisInsight();

        using var app = appBuilder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();
        var redisInsightResource = Assert.Single(appModel.Resources.OfType<RedisInsightResource>());

        // Call GetEnvironmentVariablesAsync multiple times to ensure callbacks are idempotent
        var config1 = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(redisInsightResource);
        var config2 = await EnvironmentVariableEvaluator.GetEnvironmentVariablesAsync(redisInsightResource);

        // Both calls should succeed and return the same values
        Assert.Equal(config1.Count, config2.Count);
        Assert.Contains(config1, kvp => kvp.Key == "RI_REDIS_HOST1");
        Assert.Contains(config2, kvp => kvp.Key == "RI_REDIS_HOST1");
        Assert.Equal(
            config1.First(kvp => kvp.Key == "RI_REDIS_HOST1").Value,
            config2.First(kvp => kvp.Key == "RI_REDIS_HOST1").Value);
    }

    [Fact]
    public void WithoutCertificateKeyPairDisablesTlsConfiguration()
    {
        var builder = DistributedApplication.CreateBuilder();
        var redis = builder.AddRedis("myredis").WithoutHttpsCertificate();

        var annotation = Assert.Single(redis.Resource.Annotations.OfType<HttpsCertificateAnnotation>());
        Assert.False(annotation.UseDeveloperCertificate);
        Assert.Null(annotation.Certificate);
        Assert.Null(annotation.Password);
    }

    [Fact]
    [RequiresFeature(TestFeature.DevCert)]
    public void WithDeveloperCertificateKeyPairEnablesDeveloperCertificate()
    {
        var builder = DistributedApplication.CreateBuilder();
        var redis = builder.AddRedis("myredis").WithHttpsDeveloperCertificate();

        var annotation = Assert.Single(redis.Resource.Annotations.OfType<HttpsCertificateAnnotation>());
        Assert.True(annotation.UseDeveloperCertificate);
        Assert.Null(annotation.Certificate);
        Assert.Null(annotation.Password);
    }

    [Fact]
    [RequiresFeature(TestFeature.DevCert)]
    public void WithDeveloperCertificateKeyPairWithPasswordStoresPassword()
    {
        var builder = DistributedApplication.CreateBuilder();
        var password = builder.AddParameter("certpass", "test123");
        var redis = builder.AddRedis("myredis").WithHttpsDeveloperCertificate(password);

        var annotation = Assert.Single(redis.Resource.Annotations.OfType<HttpsCertificateAnnotation>());
        Assert.True(annotation.UseDeveloperCertificate);
        Assert.Null(annotation.Certificate);
        Assert.Equal(password.Resource, annotation.Password);
    }

    [Fact]
    public void WithCertificateKeyPairUsesProvidedCertificate()
    {
        var builder = DistributedApplication.CreateBuilder();

        // Create a test certificate with private key
        using var cert = CreateTestCertificate();
        var redis = builder.AddRedis("myredis").WithHttpsCertificate(cert);

        var annotation = Assert.Single(redis.Resource.Annotations.OfType<HttpsCertificateAnnotation>());
        Assert.Null(annotation.UseDeveloperCertificate);
        Assert.Equal(cert, annotation.Certificate);
        Assert.Null(annotation.Password);
    }

    [Fact]
    public void WithCertificateKeyPairWithPasswordStoresPassword()
    {
        var builder = DistributedApplication.CreateBuilder();
        var password = builder.AddParameter("certpass", "test123");

        // Create a test certificate with private key
        using var cert = CreateTestCertificate();
        var redis = builder.AddRedis("myredis").WithHttpsCertificate(cert, password);

        var annotation = Assert.Single(redis.Resource.Annotations.OfType<HttpsCertificateAnnotation>());
        Assert.Null(annotation.UseDeveloperCertificate);
        Assert.Equal(cert, annotation.Certificate);
        Assert.Equal(password.Resource, annotation.Password);
    }

    [Fact]
    public async Task RedisWithCertificateHasCorrectConnectionString()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        using var cert = CreateTestCertificate();

        var redis = builder.AddRedis("myredis").WithHttpsCertificate(cert);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Simulate the BeforeStartEvent to enable TLS
        var beforeStartEvent = new BeforeStartEvent(app.Services, appModel);
        await builder.Eventing.PublishAsync(beforeStartEvent);

        Assert.True(redis.Resource.TlsEnabled);

        // The connection string expression uses a conditional reference for TLS
        var connectionStringExpression = redis.Resource.ConnectionStringExpression;
        AssertContainsConditionalReference(connectionStringExpression.ValueExpression);

        // The resolved value should include ,ssl=true after TLS is enabled
        redis.WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 6379));
        var resolved = await connectionStringExpression.GetValueAsync(default(CancellationToken));
        Assert.NotNull(resolved);
        Assert.Contains(",ssl=true", resolved);

        // Verify the endpoint annotation also has TlsEnabled
        var endpoint = Assert.Single(redis.Resource.Annotations.OfType<EndpointAnnotation>(), e => e.Name == "tcp");
        Assert.True(endpoint.TlsEnabled);
        Assert.Equal("rediss", endpoint.UriScheme);

        // Verify the URI expression uses the endpoint scheme
        var uriExpression = redis.Resource.UriExpression;
        Assert.Contains("{myredis.bindings.tcp.scheme}", uriExpression.ValueExpression);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(12345)]
    public async Task RedisWithCertificateUsesTargetPortsForCommandLineArgs(int? port)
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        using var cert = CreateTestCertificate();

        var redis = builder.AddRedis("myredis", port: port)
            .WithLifetime(ContainerLifetime.Persistent)
            .WithHttpsCertificate(cert);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, appModel));

        var endpoints = redis.Resource.Annotations.OfType<EndpointAnnotation>().ToArray();
        Assert.Equal(2, endpoints.Length);
        var primaryEndpoint = Assert.Single(endpoints, e => e.Name == "tcp");
        Assert.Equal(6380, primaryEndpoint.TargetPort);
        Assert.Equal(port, primaryEndpoint.Port);
        Assert.Equal("rediss", primaryEndpoint.UriScheme);
        Assert.True(primaryEndpoint.TlsEnabled);
        var secondaryEndpoint = Assert.Single(endpoints, e => e.Name == "secondary");
        Assert.Equal(6379, secondaryEndpoint.TargetPort);
        Assert.Null(secondaryEndpoint.Port);
        Assert.False(secondaryEndpoint.TlsEnabled);

        var args = await ArgumentEvaluator.GetArgumentListAsync(redis.Resource, app.Services).AsTask().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal("6380", args[args.IndexOf("--tls-port") + 1]);
        Assert.Equal("6379", args[args.IndexOf("--port") + 1]);
    }

    [Fact]
    public async Task RedisConnectionStringResolvesWithTlsDynamically()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);
        using var cert = CreateTestCertificate();

        var redis = builder.AddRedis("myredis")
            .WithHttpsCertificate(cert)
            .WithEndpoint("tcp", e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 6379));

        // Before BeforeStartEvent, TLS is not yet enabled
        Assert.False(redis.Resource.TlsEnabled);

        // The manifest expression uses a conditional reference (not literal ,ssl=true)
        var expressionBeforeTls = redis.Resource.ConnectionStringExpression;
        AssertContainsConditionalReference(expressionBeforeTls.ValueExpression);
        Assert.DoesNotContain(",ssl=true", expressionBeforeTls.ValueExpression);

        // Resolve the runtime value — should NOT have ssl=true yet
        var resolvedBeforeTls = await expressionBeforeTls.GetValueAsync(default(CancellationToken));
        Assert.NotNull(resolvedBeforeTls);
        Assert.DoesNotContain(",ssl=true", resolvedBeforeTls);

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Simulate the BeforeStartEvent to enable TLS
        var beforeStartEvent = new BeforeStartEvent(app.Services, appModel);
        await builder.Eventing.PublishAsync(beforeStartEvent);

        // Now TLS is enabled
        Assert.True(redis.Resource.TlsEnabled);

        // The deferred value provider resolves dynamically — the SAME captured expression
        // now resolves with ssl=true because the callback reads current TlsEnabled state
        var resolvedAfterTls = await expressionBeforeTls.GetValueAsync(default(CancellationToken));
        Assert.NotNull(resolvedAfterTls);
        Assert.Contains(",ssl=true", resolvedAfterTls);

        // The new expression from the getter also has a conditional reference
        var expressionAfterTls = redis.Resource.ConnectionStringExpression;
        AssertContainsConditionalReference(expressionAfterTls.ValueExpression);
    }

    [Fact]
    public void RedisWithoutCertificateHasCorrectConnectionString()
    {
        using var builder = TestDistributedApplicationBuilder.CreateWithTestContainerRegistry(testOutputHelper);

        var redis = builder.AddRedis("myredis").WithoutHttpsCertificate();

        using var app = builder.Build();
        var appModel = app.Services.GetRequiredService<DistributedApplicationModel>();

        // Simulate the BeforeStartEvent
        var beforeStartEvent = new BeforeStartEvent(app.Services, appModel);
        Assert.False(redis.Resource.TlsEnabled);

        // Verify the connection string expression uses a conditional reference (not literal ssl=true)
        var connectionStringExpression = redis.Resource.ConnectionStringExpression;
        AssertContainsConditionalReference(connectionStringExpression.ValueExpression);
        Assert.DoesNotContain(",ssl=true", connectionStringExpression.ValueExpression);
    }

    private static async Task<ResourceUrlAnnotation> GetManagementUrlAsync(IResource resource, string displayText)
    {
        var context = new ResourceUrlsCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            resource);

        foreach (var callback in resource.Annotations.OfType<ResourceUrlsCallbackAnnotation>())
        {
            await callback.Callback(context);
        }

        return Assert.Single(context.Urls, url => url.DisplayText == displayText);
    }

    private static X509Certificate2 CreateTestCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        // Add basic constraints
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));

        // Add key usage
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));

        // Create self-signed certificate
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        return certificate;
    }

    private static string AssertContainsConditionalReference(string valueExpression)
    {
        var match = Regex.Match(valueExpression, @"\{(cond-[^.]+)\.connectionString\}");
        Assert.True(match.Success, $"Expected value expression to contain a conditional reference '{{cond-*.connectionString}}', but got: {valueExpression}");
        return match.Groups[1].Value;
    }

    private static void AssertConditionalExpressionInManifest(JsonNode resources, string creName)
    {
        var creEntry = resources[creName];
        Assert.NotNull(creEntry);
        Assert.Equal("value.v0", creEntry["type"]!.GetValue<string>());
    }
}
