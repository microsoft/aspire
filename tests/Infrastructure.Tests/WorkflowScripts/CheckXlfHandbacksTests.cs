// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Security;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class CheckXlfHandbacksTests : IDisposable
{
    private const string Catalog = "src/Aspire.NewIntegration/Resources/xlf/Messages.es.xlf";
    private const string ExtensionCatalog = "extension/loc/xlf/aspire-vscode.pl.xlf";
    private const string DashboardCatalog = "src/Aspire.Dashboard/Resources/xlf/Resources.pl.xlf";
    private static readonly string s_appPath = Path.Combine(RepoRoot.Path, "eng", "scripts", "check-xlf-handbacks.cs");
    private readonly TemporaryWorkspace _workspace;
    private readonly ITestOutputHelper _output;

    public CheckXlfHandbacksTests(ITestOutputHelper output)
    {
        _output = output;
        _workspace = TemporaryWorkspace.Create(output);
        Git("init", "--quiet");
        Git("config", "user.name", "XLF tests");
        Git("config", "user.email", "xlf@example.invalid");
        Git("config", "commit.gpgSign", "false");
    }

    public void Dispose() => _workspace.Dispose();

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsTranslatedSpectreStyleInNewIntegrationCatalog()
    {
        var baseline = Commit();
        Write(Catalog, Document(Unit("NewCliVersionAvailable", "[yellow]A new version is available: {0}[/]", "[amarillo]Una nueva versión: {0}[/]")));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{Catalog}:NewCliVersionAvailable [es]: Spectre tags differ from source; expected ['yellow', '/'], found ['/'].",
            result.StandardError.Trim());
    }

    [Theory]
    [InlineData("{0} and {name}, again {0}", "{name} y {0}", "placeholders")]
    [InlineData("{0:N2}", "{0}", "placeholders")]
    [InlineData("Run `aspire init {0}`", "Ejecuta `aspire iniciar {0}`", "code spans")]
    [InlineData("Use ``foo`bar``", "Usa ``foo`baz``", "code spans")]
    [InlineData("Run `aspire init`", "Ejecuta `aspire init2`", "code spans")]
    [InlineData("Run `aspire init`", "Ejecuta `aspire init --help`", "code spans")]
    [InlineData("Run `aspire init`", "Ejecuta 'aspire init --help'", "code spans")]
    [InlineData("Run `aspire init`", "Exécutez « aspire init -h »", "code spans")]
    [InlineData("Run `aspire init`", "Exécutez “aspire init example”", "code spans")]
    [InlineData("Use `aspire.config.json`", "Usa 'aspire.config.json.bak'", "code spans")]
    [InlineData("Use `aspire.config.json`", "Usa « old.aspire.config.json »", "code spans")]
    [InlineData("Use `aspire.config.json`", "Usa config\\aspire.config.json", "code spans")]
    [InlineData("Use `aspire.config.json`", "Usa aspire.config.json/backup", "code spans")]
    [InlineData("Run 'aspire init'", "Ejecuta 'aspire init example'", "commands")]
    [InlineData("Run 'aspire init'", "Ejecuta aspire init.bak", "commands")]
    [InlineData("Run 'aspire init'", "Exécutez « aspire init example »", "commands")]
    [InlineData("Run 'aspire init'", "Ejecuta `aspire init example`", "commands")]
    [InlineData("Run 'aspire init'", "実行「aspire init example」", "commands")]
    [InlineData("Run 'aspire init' then 'aspire init'", "Exécutez « aspire init » puis `aspire init example`", "commands")]
    [InlineData("Run \"dotnet run --property 'Version={0}'\"", "Ejecuta \"dotnet run --property 'Versión={0}'\"", "commands")]
    [InlineData("Run `aspire init`", "Ejecuta aspire init example --flag", "code spans")]
    [InlineData("Run `aspire init`.", "Ejecuta aspire init example.", "code spans")]
    [InlineData("Run 'aspire init'", "Ejecuta aspire init example", "commands")]
    [InlineData("Run 'dotnet build'", "Ejecuta dotnet build MyApp.csproj", "commands")]
    [InlineData("Run `npm install`", "Ejecuta npm install\tleft-pad", "code spans")]
    [InlineData("Run `aspire run`", "Ejecuta aspire run\nexample", "code spans")]
    [InlineData("Run 'aspire init' to continue.", "Ejecuta aspire init \"mi app\" para continuar.", "commands")]
    [InlineData("Run 'aspire init' to continue.", "Ejecuta aspire init 'example' ahora.", "commands")]
    [InlineData("Run 'aspire init' to continue.", "Ejecuta aspire init . ahora.", "commands")]
    [InlineData("Use --log-file=PATH.", "Usa --log-file=PATHS.", "flags")]
    [InlineData("See [the docs](https://aka.ms/aspire).", "Vea [la\n\ndocumentación](https://aka.ms/aspire).", "link targets differ from source")]
    [InlineData("Save them to [user secrets]({0}).", "Guárdelos en [secretos\n \t\nde usuario]({0}).", "link targets differ from source")]
    [InlineData("Hello", "", "translation is empty")]
    [InlineData("Hello", "   ", "translation is empty")]
    [InlineData("See https://example.test/docs", "Vea https://example.test/docs(new)", "URLs")]
    [InlineData("See <a href=\"{0}\">details</a>.", "Vea </a>detalles<a href=\"{0}\">.", "incorrectly nested")]
    [InlineData("[Add](command:aspire-vscode.add)", "Añadir](command:aspire-vscode.add)", "link targets")]
    [InlineData("[Add](command:aspire-vscode.add)", "[Añadir](command:aspire-vscode.add", "link targets")]
    [InlineData("[Add](command:aspire-vscode.add)", "\\[Añadir](command:aspire-vscode.add)", "link targets")]
    [InlineData("[Add](command:aspire-vscode.add)", "[Añadir\\](command:aspire-vscode.add)", "link targets")]
    [InlineData("[Docs](https://example.test)", "![Documentos](https://example.test)", "link targets")]
    [InlineData("![Diagram](https://example.test/diagram.png)", "[Diagrama](https://example.test/diagram.png)", "link targets")]
    [InlineData("Hello {0}", "Hola {0} {0\n}", "unmatched brace")]
    [InlineData("Press [[Enter]]", "Presione [Enter]", "Spectre markup is invalid")]
    [InlineData("Run 'aspire setup --force'", "Ejecuta 'aspire preparar --force'", "commands")]
    [InlineData("Run 'aspire update'", "Ejecuta „aspire update --help“", "commands")]
    [InlineData("Use \"aspire <command> --help\"", "Usa \"<command> --help\"", "commands")]
    [InlineData("Use --apphost", "Usa --AppHost", "flags")]
    [InlineData("Pass --apphost and --wait", "Usa --apphost y --esperar", "flags")]
    [InlineData("Use --all", "Usa --no--all", "flags")]
    [InlineData("Use --all", "Usa --all_extra", "flags")]
    [InlineData("Use --all.", "Usa --all.extra.", "flags")]
    [InlineData("Use --output.", "Usa --output..extra=json.", "flags")]
    [InlineData("Use --all", "Usa --all=false", "flags")]
    [InlineData("Use --all", "Usa --all:false", "flags")]
    [InlineData("Use --all", "Usa --all=", "flags")]
    [InlineData("Use --output=json.", "Usa --output=yaml.", "flags")]
    [InlineData("Use --output=json.", "Usa --output=json.gz.", "flags")]
    [InlineData("Use --output=json.", "Usa --output.", "flags")]
    [InlineData("""Use --output="a b".""", """Usa --output="a c".""", "flags")]
    [InlineData("Use --app_host", "Usa --app_other", "flags")]
    [InlineData("Run 'aspire ps'", "Ejecuta 'aspire ps2'", "commands")]
    [InlineData("See https://aka.ms/aspire.", "Ve https://aka.ms/aspire.html", "URLs")]
    [InlineData("See https://aka.ms/aspire.", "Ve https://aka.ms/aspire$broken", "URLs")]
    [InlineData("See https://aka.ms/aspire.", "Ve https://aka.ms/aspire*broken", "URLs")]
    [InlineData("See https://aka.ms/aspire.", "Ve https://aka.ms/aspire..bak", "URLs")]
    [InlineData("See https://aka.ms/aspire.", "Ve https://aka.ms/aspire);$broken", "URLs")]
    [InlineData("See https://aspire.dev", "Ve https://aspire.dev:8443", "URLs")]
    [InlineData("See https://aspire.dev", "Vea https://aspire.dev@other.example", "URLs")]
    [InlineData("See https://aspire.dev", "Vea https://other.example/?url=https://aspire.dev", "URLs")]
    [InlineData("See https://aspire.dev", "Vea https://other.example/(https://aspire.dev)", "URLs")]
    [InlineData("See https://aspire.dev", "Vea https://other.example/https://aspire.dev", "URLs")]
    [InlineData("See http://[::1]:18888.", "Vea http://[::2]:18888.", "URLs")]
    [InlineData("See http://[::1]:18888/docs", "Vea http://[::1]:18889/docs", "URLs")]
    [InlineData("See http://[::1]/docs", "Vea http://[::1]/docs/other", "URLs")]
    [InlineData("See http://[::1]/docs", "Vea https://example.test/?url=http://[::1]/docs", "URLs")]
    [InlineData("Hello {0}", "Hola {0} }", "unmatched brace")]
    [InlineData("Hello {0}", "Hola {0} {}", "unmatched brace")]
    [InlineData("Hello {0,5}", "Hola {0,}", "unmatched brace")]
    [InlineData("[yellow]Text[/]", "[yellow][amarillo]Texto[/]", "Spectre markup is invalid")]
    [InlineData("Go to https://aka.ms/aspire", "Ve a https://aka.ms/aspirar", "URLs")]
    [InlineData("Use <b><i>text</i></b>", "Usa <b>texto</b>", "markup tags")]
    [InlineData("[bold][yellow]text[/yellow][/bold]", "[bold][yellow]texto[/bold][/yellow]", "incorrectly nested")]
    [InlineData("See [docs](https://aka.ms/aspire).", "Vea [](https://aka.ms/aspire).", "a link has no text")]
    [InlineData("```bash\naspire run\n```\nThen:\n```bash\naspire stop\n```", "```bash\naspire run\n```fin\nLuego:\n```bash\naspire stop\n```", "code blocks differ from source; expected 2, found 1")]
    [InlineData("Run:\n```bash\naspire run\n```\nDone.", "Ejecuta:\n```bash\naspire run\n    ```\nListo.", "a code fence isn't closed")]
    [InlineData("- Run:\n\n    ```bash\n    aspire run\n    ```\n\n  Finished.", "- Ejecuta:\n\n    ```bash\n    aspire run\n\n  Listo.", "a code fence isn't closed")]
    [InlineData("- Run:\n\n    ```bash\n    aspire run\n    ```", "- Ejecuta:\n\n    ```bash\n    aspire run\n```", "code blocks differ from source; expected 1, found 2")]
    [InlineData("Run:\n ```bash\naspire run\n```\nDone.", "Ejecuta:\n ```bash\naspire run\n    ```\nListo.", "a code fence isn't closed")]
    [InlineData("Run:\n```bash\nhello\n```", "Ejecuta:\n    ```bash\n    hello\n    ```", "code blocks differ from source; expected 1, found 0")]
    [InlineData("Run:\n```bash\naspire agent init", "Ejecuta: aspire agent init", "code blocks differ from source; expected 1, found 0")]
    [InlineData("Write `[docs](https://a.test)`, or open [docs](https://b.test).", "Escribe `[docs](https://b.test)` o abre [docs](https://a.test).", "link targets differ from source; expected ['https://b.test'], found ['https://a.test']")]
    [InlineData("Run:\n````bash\naspire run\n````\nDone.", "Ejecuta:\n````bash\naspire run\n```\nListo.", "a code fence isn't closed")]
    [InlineData("Run:\n```bash\naspire run\n```\nThen open [docs](https://aka.ms/aspire).", "Ejecuta:\n```bash\naspire run\nLuego abre [docs](https://aka.ms/aspire).", "a code fence isn't closed")]
    [RequiresTools(["git"])]
    public async Task RejectsAlteredInvariantTokens(string source, string target, string diagnostic)
    {
        var baseline = Commit();
        Write(Catalog, Document(Unit("Message", source, target)));

        var result = await RunAsync("--base", baseline, "--head", Commit());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"{Catalog}:Message [es]:", result.StandardError);
        Assert.Contains(diagnostic, result.StandardError);
    }

    [Theory]
    [InlineData("polecenie:aspire-vscode.add")]
    [InlineData("command\u00a0:aspire-vscode.add")]
    [InlineData("command：aspire-vscode.add")]
    [InlineData("command:aspire-vscode.remove")]
    [RequiresTools(["git"])]
    public async Task RejectsTranslatedMarkdownCommandDestinations(string destination)
    {
        var baseline = Commit();
        Write(DashboardCatalog, Document(Unit("Welcome", "[Add](command:aspire-vscode.add)", $"[Dodaj]({destination})"), "pl"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{DashboardCatalog}:Welcome [pl]: link targets differ from source; expected ['command:aspire-vscode.add'], found ['{destination}'].",
            result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsAChangedLinkDestinationOnce()
    {
        var baseline = Commit();
        Write(DashboardCatalog, Document(Unit("Mermaid", "See [Mermaid](https://aka.ms/aspire/about-mermaid).", "Bkz. [Mermaid](https://aka.ms/aspire/about-mermaid-tr)."), "pl"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{DashboardCatalog}:Mermaid [pl]: link targets differ from source; expected ['https://aka.ms/aspire/about-mermaid'], found ['https://aka.ms/aspire/about-mermaid-tr'].",
            result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsVsCodeLinkDestinationsUntilTheImportRepairsThem()
    {
        var baseline = Commit();
        Write(ExtensionCatalog, Document(Unit("views.appHosts.welcome", "[Add](command:aspire-vscode.add)", "[Dodaj](polecenie:aspire-vscode.add)"), "pl", "package"));
        Write("extension/gulpfile.js", "function restoreTranslations() {}");

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{ExtensionCatalog}:views.appHosts.welcome [pl]: link targets differ from source; expected ['command:aspire-vscode.add'], found ['polecenie:aspire-vscode.add'].",
            result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsExplicitEmptyVsCodeTargetButSkipsMissingTarget()
    {
        var baseline = Commit();
        const string Source = "[Add](command:aspire-vscode.add)";
        Write(ExtensionCatalog, Document(
            $"""<trans-unit id="views.appHosts.missing"><source>{SecurityElement.Escape(Source)}</source></trans-unit>""" +
            $"""<trans-unit id="views.appHosts.empty"><source>{SecurityElement.Escape(Source)}</source><target state="translated"></target></trans-unit>""", "pl", "package"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{ExtensionCatalog}:views.appHosts.empty [pl]: translation is empty; `yarn run localize` rejects an empty <target>, so remove the element to leave the string untranslated.",
            result.StandardError.Trim());
        Assert.Equal("Checked 1 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsVsCodeLinkWithPhysicalNewlineWithoutImportRepair()
    {
        var baseline = Commit();
        Write(ExtensionCatalog, Document(
            Unit("views.appHosts.welcome", "[Add](command:aspire-vscode.add)", "[Do\ndaj](command:aspire-vscode.add)"), "pl", "package"));
        Write("extension/gulpfile.js", "function restoreTranslations() {}");

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{ExtensionCatalog}:views.appHosts.welcome [pl]: link targets rendered by VS Code differ from source; expected ['command:aspire-vscode.add'], found [].",
            result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task SkipsLinkDestinationsThatVsCodeImportRepairsButReportsOtherTokens()
    {
        var baseline = Commit();
        Write("extension/gulpfile.js", "function restoreLinkTargets(source, translation) {}");
        Write(ExtensionCatalog, Document(
            Unit("views.appHosts.welcome", "[Add](command:aspire-vscode.add)", "[Dodaj](polecenie:aspire-vscode.add)") +
            Unit("views.appHosts.missing", "[Add](command:aspire-vscode.add) or [Run](command:aspire-vscode.run)", "[Dodaj](command:aspire-vscode.add) lub uruchom") +
            Unit("views.appHosts.spaced", "[Add](command:aspire-vscode.add)", "[Dodaj] (polecenie : aspire-vscode.add)") +
            Unit("views.appHosts.fullWidth", "[Add](command:aspire-vscode.add)", "［追加］（command：aspire-vscode.add）") +
            Unit("views.appHosts.duplicate", "[Add](command:aspire-vscode.add)", "[X](command:aspire-vscode.add) ［Y］（command：aspire-vscode.add）") +
            Unit("views.appHosts.splitLabel", "[Add](command:aspire-vscode.add)", "[Do\ndaj](command:aspire-vscode.add)") +
            Unit("views.appHosts.blankLabel", "[Add](command:aspire-vscode.add)", "[\uFEFF](command:aspire-vscode.add)") +
            Unit("views.appHosts.jsSpace", "[Add](command:aspire-vscode.add)", "[Dodaj](polecenie\uFEFF:aspire-vscode.add)") +
            Unit("views.appHosts.nextLine", "[Add](command:aspire-vscode.add)", "[Dodaj](polecenie\u0085:aspire-vscode.add)") +
            Unit("views.appHosts.titled", "[Add](command:aspire-vscode.add)", "[Dodaj](command:aspire-vscode.add \"Dodaj integrację\")") +
            Unit("views.appHosts.unclosed", "[Add](command:aspire-vscode.add)", "[Dodaj](command:aspire-vscode.add) [Usuń](command:aspire-vscode.remove") +
            Unit("views.appHosts.nestedParen", "[Docs](https://example.com/a_(b))", "[Dokumenty](https://example.com/a_(b)c)") +
            Unit("views.appHosts.supplementary", "[Add](command:aspire-vscode.add)", "[Dodaj](\U00010400:aspire-vscode.add)") +
            Unit("walkthrough.docs", "[Docs](https://aka.ms/aspire) or https://aspire.dev", "[Dokumenty](https://aka.ms/aspirar) lub https://aspire.dev") +
            Unit("walkthrough.sameUrl", "[Docs](https://aka.ms/aspire) or https://aka.ms/aspire", "[Dokumenty](https://aka.ms/aspire) lub https://aka.ms/aspirar") +
            Unit("views.appHosts.loading", "Loading AppHosts...", "[Ładowanie](command:aspire-vscode.add) AppHostów...") +
            Unit("views.appHosts.errorWelcome", "[Run `aspire init`](command:aspire-vscode.init) for {0}", "[Uruchom `aspire inicjuj`](polecenie:aspire-vscode.init)"), "pl", "package"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            [
                $"{ExtensionCatalog}:views.appHosts.blankLabel [pl]: links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.",
                $"{ExtensionCatalog}:views.appHosts.duplicate [pl]: links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.",
                $"{ExtensionCatalog}:views.appHosts.errorWelcome [pl]: code spans missing from target: ['aspire init'].",
                $"{ExtensionCatalog}:views.appHosts.errorWelcome [pl]: placeholders differ from source; expected ['0'], found [].",
                $"{ExtensionCatalog}:views.appHosts.loading [pl]: link targets differ from source; expected [], found ['command:aspire-vscode.add'].",
                $"{ExtensionCatalog}:views.appHosts.missing [pl]: links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.",
                $"{ExtensionCatalog}:views.appHosts.nestedParen [pl]: link targets differ from source; expected ['https://example.com/a_(b)'], found ['https://example.com/a_(b)c'].",
                $"{ExtensionCatalog}:views.appHosts.nextLine [pl]: links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.",
                $"{ExtensionCatalog}:views.appHosts.splitLabel [pl]: links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.",
                $"{ExtensionCatalog}:views.appHosts.titled [pl]: link targets differ from source; expected ['command:aspire-vscode.add'], found ['command:aspire-vscode.add \"Dodaj integrację\"'].",
                $"{ExtensionCatalog}:views.appHosts.unclosed [pl]: link targets differ from source; expected ['command:aspire-vscode.add'], found ['command:aspire-vscode.add', 'command:aspire-vscode.remove (incomplete link)'].",
                $"{ExtensionCatalog}:walkthrough.docs [pl]: links don't match the English, so `yarn run localize` drops this translation and VS Code shows English.",
                $"{ExtensionCatalog}:walkthrough.sameUrl [pl]: URLs missing from target: ['https://aka.ms/aspire'].",
            ],
            result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsLinkDestinationsInVsCodeRuntimeStrings()
    {
        var baseline = Commit();
        Write("extension/gulpfile.js", "function restoreLinkTargets(source, translation) {}");
        var runtime = Unit("++CODE++0a1b", "[Add](command:aspire-vscode.add)", "[Dodaj](polecenie:aspire-vscode.add)");
        var manifest = Unit("views.appHosts.welcome", "[Add](command:aspire-vscode.add)", "[Dodaj](polecenie:aspire-vscode.add)");
        Write(ExtensionCatalog, $"""<xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2"><file original="bundle" source-language="en" target-language="pl"><body>{runtime}</body></file><file original="package" source-language="en" target-language="pl"><body>{manifest}</body></file></xliff>""");

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{ExtensionCatalog}:++CODE++0a1b [pl]: link targets differ from source; expected ['command:aspire-vscode.add'], found ['polecenie:aspire-vscode.add'].",
            result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsHandEditedTranslationsOnlyWhenRequested()
    {
        Write(Catalog, Document(
            Unit("Edited", "Run 'aspire run'.", "Ejecute 'aspire run'.") +
            Unit("Retranslated", "Start {0}.", "Inicie {0}.") +
            Unit("Reset", "Stop {0}.", "Detenga.") +
            Unit("Replaced", "Build", "Compile") +
            Unit("NeedsReview", "Publish", "Publicar") +
            Unit("Removed", "Rebuild", "Recompile") +
            """<trans-unit id="Added"><source>Restart</source></trans-unit>"""));
        var baseline = Commit();
        Write(Catalog, Document(
            Unit("Edited", "Run 'aspire run'.", "Ejecuta 'aspire run'.") +
            Unit("Retranslated", "Start {0} now.", "Start {0} now.", "new") +
            Unit("Reset", "Stop {0}.", "Stop {0}.", "new") +
            Unit("Replaced", "Build", "Build") +
            Unit("NeedsReview", "Publish", "Publish", "needs-review-translation") +
            """<trans-unit id="Removed"><source>Rebuild</source></trans-unit>""" +
            Unit("Added", "Restart", "Reinicie")));
        var head = Commit();

        var withoutOption = await RunAsync("--base", baseline, "--head", head);
        var withOption = await RunAsync("--base", baseline, "--head", head, "--report-hand-edits");

        Assert.Equal(0, withoutOption.ExitCode);
        Assert.Equal("", withoutOption.StandardError);
        Assert.Equal(1, withOption.ExitCode);
        const string Advice = "Unless this copies a OneLoc handback (for example, a backport), OneLoc will overwrite it. To get it retranslated, change the translator note, or give the string a new key with the same English.";
        Assert.Equal(
            [
                $"{Catalog}:Added [es]: translation changed but its English source didn't. {Advice}",
                $"{Catalog}:Edited [es]: translation changed but its English source didn't. {Advice}",
                $"{Catalog}:NeedsReview [es]: translation changed but its English source didn't. {Advice}",
                $"{Catalog}:Removed [es]: translation was removed but its English source didn't change. {Advice}",
                $"{Catalog}:Replaced [es]: translation changed but its English source didn't. {Advice}",
            ],
            withOption.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsRemovedUnitsOnlyWhenTheirEnglishSourceStillExists()
    {
        const string resx = "src/Aspire.NewIntegration/Resources/Messages.resx";
        const string reference = "extension/loc/aspire-vscode.xliff";
        Write(resx, """<root><data name="Kept"><value>Build</value></data><data name="Deleted"><value>Clean</value></data></root>""");
        Write(Catalog, Document(Unit("Kept", "Build", "Compile") + Unit("Deleted", "Clean", "Limpiar"), original: "../Messages.resx"));
        Write(reference, """
            <xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2">
              <file original="package" source-language="en"><body><trans-unit id="welcome"><source>Welcome</source></trans-unit></body></file>
              <file original="bundle" source-language="en"><body><trans-unit id="welcome"><source>Hi</source></trans-unit></body></file>
            </xliff>
            """);
        Write(ExtensionCatalog, Document(Unit("welcome", "Welcome", "Witaj"), "pl", "package"));
        var baseline = Commit();
        Write(resx, """<root><data name="Kept"><value>Build</value></data></root>""");
        Write(Catalog, Document("", original: "../Messages.resx"));
        Write(ExtensionCatalog, Document("", "pl", "package"));
        var head = Commit();

        // An uncommitted English edit must not affect which removals the pinned head reports.
        Write(resx, """<root><data name="Kept"><value>Build now</value></data></root>""");
        var ordinary = await RunAsync("--base", baseline, "--head", head);
        var pinned = await RunAsync("--base", baseline, "--head", head, "--report-hand-edits");
        var working = await RunAsync("--base", baseline, "--report-hand-edits");

        Assert.Equal(0, ordinary.ExitCode);
        Assert.Equal(1, pinned.ExitCode);
        Assert.Equal(1, working.ExitCode);
        const string Finding = "translation was removed but its English source didn't change.";
        const string Advice = "Unless this copies a OneLoc handback (for example, a backport), OneLoc will overwrite it.";
        const string ExtensionFinding = $"{ExtensionCatalog}:welcome [pl]: {Finding} {Advice} To get it retranslated, give the string a new key with the same English.";
        Assert.Equal(
            [
                ExtensionFinding,
                $"{Catalog}:Kept [es]: {Finding} {Advice} To get it retranslated, change the translator note, or give the string a new key with the same English.",
            ],
            pinned.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(ExtensionFinding, working.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsDeletedCatalogsOnlyWhenTheirEnglishSourceStillExists()
    {
        const string kept = "src/Aspire.Kept/Resources/Messages.resx";
        const string keptCatalog = "src/Aspire.Kept/Resources/xlf/Messages.fr.xlf";
        const string removed = "src/Aspire.Removed/Resources/Messages.resx";
        const string removedCatalog = "src/Aspire.Removed/Resources/xlf/Messages.fr.xlf";
        Write(kept, """<root><data name="Build"><value>Build</value></data></root>""");
        Write(keptCatalog, Document(Unit("Build", "Build", "Compiler"), "fr", "../Messages.resx"));
        Write(removed, """<root><data name="Clean"><value>Clean</value></data></root>""");
        Write(removedCatalog, Document(Unit("Clean", "Clean", "Nettoyer"), "fr", "../Messages.resx"));
        var baseline = Commit();
        File.Delete(Path.Combine(_workspace.Path, keptCatalog));
        File.Delete(Path.Combine(_workspace.Path, removed));
        File.Delete(Path.Combine(_workspace.Path, removedCatalog));
        var head = Commit();

        var ordinary = await RunAsync("--base", baseline, "--head", head);
        var reported = await RunAsync("--base", baseline, "--head", head, "--report-hand-edits");

        Assert.Equal(0, ordinary.ExitCode);
        Assert.Equal(1, reported.ExitCode);
        Assert.Equal(
            $"{keptCatalog}:Build [fr]: translation was removed but its English source didn't change. Unless this copies a OneLoc handback (for example, a backport), OneLoc will overwrite it. To get it retranslated, change the translator note, or give the string a new key with the same English.",
            reported.StandardError.Trim());
        Assert.Equal("Checked 0 changed XLF source/target pairs in 0 files.", reported.StandardOutput.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ChecksCatalogOnDiskAfterItsRemovalIsStaged()
    {
        Write("src/Aspire.NewIntegration/Resources/Messages.resx",
            """<root><data name="Build"><value>Build</value></data></root>""");
        Write(Catalog, Document(Unit("Build", "Build", "Compilar"), original: "../Messages.resx"));
        var baseline = Commit();
        Git("rm", "--cached", "--", Catalog);
        Write(Catalog, Document(Unit("Build", "Build", "Construir"), original: "../Messages.resx"));

        var result = await RunAsync("--base", baseline, "--report-hand-edits");

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith($"{Catalog}:Build [es]: translation changed but its English source didn't.", result.StandardError);
        Assert.Equal("Checked 1 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
    }

    [Theory]
    [InlineData("AIAgentsDialogAppHostDescription", "Abra ``{3}`` ou {4}.")]
    [InlineData("AIAgentsDialogStandaloneDescription", "Abra {3} ou !{4}.")]
    [RequiresTools(["git"])]
    public async Task ReportsFormattedDashboardHelpLinksThatAreNotClickable(string id, string target)
    {
        const string catalog = "src/Aspire.Dashboard/Resources/xlf/Dialogs.es.xlf";
        var baseline = Commit();
        var otherId = id == "AIAgentsDialogAppHostDescription" ? "AIAgentsDialogStandaloneDescription" : "AIAgentsDialogAppHostDescription";
        Write(catalog, Document(
            Unit(id, "Open {3} or {4}.", target) +
            Unit("AIAgentsDialogAppHostDescriptionOther", "Open {3} or {4}.", "Abra ``{3}`` ou {4}.") +
            Unit(otherId, "Open {3} or {4}.", "Abra {4}.\n\n    {3}")));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.StartsWith($"{catalog}:{id} [es]: formatted Markdown differs from source;", Assert.Single(
            result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)));
    }

    [Theory]
    [RequiresTools(["git"])]
    [InlineData("Ejecute {2}:\n\n```bash\nlisto\n```\n\nVea {3} y {4}.")]
    [InlineData("Ejecute:\n\n```bash\n\u00A0{2}\n```\n\nVea {3} y {4}.")]
    [InlineData("Ejecute:\n\n```bash\n{2}\u3000\n```\n\nVea {3} y {4}.")]
    public async Task ReportsDashboardHelpCommandMovedOutOfItsCodeBlock(string target)
    {
        const string catalog = "src/Aspire.Dashboard/Resources/xlf/Dialogs.es.xlf";
        const string AppHost = "Run:\n\n```bash\n{2}\n```\n\nSee {3} and {4}.";
        const string Standalone = "Run:\n\n```bash\n{0}\n```\n\nSee {3} and {4}.";
        var baseline = Commit();
        Write(catalog, Document(
            Unit("AIAgentsDialogAppHostDescription", AppHost, target) +
            Unit("AIAgentsDialogStandaloneDescription", Standalone, "Ejecute:\n\n```bash\n{0}\n```\n\nVea {3} y {4}.")));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{catalog}:AIAgentsDialogAppHostDescription [es]: formatted Markdown differs from source; expected ['```{{2}}```', '{{3}}', '{{4}}'], found ['{{3}}', '{{4}}'].",
            result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ChecksUnchangedTranslationsAgainWhenAHandbackMarksThemReviewed()
    {
        Write(Catalog, Document(
            Unit("Returned", "[yellow]Update available[/]", "[amarillo]Actualización[/]") +
            Unit("Pending", "[yellow]Update available[/]", "[amarillo]Actualización[/]")));
        var translated = Commit();
        Write(Catalog, Document(
            Unit("Returned", "[yellow]Update available[/]", "[amarillo]Actualización[/]", "needs-review-translation") +
            Unit("Pending", "[yellow]Update available[/]", "[amarillo]Actualización[/]", "needs-review-translation")));
        var noteChanged = Commit();
        Write(Catalog, Document(
            Unit("Returned", "[yellow]Update available[/]", "[amarillo]Actualización[/]") +
            Unit("Pending", "[yellow]Update available[/]", "[amarillo]Actualización[/]", "needs-review-translation")));
        var handback = Commit();

        var markedForReview = await RunAsync("--base", translated, "--head", noteChanged);
        var returned = await RunAsync("--base", noteChanged, "--head", handback);

        Assert.Equal(0, markedForReview.ExitCode);
        Assert.Equal("", markedForReview.StandardError);
        Assert.Equal(1, returned.ExitCode);
        Assert.Equal(
            $"{Catalog}:Returned [es]: Spectre tags differ from source; expected ['yellow', '/'], found ['/'].",
            returned.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task PairsUnitsByFileSectionInMultiSectionCatalogs()
    {
        const string RuntimeId = "++CODE++0123abcd";
        static string Catalog(string runtimeTarget, bool bundleFirst)
        {
            var package = $"""<file original="package" source-language="en" target-language="pl"><body>{Unit(RuntimeId, "Run 'aspire run' for {0}", "Uruchom 'aspire run' dla {0}")}</body></file>""";
            var bundle = $$"""<file original="bundle" source-language="en" target-language="pl"><body><trans-unit id="{{RuntimeId}}"><source>Run 'aspire run' for {0}</source><target state="translated">{{runtimeTarget}}</target><note>Notification. {0} is the AppHost name.</note></trans-unit></body></file>""";
            return $"""<xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2">{(bundleFirst ? bundle + package : package + bundle)}</xliff>""";
        }

        // l10n-dev writes the bundle section before the package section, so pair units by
        // the file's original name rather than its position.
        Write(ExtensionCatalog, Catalog("Uruchom 'aspire run' dla {0}", bundleFirst: false));
        var baseline = Commit();
        Write(ExtensionCatalog, Catalog("Uruchom 'aspire uruchom' dla {0}", bundleFirst: true));

        var result = await RunAsync("--base", baseline, "--head", Commit());

        Assert.Equal(1, result.ExitCode);
        Assert.Equal($"{ExtensionCatalog}:{RuntimeId} [pl]: commands missing from target: ['aspire run'].", result.StandardError.Trim());
        Assert.Equal("Checked 1 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task AcceptsReorderingProvisionalWordingAndTranslatedMarkdownLabels()
    {
        var baseline = Commit();
        Write(ExtensionCatalog, Document(
            Unit("Reordered", "{0} and {name}: {0}", "{name}: {0} y {0}", "needs-review-translation") +
            Unit("Escaped", "{{name}} and {{{0}}}", "{{nombre}} y {{{0}}}") +
            Unit("SpectreLink", "[link=https://example.test]Docs[/]", "[link=https://example.test]Dokumentacja[/]") +
            Unit("PlainTextQuotes", "Use `-- --{0}{1}` to pass this option.", "Użyj '-- --{0}{1}', aby przekazać tę opcję.") +
            Unit("RequotedCommand", "Run `aspire init`.", "Exécutez « aspire init ».") +
            Unit("CommandInBackticks", "Run 'aspire init'.", "Ejecuta `aspire init`.") +
            Unit("NestedCommand", "Run \"dotnet run `pwd`\".", "Exécutez « dotnet run `pwd` ».") +
            Unit("RequotedFilename", "Open `aspire.config.json`.", "Ouvrez «aspire.config.json».") +
            Unit("BareFilename", "Open `aspire.config.json`.", "Aprite aspire.config.json. Fatto.") +
            Unit("Sentence", "See https://aka.ms/aspire. Then 'aspire ps'.", "Siehe https://aka.ms/aspire. Dann „aspire ps“.") +
            Unit("UrlQuestion", "Did you see https://aka.ms/aspire?", "¿Viste https://aka.ms/aspire?") +
            Unit("BracketedUrl", "Visit http://[::1]:18888/docs?view=full.", "Vea (http://[::1]:18888/docs?view=full).") +
            Unit("FlagPeriod", "Use --all.", "Usa --all, por favor.") +
            Unit("Styles", "[bold]First[/] [yellow]second[/]", "[yellow]Segundo[/] [bold]primero[/]") +
            Unit("Labels", "[Refresh](command:aspire-vscode.refresh) [redacted]", "[Odśwież](command:aspire-vscode.refresh) [ocenzurowano]") +
            Unit("LiteralBrackets", "[[yellow]]", "[[amarillo]]") +
            Unit("Link", "[Docs](https://example.test/a_(b))", "[Dokumenty](https://example.test/a_(b))") +
            Unit("Image", "![Diagram](https://example.test/image.png)", "![Diagrama](https://example.test/image.png)") +
            Unit("EscapedImageMarker", "[Docs](https://example.test)", "\\![Dokumenty](https://example.test)") +
            Unit("StandaloneUrl", "Visit https://aspire.dev", "Visita https://other.example/?url=https://aspire.dev y https://aspire.dev.") +
            Unit("TabbedList", "10. Run:\n\n    ```\n    aspire run\n    ```\n\n    Done.", "10. Uruchom:\n\n\t```\n\taspire run\n\t```\n\n\tGotowe.") +
            Unit("EscapedProse", "[Docs](https://example.test/docs)", "\\[uwaga] [Dokumenty](https://example.test/docs)") +
            Unit("Code", "Run `aspire init` --force {0}", "{0} --force: `aspire init`") +
            Unit("Particles", "See https://aka.ms/aspire and --all.", "https://aka.ms/aspire에서 --all를 참조하세요.") +
            Unit("Quotes", "Run 'aspire setup --force'.", "Führen Sie „aspire setup --force“ aus.") +
            Unit("LocalizedCommandQuotes", "Run 'aspire update'.", "Exécutez «aspire update».") +
            Unit("BareCommandSentenceEnd", "Run `aspire init`.", "Ejecuta aspire init.") +
            Unit("BareCommandClause", "Run 'aspire init', then continue.", "Ejecuta aspire init, y continúa.") +
            Unit("BareCommandParenthesized", "Run 'aspire init' (once).", "Ejecuta (aspire init) una vez.") +
            Unit("BareCommandSpacedPunctuation", "Run 'aspire init'!", "Exécutez aspire init !") +
            Unit("FlagValueParticle", "Use --log-file=PATH.", "--log-file=PATH를 사용하세요.") +
            Unit("FlagValueFullWidthComma", "Pass --mcp=false, then retry.", "传递 --mcp=false，然后重试。") +
            Unit("FlagValueAdjacentFlags", "Pass --mcp=false, --skills=none and --all.", "--mcp=false、--skills=noneと--allを指定します。") +
            Unit("FlagValueQuotedSeparator", """Use --path="x、--all".""", """Usa --path="x、--all".""") +
            Unit("LinkLabelSoftBreak", "See [the docs](https://aka.ms/aspire).", "Vea [la\ndocumentación](https://aka.ms/aspire).") +
            Unit("EmptySource", "", "") +
            Unit("Usage", "aspire <command> [options] <Log capture paused>", "aspire <comando> [opciones] <Captura en pausa>") +
            """<trans-unit id="Untranslated"><source>[yellow]New[/]</source></trans-unit>""", "pl"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        Assert.Equal("Checked 37 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ChecksOnlyChangedPairsNotStateNotesOrXmlFormatting()
    {
        var broken = Unit("Existing", "[yellow]Text[/]", "[amarillo]Texto[/]");
        Write(Catalog, Document(broken + Unit("Changed", "Hello {0}", "Hola {0}")));
        var baseline = Commit();
        Write(Catalog, Document(
            broken.Replace("translated", "needs-review-translation", StringComparison.Ordinal) +
            Unit("Changed", "Hello {0}", "Hola {0} otra vez") +
            Unit("New", "New {name}", "Nuevo {name}")).Replace("</source>", "</source>\n<note>New note</note>", StringComparison.Ordinal));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.StandardError);
        Assert.Equal("Checked 2 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task SourceChangesAreCheckedAndPinnedHeadIgnoresWorkingTreeRepairs()
    {
        Write(Catalog, Document(Unit("Message", "Hello {0}", "Hola {0}")));
        var baseline = Commit();
        Write(Catalog, Document(Unit("Message", "Hello {0} {name}", "Hola {0}")));
        var head = Commit();
        Write(Catalog, Document(Unit("Message", "Hello {0} {name}", "Hola {0} {name}")));

        var pinned = await RunAsync("--base", baseline, "--head", head);
        var working = await RunAsync("--base", baseline);

        Assert.Equal(1, pinned.ExitCode);
        Assert.Equal($"{Catalog}:Message [es]: placeholders differ from source; expected ['0', 'name'], found ['0'].", pinned.StandardError.Trim());
        Assert.Equal(0, working.ExitCode);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task RenameRetainsComparisonAndDeletedCatalogsAreIgnored()
    {
        Write(Catalog, Document(Unit("Existing", "[yellow]Text[/]", "[amarillo]Texto[/]")));
        var baseline = Commit();
        var renamed = Catalog.Replace("Messages", "Renamed", StringComparison.Ordinal);
        Git("mv", Catalog, renamed);

        var renamedResult = await RunAsync("--base", baseline, "--head", Commit());
        Git("rm", "--quiet", renamed);
        var deletedResult = await RunAsync("--base", baseline, "--head", Commit());

        Assert.Equal(0, renamedResult.ExitCode);
        Assert.Equal("Checked 0 changed XLF source/target pairs in 1 files.", renamedResult.StandardOutput.Trim());
        Assert.Equal(0, deletedResult.ExitCode);
        Assert.Equal("Checked 0 changed XLF source/target pairs in 0 files.", deletedResult.StandardOutput.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task RenamedResourceSectionsKeepTheirPreviousTranslations()
    {
        // Enough unchanged lines that Git detects the rename; it compares files line by line.
        var unchanged = string.Concat(Enumerable.Range(0, 20).Select(i => $"\n{Unit($"Unchanged{i}", $"Message number {i}", $"Mensaje número {i}")}")) + "\n";
        Write(Catalog, Document(unchanged +
            Unit("Existing", "[yellow]Text[/]", "[amarillo]Texto[/]") +
            Unit("Removed", "Rebuild", "Recompile")));
        var baseline = Commit();
        Git("rm", "--quiet", Catalog);
        Write(Catalog.Replace("Messages", "Renamed", StringComparison.Ordinal), Document(unchanged +
            Unit("Existing", "[yellow]Text[/]", "[amarillo]Texto[/]") +
            """<trans-unit id="Removed"><source>Rebuild</source></trans-unit>""", original: "Renamed"));

        var result = await RunAsync("--base", baseline, "--head", Commit(), "--report-hand-edits");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("Checked 0 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
        Assert.StartsWith($"{Catalog.Replace("Messages", "Renamed", StringComparison.Ordinal)}:Removed [es]: translation was removed", result.StandardError.Trim());
    }

    [Theory]
    [InlineData("<xliff>")]
    [InlineData("<root />")]
    [InlineData("""<!DOCTYPE xliff [<!ENTITY x "payload">]><xliff />""")]
    [InlineData("""<xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2" />""")]
    [InlineData("""<xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2"><file original="Messages" source-language="en" target-language="es" /></xliff>""")]
    [InlineData("""<xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2"><file original="Messages"><body /></file></xliff>""")]
    [RequiresTools(["git"])]
    public async Task InvalidCatalogFailsWithItsPath(string xml)
    {
        var baseline = Commit();
        Write(Catalog, xml);

        var result = await RunAsync("--base", baseline);

        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith($"XLF handback check could not run: {Catalog}:", result.StandardError);
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ValidatesInlineXliffPlaceholdersAndRejectsDuplicateIds()
    {
        var baseline = Commit();
        Write(Catalog, Document("""<trans-unit id="Inline"><source>Hello <x id="0" /></source><target>Hola <x id="1" /></target></trans-unit>"""));
        var inline = await RunAsync("--base", baseline);
        Write(Catalog, Document(Unit("Duplicate", "Hello", "Hola") + Unit("Duplicate", "Bye", "Adiós")));
        var duplicate = await RunAsync("--base", baseline);

        Assert.Equal(1, inline.ExitCode);
        Assert.Equal($"{Catalog}:Inline [es]: inline XLIFF markup differs from source.", inline.StandardError.Trim());
        Assert.Equal(2, duplicate.ExitCode);
        Assert.Equal($"XLF handback check could not run: {Catalog}:Duplicate [es]: duplicate trans-unit", duplicate.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsChangedVsCodeVariableSyntax()
    {
        var baseline = Commit();
        Write(ExtensionCatalog, Document(Unit("aspire.envFile", "Use ${workspaceFolder}", "Użyj {workspaceFolder}"), "pl", "package"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal($"{ExtensionCatalog}:aspire.envFile [pl]: placeholders differ from source; expected ['${{workspaceFolder}}'], found ['workspaceFolder'].", result.StandardError.Trim());
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task CliStringsAreValidatedAsSpectreMarkupEvenWithoutSourceTags()
    {
        var baseline = Commit();
        var cli = "src/Aspire.Cli/Resources/xlf/UpdateCommandStrings.es.xlf";
        Write("src/Aspire.Cli/Commands/UpdateCommand.cs", """
            var all = new Option<bool>("--all") { Description = UpdateCommandStrings.AllOptionDescription };
            var self = new Option<bool>("--self") { Description = string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.SelfOptionDescription, "--self") };
            Console.WriteLine(UpdateCommandStrings.SelfOptionDescription);
            DisplayMarkup(UpdateCommandStrings.MarkupPrompt);
            Render(UpdateCommandStrings.EscapedPrompt.EscapeMarkup());
            return CommandResult.Failure(CliExitCodes.InvalidCommand, string.Format(CultureInfo.CurrentCulture, UpdateCommandStrings.FailureMessage, id));
            InteractionService.DisplayError(UpdateCommandStrings.ErrorMessage);
            InteractionService.DisplayMessage(KnownEmojis.Information, UpdateCommandStrings.InfoMessage);
            InteractionService.DisplayWarning(UpdateCommandStrings.MarkupWarning, allowMarkup: true);
            return CommandResult.Failure(CliExitCodes.InvalidCommand, UpdateCommandStrings.MarkupFailure, errorMessageHasMarkup: true);
            InteractionService.DisplaySubtleMessage(UpdateCommandStrings.PositionalMarkup, true);
            InteractionService.DisplayMessage(KnownEmojis.Information, $"[grey]{Markup.Escape(UpdateCommandStrings.EscapedHint)}[/]", allowMarkup: true);
            """);
        Write(cli, Document(
            Unit("PerformUpdates", "Perform updates?", "¿Actualizar [incorrecto]?") +
            Unit("Usage", "aspire <command> [options]", "aspire <comando> [opciones]") +
            Unit("AllOptionDescription", "Update all packages. Summary is shown at the end.", "Actualiza todos los paquetes. Al final se muestra el [Resumen].") +
            Unit("SelfOptionDescription", "Use {0} to update the CLI.", "Para actualizar la CLI, use {0} [Resumen].") +
            Unit("EscapedPrompt", "Update the CLI?", "¿Actualizar [incorrecto]?") +
            Unit("EscapedHint", "Try again.", "Reintente [nota].") +
            Unit("FailureMessage", "Item '{0}' wasn't found.", "No se encontró '{0}' [nota].") +
            Unit("ErrorMessage", "Update failed.", "Error [nota].") +
            Unit("InfoMessage", "Updating.", "Actualizando [nota].") +
            Unit("MarkupWarning", "Update the CLI?", "¿Actualizar [incorrecto]?") +
            Unit("MarkupFailure", "Update the CLI?", "¿Actualizar [incorrecto]?") +
            Unit("PositionalMarkup", "Update the CLI?", "¿Actualizar [incorrecto]?") +
            Unit("MarkupPrompt", "Update the CLI?", "¿Actualizar [incorrecto]?")));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            [
                $"{cli}:MarkupFailure [es]: Spectre markup is invalid; the CLI throws if it renders this string as markup.",
                $"{cli}:MarkupPrompt [es]: Spectre markup is invalid; the CLI throws if it renders this string as markup.",
                $"{cli}:MarkupWarning [es]: Spectre markup is invalid; the CLI throws if it renders this string as markup.",
                $"{cli}:PerformUpdates [es]: Spectre markup is invalid; the CLI throws if it renders this string as markup.",
                $"{cli}:PositionalMarkup [es]: Spectre markup is invalid; the CLI throws if it renders this string as markup.",
            ],
            result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task MalformedCatalogDoesNotHideFindingsInOtherCatalogs()
    {
        var baseline = Commit();
        var broken = "src/Aspire.Alpha/Resources/xlf/Messages.es.xlf";
        Write(broken, "<xliff>");
        Write(Catalog, Document(Unit("Message", "Hello {0}", "Hola")));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(2, result.ExitCode);
        Assert.Collection(
            result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            line => Assert.StartsWith($"XLF handback check could not run: {broken}:", line),
            line => Assert.Equal($"{Catalog}:Message [es]: placeholders differ from source; expected ['0'], found [].", line));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task DeclaredEncodingAndInlineNativeCodeAreHonored()
    {
        var baseline = Commit();
        var xml = $"""<?xml version="1.0" encoding="ISO-8859-1"?>{Document(
            Unit("Code", "Use `café`", "Usa `cafè`") +
            """<trans-unit id="Native"><source>Value <ph id="1">%s</ph></source><target>Valor <ph id="1">%d</ph></target></trans-unit>""")}""";
        var file = Path.Combine(_workspace.Path, Catalog);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, System.Text.Encoding.Latin1.GetBytes(xml));

        var result = await RunAsync("--base", baseline, "--head", Commit());

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            [
                $"{Catalog}:Code [es]: code spans missing from target: ['café'].",
                $"{Catalog}:Native [es]: inline XLIFF markup differs from source.",
            ],
            result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    [RequiresTools(["git"])]
    public async Task ReportsExplicitlyEmptyVsCodeTargetAndSkipsAbsentTarget()
    {
        var baseline = Commit();
        Write(ExtensionCatalog, Document(
            Unit("views.empty", "Loading AppHosts...", "") +
            """<trans-unit id="views.absent"><source>Loading AppHosts...</source></trans-unit>""", "pl", "bundle"));

        var result = await RunAsync("--base", baseline);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(
            $"{ExtensionCatalog}:views.empty [pl]: translation is empty; `yarn run localize` rejects an empty <target>, so remove the element to leave the string untranslated.",
            result.StandardError.Trim());
        Assert.Equal("Checked 1 changed XLF source/target pairs in 1 files.", result.StandardOutput.Trim());
    }

    private static string Document(string units, string language = "es", string original = "Messages") =>
        $"""<xliff xmlns="urn:oasis:names:tc:xliff:document:1.2" version="1.2"><file original="{original}" source-language="en" target-language="{language}"><body>{units}</body></file></xliff>""";

    private static string Unit(string id, string source, string target, string state = "translated") =>
        $"""<trans-unit id="{id}"><source>{SecurityElement.Escape(source)}</source><target state="{state}">{SecurityElement.Escape(target)}</target></trans-unit>""";

    private string Git(params string[] args) => GitCli.Run(_workspace.Path, args);

    private void Write(string path, string contents)
    {
        var file = Path.Combine(_workspace.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }

    private string Commit()
    {
        Git("add", "--all");
        Git("commit", "--quiet", "--allow-empty", "-m", "Test snapshot");
        return Git("rev-parse", "HEAD");
    }

    private Task<ProcessResult> RunAsync(params string[] arguments) =>
        TestProcessRunner.RunAsync(_output, Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", ["run", s_appPath, "--", .. arguments], _workspace.Path);
}
