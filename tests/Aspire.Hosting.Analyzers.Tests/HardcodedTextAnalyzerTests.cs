// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using Aspire.Localization.Analyzers;
using Microsoft.CodeAnalysis.Testing;

namespace Aspire.Hosting.Analyzers.Tests;

[TestClass]
public class HardcodedTextAnalyzerTests
{
    private const string TestSinks = """
        # Sinks used by the test sources below.
        Sample.Ui.Show(message)
        Sample.Ui.Prompt(title, message)
        Sample.Ui.Markup(markup); markup
        Sample.Ui.Error(message); markup=allowMarkup
        Sample.Ui.Step(text)
        Sample.Ui.Columns(columns)
        Sample.Ui.Panel(content)
        Sample.IWriter.Error(message); markup=allowMarkup
        Sample.IConsole.Write(text)
        Sample.UiExtensions.Toast(caption)
        Sample.BaseDialog.Open(header)
        Sample.Card..ctor(caption)
        Sample.IDialog.Open(header)
        Sample.Options.Description
        """;

    private const string TestApis = """
        namespace Sample
        {
            public static class Ui
            {
                public static void Show(string message, string id = "") { }
                public static void Prompt(string title, string? message) { }
                public static void Markup(string markup) { }
                public static void Error(string message, bool allowMarkup = false) { }
                public static void Step(Text text) { }
                public static void Columns(params string[] columns) { }
                public static void Panel(object content) { }
            }

            public interface IWriter
            {
                void Error(string message, bool allowMarkup = false);
            }

            public sealed class Writer : IWriter
            {
                public void Error(string text, bool markup = false) { }
            }

            public sealed class Text
            {
                public Text(string value) { }
            }

            public interface IConsole
            {
                void Write(string text);
            }

            public sealed class Console : IConsole
            {
                public void Write(string value) { }
            }

            public static class UiExtensions
            {
                public static void Toast(this IConsole console, string caption) { }
            }

            public class BaseDialog
            {
                public virtual void Open(string header) { }
            }

            public sealed class DerivedDialog : BaseDialog
            {
                public override void Open(string header) { }
            }

            public interface IDialog
            {
                void Open(string header);
            }

            public class DialogBase : IDialog
            {
                public virtual void Open(string header) { }
            }

            public sealed class CustomDialog : DialogBase
            {
                public override void Open(string title) { }
            }

            public sealed class Card
            {
                public Card(string name, string caption) { }
            }

            public sealed class Options
            {
                public string? Description { get; set; }
                public string? Name { get; set; }
            }

            public static class Strings
            {
                public static string Saved => "localized";
            }
        }
        """;

