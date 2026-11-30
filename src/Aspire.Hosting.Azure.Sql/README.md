# Azure SQL Database hosting integration

Use this integration to model, configure, and orchestrate Azure SQL DB in an Aspire solution.

## Getting started

### Prerequisites

- Azure subscription - [create one for free](https://azure.microsoft.com/free/)

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Azure.Sql` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Azure.Sql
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

In the AppHost, register a SqlServer database and reference it from another resource with either C# or TypeScript:

**C#**

```csharp
var sql = builder.AddAzureSqlServer("sql")
                 .AddDatabase("sqldata");

var myService = builder.AddDotnetProject("myservice", "../MyService/MyService.csproj")
                       .WithReference(sql);
```

**TypeScript**

```typescript
const sql = await builder.addAzureSqlServer("sql")
                 .addDatabase("sqldata");

const myService = await builder.addNodeApp("myService", "../my-service", "server.js")
                       .withReference(sql);
```

## Local Azure SQL Database container (experimental)

Use `RunAsEmulator()` on the **server** builder to run the Azure SQL Database engine locally.
`RunAsContainer()` continues to use the SQL Server engine.

**C#**

```csharp
#pragma warning disable ASPIREAZURESQL001
var server = builder.AddAzureSqlServer("sql")
    .RunAsEmulator(container => container.WithDataVolume());
#pragma warning restore ASPIREAZURESQL001

var database = server.AddDatabase("sqldata");

builder.AddDotnetProject("myservice", "../MyService/MyService.csproj")
    .WithReference(database)
    .WaitFor(database);
```

**TypeScript**

```typescript
const server = await builder.addAzureSqlServer("sql").runAsEmulator();
const database = await server.addDatabase("sqldata");

await builder.addNodeApp("myservice", "../my-service", "server.js")
    .withReference(database)
    .waitFor(database);
```

The public preview requires a Linux container runtime and supports native x64 and ARM64 images.
No Azure subscription is needed for this local database. Aspire generates an `sa` password,
creates the databases, and supplies SQL-authenticated connection strings to consumers.
The callback supports the existing SQL Server container customizations, including `WithPassword`,
`WithHostPort`, and `WithDataVolume` (mounted at `/var/opt/mssql`).

The default image is `mcr.microsoft.com/mssql/azure-sql-db-server:latest`.
Only the mutable `latest` tag is currently published; this is not a version-pinned default.
For reproducible environments, select an approved image digest with `WithImageSHA256` in the callback.
This API and the upstream container are experimental/preview and intended for development and testing,
not production. Azure-managed capabilities such as high availability and automated backups are not emulated.
`RunAsEmulator()` has no effect when publishing: the application still provisions Azure SQL Database.

See the [container quickstart](https://learn.microsoft.com/azure/azure-sql/database/azure-sql-database-container-quickstart)
for resource requirements and limitations. Connect directly to each user database; do not use `USE` to switch databases.

## Connection Properties

When you reference Azure SQL Server resources using `WithReference`, the following connection properties are made available to the consuming project:

### Azure SQL Server resource

The Azure SQL Server resource exposes the following connection properties:

| Property Name | Description |
|---------------|-------------|
| `Host` | The fully qualified domain name of the Azure SQL Server |
| `Port` | The SQL Server port (`1433` for Azure) |
| `Uri` | The connection URI, with the format `mssql://{Host}:{Port}` |
| `JdbcConnectionString` | JDBC connection string with the format `jdbc:sqlserver://{Host}:{Port};encrypt=true;trustServerCertificate=false`; |

### Azure SQL database resource

The Azure SQL database resource inherits all properties from its parent Azure SQL Server resource and adds:

| Property Name | Description |
|---------------|-------------|
| `DatabaseName` | The name of the database |
| `Uri` | The connection URI, with the format `mssql://{Host}:{Port}/{DatabaseName}` |
| `JdbcConnectionString` | JDBC connection string with the format `jdbc:sqlserver://{Host}:{Port};database={DatabaseName};encrypt=true;trustServerCertificate=false`; |

Aspire exposes each property as an environment variable named `[RESOURCE]_[PROPERTY]`. For instance, the `Uri` property of a resource called `db1` becomes `DB1_URI`.
The client should add a valid authentication property for the JDBC connection string like `authentication=ActiveDirectoryDefault` or `authentication=ActiveDirectoryManagedIdentity`.

## Azure SQL DB defaults

Unless otherwise specified, the Azure SQL DB created will be a 2vCores General Purpose Serverless database (GP_S_Gen5_2) with the free offer enabled.

Read more about the free offer here: [Deploy Azure SQL Database for free](https://learn.microsoft.com/azure/azure-sql/database/free-offer?view=azuresql)

The free offer is configured so that when the maximum usage limit is reached, the database is stopped to avoid incurring in unexpected costs.

If you **don't want to use the free offer** and instead deploy the database use the default sku set by Azure, use the `WithAzureDefaultSku` method:

```csharp
var sql = builder.AddAzureSqlServer("sql")
                 .AddDatabase("db", "my-db-name")
                 .WithAzureDefaultSku();
```

## Setting a specific SKU

If you want to manually define what SKU must be used when deploying the Azure SQL DB resource, use the `ConfigureInfrastructure` method:

```csharp
var sqlSrv = builder.AddAzureSqlServer("sqlsrv")
    .ConfigureInfrastructure(infra => {
        var azureResources = infra.GetProvisionableResources();
        var azureDb = azureResources.OfType<SqlDatabase>().Single();
        azureDb.Sku = new SqlSku() { Name = "HS_Gen5_2" };
    })
    .AddDatabase("sqldb", "DatabaseName");
    .RunAsContainer();
```

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/cloud/azure/azure-sql-database/azure-sql-database-host/
* https://learn.microsoft.com/azure/azure-sql/

## Feedback & contributing

https://github.com/microsoft/aspire
