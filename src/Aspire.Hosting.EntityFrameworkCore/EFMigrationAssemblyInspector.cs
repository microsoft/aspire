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
        bool hasBuildCustomizations,
        out string? failureReason)
    {
        failureReason = "Could not locate the compiled migrations assembly.";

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
            failureReason = null;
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
                    failureReason = null;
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
        if (string.IsNullOrEmpty(targetProjectDir))
        {
            return null;
        }

        try
        {
            var candidates = new List<string>();
            candidates.AddRange(FindInConfigurationDirectory(Path.Combine(targetProjectDir, "bin", config), framework, dllFileName));

            var startupProjectDir = !string.IsNullOrEmpty(startupProjectPath) ? Path.GetDirectoryName(startupProjectPath) : null;
            if (!string.IsNullOrEmpty(startupProjectDir) &&
                !string.Equals(startupProjectDir, targetProjectDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                candidates.AddRange(FindInConfigurationDirectory(Path.Combine(startupProjectDir, "bin", config), framework, dllFileName));
            }

            // Handle .NET 8+ UseArtifactsOutput and Arcade artifacts/bin layouts.
            candidates.AddRange(FindInArtifactsBin(targetProjectPath, config, framework, dllFileName, Assembly.GetEntryAssembly()?.Location));

            // Assemblies from a previous output layout stay on disk after a project adds a RuntimeIdentifier or
            // switches to UseArtifactsOutput, so no location is authoritative. MSBuild preserves the compile
            // time when copying outputs, which makes the newest candidate the latest compilation.
            var newest = candidates.MaxBy(File.GetLastWriteTimeUtc);
            if (newest is null)
            {
                return null;
            }

            // The project can also build somewhere that isn't probed (such as a custom OutputPath), leaving only a
            // stale assembly here. A migration missing from an assembly must have been written after it was
            // compiled, so newer migration sources mean the assembly can't prove the database is up to date.
            if (FindMigrationSourceNewerThan(targetProjectDir, File.GetLastWriteTimeUtc(newest)) is { } newerSource)
            {
                failureReason = $"Migration source '{newerSource}' is newer than the compiled migrations assembly '{newest}'.";
                return null;
            }

            failureReason = null;
            return newest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failureReason = $"Failed to locate the compiled migrations assembly: {ex.Message}";
            return null;
        }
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

    // Finds assemblies in a "<bin>/<Config>" directory laid out as <TFM>/<Assembly>.dll or <TFM>/<RID>/<Assembly>.dll.
    private static List<string> FindInConfigurationDirectory(string configDir, string? framework, string dllFileName)
    {
        if (!Directory.Exists(configDir))
        {
            return [];
        }

        // dotnet-ef is invoked with the AppHost's framework, so prefer that output when it exists.
        if (!string.IsNullOrEmpty(framework))
        {
            var frameworkMatches = FindInDirectoryOrChildren(Path.Combine(configDir, framework), dllFileName);
            if (frameworkMatches.Count > 0)
            {
                return frameworkMatches;
            }
        }

        // If the AppHost TFM differs from the target project TFM (for example, net11.0 AppHost with a
        // net10.0 service), accept a single unambiguous net* TFM output directory.
        var matchesByFramework = Directory.EnumerateDirectories(configDir, "net*")
            .Select(tfmDir => FindInDirectoryOrChildren(tfmDir, dllFileName))
            .Where(matches => matches.Count > 0)
            .ToList();

        return matchesByFramework.Count == 1 ? matchesByFramework[0] : [];
    }

    private static List<string> FindInDirectoryOrChildren(string directory, string dllFileName)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateDirectories(directory)
            .Prepend(directory)
            .Select(dir => Path.Combine(dir, dllFileName))
            .Where(File.Exists)
            .ToList();
    }

    internal static List<string> FindInArtifactsBin(
        string targetProjectPath,
        string configuration,
        string? framework,
        string dllFileName,
        string? entryLocation)
    {
        if (string.IsNullOrEmpty(entryLocation))
        {
            return [];
        }

        // Detect artifacts/bin root from the AppHost assembly location. Supports both:
        // - .NET 8+ SDK UseArtifactsOutput: <root>/artifacts/bin/<Project>/<pivot>/<Assembly>.dll
        //   where <pivot> is lowercase: debug, debug_net10.0, debug_win-x64, debug_net10.0_win-x64, etc.
        // - Arcade layout: <root>/artifacts/bin/<Project>/<Config>/<TFM>/<Assembly>.dll
        var normalizedEntry = entryLocation.Replace('/', Path.DirectorySeparatorChar);
        var artifactsBinToken = $"{Path.DirectorySeparatorChar}artifacts{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
        var tokenIndex = normalizedEntry.LastIndexOf(artifactsBinToken, StringComparison.OrdinalIgnoreCase);
        if (tokenIndex < 0)
        {
            return [];
        }

        var artifactsBinDir = normalizedEntry[..(tokenIndex + artifactsBinToken.Length - 1)];

        var projectName = Path.GetFileNameWithoutExtension(targetProjectPath);
        if (string.IsNullOrEmpty(projectName))
        {
            return [];
        }

        var projectRoot = Path.Combine(artifactsBinDir, projectName);
        if (!Directory.Exists(projectRoot))
        {
            return [];
        }

        var candidates = new List<string>();
        var pivotMatches = new List<(string Framework, string Path)>();
        foreach (var childDir in Directory.EnumerateDirectories(projectRoot))
        {
            // Match case-insensitively: the SDK lowercases the configuration but Arcade doesn't.
            var pivotParts = Path.GetFileName(childDir).Split('_');
            if (!string.Equals(pivotParts[0], configuration, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (pivotParts.Length == 1)
            {
                candidates.AddRange(FindInConfigurationDirectory(childDir, framework, dllFileName));
            }

            var candidate = Path.Combine(childDir, dllFileName);
            if (!File.Exists(candidate))
            {
                continue;
            }

            if (pivotParts.Length > 1 && pivotParts[1].StartsWith("net", StringComparison.OrdinalIgnoreCase))
            {
                pivotMatches.Add((pivotParts[1], candidate));
            }
            else
            {
                candidates.Add(candidate);
            }
        }

        // As with bin/, prefer the AppHost's framework and otherwise accept only a single unambiguous framework.
        var pivotsByFramework = pivotMatches.ToLookup(match => match.Framework, match => match.Path, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(framework) && pivotsByFramework.Contains(framework))
        {
            candidates.AddRange(pivotsByFramework[framework]);
        }
        else if (pivotsByFramework.Count == 1)
        {
            candidates.AddRange(pivotsByFramework.Single());
        }

        return candidates;
    }

    private static string? FindMigrationSourceNewerThan(string projectDir, DateTime assemblyWriteTimeUtc)
    {
        var pending = new Stack<string>([projectDir]);
        while (pending.TryPop(out var directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
            {
                // Ordinary code edits don't affect which migrations exist. Every migration source, whether the
                // attribute is written as [Migration("...")] or [MigrationAttribute("...")], contains this text.
                if (File.GetLastWriteTimeUtc(file) > assemblyWriteTimeUtc &&
                    File.ReadAllText(file).Contains("Migration", StringComparison.Ordinal))
                {
                    return file;
                }
            }

            foreach (var childDir in Directory.EnumerateDirectories(directory))
            {
                // Skip build outputs and large tool directories such as node_modules, .git and .vs.
                var name = Path.GetFileName(childDir);
                if (!name.StartsWith('.') &&
                    !name.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("obj", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) &&
                    (File.GetAttributes(childDir) & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push(childDir);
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
