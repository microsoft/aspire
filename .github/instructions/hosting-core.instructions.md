---
applyTo: "src/Aspire.Hosting/**/*.cs"
---

# Hosting Core Review Patterns

- Callbacks that read runtime-only values must branch on `context.ExecutionContext.IsPublishMode`; in Publish mode emit references/placeholders instead of resolving concrete values.
- If an annotation caches callback results, provide and use an invalidation path on restart/retry; only keep faulted tasks cached when the inputs cannot change.
- Do not introduce circular constructor injection between hosting services; extract a small interface/service boundary (for example, `IDcpObjectFactory`) to break the cycle.
- Exceptions that should surface from pipeline steps without extra wrapping should derive from `DistributedApplicationException`.
- Treat null `ExitCode` as unknown, not success; DCP can report `Exited` before the real exit code arrives.
- Aspire-authored text shown in the dashboard or CLI must come from a `Resources/*.resx` entry, including when it's built in a variable or helper. This covers resource command labels and Aspire's own success or failure messages, interaction prompts, pipeline step and task text, URL `DisplayText`, Aspire's health check descriptions, and Aspire-authored exception messages people see, such as AppHost startup errors and argument checks on user configuration. Add or update a [translator note](../../docs/contributing.md#translator-notes) when the English value is added or changed.
- Exempt: logs, telemetry, IDs, manifest and other machine output, internal argument guards, and text from apps, tools or libraries such as `CommandResultData`, callback exceptions and app-reported health. Resource state values, both `KnownResourceStates` and custom ones, are identifiers that code matches on (`WaitForResourceAsync`), so don't ask to translate them in place.
