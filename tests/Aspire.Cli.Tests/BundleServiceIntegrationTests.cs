// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Formats.Tar;
using System.IO.Compression;
using Aspire.Cli.Acquisition;
using Aspire.Cli.Bundles;
using Aspire.Cli.Commands;
using Aspire.Cli.Layout;
using Aspire.Cli.Tests.Acquisition;
using Aspire.Cli.Tests.TestServices;
using Aspire.Cli.Tests.Utils;
using Aspire.Cli.Utils;
using Aspire.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aspire.Cli.Tests;

// The sidecarless extraction tests set process-wide ASPIRE_HOME; serialize with other suites
// that use CliPathHelper.GetDefaultAspireHomeDirectory.
[Collection(EnvVarMutatingTestCollection.Name)]
[Trait("Partition", "CliLifecycle")]
public class BundleServiceIntegrationTests(ITestOutputHelper outputHelper)
{
    /// <summary>
    /// Verifies that a fresh extraction with a synthetic payload creates a
    /// versioned directory, writes a version marker, and establishes reparse
    /// point access to managed/, dashboard/, and dcp/.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_FreshExtraction_CreatesVersionedLayoutAndLinks()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var payload = CreateFakeBundlePayload();
        var provider = new TestBundlePayloadProvider(payload);

        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);
        var service = CreateService(provider, layoutDiscovery);

        var result = await service.ExtractAsync(layoutRoot, force: true);

        Assert.Equal(BundleExtractResult.Extracted, result);

        // Version marker should exist.
        var marker = BundleService.ReadVersionMarker(layoutRoot);
        Assert.NotNull(marker);

        // versions/ directory should contain exactly one version.
        var versionsDir = Path.Combine(layoutRoot, BundleService.VersionsDirectoryName);
        Assert.True(Directory.Exists(versionsDir));
        var versions = Directory.GetDirectories(versionsDir);
        Assert.Single(versions);

        // bundle/ should be a reparse point pointing into versions/.
        var bundleLink = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName);

        try
        {
            Assert.True(ReparsePoint.IsReparsePoint(bundleLink), "bundle/ should be a reparse point");

            // Verify the managed exe is reachable through the bundle reparse point.
            var managedExe = Path.Combine(bundleLink,
                BundleDiscovery.ManagedDirectoryName,
                BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName));
            Assert.True(File.Exists(managedExe), $"managed exe should exist at {managedExe}");

            var dashboardExe = Path.Combine(bundleLink,
                BundleDiscovery.DashboardDirectoryName,
                BundleDiscovery.GetExecutableFileName(BundleDiscovery.DashboardExecutableName));
            Assert.True(File.Exists(dashboardExe), $"Dashboard exe should exist at {dashboardExe}");
            Assert.True(File.Exists(Path.Combine(bundleLink, BundleDiscovery.DashboardDirectoryName, "wwwroot", "index.html")));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    /// <summary>
    /// Verifies that when an already-extracted layout is up to date, extraction
    /// is skipped and returns <see cref="BundleExtractResult.AlreadyUpToDate"/>.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_AlreadyUpToDate_SkipsExtraction()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var payload = CreateFakeBundlePayload();
        var provider = new TestBundlePayloadProvider(payload);

        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);
        var service = CreateService(provider, layoutDiscovery);

        // First extraction.
        var result1 = await service.ExtractAsync(layoutRoot, force: true);
        Assert.Equal(BundleExtractResult.Extracted, result1);

        try
        {
            // Second extraction without force — should be up to date.
            var result2 = await service.ExtractAsync(layoutRoot, force: false);
            Assert.Equal(BundleExtractResult.AlreadyUpToDate, result2);
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    /// <summary>
    /// The default dashboard data root is <c>$ASPIRE_HOME/dashboard</c>, which is the same path as the
    /// legacy top-level bundle <c>dashboard/</c> directory when the bundle is extracted to Aspire home.
    /// Extraction must not delete persisted dashboard data (including a running dashboard's database).
    /// </summary>
    [Theory]
    [InlineData("runs", false)]
    [InlineData("resumes", false)]
    [InlineData("apps", false)]
    [InlineData("runs", true)]
    [InlineData("resumes", true)]
    [InlineData("apps", true)]
    [InlineData("settings", true)]
    public async Task ExtractAsync_PreservesDashboardDataInLayoutRoot(string dataDirectoryName, bool includeLegacyDashboardExecutable)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var dashboardDir = Path.Combine(layoutRoot, BundleDiscovery.DashboardDirectoryName);
        var dashboardDataDir = Path.Combine(dashboardDir, dataDirectoryName, "run-1");
        Directory.CreateDirectory(dashboardDataDir);
        var databasePath = Path.Combine(dashboardDataDir, "dashboard.db");
        File.WriteAllText(databasePath, "telemetry");
        if (includeLegacyDashboardExecutable)
        {
            File.WriteAllText(Path.Combine(dashboardDir, BundleDiscovery.GetExecutableFileName(BundleDiscovery.DashboardExecutableName)), "dashboard");
        }

        var provider = new TestBundlePayloadProvider(CreateFakeBundlePayload());
        var service = CreateService(provider, new TestLayoutDiscovery(layoutRoot));

        try
        {
            var result = await service.ExtractAsync(layoutRoot, force: true);

            Assert.Equal(BundleExtractResult.Extracted, result);
            Assert.True(File.Exists(databasePath), $"Dashboard data at {databasePath} should not be deleted by bundle extraction.");
            Assert.Equal("telemetry", File.ReadAllText(databasePath));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Fact]
    public async Task ExtractAsync_RemovesLegacyDashboardLayoutDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var legacyDashboardDir = Path.Combine(layoutRoot, BundleDiscovery.DashboardDirectoryName);
        Directory.CreateDirectory(Path.Combine(legacyDashboardDir, "wwwroot"));
        File.WriteAllText(Path.Combine(legacyDashboardDir, BundleDiscovery.GetExecutableFileName(BundleDiscovery.DashboardExecutableName)), "dashboard");
        File.WriteAllText(Path.Combine(legacyDashboardDir, "wwwroot", "index.html"), "<html></html>");

        var provider = new TestBundlePayloadProvider(CreateFakeBundlePayload());
        var service = CreateService(provider, new TestLayoutDiscovery(layoutRoot));

        try
        {
            var result = await service.ExtractAsync(layoutRoot, force: true);

            Assert.Equal(BundleExtractResult.Extracted, result);
            Assert.False(Directory.Exists(legacyDashboardDir), "Legacy dashboard layout directory should be removed after extraction.");
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Fact]
    public async Task ExtractAsync_MissingDashboardExecutable_RepairsLayout()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var payload = CreateFakeBundlePayload();
        var provider = new TestBundlePayloadProvider(payload);
        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);
        var service = CreateService(provider, layoutDiscovery);

        var initialResult = await service.ExtractAsync(layoutRoot, force: true);
        Assert.Equal(BundleExtractResult.Extracted, initialResult);

        var dashboardExe = Path.Combine(
            layoutRoot,
            BundleDiscovery.BundleDirectoryName,
            BundleDiscovery.DashboardDirectoryName,
            BundleDiscovery.GetExecutableFileName(BundleDiscovery.DashboardExecutableName));
        File.Delete(dashboardExe);

        try
        {
            var repairResult = await service.ExtractAsync(layoutRoot, force: false);

            Assert.Equal(BundleExtractResult.Extracted, repairResult);
            Assert.True(File.Exists(dashboardExe));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Theory]
    [InlineData("blazor", false)]
    [InlineData("blazor", true)]
    [InlineData("sqlite", false)]
    [InlineData("sqlite", true)]
    public async Task ExtractAsync_MissingOrEmptyDashboardDependency_RepairsLayout(string dependency, bool empty)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var provider = new TestBundlePayloadProvider(CreateFakeBundlePayload());
        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);
        var service = CreateService(provider, layoutDiscovery);

        try
        {
            Assert.Equal(BundleExtractResult.Extracted, await service.ExtractAsync(layoutRoot, force: false));
            Assert.Equal(BundleExtractResult.AlreadyUpToDate, await service.ExtractAsync(layoutRoot, force: false));

            var bundleDir = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName);
            var sqliteLibraryName = OperatingSystem.IsWindows() ? "e_sqlite3.dll" : OperatingSystem.IsMacOS() ? "libe_sqlite3.dylib" : "libe_sqlite3.so";
            var dependencyPath = dependency switch
            {
                "blazor" => Path.Combine(bundleDir, BundleDiscovery.DashboardDirectoryName, "wwwroot", "_framework", "blazor.web.js"),
                "sqlite" => Path.Combine(bundleDir, BundleDiscovery.DashboardDirectoryName, sqliteLibraryName),
                _ => throw new InvalidOperationException($"Unexpected dependency: {dependency}")
            };
            var originalContents = File.ReadAllBytes(dependencyPath);
            var originalVersion = BundleService.ReadVersionMarker(layoutRoot);
            if (empty)
            {
                File.WriteAllBytes(dependencyPath, []);
            }
            else
            {
                File.Delete(dependencyPath);
            }

            Assert.NotNull(layoutDiscovery.DiscoverLayout());
            Assert.False(BundleService.IsVersionedLayoutValid(bundleDir));

            var repairResult = await service.ExtractAsync(layoutRoot, force: false);

            Assert.Equal(BundleExtractResult.Extracted, repairResult);
            Assert.Equal(originalContents, File.ReadAllBytes(dependencyPath));
            Assert.Equal(originalVersion, BundleService.ReadVersionMarker(layoutRoot));
            Assert.True(BundleService.IsVersionedLayoutValid(bundleDir));
            Assert.Equal(BundleExtractResult.AlreadyUpToDate, await service.ExtractAsync(layoutRoot, force: false));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    /// <summary>
    /// Verifies that upgrading from v1 to v2 flips the reparse points to the
    /// new versioned directory and cleans up the old one.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_Upgrade_FlipsLinksAndCleansUpOldVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);

        // Create fake CLI binaries with different content to produce different version IDs.
        var v1BinaryPath = CreateFakeCliBinary(Path.Combine(layoutRoot, ".fake-bins"), "aspire-v1", "cli-v1");
        var v2BinaryPath = CreateFakeCliBinary(Path.Combine(layoutRoot, ".fake-bins"), "aspire-v2", "cli-v2-longer");
        // Ensure different timestamps.
        File.SetLastWriteTimeUtc(v2BinaryPath, File.GetLastWriteTimeUtc(v1BinaryPath).AddHours(1));

        // Install v1.
        var v1Payload = CreateFakeBundlePayload("v1-content");
        var v1Provider = new TestBundlePayloadProvider(v1Payload);
        var v1Service = CreateService(v1Provider, layoutDiscovery, v1BinaryPath);

        var result1 = await v1Service.ExtractAsync(layoutRoot, force: true);
        Assert.Equal(BundleExtractResult.Extracted, result1);

        // Capture the v1 version directory.
        var versionsDir = Path.Combine(layoutRoot, BundleService.VersionsDirectoryName);
        var v1Dirs = Directory.GetDirectories(versionsDir);
        Assert.Single(v1Dirs);
        var v1VersionDir = v1Dirs[0];

        try
        {
            // Install v2 with a different payload and different binary fingerprint.
            var v2Payload = CreateFakeBundlePayload("v2-content");
            var v2Provider = new TestBundlePayloadProvider(v2Payload);
            var v2Service = CreateService(v2Provider, layoutDiscovery, v2BinaryPath);

            var result2 = await v2Service.ExtractAsync(layoutRoot, force: true);
            Assert.Equal(BundleExtractResult.Extracted, result2);

            // Verify we now have a new version directory (old one cleaned up).
            var v2Dirs = Directory.GetDirectories(versionsDir);
            Assert.Single(v2Dirs);
            Assert.NotEqual(v1VersionDir, v2Dirs[0]);

            // The managed exe should be reachable and contain v2 content.
            var managedExe = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName,
                BundleDiscovery.ManagedDirectoryName,
                BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName));
            var content = File.ReadAllText(managedExe);
            Assert.Contains("v2-content", content);
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    /// <summary>
    /// Verifies that stale version directories are cleaned up after extraction.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_CleansUpStaleVersionDirectories()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var versionsDir = Path.Combine(layoutRoot, BundleService.VersionsDirectoryName);
        Directory.CreateDirectory(versionsDir);

        // Pre-populate with stale directories.
        Directory.CreateDirectory(Path.Combine(versionsDir, "stale-aaaaaaaaaaaaaaaa"));
        Directory.CreateDirectory(Path.Combine(versionsDir, $"stale{BundleService.TempSuffixPrefix}deadbeef"));
        Directory.CreateDirectory(Path.Combine(versionsDir, $"stale{BundleService.BadSuffixPrefix}99999"));

        var payload = CreateFakeBundlePayload();
        var provider = new TestBundlePayloadProvider(payload);
        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);
        var service = CreateService(provider, layoutDiscovery);

        var result = await service.ExtractAsync(layoutRoot, force: true);
        Assert.Equal(BundleExtractResult.Extracted, result);

        try
        {
            // Only the active version should remain.
            var remaining = Directory.GetDirectories(versionsDir);
            Assert.Single(remaining);
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BundleLock_DestinationIsAFile_FailsDuringPrepare(bool acquireLayout)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var destination = Path.Combine(workspace.Path, "existing-file");
        await File.WriteAllTextAsync(destination, "not a directory");
        var processPath = CreateFakeCliBinary(workspace.Path, "aspire", "sidecarless-cli");
        var service = CreateService(new TestBundlePayloadProvider([1]), new NullLayoutDiscovery(), processPath);

        var originalAspireHome = Environment.GetEnvironmentVariable(CliPathHelper.AspireHomeEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CliPathHelper.AspireHomeEnvironmentVariable, destination);
            var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => acquireLayout
                ? service.EnsureExtractedAndAcquireLayoutAsync("test")
                : service.ExtractAsync(destination, force: true));

            Assert.Equal(BundleExtractionPhase.Prepare, ex.Phase);
            Assert.Equal(BundleExtractionFailureReason.Unknown, ex.Reason);
            Assert.IsType<IOException>(ex.InnerException);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CliPathHelper.AspireHomeEnvironmentVariable, originalAspireHome);
        }
    }

    [Fact]
    public async Task ExtractAsync_PayloadWithoutDcpExecutableFailsVerification()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var payload = CreateFakeBundlePayload(includeDcpExecutable: false);
        var service = CreateService(
            new TestBundlePayloadProvider(payload),
            new TestLayoutDiscovery(layoutRoot));

        var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.ExtractAsync(layoutRoot, force: true));

        Assert.Equal(BundleExtractionPhase.Verify, ex.Phase);
        Assert.Equal(BundleExtractionFailureReason.Unknown, ex.Reason);
        Assert.Equal(
            "The unpacked Aspire CLI bundle is missing required files. Antivirus software might have removed files. Retry the same command. If it still fails, reinstall the Aspire CLI using your original installer or package manager (such as WinGet).",
            ex.Message);
        Assert.False(Directory.Exists(Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExtractAsync_VerificationThrows_ClassifiesFailureAndLeavesNoTemporaryDirectory(bool beforePromotion)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.Path;
        var failure = new UnauthorizedAccessException("Could not read required file metadata.");
        var service = new BundleService(
            new TestBundlePayloadProvider(CreateFakeBundlePayload()),
            new TestLayoutDiscovery(layoutRoot),
            new TestEnvironment(),
            NullLogger<BundleService>.Instance)
        {
            ExtractedLayoutValidator = path =>
            {
                var isTemporary = Path.GetFileName(path).Contains(BundleService.TempSuffixPrefix, StringComparison.Ordinal);
                return isTemporary == beforePromotion ? throw failure : BundleService.IsVersionedLayoutValid(path);
            }
        };

        var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.ExtractAsync(layoutRoot, force: true));

        Assert.Equal(BundleExtractionPhase.Verify, ex.Phase);
        Assert.Equal(BundleExtractionFailureReason.AccessDenied, ex.Reason);
        Assert.Same(failure, ex.InnerException);
        Assert.Empty(Directory.GetDirectories(Path.Combine(layoutRoot, BundleService.VersionsDirectoryName), $"*{BundleService.TempSuffixPrefix}*"));
        Assert.False(Directory.Exists(Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName)));
    }

    [Fact]
    public async Task ExtractAsync_CorruptPayload_FailsDuringUnpackAndRemovesTempDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var service = CreateService(
            new TestBundlePayloadProvider(System.Text.Encoding.UTF8.GetBytes("not a gzip stream")),
            new TestLayoutDiscovery(layoutRoot));

        var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.ExtractAsync(layoutRoot, force: true));

        Assert.Equal(BundleExtractionPhase.Unpack, ex.Phase);
        Assert.Equal(BundleExtractionFailureReason.CorruptPayload, ex.Reason);
        Assert.IsType<InvalidDataException>(ex.InnerException);
        Assert.Equal(
            "The Aspire CLI could not unpack its embedded bundle. The embedded bundle is corrupt. Reinstall the Aspire CLI.",
            ex.Message);
        Assert.False(Directory.Exists(Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName)));
        Assert.Empty(Directory.GetDirectories(Path.Combine(layoutRoot, BundleService.VersionsDirectoryName)));
    }

    [Fact]
    public async Task ExtractAsync_VersionPathIsAFile_FailsDuringPromote()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.Path;
        var versionsRoot = workspace.CreateDirectory(BundleService.VersionsDirectoryName).FullName;
        var processPath = CreateFakeCliBinary(layoutRoot, "aspire", "fake-cli");
        var versionId = BundleService.ComputeVersionId(BundleService.GetCurrentVersion(processPath));
        var versionPath = Path.Combine(versionsRoot, versionId);
        await File.WriteAllTextAsync(versionPath, "not a directory");
        var service = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload()), new TestLayoutDiscovery(layoutRoot), processPath);

        var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.ExtractAsync(layoutRoot, force: true));

        Assert.Equal(BundleExtractionPhase.Promote, ex.Phase);
        Assert.Equal(BundleExtractionFailureReason.Unknown, ex.Reason);
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Empty(Directory.GetDirectories(versionsRoot));
        Assert.Equal("not a directory", await File.ReadAllTextAsync(versionPath));
    }

    [Fact]
    public async Task ExtractAsync_BundleLinkPathIsAFile_FailsDuringActivateLink()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.Path;
        var bundleLink = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName);
        await File.WriteAllTextAsync(bundleLink, "not a link");
        var service = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload()), new TestLayoutDiscovery(layoutRoot));

        try
        {
            var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.ExtractAsync(layoutRoot, force: true));

            Assert.Equal(BundleExtractionPhase.ActivateLink, ex.Phase);
            Assert.Equal(BundleExtractionFailureReason.Unknown, ex.Reason);
            Assert.IsType<InvalidOperationException>(ex.InnerException);
            Assert.Equal("not a link", await File.ReadAllTextAsync(bundleLink));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Fact]
    public async Task ExtractAsync_LayoutNotDiscoveredAfterActivation_FailsDuringValidateLayoutAndRollsBackLink()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var service = CreateService(
            new TestBundlePayloadProvider(CreateFakeBundlePayload()),
            new NullLayoutDiscovery());

        try
        {
            var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.ExtractAsync(layoutRoot, force: true));

            Assert.Equal(BundleExtractionPhase.ValidateLayout, ex.Phase);
            Assert.Equal(BundleExtractionFailureReason.Unknown, ex.Reason);
            Assert.Null(ex.InnerException);
            Assert.False(Directory.Exists(Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName)));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Fact]
    public async Task ExtractAsync_VersionMarkerWriteFails_StillReturnsExtracted()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        // A directory at the marker path makes the marker file write fail.
        Directory.CreateDirectory(Path.Combine(layoutRoot, BundleService.VersionMarkerFileName));
        var service = CreateService(
            new TestBundlePayloadProvider(CreateFakeBundlePayload()),
            new TestLayoutDiscovery(layoutRoot));

        try
        {
            var result = await service.ExtractAsync(layoutRoot, force: true);

            Assert.Equal(BundleExtractResult.Extracted, result);
            Assert.True(Directory.Exists(Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName)));
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Fact]
    public async Task ExtractAsync_CanceledDuringUnpack_ThrowsOperationCanceledAndRemovesTempDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        using var cts = new CancellationTokenSource();
        var service = CreateService(
            new TestBundlePayloadProvider(() => new CancelingStream(cts)),
            new TestLayoutDiscovery(layoutRoot));

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExtractAsync(layoutRoot, force: true, cts.Token));

        Assert.IsNotType<BundleExtractionException>(ex);
        Assert.Empty(Directory.GetDirectories(Path.Combine(layoutRoot, BundleService.VersionsDirectoryName)));
    }

    [Fact]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Windows file sharing semantics are required.")]
    public async Task MoveDirectoryWithRetryAsync_FileTemporarilyLocked_RetriesUntilReleased()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var sourcePath = workspace.CreateDirectory("source").FullName;
        var destinationPath = Path.Combine(workspace.WorkspaceRoot.FullName, "destination");
        var lockedFilePath = Path.Combine(sourcePath, "locked.dll");
        File.WriteAllText(lockedFilePath, "locked");

        var service = CreateService(
            new TestBundlePayloadProvider(CreateFakeBundlePayload()),
            new TestLayoutDiscovery(workspace.WorkspaceRoot.FullName));

        using var lockedFile = new FileStream(lockedFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var moveTask = service.MoveDirectoryWithRetryAsync(
            sourcePath,
            destinationPath,
            TestContext.Current.CancellationToken);

        Assert.False(moveTask.IsCompleted);

        lockedFile.Dispose();
        await moveTask;

        Assert.False(Directory.Exists(sourcePath));
        Assert.True(Directory.Exists(destinationPath));
    }

    [Fact]
    public async Task EnsureExtractedAndAcquireLayoutAsync_StaleMarker_ReactivatesExpectedVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var root = workspace.Path;
        var binDir = Path.Combine(root, "bin");
        var v1Path = CreateFakeCliBinary(binDir, "aspire-v1", "cli-v1");
        var v2Path = CreateFakeCliBinary(binDir, "aspire-v2", "cli-v2-longer");
        File.WriteAllText(Path.Combine(binDir, InstallSidecarReader.SidecarFileName), """{"source":"script"}""");
        var discovery = new TestLayoutDiscovery(root);
        var v1 = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload("v1")), discovery, v1Path);
        var v2 = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload("v2")), discovery, v2Path);

        try
        {
            await v1.EnsureExtractedAsync();
            var marker = BundleService.ReadVersionMarker(root);
            Assert.NotNull(marker);
            var link = Path.Combine(root, BundleDiscovery.BundleDirectoryName);
            var originalTarget = ReparsePoint.GetTarget(link);
            Assert.NotNull(originalTarget);

            await v2.EnsureExtractedAsync();
            Assert.NotEqual(originalTarget, ReparsePoint.GetTarget(link));

            // Simulate v2 activating its link but failing to replace v1's readable marker.
            BundleService.WriteVersionMarker(root, marker);

            using var lease = await v1.EnsureExtractedAndAcquireLayoutAsync("test");

            Assert.NotNull(lease);
            Assert.True(lease.HasLease);
            Assert.Equal(originalTarget, lease.Layout.LayoutPath);
            Assert.Equal(originalTarget, ReparsePoint.GetTarget(link));
            Assert.Equal(BundleExtractResult.AlreadyUpToDate, await v1.ExtractAsync(root));
        }
        finally
        {
            CleanupReparsePoints(root);
        }
    }

    [Fact]
    public async Task EnsureExtractedAsync_WinGetFailure_RetryRepairsPackageDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var binaryDir = workspace.CreateDirectory("Microsoft.Aspire").FullName;
        var processPath = CreateFakeCliBinary(binaryDir, "aspire.exe", "cli");
        File.WriteAllText(Path.Combine(binaryDir, InstallSidecarReader.SidecarFileName), """{"source":"winget"}""");
        var service = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload()), new TestLayoutDiscovery(binaryDir), processPath);

        Assert.Equal(binaryDir, service.GetDefaultExtractDir(processPath));
        Assert.Equal(workspace.Path, SetupCommand.GetDefaultInstallPath(processPath));
        var blocker = Path.Combine(binaryDir, BundleService.VersionsDirectoryName);
        File.WriteAllText(blocker, "not a directory");

        var ex = await Assert.ThrowsAsync<BundleExtractionException>(() => service.EnsureExtractedAsync());

        Assert.Equal(BundleExtractionPhase.Prepare, ex.Phase);
        Assert.Equal(
            "The Aspire CLI could not prepare its bundle directory. Retry the same command. If it still fails, reinstall the Aspire CLI using your original installer or package manager (such as WinGet).",
            ex.Message);

        File.Delete(blocker);
        try
        {
            await service.EnsureExtractedAsync();

            Assert.True(BundleService.IsVersionedLayoutValid(Path.Combine(binaryDir, BundleDiscovery.BundleDirectoryName)));
            Assert.Equal(BundleService.GetCurrentVersion(processPath), BundleService.ReadVersionMarker(binaryDir));
        }
        finally
        {
            CleanupReparsePoints(binaryDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureExtractedAndAcquireLayoutAsync_ReturnsVersionRootedLayoutAndSkipsLeasedCleanup(bool includeTray)
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);

        var binDir = Path.Combine(layoutRoot, ".fake-bins");
        var v1BinaryPath = CreateFakeCliBinary(binDir, "aspire-v1", "cli-v1");
        var v2BinaryPath = CreateFakeCliBinary(binDir, "aspire-v2", "cli-v2-longer");
        File.SetLastWriteTimeUtc(v2BinaryPath, File.GetLastWriteTimeUtc(v1BinaryPath).AddHours(1));

        // Drop a script sidecar so EnsureExtractedAndAcquireLayoutAsync resolves the
        // process-driven extract directory to the parent of the binary directory
        // (layoutRoot) rather than the default Aspire home.
        File.WriteAllText(Path.Combine(binDir, ".aspire-install.json"), "{\"source\":\"script\"}");

        var v1Service = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload("v1", includeTrayExecutable: includeTray)), layoutDiscovery, v1BinaryPath);
        var result1 = await v1Service.ExtractAsync(layoutRoot, force: true);
        Assert.Equal(BundleExtractResult.Extracted, result1);

        var versionsDir = Path.Combine(layoutRoot, BundleService.VersionsDirectoryName);
        var v1VersionDir = Assert.Single(Directory.GetDirectories(versionsDir));

        try
        {
            using var layoutLease = await v1Service.EnsureExtractedAndAcquireLayoutAsync("test", "reader");
            Assert.NotNull(layoutLease);
            Assert.True(layoutLease.HasLease);

            var managedPath = layoutLease.Layout.GetManagedPath();
            Assert.NotNull(managedPath);

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Assert.StartsWith(
                Path.GetFullPath(v1VersionDir),
                Path.GetFullPath(managedPath!),
                comparison);
            var expectedTrayPath = includeTray ? Path.Combine(v1VersionDir, TrayExecutablePath) : null;
            Assert.Equal(expectedTrayPath, layoutLease.Layout.GetTrayPath());

            var v2Service = CreateService(new TestBundlePayloadProvider(CreateFakeBundlePayload("v2")), layoutDiscovery, v2BinaryPath);
            var result2 = await v2Service.ExtractAsync(layoutRoot, force: true);
            Assert.Equal(BundleExtractResult.Extracted, result2);

            Assert.True(Directory.Exists(v1VersionDir), "Leased stale version should not be deleted during upgrade cleanup.");
            Assert.Equal(2, Directory.GetDirectories(versionsDir).Length);
            if (expectedTrayPath is not null)
            {
                Assert.Equal("tray-v1", File.ReadAllText(expectedTrayPath));
            }
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    [Fact]
    public void TryCleanupStaleVersions_SkipsVersionWithActiveLease()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var versionsDir = Path.Combine(workspace.WorkspaceRoot.FullName, BundleService.VersionsDirectoryName);
        var staleVersionDir = Path.Combine(versionsDir, "stale-version");
        Directory.CreateDirectory(staleVersionDir);

        using var lease = BundleVersionLease.Acquire(staleVersionDir, "test", "cleanup");

        BundleService.TryCleanupStaleVersions(versionsDir, activeVersionId: "active-version");

        Assert.True(Directory.Exists(staleVersionDir));
    }

    [Fact]
    public void TryCleanupStaleVersions_RemovesOrphanLeaseFilesBeforeDeletingVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var versionsDir = Path.Combine(workspace.WorkspaceRoot.FullName, BundleService.VersionsDirectoryName);
        var staleVersionDir = Path.Combine(versionsDir, "stale-version");
        var leasesDir = Path.Combine(staleVersionDir, BundleVersionLease.LeasesDirectoryName);
        Directory.CreateDirectory(leasesDir);
        File.WriteAllText(Path.Combine(leasesDir, "orphan.lease"), "{}");

        BundleService.TryCleanupStaleVersions(versionsDir, activeVersionId: "active-version");

        Assert.False(Directory.Exists(staleVersionDir));
    }

    [Fact]
    public void TryCleanupStaleVersions_LeavesVersionWhenLeaseDirectoryCannotBeEnumerated()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            Assert.Skip("Requires a non-privileged process on a platform with Unix file modes.");
            return;
        }

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var versionsDir = Path.Combine(workspace.WorkspaceRoot.FullName, BundleService.VersionsDirectoryName);
        var staleVersionDir = Path.Combine(versionsDir, "stale-version");
        var leasesDir = Path.Combine(staleVersionDir, BundleVersionLease.LeasesDirectoryName);
        Directory.CreateDirectory(leasesDir);
        File.WriteAllText(Path.Combine(leasesDir, "unknown.lease"), "{}");
        var originalMode = File.GetUnixFileMode(leasesDir);

        try
        {
            File.SetUnixFileMode(leasesDir, UnixFileMode.None);

            BundleService.TryCleanupStaleVersions(versionsDir, activeVersionId: "active-version");

            Assert.True(Directory.Exists(staleVersionDir));
        }
        finally
        {
            File.SetUnixFileMode(
                leasesDir,
                originalMode | UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void BundleVersionLease_AllowsConcurrentReadersForSameVersion()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var versionDir = workspace.CreateDirectory("version").FullName;

        using var lease1 = BundleVersionLease.Acquire(versionDir, "test", "reader1");
        using var lease2 = BundleVersionLease.Acquire(versionDir, "test", "reader2");

        Assert.NotEqual(lease1.LeasePath, lease2.LeasePath);
        Assert.True(BundleVersionLease.HasActiveLease(versionDir));
    }

    [Fact]
    public async Task EnsureExtractedAsync_DotnetToolStorePath_ExtractsToRidDirectory()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        // RID-specific dotnet-tool layout: the native binary lives in the
        // RID-scoped directory inside the tool store. The sidecar declares
        // source=dotnet-tool so extraction stays at that same RID directory
        // (binaryDir) rather than falling back to Aspire home.
        var ridDir = Path.Combine(
            workspace.WorkspaceRoot.FullName,
            ".dotnet",
            "tools",
            ".store",
            "aspire.cli",
            "9.4.0",
            "aspire.cli.linux-x64",
            "9.4.0",
            "tools",
            "net10.0",
            "linux-x64");
        var processPath = CreateFakeCliBinary(
            ridDir,
            BundleDiscovery.GetExecutableFileName("aspire"),
            "native-aot-cli");
        File.WriteAllText(Path.Combine(ridDir, ".aspire-install.json"), "{\"source\":\"dotnet-tool\"}");
        var payload = CreateFakeBundlePayload();
        var provider = new TestBundlePayloadProvider(payload);
        var layoutDiscovery = new TestLayoutDiscovery(ridDir);
        var service = CreateService(provider, layoutDiscovery, processPath);

        await service.EnsureExtractedAsync();

        var bundleLink = Path.Combine(ridDir, BundleDiscovery.BundleDirectoryName);
        try
        {
            Assert.True(ReparsePoint.IsReparsePoint(bundleLink), "bundle/ should be a reparse point under the tool RID directory");

            var managedExe = Path.Combine(bundleLink,
                BundleDiscovery.ManagedDirectoryName,
                BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName));
            Assert.True(File.Exists(managedExe), $"managed exe should exist at {managedExe}");
        }
        finally
        {
            CleanupReparsePoints(ridDir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureExtractedAndAcquireLayoutAsync_NixInstall_UsesPatchedLayoutWithoutWrites(bool useSymlink)
    {
        Assert.SkipWhen(useSymlink && OperatingSystem.IsWindows(), "Unprivileged symlink creation requires Linux/macOS.");

        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var binaryDir = workspace.CreateDirectory(Path.Combine("package", "lib", "aspire-cli")).FullName;
        var processPath = CreateFakeCliBinary(binaryDir, BundleDiscovery.GetExecutableFileName("aspire"), "patched-cli");
        File.WriteAllText(Path.Combine(binaryDir, ".aspire-install.json"), "{\"source\":\"nix\"}");
        if (useSymlink)
        {
            var symlinkPath = Path.Combine(workspace.CreateDirectory("bin").FullName, "aspire");
            File.CreateSymbolicLink(symlinkPath, processPath);
            processPath = symlinkPath;
        }

        var bundleDir = Path.Combine(binaryDir, BundleDiscovery.BundleDirectoryName);
        using var payload = new MemoryStream(CreateFakeBundlePayload("patched"));
        await BundleService.ExtractPayloadAsync(
            payload,
            bundleDir,
            new TestEnvironment(),
            CancellationToken.None);

        var layoutDiscovery = new LayoutDiscovery(NullLogger<LayoutDiscovery>.Instance, new TestEnvironment())
        {
            ProcessPathOverride = processPath
        };
        // An invalid embedded payload makes any attempt to re-extract fail.
        var service = CreateService(new TestBundlePayloadProvider([1]), layoutDiscovery, processPath);
        var filesBefore = Directory.GetFileSystemEntries(binaryDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

        await service.EnsureExtractedAsync();
        using var layoutLease = await service.EnsureExtractedAndAcquireLayoutAsync("test", "nix");

        Assert.NotNull(layoutLease);
        Assert.False(layoutLease.HasLease);
        Assert.Equal(binaryDir, layoutLease.Layout.LayoutPath);
        var managedPath = Path.Combine(bundleDir, BundleDiscovery.ManagedDirectoryName,
            BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName));
        Assert.Equal(managedPath, layoutLease.Layout.GetManagedPath());
        Assert.Equal("#!/bin/sh\necho patched\n", File.ReadAllText(managedPath));
        Assert.Equal(filesBefore, Directory.GetFileSystemEntries(binaryDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        var childEnvironment = new Dictionary<string, string>();
        layoutLease.AddEnvironment(childEnvironment);
        Assert.Empty(childEnvironment);
    }

    [Fact]
    public async Task EnsureExtractedAndAcquireLayoutAsync_SidecarlessInstall_ExtractsToAspireHomeAndAcquiresLayout()
    {
        // End-to-end coverage for the sidecar-less install scenario fixed by this PR:
        //   1. ComputeDefaultExtractDir routes a no-sidecar CLI to $ASPIRE_HOME instead of
        //      Path.GetDirectoryName(binaryDir) so binaries in read-only locations (e.g.
        //      Nix stores) can still extract their bundle.
        //   2. The real LayoutDiscovery's Aspire-home probe finds the freshly extracted
        //      layout even though the CLI binary is outside the bundle hierarchy.
        // Individual pieces are covered by ComputeDefaultExtractDir tests and
        // LayoutDiscovery_FallsBackToAspireHomeWhenLayoutIsNotRelativeToCli; this test
        // locks in the combined behavior end-to-end through EnsureExtractedAndAcquireLayoutAsync.
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);

        // CLI lives in a directory unrelated to any layout, with no .aspire-install.json
        // sidecar. This simulates an installation in an arbitrary location such as a
        // package-manager-controlled, read-only prefix.
        var binaryDir = Path.Combine(workspace.WorkspaceRoot.FullName, "opt", "aspire-readonly", "bin");
        var processPath = CreateFakeCliBinary(
            binaryDir,
            BundleDiscovery.GetExecutableFileName("aspire"),
            "sidecarless-cli");

        var aspireHome = Path.Combine(workspace.WorkspaceRoot.FullName, "home", ".aspire");
        Directory.CreateDirectory(aspireHome);

        var payload = CreateFakeBundlePayload();
        var provider = new TestBundlePayloadProvider(payload);

        // Use the real LayoutDiscovery (not TestLayoutDiscovery) so the post-extract
        // probe must actually find the freshly extracted bundle via the Aspire-home
        // fallback. Relative-to-CLI discovery must fail (binary lives outside any
        // layout) for the home probe to be exercised.
        var layoutDiscovery = new LayoutDiscovery(NullLogger<LayoutDiscovery>.Instance, new HostEnvironment())
        {
            ProcessPathOverride = processPath
        };
        var service = CreateService(provider, layoutDiscovery, processPath);

        var originalAspireHome = Environment.GetEnvironmentVariable(CliPathHelper.AspireHomeEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(CliPathHelper.AspireHomeEnvironmentVariable, aspireHome);

            using var layoutLease = await service.EnsureExtractedAndAcquireLayoutAsync("test", "sidecarless-flow");

            Assert.NotNull(layoutLease);
            Assert.True(layoutLease!.HasLease);

            // Bundle should have been extracted under $ASPIRE_HOME (not next to the CLI binary).
            var bundleLink = Path.Combine(aspireHome, BundleDiscovery.BundleDirectoryName);
            Assert.True(ReparsePoint.IsReparsePoint(bundleLink),
                $"bundle/ should be a reparse point under $ASPIRE_HOME ({aspireHome})");

            var managedExe = Path.Combine(bundleLink,
                BundleDiscovery.ManagedDirectoryName,
                BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName));
            Assert.True(File.Exists(managedExe), $"managed exe should exist at {managedExe}");

            // No stray extraction should have leaked next to the CLI binary itself.
            Assert.False(
                Directory.Exists(Path.Combine(binaryDir, BundleDiscovery.BundleDirectoryName)),
                "bundle/ must not be created next to the sidecar-less CLI binary.");
            Assert.False(
                Directory.Exists(Path.Combine(Path.GetDirectoryName(binaryDir)!, BundleDiscovery.BundleDirectoryName)),
                "bundle/ must not be created in the parent of the sidecar-less binary directory.");

            // The resolved layout must point into the active version directory under $ASPIRE_HOME,
            // proving the post-extract discovery succeeded via the Aspire-home probe rather than a
            // cached lookup.
            var versionsDir = Path.Combine(aspireHome, BundleService.VersionsDirectoryName);
            var activeVersionDir = Assert.Single(Directory.GetDirectories(versionsDir));

            var managedPath = layoutLease.Layout.GetManagedPath();
            Assert.NotNull(managedPath);

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Assert.StartsWith(
                Path.GetFullPath(activeVersionDir),
                Path.GetFullPath(managedPath!),
                comparison);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CliPathHelper.AspireHomeEnvironmentVariable, originalAspireHome);
            CleanupReparsePoints(aspireHome);
        }
    }

    /// <summary>
    /// Verifies that the static <see cref="BundleService.ExtractPayloadAsync(Stream, string, IEnvironment, CancellationToken)"/>
    /// overload correctly extracts a tar.gz stream with strip-components=1 behavior.
    /// </summary>
    [Fact]
    public async Task ExtractPayloadAsync_Static_ExtractsTarGzWithStripComponents()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var dest = workspace.WorkspaceRoot.FullName;
        var payload = CreateFakeBundlePayload("test-content");

        using var stream = new MemoryStream(payload);
        await BundleService.ExtractPayloadAsync(stream, dest, new TestEnvironment(), CancellationToken.None);

        // Verify strip-components=1 removed the wrapper directory.
        var managedExe = Path.Combine(dest, BundleDiscovery.ManagedDirectoryName,
            BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName));
        Assert.True(File.Exists(managedExe));

        var content = File.ReadAllText(managedExe);
        Assert.Contains("test-content", content);

        Assert.True(Directory.Exists(Path.Combine(dest, BundleDiscovery.DcpDirectoryName)));
    }

    /// <summary>
    /// On Windows, verifies that upgrading replaces existing reparse points with
    /// new targets pointing at the updated versioned directory.
    /// </summary>
    [Fact]
    public async Task ExtractAsync_ReplacesReparsePointsOnUpgrade()
    {
        using var workspace = TemporaryWorkspace.CreateForCli(outputHelper);
        var layoutRoot = workspace.WorkspaceRoot.FullName;
        var layoutDiscovery = new TestLayoutDiscovery(layoutRoot);

        // Create fake CLI binaries with different fingerprints.
        var v1BinaryPath = CreateFakeCliBinary(Path.Combine(layoutRoot, ".fake-bins"), "aspire-v1", "cli-v1");
        var v2BinaryPath = CreateFakeCliBinary(Path.Combine(layoutRoot, ".fake-bins"), "aspire-v2", "cli-v2-longer");
        File.SetLastWriteTimeUtc(v2BinaryPath, File.GetLastWriteTimeUtc(v1BinaryPath).AddHours(1));

        // Install v1.
        var v1Payload = CreateFakeBundlePayload("v1");
        var v1Service = CreateService(new TestBundlePayloadProvider(v1Payload), layoutDiscovery, v1BinaryPath);
        await v1Service.ExtractAsync(layoutRoot, force: true);

        var bundleLink = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName);
        var v1Target = ReparsePoint.GetTarget(bundleLink);
        Assert.NotNull(v1Target);

        try
        {
            // Install v2.
            var v2Payload = CreateFakeBundlePayload("v2");
            var v2Service = CreateService(new TestBundlePayloadProvider(v2Payload), layoutDiscovery, v2BinaryPath);
            await v2Service.ExtractAsync(layoutRoot, force: true);

            var v2Target = ReparsePoint.GetTarget(bundleLink);
            Assert.NotNull(v2Target);
            Assert.NotEqual(v1Target, v2Target);
        }
        finally
        {
            CleanupReparsePoints(layoutRoot);
        }
    }

    /// <summary>
    /// Creates a tar.gz byte array containing a fake bundle layout with the
    /// required wrapper directory for strip-components=1 extraction.
    /// </summary>
    internal static byte[] CreateFakeBundlePayload(string contentMarker = "fake-bundle", bool includeDcpExecutable = true, bool includeTrayExecutable = false)
    {
        using var ms = new MemoryStream();

        using (var gzip = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            // Top-level wrapper directory (stripped during extraction).
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "aspire-payload/"));

            // managed/ directory and executable.
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, $"aspire-payload/{BundleDiscovery.ManagedDirectoryName}/"));

            var exeName = BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName);
            var managedEntry = new PaxTarEntry(TarEntryType.RegularFile, $"aspire-payload/{BundleDiscovery.ManagedDirectoryName}/{exeName}")
            {
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"#!/bin/sh\necho {contentMarker}\n"))
            };
            tar.WriteEntry(managedEntry);

            foreach (var file in TerminalHostPayload.GetRequiredFiles(System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier))
            {
                using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("terminal-host"));
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"aspire-payload/terminalhost/{file}")
                {
                    DataStream = content
                });
            }

            // dashboard/ directory, executable, and static assets.
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/"));
            var dashboardEntry = new PaxTarEntry(
                TarEntryType.RegularFile,
                $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/{BundleDiscovery.GetExecutableFileName(BundleDiscovery.DashboardExecutableName)}")
            {
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("native-dashboard"))
            };
            tar.WriteEntry(dashboardEntry);
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/wwwroot/"));
            var dashboardAssetEntry = new PaxTarEntry(
                TarEntryType.RegularFile,
                $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/wwwroot/index.html")
            {
                DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("dashboard-static-asset"))
            };
            tar.WriteEntry(dashboardAssetEntry);

            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/wwwroot/_framework/"));
            using var blazorScriptContent = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("blazor-bootstrap"));
            tar.WriteEntry(new PaxTarEntry(
                TarEntryType.RegularFile,
                $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/wwwroot/_framework/blazor.web.js")
            {
                DataStream = blazorScriptContent
            });

            var sqliteLibraryName = OperatingSystem.IsWindows() ? "e_sqlite3.dll" : OperatingSystem.IsMacOS() ? "libe_sqlite3.dylib" : "libe_sqlite3.so";
            using var sqliteLibraryContent = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("native-sqlite"));
            tar.WriteEntry(new PaxTarEntry(
                TarEntryType.RegularFile,
                $"aspire-payload/{BundleDiscovery.DashboardDirectoryName}/{sqliteLibraryName}")
            {
                DataStream = sqliteLibraryContent
            });

            // dcp/ directory and platform executable.
            tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, $"aspire-payload/{BundleDiscovery.DcpDirectoryName}/"));

            if (includeDcpExecutable)
            {
                var dcpEntry = new PaxTarEntry(
                    TarEntryType.RegularFile,
                    $"aspire-payload/{BundleDiscovery.DcpDirectoryName}/{BundleDiscovery.GetDcpExecutableName()}")
                {
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"dcp-{contentMarker}\n"))
                };
                tar.WriteEntry(dcpEntry);
            }

            if (includeTrayExecutable)
            {
                var trayEntry = new PaxTarEntry(TarEntryType.RegularFile, $"aspire-payload/{TrayExecutablePath}")
                {
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"tray-{contentMarker}"))
                };
                tar.WriteEntry(trayEntry);
            }
        }

        return ms.ToArray();
    }

    private static string TrayExecutablePath => OperatingSystem.IsWindows()
        ? WindowsTrayPayload.ExecutablePath : OperatingSystem.IsLinux()
            ? LinuxTrayPayload.ExecutablePath : LayoutComponents.MacTrayExecutablePath;

    /// <summary>
    /// Removes reparse points created during tests to prevent
    /// <see cref="TemporaryWorkspace.Dispose"/> from following them
    /// and deleting target contents.
    /// </summary>
    private static void CleanupReparsePoints(string layoutRoot)
    {
        foreach (var dir in BundleService.s_linkedLayoutDirectories)
        {
            var linkPath = Path.Combine(layoutRoot, dir);
            ReparsePoint.RemoveIfExists(linkPath);
        }
    }

    private static BundleService CreateService(TestBundlePayloadProvider provider, ILayoutDiscovery layoutDiscovery, string? processPathOverride = null)
    {
        return new BundleService(provider, layoutDiscovery, new TestEnvironment(), NullLogger<BundleService>.Instance)
        {
            ProcessPathOverride = processPathOverride
        };
    }

    /// <summary>
    /// Creates a fake CLI binary file with the given content and returns its path.
    /// Different content produces different version fingerprints.
    /// </summary>
    private static string CreateFakeCliBinary(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>
    /// A layout discovery implementation that discovers from a specific root path,
    /// checking for bundle/managed/ and bundle/dcp/ subdirectories.
    /// </summary>
    private sealed class TestLayoutDiscovery(string layoutRoot) : ILayoutDiscovery
    {
        public LayoutConfiguration? DiscoverLayout(string? projectDirectory = null)
        {
            var bundleDir = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName);
            var managedDir = Path.Combine(bundleDir, BundleDiscovery.ManagedDirectoryName);
            var dcpDir = Path.Combine(bundleDir, BundleDiscovery.DcpDirectoryName);
            var managedExeName = BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName);
            var managedExe = Path.Combine(managedDir, managedExeName);
            var dcpExe = BundleDiscovery.GetDcpExecutablePath(dcpDir);

            if (!Directory.Exists(managedDir) || !File.Exists(managedExe) || !Directory.Exists(dcpDir) || !File.Exists(dcpExe))
            {
                return null;
            }

            return new LayoutConfiguration
            {
                LayoutPath = layoutRoot,
                Components = new LayoutComponents
                {
                    Managed = Path.Combine(BundleDiscovery.BundleDirectoryName, BundleDiscovery.ManagedDirectoryName),
                    Dashboard = Path.Combine(BundleDiscovery.BundleDirectoryName, BundleDiscovery.DashboardDirectoryName),
                    Dcp = Path.Combine(BundleDiscovery.BundleDirectoryName, BundleDiscovery.DcpDirectoryName),
                }
            };
        }

        public string? GetComponentPath(LayoutComponent component, string? projectDirectory = null)
        {
            var bundleDir = Path.Combine(layoutRoot, BundleDiscovery.BundleDirectoryName);
            return component switch
            {
                LayoutComponent.Managed => Path.Combine(bundleDir, BundleDiscovery.ManagedDirectoryName,
                    BundleDiscovery.GetExecutableFileName(BundleDiscovery.ManagedExecutableName)),
                LayoutComponent.Dashboard => Path.Combine(bundleDir, BundleDiscovery.DashboardDirectoryName),
                LayoutComponent.Dcp => Path.Combine(bundleDir, BundleDiscovery.DcpDirectoryName),
                _ => null,
            };
        }

        public bool IsBundleModeAvailable(string? projectDirectory = null) => true;
    }

    /// <summary>
    /// A payload stream that cancels the extraction token on the first read, as if the user
    /// pressed Ctrl+C while the bundle was being unpacked.
    /// </summary>
    private sealed class CancelingStream(CancellationTokenSource cts) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Cancel();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Cancel());

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Cancel());

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Cancel()
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
    }
}
