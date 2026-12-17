// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.RegularExpressions;

namespace AnalyzeCiFailure;

/// <summary>Formats Markdown code spans and indentation without applying redaction policy.</summary>
internal static partial class MarkdownFormatting
{
    // GitHub's reference and autolink filters run on rendered text, so backslash escapes cannot stop them. A zero-width
    // space after the trigger character keeps the text readable while breaking the match.
    private const char ZeroWidthSpace = '\u200B';

    internal static string CodeSpan(string value)
    {
        var longest = BacktickRunRegex().Matches(value).Select(m => m.Length).DefaultIfEmpty(defaultValue: 0).Max();
        var delimiter = new string('`', longest + 1);

        return $"{delimiter} {value} {delimiter}";
    }

    /// <summary>Renders untrusted single-line prose as inert inline Markdown.</summary>
    /// <remarks>
    /// Line breaks are collapsed so the text cannot start a block. Paired backtick runs stay code spans because code
    /// cannot link or mention. Elsewhere every ASCII punctuation character is backslash-escaped, which disables
    /// emphasis, links, images, raw HTML, and entities (https://spec.commonmark.org/0.31.2/#backslash-escapes).
    /// GitHub-specific references are broken with a zero-width space:
    /// <list type="bullet">
    /// <item><c>@user</c> mentions and <c>user@example.com</c> email autolinks, after <c>@</c>.</item>
    /// <item><c>#123</c>, <c>owner/repo#123</c>, and <c>GH-123</c> issue references, after <c>#</c> or <c>GH-</c>.</item>
    /// <item><c>https://example.com</c> and <c>www.example.com</c> autolinks
    /// (https://github.github.com/gfm/#autolinks-extension-), after <c>:</c> or <c>www</c>.</item>
    /// </list>
    /// </remarks>
    internal static string PlainText(string value)
    {
        var text = WhitespaceRegex().Replace(value, " ").Trim();
        var builder = new StringBuilder(text.Length + 16);
        var position = 0;
        foreach (Match match in InlineCodeRegex().Matches(text))
        {
            AppendEscaped(builder, text[position..match.Index]);
            builder.Append(CodeSpan(match.Groups["code"].Value));
            position = match.Index + match.Length;
        }
        AppendEscaped(builder, text[position..]);

        return builder.ToString();
    }

    internal static string Indent(string text, int spaces = 4)
        => string.Join('\n', text.Split('\n').Select(line => new string(' ', spaces) + line));

    private static void AppendEscaped(StringBuilder builder, string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c is 'w' or 'W' && (index == 0 || !char.IsAsciiLetterOrDigit(text[index - 1])) &&
                text.AsSpan(index).StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append(text, index, 3).Append(ZeroWidthSpace);
                index += 2;
                continue;
            }
            if (char.IsAsciiLetterOrDigit(c) || c is not (>= '!' and <= '~'))
            {
                builder.Append(c);
                continue;
            }
            builder.Append('\\').Append(c);
            if (c is '@' or '#' or ':' ||
                (c == '-' && index >= 2 && text.AsSpan(index - 2, 2).Equals("GH", StringComparison.OrdinalIgnoreCase)))
            {
                builder.Append(ZeroWidthSpace);
            }
        }
    }

    [GeneratedRegex("`+")]
    private static partial Regex BacktickRunRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    // Matches a backtick run and the next run of the same length, like a CommonMark code span:
    //   use `dotnet test` here     -> code "dotnet test"
    //   a ``b ` c`` d              -> code "b ` c"
    //   unmatched ` stays literal  -> no match
    [GeneratedRegex(@"(?<!`)(?<fence>`+)(?!`)(?<code>.*?[^`\s].*?)(?<!`)\k<fence>(?!`)")]
    private static partial Regex InlineCodeRegex();
}
