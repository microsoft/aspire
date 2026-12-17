// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

var builder = DistributedApplication.CreateBuilder(args);

var kafka = builder.AddKafka("kafka")
    .WithKafkaUI(kafkaUi => kafkaUi.WithHostPort(8080));

var schemaRegistry = kafka.WithKafkaSchemaRegistry(registry => registry.WithHostPort(7000));

builder.AddDotnetProject("producer", "../Producer/Producer.csproj")
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(schemaRegistry).WaitFor(schemaRegistry)
    .WithArgs(kafka.Resource.Name);

builder.AddDotnetProject("consumer", "../Consumer/Consumer.csproj")
    .WithReference(kafka).WaitFor(kafka)
    .WithReference(schemaRegistry).WaitFor(schemaRegistry)
    .WithArgs(kafka.Resource.Name);

// Each Kafka resource gets its own registry, and Kafka UI shows it under that cluster.
builder.AddKafka("kafka2")
    .WithKafkaUI()
    .WithKafkaSchemaRegistry();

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