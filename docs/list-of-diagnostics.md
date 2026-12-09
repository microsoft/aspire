# List of Diagnostics Produced by Aspire

## MSBuild Warnings

| Diagnostic ID | Severity | Description | Location |
| ------------- | -------- | ----------- | -------- |
| `ASPIRE001` | Warning | The '\[ProjectLanguage\]' language isn't fully supported by Aspire - some code generation targets will not run, so will require manual authoring. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE002` | Warning | '\[ProjectName\]' is an Aspire AppHost project but necessary dependencies aren't present. Are you missing an Aspire.Hosting.AppHost PackageReference? | [src/Aspire.Hosting.Sdk/SDK/Sdk.in.targets](../src/Aspire.Hosting.Sdk/SDK/Sdk.in.targets) |
| `ASPIRE003` | Warning | '\[ProjectName\]' is an Aspire AppHost project that requires Visual Studio version 17.10 or above to work correctly. You are using version $(MSBuildVersion). | [src/Aspire.Hosting.Sdk/SDK/Sdk.in.targets](../src/Aspire.Hosting.Sdk/SDK/Sdk.in.targets) |
| `ASPIRE004` | Warning | '\[ProjectName\]' is referenced by an Aspire Host project, but it is not an executable. Did you mean to set IsAspireProjectResource=&quot;false&quot;? | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE005` | Error | (Deprecated) This diagnostic is no longer used. | |
| `ASPIRE007` | Error | '\[ProjectName\]' project requires a reference to &quot;Aspire.AppHost.Sdk&quot; with version &quot;9.0.0&quot; or greater to work correctly. Please add the following line after the Project declaration `<Sdk Name=Aspire.AppHost.Sdk" Version="9.0.0" />`. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE008` | Error | '\[ProjectName\]' project requires GenerateAssemblyInfo to be enabled. The Aspire AppHost relies on assembly metadata attributes to locate required dependencies. Please remove &lt;GenerateAssemblyInfo&gt;false&lt;/GenerateAssemblyInfo&gt; from your project file or set it to true. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE009` | Warning | '\[ProjectName\]' is configured to use the Aspire CLI bundle, but the bundle could not be resolved. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE010` | Warning | '\[ProjectName\]' is configured with AspireUseCliBundle=false. Some Aspire features require the Aspire CLI bundle. Set AspireUseCliBundle=true to enable those features, or suppress ASPIRE010 to continue without the bundle. See https://aka.ms/aspire/diagnostics/aspire010 for more information. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE011` | Error | '\[ProjectName\]' is configured to invoke the Aspire CLI through DNX, but the dnx command could not be found on PATH. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE012` | Warning | '\[ProjectName\]' uses the Aspire.AppHost.Sdk, which is obsolete but remains available for staged migration. Switch the project's Sdk attribute to Microsoft.NET.Sdk, add explicit PackageReference items for Aspire.Hosting.AppHost and Aspire.Hosting.Dotnet, and migrate C# resource ProjectReference items to AddDotnetProject calls. Set SuppressAspireAppHostSdkObsoleteWarning=true (or add ASPIRE012 to $(NoWarn)) to suppress temporarily during migration. See https://aka.ms/aspire/diagnostics/aspire012 for migration guidance. | [src/Aspire.AppHost.Sdk/SDK/Sdk.in.targets](../src/Aspire.AppHost.Sdk/SDK/Sdk.in.targets) |
| `ASPIRE013` | Error | '\[ProjectName\]' requires the Aspire CLI bundle. Remove AspireUseCliBundle or set it to true, and install the matching Aspire CLI from https://get.aspire.dev. ASPIRE013 cannot be suppressed to disable the bundle. See https://aka.ms/aspire/diagnostics/aspire013 for more information. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE014` | Warning | '\[ProjectName\]' is configured with an unsupported AspireCliInvocationMode value. Supported values are Path, Dnx, and DnxPinned. The default Path invocation mode will be used. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE015` | Warning | '\[ProjectName\]': AspireCliInvocationMode=\[Dnx\|DnxPinned\] is ignored because AspireCliPath is set. AspireCliPath takes precedence over AspireCliInvocationMode and may be inherited from the environment, for example from the Aspire VS Code extension. Clear it with an empty `<AspireCliPath></AspireCliPath>` property to use DNX, or add ASPIRE015 to $(NoWarn). | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |
| `ASPIRE016` | Error | '\[ProjectName\]' is configured with AspireDnxCliVersion=\[Version\], which is not a valid NuGet package version. | [src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets](../src/Aspire.Hosting.AppHost/build/Aspire.Hosting.AppHost.in.targets) |

