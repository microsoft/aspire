# Azure Log Analytics hosting integration

Use this integration to model, configure, and orchestrate Azure Log Analytics in an Aspire solution.

## Getting started

### Prerequisites

- Azure subscription - [create one for free](https://azure.microsoft.com/free/)

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Azure.OperationalInsights` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Azure.OperationalInsights
aspire add Aspire.Hosting.Dotnet
```

## Configure Azure Provisioning for local development

Adding Azure resources to the AppHost model will automatically enable development-time provisioning
for Azure resources so that you don't need to configure them manually. Provisioning requires a number of settings
to be available via AppHost configuration. From your AppHost directory, set these values with `aspire secret set`:

```bash
aspire secret set Azure:SubscriptionId "<your subscription id>"
aspire secret set Azure:ResourceGroupPrefix "<prefix for the resource group>"
aspire secret set Azure:Location "<azure location>"
```

> NOTE: Developers must have Owner access to the target subscription so that role assignments
> can be configured for the provisioned resources.

## Usage example

In the AppHost, add an Azure Log Analytics workspace and pass the workspace ID via an environment variable:

```csharp
var laws = builder.AddAzureLogAnalyticsWorkspace("laws");

var myService = builder.AddDotnetProject("myservice", "../MyService/MyService.csproj")
                       .WithEnvironment("LOG_ANALYTICS_WORKSPACE_ID", $"{laws.WorkspaceId}");
```

> NOTE: By default a log analytics workspace will be created automatically when deploying an Aspire application
> via the Azure Developer CLI. Use this resource only if your application code directly integrates with
> Azure Log Analytics.

## Send Azure resource logs to a workspace

Use `WithDiagnosticSettings` to send the resource logs and platform metrics of an Azure resource to a Log Analytics
workspace. It adds an Azure Monitor diagnostic setting with defaults that fit each resource, such as the `allLogs`
category group. It's supported on Azure Key Vault, Azure Storage, Azure Front Door, and Network Security Perimeter
resources:

```csharp
var logs = builder.AddAzureLogAnalyticsWorkspace("logs");

builder.AddAzureKeyVault("kv")
       .WithDiagnosticSettings(logs);

builder.AddAzureStorage("storage")
       .WithDiagnosticSettings(logs, new AzureDiagnosticSettingsOptions
       {
           LogCategories = { "StorageWrite", "StorageDelete" },
           EnableMetrics = false
       });
```

```typescript
const logs = await builder.addAzureLogAnalyticsWorkspace("logs");

const kv = await builder.addAzureKeyVault("kv");
await kv.withDiagnosticSettings(logs);

const storage = await builder.addAzureStorage("storage");
await storage.withDiagnosticSettings(logs, {
    logCategories: ["StorageWrite", "StorageDelete"],
    enableMetrics: false
});
```

Use `AzureDiagnosticSettingsOptions` to set the diagnostic setting name or replace the default log categories,
log category groups, or metric categories. For Azure Storage, the diagnostic settings are applied to the storage
account metrics and to the blob, queue, table, and file services that the account kind supports. Existing storage
accounts are assumed to be general-purpose v2 accounts.

> NOTE: `WithDiagnosticSettings` is experimental. Suppress the `ASPIREAZURE008` diagnostic to use it.

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/cloud/azure/azure-log-analytics/
* https://learn.microsoft.com/azure/azure-monitor/logs/log-analytics-workspace-overview

## Feedback & contributing

https://github.com/microsoft/aspire
