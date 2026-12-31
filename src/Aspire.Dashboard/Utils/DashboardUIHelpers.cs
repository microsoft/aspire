// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Text;
using Aspire.Dashboard.Model;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Localization;
using Microsoft.FluentUI.AspNetCore.Components;
using LayoutResources = Aspire.Dashboard.Resources.Layout;

namespace Aspire.Dashboard.Utils;

internal static class DashboardUIHelpers
{
    public const string PageTitleTopBarSection = "PageTitleTopBar";
    // Virtualize represents unloaded rows with CSS spacers. Browser engines clamp very tall
    // elements, causing the spacer observer to report inconsistent measurements and render forever.
    // At the dashboard's 46px grid row height, 200,000 items use a 9.2 million pixel spacer.
    public const int MaxVirtualizedItemCount = 200_000;

    public const string MessageBarSection = "MessagesTop";

    // these are language names supported by highlight.js
    public const string XmlFormat = "xml";
    public const string JsonFormat = "json";
    public const string JavascriptFormat = "javascript";
    public const string PlaintextFormat = "plaintext";
    public const string MarkdownFormat = "markdown";
    public const string SqlFormat = "sql";
    public const string PropertiesFormat = "properties";

    // The initial data fetch for a FluentDataGrid doesn't include a count of items to return.
    // The data grid doesn't specify a count because it doesn't know how many items fit in the UI.
    // Once it knows the height of items and the height of the grid then it specifies the desired item count
    // and then virtualization will fetch more data as needed. The problem with this is the initial fetch
    // could fetch all available data when it doesn't need to.
    //
    // If there is no count then default to a limit to avoid getting all data.
    // Given the size of rows on dashboard grids, 100 rows should always fill the grid on the screen.
    public const int DefaultDataGridResultCount = 100;

    public static int GetVirtualizedItemCount(int totalItemCount) => Math.Min(totalItemCount, MaxVirtualizedItemCount);

    // Don't attempt to display more than 2 highlighted commands. Many commands will take up too much space.
    public const int MaxHighlightedCommands = 2;

    public static readonly TimeSpan ToastTimeout = TimeSpan.FromMilliseconds(5000);

    private static readonly ConcurrentDictionary<int, TextMask> s_cachedMasking = new();

    public static double RoundPaneFractionForStorage(double fraction) => Math.Round(fraction, 3);

