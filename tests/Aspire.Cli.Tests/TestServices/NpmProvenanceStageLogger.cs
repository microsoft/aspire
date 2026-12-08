// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Cli.Npm;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests.TestServices;

internal sealed class NpmProvenanceStageLogger : ILoggerProvider, ILogger
{
    private readonly object _lock = new();
    private string? _stage;

    public string Stage
    {
        get
        {
            lock (_lock)
            {
                return _stage ?? "unknown";
            }
        }
    }

    public ILoggerFactory CreateFactory() =>
        LoggerFactory.Create(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(this));

    public ILogger CreateLogger(string categoryName) =>
        categoryName == typeof(SigstoreNpmProvenanceChecker).FullName ? this : NullLogger.Instance;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Debug or LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (state is not IReadOnlyList<KeyValuePair<string, object?>> properties)
        {
            return;
        }

        // Use only the unformatted template; never retain the log arguments or exception.
        var template = properties.FirstOrDefault(property => property.Key == "{OriginalFormat}").Value as string;
        var stage = (logLevel, template) switch
        {
            (LogLevel.Debug, "Attestation fetch failed for {PackageSpecifier}") => "attestation-fetch",
            (LogLevel.Debug, "SLSA bundle extraction failed for {PackageSpecifier}: {Outcome}") => "slsa-bundle-extraction",
            (LogLevel.Debug, "Failed to deserialize Sigstore bundle for {PackageSpecifier}") => "sigstore-bundle-deserialization",
            (LogLevel.Warning, "Could not parse GitHub owner/repo from expected source repository: {ExpectedSourceRepository}") => "source-repository-parsing",
            (LogLevel.Warning, "Sigstore verification failed for {PackageSpecifier}: {FailureReason}") => "sigstore-verification-rejected",
            (LogLevel.Warning, "Sigstore verification threw an exception for {PackageSpecifier}") => "sigstore-verification-threw",
            (LogLevel.Debug, "Signed npm subject verification failed for {PackageSpecifier}: {Outcome}") => "signed-subject-verification",
            (LogLevel.Debug, "Failed to extract provenance data from verified result for {PackageSpecifier}") => "verified-provenance-extraction",
            (LogLevel.Debug, "Provenance verification for {PackageSpecifier} completed with outcome {Outcome}") => "provenance-field-verification",
            _ => null
        };

        if (stage is not null)
        {
            lock (_lock)
            {
                _stage = _stage is null || _stage == stage ? stage : "unknown";
            }
        }
    }

    public void Dispose() { }
}
