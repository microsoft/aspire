// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using Aspire.TestUtilities;
using VerifyXunit;
using Xunit;

namespace Infrastructure.Tests;

public sealed partial class AnalyzeCiFailurePreparationTests
{
    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionStreamsOnlyTrxFiles()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "nested/results.trx", "<TestRun />");
            await WriteZipEntryAsync(archive, "ignored.txt", "ignored");
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath, outputDirectory, "10", "1024"]);

        Assert.Equal(0, result.ExitCode);
        var extractedFile = Assert.Single(Directory.GetFiles(outputDirectory));
        Assert.Equal("00001.trx", Path.GetFileName(extractedFile));
        Assert.Equal("<TestRun />", await File.ReadAllTextAsync(extractedFile));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionStreamsOnlyMochaResults()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "extension/.test-results/debug/mocha.json", """{"failures":[]}""");
            await WriteZipEntryAsync(archive, "extension/.test-results/debug/metadata.json", """{"ignored":true}""");
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath,
                outputDirectory,
                "10",
                "1024",
                "104857600",
                "",
                "mocha",
            ]);

        Assert.Equal(0, result.ExitCode);
        var extractedFile = Assert.Single(Directory.GetFiles(outputDirectory));
        Assert.Equal("00001.json", Path.GetFileName(extractedFile));
        Assert.Equal("""{"failures":[]}""", await File.ReadAllTextAsync(extractedFile));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionRejectsWrittenBytesAboveBudget()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "results.trx", new string('x', count: 11));
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath, outputDirectory, "10", "10"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("uncompressed data exceeds the 10-byte budget", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionRejectsDownloadedBytesAboveBudget()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "results.trx", "<TestRun />");
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath, outputDirectory, "10", "1024", "10"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("downloaded archive exceeds the 10-byte budget", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionRejectsDownloadedSizeMismatch()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "results.trx", "<TestRun />");
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");
        var expectedSize = new FileInfo(archivePath).Length + 1;

        var result = await RunExtractionAsync([archivePath,
                outputDirectory,
                "10",
                "1024",
                "104857600",
                expectedSize.ToString(),
            ]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "downloaded archive size does not match artifact metadata",
            result.Output,
            StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionRejectsExcessiveEntryCount()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "first.trx", "first");
            await WriteZipEntryAsync(archive, "second.trx", "second");
        }
        var archiveBytes = await File.ReadAllBytesAsync(archivePath);
        var endRecordOffset = archiveBytes.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        Assert.True(endRecordOffset >= 0);
        BinaryPrimitives.WriteUInt16LittleEndian(archiveBytes.AsSpan(endRecordOffset + 8, length: 2), value: 1);
        BinaryPrimitives.WriteUInt16LittleEndian(archiveBytes.AsSpan(endRecordOffset + 10, length: 2), value: 1);
        await File.WriteAllBytesAsync(archivePath, archiveBytes);
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath, outputDirectory, "1", "1024"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("archive contains more than the 1-entry budget", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionRejectsUnsafePaths()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            await WriteZipEntryAsync(archive, "../results.trx", "<TestRun />");
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath, outputDirectory, "10", "1024"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("archive contains an unsafe path", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    [RequiresTools(["bash", "python3"])]
    public async Task TestResultsArtifactExtractionRejectsUnsupportedFileTypes()
    {
        var archivePath = Path.Combine(_workspace.Path, "test-results.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("results.trx");
            entry.ExternalAttributes = unchecked((int)(0xA000u << 16));
            await using var stream = entry.Open();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync("target.trx");
        }
        var outputDirectory = Path.Combine(_workspace.Path, "extracted");

        var result = await RunExtractionAsync([archivePath, outputDirectory, "10", "1024"]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("archive contains an unsupported file type", result.Output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorBindsProducingJob()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(
            artifactsPath,
            """
            [
              {
                "id": 10,
                "name": "logs-Infrastructure-8-core-ubuntu-latest",
                "expired": false,
                "created_at": "2026-09-04T12:01:00Z",
                "size_in_bytes": 1024
              }
            ]
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)",
                "steps":[{"name":"Upload logs, and test results","conclusion":"success"}]
              },
              {"id":2,"name":"Tests / Build native CLI archive (Linux) / Build CLI (linux-x64)"}
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            """
            [{"id":10,"name":"logs-Infrastructure-8-core-ubuntu-latest","size_in_bytes":1024,"job":"Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)","format":"trx"}]
            """,
            result.Output.Trim());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorBindsExtensionE2eShardAndAttempt()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(
            artifactsPath,
            """
            [
              {
                "id": 10,
                "name": "extension-e2e-diagnostics-linux-x64-debug-attempt1",
                "expired": false,
                "created_at": "2026-09-04T12:01:00Z",
                "size_in_bytes": 1024
              },
              {
                "id": 20,
                "name": "extension-e2e-diagnostics-linux-x64-debug-attempt2",
                "expired": false,
                "created_at": "2026-09-04T12:01:00Z",
                "size_in_bytes": 2048
              }
            ]
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / VS Code extension E2E tests / VS Code extension E2E (Linux, debug)",
                "steps":[{"name":"Run extension E2E tests","conclusion":"failure"}]
              }
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
                "20",
                "1073741824",
                "104857600",
                "2",
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            """
            [{"id":20,"name":"extension-e2e-diagnostics-linux-x64-debug-attempt2","size_in_bytes":2048,"job":"Tests / VS Code extension E2E tests / VS Code extension E2E (Linux, debug)","format":"mocha"}]
            """,
            result.Output.Trim());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorAllowsMissingOptionalExtensionDiagnostics()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(artifactsPath, "[]");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [{
              "id":1,
              "name":"Run VS Code extension E2E tests / VS Code extension E2E (Linux, debug)",
              "steps":[{"name":"Install extension dependencies","conclusion":"failure"}]
            }]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]", result.Output.Trim());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorSkipsOversizedOptionalExtensionDiagnostics()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(
            artifactsPath,
            """
            [{
              "id":10,
              "name":"extension-e2e-diagnostics-linux-x64-debug-attempt1",
              "expired":false,
              "created_at":"2026-09-04T12:01:00Z",
              "size_in_bytes":104857601
            }]
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [{
              "id":1,
              "name":"Run VS Code extension E2E tests / VS Code extension E2E (Linux, debug)",
              "steps":[{"name":"Run extension E2E tests","conclusion":"failure"}]
            }]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]", result.Output.Trim());
    }

    [Theory]
    [InlineData("2", "100")]
    [InlineData("3", "10")]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorKeepsRequiredEvidenceWhenOptionalArtifactsExceedSharedBudget(
        string maxArtifacts,
        string maxTotalBytes)
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(
            artifactsPath,
            """
            [
              {
                "id":10,
                "name":"logs-Infrastructure-ubuntu-latest",
                "expired":false,
                "created_at":"2026-09-04T12:01:00Z",
                "size_in_bytes":4
              },
              {
                "id":20,
                "name":"extension-e2e-diagnostics-linux-x64-debug-attempt1",
                "expired":false,
                "created_at":"2026-09-04T12:01:00Z",
                "size_in_bytes":4
              },
              {
                "id":30,
                "name":"extension-e2e-diagnostics-linux-x64-command-palette-attempt1",
                "expired":false,
                "created_at":"2026-09-04T12:01:00Z",
                "size_in_bytes":4
              }
            ]
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / No-package tests / Infrastructure (ubuntu-latest)",
                "steps":[{"name":"Upload logs, and test results","conclusion":"success"}]
              },
              {
                "id":2,
                "name":"Run VS Code extension E2E tests / VS Code extension E2E (Linux, debug)"
              },
              {
                "id":3,
                "name":"Run VS Code extension E2E tests / VS Code extension E2E (Linux, command-palette)"
              }
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
                maxArtifacts,
                maxTotalBytes,
                "10",
                "1",
            ]);

        Assert.Equal(0, result.ExitCode);
        using var selected = JsonDocument.Parse(result.Output);
        Assert.Equal(2, selected.RootElement.GetArrayLength());
        Assert.Equal(10, selected.RootElement[0].GetProperty("id").GetInt32());
        Assert.Equal("trx", selected.RootElement[0].GetProperty("format").GetString());
        Assert.Equal("mocha", selected.RootElement[1].GetProperty("format").GetString());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorRejectsMissingArtifactForRecognizedTestJob()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(artifactsPath, "[]");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)",
                "steps":[{"name":"Upload logs, and test results","conclusion":"success"}]
              }
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "test result artifact is missing for a failed test job",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorRejectsRecognizedTestJobWithMalformedName()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(artifactsPath, "[]");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / malformed",
                "steps":[{"name":"Upload logs, and test results","conclusion":"success"}]
              }
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "failed test job name does not match the artifact naming contract",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorRecognizesTestJobBeforeUploadStepStarts()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(artifactsPath, "[]");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / No-package tests (regular, Aspire.Hosting.Docker.Tests, Hosting.Docker, Hosting.Docker, tests/Asp... / Hosting.Docker (ubuntu-latest)",
                "steps":[{"name":"Checkout code","conclusion":"failure"}]
              }
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "test result artifact is missing for a failed test job",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TestResultArtifactSelectorRejectsAmbiguousProducingJobs()
    {
        var artifactsPath = Path.Combine(_workspace.Path, "artifacts.json");
        await File.WriteAllTextAsync(
            artifactsPath,
            """
            [
              {
                "id": 10,
                "name": "logs-Infrastructure-ubuntu-latest",
                "expired": false,
                "created_at": "2026-09-04T12:01:00Z",
                "size_in_bytes": 1024
              }
            ]
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [
              {
                "id":1,
                "name":"Tests / No-package tests / Infrastructure (ubuntu-latest)",
                "steps":[{"name":"Upload logs, and test results","conclusion":"success"}]
              },
              {
                "id":2,
                "name":"Tests / No-package tests / Infrastructure (ubuntu-latest)",
                "steps":[{"name":"Upload logs, and test results","conclusion":"success"}]
              }
            ]
            """);

        var result = await RunSelectionAsync([artifactsPath,
                "2026-09-04T12:00:00Z",
                "2026-09-04T12:02:00Z",
                jobsPath,
            ]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(
            "test result artifact does not identify exactly one failed job",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq", "yq"])]
    public async Task TrustedTestFailureCollectorBindsProducingJob()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.trx"),
            """
            <TestRun>
              <Results>
                <UnitTestResult testName="Tests.Failed" outcome="Failed">
                  <Output>
                    <ErrorInfo>
                      <Message>boom</Message>
                      <StackTrace>frame</StackTrace>
                    </ErrorInfo>
                    <StdOut>stdout</StdOut>
                    <StdErr>stderr</StdErr>
                  </Output>
                </UnitTestResult>
              </Results>
            </TestRun>
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """
            [{"id":1,"name":"Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)"}]
            """);
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(
            testResultsDirectory.FullName,
            "Tests / No-package tests / Infrastructure (8-core-ubuntu-latest)",
            jobsPath,
            outputPath);

        Assert.Equal(0, result.ExitCode);
        await Verifier.Verify(await File.ReadAllTextAsync(outputPath), "json").UseDirectory("Snapshots");
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TrustedTestFailureCollectorReadsCompletedMochaFailures()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.json"),
            """
            {
              "tests": [{"fullTitle":"suite fails"}],
              "failures": [{
                "fullTitle":"suite fails",
                "err":{"name":"AssertionError","message":"expected ConnectionString=secret","stack":"frame"}
              }]
            }
            """);
        var jobName = "Tests / VS Code extension E2E tests / VS Code extension E2E (Linux, debug)";
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            $$"""[{"id":1,"name":{{JsonSerializer.Serialize(jobName)}}}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(testResultsDirectory.FullName, jobName, jobsPath, outputPath, "mocha");

        Assert.Equal(0, result.ExitCode);
        await Verifier.Verify(await File.ReadAllTextAsync(outputPath), "json").UseDirectory("Snapshots");
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TrustedTestFailureCollectorExcludesMochaHarnessFailures()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.json"),
            """
            {
              "tests": [{"fullTitle":"suite fails"}],
              "failures": [{
                "fullTitle":"suite fails",
                "err":{"name":"NoSuchSessionError","message":"browser crashed","stack":"frame"}
              }]
            }
            """);
        var jobName = "Tests / VS Code extension E2E tests / VS Code extension E2E (Linux, debug)";
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            $$"""[{"id":1,"name":{{JsonSerializer.Serialize(jobName)}}}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(testResultsDirectory.FullName, jobName, jobsPath, outputPath, "mocha");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]", (await File.ReadAllTextAsync(outputPath)).Trim());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TrustedTestFailureCollectorRetainsCompletedTestsAlongsideMochaHookFailures()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.json"),
            """
            {
              "tests": [{"fullTitle":"suite assertion"}],
              "failures": [
                {
                  "fullTitle":"suite assertion",
                  "err":{"name":"AssertionError","message":"expected true","stack":"frame"}
                },
                {
                  "fullTitle":"after each hook",
                  "err":{"name":"NoSuchSessionError","message":"browser crashed","stack":"frame"}
                }
              ]
            }
            """);
        var jobName = "Run VS Code extension E2E tests / VS Code extension E2E (Linux, debug)";
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            $$"""[{"id":1,"name":{{JsonSerializer.Serialize(jobName)}}}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(testResultsDirectory.FullName, jobName, jobsPath, outputPath, "mocha");

        Assert.Equal(0, result.ExitCode);
        Assert.Single(System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(outputPath))!.AsArray());
        await Verifier.Verify(await File.ReadAllTextAsync(outputPath), "json").UseDirectory("Snapshots");
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TrustedTestFailureCollectorAllowsMissingMochaResult()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        var jobName = "Run VS Code extension E2E tests / VS Code extension E2E (Linux, debug)";
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            $$"""[{"id":1,"name":{{JsonSerializer.Serialize(jobName)}}}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(testResultsDirectory.FullName, jobName, jobsPath, outputPath, "mocha");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]", (await File.ReadAllTextAsync(outputPath)).Trim());
    }

    [Fact]
    [RequiresTools(["bash", "jq"])]
    public async Task TrustedTestFailureCollectorRejectsMalformedMochaReport()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.json"),
            """{"tests":[]}""");
        var jobName = "Tests / VS Code extension E2E tests / VS Code extension E2E (Linux, debug)";
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            $$"""[{"id":1,"name":{{JsonSerializer.Serialize(jobName)}}}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(testResultsDirectory.FullName, jobName, jobsPath, outputPath, "mocha");

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(outputPath));
        Assert.Contains(
            "::error::Cannot parse test result 'extracted-results/8/00001.json' from artifact 8:",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq", "yq"])]
    public async Task TrustedTestFailureCollectorRejectsPartialEvidenceWhenAnyTrxIsMalformed()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.trx"),
            """
            <TestRun>
              <Results>
                <UnitTestResult testName="Tests.Failed" outcome="Failed" />
              </Results>
            </TestRun>
            """);
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00002.trx"),
            "<TestRun><");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """[{"id":1,"name":"Tests / No-package tests / Infrastructure (ubuntu-latest)"}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(
            testResultsDirectory.FullName,
            "Tests / No-package tests / Infrastructure (ubuntu-latest)",
            jobsPath,
            outputPath);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(outputPath));
        Assert.Contains(
            "::error::Cannot parse test result 'extracted-results/8/00002.trx' from artifact 8:",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq", "yq"])]
    public async Task TrustedTestFailureCollectorRejectsWellFormedXmlThatIsNotTrx()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.trx"),
            "<NotATrx />");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """[{"id":1,"name":"Tests / No-package tests / Infrastructure (ubuntu-latest)"}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(
            testResultsDirectory.FullName,
            "Tests / No-package tests / Infrastructure (ubuntu-latest)",
            jobsPath,
            outputPath);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(outputPath));
        Assert.Contains(
            "::error::Cannot parse test result 'extracted-results/8/00001.trx' from artifact 8:",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq", "yq"])]
    public async Task TrustedTestFailureCollectorRejectsArtifactWithoutTrx()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(Path.Combine(testResultsDirectory.FullName, "results.xml"), "<TestRun />");
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """[{"id":1,"name":"Tests / No-package tests / Infrastructure (ubuntu-latest)"}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(
            testResultsDirectory.FullName,
            "Tests / No-package tests / Infrastructure (ubuntu-latest)",
            jobsPath,
            outputPath);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(outputPath));
        Assert.Contains(
            "::error::Cannot read TRX results for artifact 8: no '*.trx' files were found in 'extracted-results/8'.",
            result.Output,
            StringComparison.Ordinal);
    }

    [Fact]
    [RequiresTools(["bash", "jq", "yq"])]
    public async Task TrustedTestFailureCollectorRejectsUnboundJobEvidence()
    {
        var testResultsDirectory = Directory.CreateDirectory(Path.Combine(_workspace.Path, "test-results"));
        await File.WriteAllTextAsync(
            Path.Combine(testResultsDirectory.FullName, "00001.trx"),
            """
            <TestRun>
              <Results>
                <UnitTestResult testName="Tests.Failed" outcome="Failed" />
              </Results>
            </TestRun>
            """);
        var jobsPath = Path.Combine(_workspace.Path, "all-jobs.json");
        await File.WriteAllTextAsync(
            jobsPath,
            """[{"id":1,"name":"Tests / No-package tests / Infrastructure (ubuntu-latest)"}]""");
        var outputPath = Path.Combine(_workspace.Path, "test-failures.json");

        var result = await RunResultPreparationAsync(
            testResultsDirectory.FullName,
            "Tests / No-package tests / Unknown (ubuntu-latest)",
            jobsPath,
            outputPath);

        Assert.NotEqual(0, result.ExitCode);
        Assert.False(File.Exists(outputPath));
        Assert.Contains(
            "::error::Cannot associate test artifact 8 with a failed job:",
            result.Output,
            StringComparison.Ordinal);
    }
}
