// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Cli.Templating;
using Microsoft.DotNet.RemoteExecutor;

namespace Aspire.Cli.Tests.Templating;

public class TemplateSourceConfigurationTests(ITestOutputHelper outputHelper)
{
    [Theory]
    [InlineData(true, "../escape")]
    [InlineData(false, "../project/templates")]
    public void ValidateRepositoryPathRejectsLogicalEscapeRegardlessOfWorkingDirectory(bool volumeRoot, string path)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        var options = new RemoteInvokeOptions();
        options.StartInfo.WorkingDirectory = volumeRoot
            ? Path.GetPathRoot(workspace.Path)!
            : workspace.CreateDirectory("project").FullName;

        using (RemoteExecutor.Invoke(static repositoryPath =>
        {
            Assert.Throws<TemplateSourceConfigurationException>(() =>
                TemplateSourceConfiguration.ValidateRepositoryPath(repositoryPath, "templateSources.example.path"));
        }, path, options))
        {
        }
    }

    [Theory]
    [InlineData(".", ".")]
    [InlineData("./templates", "templates")]
    [InlineData("templates/../api", "api")]
    [InlineData("templates/sub/../..", ".")]
    public void RepositoryRelativePathAllowsNormalizationWithinRoot(string path, string expected)
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;

        Assert.Equal(expected, TemplateSource.GetRepositoryRelativePath(path, root));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("templates/../../escape")]
    [InlineData("./../escape")]
    public void RepositoryRelativePathRejectsLogicalEscapeAtVolumeRoot(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;

        Assert.Throws<TemplateDiscoveryException>(() => TemplateSource.GetRepositoryRelativePath(path, root));
    }

    [Theory]
    [InlineData("\"/absolute/path\"", "templateSources.example")]
    [InlineData("\"https://example.test/templates\"", "templateSources.example")]
    [InlineData("{}", "templateSources.example")]
    [InlineData("""{"path":"relative"}""", "templateSources.example")]
    [InlineData("""{"ref":"main"}""", "templateSources.example")]
    [InlineData("""{"repository":false}""", "templateSources.example.repository")]
    [InlineData("""{"repository":"http://example.test/repo"}""", "templateSources.example.repository")]
    [InlineData("""{"repository":"https://example.test/repo","ref":42}""", "templateSources.example.ref")]
    [InlineData("""{"repository":"https://example.test/repo","path":"../escape"}""", "templateSources.example.path")]
    [InlineData("""{"repository":"https://example.test/repo","displayName":42}""", "templateSources.example.displayName")]
    [InlineData("""{"repository":"https://example.test/repo","displayName":false}""", "templateSources.example.displayName")]
    [InlineData("""{"repository":"https://example.test/repo","displayName":{}}""", "templateSources.example.displayName")]
    [InlineData("""{"repository":"https://example.test/repo","displayName":"Team\nTemplates"}""", "templateSources.example.displayName")]
    public void ParseRejectsInvalidCompleteSourceWithSettingPath(string json, string settingPath)
    {
        using var document = JsonDocument.Parse(json);
        var exception = Assert.Throws<TemplateSourceConfigurationException>(() =>
            TemplateSourceConfiguration.Parse(document.RootElement, "templateSources.example", requireComplete: true));
        Assert.Contains($"'{settingPath}'", exception.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"ref":"release/17.0"}""")]
    [InlineData("""{"path":"templates/api"}""")]
    [InlineData("""{"ref":"main","path":"templates"}""")]
    public void ParsePermitsIncompleteObjectsOnlyDuringEditing(string json)
    {
        using var document = JsonDocument.Parse(json);
        var source = TemplateSourceConfiguration.Parse(document.RootElement, "templateSources.example", requireComplete: false);
        Assert.Null(source.Template);
        Assert.Throws<TemplateSourceConfigurationException>(() =>
            TemplateSourceConfiguration.Parse(document.RootElement, "templateSources.example", requireComplete: true));
    }

    [Fact]
    public void ParseAcceptsAbsoluteLocalPathObject()
    {
        var directory = Path.GetFullPath(".");
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { path = directory }));
        var source = TemplateSourceConfiguration.Parse(document.RootElement, "templateSources.example", requireComplete: true);
        Assert.Equal(new TemplateSource(directory, null, null), source.Template);
    }

    [Theory]
    [InlineData("""{"repository":"https://example.test/repo","ref":null,"path":null}""")]
    [InlineData("""{"Repository":"https://example.test/repo","Ref":null,"Path":null}""")]
    [InlineData("""{"repository":"https://example.test/repo","futureFeature":{"enabled":true}}""")]
    public void ParseUsesConfigurationDeserializationConventions(string json)
    {
        using var document = JsonDocument.Parse(json);

        var source = TemplateSourceConfiguration.Parse(document.RootElement, "templateSources.example", requireComplete: true);

        Assert.Equal(new TemplateSource(".", "https://example.test/repo", null), source.Template);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" ", null)]
    [InlineData("Company [templates]", "Company [templates]")]
    public void ParsePreservesOptionalDisplayNameWithoutChangingLocation(string? displayName, string? expected)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            repository = "https://example.test/repo",
            DisplayName = displayName
        }));

        var source = TemplateSourceConfiguration.Parse(document.RootElement, "templateSources.example", requireComplete: true);

        Assert.Equal(expected, source.DisplayName);
        Assert.Equal(new TemplateSource(".", "https://example.test/repo", null), source.Template);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".leading.dot")]
    [InlineData("name:with:colons")]
    [InlineData("name\n")]
    public void ValidateNameRejectsAmbiguousConfigKeys(string name) =>
        Assert.Throws<TemplateSourceConfigurationException>(() => TemplateSourceConfiguration.ValidateName(name));

    [Fact]
    public void ValidateEditKeyReportsCompleteDeleteCommandForStringSource()
    {
        var settings = JsonNode.Parse("""{"templateSources":{"team":"https://example.test/templates"}}""")!.AsObject();

        var previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            var exception = Assert.Throws<TemplateSourceConfigurationException>(() =>
                TemplateSourceConfiguration.ValidateEditKey(settings, "templateSources.team.repository"));

            const string deleteCommand = "aspire config delete templateSources.team --global";
            var commandStart = exception.Message.IndexOf("aspire config delete", StringComparison.Ordinal);
            Assert.True(commandStart >= 0);
            Assert.StartsWith(deleteCommand, exception.Message[commandStart..], StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }
}
