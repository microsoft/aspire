// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Infrastructure.Tests;

/// <summary>Checks diagnostic redaction, Unicode limits and inert rendering of untrusted text.</summary>
[TestClass]
public sealed class AnalyzeCiFailureTextTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LongNonSecretPrefixesAreSanitizedWithinTheProcessingBudget(bool metadata)
    {
        var text = string.Concat(Enumerable.Repeat("a-", 10000));
        _ = AnalyzeCiFailure.DiagnosticTextSanitizer.Sanitize("warmup");
        var started = Stopwatch.GetTimestamp();

        var sanitized = metadata
            ? AnalyzeCiFailure.DiagnosticTextSanitizer.SanitizeRunMetadata(text, limit: 4000)
            : AnalyzeCiFailure.DiagnosticTextSanitizer.Sanitize(text, limit: 4000);
        var elapsed = Stopwatch.GetElapsedTime(started);

        Assert.AreEqual(string.Concat(Enumerable.Repeat("a-", 2000)), sanitized);
        Assert.IsTrue(elapsed < TimeSpan.FromSeconds(5), $"Sanitizing 20,000 characters took {elapsed}.");
    }

    [TestMethod]
    [DataRow("{prefix}token=secret", "{prefix}token=[REDACTED]")]
    [DataRow("{prefix}token='secret'", "{prefix}token='[REDACTED]'")]
    [DataRow("{prefix}token=\"secret\"", "{prefix}token=\"[REDACTED]\"")]
    [DataRow("\"{prefix}token\": \"secret\"", "\"{prefix}token\": \"[REDACTED]\"")]
    [DataRow("'{prefix}token': 'secret'", "'{prefix}token': '[REDACTED]'")]
    [DataRow("{prefix}ConnectionString=Server=db;Password=secret", "{prefix}ConnectionString=[REDACTED]")]
    [DataRow("{prefix}ConnectionString='Server=db;Password=secret'", "{prefix}ConnectionString='[REDACTED]'")]
    [DataRow("{prefix}ConnectionStrings__db=\"Server=db;Password=secret\"", "{prefix}ConnectionStrings__db=\"[REDACTED]\"")]
    [DataRow("{prefix}ConnectionStrings__db=Server=db;Password=secret", "{prefix}ConnectionStrings__db=[REDACTED]")]
    public void LongSettingPrefixesDoNotWeakenSecretRedaction(string input, string expected)
    {
        var prefix = new string('a', 500) + "_";
        input = input.Replace("{prefix}", prefix, StringComparison.Ordinal);
        expected = expected.Replace("{prefix}", prefix, StringComparison.Ordinal);

        Assert.AreEqual(expected, AnalyzeCiFailure.DiagnosticTextSanitizer.Sanitize(input));
        Assert.AreEqual(expected, AnalyzeCiFailure.DiagnosticTextSanitizer.SanitizeRunMetadata(input, int.MaxValue));
    }

    [TestMethod]
    public void FocusedLogsPrioritizeActualAssertionsOverPassingTestsAndGenericNoise()
    {
        var noise = string.Join('\n', Enumerable.Range(1, count: 250).Select(index =>
            $"2026-10-29T01:00:00Z   \u2714 passing test {index} handles failed operations\nordinary failed operation {index}"));
        var focused = AnalyzeCiFailure.WorkflowRunEvidenceCollector.FocusLogs(
            $"AssertionError: early failure\n{noise}\nAssertionError [ERR_ASSERTION]: Lock holder failed: signal=SIGTERM\nnull !== 0\n##[error]Process completed with exit code 1.\n");

        Assert.Contains("AssertionError: early failure", focused, StringComparison.Ordinal);
        Assert.Contains("AssertionError [ERR_ASSERTION]: Lock holder failed: signal=SIGTERM", focused, StringComparison.Ordinal);
        Assert.Contains("null !== 0", focused, StringComparison.Ordinal);
        Assert.IsTrue(focused.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length <= 150);
    }

    [TestMethod]
    [DataRow("AssertionError [ERR_ASSERTION]: web entered FailedToStart")]
    [DataRow("AssertionError: web entered FailedToStart")]
    public void FocusedLogsRetainNodeAssertionBeforeTheFinalExitAnnotation(string assertion)
    {
        var log = $"""
            setup
            before assertion
            2026-10-20T04:02:02Z {assertion}
                at file:///workspace/NuxtApp/verify.mjs:19:20
            generatedMessage: false
            context six
            context seven
            context eight
            omitted gap
            final context ten
            final context eleven
            final context twelve
            ##[error]Process completed with exit code 1.
            cleanup
            """.ReplaceLineEndings("\n");

        var focused = AnalyzeCiFailure.WorkflowRunEvidenceCollector.FocusLogs(log);

        Assert.AreEqual(
            $"""
            1-setup
            2-before assertion
            3:2026-10-20T04:02:02Z {assertion}
            4-    at file:///workspace/NuxtApp/verify.mjs:19:20
            5-generatedMessage: false
            6-context six
            7-context seven
            8-context eight
            --
            10-final context ten
            11-final context eleven
            12-final context twelve
            13:##[error]Process completed with exit code 1.
            14-cleanup
            """.ReplaceLineEndings("\n") + "\n",
            focused);
    }

    [TestMethod]
    [DataRow("Fix ConnectionString: preserve named configuration", "Fix ConnectionString: [REDACTED]", "Fix ConnectionString: preserve named configuration")]
    [DataRow("ConnectionString=Server=db;Password=secret", "ConnectionString=[REDACTED]", "ConnectionString=[REDACTED]")]
    [DataRow("ConnectionStrings__db='Server=db;Password=secret'", "ConnectionStrings__db='[REDACTED]'", "ConnectionStrings__db='[REDACTED]'")]
    [DataRow("\"ConnectionStrings\": \"Server=db\"", "\"ConnectionStrings\": \"[REDACTED]\"", "\"ConnectionStrings\": \"[REDACTED]\"")]
    public void DiagnosticTextAndRunMetadataPreserveTheirConnectionStringPolicies(string input, string diagnostic, string metadata)
    {
        Assert.AreEqual(diagnostic, AnalyzeCiFailure.DiagnosticTextSanitizer.Sanitize(input));
        Assert.AreEqual(metadata, AnalyzeCiFailure.DiagnosticTextSanitizer.SanitizeRunMetadata(input, int.MaxValue));
    }

    [TestMethod]
    [DataRow(null, "null")]
    [DataRow("null", "null")]
    [DataRow("\"\"", "")]
    [DataRow("\"null\"", "null")]
    [DataRow("\"line\\n\\\"quoted\\\"\\\\tail\"", "line\n\"quoted\"\\tail")]
    [DataRow("\"\\u003cT\\u003e\"", "<T>")]
    [DataRow("\"\\uD83D\\uDE00\"", "\U0001f600")]
    [DataRow("10.0", "10.0")]
    [DataRow("1e1", "1e1")]
    [DataRow("9007199254740993", "9007199254740993")]
    [DataRow("123.000000000000000001", "123.000000000000000001")]
    [DataRow("1e-400", "1e-400")]
    [DataRow("true", "true")]
    [DataRow("false", "false")]
    [DataRow("""[1,"text",false,null]""", """[1,"text",false,null]""")]
    [DataRow("""{ "x": [1, true, null], "s": "text" }""", """{"x":[1,true,null],"s":"text"}""")]
    public void ValueTextDecodesStringsAndPreservesOtherJsonRepresentations(string? json, string expected)
    {
        var node = json is null ? null : AnalyzeCiFailure.CiFailureJson.Parse(json);

        Assert.AreEqual(expected, AnalyzeCiFailure.CiFailureJson.GetValueText(node));
    }

    [TestMethod]
    public void ValueTextPreservesTheJsonRepresentationOfNonStringBackedValues()
    {
        var node = JsonValue.Create('x');

        Assert.AreEqual("\"x\"", AnalyzeCiFailure.CiFailureJson.GetValueText(node));
    }

    [TestMethod]
    [DataRow(null, "")]
    [DataRow("null", "")]
    [DataRow("false", "")]
    [DataRow("\"false\"", "false")]
    [DataRow("\"null\"", "null")]
    [DataRow("\"\"", "")]
    [DataRow("\"value\\u0000\\n\"", "value\0\n")]
    [DataRow("true", "true")]
    [DataRow("0", "0")]
    [DataRow("1e1", "1e1")]
    [DataRow("[]", "[]")]
    [DataRow("""{"value":false}""", """{"value":false}""")]
    public void RequiredReasonTextRejectsMissingNullAndNonStringValues(string? json, string expected)
    {
        var value = json is null ? null : JsonNode.Parse(json);
        var document = new JsonObject { ["job_id"] = "123", ["classification"] = "code-issue" };
        if (json is not null)
        {
            document["reason"] = value?.DeepClone();
        }
        if (value?.GetValueKind() == JsonValueKind.String)
        {
            Assert.AreEqual(expected, AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.ProposedJobDecision>(document.ToJsonString()).Reason);
        }
        else
        {
            Assert.ThrowsExactly<AnalyzeCiFailure.ValidationException>(() =>
                AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.ProposedJobDecision>(document.ToJsonString()));
        }
    }

    [TestMethod]
    [DataRow("main\0\n\n", "main")]
    [DataRow("ma\0in", "main")]
    [DataRow("\0flaky-test\n", "flaky-test")]
    [DataRow("n\0ull\n", "null")]
    [DataRow(" main \n", " main ")]
    [DataRow("main\r\n", "main\r")]
    [DataRow("main\t", "main\t")]
    [DataRow("main\nmiddle\n", "main\nmiddle")]
    [DataRow("", "")]
    public void IdentityFieldsDoNotStripControlsOrCoerceNullText(string text, string formerlyNormalized)
    {
        var node = JsonValue.Create(text);

        Assert.AreEqual(text, AnalyzeCiFailure.CiFailureJson.GetValueText(node));
        if (formerlyNormalized == "null")
        {
            Assert.ThrowsExactly<AnalyzeCiFailure.ValidationException>(() => AnalyzeCiFailure.TransientJson.Read<AnalyzeCiFailure.CollectedSubjectPr>(
                new JsonObject { ["number"] = "42", ["metadata"] = text }.ToJsonString()));
        }
        else
        {
            Assert.IsFalse(formerlyNormalized == "flaky-test"
                ? AnalyzeCiFailure.CiFailureJson.TryReadEnum<AnalyzeCiFailure.AnalysisVerdict>(text, out _)
                : AnalyzeCiFailure.CiFailureJson.TryReadEnum<AnalyzeCiFailure.RunScope>(text, out _));
        }
    }

    [TestMethod]
    public void DurableValueTextTranslatesMalformedUnicode()
    {
        var node = JsonNode.Parse("\"bad\\ud800\"");

        var exception = Assert.ThrowsExactly<JsonException>(() => AnalyzeCiFailure.CiFailureJson.GetValueText(node));

        Assert.AreEqual("JSON contains malformed Unicode text", exception.Message);
    }

    [TestMethod]
    [DataRow(500, 500, true)]
    [DataRow(501, 500, false)]
    [DataRow(238, 238, true)]
    [DataRow(239, 238, false)]
    public void TextLimitsCountUnicodeCodePoints(int count, int limit, bool expected)
    {
        var text = string.Concat(Enumerable.Repeat("\U0001f600", count));

        Assert.AreEqual(expected, AnalyzeCiFailure.CiFailureJson.Safe(JsonValue.Create(text), limit));
    }

    [TestMethod]
    [DataRow("\u0001")]
    [DataRow("\u200b")]
    [DataRow("\u2028")]
    [DataRow("\u2029")]
    [DataRow("\ufe00")]
    [DataRow("\U000e0041")]
    [DataRow("\U000e0100")]
    [DataRow("\U000e01ef")]
    public void RawTextRuleRejectsInvisibleCodePoints(string character)
    {
        // Entry sanitization strips these characters. Exercise the independent rule before
        // sanitization to catch supplementary-plane format/variation-selector regressions.
        var text = JsonValue.Create("before" + character + "after");

        Assert.IsFalse(AnalyzeCiFailure.CiFailureJson.Safe(text, max: 500));
        Assert.IsFalse(AnalyzeCiFailure.CiFailureJson.Safe(text, max: 500, multiline: true));
    }

    [TestMethod]
    [DataRow("\t")]
    [DataRow("\n")]
    public void OnlyMultilineFieldsAllowTabAndNewline(string character)
    {
        var text = JsonValue.Create("before" + character + "after");

        Assert.IsFalse(AnalyzeCiFailure.CiFailureJson.Safe(text, max: 500));
        Assert.IsTrue(AnalyzeCiFailure.CiFailureJson.Safe(text, max: 500, multiline: true));
    }
}
