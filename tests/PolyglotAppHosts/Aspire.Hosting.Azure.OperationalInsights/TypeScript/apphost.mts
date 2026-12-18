// Aspire TypeScript AppHost — Azure Operational Insights validation
// Exercises exported members of Aspire.Hosting.Azure.OperationalInsights

import { createBuilder } from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();

// addAzureLogAnalyticsWorkspace
const logAnalytics = await builder.addAzureLogAnalyticsWorkspace('logs');
await logAnalytics.configureInfrastructure(async infrastructure => {
    const workspace = await infrastructure.getOperationalInsightsWorkspace();
    const tags = await workspace.tags.get();
    await tags.set("provisioning-proxy", "typescript");
});

// Fluent call on the returned resource builder
await logAnalytics.withUrl('https://example.local/logs');

// withDiagnosticSettings
const keyVault = await builder.addAzureKeyVault('kv');
await keyVault.withDiagnosticSettings(logAnalytics);
await keyVault.withDiagnosticSettings(logAnalytics, {
    name: 'kv-audit',
    logCategoryGroups: ['audit'],
    enableMetrics: false
});

await builder.build().run();
