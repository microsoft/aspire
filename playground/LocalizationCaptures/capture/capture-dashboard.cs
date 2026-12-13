// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Captures translated dashboard screens from the LocalizationCaptures AppHost. See ../README.md.
//
//   dotnet run playground/LocalizationCaptures/capture/capture-dashboard.cs -- [options]
//
// Options:
//   --output <dir>         Where screenshots and strings.json go. Default: artifacts/localization-captures/dashboard
//   --languages <list>     Dashboard languages to capture. Default: en,pl,es,de,ja
//   --widths <list>        Viewport widths in CSS pixels. Default: 1280,768
//   --apphost-cultures <list>  AppHost process cultures. The first one is captured in every dashboard
//                          language; the others only with an English dashboard. Default: en-US,pl-PL
//   --cli <path>           Aspire CLI used to start and stop the AppHost. Default: the repository's run-aspire script
//   --install-browser      Installs the Chromium build for this Playwright version, then exits
//
// The script starts the AppHost once per AppHost culture with LANG and LC_ALL set to that culture.
// ASPIRE_LOCALE_OVERRIDE isn't used for the AppHost: Hosting applies it in StartAsync, after the
// built-in command labels have been created, so it wouldn't change them.
#:package Microsoft.Playwright
#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Playwright;

if (args.Contains("--install-browser"))
{
    return Microsoft.Playwright.Program.Main(["install", "chromium"]);
}

// LANG and LC_ALL don't set the process culture on Windows, so the AppHost culture cases can't run there.
if (OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("This script supports Linux and macOS only.");
    return 1;
}

var repoRoot = FindRepoRoot();
var output = Path.GetFullPath(GetOption("--output") ?? Path.Combine(repoRoot, "artifacts", "localization-captures", "dashboard"));
var languages = SplitList(GetOption("--languages") ?? "en,pl,es,de,ja");
var widths = SplitList(GetOption("--widths") ?? "1280,768").Select(int.Parse).ToArray();
var appHostCultures = SplitList(GetOption("--apphost-cultures") ?? "en-US,pl-PL");
var cli = GetOption("--cli") ?? Path.Combine(repoRoot, "run-aspire.sh");
var appHost = Path.Combine(repoRoot, "playground", "LocalizationCaptures", "apphost.cs");

Directory.CreateDirectory(output);

using var playwright = await Playwright.CreateAsync();
await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });

var captures = new JsonArray();
for (var i = 0; i < appHostCultures.Length; i++)
{
    var appHostCulture = appHostCultures[i];
    var dashboardLanguages = i == 0 ? languages : ["en"];
    JsonNode? started = null;
    var captured = false;
    try
    {
        started = await StartAppHostAsync(appHostCulture);
        var dashboardUrl = started["dashboardUrl"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"The AppHost started without a dashboard URL:\n{started.ToJsonString()}");
        foreach (var language in dashboardLanguages)
        {
            foreach (var width in widths)
            {
                captures.Add(await CaptureAsync(dashboardUrl, appHostCulture, language, width));
            }
        }

        captured = true;
    }
    finally
    {
        // Stop only the instance this run started, not other runs of the same AppHost. A failed stop
        // fails the run, unless a capture already failed: then log it so it doesn't hide that error.
        if (started?["appHostPid"]?.GetValue<int>() is int appHostPid)
        {
            try
            {
                await RunCliAsync(appHostCulture, "stop", "--apphost", appHost, "--pid", appHostPid.ToString(CultureInfo.InvariantCulture), "--non-interactive");
            }
            catch (Exception ex) when (!captured)
            {
                Console.Error.WriteLine($"Failed to stop the AppHost: {ex.Message}");
            }
        }
    }
}

