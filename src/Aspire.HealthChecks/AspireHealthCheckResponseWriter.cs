// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.HealthChecks;

/// <summary>
/// A health check response writer that formats health check results in a way that Aspire can parse and display individual checks.
/// </summary>
/// <remarks>
/// This response writer formats the health check results as a JSON object with the following structure:
/// <list type="table">
/// <item>
/// <term>status</term>
/// <description>The overall <see cref="HealthStatus"/> of the health report, serialized as a string.</description>
/// </item>
/// <item>
/// <term>totalDuration</term>
/// <description>The total duration of all health checks, serialized as a string.</description>
/// </item>
/// <item>
/// <term>entries</term>
/// <description>
/// An object whose properties are the individual health check names. Each property value is an object with:
/// <list type="table">
/// <item>
/// <term>status</term>
/// <description>The status of the individual check, serialized as a string.</description>
/// </item>
/// <item>
/// <term>duration</term>
/// <description>The duration of the individual check, serialized as a string.</description>
/// </item>
/// <item>
/// <term>description</term>
/// <description>The optional description associated with the check result.</description>
/// </item>
/// <item>
/// <term>exception</term>
/// <description>The message from any exception thrown during the check, or <c>null</c> if none occurred.</description>
/// </item>
/// <item>
/// <term>data</term>
/// <description>The optional data dictionary attached to the check result, or <c>null</c> if no data is present.</description>
/// </item>
/// </list>
/// </description>
/// </item>
/// </list>
///
/// <example>
/// In your service's Program.cs:
/// <code lang="C#">
/// var builder = WebApplication.CreateBuilder(args);
///
/// // Register all your health checks
/// builder.Services.AddHealthChecks()
///     .AddCheck("database", () => HealthCheckResult.Healthy("Database is responsive"))
///     .AddCheck("blob_storage", () => HealthCheckResult.Healthy("Blob storage is accessible"))
///     .AddCheck("cache", () => HealthCheckResult.Healthy("Cache is connected"));
///
/// var app = builder.Build();
///
/// // Map a single endpoint with the Aspire response writer
/// app.MapHealthChecks("/health", new HealthCheckOptions
/// {
///     ResponseWriter = AspireHealthCheckResponseWriter.WriteResponse
/// });
/// </code>
///
/// Then in your AppHost's Program.cs:
/// <code lang="C#">
/// var backend = builder.AddProject&lt;Projects.Backend&gt;("backend")
///                      .WithHttpHealthCheck("/health");
/// </code>
/// </example>
/// </remarks>
public static class AspireHealthCheckResponseWriter
{
    // Utf8JsonWriter is used instead of reflection-based JsonSerializer so the writer works with trimming and native AOT,
    // and so arbitrary HealthCheckResult.Data values can be written without failing the whole response.
    private static readonly JsonWriterOptions s_writerOptions = new() { Indented = true };

    /// <summary>
    /// Writes the health check response in a format that Aspire can parse to display individual health checks.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="report">The health report containing all health check results.</param>
    /// <returns>A task that represents the asynchronous write operation.</returns>
    /// <remarks>
    /// Values in <see cref="HealthReportEntry.Data"/> that are strings, booleans, or finite numbers are written as JSON values.
    /// Other values, including non-finite floating-point numbers, are written using their invariant string representation.
    /// </remarks>
    public static Task WriteResponse(HttpContext context, HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("status", report.Status.ToString());
            writer.WriteString("totalDuration", report.TotalDuration.ToString());
            writer.WriteStartObject("entries");

            foreach (var (name, entry) in report.Entries)
            {
                writer.WriteStartObject(name);
                writer.WriteString("status", entry.Status.ToString());
                writer.WriteString("duration", entry.Duration.ToString());

                if (entry.Description is not null)
                {
                    writer.WriteString("description", entry.Description);
                }

                if (entry.Exception is not null)
                {
                    writer.WriteString("exception", entry.Exception.Message);
                }

                if (entry.Data.Count > 0)
                {
                    writer.WriteStartObject("data");
                    foreach (var (key, value) in entry.Data)
                    {
                        writer.WritePropertyName(key);
                        WriteDataValue(writer, value);
                    }
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.Body.WriteAsync(buffer.WrittenMemory, context.RequestAborted).AsTask();
    }

    private static void WriteDataValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case byte or sbyte or short or ushort or int:
                writer.WriteNumberValue(Convert.ToInt32(value, CultureInfo.InvariantCulture));
                break;
            case uint or long:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case ulong ul:
                writer.WriteNumberValue(ul);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            // JSON has no representation for NaN or infinity, so those fall through to the string representation.
            case double d when double.IsFinite(d):
                writer.WriteNumberValue(d);
                break;
            case float f when float.IsFinite(f):
                writer.WriteNumberValue(f);
                break;
            case IFormattable formattable:
                writer.WriteStringValue(formattable.ToString(format: null, CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }
}