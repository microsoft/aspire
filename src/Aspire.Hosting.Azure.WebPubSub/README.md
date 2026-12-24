# Azure Web PubSub hosting integration

Use this integration to model, configure, and orchestrate Azure Web PubSub in an Aspire solution.

## Getting started

### Prerequisites

- Azure subscription for Azure deployment - [create one for free](https://azure.microsoft.com/free/)
- A container runtime such as Docker or Podman for local emulator use

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Azure.WebPubSub` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Azure.WebPubSub
aspire add Aspire.Hosting.Dotnet
```

## Usage example

In the AppHost, add a WebPubSub connection and reference it from another resource with either C# or TypeScript:

**C#**

```csharp
var wps = builder.AddAzureWebPubSub("wps1");

var web = builder.AddDotnetProject("webfrontend", "../WebPubSubWeb/WebPubSubWeb.csproj")
                       .WithReference(wps);
```

**TypeScript**

```typescript
const wps = await builder.addAzureWebPubSub("wps1");

const web = await builder.addNodeApp("webfrontend", "../web-frontend", "server.js")
                       .withReference(wps);
```

## Run locally with the emulator

Call `RunAsEmulator` to use `mcr.microsoft.com/webpubsub/emulator:1.0.0-beta.3` during local development. Aspire supplies the HTTP endpoint and access key in the connection string. Publishing continues to provision Azure Web PubSub.

**C#**

```csharp
var wps = builder.AddAzureWebPubSub("wps1").RunAsEmulator();
var chat = wps.AddHub("chat");

var web = builder.AddDotnetProject("webfrontend", "../WebPubSubWeb/WebPubSubWeb.csproj")
                 .WithReference(chat)
                 .WaitFor(wps);

chat.AddEventHandler($"{web.GetEndpoint("http")}/events", systemEvents: ["connected"]);
```

**TypeScript**

```typescript
const wps = await builder.addAzureWebPubSub("wps1").runAsEmulator();
const chat = await wps.addHub("chat");

const web = await builder.addNodeApp("webfrontend", "../web-frontend", "server.js")
                         .withReference(chat)
                         .waitFor(wps);
```

Event handlers configured with `AddEventHandler` also run in the emulator. Use an HTTP endpoint for local callbacks; event handler authentication is not supported by the emulator. JavaScript clients using `@azure/web-pubsub` need `allowInsecureConnection: true` when connecting to its HTTP endpoint.

To select a fixed host port, configure the emulator endpoint:

```csharp
var wps = builder.AddAzureWebPubSub("wps1")
                 .RunAsEmulator(emulator => emulator.WithEndpoint("emulator", endpoint => endpoint.Port = 8080));
```

## Hubs and event handlers

Add a hub with `AddHub`. Each hub is a resource of its own: it appears under its Web PubSub service and is provisioned in its own Bicep module that declares the hub as a child of the existing service. Reference the hub from an app to give it the service endpoint and the hub name.

```csharp
var wps = builder.AddAzureWebPubSub("wps1");
var chat = wps.AddHub("chat");
var web = builder.AddDotnetProject("web", "../Web/Web.csproj")
                 .WithExternalHttpEndpoints()
                 .WithReference(chat);

chat.AddEventHandler($"{web.GetEndpoint("http")}/callbacks/{{hub}}/{{event}}",
                     systemEvents: ["connected"]);
```

An app that references a hub depends only on the Web PubSub service, and Web PubSub role assignments for the app are made on the service. A hub whose handlers call an app depends on that app. When publishing to Azure Container Apps or App Service, Aspire therefore provisions the Web PubSub service first, then the app, and finally the hub with its handlers. The callback uses the app's deployed URL; appended paths, query strings, and Web PubSub placeholders are preserved.

Use the full endpoint URL when building a callback to a deployed app. Publishing rejects the endpoint properties `Host`, `HostAndPort`, and `IPV4Host` in these callbacks because the deployed hostname can differ from the compute environment's prediction.

To avoid a dependency on the app, use a literal URL or a parameter:

```csharp
var callbackBase = builder.AddParameter("callbackBase");
chat.AddEventHandler($"{callbackBase}/callbacks/{{event}}");
```

If Azure Front Door fronts the referenced endpoint, the callback uses its URL instead. To choose a particular Front Door origin or a different public path explicitly, use its output:

```csharp
chat.AddEventHandler($"{frontDoor.Resource.GetEndpointUrl(web.Resource.Name)}/public/callbacks/{{event}}",
                     systemEvents: ["connected"]);
```

Explicit output references also defer hub provisioning until the referenced infrastructure is deployed. Aspire does not infer path rewrites. A Kubernetes service name is not a public callback address; Kubernetes deployments need an explicitly reachable ingress URL.

To customize hub settings, configure the hub's infrastructure. The parent service's `ConfigureInfrastructure` callback does not include hubs.

```csharp
chat.ConfigureInfrastructure(infra =>
{
    var hub = infra.GetProvisionableResources().OfType<WebPubSubHub>().Single();
    hub.Properties.AnonymousConnectPolicy = "allow";
});
```

When the service runs as an emulator, its hubs run in the emulator too and are not provisioned in Azure. Each hub needs a unique resource name in the app model; use `AddHub("resource-name", "hubName")` when two services have hubs with the same name.

## Connection Properties

When you reference an Azure Web PubSub resource using `WithReference`, the following connection properties are made available to the consuming project:

### Azure Web PubSub service

The Azure Web PubSub resource exposes the following connection properties:

| Property Name | Description |
|---------------|-------------|
| `Uri` | The service endpoint, typically `https://<resource-name>.webpubsub.azure.com/`, or the local HTTP endpoint when using the emulator |

### Azure Web PubSub hub

The Azure Web PubSub hub resource inherits all properties from its parent Azure Web PubSub service and adds:

| Property Name | Description |
|---------------|-------------|
| `HubName` | The name of the Web PubSub hub |

Aspire exposes each property as an environment variable named `[RESOURCE]_[PROPERTY]`. For instance, the `Uri` property of a resource called `wps1` becomes `WPS1_URI`, and the `HubName` property of a hub called `chat` becomes `CHAT_HUBNAME`.

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/cloud/azure/azure-web-pubsub/azure-web-pubsub-host/
* https://learn.microsoft.com/azure/azure-web-pubsub/overview

## Feedback & contributing

https://github.com/microsoft/aspire
