// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using Producer;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();
builder.AddKafkaProducer<string, string>("kafka");
builder.AddKafkaProducer<Null, string>("kafka");

// WithReference(schemaRegistry) in the AppHost provides the registry URL as a connection string.
builder.Services.AddSingleton<ISchemaRegistryClient>(_ => new CachedSchemaRegistryClient(new SchemaRegistryConfig
{
    Url = builder.Configuration.GetConnectionString("kafka-schema-registry")
}));
builder.AddKafkaProducer<string, OrderPlaced>("kafka", static (serviceProvider, producerBuilder) =>
    producerBuilder.SetValueSerializer(new JsonSerializer<OrderPlaced>(serviceProvider.GetRequiredService<ISchemaRegistryClient>())));

builder.Services.AddHostedService<IntermittentProducerWorker>();
builder.Services.AddHostedService<ContinuousProducerWorker>();
builder.Services.AddHostedService<OrderProducerWorker>();

builder.Build().Run();