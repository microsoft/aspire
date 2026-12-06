// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.Utils;

/// <summary>
/// Selects standard input ownership for an execution.
/// </summary>
internal enum ProcessInputMode
{
    /// <summary>Closes owned input at launch unless a finite job is prepared with WithInput.</summary>
    Closed,
    /// <summary>Accepts chunks until the writer completes or execution ends.</summary>
    Open,
    /// <summary>Leaves the parent's input handle untouched and owns no input pump.</summary>
    Inherit
}
