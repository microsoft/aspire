// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Cli.Documentation.Docs;
using Aspire.Cli.Mcp.Tools;
using Aspire.Cli.Tests.TestServices;
using Microsoft.AspNetCore.InternalTesting;
using ModelContextProtocol.Protocol;

namespace Aspire.Cli.Tests.Mcp;

public class GetDocToolTests
{
    [Fact]
    public async Task GetDocTool_CallToolAsync_AppendsSourceLineWhenDocHasSourceUrl()
    {
        var indexService = new TestDocsIndexService(
        [
            new DocsListItem { Slug = "redis", Title = "Redis", Summary = "Redis summary", SourceUrl = "https://aspire.dev/redis/" }
        ]);
        var tool = new GetDocTool(indexService);

        var result = await tool.CallToolAsync(CreateContext("redis"), CancellationToken.None).DefaultTimeout();

        Assert.True(result.IsError is null or false);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal(
            "# Redis\n\nRedis summary\n\nThis is test content for the document.\n\nSource: <https://aspire.dev/redis/>",
            text);
    }

    [Fact]
    public async Task GetDocTool_CallToolAsync_ReturnsContentUnchangedWhenDocHasNoSourceUrl()
    {
        var indexService = new TestDocsIndexService(
        [
            new DocsListItem { Slug = "help-option", Title = "Help Option", Summary = "Shows help." }
        ]);
        var tool = new GetDocTool(indexService);

        var result = await tool.CallToolAsync(CreateContext("help-option"), CancellationToken.None).DefaultTimeout();

        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal("# Help Option\n\nShows help.\n\nThis is test content for the document.", text);
    }

    private static CallToolContext CreateContext(string slug)
        => CallToolContextTestHelper.Create(new Dictionary<string, JsonElement>
        {
            ["slug"] = JsonSerializer.SerializeToElement(slug)
        });
}
