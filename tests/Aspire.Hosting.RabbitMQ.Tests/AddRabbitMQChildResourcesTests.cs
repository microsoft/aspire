// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.RabbitMQ.Tests;

public class AddRabbitMQChildResourcesTests
{
    [Fact]
    public void AddVirtualHost_CreatesResourceAndAddsToParent()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        var vhost = server.AddVirtualHost("myvhost");

        Assert.Single(server.Resource.VirtualHosts);
        Assert.Equal(vhost.Resource, server.Resource.VirtualHosts[0]);
        Assert.Equal("myvhost", vhost.Resource.Name);
        Assert.Equal("myvhost", vhost.Resource.VirtualHostName);
        Assert.Equal(server.Resource, vhost.Resource.Parent);
    }

    [Fact]
    public void AddVirtualHost_WithCustomName_CreatesResourceAndAddsToParent()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        var vhost = server.AddVirtualHost("myvhost", "custom-vhost");

        Assert.Single(server.Resource.VirtualHosts);
        Assert.Equal(vhost.Resource, server.Resource.VirtualHosts[0]);
        Assert.Equal("myvhost", vhost.Resource.Name);
        Assert.Equal("custom-vhost", vhost.Resource.VirtualHostName);
        Assert.Equal(server.Resource, vhost.Resource.Parent);
    }

    [Fact]
    public void AddVirtualHost_NonDefault_EnablesManagementPlugin()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        server.AddVirtualHost("myvhost");

        var endpoints = server.Resource.Annotations.OfType<EndpointAnnotation>();
        Assert.Contains(endpoints, e => e.Name == RabbitMQServerResource.ManagementEndpointName);
    }

    [Fact]
    public void AddVirtualHost_Default_DoesNotEnableManagementPlugin()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        server.AddVirtualHost("default", "/");

        var endpoints = server.Resource.Annotations.OfType<EndpointAnnotation>();
        Assert.DoesNotContain(endpoints, e => e.Name == RabbitMQServerResource.ManagementEndpointName);
    }

    [Fact]
    public void TopologyResources_WithCustomImageRegistry_EnableManagementWithoutChangingImage()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit").WithImageRegistry("myacr.azurecr.io");
        var originalTag = server.Resource.Annotations.OfType<ContainerImageAnnotation>().Single().Tag;

        var vhost = server.AddVirtualHost("orders");
        vhost.AddPolicy("ttl", ".*");
        vhost.AddShovel("shovel", vhost.AddQueue("source"), vhost.AddQueue("destination"));

        var image = server.Resource.Annotations.OfType<ContainerImageAnnotation>().Single();
        Assert.Equal("myacr.azurecr.io", image.Registry);
        Assert.Equal(originalTag, image.Tag);
        Assert.Single(server.Resource.Annotations.OfType<EndpointAnnotation>(), e => e.Name == RabbitMQServerResource.ManagementEndpointName);
        Assert.Contains(RabbitMQPlugin.Management.ToPluginName(), server.Resource.EnabledPlugins);
        Assert.Contains(RabbitMQPlugin.Shovel.ToPluginName(), server.Resource.EnabledPlugins);
    }

    [Fact]
    public void AddVirtualHost_WithCustomImage_EnablesManagementWithoutChangingImage()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit").WithImage("myorg/rabbitmq-custom", "1.0");

        server.AddVirtualHost("orders");

        var image = server.Resource.Annotations.OfType<ContainerImageAnnotation>().Single();
        Assert.Equal("myorg/rabbitmq-custom", image.Image);
        Assert.Equal("1.0", image.Tag);
        Assert.Single(server.Resource.Annotations.OfType<EndpointAnnotation>(), e => e.Name == RabbitMQServerResource.ManagementEndpointName);
        Assert.Equal(RabbitMQPlugin.Management.ToPluginName(), Assert.Single(server.Resource.EnabledPlugins));
        Assert.Throws<DistributedApplicationException>(() => server.WithManagementPlugin());
    }

    [Fact]
    public void GetOrAddDefaultVirtualHost_IsIdempotent()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        var vhost1 = server.GetOrAddDefaultVirtualHost();
        var vhost2 = server.GetOrAddDefaultVirtualHost();

        Assert.Same(vhost1.Resource, vhost2.Resource);
        Assert.Single(server.Resource.VirtualHosts);
        Assert.Equal("/", vhost1.Resource.VirtualHostName);
    }

    [Fact]
    public void AddQueue_OnVirtualHost_CreatesResourceAndAddsToParent()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");

        var queue = vhost.AddQueue("myqueue");

        Assert.Single(vhost.Resource.Queues);
        Assert.Equal(queue.Resource, vhost.Resource.Queues[0]);
        Assert.Equal("myqueue", queue.Resource.Name);
        Assert.Equal("myqueue", queue.Resource.QueueName);
        Assert.Equal(vhost.Resource, queue.Resource.VirtualHost);
        Assert.Equal(RabbitMQQueueType.Classic, queue.Resource.QueueType);
    }

    [Fact]
    public void AddQueue_OnServer_CreatesDefaultVirtualHostAndAddsQueue()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        var queue = server.AddQueue("myqueue");

        Assert.Single(server.Resource.VirtualHosts);
        var vhost = server.Resource.VirtualHosts[0];
        Assert.Equal("/", vhost.VirtualHostName);

        Assert.Single(vhost.Queues);
        Assert.Equal(queue.Resource, vhost.Queues[0]);
    }

    [Fact]
    public void AddExchange_OnVirtualHost_CreatesResourceAndAddsToParent()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");

        var exchange = vhost.AddExchange("myexchange");

        Assert.Single(vhost.Resource.Exchanges);
        Assert.Equal(exchange.Resource, vhost.Resource.Exchanges[0]);
        Assert.Equal("myexchange", exchange.Resource.Name);
        Assert.Equal("myexchange", exchange.Resource.ExchangeName);
        Assert.Equal(vhost.Resource, exchange.Resource.VirtualHost);
        Assert.Equal(RabbitMQExchangeType.Direct, exchange.Resource.ExchangeType);
    }

    [Fact]
    public void AddExchange_OnServer_CreatesDefaultVirtualHostAndAddsExchange()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");

        var exchange = server.AddExchange("myexchange");

        Assert.Single(server.Resource.VirtualHosts);
        var vhost = server.Resource.VirtualHosts[0];
        Assert.Equal("/", vhost.VirtualHostName);

        Assert.Single(vhost.Exchanges);
        Assert.Equal(exchange.Resource, vhost.Exchanges[0]);
    }

    [Fact]
    public void WithBinding_AddsBindingToExchange()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");
        var exchange = vhost.AddExchange("myexchange");
        var queue = vhost.AddQueue("myqueue");

        exchange.WithBinding(queue, "myroutingkey");

        Assert.Single(exchange.Resource.Bindings);
        var binding = exchange.Resource.Bindings[0];
        Assert.Equal(queue.Resource, binding.Destination);
        Assert.Equal("myroutingkey", binding.RoutingKey);
    }

    [Fact]
    public void WithBinding_CrossVirtualHost_ThrowsException()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost1 = server.AddVirtualHost("vhost1");
        var vhost2 = server.AddVirtualHost("vhost2");
        var exchange = vhost1.AddExchange("myexchange");
        var queue = vhost2.AddQueue("myqueue");

        var ex = Assert.Throws<DistributedApplicationException>(() => exchange.WithBinding(queue, "myroutingkey"));
        Assert.Contains("different virtual hosts", ex.Message);
    }

    [Fact]
    public void AddShovel_OnVirtualHost_CreatesResourceAndAddsToParent()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost1 = server.AddVirtualHost("vhost1");
        var vhost2 = server.AddVirtualHost("vhost2");
        var queue1 = vhost1.AddQueue("queue1");
        var queue2 = vhost2.AddQueue("queue2");

        var shovel = vhost1.AddShovel("myshovel", queue1, queue2);

        Assert.Single(vhost1.Resource.Shovels);
        Assert.Equal(shovel.Resource, vhost1.Resource.Shovels[0]);
        Assert.Equal("myshovel", shovel.Resource.Name);
        Assert.Equal("myshovel", shovel.Resource.ShovelName);
        Assert.Equal(vhost1.Resource, shovel.Resource.Parent);
        Assert.Equal(queue1.Resource, shovel.Resource.Source);
        Assert.Equal(queue2.Resource, shovel.Resource.Destination);
    }

    [Fact]
    public void AddShovel_SourceInDifferentVirtualHostOnSameServer_Succeeds()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost1 = server.AddVirtualHost("vhost1");
        var vhost2 = server.AddVirtualHost("vhost2");
        var queue1 = vhost1.AddQueue("queue1");
        var queue2 = vhost2.AddQueue("queue2");

        // Cross-vhost shovels on the same broker are allowed
        var shovel = vhost2.AddShovel("myshovel", queue1, queue2);
        Assert.NotNull(shovel);
        Assert.Single(vhost2.Resource.Shovels);
    }

    [Fact]
    public void AddShovel_SourceOnDifferentServer_ThrowsException()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server1 = builder.AddRabbitMQ("rabbit1");
        var server2 = builder.AddRabbitMQ("rabbit2");
        var vhost1 = server1.AddVirtualHost("vhost1");
        var vhost2 = server2.AddVirtualHost("vhost2");
        var queue1 = vhost1.AddQueue("queue1");
        var queue2 = vhost2.AddQueue("queue2");

        var ex = Assert.Throws<DistributedApplicationException>(() => vhost2.AddShovel("myshovel", queue1, queue2));
        Assert.Contains("different RabbitMQ server", ex.Message);
    }

    [Fact]
    public void AddShovel_EnablesRequiredPlugins()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var queue1 = server.AddQueue("queue1");
        var queue2 = server.AddQueue("queue2");

        server.AddShovel("myshovel", queue1, queue2);

        var endpoints = server.Resource.Annotations.OfType<EndpointAnnotation>();
        Assert.Contains(endpoints, e => e.Name == RabbitMQServerResource.ManagementEndpointName);

        Assert.Contains("rabbitmq_shovel", server.Resource.EnabledPlugins);
        Assert.Contains("rabbitmq_shovel_management", server.Resource.EnabledPlugins);
    }

    [Fact]
    public async Task ConnectionStringExpressions_AreCorrect()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit")
            .WithEndpoint(RabbitMQServerResource.PrimaryEndpointName, e => e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 5672));
        var vhost = server.AddVirtualHost("myvhost");
        var queue = vhost.AddQueue("myqueue");
        var exchange = vhost.AddExchange("myexchange");

        var serverCs = await server.Resource.ConnectionStringExpression.GetValueAsync(default);
        var vhostCs = await vhost.Resource.ConnectionStringExpression.GetValueAsync(default);
        var queueCs = await queue.Resource.ConnectionStringExpression.GetValueAsync(default);
        var exchangeCs = await exchange.Resource.ConnectionStringExpression.GetValueAsync(default);

        Assert.StartsWith("amqp://", serverCs);
        Assert.Equal($"{serverCs}/myvhost", vhostCs);
        Assert.Equal(vhostCs, queueCs);
        Assert.Equal(vhostCs, exchangeCs);
    }

    [Fact]
    public void AddQueue_DuplicateQueueName_ThrowsException()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");
        vhost.AddQueue("myqueue");

        var ex = Assert.Throws<DistributedApplicationException>(() => vhost.AddQueue("myqueue2", "myqueue"));
        Assert.Contains("myqueue", ex.Message);
    }

    [Fact]
    public void AddExchange_DuplicateExchangeName_ThrowsException()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");
        vhost.AddExchange("myexchange");

        var ex = Assert.Throws<DistributedApplicationException>(() => vhost.AddExchange("myexchange2", exchangeName: "myexchange"));
        Assert.Contains("myexchange", ex.Message);
    }

    [Fact]
    public void AddShovel_DuplicateShovelName_ThrowsException()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");
        var queue1 = vhost.AddQueue("queue1");
        var queue2 = vhost.AddQueue("queue2");
        vhost.AddShovel("myshovel", queue1, queue2);

        var ex = Assert.Throws<DistributedApplicationException>(() => vhost.AddShovel("myshovel", queue1, queue2));
        Assert.Contains("myshovel", ex.Message);
    }

    [Fact]
    public void AddShovel_WithCustomShovelName_UsesWireName()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");
        var queue1 = vhost.AddQueue("queue1");
        var queue2 = vhost.AddQueue("queue2");

        var shovel = vhost.AddShovel("myshovel", queue1, queue2, shovelName: "custom-shovel");

        Assert.Equal("myshovel", shovel.Resource.Name);
        Assert.Equal("custom-shovel", shovel.Resource.ShovelName);
    }

    [Fact]
    public void WithProperties_Queue_SetsArguments()
    {
        var builder = DistributedApplication.CreateBuilder();
        var server = builder.AddRabbitMQ("rabbit");
        var vhost = server.AddVirtualHost("myvhost");

        var queue = vhost.AddQueue("myqueue")
            .WithQueueArguments(a =>
            {
                a.MessageTtl = TimeSpan.FromMilliseconds(60_000);
                a.MaxLength = 1000;
            });

        Assert.Equal(TimeSpan.FromMilliseconds(60_000), queue.Resource.QueueArguments.MessageTtl);
        Assert.Equal(1000, queue.Resource.QueueArguments.MaxLength);
    }

    [Fact]
    public void FlattenInto_NormalizesJsonElementAdditionalArguments()
    {
        // Polyglot AppHosts write AdditionalArguments back via System.Text.Json, which materializes values as JsonElement.
        using var document = JsonDocument.Parse("""{"x-overflow":"reject-publish","x-max-priority":10,"x-ratio":0.5,"x-flag":true,"x-list":[1,"a"],"x-map":{"k":"v"},"x-none":null}""");
        var queueArguments = new RabbitMQQueueArguments();
        var exchangeArguments = new RabbitMQExchangeArguments();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            queueArguments.AdditionalArguments[property.Name] = property.Value;
            exchangeArguments.AdditionalArguments[property.Name] = property.Value;
        }

        var queueTarget = new Dictionary<string, object?>();
        queueArguments.FlattenInto(queueTarget, "Queue 'q'");
        var exchangeTarget = new Dictionary<string, object?>();
        exchangeArguments.FlattenInto(exchangeTarget, "Exchange 'e'");

        foreach (var target in new[] { queueTarget, exchangeTarget })
        {
            Assert.Equal("reject-publish", target["x-overflow"]);
            Assert.Equal(10L, target["x-max-priority"]);
            Assert.Equal(0.5d, target["x-ratio"]);
            Assert.True(Assert.IsType<bool>(target["x-flag"]));
            Assert.Equal(new List<object?> { 1L, "a" }, Assert.IsType<List<object?>>(target["x-list"]));
            Assert.Equal("v", Assert.IsType<Dictionary<string, object?>>(target["x-map"])["k"]);
            Assert.Null(target["x-none"]);
        }
    }
}
