// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray;

/// <summary>A section's application row and its individually actionable instances.</summary>
internal sealed record TrayAppHostGroup(TrayApplicationKey? Key, string Name, IReadOnlyList<AppHostMenuItem> Hosts)
{
    // One AppHost running twice from a single checkout has no worktrees to tell apart, so its
    // instances stay ordinary rows.
    public bool IsGroup { get; } = Key is not null && SpansCheckouts(Hosts);

    /// <summary>
    /// Where the application is, when another entry in the section shows the same name. Clones of
    /// one repository stay in separate groups, and the name alone cannot tell them apart.
    /// </summary>
    public string? Location { get; private init; }

    // A single instance is shown as an ordinary row, under its own name.
    private string DisplayedName => IsGroup ? Name : Hosts[0].DisplayName;

    public static IReadOnlyList<TrayAppHostGroup> Create(IReadOnlyList<AppHostMenuItem> hosts)
    {
        var groups = new List<List<AppHostMenuItem>>();
        var byApplication = new Dictionary<TrayApplicationKey, List<AppHostMenuItem>>();
        foreach (var host in hosts)
        {
            if (host.Checkout is not { } checkout)
            {
                groups.Add([host]);
                continue;
            }
            if (!byApplication.TryGetValue(checkout.Application, out var group))
            {
                group = [];
                byApplication.Add(checkout.Application, group);
                groups.Add(group);
            }
            group.Add(host);
        }
        return LocateSameNames(groups.Select(group => new TrayAppHostGroup(group[0].Checkout?.Application,
            GetApplicationName(group[0]),
            SpansCheckouts(group) ? LabelInstances(group) : group)).ToArray());
    }

    private static bool SpansCheckouts(IReadOnlyList<AppHostMenuItem> hosts)
        => hosts.Any(host => host.Checkout is { } checkout
            && !TrayAppHostPath.Comparer.Equals(checkout.Directory, hosts[0].Checkout!.Directory));

    private static TrayAppHostGroup[] LocateSameNames(TrayAppHostGroup[] applications)
    {
        foreach (var sameName in Enumerable.Range(0, applications.Length)
            .GroupBy(index => applications[index].DisplayedName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).ToArray())
        {
            // A single instance's row already shows its own location.
            var groups = sameName.Where(index => applications[index].IsGroup).ToArray();
            var checkouts = sameName.Select(index => applications[index].Hosts[0].Checkout).OfType<TrayGitCheckout>().ToArray();
            var places = groups.Select(index => applications[index].Hosts[0].Checkout!).Select(checkout =>
                // The repository tells clones apart. AppHosts of one repository, such as
                // src/Shop.AppHost and samples/Shop.AppHost, differ by their place inside it.
                checkouts.Count(other => TrayAppHostPath.Comparer.Equals(other.RepositoryDirectory, checkout.RepositoryDirectory)) > 1
                    ? Path.Combine(checkout.RepositoryDirectory, Path.GetDirectoryName(checkout.RelativeAppHostPath) ?? "")
                    : checkout.RepositoryDirectory).ToArray();
            // A single instance's row shows the end of its AppHost's directory, so stay clear of that too.
            var singles = sameName.Where(index => !applications[index].IsGroup)
                .Select(index => Path.GetDirectoryName(applications[index].Hosts[0].Id.AppHostPath) ?? "");
            var all = places.Concat(singles).Select(SplitPath).ToArray();
            for (var i = 0; i < groups.Length; i++)
            {
                applications[groups[i]] = applications[groups[i]] with { Location = GetDistinctLocation(places[i], all) };
            }
        }
        return applications;
    }

    /// <summary>
    /// Returns the end of a path, such as "work/Shop". When other paths end the same way, starts
    /// from the directory that differs and elides what they share, such as "client-one/…/Shop":
    /// a narrow row would cut a whole path in the middle, which is where they differ. Nothing is
    /// elided when another path has the same two ends and differs in between.
    /// </summary>
    private static string GetDistinctLocation(string directory, string[][] all)
    {
        var path = SplitPath(directory);
        var length = 2;
        foreach (var other in all)
        {
            var shared = path.Reverse().Zip(other.Reverse()).TakeWhile(pair => TrayAppHostPath.Comparer.Equals(pair.First, pair.Second)).Count();
            if (shared < path.Length)
            {
                length = Math.Max(length, shared + 1);
            }
        }
        if (length > 2 && all.Any(other => other.Length >= length && !other.SequenceEqual(path, TrayAppHostPath.Comparer)
            && TrayAppHostPath.Comparer.Equals(other[^length], path[^length]) && TrayAppHostPath.Comparer.Equals(other[^1], path[^1])))
        {
            return string.Join(Path.DirectorySeparatorChar, path[^length..]);
        }
        return length > 2 ? string.Join(Path.DirectorySeparatorChar, path[^length], "\u2026", path[^1])
            // A repository right under a root, such as C:\Shop or /Shop, needs that root to say anything.
            : path.Length <= 2 ? directory
            : string.Join(Path.DirectorySeparatorChar, path[^2..]);
    }

    private static string[] SplitPath(string path)
        => path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    private static string GetApplicationName(AppHostMenuItem host)
        => host.Checkout is { } checkout
            ? AppHostPresentation.GetDisplayName(new(checkout.CanonicalAppHostPath, 0, null)) : host.DisplayName;

    private static AppHostMenuItem[] LabelInstances(List<AppHostMenuItem> hosts)
    {
        var labels = hosts.Select(host => host.Checkout!.Label).ToArray();
        var used = new HashSet<string>(StringComparer.Ordinal);
        return hosts.Select((host, index) =>
        {
            var label = labels[index];
            // Put disambiguators first so native text ellipsis cannot hide them.
            if (labels.Count(other => other == label) > 1)
            {
                label = $"{index + 1}. {label}";
            }
            // A generated label can itself be another branch's literal name.
            for (var attempt = 1; !used.Add(label); attempt++)
            {
                label = $"{index + 1}.{attempt}. {labels[index]}";
            }
            return host with { Title = label, DisplayName = label };
        }).ToArray();
    }

    public PanelStatusGlyph Status(bool live)
    {
        var statuses = Hosts.Select(host => TrayPanelPresentation.GetStatusGlyph(host, live)).ToArray();
        // An unknown/stopped child cannot make a partially known application appear healthy.
        foreach (var status in new[] { PanelStatusGlyph.Unhealthy, PanelStatusGlyph.Warning, PanelStatusGlyph.Busy,
            PanelStatusGlyph.Unknown, PanelStatusGlyph.Stopped })
        {
            if (statuses.Contains(status))
            {
                return status;
            }
        }
        return PanelStatusGlyph.Healthy;
    }
}

/// <summary>The rows of each section of the flyout. Grouped once per state, not once per frame.</summary>
internal sealed class TrayAppHostSections(TrayViewState state)
{
    public IReadOnlyList<TrayAppHostGroup> Running { get; } = TrayAppHostGroup.Create([.. state.AppHosts.Where(host => host.Id.AppHostPid != 0)]);
    public IReadOnlyList<TrayAppHostGroup> Pinned { get; } = TrayAppHostGroup.Create([.. state.AppHosts.Where(host => host.Id.AppHostPid == 0)]);
    public IReadOnlyList<TrayAppHostGroup> Recent { get; } = TrayAppHostGroup.Create(state.RecentAppHosts);
}
