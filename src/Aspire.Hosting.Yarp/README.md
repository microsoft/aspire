# YARP hosting integration

Use this integration to model, configure, and orchestrate a YARP reverse proxy instance in an Aspire solution.

## Getting started

### Add the integration

From your AppHost directory, add the `Aspire.Hosting.Yarp` integration with the Aspire CLI:

```bash
aspire add Aspire.Hosting.Yarp
aspire add Aspire.Hosting.Dotnet
```

## Usage examples

### Programmatic configuration

The modern approach uses programmatic configuration with the `WithConfiguration` method:

```csharp
var builder = DistributedApplication.CreateBuilder(args);

var backendService = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");
var frontendService = builder.AddDotnetProject("frontend", "../Frontend/Frontend.csproj");

var gateway = builder.AddYarp("gateway")
                     .WithConfiguration(yarp =>
                     {
                         // Add a catch-all route for the frontend
                         yarp.AddRoute(frontendService);
                         
                         // Add a route with path prefix for the backend API
                         yarp.AddRoute("/api/{**catch-all}", backendService)
                             .WithTransformPathRemovePrefix("/api");
                     });

var app = builder.Build();
await app.RunAsync();
```

### Configure YARP in a .NET project

Use `WithYarp` when an ASP.NET Core project hosts the reverse proxy alongside application features such as authentication.

```csharp
var backend = builder.AddDotnetProject("backend", "../Backend/Backend.csproj");

builder.AddDotnetProject("gateway", "../Gateway/Gateway.csproj")
       .WithYarp(yarp => yarp.AddRoute("/api/{**catchall}", backend));
```

Aspire uses the `aspire_` prefix for route and cluster IDs it generates for `WithYarp`. See [Configure the ASP.NET Core gateway](../../docs/yarp-project-gateway.md) for the gateway project's setup.

### Configuration with external services

You can also route to external services:

```csharp
var externalApi = builder.AddExternalService("external-api", "https://api.example.com");

var gateway = builder.AddYarp("gateway")
                     .WithConfiguration(yarp =>
                     {
                         yarp.AddRoute("/external/{**catch-all}", externalApi)
                             .WithTransformPathRemovePrefix("/external");
                     });
```

### Static file serving

YARP can serve static files alongside proxied routes. There are two approaches:

#### Copy files locally

```C#
builder.AddYarp("static")
       .WithStaticFiles("../static")
       .WithSpaFallback();
```
This bind mounts files in run mode and copies them into the generated container image in publish mode.

For client-side routing, enable a fallback that serves `index.html` for unmatched GET and HEAD
requests for paths without a file extension. Missing files such as `.js` assets still return 404.
Without `WithSpaFallback`, Aspire does not configure a fallback, and the YARP image's defaults apply.

**C#**

```csharp
builder.AddYarp("static")
       .WithStaticFiles("../static")
       .WithSpaFallback();
```

**TypeScript**

```typescript
await builder.addYarp("static")
    .withStaticFiles({ sourcePath: "../static" })
    .withSpaFallback();
```

The fallback uses YARP's maximum route order, so proxy routes with a lower order take precedence.
A competing catch-all with the same order can be overridden by the fallback; disable the fallback
if that route should win. For a YARP image that supports the native `NavigationFallback__Path`
setting, use that setting instead of `WithSpaFallback`, or call `WithSpaFallback(false)`. Otherwise,
Aspire's `index.html` fallback takes precedence.

#### Copy files via Docker

You can also use a Dockerfile to copy static assets into the YARP container. Pass the YARP base image used by your deployment as `YARP_BASE_IMAGE` when building the image:
```C#
var yarpBaseImage = builder.AddParameter("yarp-base-image");

builder.AddYarp("frontend")
       .WithStaticFiles()
       .WithDockerfile("../npmapp")
       .WithBuildArg("YARP_BASE_IMAGE", yarpBaseImage);
```

```Dockerfile
# Stage 1: Build React app
FROM node:20 AS builder
WORKDIR /app
COPY . .
RUN npm install
RUN npm run build

# Stage 2: Copy static files into the YARP base image used by your deployment
ARG YARP_BASE_IMAGE
FROM ${YARP_BASE_IMAGE} AS yarp
WORKDIR /app
COPY --from=builder /app/dist ./wwwroot
```
## Configuration API