    [TestMethod]
    public async Task ReportsLiteralsPassedToSinkParameters()
    {
        var test = CreateTest("""
            using Sample;

            Ui.Show({|#0:"Resource saved."|}, id: "not-a-sink");
            Ui.Prompt({|#1:"Delete"|}, {|#2:"This can't be undone."|});
            """,
            Expected(0, "Resource saved.", "Ui.Show(message)"),
            Expected(1, "Delete", "Ui.Prompt(title)"),
            Expected(2, "This can't be undone.", "Ui.Prompt(message)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task IgnoresValuesWithoutHardcodedText()
    {
        var test = CreateTest("""
            using Sample;

            var name = args.Length > 0 ? args[0] : string.Empty;
            const string Format = "{0}";

            Ui.Show(Strings.Saved);
            Ui.Show(name);
            Ui.Show(nameof(Ui));
            Ui.Show($"{name}");
            Ui.Show(Format);
            Ui.Markup("[bold]{0}[/]");
            Ui.Markup("{0}[bold {1}]{2}[/]");
            Ui.Show("--");
            Ui.Show(nameof(Ui) + ".");
            Ui.Show($"{nameof(Ui)}:");
            Ui.Show($"{nameof(Ui) + "."}");
            Ui.Show(string.Format("{0}", "apphost.cs"));
            Ui.Show("x");
            Ui.Show("");
            Ui.Prompt(name, null);
            """);

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsTextInComposedStrings()
    {
        var test = CreateTest("""
            using Sample;

            var name = args.Length > 0 ? args[0] : string.Empty;
            var ok = args.Length > 1;
            string? maybe = args.Length > 2 ? args[2] : null;
            const string Saved = "Saved";

            Ui.Show({|#0:$"Failed to start {name}."|});
            Ui.Show({|#1:"Started " + name|});
            Ui.Show(ok ? name : {|#2:"Not started"|});
            Ui.Show(maybe ?? {|#3:"Unknown resource"|});
            Ui.Show(string.Format({|#4:"Stopped {0}"|}, name));
            Ui.Show($"{(ok ? {|#5:"Running"|} : name)}");
            Ui.Show({|#6:Saved|});
            Ui.Show(args.Length switch { 0 => {|#7:"No arguments"|}, _ => name });
            Ui.Show(ok ? {|#8:"Old text"|} : {|#9:"New text"|});
            Ui.Show(string.Join(" ", {|#10:"First warning."|}, {|#11:"Second warning."|}));
            Ui.Show(string.Join(" ", new[] { {|#12:"Third warning."|}, name }));
            Ui.Show({|#15:"{\"message\":\"Connection failed\"}"|});
            Ui.Show(string.Format({|#16:"{{Warning}} {0}"|}, name));
            Ui.Show(string.Format({|#17:"{{0:Warning}}"|}, name));
            Ui.Show(string.Concat((string[])[{|#13:"Fourth warning."|}, name]));
            Ui.Step(new Text({|#14:"Deploying the resource"|}));
            Ui.Show({|#18:$"{{0:Warning}} {name}"|});
            Ui.Columns({|#19:"Resource name"|}, {|#20:"Description"|});
            """,
            Expected(0, "Failed to start {0}.", "Ui.Show(message)"),
            Expected(1, "Started {0}", "Ui.Show(message)"),
            Expected(2, "Not started", "Ui.Show(message)"),
            Expected(3, "Unknown resource", "Ui.Show(message)"),
            Expected(4, "Stopped {0}", "Ui.Show(message)"),
            Expected(5, "Running", "Ui.Show(message)"),
            Expected(6, "Saved", "Ui.Show(message)"),
            Expected(7, "No arguments", "Ui.Show(message)"),
            Expected(8, "Old text", "Ui.Show(message)"),
            Expected(9, "New text", "Ui.Show(message)"),
            Expected(10, "First warning.", "Ui.Show(message)"),
            Expected(11, "Second warning.", "Ui.Show(message)"),
            Expected(12, "Third warning.", "Ui.Show(message)"),
            Expected(13, "Fourth warning.", "Ui.Show(message)"),
            Expected(14, "Deploying the resource", "Ui.Step(text)"),
            Expected(15, "{\"message\":\"Connection failed\"}", "Ui.Show(message)"),
            Expected(16, "{{Warning}} {0}", "Ui.Show(message)"),
            Expected(17, "{{0:Warning}}", "Ui.Show(message)"),
            Expected(18, "{{0:Warning}} {0}", "Ui.Show(message)"),
            Expected(19, "Resource name", "Ui.Columns(columns)"),
            Expected(20, "Description", "Ui.Columns(columns)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsPropertyAssignments()
    {
        var test = CreateTest("""
            using Sample;

            var options = new Options { Description = {|#0:"Restarts the resource."|}, Name = "restart" };
            options.Description = {|#1:"Stops the resource."|};
            options.Name = "stop";
            options.Description ??= {|#2:"Starts the resource."|};
            options.Description += {|#3:" Waits for dependencies."|};
            """,
            Expected(0, "Restarts the resource.", "Options.Description"),
            Expected(1, "Stops the resource.", "Options.Description"),
            Expected(2, "Starts the resource.", "Options.Description"),
            Expected(3, " Waits for dependencies.", "Options.Description"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsImplementationsOverridesExtensionsAndConstructors()
    {
        var test = CreateTest("""
            using Sample;

            var console = new Sample.Console();
            console.Write({|#0:"Written through the implementation."|});
            ((IConsole)console).Write({|#1:"Written through the interface."|});
            console.Toast({|#2:"Toast message"|});
            new DerivedDialog().Open({|#3:"Settings"|});
            _ = new Card("card-id", {|#4:"Card caption"|});
            new CustomDialog().Open({|#5:"Custom title"|});
            """,
            Expected(0, "Written through the implementation.", "IConsole.Write(text)"),
            Expected(1, "Written through the interface.", "IConsole.Write(text)"),
            Expected(2, "Toast message", "UiExtensions.Toast(caption)"),
            Expected(3, "Settings", "BaseDialog.Open(header)"),
            Expected(4, "Card caption", "Card(caption)"),
            Expected(5, "Custom title", "IDialog.Open(header)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task StripsMarkupOnlyForMarkupSinks()
    {
        var test = CreateTest("""
            using Sample;

            var allowMarkup = args.Length > 0;

            Ui.Markup("[dim]{0}[/]");
            Ui.Markup({|#0:"[bold]Trace:[/] {0}"|});
            Ui.Show({|#1:"[Connection failed]"|});
            Ui.Markup({|#2:"[[Warning]]"|});
            Ui.Error({|#3:"[Connection failed]"|});
            Ui.Error("[red]{0}[/]", allowMarkup: true);
            Ui.Error("[red]{0}[/]", allowMarkup);
            Ui.Error({|#4:"[red]{0}[/]"|}, false);
            new Writer().Error("[red]{0}[/]", true);
            new Writer().Error({|#5:"[red]{0}[/]"|});
            """,
            Expected(0, "[bold]Trace:[/] {0}", "Ui.Markup(markup)"),
            Expected(1, "[Connection failed]", "Ui.Show(message)"),
            Expected(2, "[[Warning]]", "Ui.Markup(markup)"),
            Expected(3, "[Connection failed]", "Ui.Error(message)"),
            Expected(4, "[red]{0}[/]", "Ui.Error(message)"),
            Expected(5, "[red]{0}[/]", "IWriter.Error(message)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task SkipsExcludedFilesAndText()
    {
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>("""
            using Sample;

            var name = args.Length > 0 ? args[0] : string.Empty;

            Ui.Show("  nix profile upgrade aspire-cli");
            Ui.Show($"[[DEBUG]] Step {name}");
            Ui.Show({|#0:"nix profile upgrade aspire-cli now"|});
            Ui.Show({|#1:"Before [[DEBUG]]"|});
            """ + "\n" + TestApis,
            [
                Expected(0, "nix profile upgrade aspire-cli now", "Ui.Show(message)"),
                Expected(1, "Before [[DEBUG]]", "Ui.Show(message)")
            ],
            includeAspireHostingReference: false);
        test.TestState.Sources.Add(("Tools/SampleOutput.cs", """
            static class SampleOutput
            {
                public static void Run() => Sample.Ui.Show("Sample text for a smoke test.");
            }
            """));
        test.TestState.AdditionalFiles.Add((HardcodedTextSinkCatalog.FileName, TestSinks + """

            !file Tools/SampleOutput.cs
            # A shell command.
            !text nix profile upgrade aspire-cli
            !text-prefix [[DEBUG]]
            """));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsNothingWithoutSinkFile()
    {
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>("""
            Sample.Ui.Show("Resource saved.");
            """ + "\n" + TestApis, [], includeAspireHostingReference: false);

        await test.RunAsync();
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("# No sinks configured.")]
    public async Task ReportModeMarksMissingOrEmptyCatalogAsIncomplete(string? catalog)
    {
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>("""
            Sample.Ui.Show("Resource saved.");
            """ + "\n" + TestApis,
            [new DiagnosticResult(HardcodedTextAnalyzer.s_reportStatus).WithArguments(0, 1)],
            includeAspireHostingReference: false,
            isAspirePolyglotCompatible: null);
        test.TestState.AnalyzerConfigFiles.Add(("/.globalconfig", """
            is_global = true
            build_property.AspireHardcodedTextReportDir = reports
            """));
        if (catalog is not null)
        {
            test.TestState.AdditionalFiles.Add((HardcodedTextSinkCatalog.FileName, catalog));
        }

        await test.RunAsync();
    }

    [TestMethod]
    public async Task RepositorySinkListReportsHostingCommands()
    {
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>("""
            using Aspire.Hosting;
            using Aspire.Hosting.ApplicationModel;

            var builder = DistributedApplication.CreateBuilder(args);

            builder.AddContainer("container", "image")
                .WithCommand("reset", {|#0:"Reset data"|}, _ => System.Threading.Tasks.Task.FromResult(CommandResults.Failure({|#1:"Reset failed."|})),
                    new CommandOptions { Description = {|#2:"Deletes all stored data."|} });
            """,
            [
                Expected(0, "Reset data", "ResourceBuilderExtensions.WithCommand(displayName)"),
                Expected(1, "Reset failed.", "CommandResults.Failure(errorMessage)"),
                Expected(2, "Deletes all stored data.", "CommandOptions.Description"),
            ]);

        test.TestState.AdditionalFiles.Add((HardcodedTextSinkCatalog.FileName, File.ReadAllText(GetRepositorySinkFilePath())));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task RepositorySinkListReportsRootCommandDescriptions()
    {
        // The test compilation doesn't reference System.CommandLine, so declare the members the sink list names.
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>("""
            var root = new System.CommandLine.RootCommand({|#0:"Generates schema files."|});

            namespace System.CommandLine
            {
                public class Command
                {
                    public Command(string name, string? description = null) { }
                }

                public class RootCommand : Command
                {
                    public RootCommand(string description = "") : base("root", description) { }
                }
            }
            """,
            [
                Expected(0, "Generates schema files.", "RootCommand(description)"),
            ]);

        test.TestState.AdditionalFiles.Add((HardcodedTextSinkCatalog.FileName, File.ReadAllText(GetRepositorySinkFilePath())));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsHardcodedTextInCollectionSpread()
    {
        var test = CreateTest("""
            using Sample;

            Ui.Columns([args[0], .. new[] { {|#0:"Spread column"|} }]);
            """,
            Expected(0, "Spread column", "Ui.Columns(columns)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsOnlySinkTargetsInNestedDeconstruction()
    {
        var test = CreateTest("""
            using Sample;

            var options = new Options();
            (options.Name, (options.Description, _)) = ("Internal name", ({|#0:"Visible description"|}, 42));
            """,
            Expected(0, "Visible description", "Options.Description"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task UsesReceiverTypeToResolveInheritedInterfaceSinks()
    {
        var test = CreateTest("""
            using Sample;

            var writer = new ChildWriter();
            ((ParentWriter)writer).Write("Not a configured sink");
            writer.Write({|#0:"Visible text"|});
            new ParentWriter().Write("Not a configured sink either");

            class ParentWriter
            {
                public void Write(string message) { }
            }

            class ChildWriter : ParentWriter, IConsole { }
            """,
            Expected(0, "Visible text", "IConsole.Write(text)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task IgnoresMarkupAttributeHolesButReportsVisibleHoles()
    {
        var test = CreateTest("""
            using Sample;

            var useFirst = args.Length > 0;
            Ui.Markup($"[link={(useFirst ? "https://example.com/first" : "https://example.com/second")}]{(useFirst ? {|#0:"First page"|} : {|#1:"Second page"|})}[/]");
            Ui.Markup($"[[{(useFirst ? {|#2:"First choice"|} : {|#3:"Second choice"|})}]]");
            """,
            Expected(0, "First page", "Ui.Markup(markup)"),
            Expected(1, "Second page", "Ui.Markup(markup)"),
            Expected(2, "First choice", "Ui.Markup(markup)"),
            Expected(3, "Second choice", "Ui.Markup(markup)"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsOnlyReturnedTextFromConfiguredMessageFactory()
    {
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>("""
            _ = Sample.Messages.Create(args.Length);
            _ = Sample.Messages.Other();

            namespace Sample
            {
                public static class Messages
                {
                    public static string Create(int reason)
                    {
                        var detail = reason switch
                        {
                            0 => {|#0:"Try again."|},
                            _ => {|#1:"Contact support."|}
                        };
                        var overwritten = "Never displayed.";
                        overwritten = Other();
                        return $"{detail} {overwritten}";
                    }

                    public static string Other() => "Not a configured factory.";
                }
            }
            """,
            [
                Expected(0, "Try again.", "Messages.Create return"),
                Expected(1, "Contact support.", "Messages.Create return"),
            ],
            includeAspireHostingReference: false);
        test.TestState.AdditionalFiles.Add((HardcodedTextSinkCatalog.FileName, "Sample.Messages.Create; return"));

        await test.RunAsync();
    }

    [TestMethod]
    public async Task ReportsTextInsideNestedSinkOnce()
    {
        // The Card is walked for Ui.Panel too, but its caption belongs to the Card constructor.
        var test = CreateTest("""
            using Sample;

            var id = args[0];
            Ui.Panel(new Card(id, {|#0:"Nested caption"|}));
            Ui.Panel(new Text({|#1:"Wrapped text"|}));
            """,
            Expected(0, "Nested caption", "Card(caption)"),
            Expected(1, "Wrapped text", "Ui.Panel(content)"));

        await test.RunAsync();
    }

    [TestMethod]
    public void ParseCollectsErrorsAndKeepsHashInText()
    {
        var catalog = HardcodedTextSinkCatalog.Parse("""
            # A comment.
            Sample.Ui.Show(message); mark
            Sample.Ui.Show(message
            Sample.Ui.Show()
            Show
            !nothing here
            !text C#
            Sample.Options.Description
            """);

        Assert.AreSequenceEqual(
            [
                "line 2: unknown option 'mark': 'Sample.Ui.Show(message); mark'",
                "line 3: unbalanced or trailing parentheses: 'Sample.Ui.Show(message'",
                "line 4: no parameter names: 'Sample.Ui.Show()'",
                "line 5: expected Namespace.Type.Member: 'Show'",
                "line 6: unknown or empty exclusion: '!nothing here'"
            ],
            catalog.Errors);
        Assert.IsTrue(catalog.IsExcludedText("C#"));
        Assert.IsFalse(catalog.IsExcludedText("C"));
    }

    [TestMethod]
    public void RepositorySinkListHasNoErrors()
    {
        var catalog = HardcodedTextSinkCatalog.Parse(File.ReadAllText(GetRepositorySinkFilePath()));

        Assert.IsEmpty(catalog.Errors);
    }

    [TestMethod]
    public void RepositorySinkListHostingEntriesExist()
    {
        // A renamed API would otherwise drop out of the report silently, so check that every Aspire.Hosting
        // entry still names a real member and parameter.
        var catalog = HardcodedTextSinkCatalog.Parse(File.ReadAllText(GetRepositorySinkFilePath()));
        var hostingAssembly = typeof(DistributedApplication).Assembly;
        const BindingFlags AllMembers = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        var hostingEntries = catalog.Entries.Where(e => e.TypeName.StartsWith("Aspire.Hosting.", StringComparison.Ordinal)).ToList();
        Assert.IsNotEmpty(hostingEntries);

        foreach (var (typeName, memberName, parameters) in hostingEntries)
        {
            var type = hostingAssembly.GetType(typeName);
            Assert.IsTrue(type is not null, $"Type '{typeName}' wasn't found.");

            if (parameters is null)
            {
                Assert.IsTrue(type.GetProperty(memberName, AllMembers) is not null, $"Property '{typeName}.{memberName}' wasn't found.");
                continue;
            }

            MethodBase[] methods = memberName == ".ctor"
                ? type.GetConstructors(AllMembers)
                : type.GetMethods(AllMembers).Where(m => m.Name == memberName).ToArray();
            Assert.IsTrue(methods.Length > 0, $"Member '{typeName}.{memberName}' wasn't found.");

            foreach (var parameter in parameters)
            {
                Assert.IsTrue(methods.Any(m => m.GetParameters().Any(p => p.Name == parameter)), $"Parameter '{parameter}' wasn't found on '{typeName}.{memberName}'.");
            }
        }
    }

    private static Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerTest<HardcodedTextAnalyzer, DefaultVerifier> CreateTest(string source, params DiagnosticResult[] expected)
    {
        var test = AnalyzerTest.Create<HardcodedTextAnalyzer>(source + "\n" + TestApis, expected, includeAspireHostingReference: false);
        test.TestState.AdditionalFiles.Add((HardcodedTextSinkCatalog.FileName, TestSinks));
        return test;
    }

    private static DiagnosticResult Expected(int location, string text, string sink) =>
        new DiagnosticResult(HardcodedTextAnalyzer.s_hardcodedText).WithLocation(location).WithArguments(text, sink);

    private static string GetRepositorySinkFilePath() => Path.Combine(AppContext.BaseDirectory, HardcodedTextSinkCatalog.FileName);
}
