// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using System.Text.Json.Nodes;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Checks exact positive GitHub identifier decoding without coercion or precision loss.</summary>
[TestClass]
public sealed class AnalyzeCiFailureGitHubJsonTests
{
    [TestMethod]
    [DataRow("1", 1L)]
    [DataRow("9007199254740993", 9007199254740993L)]
    [DataRow("9223372036854775807", long.MaxValue)]
    public void UpstreamIdsPreserveExactPositiveIntegers(string json, long expected)
    {
        var node = JsonNode.Parse(json);
        using var document = JsonDocument.Parse(json);

        Assert.IsTrue(GitHubJson.TryReadId(node, out var id));
        Assert.AreEqual(expected, id);
        Assert.AreEqual(expected, GitHubJson.ReadRequiredId(node));
        Assert.AreEqual(expected, GitHubJson.ReadRequiredId(document.RootElement));
    }

    [TestMethod]
    [DataRow("null")]
    [DataRow("false")]
    [DataRow("{}")]
    [DataRow("[]")]
    [DataRow("\"123\"")]
    [DataRow("0")]
    [DataRow("-1")]
    [DataRow("1.0")]
    [DataRow("1e1")]
    [DataRow("1.5")]
    [DataRow("9223372036854775808")]
    public void UpstreamIdsRejectCoercionAndOverflow(string json)
    {
        var node = JsonNode.Parse(json);
        using var document = JsonDocument.Parse(json);

        Assert.IsFalse(GitHubJson.TryReadId(node, out _));
        Assert.ThrowsExactly<ValidationException>(() => GitHubJson.ReadRequiredId(node));
        Assert.ThrowsExactly<ValidationException>(() => GitHubJson.ReadRequiredId(document.RootElement));
    }
}
