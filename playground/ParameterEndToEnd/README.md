# Parameter source examples

Start the AppHost with a regular HTTP or HTTPS launch profile. Open a parameter in the dashboard and check **Source** in its **Status** card.
Configuration files show their file name when available. For file-backed sources, hover over **Source** or open it in the text visualizer to see the full file path.

| Parameter | Source |
| --- | --- |
| `optionalConfigured` | `appsettings.json` |
| `sourceEnvironment` | Environment variable |
| `sourceCommandLine` | Command line |
| `sourceMemory` | In-memory configuration |
| `sourceCode` | Code |
| `sourceDefault` | Default value |
| `sourceGenerated` | Generated |
| `programmaticValue` | Code, assigned explicitly by the AppHost |
| `sourceUserSecrets` | User secrets, after local setup |
| `sourceUserInput` | User input, after selecting **Edit value** and saving a value in the dashboard |
| `optionalUnset` | No source |

From this directory, seed the user-secrets example before starting the AppHost:

```powershell
dotnet user-secrets set "Parameters:sourceUserSecrets" "playground-sample" --project .\ParameterEndToEnd.AppHost
```
