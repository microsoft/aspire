// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Aspire.Hosting.Dotnet.EndToEnd.Tests;

/// <summary>
/// Reads the <see cref="System.Reflection.AssemblyMetadataAttribute"/> values of an assembly file without loading it, so
/// that a test can inspect assemblies built for other runtimes.
/// </summary>
internal static class AssemblyMetadataReader
{
    /// <summary>
    /// Returns the key and value of each <c>AssemblyMetadataAttribute</c> on the assembly in <paramref name="assemblyPath"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> Read(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var metadata = new Dictionary<string, string?>(StringComparer.Ordinal);

        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (!IsAssemblyMetadataAttribute(reader, attribute))
            {
                continue;
            }

            // The value blob of AssemblyMetadataAttribute(string key, string? value) (ECMA-335 II.23.3): the prolog 0x0001,
            // then each argument as a SerString (a compressed length and UTF-8 bytes, or 0xFF for null), then the
            // count of named arguments. For example:
            //   01 00 | 19 'aspiredotnetwatchtoolsdir' | 3D '/w/nuget/aspire.hosting.dotnet/17.1.0-dev/tools/dotnet-watch/' | 00 00
            var value = reader.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1)
            {
                throw new BadImageFormatException($"An AssemblyMetadataAttribute value in '{assemblyPath}' has no prolog.");
            }

            var key = value.ReadSerializedString() ?? throw new BadImageFormatException($"An AssemblyMetadataAttribute in '{assemblyPath}' has no key.");
            metadata[key] = value.ReadSerializedString();
        }

        return metadata;
    }

    // The constructor of an attribute declared in another assembly is a member reference whose parent is the type reference.
    private static bool IsAssemblyMetadataAttribute(MetadataReader reader, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        var constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        var type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
        return reader.StringComparer.Equals(type.Namespace, "System.Reflection") &&
            reader.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute");
    }
}
