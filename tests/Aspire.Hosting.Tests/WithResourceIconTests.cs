// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using Aspire.Hosting.Utils;

namespace Aspire.Hosting.Tests;

[Trait("Partition", "3")]
public class WithResourceIconTests(ITestOutputHelper outputHelper)
{
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16"><circle r="8"/></svg>""";

    [Theory]
    [InlineData("app.svg")]
    [InlineData("app.SVG")]
    public void WithResourceIcon_EmbedsSvgRelativeToAppHost(string fileName)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create(configureOptions: options => options.ProjectDirectory = workspace.Path);
        File.WriteAllText(Path.Combine(workspace.Path, fileName), Svg);

        var resource = builder.AddContainer("app", "image").WithIconName("Database").WithResourceIcon(fileName);
        var annotation = Assert.Single(resource.Resource.Annotations.OfType<ResourceIconAnnotation>());
        Assert.Equal(Svg, annotation.IconSvg);
        Assert.Equal(string.Empty, annotation.IconName);

        resource.WithIconName("Box");
        annotation = Assert.Single(resource.Resource.Annotations.OfType<ResourceIconAnnotation>());
        Assert.Null(annotation.IconSvg);
        Assert.Equal("Box", annotation.IconName);
    }

    [Fact]
    public void WithResourceIcon_DecodesUtf8WithByteOrderMark()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var path = Path.Combine(workspace.Path, "app.svg");
        const string svg = """<?xml version="1.0" encoding="UTF-8"?><svg xmlns="http://www.w3.org/2000/svg"><title>Café</title></svg>""";
        File.WriteAllText(path, svg, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var resource = builder.AddContainer("app", "image").WithResourceIcon(path);

        Assert.Equal(svg, Assert.Single(resource.Resource.Annotations.OfType<ResourceIconAnnotation>()).IconSvg);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64 * 1024 + 1)]
    public void WithResourceIcon_RejectsInvalidSize(int length)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var path = Path.Combine(workspace.Path, "app.svg");
        // Pad a valid document so only the size is wrong.
        File.WriteAllText(path, length == 0 ? string.Empty : Svg + new string(' ', length - Svg.Length));
        var resource = builder.AddContainer("app", "image");

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.Equal("Resource icons must be non-empty and no larger than 64 KiB. (Parameter 'iconPath')", exception.Message);
        Assert.Empty(resource.Resource.Annotations.OfType<ResourceIconAnnotation>());
    }

    [Theory]
    [InlineData("app.png")]
    [InlineData("app.ico")]
    [InlineData("app.svgz")]
    [InlineData("app.html")]
    public void WithResourceIcon_RejectsNonSvgFiles(string fileName)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var path = Path.Combine(workspace.Path, fileName);
        File.WriteAllText(path, Svg);
        var resource = builder.AddContainer("app", "image");

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.Equal("Resource icons must be SVG files. (Parameter 'iconPath')", exception.Message);
    }

    [Theory]
    [InlineData("not markup")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg"><circle r="8"></svg>""")]
    [InlineData("""<svg><circle r="8"/></svg>""")]
    [InlineData("""<html xmlns="http://www.w3.org/1999/xhtml"><body/></html>""")]
    [InlineData("""<!DOCTYPE svg [<!ENTITY a "aaaa">]><svg xmlns="http://www.w3.org/2000/svg"><text>&a;</text></svg>""")]
    public void WithResourceIcon_RejectsInvalidSvg(string content)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var path = Path.Combine(workspace.Path, "app.svg");
        File.WriteAllText(path, content);
        var resource = builder.AddContainer("app", "image");

        Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.Empty(resource.Resource.Annotations.OfType<ResourceIconAnnotation>());
    }

    [Fact]
    public void WithResourceIcon_RejectsMissingArguments()
    {
        using var builder = TestDistributedApplicationBuilder.Create();
        var resource = builder.AddContainer("app", "image");
        Assert.Throws<ArgumentNullException>(() => resource.WithResourceIcon(null!));
        Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(" "));
        Assert.Throws<FileNotFoundException>(() => resource.WithResourceIcon("missing-icon.svg"));
    }
}
