// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using Aspire.Cli.Npm;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Tests;

public class NpmProvenanceStageLoggerTests
{
    [Theory]
    [InlineData(LogLevel.Debug, "Attestation fetch failed for {PackageSpecifier}", "attestation-fetch")]
    [InlineData(LogLevel.Debug, "SLSA bundle extraction failed for {PackageSpecifier}: {Outcome}", "slsa-bundle-extraction")]
    [InlineData(LogLevel.Debug, "Failed to deserialize Sigstore bundle for {PackageSpecifier}", "sigstore-bundle-deserialization")]
    [InlineData(LogLevel.Warning, "Could not parse GitHub owner/repo from expected source repository: {ExpectedSourceRepository}", "source-repository-parsing")]
    [InlineData(LogLevel.Warning, "Sigstore verification failed for {PackageSpecifier}: {FailureReason}", "sigstore-verification-rejected")]
    [InlineData(LogLevel.Warning, "Sigstore verification threw an exception for {PackageSpecifier}", "sigstore-verification-threw")]
    [InlineData(LogLevel.Debug, "Signed npm subject verification failed for {PackageSpecifier}: {Outcome}", "signed-subject-verification")]
    [InlineData(LogLevel.Debug, "Failed to extract provenance data from verified result for {PackageSpecifier}", "verified-provenance-extraction")]
    [InlineData(LogLevel.Debug, "Provenance verification for {PackageSpecifier} completed with outcome {Outcome}", "provenance-field-verification")]
    public void MapsExactTerminalTemplateToStage(LogLevel level, string template, string expectedStage)
    {
        using var provider = new NpmProvenanceStageLogger();
        using var factory = provider.CreateFactory();
        var logger = factory.CreateLogger<SigstoreNpmProvenanceChecker>();

        WriteEvent(logger, level, template);
        WriteEvent(logger, level, template);

        Assert.Equal(expectedStage, provider.Stage);
    }

    [Fact]
    public void MissingMatchingEventLeavesStageUnknown()
    {
        using var provider = new NpmProvenanceStageLogger();
        using var factory = provider.CreateFactory();
        var logger = factory.CreateLogger<SigstoreNpmProvenanceChecker>();

        Assert.Equal("unknown", provider.Stage);
        WriteEvent(factory.CreateLogger("OtherCategory"), LogLevel.Debug, "Attestation fetch failed for {PackageSpecifier}");
        WriteEvent(logger, LogLevel.Warning, "Attestation fetch failed for {PackageSpecifier}");
        WriteEvent(logger, LogLevel.Debug, "Attestation fetch failed for example@1.0.0");
        WriteEvent(logger, LogLevel.Debug, "Fetching attestations from {Url}");

        Assert.Equal("unknown", provider.Stage);
    }

    [Fact]
    public void ConflictingEventsLeaveStageUnknownEvenAfterAnotherMatch()
    {
        using var provider = new NpmProvenanceStageLogger();
        using var factory = provider.CreateFactory();
        var logger = factory.CreateLogger<SigstoreNpmProvenanceChecker>();

        WriteEvent(logger, LogLevel.Debug, "Attestation fetch failed for {PackageSpecifier}");
        WriteEvent(logger, LogLevel.Warning, "Sigstore verification threw an exception for {PackageSpecifier}");
        Assert.Equal("unknown", provider.Stage);

        WriteEvent(logger, LogLevel.Debug, "Attestation fetch failed for {PackageSpecifier}");
        Assert.Equal("unknown", provider.Stage);
    }

    [Fact]
    public async Task RecordsBundleExtractionStageFromChecker()
    {
        using var provider = new NpmProvenanceStageLogger();
        using var factory = provider.CreateFactory();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("invalid JSON") };
        using var client = new HttpClient(new MockHttpMessageHandler(response));
        var checker = new SigstoreNpmProvenanceChecker(client, factory.CreateLogger<SigstoreNpmProvenanceChecker>(),
            (_, _, _, _) => throw new InvalidOperationException("Verification must not run for malformed attestations."));

        var result = await checker.VerifyProvenanceAsync("example", "1.0.0", "https://github.com/example/example",
            ".github/workflows/publish.yml", "example-build-type", null, null, TestContext.Current.CancellationToken);

        Assert.Equal(ProvenanceVerificationOutcome.AttestationParseFailed, result.Outcome);
        Assert.Equal("slsa-bundle-extraction", provider.Stage);
    }

    private static void WriteEvent(ILogger logger, LogLevel level, string template)
    {
        // The stage depends on structured metadata, not rendered text or exception details.
        KeyValuePair<string, object?>[] state = [new("{OriginalFormat}", template)];
        logger.Log(level, default, state, new InvalidOperationException("not for assertion output"),
            (_, _) => throw new InvalidOperationException("The logger must not render the event."));
    }
}
