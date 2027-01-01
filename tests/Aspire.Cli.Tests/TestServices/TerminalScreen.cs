// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Aspire.Cli.Tests.TestServices;

/// <summary>
/// Replays console output the way a terminal would (rows, carriage returns, cursor-left moves and overwriting)
/// so tests can assert on what is left on screen rather than on every byte that was written.
/// </summary>
internal static partial class TerminalScreen
{
    /// <summary>
    /// Gets the non-empty rows left on screen after replaying <paramref name="output"/>, without trailing whitespace.
    /// </summary>
    public static string[] GetRows(string output)
    {
        var rows = new List<StringBuilder> { new() };
        var column = 0;

        for (var i = 0; i < output.Length; i++)
        {
            var c = output[i];

            if (c == '\u001b' && i + 1 < output.Length && output[i + 1] == '[')
            {
                // CSI sequence: ESC [ <parameters> <final letter>. Only cursor-left (D) affects the layout.
                var end = i + 2;
                while (end < output.Length && !char.IsLetter(output[end]))
                {
                    end++;
                }

                if (end < output.Length && output[end] == 'D')
                {
                    var parameter = output[(i + 2)..end];
                    column = Math.Max(0, column - (parameter.Length == 0 ? 1 : int.Parse(parameter, CultureInfo.InvariantCulture)));
                }

                i = end;
                continue;
            }

            if (c == '\n')
            {
                rows.Add(new StringBuilder());
                column = 0;
                continue;
            }

            if (c == '\r')
            {
                column = 0;
                continue;
            }

            var row = rows[^1];
            while (row.Length < column)
            {
                row.Append(' ');
            }

            if (column < row.Length)
            {
                row[column] = c;
            }
            else
            {
                row.Append(c);
            }

            column++;
        }

        return rows
            .Select(row => row.ToString().TrimEnd())
            .Where(row => row.Length > 0)
            .ToArray();
    }

    /// <summary>
    /// Gets the rows written by <c>ConsoleActivityLogger</c> with the leading timestamp removed and
    /// durations such as <c>(1.2s)</c> replaced by <c>(&lt;duration&gt;)</c> so they can be compared exactly.
    /// </summary>
    public static string[] GetActivityLogRows(string output)
    {
        return GetRows(output)
            .Select(row => DurationRegex().Replace(TimestampRegex().Replace(row, string.Empty), "(<duration>)"))
            .ToArray();
    }

    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2} ")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"\(\d+\.\ds\)")]
    private static partial Regex DurationRegex();
}
