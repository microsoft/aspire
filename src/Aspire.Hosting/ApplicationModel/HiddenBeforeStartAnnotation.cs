// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// Hides a resource from default resource lists until it starts.
/// </summary>
/// <remarks>
/// Other packages, such as the .NET project build coordinator, can't see this internal type. They add it through the
/// keyed <c>Func&lt;IResource, Action&gt;</c> service registered under <see cref="AddServiceKey"/>, which returns an
/// action that removes the annotation again.
/// </remarks>
internal sealed class HiddenBeforeStartAnnotation : IResourceAnnotation
{
    internal const string AddServiceKey = "Aspire.Hosting.HiddenBeforeStart";

    internal static Action Add(IResource resource)
    {
        var annotation = new HiddenBeforeStartAnnotation();
        resource.Annotations.Add(annotation);
        return () => resource.Annotations.Remove(annotation);
    }
}
