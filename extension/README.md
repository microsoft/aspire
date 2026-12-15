# Your whole distributed app, one F5 away.

![Aspire logo](https://raw.githubusercontent.com/microsoft/aspire/main/extension/aspire-logo-128.png)

The official Aspire extension for Visual Studio Code brings your AppHost, resources, debuggers, and dashboard into one development loop.

[Get started](https://aspire.dev/get-started/aspire-vscode-extension/) ·
[Documentation](https://aspire.dev/docs/) ·
[Integrations](https://aspire.dev/integrations/gallery/)

## Start here

An **AppHost** defines your app in code: services, containers, databases, front ends, and the connections between them.

1. Open an Aspire project or create a new one using the Aspire view.
2. Choose your AppHost and press **F5**. Aspire starts every resource in the right order and connects supported debuggers.
3. Use the **Aspire** view and **Aspire Dashboard** to follow resources, endpoints, logs, traces, and metrics.

## A better inner dev loop

- **Run your apps:** Start, debug, and stop an Aspire application, or use the available start, stop, and restart actions for individual resources, from the Aspire view.
- **Debug across your stack:** Aspire debug sessions support C#, JavaScript, Python, Go, Java, and Rust application resources when the corresponding debugger is available. Java and Rust debugging require Aspire 13.6 or later. Go AppHosts (`apphost.go`) are debugged with the Go extension's Delve adapter when the Go extension is installed.
- **Attach to running resources:** Attach to .NET and Go resources from the Aspire view. If a debugger extension is missing or disabled, open Extensions from the notification, install or enable it, and retry without restarting the AppHost.
- **See live health and analytics:** Open the Aspire dashboard for resource health, endpoints, console logs, structured logs, distributed traces, and metrics.
- **Monitor without leaving VS Code:** See resource health summaries and quick actions beside resource definitions in your AppHost.
- **Move toward production.** Deploy, publish artifacts, and run pipeline steps using the Aspire view.

## AppHost launch profiles

Select a profile from your .NET AppHost's `Properties/launchSettings.json` (or `apphost.run.json` for a file-based AppHost) in `.vscode/launch.json`. This example selects `h2`; adjust `program` and the profile name for your AppHost:

```json
{
  "version": "0.2.0",
  "configurations": [
    {
      "type": "aspire",
      "request": "launch",
      "name": "Nested h2",
      "program": "${workspaceFolder}/AppHost/AppHost.csproj",
      "dashboardBrowser": "none",
      "debuggers": {
        "apphost": {
          "launchProfile": "h2"
        }
      }
    }
  ]
}
```

For .NET AppHosts, `debuggers.apphost.launchProfile` takes precedence over `debuggers.project.launchProfile`, which takes precedence over top-level `launchProfile`.

The selection works with or without a compatible .NET debugger, including Run Without Debugging. Without one, the CLI must support `--launch-profile`; unsupported versions report an error instead of ignoring the selection. In this mode, launch profiles require the `run` command; `publish`, `deploy`, and `do` reject the selection.

Without a compatible .NET debugger, `disableLaunchProfile: true` has no effect and displays a warning: the CLI still applies the default AppHost launch profile. Install or enable the C# extension or another compatible .NET debugger to disable launch profiles.

## Bring your stack

Aspire can bring together C#, TypeScript and JavaScript, Python, Go, Java, containers, databases, cloud resources, and more. Browse the [integration gallery](https://aspire.dev/integrations/gallery/) to find the pieces your app needs.

### Go AppHost debugging (Preview)

Go AppHosts support resource CodeLens and gutter state indicators. Debugging an `apphost.go` requires the [Go extension](https://marketplace.visualstudio.com/items?itemName=golang.Go) and [Delve](https://github.com/go-delve/delve). If Go debugger support is missing or disabled, **Debug** offers setup instead of starting the AppHost without a debugger; **Run Without Debugging** remains available. The same setup check applies to Java and Rust AppHosts.

The Go extension selects the debugger's Go toolchain through its own settings (`go.goroot` and `go.alternateTools`), while Aspire CLI resolves `go` on its environment's `PATH`. Keep those selections aligned when using multiple Go installations. Aspire does not override the Go extension's toolchain settings.

### Other .NET debuggers

An extension can declare Aspire compatibility through `contributes.aspireResourceDebuggers: [{ "debugType": "coreclr" }]`. It must register a `coreclr` debugger that supports `launch`, `attach`, and these configuration fields:

| Parameter | Type / value | Required behavior |
| --- | --- | --- |
| `program` | `string` | Launch the supplied .NET assembly, executable, or command. |
| `args` | `string` or `string[]` | Pass the program arguments. |
| `cwd` | `string` | Use as the working directory. |
| `env` | `Record<string, string>` | Apply to the inherited process environment. |
| `noDebug` | `boolean` | Run without debugging when true. |
| `launchSettingsProfile` | `null` | Do not apply a launch-settings profile; Aspire already resolved it. |
| `stopAtEntry` | `boolean` | Control stopping at the entry point. |
| `justMyCode` | `boolean` | Control filtering to user code. |
| `console` | `"internalConsole"` | Report stdout and stderr through DAP `output` events. |
| `processId` | `number` or numeric `string` | Attach to the specified process. |
| `checkForDevCert` | `boolean` | Optional hint to check the HTTPS development certificate and offer to create or trust it if needed |

Set `aspire.enableContributedResourceDebuggers` to `false` to make Aspire ignore `aspireResourceDebuggers` declarations. This doesn't guarantee that the C# debugger is used: if another installed extension also registers a `coreclr` debugger, VS Code still chooses which one runs.

## Chat tools for agents

The extension contributes `aspire_apphost_start`, `aspire_apphost_stop`, and `aspire_resource_debug` language model tools. They only accept AppHosts and resources already discovered in a trusted workspace, reject arbitrary or absolute paths, and ask the user to confirm before acting. Resource debugging attaches to a running resource, including .NET and Go resources started with **Run Without Debugging** in VS Code; it does not start or restart one.

Go resources started with **Run Without Debugging** use DCP-managed `go run`, just like CLI starts, so the debugger can attach later. Actual debug launches still use VS Code and Delve; `debuggers.go` overrides apply to those IDE-managed launches.

Attachment to a .NET resource launched by `dotnet watch` is unavailable when arguments follow its first `--`. SDK versions interpret that separator differently, so Aspire declines attachment rather than guessing which build output is running. The resource continues running; normal `dotnet run` launches are unaffected.

Resource-debug confirmation is bound to the resolved AppHost. If discovery initially fails or a path points to a different AppHost before attachment, the tool refuses the operation; retry with a fresh confirmation after the intended AppHost has been discovered.

## Learn more

- [Aspire extension for Visual Studio Code](https://aspire.dev/get-started/aspire-vscode-extension/)
- [Build your first Aspire app](https://aspire.dev/get-started/first-app/)
- [Explore the Aspire Dashboard](https://aspire.dev/dashboard/overview/)
- [Read the Aspire documentation](https://aspire.dev/docs/)

## Feedback and contributions

Found a bug or have an idea? [Report an issue](https://github.com/microsoft/aspire/issues/new?template=10_bug_report.yml&labels=area-vscode-extension) or [request a feature](https://github.com/microsoft/aspire/issues/new?template=20_feature-request.yml&labels=area-vscode-extension).

Interested in contributing to the Aspire VS Code experience? Read the [contributor guide](https://github.com/microsoft/aspire/blob/main/extension/CONTRIBUTING.md) and pick up a [`good first issue`](https://github.com/microsoft/aspire/issues?q=is%3Aissue+is%3Aopen+label%3Aarea-vscode-extension+label%3A%22good+first+issue%22).

## License

See [LICENSE.TXT](./LICENSE.TXT) for details.
