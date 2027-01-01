// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Xml;
using Aspire.Dashboard.Model;
using Aspire.Hosting.Resources;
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
        const string svg = """<?xml version="1.0" encoding="UTF-8"?><svg xmlns="http://www.w3.org/2000/svg"><title>Café</title></svg>""";
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "app.svg", svg, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        resource.WithResourceIcon(path);

        Assert.Equal(svg, Assert.Single(resource.Resource.Annotations.OfType<ResourceIconAnnotation>()).IconSvg);
    }

    [Fact]
    public void WithResourceIcon_FollowsSymbolicLink()
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "target.svg", Svg);
        var link = Path.Combine(workspace.Path, "link.svg");
        try
        {
            File.CreateSymbolicLink(link, path);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // Windows requires extra privileges to create symbolic links.
            Assert.Skip($"Cannot create symbolic links in this environment: {ex.Message}");
        }

        resource.WithResourceIcon(link);

        Assert.Equal(Svg, Assert.Single(resource.Resource.Annotations.OfType<ResourceIconAnnotation>()).IconSvg);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(ResourceIconLimits.MaxSvgBytes + 1)]
    public void WithResourceIcon_RejectsInvalidSize(int length)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        // Pad a valid document so only the size is wrong.
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "app.svg", length == 0 ? string.Empty : Svg + new string(' ', length - Svg.Length));

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.StartsWith(string.Format(CultureInfo.CurrentCulture, MessageStrings.ResourceIconInvalidSize, 64), exception.Message);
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
        var (resource, path) = AddResourceWithIconFile(workspace, builder, fileName, Svg);

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.StartsWith(MessageStrings.ResourceIconNotSvgFile, exception.Message);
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
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "app.svg", content);

        Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.Empty(resource.Resource.Annotations.OfType<ResourceIconAnnotation>());
    }

    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("utf-16")]
    public void WithResourceIcon_RejectsOtherEncodings(string encodingName)
    {
        var svg = $"""<?xml version="1.0" encoding="{encodingName}"?><svg xmlns="http://www.w3.org/2000/svg"><title>Café</title></svg>""";
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "app.svg", svg, Encoding.GetEncoding(encodingName));

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.StartsWith(MessageStrings.ResourceIconNotUtf8, exception.Message);
        Assert.Empty(resource.Resource.Annotations.OfType<ResourceIconAnnotation>());
    }

    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("utf-16")]
    public void WithResourceIcon_RejectsOtherDeclaredEncodings(string encodingName)
    {
        // The file itself is UTF-8, so only the declaration is wrong.
        var svg = $"""<?xml version="1.0" encoding="{encodingName}"?><svg xmlns="http://www.w3.org/2000/svg"><title>Café</title></svg>""";
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "app.svg", svg);

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.StartsWith(string.Format(CultureInfo.CurrentCulture, MessageStrings.ResourceIconDeclaresOtherEncoding, encodingName), exception.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithResourceIcon_RejectsUtf16WithoutByteOrderMark(bool bigEndian)
    {
        using var workspace = TemporaryWorkspace.Create(outputHelper);
        using var builder = TestDistributedApplicationBuilder.Create();
        // ASCII characters in UTF-16 are also valid UTF-8, with a NUL next to each character.
        var (resource, path) = AddResourceWithIconFile(workspace, builder, "app.svg", Svg, new UnicodeEncoding(bigEndian, byteOrderMark: false));

        var exception = Assert.Throws<ArgumentException>(() => resource.WithResourceIcon(path));
        Assert.IsType<XmlException>(exception.InnerException);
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

    private static (IResourceBuilder<ContainerResource> Resource, string Path) AddResourceWithIconFile(
        TemporaryWorkspace workspace, IDistributedApplicationBuilder builder, string fileName, string content, Encoding? encoding = null)
    {
        var path = Path.Combine(workspace.Path, fileName);
        File.WriteAllText(path, content, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return (builder.AddContainer("app", "image"), path);
    }
}
