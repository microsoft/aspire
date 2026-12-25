// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.InteropServices;
using Aspire.Tray.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;

namespace Aspire.Tray.Tests;

public partial class TrayWorktreeGroupingTests
{
    private static AppHostMenuItem Host(string path, int pid) => TrayPanelSamples.Running(path, pid) with { Checkout = TrayGitCheckoutReader.Read(path) };

    /// <summary>
    /// Waits for checkout reads that outlive the controller. Disposal does not wait for reads
    /// already running, and on Windows a read that still holds a metadata file open makes
    /// deleting the test repository fail.
    /// </summary>
    private static async Task WaitForReadsAsync(Func<int> reading)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (reading() != 0)
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [Theory]
    [InlineData("apphost.cs")]
    [InlineData("AppHost/apphost.cs")]
    public void BareRepositoryWorktreesUseTheRepositoryName(string relativePath)
    {
        using var repo = new TrayWorktreeRepository(bare: true);
        var main = Host(repo.CreateHost("main", "main", relativePath), 1);
        var cart = Host(repo.CreateHost("cart", "feature/cart", relativePath), 2);
        var group = Assert.Single(TrayAppHostGroup.Create([main, cart]));
        Assert.True(group.IsGroup);
        Assert.Equal("Shop", group.Name);
        Assert.Equal("Shop", Assert.Single(TrayAppHostGroup.Create([cart, main])).Name);
    }

    [Theory]
    [InlineData(".bare", "apphost.cs", false)]
    [InlineData(".bare", "AppHost/apphost.cs", false)]
    [InlineData(".bare.git", "apphost.cs", false)]
    // Any name works when Shop/.git points at the repository.
    [InlineData(".repository", "apphost.cs", true)]
    public void WorktreesOfAHiddenBareCloneUseTheContainingDirectoryName(string bareName, string relativePath, bool pointer)
    {
        // Shop/.bare holds the repository, and its worktrees are Shop/main and Shop/cart.
        using var repo = new TrayWorktreeRepository(bare: true) { BareDirectory = Path.Combine("Shop", bareName) };
        var main = repo.CreateHost(Path.Combine("Shop", "main"), "main", relativePath);
        var cart = repo.CreateHost(Path.Combine("Shop", "cart"), "feature/cart", relativePath);
        if (pointer)
        {
            File.WriteAllText(Path.Combine(repo.Root, "Shop", ".git"), $"gitdir: ./{bareName}\n");
        }
        var group = Assert.Single(TrayAppHostGroup.Create([Host(main, 1), Host(cart, 2)]));
        Assert.True(group.IsGroup);
        Assert.Equal("Shop", group.Name);
        Assert.Equal("Shop", Path.GetFileName(group.Hosts[0].Checkout!.RepositoryDirectory));
    }

    [Theory]
    [InlineData(".bare")]
    [InlineData(".bare.git")]
    public void AppHostBesideTheWorktreesOfAHiddenBareCloneHasNoCheckout(string bareName)
    {
        using var repo = new TrayWorktreeRepository(bare: true) { BareDirectory = Path.Combine("Shop", bareName) };
        repo.CreateHost(Path.Combine("Shop", "main"), "main");
        File.WriteAllText(Path.Combine(repo.Root, "Shop", ".git"), $"gitdir: ./{bareName}");
        var path = Path.Combine(repo.Root, "Shop", "scratch", "apphost.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        Assert.Null(TrayGitCheckoutReader.Read(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("gitdir: ./.other")]
    [InlineData("not a pointer")]
    public void RepositoryInAFolderThatDoesNotPointAtItKeepsItsOwnName(string? neighbour)
    {
        // Like a submodule in .git/modules, or one of several repositories kept in one folder.
        using var repo = new TrayWorktreeRepository(bare: true) { BareDirectory = Path.Combine("repositories", ".shop") };
        var path = repo.CreateHost("main", "main", "apphost.cs");
        if (neighbour is not null)
        {
            File.WriteAllText(Path.Combine(repo.Root, "repositories", ".git"), neighbour);
        }
        var host = Host(path, 1);
        Assert.Equal(".shop", Assert.Single(TrayAppHostGroup.Create([host])).Name);
        Assert.Equal(".shop", Path.GetFileName(host.Checkout!.RepositoryDirectory));
    }

    [Theory]
    [InlineData("work/Shop", "home/Shop", "work/Shop", "home/Shop")]
    [InlineData("client-one/platform/src/Shop", "client-two/platform/src/Shop", "client-one/\u2026/Shop", "client-two/\u2026/Shop")]
    public void ApplicationsWithTheSameNameShowWhereTheirRepositoryIs(string firstClone, string secondClone, string firstLocation, string secondLocation)
    {
        using var first = new TrayWorktreeRepository { MainCheckout = Path.Combine(firstClone.Split('/')) };
        using var second = new TrayWorktreeRepository { MainCheckout = Path.Combine(secondClone.Split('/')) };
        AssertLocations(CreateInstances(first, "Shop.AppHost/apphost.cs", 1), CreateInstances(second, "Shop.AppHost/apphost.cs", 3),
            firstLocation, secondLocation);
    }

    [Fact]
    public void ApplicationsWithTheSameNameInOneRepositoryShowWhereTheyAreInIt()
    {
        using var repo = new TrayWorktreeRepository();
        AssertLocations(CreateInstances(repo, "src/Shop.AppHost/apphost.cs", 1), CreateInstances(repo, "samples/Shop.AppHost/apphost.cs", 3),
            "src/Shop.AppHost", "samples/Shop.AppHost");
    }

    [Fact]
    public void ApplicationLocationsStayDistinctWhenTheyDifferInTheMiddle()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        string[] clones = ["team-a/svc-1/src/Shop", "team-a/svc-2/src/Shop", "team-b/svc-1/src/Shop", "team-b/svc-2/src/Shop"];
        clones = [.. clones.Select(clone => Path.Combine(clone.Split('/')))];
        var applications = TrayAppHostGroup.Create([.. clones.SelectMany((clone, index) => Instances(Path.Combine(root, clone), index * 2 + 1))]);
        Assert.Equal(clones, applications.Select(application => application.Location));
    }

    [Fact]
    public void ApplicationLocationsStayDistinctWhenTheirDepthsDiffer()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        string[] clones = ["team-a/v1/src/Shop", "team-b/v1/src/Shop", "team-a/v2/Shop", "team-b/v2/Shop"];
        clones = [.. clones.Select(clone => Path.Combine(clone.Split('/')))];
        var applications = TrayAppHostGroup.Create([.. clones.SelectMany((clone, index) => Instances(Path.Combine(root, clone), index * 2 + 1))]);
        Assert.Equal(clones, applications.Select(application => application.Location));
    }

    [Fact]
    public void ApplicationShowsItsPlaceInTheRepositoryBesideASingleInstanceFromIt()
    {
        using var repo = new TrayWorktreeRepository();
        var single = Host(repo.CreateHost(repo.MainCheckout, "main", "samples/Shop.AppHost/apphost.cs"), 3);
        var applications = TrayAppHostGroup.Create([.. CreateInstances(repo, "src/Shop.AppHost/apphost.cs", 1), single]);
        Assert.Equal([Path.Combine("src", "Shop.AppHost"), null], applications.Select(application => application.Location));
    }

