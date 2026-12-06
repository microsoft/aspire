// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Xml.Linq;
using Aspire.TestUtilities;
using Xunit;

namespace Infrastructure.Tests;

public sealed class CliE2eAbComparisonTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("none", 0)]
    [InlineData("missing", 1)]
    [InlineData("duplicate", 1)]
    [InlineData("wrong-class", 1)]
    [InlineData("failed", 1)]
    [RequiresTools(["pwsh"])]
    public async Task ComparesEveryReplicaCaseMultisetAndRejectsLostOrChangedCases(string mutation, int expectedExit)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        string[] shortnames =
        [
            "Cli.EndToEnd-AppHostVersionTests",
            "Cli.EndToEnd-LocalDeploymentTestHelpersTests",
            "Cli.EndToEnd-ViteTestHelpersTests"
        ];
        string[] classes =
        [
            "Aspire.Cli.EndToEnd.Tests.Helpers.AppHostVersionTests",
            "Aspire.Cli.EndToEnd.Tests.Helpers.LocalDeploymentTestHelpersTests",
            "Aspire.Cli.EndToEnd.Tests.ViteTestHelpersTests"
        ];
        var target = "";
        foreach (var index in Enumerable.Range(0, 3))
        {
            WriteResult(shortnames[index], shortnames[index], classes[index]);
            foreach (var observation in Enumerable.Range(1, 3))
            {
                var control = $"{shortnames[index]}-AB-control-{observation}";
                WriteResult(control, control, classes[index]);
                var batchName = $"{string.Join('-', shortnames)}-AB-batch-{observation}";
                target = WriteResult(batchName, $"{shortnames[index]}-AB-batch-{observation}", classes[index]);
            }
        }
        if (mutation == "missing")
        {
            File.Delete(target);
        }
        else if (mutation != "none")
        {
            var document = XDocument.Load(target);
            var result = document.Descendants("UnitTestResult").Single();
            if (mutation == "duplicate")
            {
                result.AddAfterSelf(new XElement(result));
            }
            else
            {
                result.SetAttributeValue(mutation == "failed" ? "outcome" : "testName", mutation == "failed" ? "Failed" : "Wrong.Class.Case");
            }
            document.Save(target);
        }
        var report = Path.Combine(workspace.Path, "comparison.md");
        using var command = new PowerShellCommand(Path.Combine(RepoRoot.Path, "eng/scripts/compare-cli-e2e-ab.ps1"), output);
        var execution = await command.ExecuteAsync("-ArtifactsDirectory", $"\"{workspace.Path}\"", "-ReportPath", $"\"{report}\"");
        Assert.Equal(expectedExit, execution.ExitCode);
        if (expectedExit == 0)
        {
            Assert.Equal(9, File.ReadLines(report).Count(line => line.StartsWith("| Cli.EndToEnd-", StringComparison.Ordinal)));
        }

        string WriteResult(string artifact, string trxName, string classname)
        {
            var directory = Path.Combine(workspace.Path, $"logs-{artifact}-ubuntu-latest", "testresults");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{trxName}.trx");
            new XDocument(new XElement("TestRun", new XElement("Results",
                new XElement("UnitTestResult", new XAttribute("testName", $"{classname}.Case(value: \"quoted\")"), new XAttribute("outcome", "Passed"))))).Save(path);
            return path;
        }
    }
}
