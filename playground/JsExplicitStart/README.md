# JsExplicitStart

Manual test for JavaScript installers with `WithExplicitStart()` (PR #21504).

- `auto-app`: `WithNpm()`. Its installer runs at startup, then the app starts. Installers are hidden after completion, so this installer disappears from the dashboard once it succeeds.
- `explicit-app`: `WithNpm().WithExplicitStart()`. Its installer stays **Not started** until you start `explicit-app`; then it runs once and the app starts. Restarting `explicit-app` doesn't rerun the installer.

Run from the repo root:

```powershell
.\run-aspire.cmd start --apphost .\playground\JsExplicitStart\JsExplicitStart.AppHost\JsExplicitStart.AppHost.csproj
```
