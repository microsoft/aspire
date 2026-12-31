// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Orleans.Tests;

public class OrleansAdoNetInvariantTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithOrleansAdoNetInvariantSetsInvariantRegardlessOfProviderTypeCallOrder(bool setProviderTypeLast)
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var provider = builder.AddResource(new TestProviderResource("provider")
        {
            ConnectionString = "connectionString"
        });

        if (setProviderTypeLast)
        {
            provider.WithOrleansAdoNetInvariant("Npgsql").WithOrleansProviderType("AdoNet");
        }
        else
        {
            provider.WithOrleansProviderType("AdoNet").WithOrleansAdoNetInvariant("Npgsql");
        }

        var orleans = builder.AddOrleans("orleans")
            .WithClustering(provider);

        var silo = builder.AddContainer("silo", "image")
            .WithReference(orleans);

        var config = await TestUtils.GetEnvironmentVariablesAsync(silo.Resource, builder);

        Assert.Equal("Npgsql", config["Orleans__Clustering__Invariant"]);
        Assert.Equal("AdoNet", config["Orleans__Clustering__ProviderType"]);
    }

    [Fact]
    public async Task WithOrleansAdoNetInvariantReplacesPreviousInvariant()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var provider = builder.AddResource(new TestProviderResource("provider")
        {
            ConnectionString = "connectionString"
        })
            .WithOrleansAdoNetInvariant("Npgsql")
            .WithOrleansAdoNetInvariant("Microsoft.Data.SqlClient");

        var orleans = builder.AddOrleans("orleans")
            .WithClustering(provider);

        var silo = builder.AddContainer("silo", "image")
            .WithReference(orleans);

        var config = await TestUtils.GetEnvironmentVariablesAsync(silo.Resource, builder);

        Assert.Equal("Microsoft.Data.SqlClient", config["Orleans__Clustering__Invariant"]);
    }

    [Fact]
    public void WithOrleansAdoNetInvariantShouldThrowWhenBuilderIsNull()
    {
        IResourceBuilder<TestProviderResource> builder = null!;

        var action = () => builder.WithOrleansAdoNetInvariant("Npgsql");

        var exception = Assert.Throws<ArgumentNullException>(action);
        Assert.Equal(nameof(builder), exception.ParamName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void WithOrleansAdoNetInvariantShouldThrowWhenInvariantIsNullOrWhiteSpace(string? invariant)
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var provider = builder.AddResource(new TestProviderResource("provider")
        {
            ConnectionString = "connectionString"
        });

        var action = () => provider.WithOrleansAdoNetInvariant(invariant!);

        var exception = invariant is null
            ? Assert.Throws<ArgumentNullException>(action)
            : Assert.Throws<ArgumentException>(action);

        Assert.Equal(nameof(invariant), exception.ParamName);
    }

    [Fact]
    public async Task AdoNetProviderUsesConnectionNameInsteadOfServiceKey()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var provider = builder.AddResource(new TestProviderResource("provider")
        {
            ConnectionString = "connectionString"
        })
            .WithOrleansAdoNetInvariant("Npgsql");

        var orleans = builder.AddOrleans("orleans")
            .WithClustering(provider);

        var silo = builder.AddContainer("silo", "image")
            .WithReference(orleans);

        var config = await TestUtils.GetEnvironmentVariablesAsync(silo.Resource, builder);

        Assert.Equal("AdoNet", config["Orleans__Clustering__ProviderType"]);
        Assert.Equal("provider", config["Orleans__Clustering__ConnectionName"]);
        Assert.False(config.ContainsKey("Orleans__Clustering__ServiceKey"));
    }

    [Fact]
    public async Task AdoNetProviderWritesInvariant()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var provider = builder.AddResource(new TestProviderResource("provider")
        {
            ConnectionString = "connectionString"
        })
            .WithOrleansAdoNetInvariant("Npgsql");

        var orleans = builder.AddOrleans("orleans")
            .WithClustering(provider);

        var silo = builder.AddContainer("silo", "image")
            .WithReference(orleans);

        var config = await TestUtils.GetEnvironmentVariablesAsync(silo.Resource, builder);

        Assert.Equal("Npgsql", config["Orleans__Clustering__Invariant"]);
    }

    [Fact]
    public async Task AdoNetProviderWithoutInvariantAllowsApplicationConfiguration()
    {
        using var builder = TestDistributedApplicationBuilder.Create();

        var provider = builder.AddResource(new TestProviderResource("provider")
        {
            ConnectionString = "connectionString"
        })
            .WithOrleansProviderType("AdoNet");

        var orleans = builder.AddOrleans("orleans")
            .WithClustering(provider);

        var silo = builder.AddContainer("silo", "image")
            .WithReference(orleans);

        var config = await TestUtils.GetEnvironmentVariablesAsync(silo.Resource, builder);

        Assert.Equal("AdoNet", config["Orleans__Clustering__ProviderType"]);
        Assert.Equal("provider", config["Orleans__Clustering__ConnectionName"]);
        Assert.False(config.ContainsKey("Orleans__Clustering__Invariant"));
    }

    [Fact]
    public async Task AdoNetProviderWithCustomEnvironmentVariableAlsoSuppliesOrleansConnectionString()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        builder.Configuration["ConnectionStrings:db"] = "connectionString";

        var provider = builder.AddConnectionString("db", environmentVariableName: "DB_CONN")
            .WithOrleansAdoNetInvariant("Npgsql");
        var orleans = builder.AddOrleans("orleans")
            .WithClustering(provider);
        var silo = builder.AddContainer("silo", "image")
            .WithReference(orleans);

        var config = await TestUtils.GetEnvironmentVariablesAsync(silo.Resource, builder);

        Assert.Equal("db", config["Orleans__Clustering__ConnectionName"]);
        foreach (var name in new[] { "DB_CONN", "ConnectionStrings__db" })
        {
            var reference = Assert.IsType<ConnectionStringReference>(config[name]);
            Assert.Same(provider.Resource, reference.Resource);
            Assert.Equal("connectionString", await ((IValueProvider)reference).GetValueAsync(default));
            Assert.Equal("{db.connectionString}", ((IManifestExpressionProvider)reference).ValueExpression);
        }
    }
}
