// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Marks a one-shot resource whose dependents should wait for successful completion
/// when they use <c>WaitFor</c>.
/// </summary>
internal sealed class WaitForCompletionByDefaultAnnotation : IResourceAnnotation;