The CLI bundle is required by default for C# AppHosts and cannot be disabled (`ASPIRE013`). Non-C# AppHosts retain the suppressible `ASPIRE010` warning when the bundle is disabled. `AspireCliInvocationMode=Path` uses `aspire` from `PATH`, falling back to the `Aspire.Cli` version paired with the AppHost package through DNX when a compatible command is unavailable. `AspireCliInvocationMode=Dnx` invokes the unversioned `Aspire.Cli` package through DNX so an in-scope tool manifest is honored, or the latest package is used when no manifest applies. Set `<AspireDnxCliVersion>1.2.3</AspireDnxCliVersion>` to select an exact version in `Dnx` mode; a value that is not a valid NuGet version produces the `ASPIRE016` error. `AspireCliInvocationMode=DnxPinned` always invokes the exact `Aspire.Cli` version paired with `Aspire.Hosting.AppHost`, ignoring `AspireDnxCliVersion`. Any other value produces the `ASPIRE014` warning and uses the default `Path` mode. In `DnxPinned` mode, and in `Dnx` mode with `AspireDnxCliVersion`, the AppHost resolves and prepares the CLI bundle in `$ASPIRE_HOME/dnx/aspire.cli/<version>` rather than reusing a shared Aspire home bundle that may belong to a different CLI and DCP version. An explicit `AspireCliPath`, including one inherited from the environment, takes precedence over `AspireCliInvocationMode`; `ASPIRE015` reports when it overrides `Dnx` or `DnxPinned`.

When automatic CLI bundle setup fails, `ASPIRE009` includes the setup command's captured standard output and standard error, including DNX package acquisition errors. If a PATH CLI setup attempt falls back to DNX and neither produces a usable bundle, output from both attempts is included with the corresponding command. Successful or recovered setup attempts keep this output at diagnostic verbosity.

## Experimental API Warnings

`ASPIRECONTAINERSHELLEXECUTION001` is no longer emitted: `ContainerResource.ShellExecution` is stable.
Existing suppressions can be removed. Its behavior is unchanged: `null` and `false` pass arguments individually;
`true` passes `-c` followed by space-joined arguments without quoting or escaping. The container entrypoint
must already be a compatible shell (for example, `/bin/sh`); this property does not select one.

`ASPIRECOMMAND001` is no longer produced. Required-command custom validation APIs are stable.
Failed validation remains advisory: a warning is logged, but the resource is allowed to attempt to start.

