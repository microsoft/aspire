# Vendoring code sync instructions

## OpenTelemetry.Instrumentation.ConfluentKafka

```console
git clone https://github.com/open-telemetry/opentelemetry-dotnet-contrib.git
git fetch --tags
git checkout tags/Instrumentation.ConfluentKafka-0.6.0-alpha.1
```

### Instructions

- Copy files from `src/OpenTelemetry.Instrumentation.ConfluentKafka` to `src/Vendoring/OpenTelemetry.Instrumentation.ConfluentKafka`:
    - `**\*.cs` minus `AssemblyInfo.cs`, `ConfluentKafkaInstrumentedConsumerBuilderOptions.cs`, `ConfluentKafkaInstrumentedProducerBuilderOptions.cs`, `OpenTelemetryConsumerBuilderExtensions.cs`, `OpenTelemetryProducerBuilderExtensions.cs`, `ReflectionHelpers.cs`
- Copy files from `src/Shared` to `src/Vendoring/OpenTelemetry.Instrumentation.ConfluentKafka/Shared`:
    - `Guard.cs`
    - `SemanticConventions.cs`
- Preserve the existing AOT-compatible `PropertyFetcher.AOT.cs` instead of copying the reflection-based `PropertyFetcher.cs` used upstream.
- In `ConfluentKafkaCommon.cs`:
    - Set `InstrumentationName` to `"OpenTelemetry.Instrumentation.ConfluentKafka"`.
    - Set `InstrumentationVersion` to `new Version(0, 6, 0, 0).ToString()`.
    - Construct `ActivitySource` and `Meter` directly with the instrumentation name/version and the v1.45.0 telemetry schema URL instead of copying `ActivitySourceFactory.cs`, `AssemblyVersionExtensions.cs`, `MeterFactory.cs`, and `SchemaUrls.cs`.
- Omit upstream's `UseCreationContextAsParent` option, which is configured through the excluded consumer-builder extensions. Processing spans keep the upstream default of linking to the message creation context.
- Preserve the local `InstrumentedConsumer` adaptation that records operation duration for completed empty polls (timeouts and partition EOF) without emitting message counts or spans.
- Preserve lazy cluster-ID discovery: only start it when a span requests enrichment, including when tracing is enabled after client construction. Processing spans must respect the consumer's tracing option.
- Remove a failed cluster-ID cache entry only if it still contains the failed task; stale waiters must not evict replacement tasks.

## OpenTelemetry.Instrumentation.StackExchangeRedis

```console
git clone https://github.com/open-telemetry/opentelemetry-dotnet-contrib.git
git fetch --tags
git checkout tags/Instrumentation.StackExchangeRedis-1.16.0-beta.1
```

### Instructions

- Copy files from `src/OpenTelemetry.Instrumentation.StackExchangeRedis` to `src/Vendoring/OpenTelemetry.Instrumentation.StackExchangeRedis`:
    - `**\*.cs` minus `IsExternalInit.cs`
- Copy files from `src/Shared` to `src/Vendoring/OpenTelemetry.Instrumentation.StackExchangeRedis/Shared`:
    - `ActivitySourceFactory.cs`
    - `AssemblyVersionExtensions.cs`
    - `DatabaseSemanticConventionHelper.cs`
    - `Guard.cs`
    - `PropertyFetcher.cs`
    - `SemanticConventions.cs`
- In `StackExchangeRedisConnectionInstrumentation.cs` ensure that the activity source name is overridden to `OpenTelemetry.Instrumentation.StackExchangeRedis`.
- Alias `ActivitySourceFactory` to `OpenTelemetry.Trace.ActivitySourceFactory` in that file to avoid the .NET 11 `System.Diagnostics.ActivitySourceFactory` name collision.

## Customizations

- Add `#nullable disable` in files that require it.
- Change all `public` classes to `internal`.
- Update `src/Vendoring/.editorconfig` with the required exemptions.
