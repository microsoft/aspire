// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using Json.Schema;
using Xunit;

namespace Aspire.Microsoft.DurableTask.AzureManaged.Tests;

public class ConfigurationSchemaTests
{
    private static readonly string s_schemaPath = Path.Combine(
        AppContext.BaseDirectory, "ConfigurationSchema.json");

    // ConfigurationSchema.json doesn't declare $schema, so pin JsonSchema.Net to Draft 7 and use a
    // fresh registry per call to avoid "Overwriting registered schemas is not permitted" errors.
    private static BuildOptions CreateBuildOptions() =>
        new() { Dialect = Dialect.Draft07, SchemaRegistry = new SchemaRegistry() };

    [Fact]
    public void SchemaFileExists()
    {
        Assert.True(File.Exists(s_schemaPath), $"Schema file not found at {s_schemaPath}");
    }

    [Fact]
    public void ValidJsonConfigPassesValidation()
    {
        var schema = JsonSchema.FromFile(s_schemaPath, CreateBuildOptions());

        using var validConfig = JsonDocument.Parse("""
            {
              "Aspire": {
                "Microsoft": {
                  "DurableTask": {
                    "AzureManaged": {
                      "ConnectionString": "Endpoint=http://localhost:8080;Authentication=None;TaskHub=MyHub",
                      "DisableHealthChecks": false,
                      "DisableTracing": false
                    }
                  }
                }
              }
            }
            """);

        var results = schema.Evaluate(validConfig.RootElement);
        Assert.True(results.IsValid);
    }

    [Theory]
    [InlineData("""{"Aspire": { "Microsoft": { "DurableTask": { "AzureManaged": { "DisableHealthChecks": "notabool"}}}}}""", "Value is \"string\" but should be \"boolean\"")]
    [InlineData("""{"Aspire": { "Microsoft": { "DurableTask": { "AzureManaged": { "DisableTracing": "notabool"}}}}}""", "Value is \"string\" but should be \"boolean\"")]
    public void InvalidJsonConfigFailsValidation(string json, string expectedError)
    {
        var schema = JsonSchema.FromFile(s_schemaPath, CreateBuildOptions());

        using var config = JsonDocument.Parse(json);
        var results = schema.Evaluate(config.RootElement, new EvaluationOptions { OutputFormat = OutputFormat.List });

        Assert.False(results.IsValid);
        Assert.NotNull(results.Details);
        Assert.Contains(expectedError, results.Details.SelectMany(detail => detail.Errors?.Values.AsEnumerable() ?? []));
    }
}
