// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Aspire.Shared.DotnetWatch;

namespace Aspire.Hosting.Dotnet.Tests.Watch;

public class MSBuildQueryOutputTests
{
    private const string Result = """
        {
          "Properties": {
            "Name": "a \"{\" b",
            "Other": "é"
          },
          "Items": {
            "ProjectReference": [
              { "Identity": "../Library/Library.csproj" }
            ]
          }
        }
        """;

    [Theory]
    [InlineData("", "")]
    [InlineData("A notice.\n", "\nAnother notice.\n")]
    [InlineData("A notice that mentions {braces} and {\"json\": 1}.\n", "\n{ \"Properties\": {} }")]
    [InlineData("{\n", "}")]
    [InlineData("é: ", " trailing")]
    public void ReadsTheResultAmongOtherOutput(string before, string after)
    {
        using var document = MSBuildQueryOutput.Parse(before + Result + after);

        Assert.Equal("a \"{\" b", document.RootElement.GetProperty("Properties").GetProperty("Name").GetString());
        Assert.Equal("é", document.RootElement.GetProperty("Properties").GetProperty("Other").GetString());
        Assert.Equal("../Library/Library.csproj", document.RootElement.GetProperty("Items").GetProperty("ProjectReference")[0].GetProperty("Identity").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("error MSB1009: Project file does not exist.")]
    [InlineData("{ \"Other\": {} }")]
    [InlineData("{ \"Properties\": { \"Name\": \"cut")]
    public void OutputWithoutAResultIsRejected(string output)
    {
        Assert.Throws<JsonException>(() => MSBuildQueryOutput.Parse(output));
    }
}