`ASPIREDENO001` is no longer emitted: the Deno hosting APIs are stable. Existing
suppressions can be removed. See [Deno runtime and publishing](../src/Aspire.Hosting.JavaScript/README.md#deno-runtime-and-publishing)
for runtime requirements and run/publish behavior.

| Diagnostic ID | Severity | Description | Location |
| ------------- | -------- | ----------- | -------- |
| `ASPIREAZUREPROVISIONING001` | Warning | The polyglot Azure Provisioning proxy packages are experimental and may change or be removed in future releases. | [src/Aspire.Hosting.Azure.Provisioning/ExperimentalAssemblyInfo.cs](../src/Aspire.Hosting.Azure.Provisioning/ExperimentalAssemblyInfo.cs) |
| `ASPIRECERTIFICATES001` | Warning | Advanced certificate integration contracts remain experimental: certificate annotations and configuration callbacks, endpoint-update callbacks, developer-certificate services, execution configuration, custom trust bundle generation, and container certificate filesystem contexts. The `WithHttpsCertificate`, `WithHttpsDeveloperCertificate`, and `WithoutHttpsCertificate` selection methods are stable and do not require suppression. | [src/Aspire.Hosting/ResourceBuilderExtensions.cs](../src/Aspire.Hosting/ResourceBuilderExtensions.cs), [src/Aspire.Hosting/ApplicationModel](../src/Aspire.Hosting/ApplicationModel), [src/Aspire.Hosting/IDeveloperCertificateService.cs](../src/Aspire.Hosting/IDeveloperCertificateService.cs) |
| `ASPIRECOMPUTE002` | Warning | Kubernetes persistent-volume resources, access modes, and Kubernetes/AKS persistent-volume extension methods remain experimental. Compute-environment host-address and endpoint-property mapping contracts are stable and no longer require this suppression. | [src/Aspire.Hosting.Kubernetes/KubernetesPersistentVolumeResource.cs](../src/Aspire.Hosting.Kubernetes/KubernetesPersistentVolumeResource.cs), [KubernetesPersistentVolumeExtensions](../src/Aspire.Hosting.Kubernetes/KubernetesPersistentVolumeExtensions.cs), [AzureKubernetesPersistentVolumeExtensions](../src/Aspire.Hosting.Azure.Kubernetes/AzureKubernetesPersistentVolumeExtensions.cs) |
| `ASPIREEXPORT018` | Warning | The source-generated Aspire export provider contract is experimental and may change or be removed in future releases. | [src/Aspire.Hosting/Ats/AspireExportProviderAttribute.cs](../src/Aspire.Hosting/Ats/AspireExportProviderAttribute.cs) |
| `ASPIREPIPELINES005` | Warning | Pipeline output diffing APIs are experimental and may change or be removed in future releases. Suppress this diagnostic to opt in. | [src/Aspire.Hosting/PipelineOutputDiffingExtensions.cs](../src/Aspire.Hosting/PipelineOutputDiffingExtensions.cs) |
| `ASPIREPROCESSCOMMAND001` | Warning | Only the deprecated polyglot `withProcessCommandFactory` export remains experimental. Use `withProcessCommand` with `createProcessSpec` in its options instead. The current process command APIs are stable. | [src/Aspire.Hosting/ResourceBuilderExtensions.cs](../src/Aspire.Hosting/ResourceBuilderExtensions.cs) |

Connection-string physical-name metadata (`ConnectionStringEnvironmentVariableNames` and
`ConnectionStringReference.EnvironmentVariableNames`) is stable and no longer produces
`ASPIRECONNECTIONSTRINGS001`. Existing suppressions of that diagnostic can be removed.

### Retired Experimental API Warnings

| Diagnostic ID | Description | Location |
| ------------- | ----------- | -------- |
| `ASPIREMCP001` | MCP endpoint declaration via `WithMcpServer` is stable and no longer requires suppression. This declares an existing server for Aspire tooling discovery and proxying; it does not implement or configure an MCP transport. | [src/Aspire.Hosting/McpServerResourceBuilderExtensions.cs](../src/Aspire.Hosting/McpServerResourceBuilderExtensions.cs) |

## Analyzer Warnings

| Diagnostic ID | Severity | Description | Location |
| ------------- | -------- | ----------- | -------- |
| `ASPIREAZUREPROVISIONING002` | Warning | A public property on a generated Azure Provisioning proxy cannot be exported because its shape or type is unsupported. | [src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs](../src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs) |
| `ASPIREAZUREPROVISIONING003` | Warning | A public method on a generated Azure Provisioning proxy cannot be exported because its signature is unsupported. | [src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs](../src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs) |
| `ASPIREAZUREPROVISIONING004` | Warning | Two Azure Provisioning methods map to the same exported signature, so the duplicate method cannot be exported. | [src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs](../src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs) |
| `ASPIREAZUREPROVISIONING005` | Warning | A selected Azure Provisioning proxy root is not a supported non-generic, non-static class or struct. | [src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs](../src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs) |
| `ASPIREAZUREPROVISIONING006` | Warning | A selected Azure Provisioning proxy root is a mutable struct, which cannot be safely projected as a proxy. | [src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs](../src/Aspire.Hosting.Azure.Provisioning.Generators/AspireProvisioningProxyGenerator.cs) |
| `ASPIRE006` | Error | Application model items must have valid names | [src/Aspire.Hosting.Analyzers/AppHostAnalyzer.Diagnostics.cs](../src/Aspire.Hosting.Analyzers/AppHostAnalyzer.Diagnostics.cs) |

## Experimental APIs

| Diagnostic ID | Description | Location |
| ------------- | ----------- | -------- |
| `ASPIREAZUREFUNCTIONS001` | Directory-based Azure Functions app APIs are experimental pending API review and may change or be removed. Suppress this diagnostic to opt in. | [src/Aspire.Hosting.Azure.Functions](../src/Aspire.Hosting.Azure.Functions) |
| `ASPIRERESOURCELIFECYCLE001` | APIs that let integrations take part in a resource's lifecycle (`ResourceLifecycleCommandOverrideAnnotation`, `ResourceDependencyWaitFilterAnnotation`, `ResourceApplicationStateAnnotation`, `LateConfigurationCallbackAnnotation`, `ResourceNotificationService.GetCurrentStates`, `ResourceCommandService.CancelPendingStartAsync`) are experimental and may change or be removed. Suppress this diagnostic to opt in. | [src/Aspire.Hosting/ApplicationModel](../src/Aspire.Hosting/ApplicationModel) |
| `ASPIRERESOURCETRAITS001` | Resource trait and display-order APIs (`WithTrait`, `WithTags`, `WithDisplayOrder`, `TraitAnnotation`, `DisplayOrderAnnotation`) are experimental and may change or be removed. Suppress this diagnostic to opt in. | [src/Aspire.Hosting/ResourceTraitBuilderExtensions.cs](../src/Aspire.Hosting/ResourceTraitBuilderExtensions.cs) |
| `ASPIREWATCH001` | Resource-watch run configuration APIs (`RunConfiguration`, `RunConfiguration.DefaultResourceWatchEnabled`, `DistributedApplicationOptions.DefaultResourceWatchEnabled`) are experimental and may change or be removed. Suppress this diagnostic to opt in. | [src/Aspire.Hosting/RunConfiguration.cs](../src/Aspire.Hosting/RunConfiguration.cs) |
