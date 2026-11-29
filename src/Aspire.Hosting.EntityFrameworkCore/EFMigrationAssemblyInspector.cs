// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIREEXTENSION001

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.EntityFrameworkCore;

/// <summary>
/// Inspects compiled EF Core migration assemblies via <see cref="MetadataReader"/> without loading
/// the assemblies into the AppHost process or taking exclusive file locks.
/// </summary>
internal static class EFMigrationAssemblyInspector
{
    private const string MigrationAttributeNamespace = "Microsoft.EntityFrameworkCore.Migrations";
    private const string MigrationAttributeName = "MigrationAttribute";
    private const string DbContextAttributeNamespace = "Microsoft.EntityFrameworkCore.Infrastructure";
    private const string DbContextAttributeName = "DbContextAttribute";

    /// <summary>
    /// Attempts to locate the compiled migrations assembly for <paramref name="migrationResource"/>.
    /// </summary>
    public static string? ResolveMigrationsAssemblyPath(
        EFMigrationResource migrationResource,
        string? startupProjectPath,
        string? targetProjectPath,
        string? configuration,
        string? framework,
        bool hasBuildCustomizations)
    {
        if (string.IsNullOrEmpty(targetProjectPath))
        {
            return null;
        }

        // Use TargetPath when already populated (e.g., after a resource launch or in custom metadata);
        // when the startup project waits on migrations, BuildTarget is not populated yet and we probe
        // the project's standard bin/ and artifacts output layouts below.
        var targetMetadata = GetTargetProjectMetadata(migrationResource);
        if (targetMetadata?.BuildTarget?.TargetPath is { Length: > 0 } exactTargetPath && File.Exists(exactTargetPath))
        {
            return exactTargetPath;
        }

        var assemblyName = TryReadLiteralAssemblyName(targetProjectPath)
            ?? Path.GetFileNameWithoutExtension(targetProjectPath);
        if (string.IsNullOrEmpty(assemblyName))
        {
            return null;
        }

        var dllFileName = assemblyName + ".dll";

        // When migrations live in a separate project and the startup project has an exact coordinated
        // build TargetPath, the migrations assembly is copied into the startup project's output directory.
        if (migrationResource.StartupProjectResource.TryGetLastAnnotation<IProjectMetadata>(out var startupMetadata) &&
            startupMetadata.BuildTarget?.TargetPath is { Length: > 0 } startupTargetPath)
        {
            var startupOutDir = Path.GetDirectoryName(startupTargetPath);
            if (!string.IsNullOrEmpty(startupOutDir))
            {
                var candidate = Path.Combine(startupOutDir, dllFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        // Without an exact coordinated build TargetPath, custom build properties can redirect outputs
        // away from the default bin/ layout. Bail out rather than risk reading stale assemblies.
        if (hasBuildCustomizations)
        {
            return null;
        }

        var config = string.IsNullOrEmpty(configuration) ? "Debug" : configuration;
        var targetProjectDir = Path.GetDirectoryName(targetProjectPath);

        if (!string.IsNullOrEmpty(targetProjectDir))
        {
            if (TryFindInProjectBin(targetProjectDir, config, framework, dllFileName) is { } binMatch)
            {
                return binMatch;
            }
        }

        var startupProjectDir = !string.IsNullOrEmpty(startupProjectPath) ? Path.GetDirectoryName(startupProjectPath) : null;
        if (!string.IsNullOrEmpty(startupProjectDir) &&
            !string.Equals(startupProjectDir, targetProjectDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            if (TryFindInProjectBin(startupProjectDir, config, framework, dllFileName) is { } startupBinMatch)
            {
                return startupBinMatch;
            }
        }

        // Handle .NET 8+ UseArtifactsOutput and Arcade artifacts/bin layouts.
        if (TryFindInArtifactsBin(targetProjectPath, config, framework, dllFileName, Assembly.GetEntryAssembly()?.Location) is { } artifactsMatch)
        {
            return artifactsMatch;
        }

        return null;
    }

    /// <summary>
    /// Reads compiled EF Core migration IDs from <paramref name="assemblyPath"/> using PE metadata.
    /// </summary>
    public static bool TryReadCompiledMigrations(
        string assemblyPath,
        string? dbContextTypeName,
        [NotNullWhen(true)] out IReadOnlyList<string>? migrationIds,
        out string? failureReason)
    {
        migrationIds = null;
        failureReason = null;

        if (!File.Exists(assemblyPath))
        {
            failureReason = $"Compiled migrations assembly '{assemblyPath}' was not found.";
            return false;
        }

        try
        {
            // Open with permissive sharing so inspecting metadata never blocks MSBuild or IDEs.
            using var stream = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var peReader = new PEReader(stream);

            if (!peReader.HasMetadata)
            {
                failureReason = $"Assembly '{assemblyPath}' does not contain .NET metadata.";
                return false;
            }

            var reader = peReader.GetMetadataReader();
            var discovered = new List<(string MigrationId, string DbContextFullName)>();

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var typeDef = reader.GetTypeDefinition(typeHandle);

                // Match EF Core's MigrationsAssembly discovery rules: skip abstract and generic types.
                if ((typeDef.Attributes & TypeAttributes.Abstract) != 0 ||
                    typeDef.GetGenericParameters().Count > 0)
                {
                    continue;
                }

                string? migrationId = null;
                string? contextTypeRaw = null;

                foreach (var attrHandle in typeDef.GetCustomAttributes())
                {
                    var attr = reader.GetCustomAttribute(attrHandle);
                    if (!TryGetAttributeTypeName(reader, attr, out var attrNamespace, out var attrName))
                    {
                        continue;
                    }

                    if (attrName == MigrationAttributeName && attrNamespace == MigrationAttributeNamespace)
                    {
                        migrationId = TryReadSingleStringArgument(reader, attr);
                    }
                    else if (attrName == DbContextAttributeName && attrNamespace == DbContextAttributeNamespace)
                    {
                        contextTypeRaw = TryReadSingleStringArgument(reader, attr);
                    }
                }

                // EF Core's MigrationsAssembly requires both [Migration] and [DbContext] attributes.
                if (string.IsNullOrWhiteSpace(migrationId) || string.IsNullOrWhiteSpace(contextTypeRaw))
                {
                    continue;
                }

                var normalizedContext = StripAssemblyQualification(contextTypeRaw);
                if (!string.IsNullOrEmpty(normalizedContext))
                {
                    discovered.Add((migrationId, normalizedContext));
                }
            }

            if (discovered.Count == 0)
            {
                // Returning inconclusive when 0 migrations are found avoids falsely skipping updates
                // when migrations actually reside in a different referenced assembly (MigrationsAssembly).
                failureReason = $"No EF Core migrations were found in assembly '{Path.GetFileName(assemblyPath)}'.";
                return false;
            }

            var matchedMigrations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var matchedContexts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (migrationId, contextFullName) in discovered)
            {
                if (dbContextTypeName is null || MatchesDbContextTypeName(contextFullName, dbContextTypeName))
                {
                    matchedMigrations.Add(migrationId);
                    matchedContexts.Add(contextFullName);
                }
            }

            if (matchedMigrations.Count == 0)
            {
                failureReason = $"No EF Core migrations matching DbContext '{dbContextTypeName}' were found in assembly '{Path.GetFileName(assemblyPath)}'.";
                return false;
            }

            if (matchedContexts.Count > 1)
            {
                failureReason = dbContextTypeName is null
                    ? $"Multiple DbContext types ({string.Join(", ", matchedContexts.Order(StringComparer.Ordinal))}) have migrations in '{Path.GetFileName(assemblyPath)}' and no DbContext type name was specified."
                    : $"DbContext type name '{dbContextTypeName}' matched multiple DbContext types ({string.Join(", ", matchedContexts.Order(StringComparer.Ordinal))}).";
                return false;
            }

            var sorted = matchedMigrations.ToList();
            sorted.Sort(StringComparer.Ordinal);
            migrationIds = sorted;
            return true;
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            failureReason = $"Failed to inspect metadata for assembly '{assemblyPath}': {ex.Message}";
            return false;
        }
    }

    private static IProjectMetadata? GetTargetProjectMetadata(EFMigrationResource migrationResource)
    {
        if (migrationResource.MigrationsProjectResource is { } targetResource &&
            targetResource.TryGetLastAnnotation<IProjectMetadata>(out var resourceMetadata))
        {
            return resourceMetadata;
        }

        if (migrationResource.MigrationsProjectMetadata is { } explicitMetadata)
        {
            return explicitMetadata;
        }

        if (migrationResource.MigrationsProjectPath is null &&
            migrationResource.StartupProjectResource.TryGetLastAnnotation<IProjectMetadata>(out var startupMetadata))
        {
            return startupMetadata;
        }

        return null;
    }

    private static string? TryFindInProjectBin(string projectDir, string configuration, string? framework, string dllFileName)
    {
        var configDir = Path.Combine(projectDir, "bin", configuration);
        if (!Directory.Exists(configDir))
        {
            return null;
        }

        if (!string.IsNullOrEmpty(framework))
        {
            var directCandidate = Path.Combine(configDir, framework, dllFileName);
            if (File.Exists(directCandidate))
            {
                return directCandidate;
            }
        }

        // If the AppHost TFM differs from the target project TFM (for example, net11.0 AppHost with a
        // net10.0 service), accept a single unambiguous net* TFM output directory.
        string? singleMatch = null;
        foreach (var tfmDir in Directory.EnumerateDirectories(configDir, "net*"))
        {
            var candidate = Path.Combine(tfmDir, dllFileName);
            if (File.Exists(candidate))
            {
                if (singleMatch is not null)
                {
                    return null;
                }

                singleMatch = candidate;
            }
        }

        return singleMatch;
    }

    internal static string? TryFindInArtifactsBin(
        string targetProjectPath,
        string configuration,
        string? framework,
        string dllFileName,
        string? entryLocation)
    {
        if (string.IsNullOrEmpty(entryLocation))
        {
            return null;
        }

        // Detect artifacts/bin root from the AppHost assembly location. Supports both:
        // - .NET 8+ SDK UseArtifactsOutput: <root>/artifacts/bin/<Project>/<pivot>/<Assembly>.dll
        //   where <pivot> is lowercase: debug, debug_net10.0, debug_net10.0_win-x64, etc.
        // - Arcade layout: <root>/artifacts/bin/<Project>/<Config>/<TFM>/<Assembly>.dll
        var normalizedEntry = entryLocation.Replace('/', Path.DirectorySeparatorChar);
        var artifactsBinToken = $"{Path.DirectorySeparatorChar}artifacts{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
        var tokenIndex = normalizedEntry.LastIndexOf(artifactsBinToken, StringComparison.OrdinalIgnoreCase);
        if (tokenIndex < 0)
        {
            return null;
        }

        var artifactsBinDir = normalizedEntry[..(tokenIndex + artifactsBinToken.Length - 1)];

        var projectName = Path.GetFileNameWithoutExtension(targetProjectPath);
        if (string.IsNullOrEmpty(projectName))
        {
            return null;
        }

        var projectRoot = Path.Combine(artifactsBinDir, projectName);
        if (!Directory.Exists(projectRoot))
        {
            return null;
        }

        // 1. .NET 8+ SDK UseArtifactsOutput pivot directories (e.g., "debug", "debug_net10.0").
        var pivotLower = configuration.ToLowerInvariant();
        if (!string.IsNullOrEmpty(framework))
        {
            var pivotWithFramework = $"{pivotLower}_{framework.ToLowerInvariant()}";
            if (FindInMatchingChildDirectory(projectRoot, pivotWithFramework, dllFileName) is { } pivotFrameworkMatch)
            {
                return pivotFrameworkMatch;
            }
        }

        if (FindInMatchingChildDirectory(projectRoot, pivotLower, dllFileName) is { } pivotOnlyMatch)
        {
            return pivotOnlyMatch;
        }

        // Single unambiguous "<config>_net*" pivot directory (when AppHost TFM differs from target TFM).
        var pivotPrefix = pivotLower + "_net";
        string? singlePivotMatch = null;
        foreach (var childDir in Directory.EnumerateDirectories(projectRoot))
        {
            var dirName = Path.GetFileName(childDir);
            if (!dirName.StartsWith(pivotPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = Path.Combine(childDir, dllFileName);
            if (File.Exists(candidate))
            {
                if (singlePivotMatch is not null)
                {
                    singlePivotMatch = null;
                    break;
                }

                singlePivotMatch = candidate;
            }
        }

        if (singlePivotMatch is not null)
        {
            return singlePivotMatch;
        }

        // 2. Arcade layout: <projectRoot>/<Config>/<TFM>/<Assembly>.dll (match config case-insensitively on Linux).
        var configDir = Directory.EnumerateDirectories(projectRoot)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), configuration, StringComparison.OrdinalIgnoreCase));
        if (configDir is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(framework))
        {
            var directCandidate = Path.Combine(configDir, framework, dllFileName);
            if (File.Exists(directCandidate))
            {
                return directCandidate;
            }
        }

        string? singleMatch = null;
        foreach (var tfmDir in Directory.EnumerateDirectories(configDir, "net*"))
        {
            var candidate = Path.Combine(tfmDir, dllFileName);
            if (File.Exists(candidate))
            {
                if (singleMatch is not null)
                {
                    return null;
                }

                singleMatch = candidate;
            }
        }

        return singleMatch;
    }

    private static string? FindInMatchingChildDirectory(string parentDir, string expectedChildName, string dllFileName)
    {
        foreach (var childDir in Directory.EnumerateDirectories(parentDir))
        {
            if (string.Equals(Path.GetFileName(childDir), expectedChildName, StringComparison.OrdinalIgnoreCase))
            {
                var candidate = Path.Combine(childDir, dllFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string? TryReadLiteralAssemblyName(string projectPath)
    {
        if (!File.Exists(projectPath))
        {
            return null;
        }

        try
        {
            var doc = XDocument.Load(projectPath);
            var assemblyName = doc.Root?
                .Elements("PropertyGroup")
                .Where(pg => pg.Attribute("Condition") is null)
                .Elements("AssemblyName")
                .Where(el => el.Attribute("Condition") is null)
                .Select(el => el.Value.Trim())
                .LastOrDefault(v => !string.IsNullOrEmpty(v));

            // Ignore MSBuild property expressions like $(MSBuildProjectName).
            if (string.IsNullOrEmpty(assemblyName) || assemblyName.Contains("$(", StringComparison.Ordinal))
            {
                return null;
            }

            return assemblyName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryGetAttributeTypeName(
        MetadataReader reader,
        CustomAttribute attribute,
        out string attrNamespace,
        out string attrName)
    {
        attrNamespace = string.Empty;
        attrName = string.Empty;

        EntityHandle typeHandle;
        switch (attribute.Constructor.Kind)
        {
            case HandleKind.MemberReference:
                var memberRef = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                typeHandle = memberRef.Parent;
                break;

            case HandleKind.MethodDefinition:
                var methodDef = reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                typeHandle = methodDef.GetDeclaringType();
                break;

            default:
                return false;
        }

        switch (typeHandle.Kind)
        {
            case HandleKind.TypeReference:
                var typeRef = reader.GetTypeReference((TypeReferenceHandle)typeHandle);
                attrNamespace = reader.GetString(typeRef.Namespace);
                attrName = reader.GetString(typeRef.Name);
                return true;

            case HandleKind.TypeDefinition:
                var typeDef = reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle);
                attrNamespace = reader.GetString(typeDef.Namespace);
                attrName = reader.GetString(typeDef.Name);
                return true;

            default:
                return false;
        }
    }

    // Decodes an ECMA-335 custom attribute blob with prolog 0x0001 followed by a single SerString
    // fixed argument (used for both `string` and `System.Type` parameters per ECMA-335 II.23.3).
    private static string? TryReadSingleStringArgument(MetadataReader reader, CustomAttribute attribute)
    {
        var blobReader = reader.GetBlobReader(attribute.Value);
        if (blobReader.Length < 3 || blobReader.ReadUInt16() != 0x0001)
        {
            return null;
        }

        return blobReader.ReadSerializedString();
    }

    // Strips assembly qualification from serialized CLR type names such as:
    //   "MyApp.Data.AppDbContext, MyApp.Data, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null"
    // yielding "MyApp.Data.AppDbContext".
    internal static string StripAssemblyQualification(string typeName)
    {
        var trimmed = typeName.Trim();
        var commaIndex = trimmed.IndexOf(',');
        return commaIndex >= 0 ? trimmed[..commaIndex].Trim() : trimmed;
    }

    internal static bool MatchesDbContextTypeName(string attributeContextFullName, string requestedContextTypeName)
    {
        var requested = StripAssemblyQualification(requestedContextTypeName);
        if (string.IsNullOrEmpty(requested))
        {
            return false;
        }

        if (string.Equals(attributeContextFullName, requested, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Allow callers to pass dotted nested names ("Outer.InnerContext") when metadata uses '+'.
        if (attributeContextFullName.Contains('+', StringComparison.Ordinal) &&
            string.Equals(attributeContextFullName.Replace('+', '.'), requested, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Match short type names (like `dotnet ef --context AppDbContext`) when no namespace separator was specified.
        if (!requested.Contains('.', StringComparison.Ordinal) && !requested.Contains('+', StringComparison.Ordinal))
        {
            var lastSeparator = attributeContextFullName.LastIndexOfAny(['.', '+']);
            var shortName = lastSeparator >= 0 ? attributeContextFullName[(lastSeparator + 1)..] : attributeContextFullName;
            return string.Equals(shortName, requested, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