var stringsPath = Path.Combine(output, "strings.json");
await File.WriteAllTextAsync(stringsPath, captures.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Wrote {captures.Count} captures to {output}");
return 0;

async Task<JsonObject> CaptureAsync(string dashboardUrl, string appHostCulture, string language, int width)
{
    var name = $"apphost-{appHostCulture}_dashboard-{language}_{width}";
    Console.WriteLine($"Capturing {name}");

    await using var context = await browser.NewContextAsync(new()
    {
        IgnoreHTTPSErrors = true,
        ViewportSize = new() { Width = width, Height = 900 },
        // Pin the browser locale too, so date and number formatting don't come from the machine.
        Locale = language
    });

    // The dashboard reads its language from the ASP.NET Core culture cookie, which the Settings
    // dialog sets through /api/set-language. Setting it directly selects the language explicitly
    // rather than relying on Accept-Language. Cookie format: c=<culture>|uic=<ui culture>.
    await context.AddCookiesAsync([new Cookie
    {
        Name = ".AspNetCore.Culture",
        Value = $"c={language}|uic={language}",
        Url = dashboardUrl
    }]);

    var page = await context.NewPageAsync();
    await page.GotoAsync(dashboardUrl);

    // Resource rows carry the resource name with a generated suffix, e.g. data-resource-name="worker-rkxkqksz".
    var row = page.Locator("[data-resource-name^='worker-']").First;
    // The state text is Hosting's invariant KnownResourceStates.Running value, not a localized string.
    await row.GetByText("Running").First.WaitForAsync(new() { Timeout = 120_000 });

    var menuButton = row.Locator("fluent-button.resource-row-action[aria-haspopup='menu']");
    // At narrow widths the row link overlaps the action button and intercepts pointer clicks, so open
    // the menu from the keyboard, which works at every width.
    await row.HoverAsync();
    await menuButton.FocusAsync();
    await page.Keyboard.PressAsync("Enter");
    var menuItems = page.GetByRole(AriaRole.Menuitem);
    await menuItems.First.WaitForAsync();
    // Let the menu finish positioning before the screenshot.
    await page.WaitForTimeoutAsync(500);

    var menuPath = Path.Combine(output, $"{name}_menu.png");
    await page.ScreenshotAsync(new() { Path = menuPath });

    var items = new JsonArray();
    foreach (var item in await menuItems.AllAsync())
    {
        items.Add(new JsonObject
        {
            ["text"] = (await item.InnerTextAsync()).Trim(),
            ["tooltip"] = await item.GetAttributeAsync("data-tooltip")
        });
    }

    // "Reset cache" is the AppHost's own display name, so it's the same in every language.
    await page.GetByRole(AriaRole.Menuitem, new() { Name = "Reset cache" }).ClickAsync();
    // The confirmation is a Fluent UI dialog with type="alert". Filter on the AppHost's message so the
    // Blazor reconnect <dialog> can't match.
    // The <fluent-dialog> host element has no box of its own, so wait for the message to be visible.
    var dialog = page.Locator("fluent-dialog").Filter(new() { HasText = "Reset the worker cache?" });
    await dialog.GetByText("Reset the worker cache?").WaitForAsync();
    await page.WaitForTimeoutAsync(500);

    var confirmationPath = Path.Combine(output, $"{name}_confirmation.png");
    await page.ScreenshotAsync(new() { Path = confirmationPath });

    var dialogText = (await dialog.InnerTextAsync()).Trim();
    var buttons = new JsonArray();
    foreach (var button in await dialog.GetByRole(AriaRole.Button).AllAsync())
    {
        buttons.Add((await button.InnerTextAsync()).Trim());
    }

    // Cancel so the command never runs. Escape dismisses the confirmation without confirming.
    await page.Keyboard.PressAsync("Escape");

    return new JsonObject
    {
        ["appHostCulture"] = appHostCulture,
        ["dashboardLanguage"] = language,
        ["width"] = width,
        ["menuScreenshot"] = Path.GetFileName(menuPath),
        ["confirmationScreenshot"] = Path.GetFileName(confirmationPath),
        ["menuItems"] = items,
        ["confirmationText"] = dialogText,
        ["confirmationButtons"] = buttons
    };
}

async Task<JsonNode> StartAppHostAsync(string appHostCulture)
{
    Console.WriteLine($"Starting the AppHost with culture {appHostCulture}");
    var json = await RunCliAsync(appHostCulture, "start", "--apphost", appHost, "--isolated", "--non-interactive", "--format", "Json", "--nologo");

    // The source CLI wrapper can print build output before the JSON, which looks like:
    //   { "appHostPath": "...", "appHostPid": 34393, "dashboardUrl": "https://localhost:60272", ... }
    var start = json.IndexOf('{');
    return (start >= 0 ? JsonNode.Parse(json[start..]) : null)
        ?? throw new InvalidOperationException($"The AppHost start output had no JSON:\n{json}");
}

async Task<string> RunCliAsync(string appHostCulture, params string[] arguments)
{
    var startInfo = new ProcessStartInfo(cli)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = repoRoot
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    // The AppHost inherits these from the CLI. LANG and LC_ALL set the process culture on Linux and macOS.
    var posixCulture = appHostCulture.Replace('-', '_') + ".UTF-8";
    startInfo.Environment["LANG"] = posixCulture;
    startInfo.Environment["LC_ALL"] = posixCulture;
    startInfo.Environment.Remove("ASPIRE_LOCALE_OVERRIDE");
    startInfo.Environment.Remove("DOTNET_CLI_UI_LANGUAGE");
    // Local capture only: the dashboard listens on loopback with a random port.
    startInfo.Environment["ASPIRE_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS"] = "true";
    startInfo.Environment["ASPIRE_CLI_TELEMETRY_OPTOUT"] = "true";
    startInfo.Environment["ASPIRE_DASHBOARD_TELEMETRY_OPTOUT"] = "true";
    // Keep the CLI's own update notice out of the AppHost start output.
    startInfo.Environment["features__updateNotificationsEnabled"] = "false";

    using var process = Process.Start(startInfo)!;
    // Read both streams concurrently to avoid a deadlock when a pipe buffer fills.
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
    {
        throw new InvalidOperationException($"'{cli} {string.Join(' ', arguments)}' failed with exit code {process.ExitCode}:\n{await stdout}\n{await stderr}");
    }

    return await stdout;
}

string? GetOption(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static string[] SplitList(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

static string FindRepoRoot()
{
    var directory = new DirectoryInfo(Environment.CurrentDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Aspire.slnx")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new InvalidOperationException("Run this script from inside the Aspire repository.");
}
