// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECERTIFICATES001

using System.Collections.Immutable;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "2")]
public class ExecutionConfigurationGathererTests
{
    #region ArgumentsExecutionConfigurationGatherer Tests

    [Fact]
    public async Task ArgumentsExecutionConfigurationGatherer_WithCommandLineArgsCallback_GathersArguments()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("test", "test.exe", ".")
            .WithArgs("arg1", "arg2")
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new ArgumentsExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Equal(2, context.Arguments.Count);
        Assert.Equal("arg1", context.Arguments[0]);
        Assert.Equal("arg2", context.Arguments[1]);
    }

    [Fact]
    public async Task ArgumentsExecutionConfigurationGatherer_WithMultipleCallbacks_GathersAllArguments()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("test", "test.exe", ".")
            .WithArgs("arg1")
            .WithArgs(ctx => ctx.Args.Add("arg2"))
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new ArgumentsExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Equal(2, context.Arguments.Count);
        Assert.Equal("arg1", context.Arguments[0]);
        Assert.Equal("arg2", context.Arguments[1]);
    }

    [Fact]
    public async Task ArgumentsExecutionConfigurationGatherer_NoArgsAnnotations_DoesNothing()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("test", "test.exe", ".").Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new ArgumentsExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Empty(context.Arguments);
    }

    [Fact]
    public async Task ArgumentsExecutionConfigurationGatherer_AsyncCallback_ExecutesCorrectly()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddExecutable("test", "test.exe", ".")
            .WithArgs(async ctx =>
            {
                await Task.Delay(1);
                ctx.Args.Add("async-arg");
            })
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new ArgumentsExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Single(context.Arguments);
        Assert.Equal("async-arg", context.Arguments[0]);
    }

    [Fact]
    public async Task ArgumentsExecutionConfigurationGatherer_CachedCallbackArgumentsReachLaterCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var calls = 0;
        var executable = builder.AddExecutable("test", "test.exe", ".")
            .WithArgs(context =>
            {
                calls++;
                context.Args.Add("first");
            });
        await builder.BuildAsync();

        var gatherer = new ArgumentsExecutionConfigurationGatherer();
        await gatherer.GatherAsync(new ExecutionConfigurationGathererContext(), executable.Resource, NullLogger.Instance, builder.ExecutionContext);

        // The first callback's result is cached now, so only this callback runs.
        executable.WithArgs(context => context.Args.Add($"after-{context.Args[0]}"));
        var result = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(result, executable.Resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.Equal(1, calls);
        Assert.Equal<object>(["first", "after-first"], result.Arguments);
    }

    [Fact]
    public async Task ArgumentsExecutionConfigurationGatherer_SharedCallbackKeepsEachResourcesPrecedingArguments()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var shared = new CommandLineArgsCallbackAnnotation(args => args.Add("--shared"));
        var first = builder.AddExecutable("first", "first.exe", ".")
            .WithArgs("--from-first")
            .WithAnnotation(shared);
        var second = builder.AddExecutable("second", "second.exe", ".")
            .WithArgs("--from-second")
            .WithAnnotation(shared)
            .WithArgs(context => context.Args.Add($"seen={string.Join(' ', context.Args)}"));
        await builder.BuildAsync();

        var gatherer = new ArgumentsExecutionConfigurationGatherer();
        var firstResult = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(firstResult, first.Resource, NullLogger.Instance, builder.ExecutionContext);
        var secondResult = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(secondResult, second.Resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.Equal<object>(["--from-first", "--shared"], firstResult.Arguments);
        Assert.Equal<object>(["--from-second", "--shared", "seen=--from-second --shared"], secondResult.Arguments);
    }

    [Fact]
    public async Task GetReferencesFindsEndpointReferencesAcrossExecutionConfigurationValues()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var target = builder.AddExecutable("target", "target.exe", ".")
            .WithEndpoint(name: "environment", targetPort: 5000)
            .WithEndpoint(name: "argument", targetPort: 5001)
            .WithEndpoint(name: "launch-tool", targetPort: 5002);
        var environmentReference = target.GetEndpoint("environment", KnownNetworkIdentifiers.DefaultAspireContainerNetwork);
        var argumentReference = target.GetEndpoint("argument", KnownNetworkIdentifiers.DefaultAspireContainerNetwork);
        var launchToolReference = target.GetEndpoint("launch-tool", KnownNetworkIdentifiers.DefaultAspireContainerNetwork);

#pragma warning disable ASPIREEXTENSION001
        var consumer = builder.AddExecutable("consumer", "consumer.exe", ".")
            .WithEnvironment("TARGET_ENVIRONMENT", environmentReference)
            .WithArgs(argumentReference)
            .WithLaunchToolArgs(context => context.Args.Add(launchToolReference))
            .Resource;
