// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Aspire.Cli.Backchannel;
using Aspire.Cli.Resources;
using Microsoft.Extensions.Logging;

namespace Aspire.Cli.Projects;

internal static class AppHostSliceCapability
{
    internal const string HostingAssemblyName = "Aspire.Hosting";
    internal const string HostingFileName = HostingAssemblyName + ".dll";
    internal const int RunVersion = 1;
    internal const int DeployVersion = 3;

    internal static AppHostIncompatibleException CreateDeploymentNotSupportedException() =>
        new(DeployCommandStrings.SliceDeploymentRequiresSupportedAppHost, "Aspire.Hosting.Slices");

    internal static bool IsSupported(string? hostingAssemblyPath, ILogger logger, int requiredVersion)
    {
        if (string.IsNullOrEmpty(hostingAssemblyPath))
        {
            return false;
        }

        try
        {
            // Read the actual Hosting assembly without loading or running AppHost code.
            using var stream = File.OpenRead(hostingAssemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                return false;
            }

            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
            {
                return false;
            }

            var assembly = metadata.GetAssemblyDefinition();
            if (!metadata.StringComparer.Equals(assembly.Name, HostingAssemblyName))
            {
                return false;
            }

            foreach (var handle in assembly.GetCustomAttributes())
            {
                var attribute = metadata.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference ||
                    metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent is not { Kind: HandleKind.TypeReference } parent)
                {
                    continue;
                }

                var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
                if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection") ||
                    !metadata.StringComparer.Equals(type.Name, "AssemblyMetadataAttribute"))
                {
                    continue;
                }

                // Custom attribute blob: two-byte prolog (0x0001), then the key and value strings.
                var value = metadata.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() == 1 && value.ReadSerializedString() == "Aspire.Hosting.Slices" &&
                    int.TryParse(value.ReadSerializedString(), NumberStyles.None, CultureInfo.InvariantCulture, out var version) &&
                    version >= requiredVersion)
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            logger.LogDebug(ex, "Unable to read slice support from {HostingAssembly}.", hostingAssemblyPath);
        }

        return false;
    }
}