    [Fact]
    public void InstancesFromOneCheckoutStayOrdinaryRows()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var panel = new TrayPanel(new(DiscoveryState.Live, [Host(path, 1), Host(path, 2)], ""), TrayPanelPalette.Light);
        var location = AppHostPresentation.GetLocation(path);
        Assert.Equal([$"Shop, Running · {location} · PID 1", $"Shop, Running · {location} · PID 2"],
            panel.Scene.Targets.Where(target => target.Kind is PanelTargetKind.Row or PanelTargetKind.ToggleApplication).Select(target => target.AccessibleName));
    }

    [Fact]
    public void ApplicationRightUnderARootShowsThatRoot()
    {
        // Only the metadata matters here, so nothing is created at the root of a real drive.
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var applications = TrayAppHostGroup.Create([.. Instances(Path.Combine(root, "Shop"), 1), .. Instances(Path.Combine(root, "home", "work", "Shop"), 3)]);
        Assert.Equal([Path.Combine(root, "Shop"), Path.Combine("work", "Shop")], applications.Select(application => application.Location));
    }

    private static AppHostMenuItem[] Instances(string repository, int pid)
    {
        var path = Path.Combine(repository, "apphost.cs");
        return [.. Enumerable.Range(pid, 2).Select(id => TrayPanelSamples.Running(path, id) with
        {
            Checkout = new(new(repository, "apphost.cs"), Path.Combine(repository, $"{id}"), $"{id}", path, repository, "apphost.cs")
        })];
    }

    [Fact]
    public void ApplicationLocationDiffersFromASingleInstanceWithTheSameName()
    {
        using var repo = new TrayWorktreeRepository { MainCheckout = Path.Combine("work", "src", "Shop") };
        using var clone = new TrayWorktreeRepository { MainCheckout = Path.Combine("home", "src", "Shop") };
        var single = Host(clone.CreateHost(clone.MainCheckout, "main", "apphost.cs"), 3);
        var applications = TrayAppHostGroup.Create([.. CreateInstances(repo, "apphost.cs", 1), single]);
        Assert.Equal([Path.Combine("work", "\u2026", "Shop"), null], applications.Select(application => application.Location));
        Assert.Equal(Path.Combine("src", "Shop"), AppHostPresentation.GetLocation(single.Id.AppHostPath));
    }

    private static AppHostMenuItem[] CreateInstances(TrayWorktreeRepository repo, string relativePath, int pid)
        => [Host(repo.CreateHost(repo.MainCheckout, "main", relativePath), pid), Host(repo.CreateHost("cart", "cart", relativePath), pid + 1)];

    private static void AssertLocations(AppHostMenuItem[] first, AppHostMenuItem[] second, params string[] locations)
    {
        var checkouts = new[] { first[0].Checkout!, second[0].Checkout! };
        var panel = new TrayPanel(new(DiscoveryState.Live, [.. first, .. second], ""), TrayPanelPalette.Light);
        Assert.Equal(locations.Select(location => $"2 instances \u00b7 {location.Replace('/', Path.DirectorySeparatorChar)}"),
            panel.Scene.Commands.OfType<TextCommand>().Where(command => command.Text.StartsWith("2 instances", StringComparison.Ordinal)).Select(command => command.Text));
        var applications = panel.Scene.Accessibility.Where(element => element.Target?.Kind == PanelTargetKind.ToggleApplication).ToArray();
        Assert.Equal(checkouts.Select(checkout => $"{checkout.RelativeAppHostPath} in {checkout.RepositoryDirectory}"),
            applications.Select(element => element.Description));
        Assert.Equal(locations.Select(location => $"Show 2 instances of Shop, Healthy \u00b7 {location.Replace('/', Path.DirectorySeparatorChar)}"),
            applications.Select(element => element.Name));
        Assert.Equal(checkouts.Select(checkout => $"Shop\n{checkout.RepositoryDirectory}\n{checkout.RelativeAppHostPath}"),
            applications.Select(element => element.Target!.Tooltip));
    }

    [Fact]
    public void OnlyAnApplicationSharingItsNameShowsItsLocation()
    {
        using var repo = new TrayWorktreeRepository();
        using var clone = new TrayWorktreeRepository();
        var main = Host(repo.CreateHost("main", "main"), 1);
        var cart = Host(repo.CreateHost("cart", "cart"), 2);
        var standalone = Host(clone.CreateHost("main", "main"), 3);

        Assert.Null(Assert.Single(TrayAppHostGroup.Create([main, cart])).Location);
        var applications = TrayAppHostGroup.Create([main, cart, standalone]);
        Assert.Equal([Path.Combine(Path.GetFileName(repo.Root), "main"), null], applications.Select(application => application.Location));
    }

    [Fact]
    public async Task GitMetadataIsPolledOnlyWhileRequested()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var checkout = TrayGitCheckoutReader.Read(path);
        Assert.NotNull(checkout);
        var time = new FakeTimeProvider();
        var reads = 0;
        var published = System.Threading.Channels.Channel.CreateUnbounded<string>();
        // A new label for every read makes each one publish, once its path can be read again.
        await using var cache = new TrayGitCheckoutCache(time, _ => checkout with { Label = $"{Interlocked.Increment(ref reads)}" });
        cache.Changed += () => published.Writer.TryWrite(cache.Get(path)!.Label);
        async Task<string> NextAsync() => await published.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        cache.SetPaths([path]);
        cache.Start();
        Assert.Equal("1", await NextAsync());
        await AssertIdleAsync(1);

        // Enabling refreshes at once, and then on every tick.
        cache.SetPolling(true);
        Assert.Equal("2", await NextAsync());
        time.Advance(TrayGitCheckoutCache.RefreshInterval);
        Assert.Equal("3", await NextAsync());

        cache.SetPolling(false);
        await AssertIdleAsync(3);

        async Task AssertIdleAsync(int expected)
        {
            time.Advance(TrayGitCheckoutCache.RefreshInterval * 5);
            // Give a refresh that should not have been requested the time to happen.
            await Task.Delay(100);
            Assert.Equal(expected, Volatile.Read(ref reads));
        }
    }

    [Fact]
    public async Task AddingAPathReadsOnlyThatPathWhileNotPolling()
    {
        string[] paths;
        TrayGitCheckout checkout;
        using (var repo = new TrayWorktreeRepository())
        {
            paths = [.. new[] { "main", "cart", "fix", "plain" }.Select(name => Path.GetFullPath(repo.CreateHost(name, name)))];
            checkout = TrayGitCheckoutReader.Read(paths[0])!;
        }
        var noMetadata = paths[3];
        var reads = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var cache = new TrayGitCheckoutCache(new FakeTimeProvider(), path =>
        {
            reads.Writer.TryWrite(path);
            return path == noMetadata ? null : checkout;
        });
        async Task<string[]> NextAsync(int count)
        {
            var next = new List<string>();
            while (next.Count < count)
            {
                next.Add(await reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            }
            return [.. next.Order(StringComparer.Ordinal)];
        }

        cache.Start();
        string[] initial = [noMetadata, paths[0]];
        cache.SetPaths(initial);
        Assert.Equal(initial.Order(StringComparer.Ordinal), await NextAsync(2));
        // Let the first reads finish, so nothing but the cached results keeps them from running again.
        await Task.Delay(100);
        cache.SetPaths([.. initial, paths[1]]);
        Assert.Equal([paths[1]], await NextAsync(1));
        cache.SetPaths([.. initial, paths[1], paths[2]]);
        Assert.Equal([paths[2]], await NextAsync(1));
        await Task.Delay(100);
        Assert.False(reads.Reader.TryRead(out _));
    }

    [Fact]
    public async Task StartAfterDisposalDoesNotExposeCacheErrors()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var client = new TestAppHostClient();
        var controller = new TrayController(client);
        await controller.DisposeAsync();
        var error = Assert.Throws<ObjectDisposedException>(() => controller.RequestStart(path));
        Assert.Equal(typeof(TrayController).FullName, error.ObjectName);
        Assert.Empty(client.StartRequests);
    }

    [Fact]
    public async Task RemovingAndReaddingAPathInvalidatesCachedMetadataImmediately()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var checkout = TrayGitCheckoutReader.Read(path);
        Assert.NotNull(checkout);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<(TrayGitCheckout? Removed, TrayGitCheckout? Readded)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        await using var cache = new TrayGitCheckoutCache(new FakeTimeProvider(), _ =>
        {
            if (Interlocked.Increment(ref reads) > 1)
            {
                release.Task.GetAwaiter().GetResult();
            }
            return checkout;
        });
        cache.Changed += () =>
        {
            if (result.Task.IsCompleted)
            {
                return;
            }
            cache.SetPaths([]);
            var removed = cache.Get(path);
            cache.SetPaths([path]);
            result.TrySetResult((removed, cache.Get(path)));
        };
        cache.SetPaths([path]);
        cache.Start();
        try
        {
            var values = await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(values.Removed);
            Assert.Null(values.Readded);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ReadStartedBeforeAPathWasRemovedAndReaddedIsDiscardedAndRepeated()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var stale = TrayGitCheckoutReader.Read(path);
        Assert.NotNull(stale);
        var fresh = stale with { Label = "replacement" };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<TrayGitCheckout?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        // No time passes, so only the cache itself can request the second read.
        await using var cache = new TrayGitCheckoutCache(new FakeTimeProvider(), _ =>
        {
            if (Interlocked.Increment(ref reads) > 1)
            {
                return fresh;
            }
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return stale;
        });
        cache.Changed += () => published.TrySetResult(cache.Get(path));
        cache.SetPaths([path]);
        cache.Start();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cache.SetPaths([]);
            cache.SetPaths([path]);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(fresh, await published.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, reads);
    }

    [Theory]
    // Git records real absolute paths, so the back-pointer of a worktree reached through a link
    // to the repository's parent only matches once the link is resolved.
    [InlineData(true, false)]
    // A relative pointer such as "../main/.git/worktrees/cart" has to be followed from the real
    // worktree directory when the link points at the worktree itself.
    [InlineData(false, true)]
    public void CheckoutsReachedThroughASymbolicLinkGroupWithTheirRealPaths(bool absolutePointers, bool linkToWorktree)
    {
        using var repo = new TrayWorktreeRepository { AbsolutePointers = absolutePointers };
        var main = repo.CreateHost("main", "main");
        var cart = repo.CreateHost("cart", "feature/cart");
        var application = TrayGitCheckoutReader.Read(main)!.Application;
        Assert.Equal(application, TrayGitCheckoutReader.Read(cart)!.Application);

        var aliasParent = Directory.CreateTempSubdirectory("aspire-tray-alias-");
        var alias = Path.Combine(aliasParent.FullName, "alias");
        var target = linkToWorktree ? Path.Combine(repo.Root, "cart") : repo.Root;
        try
        {
            try
            {
                Directory.CreateSymbolicLink(alias, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("Requires permission to create symbolic links.");
            }

            var aliasedCart = TrayGitCheckoutReader.Read(Path.Combine(alias, Path.GetRelativePath(target, cart)));
            Assert.NotNull(aliasedCart);
            Assert.Equal(application, aliasedCart.Application);
            if (!linkToWorktree)
            {
                Assert.Equal(application, TrayGitCheckoutReader.Read(Path.Combine(alias, Path.GetRelativePath(target, main)))!.Application);
            }
        }
        finally
        {
            if (Directory.Exists(alias))
            {
                // Not recursive: this removes the link and leaves the repository to its owner.
                Directory.Delete(alias);
            }
            aliasParent.Delete(recursive: true);
        }
    }

    [Fact]
    public void NestedRowsOpenTheirOwnDashboardAndDescribeTheirPath()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "feature/cart"), 2) with { CanOpenDashboard = false };
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Light);
        panel.Invoke(Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);

        var descriptions = panel.Scene.Accessibility.Where(element => element.Target?.Kind == PanelTargetKind.Row)
            .Select(element => element.Description);
        Assert.Equal(["Opens the dashboard. " + first.Id.AppHostPath, second.Id.AppHostPath], descriptions);

        var opened = panel.Invoke(new(PanelTargetKind.Row, PanelSection.Running, first.Id)).Action!;
        Assert.Equal(PanelActionKind.OpenDashboard, opened.Kind);
        Assert.Equal(first.Id, opened.Host!.Id);
        Assert.Null(panel.Invoke(new(PanelTargetKind.Row, PanelSection.Running, second.Id)).Action);
    }

    [Fact]
    public void NestedRowTooltipRegionStopsBeforeTheRowButtons()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "feature/cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Light);
        panel.Invoke(Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);

        var scene = panel.Scene;
        var row = Assert.Single(scene.Targets, target => target.Kind == PanelTargetKind.Row && target.Host!.Id == first.Id);
        var dashboard = Assert.Single(scene.Targets, target => target.Kind == PanelTargetKind.Dashboard && target.Host!.Id == first.Id);
        var regions = scene.GetTooltipRegions();
        var rowRegion = Assert.Single(regions, region => region.Text == row.Tooltip).Bounds;

        // Native tooltip rectangles don't stack, so the row's must end where its first button starts.
        Assert.Equal(row.HitBounds with { Width = dashboard.HitBounds.X - row.HitBounds.X }, rowRegion);
        Assert.Equal(dashboard.HitBounds, Assert.Single(regions, region => region.Text == "Open dashboard"
            && region.Bounds.Y == dashboard.HitBounds.Y).Bounds);
        Assert.Equal(scene.Targets.Where(target => target.Tooltip is not null && !target.HitBounds.IsEmpty).Select(target => target.Tooltip),
            regions.Select(region => region.Text));
    }

    [Fact]
    public void CheckoutReachedThroughAWindowsShortPathGroupsWithItsLongPath()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows.");
        using var repo = new TrayWorktreeRepository { AbsolutePointers = true };
        // These names are valid 8.3 names already, so only the repository's own directory is
        // shortened and the repository-relative AppHost path stays the same.
        var main = repo.CreateHost("main", "main", Path.Combine("app", "apphost.cs"));
        var cart = repo.CreateHost("cart", "feature/cart", Path.Combine("app", "apphost.cs"));
        // For example C:\Users\RUNNER~1\AppData\Local\Temp\ASPIRE~1\cart\app\apphost.cs.
        var shortCart = GetShortPath(cart);
        Assert.SkipWhen(shortCart.Equals(cart, StringComparison.OrdinalIgnoreCase), "Requires a volume that generates 8.3 short names.");

        // Git recorded the long names. Path.GetFullPath expands an ordinary short path itself but
        // leaves an extended-length one alone, so this one only matches once the reader expands it.
        var checkout = TrayGitCheckoutReader.Read(@"\\?\" + shortCart);
        Assert.NotNull(checkout);
        Assert.Equal(TrayGitCheckoutReader.Read(main)!.Application, checkout.Application);
    }

    [Fact]
    public void AppHostReachedThroughAShortNameInsideItsCheckoutGroupsWithItsLongPath()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Requires Windows.");
        using var repo = new TrayWorktreeRepository { AbsolutePointers = true };
        var relativePath = Path.Combine("LongApplicationDirectory", "apphost.cs");
        var main = repo.CreateHost("main", "main", relativePath);
        var cart = repo.CreateHost("cart", "feature/cart", relativePath);
        // For example ...\ASPIRE~1\cart\LONGAP~1\apphost.cs: the alias is inside the checkout,
        // in the part of the path that identifies the application.
        var shortCart = GetShortPath(cart);
        Assert.SkipWhen(Path.GetFileName(Path.GetDirectoryName(shortCart))!.Equals("LongApplicationDirectory", StringComparison.OrdinalIgnoreCase),
            "Requires a volume that generates 8.3 short names.");

        var checkout = TrayGitCheckoutReader.Read(@"\\?\" + shortCart);
        Assert.NotNull(checkout);
        Assert.Equal(TrayGitCheckoutReader.Read(main)!.Application, checkout.Application);
        Assert.Equal(TrayGitCheckoutReader.Read(cart), checkout with { Directory = Path.GetDirectoryName(Path.GetDirectoryName(cart))! });
    }

    private static string GetShortPath(string path)
    {
        var buffer = new char[1024];
        uint length;
        unsafe
        {
            fixed (char* pointer = buffer)
            {
                length = GetShortPathName(path, pointer, (uint)buffer.Length);
            }
        }
        Assert.SkipWhen(length == 0 || length >= buffer.Length, "Requires a short path that fits the buffer.");
        return new string(buffer, 0, (int)length);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetShortPathNameW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint GetShortPathName(string path, char* shortPath, uint length);

    [Fact]
    public void GitCanReplaceHeadWhileTheTrayReadsIt()
    {
        using var repo = new TrayWorktreeRepository();
        repo.CreateHost("main", "main");
        var head = Path.Combine(repo.CommonDirectory, "HEAD");
        using var read = TrayGitCheckoutReader.OpenMetadata(head);
        File.WriteAllText(head + ".lock", "ref: refs/heads/feature/cart");
        File.Replace(head + ".lock", head, null);
        Assert.Equal("ref: refs/heads/feature/cart", File.ReadAllText(head));
        using var reader = new StreamReader(read);
        Assert.Equal("ref: refs/heads/main", reader.ReadToEnd());
    }

    [Fact]
    public async Task SlowGitStorageDoesNotBlockUiPublicationOrShutdown()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new TestAppHostClient();
        TrayGitCheckout? ReadCheckout(string hostPath)
        {
            started.TrySetResult();
            try
            {
                release.Task.GetAwaiter().GetResult();
                return TrayGitCheckoutReader.Read(hostPath);
            }
            finally
            {
                finished.TrySetResult();
            }
        }
        await using var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, TimeProvider.System, ReadCheckout);
        Assert.False(started.Task.IsCompleted);
        controller.Start();
        var host = new AppHostInfo(path, 1, "https://localhost:1234/") { ProcessStartTimeUnixMilliseconds = 1001 };
        client.Publish(new([host], DiscoveryState.Live));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Run(() =>
            {
                Assert.Equal(host.DashboardUri, controller.GetDashboardUri(host.Id));
                controller.RequestStop(host.Id);
            }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(host.Id, await client.NextStopAsync());
            await controller.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task StalledCheckoutDoesNotBlockOtherRefreshesOrAccumulateReads()
    {
        using var repo = new TrayWorktreeRepository();
        var blockedPath = TrayAppHostPath.Normalize(repo.CreateHost("main", "main"));
        var healthyPath = TrayAppHostPath.Normalize(repo.CreateHost("cart", "feature/cart"));
        var time = new FakeTimeProvider();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedReads = 0;
        var reading = 0;
        var client = new TestAppHostClient();
        TrayGitCheckout? ReadCheckout(string path)
        {
            Interlocked.Increment(ref reading);
            try
            {
                if (!TrayAppHostPath.Comparer.Equals(path, blockedPath))
                {
                    return TrayGitCheckoutReader.Read(path);
                }
                Interlocked.Increment(ref blockedReads);
                started.TrySetResult();
                try
                {
                    release.Task.GetAwaiter().GetResult();
                    return TrayGitCheckoutReader.Read(path);
                }
                finally
                {
                    finished.TrySetResult();
                }
            }
            finally
            {
                Interlocked.Decrement(ref reading);
            }
        }
        var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time, ReadCheckout);
        var blocked = new AppHostInfo(blockedPath, 1, null) { ProcessStartTimeUnixMilliseconds = 1001 };
        var healthy = new AppHostInfo(healthyPath, 2, null) { ProcessStartTimeUnixMilliseconds = 1002 };
        controller.SetFlyoutVisible(true);
        controller.Start();
        client.Publish(new([blocked, healthy], DiscoveryState.Live));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await TestAppHostClient.WaitForStateAsync(controller,
                state => state.AppHosts.FirstOrDefault(host => host.Id == healthy.Id)?.Checkout?.Label == "feature/cart");
            for (var index = 0; index < 3; index++)
            {
                var branch = $"feature/cart-{index}";
                File.WriteAllText(Path.Combine(repo.CommonDirectory, "worktrees", "cart", "HEAD"), "ref: refs/heads/" + branch);
                time.Advance(TrayGitCheckoutCache.RefreshInterval);
                await TestAppHostClient.WaitForStateAsync(controller,
                    state => state.AppHosts.FirstOrDefault(host => host.Id == healthy.Id)?.Checkout?.Label == branch);
            }
            // Remove the path from both discovery and saved history, then re-add it.
            // The outstanding read still owns its slot until that read actually finishes.
            client.Publish(new([healthy], DiscoveryState.Live));
            await TestAppHostClient.WaitForStateAsync(controller, state => state.AppHosts.Count == 1);
            controller.RemoveRecent(blockedPath);
            client.Publish(new([blocked, healthy], DiscoveryState.Live));
            await TestAppHostClient.WaitForStateAsync(controller, state => state.AppHosts.Count == 2);
            Assert.Equal(1, Volatile.Read(ref blockedReads));
            Assert.Null(controller.State.AppHosts.Single(host => host.Id == blocked.Id).Checkout);
        }
        finally
        {
            // Dispose first: the blocked read was invalidated by the removal above, so a live
            // cache would read the path again as soon as that read is released.
            await controller.DisposeAsync();
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForReadsAsync(() => Volatile.Read(ref reading));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AnOldCardDoesNotScrollFocusAwayFromAnotherRow(bool mouseActivation, bool deferred)
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 250 };
        var first = state.AppHosts[0];
        var later = new PanelTargetKey(PanelTargetKind.Row, PanelSection.Running, state.AppHosts[1].Id);
        if (mouseActivation)
        {
            panel.Focus(later);
            var more = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.More && target.Key.Host == first.Id);
            panel.PointerDown(more.HitBounds.CenterX, more.HitBounds.CenterY);
            panel.PointerUp(more.HitBounds.CenterX, more.HitBounds.CenterY);
            var laterBounds = panel.Scene.Targets.Single(target => target.Key == later).Bounds;
            panel.Scroll(-Math.Max(0, laterBounds.Bottom - panel.Viewport.Bottom));
        }
        else
        {
            panel.Invoke(new(PanelTargetKind.More, PanelSection.Running, first.Id));
            panel.Key(PanelKey.Home);
            for (var step = 0; step < 20 && panel.FocusedTarget != later; step++)
            {
                panel.Key(PanelKey.Down);
            }
        }
        Assert.Equal(later, panel.FocusedTarget);
        var row = panel.Scene.Targets.Single(target => target.Key == later);
        Assert.True(panel.Viewport.Contains(row.Bounds));
        Assert.Equal(first.Id, panel.ActionsRow!.Value.Host);
        var scroll = panel.ScrollOffset;
        var update = state with { Status = "Updated" };
        if (deferred)
        {
            panel.PointerDown(row.HitBounds.CenterX, row.HitBounds.CenterY);
            Assert.False(panel.Update(update));
            panel.PointerUp(-1, -1);
        }
        else
        {
            panel.Update(update);
        }
        Assert.Equal(later, panel.FocusedTarget);
        Assert.Equal(scroll, panel.ScrollOffset);
        Assert.True(panel.Viewport.Contains(panel.Scene.Targets.Single(target => target.Key == later).Bounds));
    }

    [Fact]
    public async Task GitCacheRefreshesBranchesWithoutRereadingOnUiActions()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var time = new FakeTimeProvider();
        var reads = 0;
        var client = new TestAppHostClient();
        TrayGitCheckout? ReadCheckout(string hostPath)
        {
            Interlocked.Increment(ref reads);
            return TrayGitCheckoutReader.Read(hostPath);
        }
        await using var controller = new TrayController(client, new MemoryTraySavedStateStore(), 10, time, ReadCheckout);
        controller.Start();
        var host = new AppHostInfo(path, 1, "https://localhost:1234/") { ProcessStartTimeUnixMilliseconds = 1001 };
        client.Publish(new([host], DiscoveryState.Live));
        await TestAppHostClient.WaitForStateAsync(controller, state => state.AppHosts.SingleOrDefault()?.Checkout?.Label == "main");
        var initialReads = Volatile.Read(ref reads);
        File.WriteAllText(Path.Combine(repo.CommonDirectory, "HEAD"), "ref: refs/heads/feature/cart");
        controller.GetDashboardUri(host.Id);
        controller.SetPinned(path, true);
        Assert.Equal(initialReads, Volatile.Read(ref reads));
        Assert.Equal("main", Assert.Single(controller.State.AppHosts).Checkout!.Label);
        controller.SetFlyoutVisible(true);
        await TestAppHostClient.WaitForStateAsync(controller, state => state.AppHosts.SingleOrDefault()?.Checkout?.Label == "feature/cart");
        Assert.True(Volatile.Read(ref reads) > initialReads);
    }

    [Fact]
    public async Task OfflineGitBranchesRefreshWithoutDiscoveryUpdates()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var time = new FakeTimeProvider();
        var store = new TestTraySavedStateStore(new([new(path, false, true)]));
        await using var controller = new TrayController(new TestAppHostClient(), store, 10, time);
        controller.Start();
        await TestAppHostClient.WaitForStateAsync(controller, state => state.RecentAppHosts.SingleOrDefault()?.Checkout?.Label == "main");
        File.WriteAllText(Path.Combine(repo.CommonDirectory, "HEAD"), "ref: refs/heads/feature/cart");
        controller.SetFlyoutVisible(true);
        await TestAppHostClient.WaitForStateAsync(controller, state => state.RecentAppHosts.SingleOrDefault()?.Checkout?.Label == "feature/cart");
    }

    [Fact]
    public void DiscoveryDoesNotUndoScrollingAwayFromAnOpenCard()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 250 };
        var host = state.AppHosts[0];
        panel.Invoke(new(PanelTargetKind.More, PanelSection.Running, host.Id));
        var pin = new PanelTargetKey(PanelTargetKind.TogglePin, PanelSection.Running, host.Id);
        panel.Focus(pin);
        panel.Scroll(-10000);
        var scroll = panel.ScrollOffset;
        Assert.True(panel.Scene.Targets.Single(target => target.Key == pin).HitBounds.IsEmpty);
        panel.Update(state with { Status = "Updated" });
        Assert.Equal(scroll, panel.ScrollOffset);
        Assert.True(panel.Scene.Targets.Single(target => target.Key == pin).HitBounds.IsEmpty);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RegroupingRevealsFocusedCardControlsInAConstrainedViewport(bool confirmation, bool deferred)
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), confirmation ? 0 : 1) with { IsRunning = !confirmation };
        var second = Host(repo.CreateHost("cart", "cart"), confirmation ? 0 : 2) with { IsRunning = !confirmation };
        TrayViewState State(params AppHostMenuItem[] hosts) => confirmation
            ? new(DiscoveryState.Live, [], "") { RecentAppHosts = hosts }
            : new(DiscoveryState.Live, hosts, "");
        var panel = new TrayPanel(State(first), TrayPanelPalette.Light) { MaxHeight = 250 };
        var section = confirmation ? PanelSection.Recent : PanelSection.Running;
        if (confirmation)
        {
            panel.ConfirmRemoveMissing(first);
        }
        else
        {
            panel.Invoke(new(PanelTargetKind.More, section, first.Id));
            panel.Focus(new(PanelTargetKind.TogglePin, section, first.Id));
        }
        var focused = panel.FocusedTarget!.Value;
        var before = panel.Scene.Targets.Single(target => target.Key == focused);
        Assert.True(panel.Viewport.Contains(before.Bounds));
        if (deferred)
        {
            // Hold a non-acting row press while discovery inserts the application header.
            var row = panel.Scene.Targets.FirstOrDefault(target => target.Kind == PanelTargetKind.Row && !target.HitBounds.IsEmpty)
                ?? panel.Scene.Targets.Single(target => target.Key == focused);
            panel.PointerDown(row.HitBounds.CenterX, row.HitBounds.CenterY);
            Assert.False(panel.Update(State(first, second)));
            panel.PointerUp(-1, -1);
        }
        else
        {
            Assert.True(panel.Update(State(first, second)));
        }
        var after = panel.Scene.Targets.Single(target => target.Key == focused);
        Assert.Equal(focused, panel.FocusedTarget);
        Assert.True(panel.Viewport.Contains(after.Bounds));
        Assert.False(after.HitBounds.IsEmpty);
    }

    [Theory]
    // A row or button holding keyboard focus.
    [InlineData((int)PanelTargetKind.Row, false)]
    [InlineData((int)PanelTargetKind.Stop, false)]
    // An action list opened with the mouse while another row still holds hidden keyboard focus.
    [InlineData((int)PanelTargetKind.CopyPath, true)]
    public void RegroupingKeepsWhatTheUserIsWorkingWithVisible(int kind, bool openActionsWithMouse)
    {
        using var repo = new TrayWorktreeRepository();
        var other = TrayPanelSamples.Many().AppHosts.First(host => host.Id.AppHostPid != 0);
        var first = Host(repo.CreateHost("main", "main"), 90001);
        var second = Host(repo.CreateHost("cart", "cart"), 90002);
        var panel = new TrayPanel(new(DiscoveryState.Live, [other, first], ""), TrayPanelPalette.Light) { MaxHeight = 250 };
        var target = new PanelTargetKey((PanelTargetKind)kind, PanelSection.Running, first.Id);
        if (openActionsWithMouse)
        {
            panel.FocusFirst();
            var more = panel.Scene.Targets.Single(item => item.Key == target with { Kind = PanelTargetKind.More });
            panel.PointerDown(more.HitBounds.CenterX, more.HitBounds.CenterY);
            panel.PointerUp(more.HitBounds.CenterX, more.HitBounds.CenterY);
            Assert.Equal(other.Id, panel.FocusedTarget!.Value.Host);
        }
        else
        {
            panel.Focus(target);
        }
        var before = panel.Scene.Targets.Single(item => item.Key == target);
        Assert.True(panel.Viewport.Contains(before.Bounds));

        panel.Update(new(DiscoveryState.Live, [other, second, first], ""));
        var after = panel.Scene.Targets.Single(item => item.Key == target);
        Assert.True(panel.Viewport.Contains(after.Bounds));
    }

    [Fact]
    public void ExpandingAnApplicationAtTheBottomShowsItsInstances()
    {
        using var repo = new TrayWorktreeRepository();
        var others = TrayPanelSamples.Many().AppHosts.Where(host => host.Id.AppHostPid != 0).Take(3);
        var instances = CreateInstances(repo, "Shop.AppHost/apphost.cs", 90001);
        var panel = new TrayPanel(new(DiscoveryState.Live, [.. others, .. instances], ""), TrayPanelPalette.Light) { MaxHeight = 270 };
        var toggle = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.ToggleApplication).Key;
        panel.Focus(toggle);
        panel.Invoke(toggle);
        Assert.All(panel.Scene.Targets.Where(target => target.Key == toggle
            || (target.Kind == PanelTargetKind.Row && instances.Any(host => host.Id == target.Key.Host))),
            target => Assert.True(panel.Viewport.Contains(target.Bounds)));
    }

    [Theory]
    [InlineData("apphost.cs", "main")]
    [InlineData("AppHost/apphost.cs", "main")]
    [InlineData("Shop.AppHost/apphost.cs", "Shop")]
    public void ApplicationTitleDoesNotDependOnTheFirstLiveCheckout(string relativePath, string expected)
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("feature-first", "feature/first", relativePath), 1);
        var second = Host(repo.CreateHost("feature-second", "feature/second", relativePath), 2);
        var third = Host(repo.CreateHost("feature-third", "feature/third", relativePath), 3);
        Assert.Equal(expected, Assert.Single(TrayAppHostGroup.Create([first, second])).Name);
        Assert.Equal(expected, Assert.Single(TrayAppHostGroup.Create([second, first])).Name);
        Assert.Equal(expected, Assert.Single(TrayAppHostGroup.Create([second, third])).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopiedAndForgedGitPointersDoNotJoinAnotherCheckout(bool pointAtMain)
    {
        using var repo = new TrayWorktreeRepository();
        var original = repo.CreateHost("original", "cart");
        var copy = repo.CreateHost("copy", "other");
        var originalPointer = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(original))!, ".git");
        var copyPointer = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(copy))!, ".git");
        File.WriteAllText(copyPointer, pointAtMain ? "gitdir: " + repo.CommonDirectory : File.ReadAllText(originalPointer));
        Assert.NotNull(TrayGitCheckoutReader.Read(original));
        Assert.Null(TrayGitCheckoutReader.Read(copy));
        var groups = TrayAppHostGroup.Create([Host(original, 1), Host(copy, 2)]);
        Assert.Equal(2, groups.Count);
        Assert.All(groups, group => Assert.False(group.IsGroup));
    }

    [Fact]
    public void PrimaryCheckoutWithASeparateGitDirectoryGroupsWithItsLinkedWorktree()
    {
        // The layout "git init --separate-git-dir=Shop.git main" leaves, plus a linked worktree:
        //   main/.git                  gitdir: <root>/Shop.git
        //   Shop.git/worktrees/cart    commondir and gitdir, as for any linked worktree
        using var repo = new TrayWorktreeRepository(bare: true);
        var cart = repo.CreateHost("cart", "feature/cart");
        var mainRoot = Path.Combine(repo.Root, "main");
        var main = Path.Combine(mainRoot, "Shop.AppHost", "apphost.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(main)!);
        File.WriteAllText(main, "");
        File.WriteAllText(Path.Combine(mainRoot, ".git"), "gitdir: " + repo.CommonDirectory);

        var group = Assert.Single(TrayAppHostGroup.Create([Host(main, 1), Host(cart, 2)]));
        Assert.True(group.IsGroup);
        Assert.Equal(["main", "feature/cart"], group.Hosts.Select(host => host.DisplayName));
    }

    [Fact]
    public void AppHostLinkedToAnotherFileInItsDirectoryKeepsItsOwnName()
    {
        using var repo = new TrayWorktreeRepository();
        var main = repo.CreateHost("main", "main");
        var cart = repo.CreateHost("cart", "feature/cart");
        var target = Path.Combine(Path.GetDirectoryName(cart)!, "apphost.dev.cs");
        File.Move(cart, target);
        try
        {
            File.CreateSymbolicLink(cart, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Requires permission to create symbolic links.");
        }
        Assert.Equal(TrayGitCheckoutReader.Read(main)!.Application, TrayGitCheckoutReader.Read(cart)!.Application);
    }

    [Fact]
    public void ReftablePlaceholderHeadIsNotShownAsABranch()
    {
        using var repo = new TrayWorktreeRepository();
        // "git init --ref-format=reftable" keeps "ref: refs/heads/.invalid" in every HEAD file.
        var main = TrayGitCheckoutReader.Read(repo.CreateHost("main", ".invalid"));
        var cart = TrayGitCheckoutReader.Read(repo.CreateHost("cart", ".invalid"));
        Assert.Equal("main", main!.Label);
        Assert.Equal("cart", cart!.Label);
        Assert.Equal(main.Application, cart.Application);
    }

    [Fact]
    public async Task GitRefreshDoesNotProbeRecentSourceFiles()
    {
        using var repo = new TrayWorktreeRepository();
        // Spelled as the controller normalizes it, so pinning below finds this saved entry.
        var path = repo.CreateHost("main", "main", Path.Combine("Shop.AppHost", "apphost.cs"));
        var otherPath = Path.Combine(repo.Root, "share", "apphost.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(otherPath)!);
        File.WriteAllText(otherPath, "");
        var store = new TestTraySavedStateStore(new([new(path, false, true), new(otherPath, false, true)]));
        var reading = 0;
        TrayGitCheckout? ReadCheckout(string hostPath)
        {
            Interlocked.Increment(ref reading);
            try
            {
                return TrayGitCheckoutReader.Read(hostPath);
            }
            finally
            {
                Interlocked.Decrement(ref reading);
            }
        }
        var controller = new TrayController(new TestAppHostClient(), store, 10, new FakeTimeProvider(), ReadCheckout);
        try
        {
            controller.Start();
            await TestAppHostClient.WaitForStateAsync(controller, state => state.RecentAppHosts is [{ Checkout.Label: "main" }, ..]);

            // A probe would notice the missing file, and block the controller if it were on a stalled share.
            File.Delete(otherPath);
            File.WriteAllText(Path.Combine(repo.CommonDirectory, "HEAD"), "ref: refs/heads/feature/cart");
            controller.SetFlyoutVisible(true);
            await TestAppHostClient.WaitForStateAsync(controller, state => state.RecentAppHosts is [{ Checkout.Label: "feature/cart" }, ..]);
            Assert.Equal(["Stopped", "Stopped"], controller.State.RecentAppHosts.Select(host => host.Subtitle));

            controller.SetPinned(path, true);
            Assert.Equal("AppHost source file not found", Assert.Single(controller.State.RecentAppHosts).Subtitle);
        }
        finally
        {
            await controller.DisposeAsync();
            await WaitForReadsAsync(() => Volatile.Read(ref reading));
        }
    }

    [Fact]
    public void UnchangedUpdateDoesNotUndoAPartialScrollOfAnOpenCard()
    {
        var state = TrayPanelSamples.Many();
        var panel = new TrayPanel(state, TrayPanelPalette.Light) { MaxHeight = 400 };
        var host = state.AppHosts[0];
        panel.Invoke(new(PanelTargetKind.More, PanelSection.Running, host.Id));
        var pin = new PanelTargetKey(PanelTargetKind.TogglePin, PanelSection.Running, host.Id);
        panel.Focus(pin);
        var row = panel.Scene.Targets.Single(target => target.Key == new PanelTargetKey(PanelTargetKind.Row, PanelSection.Running, host.Id));
        // Scroll the card's row half out of view, leaving the focused item visible.
        panel.Scroll(-(row.Bounds.Y - panel.Viewport.Y + row.Bounds.Height / 2));
        var scroll = panel.ScrollOffset;
        Assert.NotEqual(0, scroll);
        Assert.False(panel.Viewport.Contains(panel.Scene.Targets.Single(target => target.Key == row.Key).Bounds));
        Assert.True(panel.Viewport.Contains(panel.Scene.Targets.Single(target => target.Key == pin).Bounds));

        panel.Update(state with { Status = "Updated" });
        Assert.Equal(scroll, panel.ScrollOffset);
        Assert.Equal(pin, panel.FocusedTarget);
    }

    [Theory]
    [InlineData((int)PanelTargetKind.Row)]
    [InlineData((int)PanelTargetKind.Stop)]
    public void FocusedStandaloneRowStaysFocusedWhenDiscoveryFormsAGroup(int kind)
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first], ""), TrayPanelPalette.Light);
        var focused = new PanelTargetKey((PanelTargetKind)kind, PanelSection.Running, first.Id);
        panel.Focus(focused);
        Assert.Equal(focused, panel.FocusedTarget);

        panel.Update(new(DiscoveryState.Live, [first, second], ""));
        Assert.Single(panel.Scene.Targets, target => target.Key == focused);
        Assert.Equal(focused, panel.FocusedTarget);
        var action = panel.Key(PanelKey.Enter).Action!;
        Assert.Equal(first.Id, action.Host!.Id);

        // Collapsing the group with the pointer leaves focus on the hidden row for one layout;
        // that must not open the group again.
        var toggle = Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication);
        panel.PointerDown(toggle.HitBounds.CenterX, toggle.HitBounds.CenterY);
        panel.PointerUp(toggle.HitBounds.CenterX, toggle.HitBounds.CenterY);
        Assert.All(panel.Scene.Targets, target => Assert.Null(target.Host));
    }

    [Fact]
    public void EmptyGitDirectoryAndRemovedCheckoutDoNotInheritAncestorMetadata()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("main", "main");
        var removed = Path.Combine(Path.GetDirectoryName(repo.CommonDirectory)!, "removed", "apphost.cs");
        Assert.Null(TrayGitCheckoutReader.Read(removed));
        File.Delete(Path.Combine(repo.CommonDirectory, "HEAD"));
        Assert.Null(TrayGitCheckoutReader.Read(path));
    }

    [Fact]
    public void OpenActionsRemainVisibleWhenDiscoveryFormsAGroup()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first], ""), TrayPanelPalette.Light);
        panel.Invoke(new(PanelTargetKind.More, PanelSection.Running, first.Id));
        panel.Update(new(DiscoveryState.Live, [first, second], ""));
        Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.TogglePin && target.Key.Host == first.Id);
        Assert.Equal(new PanelTargetKey(PanelTargetKind.More, PanelSection.Running, first.Id), panel.FocusedTarget);
        Assert.Null(panel.Key(PanelKey.Escape).Action);
        Assert.Null(panel.ActionsRow);
        Assert.Equal(PanelActionKind.Close, panel.Key(PanelKey.Escape).Action!.Kind);
        panel.Invoke(new(PanelTargetKind.More, PanelSection.Running, first.Id));
        panel.Invoke(Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);
        Assert.Null(panel.ActionsRow);
        Assert.All(panel.Scene.Targets, target => Assert.Null(target.Host));
        Assert.Equal(PanelActionKind.Close, panel.Key(PanelKey.Escape).Action!.Kind);
    }

    [Fact]
    public void ExpandedApplicationIsForgottenWhenItsInstancesGoAway()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Light);
        panel.Invoke(Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);
        Assert.Equal([first.Id, second.Id], panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.Key.Host));

        panel.Update(new(DiscoveryState.Live, [], ""));
        Assert.DoesNotContain(panel.Scene.Targets, target => target.Kind == PanelTargetKind.Row);

        panel.Update(new(DiscoveryState.Live, [first, second], ""));
        Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication);
        Assert.All(panel.Scene.Targets, target => Assert.Null(target.Host));
    }

    [Fact]
    public void ExpansionSurvivesAGroupShrinkingToOneInstanceDuringARestart()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Light);
        panel.Invoke(Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);

        // The stopped instance is gone for a whole snapshot before its new process is discovered.
        panel.Update(new(DiscoveryState.Live, [first], ""));
        Assert.Equal(first.Id, Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.Row).Key.Host);

        var restarted = second with { Id = second.Id with { ProcessStartTimeUnixMilliseconds = 5000 } };
        panel.Update(new(DiscoveryState.Live, [first, restarted], ""));
        Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication);
        Assert.Equal([first.Id, restarted.Id], panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.Key.Host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingFileConfirmationRevealsItsGroupAndKeepsKeyboardFocus(bool groupFormsAfterConfirm)
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 0) with { IsRunning = false, CanStart = true };
        var second = Host(repo.CreateHost("cart", "cart"), 0) with { IsRunning = false, CanStart = true };
        var initial = groupFormsAfterConfirm ? new[] { first } : new[] { first, second };
        var panel = new TrayPanel(new(DiscoveryState.Live, [], "") { RecentAppHosts = initial }, TrayPanelPalette.Light);
        panel.ConfirmRemoveMissing(first);
        if (groupFormsAfterConfirm)
        {
            panel.Update(new(DiscoveryState.Live, [], "") { RecentAppHosts = [first, second] });
        }
        var cancel = Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ConfirmCancel);
        Assert.False(cancel.HitBounds.IsEmpty);
        Assert.Equal(cancel.Key, panel.FocusedTarget);
        panel.Invoke(new(PanelTargetKind.ConfirmAccept, PanelSection.Recent, first.Id));
        Assert.Null(panel.Confirmation);
        Assert.Equal(PanelActionKind.Close, panel.Key(PanelKey.Escape).Action!.Kind);
    }

    [Theory]
    [InlineData((int)AppHostHealth.Healthy, false, false, true, "Healthy")]
    [InlineData((int)AppHostHealth.Warning, false, false, true, "Needs attention")]
    [InlineData((int)AppHostHealth.Unhealthy, false, false, true, "Unhealthy")]
    [InlineData((int)AppHostHealth.Unknown, false, false, true, "Running")]
    [InlineData((int)AppHostHealth.NoResources, false, false, true, "Running")]
    [InlineData((int)AppHostHealth.Healthy, true, false, true, "Starting or stopping")]
    [InlineData((int)AppHostHealth.Healthy, false, true, true, "Stopped")]
    [InlineData((int)AppHostHealth.Healthy, false, false, false, "Status unavailable")]
    public void CollapsedApplicationsExposeAggregateStatusToNativeAccessibility(int health, bool starting, bool stopped, bool live, string expected)
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1) with { Health = (AppHostHealth)health, IsStarting = starting, IsRunning = !stopped };
        var second = Host(repo.CreateHost("cart", "cart"), 2);
        var panel = new TrayPanel(new(live ? DiscoveryState.Live : DiscoveryState.Disconnected, [first, second], ""), TrayPanelPalette.Light);
        var application = Assert.Single(panel.Scene.Accessibility, element => element.Target?.Kind == PanelTargetKind.ToggleApplication);
        Assert.Equal($"{first.Checkout!.RelativeAppHostPath} in {first.Checkout.RepositoryDirectory}", application.Description);
        Assert.Equal($"Show 2 instances of Shop, {expected}", application.Name);
    }

    [Fact]
    public void PidDisambiguationUsesDisplayedRowsRatherThanCollapsedApplicationNames()
    {
        using var shop = new TrayWorktreeRepository();
        using var billing = new TrayWorktreeRepository();
        var first = Host(shop.CreateHost("main", "main"), 1);
        var second = Host(shop.CreateHost("cart", "cart"), 2);
        var third = Host(billing.CreateHost("main", "main", "Billing.AppHost/apphost.cs"), 3);
        var fourth = Host(billing.CreateHost("fix", "fix", "Billing.AppHost/apphost.cs"), 4);
        var standalone = Host(shop.CreateHost("standalone", "standalone"), 5) with { Checkout = null };
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second, third, fourth, standalone], ""), TrayPanelPalette.Light);
        var row = Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.Row);
        Assert.Equal(standalone.Id, row.Host!.Id);
        Assert.Equal("Shop, Running · " + AppHostPresentation.GetLocation(standalone.Id.AppHostPath), row.AccessibleName);
        foreach (var application in panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.ToggleApplication).ToArray())
        {
            panel.Invoke(application.Key);
        }
        var mainRows = panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row && target.Host!.DisplayName == "main").ToArray();
        Assert.Equal([first.Id, third.Id], mainRows.Select(target => target.Host!.Id));
        // The same branch name in another application is not a reason to show the PID.
        Assert.Equal([$"main, Running · {CheckoutLocation(shop, "main")}", $"main, Running · {CheckoutLocation(billing, "main")}"],
            mainRows.Select(target => target.AccessibleName));
    }

    private static string CheckoutLocation(TrayWorktreeRepository repo, string checkout) => Path.Combine(Path.GetFileName(repo.Root), checkout);

    [Fact]
    public void NestedRowsShowTheirCheckoutAndOnlyRepeatedInstancesShowTheirPid()
    {
        using var repo = new TrayWorktreeRepository();
        var main = repo.CreateHost("main", "main", "src/Shop.AppHost/apphost.cs");
        var cart = Host(repo.CreateHost("cart", "feature/cart", "src/Shop.AppHost/apphost.cs"), 3);
        var panel = new TrayPanel(new(DiscoveryState.Live, [Host(main, 1), Host(main, 2), cart], ""), TrayPanelPalette.Light);
        panel.Invoke(Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);
        Assert.Equal([$"1. main, Running · {CheckoutLocation(repo, "main")} · PID 1", $"2. main, Running · {CheckoutLocation(repo, "main")} · PID 2",
            $"feature/cart, Running · {CheckoutLocation(repo, "cart")}"],
            panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.AccessibleName));
    }

    [Fact]
    public void RelatedWorktreesGroupButClonesAndDifferentAppHostsRemainSeparate()
    {
        using var repo = new TrayWorktreeRepository();
        using var clone = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "feature/cart"), 2);
        var detached = Host(repo.CreateHost("experiment", null), 3);
        var other = Host(repo.CreateHost("other", "other", "Other.AppHost/apphost.cs"), 4);
        var cloned = Host(clone.CreateHost("main", "main"), 5);
        var groups = TrayAppHostGroup.Create([first, other, cloned, second, detached]);

        Assert.Equal(3, groups.Count);
        Assert.Equal([first.Id, second.Id, detached.Id], groups[0].Hosts.Select(host => host.Id));
        Assert.Equal(["main", "feature/cart", "experiment"], groups[0].Hosts.Select(host => host.DisplayName));
        Assert.Same(other, Assert.Single(groups[1].Hosts));
        Assert.Same(cloned, Assert.Single(groups[2].Hosts));
        Assert.False(groups[1].IsGroup);
        Assert.False(groups[2].IsGroup);
    }

    [Fact]
    public void MissingOrMalformedGitMetadataKeepsHostsVisibleAndSeparate()
    {
        using var repo = new TrayWorktreeRepository();
        var path = repo.CreateHost("cart", "feature/cart");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, ".git"), "not a git pointer");
        var first = Host(path, 1);
        var second = Host(path, 2);
        Assert.Null(first.Checkout);
        Assert.Equal(2, TrayAppHostGroup.Create([first, second]).Count);
        Assert.Null(TrayGitCheckoutReader.Read(Path.Combine(repo.CommonDirectory, "..", "..", "missing", "apphost.cs")));
    }

    [Fact]
    public void OnlyDuplicateBranchLabelsAreNumbered()
    {
        using var repo = new TrayWorktreeRepository();
        var branch = new string('x', 80);
        var first = Host(repo.CreateHost("first", branch), 1);
        var second = Host(repo.CreateHost("second", branch), 2);
        var other = Host(repo.CreateHost("other", branch + "y"), 3);
        var group = Assert.Single(TrayAppHostGroup.Create([first, second, other]));
        Assert.Equal(["1. " + branch, "2. " + branch, branch + "y"], group.Hosts.Select(host => host.DisplayName));
        Assert.Equal([first.Id, second.Id, other.Id], group.Hosts.Select(host => host.Id));
    }

    [Fact]
    public void GeneratedLabelsDoNotCollideWithLiteralBranchNames()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("first", "cart"), 1);
        var second = Host(repo.CreateHost("second", "cart"), 2);
        var third = Host(repo.CreateHost("third", "1. cart"), 3);
        var group = Assert.Single(TrayAppHostGroup.Create([first, second, third]));
        Assert.Equal(["1. cart", "2. cart", "3.1. 1. cart"], group.Hosts.Select(host => host.DisplayName));
    }

    [Fact]
    public void KeyboardAndPointerActivationDoNotRetargetAReplacedProcess()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Light);
        panel.FocusFirst();
        Assert.Equal(PanelTargetKind.ToggleApplication, panel.FocusedTarget!.Value.Kind);
        panel.Key(PanelKey.Enter);
        var stop = panel.Scene.Targets.Single(target => target.Kind == PanelTargetKind.Stop && target.Key.Host == first.Id);
        var point = stop.HitBounds;
        panel.PointerDown(point.CenterX, point.CenterY);
        var replacement = first with { Id = first.Id with { ProcessStartTimeUnixMilliseconds = 5000 } };
        Assert.False(panel.Update(new(DiscoveryState.Live, [replacement, second], "")));
        // The controller validates this old lifetime again before executing the returned action.
        Assert.Equal(first.Id, panel.PointerUp(point.CenterX, point.CenterY).Action!.Host!.Id);
        Assert.Null(panel.Invoke(stop.Key).Action);
        Assert.Equal(replacement.Id, panel.Invoke(stop.Key with { Host = replacement.Id }).Action!.Host!.Id);
    }

    [Fact]
    public void ExpandingThePanelExposesOnlyInstanceActionsAndPreservesTheirIdentity()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "feature/cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Light);
        var toggle = Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key;
        Assert.All(panel.Scene.Targets, target => Assert.Null(target.Host));

        Assert.Null(panel.Invoke(toggle).Action);
        Assert.Equal([first.Id, second.Id], panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.Host!.Id));
        Assert.Equal(["main", "feature/cart"], panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.Host!.DisplayName));
        var stop = panel.Invoke(new(PanelTargetKind.Stop, PanelSection.Running, second.Id)).Action!;
        Assert.Equal(PanelActionKind.Stop, stop.Kind);
        Assert.Equal(second.Id, stop.Host!.Id);
        panel.Invoke(new(PanelTargetKind.More, PanelSection.Running, first.Id));
        var pin = panel.Invoke(new(PanelTargetKind.TogglePin, PanelSection.Running, first.Id)).Action!;
        Assert.Equal(PanelActionKind.TogglePin, pin.Kind);
        Assert.Equal(first.Id, pin.Host!.Id);
        panel.Invoke(toggle);
        Assert.All(panel.Scene.Targets, target => Assert.Null(target.Host));
    }

    [Fact]
    public void ExpansionSurvivesReplacementAndReorderingButOldActionsDoNot()
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1);
        var second = Host(repo.CreateHost("cart", "feature/cart"), 2);
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], ""), TrayPanelPalette.Dark);
        var toggle = Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key;
        panel.Invoke(toggle);
        var oldStop = new PanelTargetKey(PanelTargetKind.Stop, PanelSection.Running, first.Id);
        var replacement = first with { Id = first.Id with { ProcessStartTimeUnixMilliseconds = 5000 } };
        panel.Update(new(DiscoveryState.Live, [second, replacement], ""));
        Assert.Equal(toggle, Assert.Single(panel.Scene.Targets, target => target.Kind == PanelTargetKind.ToggleApplication).Key);
        Assert.Equal([second.Id, replacement.Id], panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.Host!.Id));
        Assert.Null(panel.Invoke(oldStop).Action);
        Assert.Equal(replacement.Id, panel.Invoke(oldStop with { Host = replacement.Id }).Action!.Host!.Id);
    }

    [Fact]
    public void PinnedAndRecentApplicationsExpandIndependentlyAndRetainStartActions()
    {
        using var repo = new TrayWorktreeRepository();
        AppHostMenuItem Offline(string checkout) => Host(repo.CreateHost(checkout, checkout), 0) with
        {
            IsRunning = false, CanOpenDashboard = false, CanStop = false, CanStart = true
        };
        var first = Offline("main");
        var second = Offline("cart");
        var third = Offline("experiment");
        var fourth = Offline("fix");
        var panel = new TrayPanel(new(DiscoveryState.Live, [first, second], "") { RecentAppHosts = [third, fourth] }, TrayPanelPalette.Light);
        panel.Invoke(new(PanelTargetKind.ToggleRecent, PanelSection.Recent, null));
        var toggles = panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.ToggleApplication).ToArray();
        Assert.Equal([PanelSection.Pinned, PanelSection.Recent], toggles.Select(target => target.Key.Section));
        panel.Invoke(toggles[1].Key);
        Assert.Equal([third.Id, fourth.Id], panel.Scene.Targets.Where(target => target.Kind == PanelTargetKind.Row).Select(target => target.Host!.Id));
        var start = panel.Invoke(new(PanelTargetKind.Start, PanelSection.Recent, fourth.Id)).Action!;
        Assert.True(start.Recent);
        Assert.Equal(fourth.Id, start.Host!.Id);
        Assert.Equal(PanelActionKind.Start, start.Kind);
    }

    [Fact]
    public async Task DiscoveryCapturesGitMetadataForRunningPinnedAndRecentEntries()
    {
        using var repo = new TrayWorktreeRepository();
        var first = repo.CreateHost("main", "main");
        var second = repo.CreateHost("cart", "feature/cart");
        var third = repo.CreateHost("experiment", null);
        var client = new TestAppHostClient();
        var store = new TestTraySavedStateStore(new([new(second, true, true), new(third, false, true)]));
        var reading = 0;
        TrayGitCheckout? ReadCheckout(string hostPath)
        {
            Interlocked.Increment(ref reading);
            try
            {
                return TrayGitCheckoutReader.Read(hostPath);
            }
            finally
            {
                Interlocked.Decrement(ref reading);
            }
        }
        // Time stands still, so no refresh tick starts a read while the test finishes.
        var controller = new TrayController(client, store, 10, new FakeTimeProvider(), ReadCheckout);
        try
        {
            controller.Start();
            client.Publish(new([new(first, 1, null) { ProcessStartTimeUnixMilliseconds = 1001 }], DiscoveryState.Live));
            await TestAppHostClient.WaitForStateAsync(controller, state => state.AppHosts.Count == 2
                && state.AppHosts.All(host => host.Checkout is not null) && state.RecentAppHosts.All(host => host.Checkout is not null));
            Assert.Equal(["main", "feature/cart"], controller.State.AppHosts.Select(host => host.Checkout!.Label));
            Assert.Equal("experiment", Assert.Single(controller.State.RecentAppHosts).Checkout!.Label);
        }
        finally
        {
            await controller.DisposeAsync();
            await WaitForReadsAsync(() => Volatile.Read(ref reading));
        }
    }

    [Theory]
    [InlineData((int)AppHostHealth.Healthy, (int)AppHostHealth.Unhealthy, (int)PanelStatusGlyph.Unhealthy)]
    [InlineData((int)AppHostHealth.Healthy, (int)AppHostHealth.Unknown, (int)PanelStatusGlyph.Unknown)]
    [InlineData((int)AppHostHealth.Warning, (int)AppHostHealth.Healthy, (int)PanelStatusGlyph.Warning)]
    public void AggregateStatusDoesNotHideUnhealthyOrUnknownChildren(int firstHealth, int secondHealth, int expected)
    {
        using var repo = new TrayWorktreeRepository();
        var first = Host(repo.CreateHost("main", "main"), 1) with { Health = (AppHostHealth)firstHealth };
        var second = Host(repo.CreateHost("cart", "cart"), 2) with { Health = (AppHostHealth)secondHealth };
        var group = Assert.Single(TrayAppHostGroup.Create([first, second]));
        Assert.Equal((PanelStatusGlyph)expected, group.Status(live: true));
        Assert.Equal(PanelStatusGlyph.Unknown, group.Status(live: false));
    }
}
