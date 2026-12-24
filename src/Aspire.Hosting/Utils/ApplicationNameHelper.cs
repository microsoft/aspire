// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.RegularExpressions;

namespace Aspire.Hosting.Utils;

internal static partial class ApplicationNameHelper
{
    // Examples (input -> captured "name"; no-match inputs are retained unchanged):
    //   TestShop.AppHost -> TestShop
    //   TestShop-AppHost -> TestShop
    //   TestShopAppHost -> TestShop
    //   TestShop..AppHost -> TestShop.
    //   AppHost, .AppHost, -AppHost -> no match because no nonempty base name precedes the suffix.
    // The lazy capture leaves one separator for the suffix, preserving extra punctuation; the
    // lookbehind prevents the unseparated form from matching after '.' or '-'. Matching ignores case.
    [GeneratedRegex("""^(?<name>.+?)(?:[.-]AppHost|(?<![.-])AppHost)$""", RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    internal static partial Regex ApplicationNameRegex();
}
