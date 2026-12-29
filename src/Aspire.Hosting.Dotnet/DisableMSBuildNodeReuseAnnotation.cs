// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.Dotnet;

/// <summary>
/// Marks a .NET project resource whose Aspire-managed builds must not leave reusable MSBuild processes running on
/// Windows.
/// </summary>
/// <remarks>
/// <para>
/// Apply this annotation to a project whose build runs MSBuild tasks that keep build outputs open after they finish,
/// for example by not disposing a file stream. The .NET 11 SDK keeps MSBuild processes running between builds so
/// that later builds can reuse them, which means such a handle outlives the build. On Windows, an open handle prevents
/// the next build from replacing the file, and that build fails with errors such as <c>CS2012</c>.
/// </para>
/// <para>
/// On Windows, Aspire passes <c>-nodeReuse:false</c> to the coordinated build that includes the annotated project and
/// to the resource's Rebuild command, so the MSBuild processes those builds use exit when the build finishes. Other
/// projects built by the same coordinated build share that setting. Because every such build starts MSBuild from
/// scratch, it takes longer. The annotation has no effect on Linux and macOS, where open files don't prevent replacing
/// build outputs, and it doesn't change builds that an IDE or another tool runs.
/// </para>
/// </remarks>
/// <example>
/// An integration whose projects use such build tasks applies the annotation while configuring the resource:
/// <code lang="csharp">
/// builder.AddDotnetProject(
///     "worker", "../Worker/Worker.csproj",
///     static (name, directory) => new CustomDotnetResource(name, directory),
///     "custom-dotnet-with-external-build.v1",
///     resource => resource.WithAnnotation(new DisableMSBuildNodeReuseAnnotation()),
///     static (_, _, arguments) => arguments);
/// </code>
/// </example>
[Experimental("ASPIREPROJECTS001", UrlFormat = "https://aka.ms/aspire/diagnostics/{0}")]
public sealed class DisableMSBuildNodeReuseAnnotation : IResourceAnnotation
{
}
