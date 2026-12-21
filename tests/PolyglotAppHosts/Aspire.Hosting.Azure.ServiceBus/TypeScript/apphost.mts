// Aspire TypeScript AppHost — Azure Service Bus validation
// Exercises every exported member of Aspire.Hosting.Azure.ServiceBus

import {
    createBuilder,
    AzureServiceBusRole,
    AzureServiceBusFilterType,
    type AzureServiceBusRule,
    type AzureServiceBusCorrelationFilter,
} from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();

// ── 1. addAzureServiceBus ──────────────────────────────────────────────────
const serviceBus = await builder.addAzureServiceBus("messaging");
await serviceBus.configureInfrastructure(async infrastructure => {
    const namespace = await infrastructure.getServiceBusNamespace();
    const tags = await namespace.tags.get();
    await tags.set("provisioning-proxy", "typescript");

    const configuredQueue = await infrastructure.getServiceBusQueueByIdentifier("orders");
    await configuredQueue.maxDeliveryCount.set(5);
    await configuredQueue.lockDuration.set(300000);

    const configuredTopic = await infrastructure.getServiceBusTopicByIdentifier("events");
    await configuredTopic.enablePartitioning.set(true);

    const configuredSubscription = await infrastructure.getServiceBusSubscriptionByIdentifier("audit");
    await configuredSubscription.requiresSession.set(true);
});

// ── 2. runAsEmulator — with configureContainer callback ────────────────────
const emulatorBus = await builder
    .addAzureServiceBus("messaging-emulator")
    .runAsEmulator({
        configureContainer: async (emulator) => {
            await emulator.withConfigurationFile("./servicebus-config.json");
            await emulator.withHostPort({ port: 5672 });
        },
    });

// ── 3. addServiceBusQueue — factory method returns Queue type ──────────────
const queue = await serviceBus.addServiceBusQueue("orders", {
    queueName: "orders-queue",
});

// ── 4. addServiceBusTopic — factory method returns Topic type ──────────────
const topic = await serviceBus.addServiceBusTopic("events", {
    topicName: "events-topic",
});

// ── 5. addServiceBusSubscription — factory on Topic returns Subscription ───
const subscription = await topic.addServiceBusSubscription("audit", {
    subscriptionName: "audit-sub",
});

const _queueParent = await queue.parent();
const _queueConnectionString = await queue.connectionStringExpression();
const _topicParent = await topic.parent();
const _topicConnectionString = await topic.connectionStringExpression();
const _subscriptionParent = await subscription.parent();
const _subscriptionConnectionString = await subscription.connectionStringExpression();

// ── DTO types ───────────────────────────────────────────────────────────────
const filter: AzureServiceBusCorrelationFilter = {
    correlationId: "order-123",
    subject: "OrderCreated",
    contentType: "application/json",
    messageId: "msg-001",
    replyTo: "reply-queue",
    sessionId: "session-1",
    sendTo: "destination",
};

const rule: AzureServiceBusRule = {
    name: "order-filter",
    filterType: AzureServiceBusFilterType.CorrelationFilter,
    correlationFilter: filter,
};

// ── 6. withProperties — callbacks on Queue, Topic, Subscription ────────────
// TimeSpan properties map to number (milliseconds) in TypeScript
await queue.withProperties(async (q) => {
    // Set all queue properties
    await q.deadLetteringOnMessageExpiration.set(true);
    await q.defaultMessageTimeToLive.set(3600000);  // 1 hour in milliseconds
    await q.duplicateDetectionHistoryTimeWindow.set(600000);  // 10 min in milliseconds
    await q.forwardDeadLetteredMessagesTo.set("dead-letter-queue");
    await q.forwardTo.set("forwarding-queue");
    await q.lockDuration.set(30000);  // 30 seconds in milliseconds
    await q.maxDeliveryCount.set(10);
    await q.requiresDuplicateDetection.set(true);
    await q.requiresSession.set(false);

    // Read back properties to verify getter generation
    const _dlq: boolean | null = await q.deadLetteringOnMessageExpiration.get();
    const _ttl: number | null = await q.defaultMessageTimeToLive.get();
    const _fwd: string | null = await q.forwardTo.get();
    const _maxDel: number | null = await q.maxDeliveryCount.get();
});

await topic.withProperties(async (t) => {
    await t.defaultMessageTimeToLive.set(604800000);  // 7 days in milliseconds
    await t.duplicateDetectionHistoryTimeWindow.set(300000);  // 5 min in milliseconds
    await t.requiresDuplicateDetection.set(false);

    const _dupDetect: boolean | null = await t.requiresDuplicateDetection.get();
});

await subscription.withProperties(async (s) => {
    await s.deadLetteringOnMessageExpiration.set(true);
    await s.defaultMessageTimeToLive.set(7200000);  // 2 hours in milliseconds
    await s.forwardDeadLetteredMessagesTo.set("sub-dlq");
    await s.forwardTo.set("sub-forward");
    await s.lockDuration.set(60000);  // 1 min in milliseconds
    await s.maxDeliveryCount.set(5);
    await s.requiresSession.set(false);

    // Read back a subscription property
    const _lock: number | null = await s.lockDuration.get();

    // Add rules using AspireList.add() and the DTO types
    const rules = await s.rules();
    await rules.add({
        name: "order-filter",
        filterType: AzureServiceBusFilterType.CorrelationFilter,
        correlationFilter: filter,
    });

    await rules.add({
        name: "sql-filter",
        filterType: AzureServiceBusFilterType.SqlFilter,
    });
});

// ── 7. withServiceBusRoleAssignments — enum-based role assignment shim ─────
// On the parent ServiceBus resource (all 3 roles)
await serviceBus.withServiceBusRoleAssignments(serviceBus, [
    AzureServiceBusRole.AzureServiceBusDataOwner,
    AzureServiceBusRole.AzureServiceBusDataSender,
    AzureServiceBusRole.AzureServiceBusDataReceiver,
]);

// On child resources
await queue.withServiceBusRoleAssignments(serviceBus, [AzureServiceBusRole.AzureServiceBusDataReceiver]);
await topic.withServiceBusRoleAssignments(serviceBus, [AzureServiceBusRole.AzureServiceBusDataSender]);
await subscription.withServiceBusRoleAssignments(serviceBus, [AzureServiceBusRole.AzureServiceBusDataReceiver]);

// ── 8. Verify enum values are accessible ────────────────────────────────────
const _sqlFilter = AzureServiceBusFilterType.SqlFilter;
const _correlationFilter = AzureServiceBusFilterType.CorrelationFilter;

// ── 9. Fluent chaining — verify correct return types enable chaining ───────
// Queue: factory returns QueueResource, can chain withProperties
await serviceBus
    .addServiceBusQueue("chained-queue")
    .withProperties(async (_q) => {});

// Topic → Subscription chaining
await serviceBus
    .addServiceBusTopic("chained-topic")
    .addServiceBusSubscription("chained-sub")
    .withProperties(async (_s) => {});

await builder.build().run();
