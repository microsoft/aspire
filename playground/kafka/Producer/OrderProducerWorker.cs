// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Confluent.Kafka;

namespace Producer;

internal sealed class OrderProducerWorker(IProducer<string, OrderPlaced> producer, ILogger<OrderProducerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        long i = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var order = new OrderPlaced($"order-{i}", "widget", (int)(i % 5) + 1);

            // The JSON serializer registers the OrderPlaced schema on first use and prefixes
            // each message with the registry's schema ID.
            await producer.ProduceAsync("orders", new Message<string, OrderPlaced> { Key = order.OrderId, Value = order }, stoppingToken);
            logger.LogInformation("Sent order {OrderId}", order.OrderId);
            i++;
        }
    }
}