#pragma warning restore ASPIREEXTENSION001

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        await new ArgumentsExecutionConfigurationGatherer()
            .GatherAsync(context, consumer, NullLogger.Instance, builder.ExecutionContext);
        await new EnvironmentVariablesExecutionConfigurationGatherer()
            .GatherAsync(context, consumer, NullLogger.Instance, builder.ExecutionContext);

        var references = context.GetReferences<EndpointReference>();

        Assert.Equal(
            [argumentReference, environmentReference, launchToolReference],
            references.OrderBy(reference => reference.EndpointName));

        var endpointReferences = context.GetEndpointReferences(
            new DistributedApplicationModel(builder.Resources),
            KnownNetworkIdentifiers.LocalhostNetwork);
        Assert.Equal(
            [argumentReference, environmentReference, launchToolReference],
            endpointReferences.OrderBy(reference => reference.EndpointName));
    }

    [Theory]
    [InlineData("http://localhost:17092/path", true)]
    [InlineData("http://127.0.0.1:17092/path", true)]
    [InlineData("http://[::1]:17092/path", true)]
    [InlineData("http://localhost:17093/path", false)]
    [InlineData("http://collector.example:17092/path", false)]
    [InlineData("Server=localhost;Database=test", false)]
    public void GetEndpointReferencesNormalizesLegacyHostUrls(string url, bool matchesEndpoint)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var target = builder.AddExecutable("target", "target.exe", ".")
            .WithEndpoint(name: "http", port: 17092, targetPort: 5000);
        var hostUrl = new HostUrl(url);
        var context = new ExecutionConfigurationGathererContext();
        context.EnvironmentVariables["TARGET_URL"] = ReferenceExpression.Create($"{hostUrl}");
        context.Arguments.Add(ReferenceExpression.Create($"{hostUrl}"));

        var references = context.GetEndpointReferences(
            new DistributedApplicationModel(builder.Resources),
            KnownNetworkIdentifiers.DefaultAspireContainerNetwork);

        if (matchesEndpoint)
        {
            var endpoint = Assert.Single(references);
            Assert.Same(target.Resource, endpoint.Resource);
            Assert.Equal("http", endpoint.EndpointName);
            Assert.Equal(KnownNetworkIdentifiers.DefaultAspireContainerNetwork, endpoint.ContextNetworkID);
        }
        else
        {
            Assert.Empty(references);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetEndpointReferencesPreservesNetworkContext(bool containerNetwork)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var target = builder.AddExecutable("target", "target.exe", ".")
            .WithEndpoint(name: "http", port: 17092, targetPort: 5000)
            .WithEndpoint(name: "modeled", port: 17093, targetPort: 5001);
        var modeledReference = target.GetEndpoint("modeled", KnownNetworkIdentifiers.DefaultAspireContainerNetwork);
        var networkContext = containerNetwork
            ? KnownNetworkIdentifiers.DefaultAspireContainerNetwork
            : KnownNetworkIdentifiers.LocalhostNetwork;
        var context = new ExecutionConfigurationGathererContext();
        context.Arguments.Add(modeledReference);
        context.EnvironmentVariables["TARGET_URL"] = new HostUrl("http://localhost:17092/path");

        var references = context.GetEndpointReferences(new DistributedApplicationModel(builder.Resources), networkContext);

        Assert.Collection(references.OrderBy(endpoint => endpoint.EndpointName, StringComparers.EndpointAnnotationName),
            endpoint =>
            {
                Assert.Same(target.Resource, endpoint.Resource);
                Assert.Equal("http", endpoint.EndpointName);
                Assert.Equal(networkContext, endpoint.ContextNetworkID);
            },
            endpoint => Assert.Same(modeledReference, endpoint));
    }

    [Fact]
    public void GetEndpointReferencesUsesFirstMatchingHostEndpoint()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.AddContainer("container", "image")
            .WithEndpoint(name: "http", port: 17092, targetPort: 5000);
        builder.AddExecutable("non-host", "non-host.exe", ".")
            .WithAnnotation(new EndpointAnnotation(
                System.Net.Sockets.ProtocolType.Tcp,
                KnownNetworkIdentifiers.DefaultAspireContainerNetwork,
                name: "internal",
                port: 17092,
                targetPort: 5001));
        var firstHost = builder.AddExecutable("first-host", "first-host.exe", ".")
            .WithEndpoint(name: "first", port: 17092, targetPort: 5002);
        builder.AddExecutable("second-host", "second-host.exe", ".")
            .WithEndpoint(name: "second", port: 17092, targetPort: 5003);
        var context = new ExecutionConfigurationGathererContext();
        context.EnvironmentVariables["TARGET_URL"] = new HostUrl("http://localhost:17092/path");

        var endpoint = Assert.Single(context.GetEndpointReferences(
            new DistributedApplicationModel(builder.Resources),
            KnownNetworkIdentifiers.DefaultAspireContainerNetwork));

        Assert.Same(firstHost.Resource, endpoint.Resource);
        Assert.Equal("first", endpoint.EndpointName);
        Assert.Equal(KnownNetworkIdentifiers.DefaultAspireContainerNetwork, endpoint.ContextNetworkID);
    }

    #endregion

    #region EnvironmentVariablesExecutionConfigurationGatherer Tests

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_WithEnvironmentCallback_GathersEnvironmentVariables()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("test", "image")
            .WithEnvironment("KEY1", "value1")
            .WithEnvironment("KEY2", "value2")
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Equal(2, context.EnvironmentVariables.Count);
        Assert.Equal("value1", context.EnvironmentVariables["KEY1"]);
        Assert.Equal("value2", context.EnvironmentVariables["KEY2"]);
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_WithMultipleCallbacks_GathersAllVariables()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("test", "image")
            .WithEnvironment("KEY1", "value1")
            .WithEnvironment(ctx => ctx.EnvironmentVariables["KEY2"] = "value2")
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Equal(2, context.EnvironmentVariables.Count);
        Assert.Equal("value1", context.EnvironmentVariables["KEY1"]);
        Assert.Equal("value2", context.EnvironmentVariables["KEY2"]);
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_NoEnvironmentAnnotations_DoesNothing()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("test", "image").Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Empty(context.EnvironmentVariables);
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_AsyncCallback_ExecutesCorrectly()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("test", "image")
            .WithEnvironment(async ctx =>
            {
                await Task.Delay(1);
                ctx.EnvironmentVariables["ASYNC_KEY"] = "async-value";
            })
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        // Assert
        Assert.Single(context.EnvironmentVariables);
        Assert.Equal("async-value", context.EnvironmentVariables["ASYNC_KEY"]);
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_CachedCallbackValuesReachLaterCallbacks()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var calls = 0;
        var cachedCallback = new EnvironmentCallbackAnnotation(context =>
        {
            calls++;
            context.EnvironmentVariables["KEY1"] = "value1";
            context.EnvironmentVariables["KEY2"] = "value2";
        });
        var container = builder.AddContainer("test", "image").WithAnnotation(cachedCallback);
        await builder.BuildAsync();

        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();
        await gatherer.GatherAsync(new ExecutionConfigurationGathererContext(), container.Resource, NullLogger.Instance, builder.ExecutionContext);

        // The first callback's result is cached now, so only this callback runs.
        container.WithEnvironment(context =>
        {
            context.EnvironmentVariables["COPIED"] = context.EnvironmentVariables["KEY1"];
            context.EnvironmentVariables.Remove("KEY2");
        });
        var result = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(result, container.Resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.Equal(1, calls);
        Assert.Equal(new Dictionary<string, object>
        {
            ["KEY1"] = "value1",
            ["COPIED"] = "value1"
        }, result.EnvironmentVariables);

        // The later callback changed the shared dictionary, not the cached result that the next pass reuses.
        Assert.True(cachedCallback.AsCallbackAnnotation().TryGetCachedResult(container.Resource, out var cachedResult));
        Assert.Equal(new Dictionary<string, object>
        {
            ["KEY1"] = "value1",
            ["KEY2"] = "value2"
        }, await cachedResult!);
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_SharedCallbackDoesNotCopyAnotherResourcesVariables()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var shared = new EnvironmentCallbackAnnotation(context => context.EnvironmentVariables["FEATURE"] = "on");
        var first = builder.AddContainer("first", "image")
            .WithEnvironment("DB_PASSWORD", "first-secret")
            .WithAnnotation(shared);
        var second = builder.AddContainer("second", "image")
            .WithEnvironment("SECOND_ONLY", "second-value")
            .WithAnnotation(shared)
            .WithEnvironment(context => context.EnvironmentVariables["SEEN"] = string.Join(",", context.EnvironmentVariables.Keys.Order(StringComparer.Ordinal)));
        await builder.BuildAsync();

        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();
        var firstResult = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(firstResult, first.Resource, NullLogger.Instance, builder.ExecutionContext);
        var secondResult = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(secondResult, second.Resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.Equal(new Dictionary<string, object>
        {
            ["DB_PASSWORD"] = "first-secret",
            ["FEATURE"] = "on"
        }, firstResult.EnvironmentVariables);
        Assert.Equal(new Dictionary<string, object>
        {
            ["SECOND_ONLY"] = "second-value",
            ["FEATURE"] = "on",
            ["SEEN"] = "FEATURE,SECOND_ONLY"
        }, secondResult.EnvironmentVariables);
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_SharedCallbackIsCachedAndForgottenPerResource()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var calls = new List<string>();
        var shared = new EnvironmentCallbackAnnotation(context =>
        {
            calls.Add(context.Resource.Name);
            context.EnvironmentVariables["RESOURCE"] = context.Resource.Name;
        });
        var first = builder.AddContainer("first", "image").WithAnnotation(shared);
        var second = builder.AddContainer("second", "image").WithAnnotation(shared);
        await builder.BuildAsync();

        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();
        await gatherer.GatherAsync(new ExecutionConfigurationGathererContext(), first.Resource, NullLogger.Instance, builder.ExecutionContext);
        await gatherer.GatherAsync(new ExecutionConfigurationGathererContext(), second.Resource, NullLogger.Instance, builder.ExecutionContext);

        // Restarting the first resource forgets only its own result.
        shared.AsCallbackAnnotation().ForgetCachedResult(first.Resource);
        var secondResult = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(secondResult, second.Resource, NullLogger.Instance, builder.ExecutionContext);
        var firstResult = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(firstResult, first.Resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.Equal<string>(["first", "second", "first"], calls);
        Assert.Equal(new Dictionary<string, object> { ["RESOURCE"] = "first" }, firstResult.EnvironmentVariables);
        Assert.Equal(new Dictionary<string, object> { ["RESOURCE"] = "second" }, secondResult.EnvironmentVariables);
    }

    [Fact]
    public async Task EnvironmentCallbackAnnotation_EvaluateOnceAsyncWithoutResource_Throws()
    {
        var annotation = new EnvironmentCallbackAnnotation(context => context.EnvironmentVariables["KEY"] = "value");
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));

        await Assert.ThrowsAsync<InvalidOperationException>(() => annotation.AsCallbackAnnotation().EvaluateOnceAsync(context));
    }

    [Fact]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_CallbacksCachedByDependencyDiscoveryKeepEarlierValues()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var container = builder.AddContainer("test", "image")
            .WithEnvironment(context => context.EnvironmentVariables["KEY1"] = "value1");
        await builder.BuildAsync();

        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();
        await gatherer.GatherAsync(new ExecutionConfigurationGathererContext(), container.Resource, NullLogger.Instance, builder.ExecutionContext);

        // Dependency discovery for containers caches the results of the callbacks that it runs, here only the new one.
        container.WithEnvironment(context => context.EnvironmentVariables["KEY2"] = "value2");
        await container.Resource.GetResourceDependenciesAsync(
            builder.ExecutionContext,
            new ResourceDependencyDiscoveryOptions
            {
                DiscoveryMode = ResourceDependencyDiscoveryMode.DirectOnly,
                CacheAnnotationCallbackResults = true
            },
            TestContext.Current.CancellationToken);

        var result = new ExecutionConfigurationGathererContext();
        await gatherer.GatherAsync(result, container.Resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.Equal(new Dictionary<string, object>
        {
            ["KEY1"] = "value1",
            ["KEY2"] = "value2"
        }, result.EnvironmentVariables);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnvironmentVariablesExecutionConfigurationGatherer_CallbacksShareOneDictionary(bool cachedByDependencyDiscovery)
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        Dictionary<string, object>? captured = null;
        var container = builder.AddContainer("test", "image")
            .WithEnvironment(context => captured = context.EnvironmentVariables)
            .WithEnvironment("LATER", "later-value");
        await builder.BuildAsync();

        if (cachedByDependencyDiscovery)
        {
            await container.Resource.GetResourceDependenciesAsync(
                builder.ExecutionContext,
                new ResourceDependencyDiscoveryOptions
                {
                    DiscoveryMode = ResourceDependencyDiscoveryMode.DirectOnly,
                    CacheAnnotationCallbackResults = true
                },
                TestContext.Current.CancellationToken);
        }

        var result = new ExecutionConfigurationGathererContext();
        await new EnvironmentVariablesExecutionConfigurationGatherer().GatherAsync(result, container.Resource, NullLogger.Instance, builder.ExecutionContext);

        // A callback that keeps the dictionary, for example in a value provider, sees what later callbacks add.
        Assert.NotNull(captured);
        Assert.Equal(new Dictionary<string, object> { ["LATER"] = "later-value" }, captured);
        Assert.Equal(new Dictionary<string, object> { ["LATER"] = "later-value" }, result.EnvironmentVariables);
    }

    [Fact]
    public async Task ResolveAsync_FailingEnvironmentVariable_LogsErrorAndCollectsException()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var target = builder.AddContainer("api", "image")
            .WithEndpoint(name: "http", scheme: "http")
            .Resource;

        var consumer = builder.AddContainer("consumer", "image")
            .WithEnvironment("API_URL", new EndpointReference(target, "https"))
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();
        await gatherer.GatherAsync(context, consumer, NullLogger.Instance, builder.ExecutionContext);

        var fakeLogger = new FakeLogger();
        var result = await context.ResolveAsync(consumer, fakeLogger, builder.ExecutionContext);

        Assert.NotNull(result.Exception);
        var aggregate = Assert.IsType<AggregateException>(result.Exception);
        var inner = Assert.IsType<InvalidOperationException>(aggregate.InnerException);
        Assert.Contains("`https`", inner.Message);
        Assert.Contains("`api`", inner.Message);
        Assert.Contains("Available endpoints", inner.Message);

        var errorRecord = fakeLogger.Collector.GetSnapshot().FirstOrDefault(r => r.Level == LogLevel.Error);
        Assert.NotNull(errorRecord);
        Assert.Contains("API_URL", errorRecord.Message);
        Assert.Contains("consumer", errorRecord.Message);
        Assert.Same(inner, errorRecord.Exception);
    }

    [Fact]
    public async Task ResolveAsync_UnsetOptionalParameterEnvironmentVariable_OmitsEnvironmentVariable()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var optional = builder.AddParameter("optional")
            .AsOptional();
        var consumer = builder.AddContainer("consumer", "image")
            .WithEnvironment("OPTIONAL_VALUE", optional)
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new EnvironmentVariablesExecutionConfigurationGatherer();
        await gatherer.GatherAsync(context, consumer, NullLogger.Instance, builder.ExecutionContext);

        var result = await context.ResolveAsync(consumer, NullLogger.Instance, builder.ExecutionContext);

        Assert.Null(result.Exception);
        Assert.DoesNotContain(result.EnvironmentVariables, variable => variable.Key == "OPTIONAL_VALUE");
    }

    [Fact]
    public async Task ResolveAsync_SensitiveEnvironmentVariableWithoutServices_ResolvesValue()
    {
        var resource = new ContainerResource("consumer");
        var secret = new ParameterResource("secret", _ => "secret-value", secret: true);
        var context = new ExecutionConfigurationGathererContext();
        context.EnvironmentVariables["SECRET"] = ReferenceExpression.Create($"prefix {secret} suffix");

        var result = await context.ResolveAsync(
            resource,
            NullLogger.Instance,
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));

        Assert.Null(result.Exception);
        Assert.Collection(result.EnvironmentVariables, variable =>
        {
            Assert.Equal("SECRET", variable.Key);
            Assert.Equal("prefix secret-value suffix", variable.Value);
        });
    }

    [Fact]
    public async Task ResolveAsync_FailingArgument_LogsErrorAndCollectsException()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var target = builder.AddContainer("api", "image")
            .WithEndpoint(name: "http", scheme: "http")
            .Resource;

        var consumer = builder.AddContainer("consumer", "image")
            .WithArgs(ctx => ctx.Args.Add(new EndpointReference(target, "https")))
            .Resource;

        await builder.BuildAsync();

        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new ArgumentsExecutionConfigurationGatherer();
        await gatherer.GatherAsync(context, consumer, NullLogger.Instance, builder.ExecutionContext);

        var fakeLogger = new FakeLogger();
        var result = await context.ResolveAsync(consumer, fakeLogger, builder.ExecutionContext);

        Assert.NotNull(result.Exception);
        var aggregate = Assert.IsType<AggregateException>(result.Exception);
        var inner = Assert.IsType<InvalidOperationException>(aggregate.InnerException);
        Assert.Contains("`https`", inner.Message);

        var errorRecord = fakeLogger.Collector.GetSnapshot().FirstOrDefault(r => r.Level == LogLevel.Error);
        Assert.NotNull(errorRecord);
        Assert.Contains("consumer", errorRecord.Message);
        Assert.Same(inner, errorRecord.Exception);
    }

    #endregion

    #region CertificateTrustExecutionConfigurationGatherer Tests

    [Fact]
    public async Task CertificateTrustExecutionConfigurationGatherer_WithCertificateAuthorityCollection_SetsEnvironmentVariables()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Contains("SSL_CERT_DIR", context.EnvironmentVariables.Keys);
        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Equal(CertificateTrustScope.Append, metadata.Scope);
        Assert.NotEmpty(metadata.Certificates);
    }

    [Fact]
    public async Task CertificateTrustExecutionConfigurationGatherer_WithSystemScope_IncludesSystemCertificates()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustScope(CertificateTrustScope.System)
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Contains("SSL_CERT_FILE", context.EnvironmentVariables.Keys);
        Assert.Contains("SSL_CERT_DIR", context.EnvironmentVariables.Keys);
        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Equal(CertificateTrustScope.System, metadata.Scope);
        // System scope should include system root certificates
        Assert.True(metadata.Certificates.Count > 1);
    }

    [Fact]
    public async Task CertificateTrustExecutionConfigurationGatherer_WithOverrideScope_SetsCorrectEnvironmentVariables()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustScope(CertificateTrustScope.Override)
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Contains("SSL_CERT_FILE", context.EnvironmentVariables.Keys);
        Assert.Contains("SSL_CERT_DIR", context.EnvironmentVariables.Keys);
        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Equal(CertificateTrustScope.Override, metadata.Scope);
    }

    [Fact]
    public async Task CertificateTrustExecutionConfigurationGatherer_WithNoneScope_DoesNotSetEnvironmentVariables()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustScope(CertificateTrustScope.None)
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.DoesNotContain("SSL_CERT_FILE", context.EnvironmentVariables.Keys);
        Assert.DoesNotContain("SSL_CERT_DIR", context.EnvironmentVariables.Keys);
        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Equal(CertificateTrustScope.None, metadata.Scope);
    }

    [Fact]
    public async Task CertificateTrustExecutionConfigurationGatherer_NoCertificateAnnotation_DoesNothing()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("test", "image").Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.DoesNotContain("SSL_CERT_FILE", context.EnvironmentVariables.Keys);
        Assert.DoesNotContain("SSL_CERT_DIR", context.EnvironmentVariables.Keys);
    }

    [Fact]
    public async Task CertificateTrustExecutionConfigurationGatherer_WithAppendScope_DoesNotSetSSL_CERT_FILE()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustScope(CertificateTrustScope.Append)
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.DoesNotContain("SSL_CERT_FILE", context.EnvironmentVariables.Keys);
        Assert.Contains("SSL_CERT_DIR", context.EnvironmentVariables.Keys);
    }

    #endregion

    #region CreateCustomBundle Tests

    [Fact]
    public async Task CreateCustomBundle_RegistersBundleFactory()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustConfiguration(ctx =>
            {
                var bundlePath = ctx.CreateCustomBundle((certs, ct) =>
                    Task.FromResult(new byte[] { 1, 2, 3 }));
                ctx.EnvironmentVariables["CUSTOM_BUNDLE"] = bundlePath;
                return Task.CompletedTask;
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Single(metadata.CustomBundlesFactories);
    }

    [Fact]
    public async Task CreateCustomBundle_ReturnsReferenceExpressionWithBundlePath()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        ReferenceExpression? capturedBundlePath = null;
        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustConfiguration(ctx =>
            {
                capturedBundlePath = ctx.CreateCustomBundle((certs, ct) =>
                    Task.FromResult(new byte[] { 1, 2, 3 }));
                return Task.CompletedTask;
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        Assert.NotNull(capturedBundlePath);
        var resolvedPath = await capturedBundlePath.GetValueAsync(CancellationToken.None);
        Assert.NotNull(resolvedPath);
        Assert.Contains("/bundles/", resolvedPath);
        Assert.StartsWith("/etc/ssl/certs", resolvedPath);
    }

    [Fact]
    public async Task CreateCustomBundle_MultipleBundles_AllRegistered()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustConfiguration(ctx =>
            {
                var bundle1 = ctx.CreateCustomBundle((certs, ct) =>
                    Task.FromResult(new byte[] { 1 }));
                var bundle2 = ctx.CreateCustomBundle((certs, ct) =>
                    Task.FromResult(new byte[] { 2 }));
                ctx.EnvironmentVariables["BUNDLE1"] = bundle1;
                ctx.EnvironmentVariables["BUNDLE2"] = bundle2;
                return Task.CompletedTask;
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Equal(2, metadata.CustomBundlesFactories.Count);

        // Verify each factory has a distinct key
        var keys = metadata.CustomBundlesFactories.Keys.ToList();
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public async Task CreateCustomBundle_Pkcs12BundleFactory_ProducesValidPkcs12()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustConfiguration(ctx =>
            {
                var password = string.Empty;
                var bundlePath = ctx.CreateCustomBundle((certificates, ct) =>
                {
                    var pkcs12Builder = new Pkcs12Builder();
                    var safeContents = new Pkcs12SafeContents();

                    // Oracle/Java trust anchor bag attribute OID
                    var trustAnchorOid = new Oid("2.16.840.1.113894.746875.1.1");
                    var asnWriter = new AsnWriter(AsnEncodingRules.DER);
                    asnWriter.WriteObjectIdentifier("2.5.29.37.0");
                    var trustAnchorValue = asnWriter.Encode();

                    for (var i = 0; i < certificates.Count; i++)
                    {
                        using var publicCert = X509CertificateLoader.LoadCertificate(certificates[i].Export(X509ContentType.Cert));
                        var certBag = safeContents.AddCertificate(publicCert);
                        certBag.Attributes.Add(
                            new CryptographicAttributeObject(
                                trustAnchorOid,
                                new AsnEncodedDataCollection(new AsnEncodedData(trustAnchorOid, trustAnchorValue))));
                    }

                    pkcs12Builder.AddSafeContentsUnencrypted(safeContents);
                    pkcs12Builder.SealWithMac(password, HashAlgorithmName.SHA256, iterationCount: 2048);

                    return Task.FromResult(pkcs12Builder.Encode());
                });
                ctx.EnvironmentVariables["JAVAX_NET_SSL_TRUSTSTORE"] = bundlePath;
                ctx.EnvironmentVariables["JAVAX_NET_SSL_TRUSTSTOREPASSWORD"] = password;
                return Task.CompletedTask;
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        Assert.Single(metadata.CustomBundlesFactories);

        // Invoke the stored factory and validate the PKCS#12 output
        var factory = metadata.CustomBundlesFactories.Values.Single();
        var pkcs12Bytes = await factory(metadata.Certificates, CancellationToken.None);
        Assert.NotEmpty(pkcs12Bytes);

        var loaded = X509CertificateLoader.LoadPkcs12Collection(pkcs12Bytes, string.Empty, X509KeyStorageFlags.DefaultKeySet);
        Assert.Single(loaded);
        Assert.Equal(cert.Thumbprint, loaded[0].Thumbprint);
        Assert.False(loaded[0].HasPrivateKey);

        // Verify the PKCS#12 contains Java trust anchor attributes
        var info = Pkcs12Info.Decode(pkcs12Bytes, out _, skipCopy: true);
        var bagsWithTrustAnchor = 0;
        foreach (var safeContents in info.AuthenticatedSafe)
        {
            foreach (var bag in safeContents.GetBags())
            {
                foreach (CryptographicAttributeObject attr in bag.Attributes)
                {
                    if (attr.Oid.Value == "2.16.840.1.113894.746875.1.1")
                    {
                        Assert.Single(attr.Values);
                        var reader = new AsnReader(attr.Values[0].RawData, AsnEncodingRules.DER);
                        Assert.Equal("2.5.29.37.0", reader.ReadObjectIdentifier());
                        Assert.False(reader.HasData);
                        bagsWithTrustAnchor++;
                        break;
                    }
                }
            }
        }
        Assert.Equal(1, bagsWithTrustAnchor);
    }

    [Fact]
    public async Task CreateCustomBundle_FactoryReceivesCertificatesAndCancellationToken()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificate();
        var caCollection = builder.AddCertificateAuthorityCollection("test-ca").WithCertificate(cert);

        var resource = builder.AddContainer("test", "image")
            .WithCertificateAuthorityCollection(caCollection)
            .WithCertificateTrustConfiguration(ctx =>
            {
                ctx.CreateCustomBundle((certs, ct) =>
                    Task.FromResult(Array.Empty<byte>()));
                return Task.CompletedTask;
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateCertificateTrustConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new CertificateTrustExecutionConfigurationGatherer(configContextFactory);

        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        var metadata = context.AdditionalConfigurationData.OfType<CertificateTrustExecutionConfigurationData>().Single();
        var factory = metadata.CustomBundlesFactories.Values.Single();

        // Invoke the factory with the certificates from the metadata and verify it receives them
        using var cts = new CancellationTokenSource();
        var result = await factory(metadata.Certificates, cts.Token);
        Assert.NotNull(result);
        Assert.Single(metadata.Certificates);
        Assert.Equal(cert.Thumbprint, metadata.Certificates[0].Thumbprint);
    }

    #endregion

    #region HttpsCertificateExecutionConfigurationGatherer Tests

    [Fact]
    public async Task HttpsCertificateExecutionConfigurationGatherer_WithCertificate_ConfiguresMetadata()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificateWithPrivateKey();

        var resource = builder.AddContainer("test", "image")
            .WithAnnotation(new HttpsCertificateAnnotation { Certificate = cert })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateHttpsCertificateConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new HttpsCertificateExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        // Assert
        var metadata = context.AdditionalConfigurationData.OfType<HttpsCertificateExecutionConfigurationData>().Single();
        Assert.Equal(cert, metadata.Certificate);
        Assert.NotNull(metadata.KeyPathReference);
        Assert.NotNull(metadata.CertificateWithKeyPathReference);
        Assert.NotNull(metadata.PfxPathReference);
    }

    [Fact]
    public async Task HttpsCertificateExecutionConfigurationGatherer_WithPassword_StoresPassword()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["Parameters:password"] = "test-password";
        var cert = CreateTestCertificateWithPrivateKey();
        var password = builder.AddParameter("password", secret: true);

        var resource = builder.AddContainer("test", "image")
            .WithAnnotation(new HttpsCertificateAnnotation
            {
                Certificate = cert,
                Password = password.Resource
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateHttpsCertificateConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new HttpsCertificateExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        var metadata = context.AdditionalConfigurationData.OfType<HttpsCertificateExecutionConfigurationData>().Single();
        Assert.NotNull(metadata.Password);
    }

    [Fact]
    public async Task HttpsCertificateExecutionConfigurationGatherer_WithUseDeveloperCertificate_UsesDeveloperCert()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();

        // Configure developer certificate service
        var devCert = CreateTestCertificate();
        builder.Services.AddSingleton<IDeveloperCertificateService>(new TestDeveloperCertificateService(devCert));

        var resource = builder.AddContainer("test", "image")
            .WithAnnotation(new HttpsCertificateAnnotation
            {
                UseDeveloperCertificate = true
            })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateHttpsCertificateConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new HttpsCertificateExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        var metadata = context.AdditionalConfigurationData.OfType<HttpsCertificateExecutionConfigurationData>().Single();
        Assert.Equal(devCert, metadata.Certificate);
    }

    [Fact]
    public async Task HttpsCertificateExecutionConfigurationGatherer_NoCertificateAnnotation_DoesNothing()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("test", "image").Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateHttpsCertificateConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new HttpsCertificateExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        Assert.Empty(context.AdditionalConfigurationData.OfType<HttpsCertificateExecutionConfigurationData>());
    }

    [Fact]
    public async Task HttpsCertificateExecutionConfigurationGatherer_TracksReferenceUsage()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificateWithPrivateKey();

        var resource = builder.AddContainer("test", "image")
            .WithAnnotation(new HttpsCertificateAnnotation { Certificate = cert })
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateHttpsCertificateConfigurationContextFactory();
        var context = new ExecutionConfigurationGathererContext();
        var gatherer = new HttpsCertificateExecutionConfigurationGatherer(configContextFactory);

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);
        // Assert
        var metadata = context.AdditionalConfigurationData.OfType<HttpsCertificateExecutionConfigurationData>().Single();

        // Initially, references should not be resolved
        Assert.False(metadata.IsKeyPathReferenced);
        Assert.False(metadata.IsCertificateWithKeyPathReferenced);
        Assert.False(metadata.IsPfxPathReferenced);

        // Accessing the references should mark them as resolved
        _ = await metadata.KeyPathReference.GetValueAsync(CancellationToken.None);
        Assert.True(metadata.IsKeyPathReferenced);

        _ = await metadata.CertificateWithKeyPathReference.GetValueAsync(CancellationToken.None);
        Assert.True(metadata.IsCertificateWithKeyPathReferenced);

        _ = await metadata.PfxPathReference.GetValueAsync(CancellationToken.None);
        Assert.True(metadata.IsPfxPathReferenced);
    }

    [Fact]
    public async Task HttpsCertificateExecutionConfigurationGatherer_WithCallback_ExecutesCallback()
    {
        // Arrange
        using var builder = TestDistributedApplicationBuilder.Create();
        var cert = CreateTestCertificateWithPrivateKey();
        var callbackExecuted = false;

        var resource = builder.AddContainer("test", "image")
            .WithAnnotation(new HttpsCertificateAnnotation { Certificate = cert })
            .WithAnnotation(new HttpsCertificateConfigurationCallbackAnnotation(ctx =>
            {
                callbackExecuted = true;
                return Task.CompletedTask;
            }))
            .Resource;

        await builder.BuildAsync();

        var configContextFactory = CreateHttpsCertificateConfigurationContextFactory();
        var gatherer = new HttpsCertificateExecutionConfigurationGatherer(configContextFactory);
        var context = new ExecutionConfigurationGathererContext();

        // Act
        await gatherer.GatherAsync(context, resource, NullLogger.Instance, builder.ExecutionContext);

        // Assert
        Assert.True(callbackExecuted);
    }

    #endregion

    private static X509Certificate2 CreateTestCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=test"),
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        // Use Create() instead of CreateSelfSigned() to produce a public-only certificate
        // that doesn't touch the macOS keychain (avoids AppleCommonCryptoCryptographicException).
        var serialNumber = new byte[16];
        RandomNumberGenerator.Fill(serialNumber);
        var generator = X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1);

        return request.Create(
            request.SubjectName,
            generator,
            DateTimeOffset.Now,
            DateTimeOffset.Now.AddYears(1),
            serialNumber);
    }

    private static X509Certificate2 CreateTestCertificateWithPrivateKey()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=test"),
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(DateTimeOffset.Now, DateTimeOffset.Now.AddYears(1));
    }

    private static Func<CertificateTrustScope, CertificateTrustExecutionConfigurationContext> CreateCertificateTrustConfigurationContextFactory()
    {
        return scope => new CertificateTrustExecutionConfigurationContext
        {
            CertificateBundlePath = ReferenceExpression.Create($"/etc/ssl/certs/ca-bundle.crt"),
            CertificateDirectoriesPath = ReferenceExpression.Create($"/etc/ssl/certs"),
            RootCertificatesPath = "/etc/ssl/certs",
            IsContainer = true,
        };
    }

    private static Func<X509Certificate2, HttpsCertificateExecutionConfigurationContext> CreateHttpsCertificateConfigurationContextFactory()
    {
        return cert => new HttpsCertificateExecutionConfigurationContext
        {
            CertificatePath = ReferenceExpression.Create($"/etc/ssl/certs/server.crt"),
            KeyPath = ReferenceExpression.Create($"/etc/ssl/private/server.key"),
            CertificateWithKeyPath = ReferenceExpression.Create($"/etc/ssl/certs/server.pem"),
            PfxPath = ReferenceExpression.Create($"/etc/ssl/certs/server.pfx")
        };
    }

    private sealed class TestDeveloperCertificateService : IDeveloperCertificateService
    {
        private readonly X509Certificate2? _certificate;

        public TestDeveloperCertificateService(X509Certificate2? certificate = null)
        {
            _certificate = certificate;
        }

        public ImmutableList<X509Certificate2> Certificates =>
            _certificate != null ? [_certificate] : ImmutableList<X509Certificate2>.Empty;

        public bool SupportsContainerTrust => true;

        public bool TrustCertificate => true;

        public bool UseForHttps => true;
    }
}
