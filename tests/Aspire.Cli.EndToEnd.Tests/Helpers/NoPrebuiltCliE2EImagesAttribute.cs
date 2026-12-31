// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Cli.EndToEnd.Tests.Helpers;

/// <summary>
/// Marks a test class that never creates a CLI E2E Docker terminal, such as one that only tests
/// container configuration, so its CI split job downloads none of the prebuilt CLI E2E images.
/// </summary>
/// <remarks>
/// <c>eng/scripts/resolve-cli-e2e-images.py</c> reads this attribute from the class source.
/// If a marked class does create a Docker terminal, the test fails in CI because the image was not loaded.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
internal sealed class NoPrebuiltCliE2EImagesAttribute : Attribute;
