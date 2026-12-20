// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;
using AnalyzeCiFailure;

namespace Infrastructure.Tests;

/// <summary>Pins explicit enum wire names and rejects unsupported numeric or case-insensitive values.</summary>
[TestClass, UsesVerify]
public sealed partial class AnalyzeCiFailureEnumTests
{
    [TestMethod]
    [DataRow("""{"verdict":"unrecognized"}""")]
    [DataRow("""{"verdict":0}""")]
    [DataRow("""{"verdict":"0"}""")]
    [DataRow("""{"verdict":"FlakyTest"}""")]
    [DataRow("""{"verdict":"FLAKY-TEST"}""")]
    [DataRow("""{"failed_jobs":[{"classification":"unrecognized"}]}""")]
    [DataRow("""{"failed_jobs":[{"classification":0}]}""")]
    [DataRow("""{"failed_tests":[{"classification":"flaky-test"}]}""")]
    [DataRow("""{"failed_tests":[{"classification":0}]}""")]
    public void AnalysisContractRejectsUnknownOrNonWireClassifications(string json)
    {
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<AnalysisReport>(CiFailureJson.Parse(json)));
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("\"0\"")]
    [DataRow("\"unrecognized\"")]
    public void ClosedVocabulariesRejectNumbersAndUnknownStrings(string json)
    {
        var value = CiFailureJson.Parse(json);
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<RunScope>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<EvidenceState>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<CandidateHistoryState>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<AnalysisVerdict>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<JobClassification>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<TestClassification>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<CauseType>(value));
        Assert.Throws<JsonException>(() => CiFailureJson.ToContract<TestArtifactFormat>(value));
    }

    [TestMethod]
    public async Task ClosedVocabulariesKeepTheirExplicitWireNames()
    {
        var projection = new
        {
            scopes = Enum.GetValues<RunScope>(),
            evidence = Enum.GetValues<EvidenceState>(),
            history = Enum.GetValues<CandidateHistoryState>(),
            verdicts = Enum.GetValues<AnalysisVerdict>(),
            jobs = Enum.GetValues<JobClassification>(),
            tests = Enum.GetValues<TestClassification>(),
            causes = Enum.GetValues<CauseType>(),
            formats = Enum.GetValues<TestArtifactFormat>(),
        };

        await Verifier.Verify(CiFailureJson.Serialize(projection), "json").UseDirectory("Snapshots");
    }
}
