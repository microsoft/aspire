// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using Consumer;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.AddKafkaConsumer<Ignore, string>("kafka");

// WithReference(schemaRegistry) in the AppHost provides the registry URL as a connection string.
builder.Services.AddSingleton<ISchemaRegistryClient>(_ => new CachedSchemaRegistryClient(new SchemaRegistryConfig
{
    Url = builder.Configuration.GetConnectionString("kafka-schema-registry")
}));
builder.AddKafkaConsumer<string, OrderPlaced>(
    "kafka",
    // A separate group keeps the orders consumer from rebalancing with the string consumer.
    static settings => settings.Config.GroupId = "aspire-orders",
    static (serviceProvider, consumerBuilder) =>
        consumerBuilder.SetValueDeserializer(new JsonDeserializer<OrderPlaced>(serviceProvider.GetRequiredService<ISchemaRegistryClient>()).AsSyncOverAsync()));

builder.Services.AddHostedService<ConsumerWorker>();
builder.Services.AddHostedService<OrderConsumerWorker>();

builder.Build().Run();