### Route configuration

The `IYarpConfigurationBuilder` provides methods to configure routes and clusters:

```csharp
// Add routes with different targets
yarp.AddRoute(resource);                                    // Catch-all route
yarp.AddRoute("/path/{**catch-all}", resource);            // Specific path route
yarp.AddRoute("/path/{**catch-all}", endpoint);            // Route to specific endpoint
yarp.AddRoute("/path/{**catch-all}", externalService);     // Route to external service

// Add clusters directly
var cluster = yarp.AddCluster(resource);
var route = yarp.AddRoute("/path/{**catch-all}", cluster);
```

### Route matching options

Routes can be configured with various matching criteria:

```csharp
yarp.AddRoute("/api/{**catch-all}", backendService)
    .WithMatchMethods("GET", "POST")                        // HTTP methods
    .WithMatchHeaders(new RouteHeader("Content-Type", "application/json"))  // Headers
    .WithMatchHosts("api.example.com")                      // Host header
    .WithOrder(1);                                          // Route priority
```

## Transform extensions

YARP provides various transform extensions to modify requests and responses:

### Path transforms

```csharp
route.WithTransformPathSet("/new/path")                     // Set path
     .WithTransformPathPrefix("/prefix")                    // Add prefix
     .WithTransformPathRemovePrefix("/api")                 // Remove prefix
     .WithTransformPathRouteValues("/users/{id}/posts");    // Use route values
```

### Request header transforms

```csharp
route.WithTransformRequestHeader("X-Forwarded-For", "value")           // Add/set header
     .WithTransformRequestHeaderRouteValue("X-User-Id", "id")          // From route value
     .WithTransformUseOriginalHostHeader(true)                         // Preserve host
     .WithTransformCopyRequestHeaders(false);                          // Copy headers
```

### Response transforms

```csharp
route.WithTransformResponseHeader("X-Powered-By", "Aspire")            // Add response header
     .WithTransformResponseHeaderRemove("Server")                      // Remove header
     .WithTransformCopyResponseHeaders(true);                          // Copy headers
```

### Query parameter transforms

```csharp
route.WithTransformQueryValue("version", "1.0")                       // Add query param
     .WithTransformQueryRouteValue("userId", "id")                     // From route value
     .WithTransformQueryRemoveKey("debug");                            // Remove query param
```

## Advanced configuration

### Multiple routes to the same service

```csharp
builder.AddYarp("gateway")
       .WithConfiguration(yarp =>
       {
           // Different routes to the same backend
           yarp.AddRoute("/api/v1/{**catch-all}", backendService)
               .WithTransformPathRemovePrefix("/api/v1");
               
           yarp.AddRoute("/api/v2/{**catch-all}", backendService)
               .WithTransformPathRemovePrefix("/api/v2")
               .WithTransformPathPrefix("/v2");
       });
```

### Terminate TLS and proxy h2c (for gRPC)

```csharp
var grpcBackend = builder.AddDotnetProject("grpc-backend", "../GrpcBackend/GrpcBackend.csproj");

builder.AddYarp("gateway")
    .WithHostHttpsPort(8080)
    .WithConfiguration(yarp =>
    {
        var cluster = yarp.AddCluster(grpcBackend.GetEndpoint("http"))
            .WithForwarderRequestConfig(new ForwarderRequestConfig
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            });
        yarp.AddRoute(cluster);
    });
```

The `grpcBackend` resource must expose an `http` endpoint and be configured to accept HTTP/2 without TLS (h2c). Passing its endpoint reference lets Aspire resolve an address that is reachable from the YARP container.
Aspire uses the local development certificate for TLS termination when it is available. For certificate setup or trust issues, see https://aka.ms/aspire/devcerts.

## Additional documentation

* https://aspire.dev/integrations/gallery/
* https://aspire.dev/integrations/reverse-proxies/yarp/
* [YARP documentation](https://microsoft.github.io/reverse-proxy/)
* [Aspire documentation](https://aspire.dev/)
* [Service Discovery in Aspire](https://aspire.dev/fundamentals/service-discovery/)

## Feedback & contributing

https://github.com/microsoft/aspire
