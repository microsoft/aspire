// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.Tests.Utils;
using Aspire.Hosting.UserSecrets;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Aspire.Hosting.Tests;

public class PersistentContainerWarningTests(ITestOutputHelper testOutputHelper)
{
    [Fact]
    public async Task PersistentContainerWithoutUserSecrets_LogsWarning()
    {
        var testSink = new TestSink();

        var services = new ServiceCollection();
        services.AddSingleton<IUserSecretsManager>(NoopUserSecretsManager.Instance);
        services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));
        services.AddLogging(logging => logging.AddXunit(testOutputHelper));
        var serviceProvider = services.BuildServiceProvider();

        var resources = new ResourceCollection();
        var container = new ContainerResource("my-container");
        container.Annotations.Add(new PersistenceAnnotation { Mode = PersistenceMode.Persistent });
        resources.Add(container);

        var model = new DistributedApplicationModel(resources);
        var beforeStartEvent = new BeforeStartEvent(serviceProvider, model);

        await BuiltInDistributedApplicationEventSubscriptionHandlers.WarnPersistentContainersWithoutUserSecrets(beforeStartEvent, CancellationToken.None);

        var warning = Assert.Single(testSink.Writes, w => w.LogLevel == LogLevel.Warning);
        Assert.Contains("aspire secret set", warning.Message);
        var state = Assert.IsAssignableFrom<IReadOnlyList<KeyValuePair<string, object?>>>(warning.State);
        Assert.Equal("my-container", state.Single(property => property.Key == "0").Value);
    }

    [Fact]
    public async Task PersistentContainerWithUserSecrets_DoesNotLogWarning()
    {
        var testSink = new TestSink();

        var services = new ServiceCollection();
        services.AddSingleton<IUserSecretsManager>(new MockUserSecretsManager());
        services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));
        services.AddLogging(logging => logging.AddXunit(testOutputHelper));
        var serviceProvider = services.BuildServiceProvider();

        var resources = new ResourceCollection();
        var container = new ContainerResource("my-container");
        container.Annotations.Add(new PersistenceAnnotation { Mode = PersistenceMode.Persistent });
        resources.Add(container);

        var model = new DistributedApplicationModel(resources);
        var beforeStartEvent = new BeforeStartEvent(serviceProvider, model);

        await BuiltInDistributedApplicationEventSubscriptionHandlers.WarnPersistentContainersWithoutUserSecrets(beforeStartEvent, CancellationToken.None);

        Assert.DoesNotContain(testSink.Writes, w => w.LogLevel == LogLevel.Warning);
    }

    [Fact]
    public async Task SessionContainerWithoutUserSecrets_DoesNotLogWarning()
    {
        var testSink = new TestSink();

        var services = new ServiceCollection();
        services.AddSingleton<IUserSecretsManager>(NoopUserSecretsManager.Instance);
        services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));
        services.AddLogging(logging => logging.AddXunit(testOutputHelper));
        var serviceProvider = services.BuildServiceProvider();

        var resources = new ResourceCollection();
        resources.Add(new ContainerResource("my-container"));

        var model = new DistributedApplicationModel(resources);
        var beforeStartEvent = new BeforeStartEvent(serviceProvider, model);

        await BuiltInDistributedApplicationEventSubscriptionHandlers.WarnPersistentContainersWithoutUserSecrets(beforeStartEvent, CancellationToken.None);

        Assert.DoesNotContain(testSink.Writes, w => w.LogLevel == LogLevel.Warning);
    }

    [Fact]
    public async Task PersistentProjectedContainerWithoutUserSecrets_LogsWarning()
    {
        var testSink = new TestSink();
        var services = new ServiceCollection();
        services.AddSingleton<IUserSecretsManager>(NoopUserSecretsManager.Instance);
        services.AddLogging(logging => logging.AddProvider(new TestLoggerProvider(testSink)));
        services.AddLogging(logging => logging.AddXunit(testOutputHelper));
        using var serviceProvider = services.BuildServiceProvider();
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Run);
        var executable = builder.AddExecutable("worker", "worker", ".")
            .WithContainerProjection(DistributedApplicationOperation.Run, _ => { })
            .WithPersistentLifetime();
        var model = new DistributedApplicationModel(builder.Resources);
        var beforeStartEvent = new BeforeStartEvent(serviceProvider, model);

        await BuiltInDistributedApplicationEventSubscriptionHandlers.WarnPersistentContainersWithoutUserSecrets(
            beforeStartEvent,
            CancellationToken.None);

        Assert.Contains(
            testSink.Writes,
            write => write.LogLevel == LogLevel.Warning && write.Message?.Contains(executable.Resource.Name) == true);
    }
}
