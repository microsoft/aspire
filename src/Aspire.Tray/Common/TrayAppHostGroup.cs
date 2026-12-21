// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Tray;

/// <summary>A section's application row and its individually actionable instances.</summary>
internal sealed record TrayAppHostGroup(TrayApplicationKey? Key, string Name, IReadOnlyList<AppHostMenuItem> Hosts)
{
    public bool IsGroup => Key is not null && Hosts.Count > 1;

    /// <summary>
    /// Where the group's repository is, when another entry in the section shows the same name.
    /// Clones of one repository stay in separate groups, and the name alone cannot tell them apart.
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
            group.Count > 1 ? LabelInstances(group) : group)).ToArray());
    }

    private static TrayAppHostGroup[] LocateSameNames(TrayAppHostGroup[] applications)
    {
        foreach (var sameName in applications.GroupBy(application => application.DisplayedName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.ToHashSet()).ToArray())
        {
            var locations = sameName.Where(application => application.IsGroup).ToDictionary(application => application,
                application => GetCompactLocation(application.Hosts[0].Checkout!.RepositoryDirectory));
            for (var i = 0; i < applications.Length; i++)
            {
                if (locations.TryGetValue(applications[i], out var location))
                {
                    // Clones such as /work/src/Shop and /home/src/Shop also share the short form.
                    applications[i] = applications[i] with
                    {
                        Location = locations.Values.Count(other => TrayAppHostPath.Comparer.Equals(other, location)) > 1
                            ? applications[i].Hosts[0].Checkout!.RepositoryDirectory : location
                    };
                }
            }
        }
        return applications;
    }

    /// <summary>Returns a directory's name and its parent's, such as "work/Shop".</summary>
    private static string GetCompactLocation(string directory)
        => Path.Combine(Path.GetFileName(Path.GetDirectoryName(directory)) ?? "", Path.GetFileName(directory)) is { Length: > 0 } location
            ? location : directory;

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
            // Put disambiguators first so native text ellipsis cannot hide them. Long branch
            // names can otherwise differ only beyond the narrow row's visible text.
            if (label.Length > 24 || labels.Count(other => other == label) > 1)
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