    // JS interop and detached callbacks don't automatically report exceptions to the Blazor renderer.
    public static async Task DispatchCallbackErrorsAsync(Task callback, Func<Exception, Task> dispatchException)
    {
        try
        {
            await callback.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
        {
            await dispatchException(ex).ConfigureAwait(false);
        }
    }

    public static async Task<bool> DispatchCallbackErrorsAsync(Task<bool> callback, Func<Exception, Task> dispatchException)
    {
        await DispatchCallbackErrorsAsync((Task)callback, dispatchException).ConfigureAwait(false);
        return callback.IsCompletedSuccessfully && await callback.ConfigureAwait(false);
    }

    public static TextMask GetMaskingText(int length)
    {
        return s_cachedMasking.GetOrAdd(length, static i =>
        {
            const string markupMaskingChar = "&#x25cf;";
            const string textMaskingChar = "●";

            return new TextMask(
                new MarkupString($"<span class=\"masked-content\">{Repeat(markupMaskingChar, i)}</span>"),
                Repeat(textMaskingChar, i)
            );

            static string Repeat(string s, int n) => new StringBuilder(s.Length * n)
                .Insert(0, s, n)
                .ToString();
        });
    }

    public static Task<DashboardMessageBarReference> DisplayMaxLimitMessageAsync(DashboardMessageBarService messageService, string title, string message, Action onClose)
    {
        return messageService.ShowAsync(
            new DashboardMessageBarContent
            {
                Title = title,
                Message = message
            },
            MessageBarIntent.Info,
            MessageBarSection,
            _ =>
            {
                onClose();
                return Task.CompletedTask;
            });
    }

    public static string? ResolveTooltip(string value)
    {
        // FluentSelects in the dashboard are wide enough to display at least 30 characters.
        // Only display a tooltip if the value length is greater.
        const int TooltipLengthThreshold = 30;

        return value is { Length: > TooltipLengthThreshold } ? value : null;
    }

    /// <summary>
    /// Formats an elapsed interval using localized relative-time text, such as "5 minutes ago" or "5m ago".
    /// </summary>
    public static string FormatTimeAgo(TimeSpan age, IStringLocalizer<LayoutResources> loc, bool useShortFormat, string lessThanMinuteText)
    {
        // Negative ages caused by clock skew use the same text as times less than a minute ago.
        return age switch
        {
            { TotalMinutes: < 1 } => lessThanMinuteText,
            { TotalMinutes: < 2 } when !useShortFormat => loc[nameof(LayoutResources.DashboardRunSelectMinuteAgo)],
            { TotalHours: < 1 } => loc[
                useShortFormat ? nameof(LayoutResources.ResourceStartedAgeMinutes) : nameof(LayoutResources.DashboardRunSelectMinutesAgo),
                (int)age.TotalMinutes],
            { TotalDays: < 1 } => loc[
                useShortFormat ? nameof(LayoutResources.ResourceStartedAgeHours) : nameof(LayoutResources.DashboardRunSelectHoursAgo),
                (int)age.TotalHours],
            { TotalDays: < 2 } when !useShortFormat => loc[nameof(LayoutResources.DashboardRunSelectDayAgo)],
            _ => loc[
                useShortFormat ? nameof(LayoutResources.ResourceStartedAgeDays) : nameof(LayoutResources.DashboardRunSelectDaysAgo),
                (int)age.TotalDays]
        };
    }

    /// <summary>
    /// Safely converts a duration to milliseconds as an integer.
    /// If the value exceeds int.MaxValue, returns int.MaxValue. A duration must be longer than 24 days to hit this limit. That should almost never happen and it's ok to truncate at this point.
    /// </summary>
    public static int SafeConvertToMilliseconds(TimeSpan duration)
    {
        var milliseconds = duration.TotalMilliseconds;
        
        if (milliseconds >= int.MaxValue)
        {
            return int.MaxValue;
        }
        
        if (milliseconds <= int.MinValue)
        {
            return int.MinValue;
        }
        
        return (int)milliseconds;
    }

    public static string MaskUrlForDisplay(string url)
    {
        // For example, redis://:password@host:6379/?token=secret#access_token=secret must
        // display only redis://host:6379/?token=<mask>. Slice the original text to preserve
        // escaping, casing and paths; URI normalization would change the displayed address.
        var fragmentIndex = url.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            url = url[..fragmentIndex];
        }

        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var authorityStart = schemeEnd + 3;
            var authority = url.AsSpan(authorityStart);
            var authorityLength = authority.IndexOfAny('/', '?');
            if (authorityLength < 0)
            {
                authorityLength = authority.Length;
            }
            var userInfoLength = authority[..authorityLength].LastIndexOf('@') + 1;
            if (userInfoLength > 0)
            {
                url = url.Remove(authorityStart, userInfoLength);
            }
        }

        return MaskQueryStringValues(url);
    }

    /// <summary>
    /// Masks querystring parameter values in a URL for display purposes.
    /// For example, "http://localhost:5000/login?t=token123" becomes "http://localhost:5000/login?t=●●●●●●●●"
    /// </summary>
    /// <param name="url">The URL to mask</param>
    /// <returns>The URL with masked querystring values</returns>
    public static string MaskQueryStringValues(string url)
    {
        var questionMarkIndex = url.IndexOf('?');
        if (questionMarkIndex == -1)
        {
            // No query string, return as is
            return url;
        }

        var baseUrl = url.Substring(0, questionMarkIndex);
        var queryString = url.Substring(questionMarkIndex);
        
        // Parse the query string using QueryHelpers
        var queryParams = QueryHelpers.ParseQuery(queryString);
        var maskedParts = new List<string>();

        foreach (var param in queryParams)
        {
            // Mask the value with 8 bullet points (unencoded for display)
            var maskedValue = GetMaskingText(8).Text;
            maskedParts.Add($"{param.Key}={maskedValue}");
        }

        // Rebuild the query string with masked values (unencoded for display)
        return $"{baseUrl}?{string.Join("&", maskedParts)}";
    }
}

internal record TextMask(MarkupString MarkupString, string Text);
