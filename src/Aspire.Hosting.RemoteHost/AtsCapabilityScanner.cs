// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Xml.Linq;
using Aspire.TypeSystem;

namespace Aspire.Hosting.RemoteHost;

/// <summary>
/// Scans assemblies for [AspireExport] and [AspireContextType] attributes and creates capability models.
/// Uses System.Reflection types directly for runtime scanning.
/// </summary>
public static class AtsCapabilityScanner
{
    /// <summary>
    /// Result of scanning an assembly.
    /// </summary>
    public sealed class ScanResult
    {
        /// <summary>Capabilities (methods/properties with [AspireExport]) that can be invoked via RPC.</summary>
        public required List<AtsCapabilityInfo> Capabilities { get; init; }

        /// <summary>Handle types ([AspireExport] types) passed by reference using opaque handles.</summary>
        public required List<AtsTypeInfo> HandleTypes { get; init; }

        /// <summary>DTO types ([AspireDto] types) serialized as JSON objects.</summary>
        public List<AtsDtoTypeInfo> DtoTypes { get; init; } = [];

        /// <summary>Enum types found in capability signatures, serialized as strings.</summary>
        public List<AtsEnumTypeInfo> EnumTypes { get; init; } = [];

        /// <summary>Immutable values exported into guest SDKs.</summary>
        public List<AtsExportedValueInfo> ExportedValues { get; init; } = [];

        /// <summary>Diagnostics (warnings/errors) generated during scanning.</summary>
        public List<AtsDiagnostic> Diagnostics { get; init; } = [];

        /// <summary>
        /// Runtime registry mapping capability IDs to methods.
        /// Used by CapabilityDispatcher for invocation.
        /// </summary>
        public Dictionary<string, MethodInfo> Methods { get; init; } = new();

        /// <summary>
        /// Runtime registry mapping capability IDs to properties.
        /// Used by CapabilityDispatcher for property getter/setter invocation.
        /// </summary>
        public Dictionary<string, PropertyInfo> Properties { get; init; } = new();

        /// <summary>
        /// Converts the scan result to an AtsContext for code generation.
        /// </summary>
        public AtsContext ToAtsContext()
        {
            var context = new AtsContext
            {
                Capabilities = Capabilities,
                HandleTypes = HandleTypes,
                DtoTypes = DtoTypes,
                EnumTypes = EnumTypes,
                ExportedValues = ExportedValues,
                Diagnostics = Diagnostics
            };

            // Copy runtime registries
            foreach (var (id, method) in Methods)
            {
                context.Methods[id] = method;
            }
            foreach (var (id, property) in Properties)
            {
                context.Properties[id] = property;
            }

            return context;
        }
    }

    /// <summary>
    /// Internal context for collecting enum types during scanning.
    /// </summary>
    private sealed class EnumCollector
    {
        private readonly Dictionary<string, AtsEnumTypeInfo> _enums = new(StringComparer.Ordinal);

        public void Add(Type enumType)
        {
            var fullName = enumType.FullName ?? enumType.Name;
            var typeId = AtsConstants.EnumTypeId(fullName);
            if (!_enums.ContainsKey(typeId))
            {
                var values = Enum.GetNames(enumType).ToList();
                var valueInfos = values.Select(value => new AtsEnumValueInfo
                {
                    Name = value,
                    Documentation = GetXmlDocumentation(enumType.GetField(value)),
                    IsObsolete = enumType.GetField(value) is { } field && AttributeDataReader.GetObsoleteData(field) is not null
                }).ToList();

                _enums[typeId] = new AtsEnumTypeInfo
                {
                    TypeId = typeId,
                    Name = enumType.Name,
                    ClrType = enumType,
                    Values = values,
                    ValueInfos = valueInfos,
                    Documentation = GetXmlDocumentation(enumType),
                    IsObsolete = AttributeDataReader.GetObsoleteData(enumType) is not null
                };
            }
        }

        public List<AtsEnumTypeInfo> GetEnumTypes() => [.. _enums.Values];
    }

    private sealed class AssemblyExportedTypeCache(HashSet<Type> exportedTypes)
    {
        public bool Contains(Type type) => exportedTypes.Contains(type);
    }

    /// <summary>
    /// Scans multiple assemblies for capabilities and type info.
    /// Uses 2-pass scanning:
    /// 1. Collect all capabilities and types from all assemblies (no expansion)
    /// 2. Expand using the complete type info set from all assemblies
    /// </summary>
    /// <param name="assemblies">The assemblies to scan.</param>
    public static ScanResult ScanAssemblies(
        IEnumerable<Assembly> assemblies)
    {
        var assemblyList = assemblies as IReadOnlyCollection<Assembly> ?? [.. assemblies];
        var assemblyExportedTypeCache = CreateAssemblyExportedTypeCache(assemblyList);

        var allCapabilities = new List<AtsCapabilityInfo>();
        var allTypeInfos = new List<AtsTypeInfo>();
        var allDtoTypes = new List<AtsDtoTypeInfo>();
        var allEnumTypes = new List<AtsEnumTypeInfo>();
        var allExportedValues = new List<AtsExportedValueInfo>();
        var allDiagnostics = new List<AtsDiagnostic>();
        var allMethods = new Dictionary<string, MethodInfo>();
        var allProperties = new Dictionary<string, PropertyInfo>();
        var seenCapabilities = new Dictionary<string, AtsCapabilityInfo>(); // Track capability ID -> first capability for duplicate detection
        var seenTypeIds = new HashSet<string>();
        var seenDtoTypeIds = new HashSet<string>();
        var seenEnumTypeIds = new HashSet<string>();

        // Pass 1: Collect capabilities and types from all assemblies (no expansion)
        foreach (var assembly in assemblyList)
        {
            var result = ScanAssemblyWithoutExpansion(assembly, assemblyExportedTypeCache);

            // Merge capabilities, detecting duplicates
            foreach (var capability in result.Capabilities)
            {
                if (seenCapabilities.TryGetValue(capability.CapabilityId, out var existingCapability))
                {
                    // Duplicate capability ID - emit error diagnostic
                    allDiagnostics.Add(AtsDiagnostic.Error(
                        $"Duplicate capability '{capability.CapabilityId}': defined at '{existingCapability.SourceLocation}' and '{capability.SourceLocation}'. " +
                        "Remove [AspireExport] from one of them or use different capability IDs.",
                        capability.SourceLocation ?? capability.CapabilityId));
                }
                else
                {
                    seenCapabilities[capability.CapabilityId] = capability;
                    allCapabilities.Add(capability);
                }
            }

            // Merge type infos, avoiding duplicates
            foreach (var typeInfo in result.HandleTypes)
            {
                if (seenTypeIds.Add(typeInfo.AtsTypeId))
                {
                    allTypeInfos.Add(typeInfo);
                }
            }

            // Merge DTO types, avoiding duplicates
            foreach (var dtoType in result.DtoTypes)
            {
                if (seenDtoTypeIds.Add(dtoType.TypeId))
                {
                    allDtoTypes.Add(dtoType);
                }
            }

            // Merge enum types, avoiding duplicates
            foreach (var enumType in result.EnumTypes)
            {
                if (seenEnumTypeIds.Add(enumType.TypeId))
                {
                    allEnumTypes.Add(enumType);
                }
            }

            allExportedValues.AddRange(result.ExportedValues);

            // Merge runtime registries (methods and properties)
            foreach (var (id, method) in result.Methods)
            {
                allMethods.TryAdd(id, method);
            }
            foreach (var (id, property) in result.Properties)
            {
                allProperties.TryAdd(id, property);
            }

            // Merge diagnostics
            allDiagnostics.AddRange(result.Diagnostics);
        }

        allExportedValues = DeduplicateExportedValues(allExportedValues, allDiagnostics);

        // Pass 2: Build universe of valid types and resolve Unknown types
        // Valid types are ALL types with [AspireExport] - the ExposeProperties/ExposeMethods
        // flags control whether a wrapper class is generated, not whether the type is valid
        var validTypes = new HashSet<string>(allTypeInfos.Select(t => t.AtsTypeId));
        ResolveUnknownTypes(allCapabilities, allDtoTypes, validTypes);

        // Pass 3: Filter capabilities with unresolved Unknown types
        FilterInvalidCapabilities(allCapabilities, allDiagnostics);

        // Pass 4: Expand all capabilities using complete type info set
        ExpandCapabilityTargets(allCapabilities, allTypeInfos);

        // Pass 5: Filter method name collisions (overloaded methods) after expansion
        FilterMethodNameCollisions(allCapabilities, allDiagnostics);

        var resolvedEnumTypes = ResolveEnumTypeNames(allEnumTypes);

        return new ScanResult
        {
            Capabilities = allCapabilities,
            HandleTypes = allTypeInfos,
            DtoTypes = allDtoTypes,
            EnumTypes = resolvedEnumTypes,
            ExportedValues = allExportedValues,
            Diagnostics = allDiagnostics,
            Methods = allMethods,
            Properties = allProperties
        };
    }

    /// <summary>
    /// Scans an assembly for capabilities and type info.
    /// </summary>
    /// <param name="assembly">The assembly to scan.</param>
    public static ScanResult ScanAssembly(
        Assembly assembly)
    {
        var assemblyExportedTypeCache = CreateAssemblyExportedTypeCache([assembly]);

        // Single assembly scan with expansion
        var result = ScanAssemblyWithoutExpansion(assembly, assemblyExportedTypeCache);

        // Build universe and resolve Unknown types
        var validTypes = new HashSet<string>(result.HandleTypes.Select(t => t.AtsTypeId));
        ResolveUnknownTypes(result.Capabilities, result.DtoTypes, validTypes);

        // Filter capabilities with unresolved Unknown types
        FilterInvalidCapabilities(result.Capabilities, result.Diagnostics);

        // Expand interface targets to concrete types
        ExpandCapabilityTargets(result.Capabilities, result.HandleTypes);

        // Filter method name collisions (overloaded methods) after expansion
        FilterMethodNameCollisions(result.Capabilities, result.Diagnostics);

        var exportedValues = DeduplicateExportedValues(result.ExportedValues, result.Diagnostics);
        var resolvedEnumTypes = ResolveEnumTypeNames(result.EnumTypes);

        return new ScanResult
        {
            Capabilities = result.Capabilities,
            HandleTypes = result.HandleTypes,
            DtoTypes = result.DtoTypes,
            EnumTypes = resolvedEnumTypes,
            ExportedValues = exportedValues,
            Diagnostics = result.Diagnostics,
            Methods = result.Methods,
            Properties = result.Properties
        };
    }

    private static List<AtsEnumTypeInfo> ResolveEnumTypeNames(IReadOnlyList<AtsEnumTypeInfo> enumTypes)
    {
        var collidingNames = enumTypes
            .GroupBy(enumType => enumType.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (collidingNames.Count == 0)
        {
            return [.. enumTypes];
        }

        var usedNames = enumTypes
            .Where(enumType => !collidingNames.Contains(enumType.Name))
            .Select(enumType => enumType.Name)
            .ToHashSet(StringComparer.Ordinal);
        var resolvedNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var group in enumTypes
            .Where(enumType => collidingNames.Contains(enumType.Name))
            .GroupBy(enumType => enumType.Name, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            foreach (var enumType in group.OrderBy(enumType => enumType.TypeId, StringComparer.Ordinal))
            {
                // Different integration packages can expose unrelated enums with the same CLR simple name.
                // Prefix only those collisions so existing generated names remain stable for every unique enum.
                var baseName = GetEnumNamePrefix(enumType) + enumType.Name;
                var resolvedName = baseName;
                var suffix = 2;

                while (!usedNames.Add(resolvedName))
                {
                    resolvedName = baseName + suffix++;
                }

                resolvedNames[enumType.TypeId] = resolvedName;
            }
        }

        return
        [
            .. enumTypes.Select(enumType => resolvedNames.TryGetValue(enumType.TypeId, out var resolvedName)
                ? new AtsEnumTypeInfo
                {
                    TypeId = enumType.TypeId,
                    Name = resolvedName,
                    Values = enumType.Values,
                    ValueInfos = enumType.ValueInfos,
                    ClrType = enumType.ClrType,
                    Documentation = enumType.Documentation,
                    IsObsolete = enumType.IsObsolete
                }
                : enumType)
        ];
    }

    private static string GetEnumNamePrefix(AtsEnumTypeInfo enumType)
    {
        var assemblyName = enumType.ClrType?.Assembly.GetName().Name;
        var prefix = assemblyName?[(assemblyName.LastIndexOf('.') + 1)..] ?? "Enum";
        var sanitizedPrefix = new string([.. prefix.Where(character => char.IsAsciiLetterOrDigit(character) || character == '_')]);

        if (sanitizedPrefix.Length == 0 || char.IsDigit(sanitizedPrefix[0]))
        {
            return "Enum" + sanitizedPrefix;
        }

        return sanitizedPrefix;
    }

    /// <summary>
    /// Internal method that scans an assembly without doing expansion.
    /// Used by both ScanAssembly and ScanAssemblies.
    /// </summary>
    private static ScanResult ScanAssemblyWithoutExpansion(
        Assembly assembly,
        AssemblyExportedTypeCache assemblyExportedTypeCache)
    {
        var assemblyName = assembly.GetName().Name ?? "";
        var capabilities = new List<AtsCapabilityInfo>();
        var typeInfos = new List<AtsTypeInfo>();
        var dtoTypes = new List<AtsDtoTypeInfo>();
        var exportedValues = new List<AtsExportedValueInfo>();
        var diagnostics = new List<AtsDiagnostic>();

        // Runtime registries for CapabilityDispatcher
        var methods = new Dictionary<string, MethodInfo>();
        var properties = new Dictionary<string, PropertyInfo>();

        // Also collect resource types discovered from capability parameters
        // These are concrete types like TestRedisResource that appear in IResourceBuilder<T>
        var discoveredResourceTypes = new Dictionary<string, Type>();

        // Get all types from assembly, handling load failures gracefully
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).ToArray()!;
        }

        // Process assembly-level [AspireExport(typeof(T))] attributes for cross-assembly type exports
        // This enables exporting types from external assemblies (e.g., Azure.Provisioning types)
        foreach (var assemblyExportAttr in AttributeDataReader.GetAspireExportDataAll(assembly))
        {
            if (assemblyExportAttr.Type is null)
            {
                continue;
            }

            var exportedType = assemblyExportAttr.Type;

            // Register the type info for the exported type
            var typeInfo = CreateTypeInfo(exportedType, assemblyExportAttr);
            if (typeInfo != null)
            {
                typeInfos.Add(typeInfo);
            }

            // If ExposeProperties or ExposeMethods, create context type capabilities
            if (assemblyExportAttr.ExposeProperties || assemblyExportAttr.ExposeMethods)
            {
                var contextResult = CreateContextTypeCapabilities(exportedType, assemblyName, assemblyExportedTypeCache, assemblyExportAttr);
                capabilities.AddRange(contextResult.Capabilities);
                diagnostics.AddRange(contextResult.Diagnostics);

                foreach (var (id, method) in contextResult.Methods)
                {
                    methods[id] = method;
                }
                foreach (var (id, property) in contextResult.Properties)
                {
                    properties[id] = property;
                }
            }
        }

        foreach (var type in types)
        {
            // Check for [AspireDto] attribute - scan DTO types for code generation
            if (HasAspireDtoAttribute(type))
            {
                var dtoInfo = CreateDtoTypeInfo(type, assemblyExportedTypeCache, diagnostics);
                if (dtoInfo != null)
                {
                    dtoTypes.Add(dtoInfo);
                }
            }

            ScanStaticExportedValues(type, assemblyExportedTypeCache, exportedValues, diagnostics);

            // Check for [AspireExport(AtsTypeId = "...")] on types
            var typeExportAttr = GetAspireExportAttribute(type);
            if (typeExportAttr != null)
            {
                var typeInfo = CreateTypeInfo(type, typeExportAttr);
                if (typeInfo != null)
                {
                    typeInfos.Add(typeInfo);
                }
            }

            // Check for [AspireExport] at the class level (with ExposeProperties/ExposeMethods)
            // or types that have instance methods with member-level [AspireExport]
            // This allows scanning for:
            // 1. Types with ExposeProperties=true to auto-expose all properties
            // 2. Types with ExposeMethods=true to auto-expose all methods
            // 3. Types with [AspireExport] that have member-level [AspireExport] on specific instance methods
            if (HasExposePropertiesAttribute(type) || HasExposeMethodsAttribute(type) || GetAspireExportAttribute(type) != null)
            {
                // Member-level errors are captured inside CreateContextTypeCapabilities
                // and returned as diagnostics, allowing other members to be processed
                var contextResult = CreateContextTypeCapabilities(type, assemblyName, assemblyExportedTypeCache);
                capabilities.AddRange(contextResult.Capabilities);
                diagnostics.AddRange(contextResult.Diagnostics);

                // Merge runtime registries from context type capabilities
                foreach (var (id, method) in contextResult.Methods)
                {
                    methods[id] = method;
                }
                foreach (var (id, property) in contextResult.Properties)
                {
                    properties[id] = property;
                }
            }

            // Scan all types for static methods with [AspireExport]
            // Note: Instance methods are scanned via CreateContextTypeCapabilities when type has [AspireExport]
            // Use BindingFlags to include internal methods (not just public) since [AspireExport] can be on internal methods
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
            {
                if (!method.IsStatic)
                {
                    continue;
                }

                var exportAttr = GetAspireExportAttribute(method);

                // Static methods require explicit [AspireExport] (no auto-expose)
                // Explicit [AspireExport] allows both public and internal methods
                if (!ShouldExportMember(method.IsPublic, exposeAll: false, exportAttr))
                {
                    continue;
                }

                // For static methods, exportAttr is guaranteed non-null here since we passed exposeAll: false
                // and ShouldExportMember only returns true if exportAttr != null in that case
                if (exportAttr is null)
                {
                    continue;
                }

                try
                {
                    var capability = CreateCapabilityInfo(method, exportAttr, assemblyName, assemblyExportedTypeCache, out var capabilityDiagnostic);
                    if (capability != null)
                    {
                        capabilities.Add(capability);

                        // Register the method for runtime dispatch
                        methods[capability.CapabilityId] = method;

                        // Collect resource types from capability parameters and return types
                        CollectResourceTypesFromCapability(method, discoveredResourceTypes);

                        // Add verbose info diagnostic for debugging
                        var paramNames = capability.Parameters.Select(p => p.Name);
                        var paramList = string.Join(", ", paramNames);
                        diagnostics.Add(AtsDiagnostic.Info(
                            $"Discovered: {capability.CapabilityId} (target={capability.TargetParameterName ?? "none"}, params=[{paramList}])",
                            capability.SourceLocation));
                    }
                    else if (capabilityDiagnostic != null)
                    {
                        // Capability was skipped with a diagnostic message
                        diagnostics.Add(capabilityDiagnostic);
                    }
                }
                catch (InvalidOperationException ex)
                {
                    // Type validation error - log as diagnostic and continue
                    diagnostics.Add(AtsDiagnostic.Error(ex.Message, $"{type.FullName}.{method.Name}"));
                }
            }
        }

        // Add discovered resource types to typeInfos for expansion
        foreach (var (typeId, resourceType) in discoveredResourceTypes)
        {
            // Skip if already in typeInfos (from [AspireExport] attribute)
            if (typeInfos.Any(t => t.AtsTypeId == typeId))
            {
                continue;
            }

            // Create synthetic type info for this resource type
            // Only collect interfaces and base types for concrete types (not interfaces)
            var isInterface = resourceType.IsInterface;
            var implementedInterfaces = !isInterface
                ? CollectAllInterfaces(resourceType)
                : [];
            var baseTypeHierarchy = !isInterface
                ? CollectBaseTypeHierarchy(resourceType)
                : [];

            typeInfos.Add(new AtsTypeInfo
            {
                AtsTypeId = typeId,
                ClrType = resourceType,
                IsInterface = isInterface,
                ImplementedInterfaces = implementedInterfaces,
                BaseTypeHierarchy = baseTypeHierarchy,
                HasExposeProperties = HasExposePropertiesAttribute(resourceType),
                HasExposeMethods = HasExposeMethodsAttribute(resourceType),
                IsObsolete = AttributeDataReader.GetObsoleteData(resourceType) is not null
            });
        }

        // Note: Expansion and collision detection are done by the calling method
        // (ScanAssembly or ScanAssemblies) after all assemblies are processed

        // Collect enum types that are used in capabilities and DTO properties
        var enumTypes = CollectEnumTypes(capabilities, dtoTypes);

        return new ScanResult
        {
            Capabilities = capabilities,
            HandleTypes = typeInfos,
            DtoTypes = dtoTypes,
            EnumTypes = enumTypes,
            ExportedValues = exportedValues,
            Diagnostics = diagnostics,
            Methods = methods,
            Properties = properties
        };
    }

    /// <summary>
    /// Collects enum types that are used in capability parameters, return types, and DTO properties.
    /// Uses the ClrType stored in type refs to directly access enum metadata,
    /// avoiding the need to look up types by name.
    /// </summary>
    private static List<AtsEnumTypeInfo> CollectEnumTypes(
        List<AtsCapabilityInfo> capabilities,
        List<AtsDtoTypeInfo> dtoTypes)
    {
        // Collect all enum CLR types referenced in capabilities and DTOs
        // Use the ClrType stored in the type refs - this handles both internal
        // and external enums (like System.Net.Sockets.ProtocolType) since we
        // have the Type object directly from the method parameter metadata
        var enumTypes = new Dictionary<string, Type>(StringComparer.Ordinal);

        // Collect from capability parameters and return types
        foreach (var capability in capabilities)
        {
            CollectEnumClrTypes(capability.ReturnType, enumTypes);
            foreach (var param in capability.Parameters)
            {
                CollectEnumClrTypes(param.Type, enumTypes);
            }
        }

        // Collect from DTO properties
        foreach (var dto in dtoTypes)
        {
            foreach (var prop in dto.Properties)
            {
                CollectEnumClrTypes(prop.Type, enumTypes);

                if (prop.IsCallback)
                {
                    if (prop.CallbackParameters != null)
                    {
                        foreach (var cbParam in prop.CallbackParameters)
                        {
                            CollectEnumClrTypes(cbParam.Type, enumTypes);
                        }
                    }

                    CollectEnumClrTypes(prop.CallbackReturnType, enumTypes);
                }
            }
        }

        if (enumTypes.Count == 0)
        {
            return [];
        }

        // Create AtsEnumTypeInfo from the collected CLR types
        var result = new List<AtsEnumTypeInfo>();
        foreach (var kvp in enumTypes)
        {
            var typeId = kvp.Key;
            var enumType = kvp.Value;
            var values = Enum.GetNames(enumType).ToList();

            result.Add(new AtsEnumTypeInfo
            {
                TypeId = typeId,
                Name = enumType.Name,
                ClrType = enumType,
                Values = values,
                ValueInfos = values.Select(value => new AtsEnumValueInfo
                {
                    Name = value,
                    Documentation = GetXmlDocumentation(enumType.GetField(value)),
                    IsObsolete = enumType.GetField(value) is { } field && AttributeDataReader.GetObsoleteData(field) is not null
                }).ToList(),
                Documentation = GetXmlDocumentation(enumType),
                IsObsolete = AttributeDataReader.GetObsoleteData(enumType) is not null
            });
        }

        return result;
    }

    /// <summary>
    /// Recursively collects enum CLR types from a type reference.
    /// Uses the ClrType property to get the actual Type object.
    /// </summary>
    private static void CollectEnumClrTypes(AtsTypeRef? typeRef, Dictionary<string, Type> enumTypes)
    {
        if (typeRef == null)
        {
            return;
        }

        // If this is an enum type ref and we have the CLR type, add it
        if (typeRef.Category == AtsTypeCategory.Enum && typeRef.ClrType != null)
        {
            enumTypes.TryAdd(typeRef.TypeId, typeRef.ClrType);
        }

        // Check nested type refs (arrays, lists, dictionaries)
        CollectEnumClrTypes(typeRef.ElementType, enumTypes);
        CollectEnumClrTypes(typeRef.KeyType, enumTypes);
        CollectEnumClrTypes(typeRef.ValueType, enumTypes);

        if (typeRef.UnionTypes is not null)
        {
            foreach (var unionType in typeRef.UnionTypes)
            {
                CollectEnumClrTypes(unionType, enumTypes);
            }
        }
    }

    /// <summary>
    /// Resolves Unknown type references against the complete universe of valid types.
    /// Types that are found in the universe are upgraded from Unknown to Handle.
    /// </summary>
    private static void ResolveUnknownTypes(
        List<AtsCapabilityInfo> capabilities,
        List<AtsDtoTypeInfo> dtoTypes,
        HashSet<string> validTypes)
    {
        foreach (var capability in capabilities)
        {
            ResolveTypeRef(capability.ReturnType, validTypes);
            foreach (var param in capability.Parameters)
            {
                ResolveTypeRef(param.Type, validTypes);

                // Also resolve callback parameter types and return type
                if (param.IsCallback)
                {
                    if (param.CallbackParameters != null)
                    {
                        foreach (var cbParam in param.CallbackParameters)
                        {
                            ResolveTypeRef(cbParam.Type, validTypes);
                        }
                    }
                    ResolveTypeRef(param.CallbackReturnType, validTypes);
                }
            }
        }

        foreach (var dto in dtoTypes)
        {
            foreach (var prop in dto.Properties)
            {
                ResolveTypeRef(prop.Type, validTypes);

                if (prop.IsCallback)
                {
                    if (prop.CallbackParameters != null)
                    {
                        foreach (var cbParam in prop.CallbackParameters)
                        {
                            ResolveTypeRef(cbParam.Type, validTypes);
                        }
                    }

                    ResolveTypeRef(prop.CallbackReturnType, validTypes);
                }
            }
        }
    }

    /// <summary>
    /// Resolves a type reference against the valid types universe.
    /// If the type was Unknown but is now in the universe, upgrade to Handle.
    /// </summary>
    private static void ResolveTypeRef(AtsTypeRef? typeRef, HashSet<string> validTypes)
    {
        if (typeRef == null)
        {
            return;
        }

        // If Unknown but now in universe, upgrade to Handle
        if (typeRef.Category == AtsTypeCategory.Unknown && validTypes.Contains(typeRef.TypeId))
        {
            typeRef.Category = AtsTypeCategory.Handle;
        }

        // Recursively resolve nested types
        ResolveTypeRef(typeRef.ElementType, validTypes);
        ResolveTypeRef(typeRef.KeyType, validTypes);
        ResolveTypeRef(typeRef.ValueType, validTypes);

        // Resolve union member types
        if (typeRef.UnionTypes != null)
        {
            foreach (var memberType in typeRef.UnionTypes)
            {
                ResolveTypeRef(memberType, validTypes);
            }
        }
    }

    /// <summary>
    /// Filters out capabilities that still have Unknown types after resolution.
    /// These are capabilities that use types not in the ATS universe.
    /// </summary>
    private static void FilterInvalidCapabilities(
        List<AtsCapabilityInfo> capabilities,
        List<AtsDiagnostic> diagnostics)
    {
        capabilities.RemoveAll(capability =>
        {
            var invalidType = FindUnknownType(capability.ReturnType)
                           ?? FindUnknownTypeInParameters(capability.Parameters);

            if (invalidType != null)
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Capability '{capability.CapabilityId}' uses non-ATS type '{invalidType}' and will be skipped.",
                    capability.CapabilityId));
                return true; // Remove
            }
            return false; // Keep
        });
    }

    /// <summary>
    /// Searches for Unknown types in a list of parameters, including callback parameter types.
    /// </summary>
    private static string? FindUnknownTypeInParameters(IReadOnlyList<AtsParameterInfo> parameters)
    {
        foreach (var param in parameters)
        {
            // Check the parameter's direct type
            var result = FindUnknownType(param.Type);
            if (result != null)
            {
                return result;
            }

            // For callbacks, also check the callback's parameter types and return type
            if (param.IsCallback)
            {
                if (param.CallbackParameters != null)
                {
                    foreach (var cbParam in param.CallbackParameters)
                    {
                        result = FindUnknownType(cbParam.Type);
                        if (result != null)
                        {
                            return result;
                        }
                    }
                }

                result = FindUnknownType(param.CallbackReturnType);
                if (result != null)
                {
                    return result;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Recursively searches for Unknown types in a type reference.
    /// Returns the type ID of the first Unknown type found, or null if none.
    /// </summary>
    private static string? FindUnknownType(AtsTypeRef? typeRef)
    {
        if (typeRef == null)
        {
            return null;
        }

        if (typeRef.Category == AtsTypeCategory.Unknown)
        {
            return typeRef.TypeId;
        }

        // Recursively check nested types
        var result = FindUnknownType(typeRef.ElementType)
            ?? FindUnknownType(typeRef.KeyType)
            ?? FindUnknownType(typeRef.ValueType);

        if (result != null)
        {
            return result;
        }

        // Check union member types
        if (typeRef.UnionTypes != null)
        {
            foreach (var memberType in typeRef.UnionTypes)
            {
                result = FindUnknownType(memberType);
                if (result != null)
                {
                    return result;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Expands capability targets from interface or base types to concrete types.
    /// For capabilities targeting an interface (e.g., "Aspire.Hosting/IResourceWithEnvironment")
    /// or a base type (e.g., "ContainerResource"), this populates ExpandedTargetTypes with
    /// all compatible concrete types (implementing the interface or inheriting from the base).
    /// </summary>
    private static void ExpandCapabilityTargets(
        List<AtsCapabilityInfo> capabilities,
        List<AtsTypeInfo> typeInfos)
    {
        // Build unified map: type -> all compatible concrete types
        // This handles BOTH interface implementations AND class inheritance
        var typeToCompatibleTypes = BuildTypeCompatibilityMap(typeInfos);

        // Expand each capability's target
        foreach (var capability in capabilities)
        {
            var originalTarget = capability.TargetTypeId;
            if (string.IsNullOrEmpty(originalTarget))
            {
                // Entry point methods have no target
                capability.ExpandedTargetTypes = [];
                continue;
            }

            // Look up compatible types (works for interfaces AND concrete base types)
            if (typeToCompatibleTypes.TryGetValue(originalTarget, out var compatibleTypes))
            {
                capability.ExpandedTargetTypes = compatibleTypes.ToList();
            }
            else
            {
                // Leaf concrete type with no derived types: expand to itself
                var targetTypeRef = capability.TargetType ?? new AtsTypeRef
                {
                    TypeId = originalTarget,
                    Category = AtsTypeCategory.Handle,
                    IsInterface = false
                };
                capability.ExpandedTargetTypes = [targetTypeRef];
            }

            ApplyTargetTypeExclusions(capability);
        }
    }

    /// <summary>
    /// Removes the capability's excluded target types, and anything assignable to them, from its expansion.
    /// </summary>
    /// <remarks>
    /// Expansion is otherwise mechanical, so an export declared on a broad interface lands on every implementer.
    /// The exclusion is assignability-based rather than an identity match so that excluding a base type also
    /// excludes everything deriving from it, which is what an author asking to hide a capability from
    /// <c>ContainerResource</c> means.
    /// </remarks>
    private static void ApplyTargetTypeExclusions(AtsCapabilityInfo capability)
    {
        var excludedTargetTypes = GetCapabilityExcludedTargetTypesIfSupported(capability);
        if (excludedTargetTypes.Count == 0)
        {
            return;
        }

        var retained = capability.ExpandedTargetTypes
            .Where(expanded => expanded.ClrType is null ||
                !excludedTargetTypes.Any(excluded => excluded.IsAssignableFrom(expanded.ClrType)))
            .ToList();

        // Targeted capabilities with an empty expansion are removed before code generation.
        capability.ExpandedTargetTypes = retained;
    }

    /// <summary>
    /// Builds a unified map of type -> compatible concrete types.
    /// For each concrete type, it's registered as compatible with:
    /// 1. All interfaces it implements (for interface expansion)
    /// 2. All base types in its hierarchy (for inheritance expansion)
    /// </summary>
    private static Dictionary<string, List<AtsTypeRef>> BuildTypeCompatibilityMap(
        List<AtsTypeInfo> typeInfos)
    {
        var typeToCompatibleTypes = new Dictionary<string, List<AtsTypeRef>>();

        foreach (var typeInfo in typeInfos)
        {
            if (typeInfo.IsInterface)
            {
                continue;
            }

            // Create type ref for this concrete type, including inheritance info
            var concreteTypeRef = new AtsTypeRef
            {
                TypeId = typeInfo.AtsTypeId,
                ClrType = typeInfo.ClrType,
                Category = AtsTypeCategory.Handle,
                IsInterface = false,
                ImplementedInterfaces = typeInfo.ImplementedInterfaces,
                BaseType = typeInfo.BaseTypeHierarchy.Count > 0 ? typeInfo.BaseTypeHierarchy[0] : null
            };

            // Register under its own type ID so base types with derived types
            // are included when expanding capabilities that target them directly
            AddToCompatibilityMap(typeToCompatibleTypes, typeInfo.AtsTypeId, concreteTypeRef);

            // Register under each implemented interface
            foreach (var iface in typeInfo.ImplementedInterfaces)
            {
                AddToCompatibilityMap(typeToCompatibleTypes, iface.TypeId, concreteTypeRef);
            }

            // Register under each base type in hierarchy
            foreach (var baseType in typeInfo.BaseTypeHierarchy)
            {
                AddToCompatibilityMap(typeToCompatibleTypes, baseType.TypeId, concreteTypeRef);
            }
        }

        return typeToCompatibleTypes;
    }

    /// <summary>
    /// Helper to add a concrete type to the compatibility map under a given key.
    /// </summary>
    private static void AddToCompatibilityMap(
        Dictionary<string, List<AtsTypeRef>> map,
        string key,
        AtsTypeRef concreteTypeRef)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(concreteTypeRef);
    }

    /// <summary>
    /// Detects method name collisions after capability expansion. Since ATS doesn't support method
    /// overloading, each (TargetTypeId, MethodName) pair must be unique. When a concrete target has
    /// a target-specific export, it shadows matching generic exports only for that target. Ambiguous
    /// collisions still remove later capabilities and emit warnings.
    /// </summary>
    private static void FilterMethodNameCollisions(List<AtsCapabilityInfo> capabilities, List<AtsDiagnostic> diagnostics)
    {
        var capabilitiesWithTargets = capabilities
            .Where(c => c.ExpandedTargetTypes.Count > 0)
            .SelectMany(c => c.ExpandedTargetTypes.Select(t => (Target: t.TypeId, Capability: c)))
            .ToList();

        var collisionGroups = capabilitiesWithTargets
            .GroupBy(x => (x.Target, x.Capability.MethodName))
            .Where(g => g.Count() > 1)
            .ToList();

        if (collisionGroups.Count == 0)
        {
            return;
        }

        var capabilitiesToRemove = new HashSet<string>();
        var expandedTargetsToRemove = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var collisionGroup in collisionGroups)
        {
            var methodName = collisionGroup.Key.MethodName;
            var targetTypeId = collisionGroup.Key.Target;
            var collidingCapabilities = collisionGroup
                .Select(x => x.Capability)
                .GroupBy(c => c.CapabilityId, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
            var exactTargetCapabilities = collidingCapabilities
                .Where(c => string.Equals(c.TargetTypeId, targetTypeId, StringComparison.Ordinal))
                .ToList();

            if (exactTargetCapabilities.Count == 1)
            {
                var exactTargetCapability = exactTargetCapabilities[0];
                foreach (var collidingCapability in collidingCapabilities)
                {
                    if (string.Equals(collidingCapability.CapabilityId, exactTargetCapability.CapabilityId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!expandedTargetsToRemove.TryGetValue(collidingCapability.CapabilityId, out var targetIds))
                    {
                        targetIds = new(StringComparer.Ordinal);
                        expandedTargetsToRemove[collidingCapability.CapabilityId] = targetIds;
                    }

                    targetIds.Add(targetTypeId);
                }

                continue;
            }

            var capIds = collidingCapabilities.Select(c => c.CapabilityId).ToList();
            capIds.Sort(StringComparer.Ordinal);

            var conflictingIdsStr = string.Join(", ", capIds);

            // First capability keeps original name, others are removed
            for (var i = 1; i < capIds.Count; i++)
            {
                capabilitiesToRemove.Add(capIds[i]);

                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Method '{methodName}' on target '{targetTypeId}' has collisions ({conflictingIdsStr}). '{capIds[i]}' was removed. Use [AspireExport(MethodName = \"uniqueName\")] to set an explicit name.",
                    capIds[i]));
            }
        }

        foreach (var capability in capabilities)
        {
            if (expandedTargetsToRemove.TryGetValue(capability.CapabilityId, out var targetIds))
            {
                capability.ExpandedTargetTypes = capability.ExpandedTargetTypes
                    .Where(t => !targetIds.Contains(t.TypeId))
                    .ToList();
            }
        }

        capabilities.RemoveAll(c =>
            capabilitiesToRemove.Contains(c.CapabilityId) ||
            (c.TargetTypeId is not null && c.ExpandedTargetTypes.Count == 0));
    }

    /// <summary>
    /// Scans an assembly and returns only the capabilities.
    /// </summary>
    public static List<AtsCapabilityInfo> ScanCapabilities(
        Assembly assembly)
    {
        return ScanAssembly(assembly).Capabilities;
    }

    private static AtsTypeInfo? CreateTypeInfo(
        Type type,
        AspireExportData exportAttr)
    {
        // Get the AtsTypeId - if not specified, derive it from the type
        var atsTypeId = exportAttr.Type != null
            ? AtsTypeMapping.DeriveTypeId(exportAttr.Type)
            : AtsTypeMapping.DeriveTypeId(type);

        // Collect ALL implemented interfaces (for concrete types only)
        // Use recursive collection to include inherited interfaces
        var implementedInterfaces = !type.IsInterface
            ? CollectAllInterfaces(type)
            : [];

        // Collect base type hierarchy (for concrete types only)
        // This enables expansion from base types to derived types
        var baseTypeHierarchy = !type.IsInterface
            ? CollectBaseTypeHierarchy(type)
            : [];

        return new AtsTypeInfo
        {
            AtsTypeId = atsTypeId,
            ClrType = type,
            IsInterface = type.IsInterface,
            ImplementedInterfaces = implementedInterfaces,
            BaseTypeHierarchy = baseTypeHierarchy,
            HasExposeProperties = exportAttr.ExposeProperties,
            HasExposeMethods = exportAttr.ExposeMethods,
            Documentation = GetXmlDocumentation(type, exportAttr.Description),
            IsObsolete = AttributeDataReader.GetObsoleteData(type) is not null
        };
    }

    /// <summary>
    /// Creates DTO type info for a type with [AspireDto] attribute.
    /// </summary>
    private static AtsDtoTypeInfo? CreateDtoTypeInfo(
        Type type,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        List<AtsDiagnostic> diagnostics)
    {
        var typeId = AtsTypeMapping.DeriveTypeId(type);
        var typeName = type.Name;

        var typeDocumentation = GetXmlDocumentation(type);
        var typeDescription = typeDocumentation?.Summary;

        // Collect public properties for the DTO interface
        var properties = new List<AtsDtoPropertyInfo>();
        var nullabilityContext = new NullabilityInfoContext();

        foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (HasExportIgnoreAttribute(prop))
            {
                continue;
            }

            // Only include public readable properties (DTOs are public API)
            if (!prop.CanRead)
            {
                continue;
            }

            var isCallback = typeof(Delegate).IsAssignableFrom(prop.PropertyType);
            var propTypeRef = isCallback
                ? new AtsTypeRef { TypeId = "callback", ClrType = prop.PropertyType, Category = AtsTypeCategory.Callback }
                : CreateTypeRef(prop.PropertyType, enumCollector: null, assemblyExportedTypeCache);
            if (propTypeRef == null)
            {
                continue;
            }
            propTypeRef = WithNullability(propTypeRef, prop.PropertyType, nullabilityContext.Create(prop).ReadState);

            if (!prop.CanWrite && IsMutableCollectionType(prop.PropertyType))
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"DTO property '{type.FullName}.{prop.Name}' is a get-only mutable collection. Add an init accessor so System.Text.Json replaces the collection during DTO deserialization; otherwise collection values can be merged with initializer defaults.",
                    $"{type.FullName}.{prop.Name}"));
            }

            IReadOnlyList<AtsCallbackParameterInfo>? callbackParameters = null;
            AtsTypeRef? callbackReturnType = null;
            if (isCallback)
            {
                (callbackParameters, callbackReturnType) = ExtractCallbackSignature(prop.PropertyType, assemblyExportedTypeCache);
            }

            var propDocumentation = GetXmlDocumentation(prop);
            var propDescription = propDocumentation?.Summary;
            var isOptional = IsOptionalDtoProperty(prop);

            properties.Add(new AtsDtoPropertyInfo
            {
                Name = prop.Name,
                Type = propTypeRef,
                IsCallback = isCallback,
                CallbackParameters = callbackParameters,
                CallbackReturnType = callbackReturnType,
                IsOptional = isOptional,
                Description = propDescription,
                Documentation = propDocumentation,
                IsObsolete = AttributeDataReader.GetObsoleteData(prop) is not null
            });
        }

        return new AtsDtoTypeInfo
        {
            TypeId = typeId,
            Name = typeName,
            ClrType = type,
            Description = typeDescription,
            Documentation = typeDocumentation,
            Properties = properties,
            IsObsolete = AttributeDataReader.GetObsoleteData(type) is not null
        };
    }

    private static bool IsMutableCollectionType(Type type)
    {
        if (!type.IsGenericType)
        {
            return false;
        }

        var genericTypeDefinition = type.GetGenericTypeDefinition();
        return genericTypeDefinition == typeof(List<>) ||
            genericTypeDefinition == typeof(IList<>) ||
            genericTypeDefinition == typeof(Dictionary<,>) ||
            genericTypeDefinition == typeof(IDictionary<,>);
    }

    private static bool IsOptionalDtoProperty(PropertyInfo property)
    {
        if (property.GetCustomAttribute<RequiredMemberAttribute>() is not null)
        {
            return false;
        }

        return !property.CanWrite ||
            Nullable.GetUnderlyingType(property.PropertyType) is not null ||
            !CanWriteAfterInitialization(property);
    }

    private static void ScanStaticExportedValues(
        Type type,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        List<AtsExportedValueInfo> exportedValues,
        List<AtsDiagnostic> diagnostics)
    {
        var xmlDoc = LoadXmlDocumentation(type.Assembly);

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        {
            var valueAttr = AttributeDataReader.GetAspireValueData(field);
            if (valueAttr is null)
            {
                continue;
            }

            if (!field.IsPublic)
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Skipping [AspireValue] on non-public field '{field.Name}'. Exported values must be public.",
                    $"{type.FullName}.{field.Name}"));
                continue;
            }

            TryCreateExportedValue(
                valueAttr,
                type,
                memberName: field.Name,
                memberType: field.FieldType,
                getValue: () => field.GetValue(null),
                docMemberName: $"F:{type.FullName}.{field.Name}",
                isObsolete: AttributeDataReader.GetObsoleteData(field) is not null,
                assemblyExportedTypeCache,
                xmlDoc,
                exportedValues,
                diagnostics);
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
        {
            var valueAttr = AttributeDataReader.GetAspireValueData(property);
            if (valueAttr is null)
            {
                continue;
            }

            if (property.GetMethod is not { IsStatic: true, IsPublic: true })
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Skipping [AspireValue] on property '{property.Name}'. Exported value properties must have a public static getter.",
                    $"{type.FullName}.{property.Name}"));
                continue;
            }

            if (property.GetIndexParameters().Length != 0)
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Skipping [AspireValue] on indexed property '{property.Name}'. Indexed properties are not supported.",
                    $"{type.FullName}.{property.Name}"));
                continue;
            }

            TryCreateExportedValue(
                valueAttr,
                type,
                memberName: property.Name,
                memberType: property.PropertyType,
                getValue: () => property.GetValue(null),
                docMemberName: $"P:{type.FullName}.{property.Name}",
                isObsolete: AttributeDataReader.GetObsoleteData(property) is not null,
                assemblyExportedTypeCache,
                xmlDoc,
                exportedValues,
                diagnostics);
        }
    }

    private static void TryCreateExportedValue(
        AspireValueData valueAttr,
        Type declaringType,
        string memberName,
        Type memberType,
        Func<object?> getValue,
        string docMemberName,
        bool isObsolete,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        XDocument? xmlDoc,
        List<AtsExportedValueInfo> exportedValues,
        List<AtsDiagnostic> diagnostics)
    {
        try
        {
            var typeRef = CreateTypeRef(memberType, enumCollector: null, assemblyExportedTypeCache);
            if (!IsSupportedExportedValueType(typeRef, assemblyExportedTypeCache))
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Skipping [AspireValue] on '{declaringType.FullName}.{memberName}'. Exported values must serialize to copied shapes. Mutable lists, mutable dictionaries, handles, and DTOs containing them are not supported.",
                    $"{declaringType.FullName}.{memberName}"));
                return;
            }

            var pathSegments = BuildExportedValuePath(declaringType, valueAttr, memberName);
            if (!IsValidExportedValuePath(pathSegments, out var invalidSegment))
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Skipping [AspireValue] on '{declaringType.FullName}.{memberName}'. Exported value path segment '{invalidSegment}' is not a valid guest SDK identifier.",
                    $"{declaringType.FullName}.{memberName}"));
                return;
            }

            exportedValues.Add(new AtsExportedValueInfo
            {
                OwningAssemblyName = declaringType.Assembly.GetName().Name ?? declaringType.Assembly.FullName ?? string.Empty,
                PathSegments = pathSegments,
                Type = typeRef!,
                Value = SerializeExportedValue(getValue(), memberType),
                Description = GetXmlDocSummary(xmlDoc, docMemberName),
                Documentation = GetXmlDocumentation(xmlDoc, docMemberName),
                IsObsolete = isObsolete
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            diagnostics.Add(AtsDiagnostic.Warning(
                $"Skipping [AspireValue] on '{declaringType.FullName}.{memberName}': {ex.Message}",
                $"{declaringType.FullName}.{memberName}"));
        }
    }

    private static bool IsSupportedExportedValueType(
        AtsTypeRef? typeRef,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        HashSet<string>? visitedDtoTypeIds = null)
    {
        if (typeRef is null)
        {
            return false;
        }

        visitedDtoTypeIds ??= new HashSet<string>(StringComparer.Ordinal);

        return typeRef.Category switch
        {
            AtsTypeCategory.Primitive => typeRef.TypeId != AtsConstants.CancellationToken && typeRef.TypeId != AtsConstants.Void,
            AtsTypeCategory.Enum => true,
            AtsTypeCategory.Dto => IsSupportedExportedDtoType(typeRef, assemblyExportedTypeCache, visitedDtoTypeIds),
            AtsTypeCategory.Array => IsSupportedExportedValueType(typeRef.ElementType, assemblyExportedTypeCache, visitedDtoTypeIds),
            AtsTypeCategory.Dict => typeRef.IsReadOnly
                && IsSupportedExportedValueType(typeRef.KeyType, assemblyExportedTypeCache, visitedDtoTypeIds)
                && IsSupportedExportedValueType(typeRef.ValueType, assemblyExportedTypeCache, visitedDtoTypeIds),
            AtsTypeCategory.Union => typeRef.UnionTypes is not null
                && typeRef.UnionTypes.All(type => IsSupportedExportedValueType(type, assemblyExportedTypeCache, visitedDtoTypeIds)),
            _ => false
        };
    }

    private static bool IsSupportedExportedDtoType(
        AtsTypeRef typeRef,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        HashSet<string> visitedDtoTypeIds)
    {
        if (typeRef.ClrType is null)
        {
            return false;
        }

        if (!visitedDtoTypeIds.Add(typeRef.TypeId))
        {
            return true;
        }

        try
        {
            foreach (var property in typeRef.ClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (HasExportIgnoreAttribute(property))
                {
                    continue;
                }

                if (!property.CanRead || property.GetIndexParameters().Length != 0)
                {
                    continue;
                }

                var propertyTypeRef = CreateTypeRef(property.PropertyType, enumCollector: null, assemblyExportedTypeCache);
                if (!IsSupportedExportedValueType(propertyTypeRef, assemblyExportedTypeCache, visitedDtoTypeIds))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            _ = visitedDtoTypeIds.Remove(typeRef.TypeId);
        }
    }

    private static JsonNode? SerializeExportedValue(object? value, Type memberType)
    {
        return JsonSerializer.SerializeToNode(value, memberType, s_exportedValueSerializerOptions);
    }

    private static IReadOnlyList<string> BuildExportedValuePath(Type declaringType, AspireValueData valueAttr, string memberName)
    {
        var pathSegments = new List<string> { valueAttr.CatalogName };
        var nestedSegments = new Stack<string>();

        for (var current = declaringType; current.DeclaringType is not null; current = current.DeclaringType)
        {
            nestedSegments.Push(current.Name);
        }

        while (nestedSegments.Count > 0)
        {
            pathSegments.Add(nestedSegments.Pop());
        }

        pathSegments.Add(valueAttr.Name ?? memberName);
        return pathSegments;
    }

    private static bool IsValidExportedValuePath(IReadOnlyList<string> pathSegments, [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? invalidSegment)
    {
        foreach (var pathSegment in pathSegments)
        {
            if (!IsValidExportedValuePathSegment(pathSegment))
            {
                invalidSegment = pathSegment;
                return false;
            }
        }

        invalidSegment = null;
        return true;
    }

    private static bool IsValidExportedValuePathSegment(string pathSegment)
    {
        if (string.IsNullOrWhiteSpace(pathSegment) || !(IsAsciiLetter(pathSegment[0]) || pathSegment[0] == '_'))
        {
            return false;
        }

        for (var i = 1; i < pathSegment.Length; i++)
        {
            if (!(IsAsciiLetter(pathSegment[i]) || char.IsAsciiDigit(pathSegment[i]) || pathSegment[i] == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiLetter(char value)
    {
        return value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
    }

    private static List<AtsExportedValueInfo> DeduplicateExportedValues(
        IReadOnlyList<AtsExportedValueInfo> exportedValues,
        List<AtsDiagnostic> diagnostics)
    {
        if (exportedValues.Count <= 1)
        {
            return [.. exportedValues];
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var uniqueValues = new List<AtsExportedValueInfo>(exportedValues.Count);

        foreach (var exportedValue in exportedValues)
        {
            var path = string.Join(".", exportedValue.PathSegments);
            if (!seenPaths.Add(path))
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Duplicate exported value path '{path}'. [AspireValue] exports must use unique catalog paths; later entries are ignored.",
                    path));
                continue;
            }

            if (TryFindConflictingExportedValuePath(exportedValue.PathSegments, uniqueValues, out var conflictingPath))
            {
                diagnostics.Add(AtsDiagnostic.Warning(
                    $"Conflicting exported value path '{path}'. Exported value paths cannot be both a leaf value and a parent path. Existing path '{conflictingPath}' is kept and later entries are ignored.",
                    path));
                continue;
            }

            uniqueValues.Add(exportedValue);
        }

        return uniqueValues;
    }

    private static bool TryFindConflictingExportedValuePath(
        IReadOnlyList<string> candidatePathSegments,
        IReadOnlyList<AtsExportedValueInfo> existingValues,
        out string? conflictingPath)
    {
        foreach (var existingValue in existingValues)
        {
            if (PathsConflict(candidatePathSegments, existingValue.PathSegments))
            {
                conflictingPath = string.Join(".", existingValue.PathSegments);
                return true;
            }
        }

        conflictingPath = null;
        return false;
    }

    private static bool PathsConflict(IReadOnlyList<string> leftPathSegments, IReadOnlyList<string> rightPathSegments)
    {
        return IsPrefixPath(leftPathSegments, rightPathSegments) || IsPrefixPath(rightPathSegments, leftPathSegments);
    }

    private static bool IsPrefixPath(IReadOnlyList<string> prefixPathSegments, IReadOnlyList<string> fullPathSegments)
    {
        if (prefixPathSegments.Count >= fullPathSegments.Count)
        {
            return false;
        }

        for (var i = 0; i < prefixPathSegments.Count; i++)
        {
            if (!string.Equals(prefixPathSegments[i], fullPathSegments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Result of creating context type capabilities, including any member-level diagnostics.
    /// </summary>
    public sealed class ContextTypeCapabilitiesResult
    {
        /// <summary>
        /// Gets the list of capabilities discovered for the context type.
        /// </summary>
        public required List<AtsCapabilityInfo> Capabilities { get; init; }

        /// <summary>
        /// Gets the list of diagnostics produced during capability scanning.
        /// </summary>
        public List<AtsDiagnostic> Diagnostics { get; init; } = [];

        /// <summary>
        /// Runtime registry mapping capability IDs to methods.
        /// </summary>
        public Dictionary<string, MethodInfo> Methods { get; init; } = new();

        /// <summary>
        /// Runtime registry mapping capability IDs to properties.
        /// </summary>
        public Dictionary<string, PropertyInfo> Properties { get; init; } = new();
    }

    private static ContextTypeCapabilitiesResult CreateContextTypeCapabilities(
        Type contextType,
        string assemblyName,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        AspireExportData? assemblyExportAttr = null)
    {
        var capabilities = new List<AtsCapabilityInfo>();
        var diagnostics = new List<AtsDiagnostic>();
        var methods = new Dictionary<string, MethodInfo>();
        var properties = new Dictionary<string, PropertyInfo>();

        // Derive the type ID from assembly name and full type name
        var typeName = contextType.Name;
        var fullName = contextType.FullName ?? contextType.Name;
        var contextAssemblyName = contextType.Assembly.GetName().Name ?? assemblyName;
        var typeId = AtsTypeMapping.DeriveTypeId(contextAssemblyName, fullName);

        // Extract the package (namespace) from the full type name for capability IDs
        var lastDot = fullName.LastIndexOf('.');
        var package = lastDot >= 0 ? fullName[..lastDot] : assemblyName;

        var typeExportAttr = assemblyExportAttr ?? GetAspireExportAttribute(contextType);
        var exposeAllProperties = typeExportAttr?.ExposeProperties == true || HasExposePropertiesAttribute(contextType);
        var exposeAllMethods = typeExportAttr?.ExposeMethods == true || HasExposeMethodsAttribute(contextType);
        var nullabilityContext = new NullabilityInfoContext();

        // Scan properties
        foreach (var property in contextType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
        {
            // Skip static properties
            var isStatic = property.GetMethod?.IsStatic ?? property.SetMethod?.IsStatic ?? false;
            if (isStatic)
            {
                continue;
            }

            if (IsInheritedPropertyExportedByBaseType(contextType, property))
            {
                continue;
            }

            // Check for [AspireExportIgnore]
            if (HasExportIgnoreAttribute(property))
            {
                continue;
            }

            // Check if property should be exported
            // ExposeProperties=true exports public only; explicit [AspireExport] can export internal too
            var memberExportAttr = GetAspireExportAttribute(property);
            var isPublic = property.GetMethod?.IsPublic == true;
            if (!ShouldExportMember(isPublic, exposeAllProperties, memberExportAttr))
            {
                continue;
            }

            // Wrap individual property processing in try/catch to capture member-level errors
            // and continue processing other properties
            try
            {
                // Check for [AspireUnion] on property for union types (especially for Dict<string, object> value types)
                var propertyUnionAttr = GetAspireUnionAttribute(property);
                AtsTypeRef? propertyTypeRef;
                string? propertyTypeId;

                // Check if this is a Dictionary<string, object> that needs union value type
                var propType = property.PropertyType;
                var propTypeFullName = propType.FullName ?? propType.Name;
                var propGenericDef = propType.IsGenericType ? propType.GetGenericTypeDefinition().FullName : null;
                var isDictWithObjectValue =
                    (propGenericDef == "System.Collections.Generic.Dictionary`2" ||
                     propGenericDef == "System.Collections.Generic.IDictionary`2") &&
                    propType.GetGenericArguments().Skip(1).FirstOrDefault()?.FullName == "System.Object";

                if (isDictWithObjectValue)
                {
                    // Create dictionary type - use union if [AspireUnion] is present, otherwise use 'any'
                    var keyTypeRef = CreateTypeRef(propType.GetGenericArguments().First(), enumCollector: null, assemblyExportedTypeCache);
                    if (keyTypeRef != null)
                    {
                        var valueTypeRef = propertyUnionAttr != null
                            ? CreateUnionTypeRef(propertyUnionAttr, $"property '{property.Name}'", assemblyExportedTypeCache)
                            : new AtsTypeRef { TypeId = AtsConstants.Any, Category = AtsTypeCategory.Primitive };

                        propertyTypeRef = new AtsTypeRef
                        {
                            TypeId = AtsConstants.DictTypeId(keyTypeRef.TypeId, valueTypeRef.TypeId),
                            Category = AtsTypeCategory.Dict,
                            KeyType = keyTypeRef,
                            ValueType = valueTypeRef,
                            IsReadOnly = false
                        };
                        propertyTypeId = propertyTypeRef.TypeId;
                    }
                    else
                    {
                        continue; // Skip if key type can't be mapped
                    }
                }
                else if (propTypeFullName == "System.Object")
                {
                    // Use union if [AspireUnion] is present, otherwise use 'any'
                        if (propertyUnionAttr != null)
                        {
                            propertyTypeRef = CreateUnionTypeRef(propertyUnionAttr, $"property '{property.Name}'", assemblyExportedTypeCache);
                            propertyTypeId = propertyTypeRef.TypeId;
                    }
                    else
                    {
                        propertyTypeRef = new AtsTypeRef { TypeId = AtsConstants.Any, Category = AtsTypeCategory.Primitive };
                        propertyTypeId = propertyTypeRef.TypeId;
                    }
                    }
                    else
                    {
                        propertyTypeRef = CreateTypeRef(propType, enumCollector: null, assemblyExportedTypeCache);
                        propertyTypeId = MapToAtsTypeId(propType, assemblyExportedTypeCache);
                    }

                if (propertyTypeId is null)
                {
                    // Skip properties with unmapped types
                    continue;
                }
                var propertyNullability = nullabilityContext.Create(property);
                var getterTypeRef = WithNullability(propertyTypeRef!, propType, propertyNullability.ReadState);
                var setterTypeRef = WithNullability(propertyTypeRef!, propType, propertyNullability.WriteState);

                // Create type ref for the context type with full inheritance info
                var contextTypeRef = CreateHandleTypeRef(contextType);

                // Get custom method name from attribute if specified
                var customMethodName = memberExportAttr?.Id;
                var methodNameOverride = memberExportAttr?.MethodName;
                var propertyDocumentation = GetXmlDocumentation(property, memberExportAttr?.Description);
                var propertyDescription = memberExportAttr?.Description ?? propertyDocumentation?.Summary ?? $"Gets the {property.Name} property";
                var isExperimental = AttributeDataReader.HasExperimentalData(property);

                // Generate getter capability if property is readable
                // Naming: {TypeName}.{propertyName} (camelCase, no "get" prefix)
                if (property.CanRead)
                {
                    var camelCaseName = ToCamelCase(property.Name);
                    var getterMethodName = methodNameOverride ?? camelCaseName;
                    var getMethodName = customMethodName ?? $"{typeName}.{getterMethodName}";
                    var getCapabilityId = $"{package}/{getMethodName}";

                    capabilities.Add(new AtsCapabilityInfo
                    {
                        CapabilityId = getCapabilityId,
                        MethodName = getterMethodName,
                        OwningTypeName = typeName,
                        Description = propertyDescription,
                        Documentation = propertyDocumentation,
                        IsExperimental = isExperimental,
                        Parameters = [
                            new AtsParameterInfo
                            {
                                Name = "context",
                                Type = contextTypeRef,
                                IsOptional = false,
                                IsNullable = false,
                                IsCallback = false,
                                DefaultValue = null
                            }
                        ],
                        ReturnType = getterTypeRef,
                        TargetTypeId = typeId,
                        TargetType = contextTypeRef,
                        TargetParameterName = "context",
                        ReturnsBuilder = false,
                        CapabilityKind = AtsCapabilityKind.PropertyGetter,
                        SourceLocation = $"{fullName}.{property.Name}",
                        RunSyncOnBackgroundThread = false
                    });

                    // Register property for runtime dispatch
                    properties[getCapabilityId] = property;
                }

                // Generate setter capability if property is writable
                // Naming: {TypeName}.set{PropertyName} (keep "set" prefix, PascalCase property name)
                if (CanWriteAfterInitialization(property))
                {
                    var setterMethodNameSuffix = methodNameOverride is { Length: > 0 }
                        ? char.ToUpperInvariant(methodNameOverride[0]) + methodNameOverride[1..]
                        : property.Name;
                    var setMethodName = $"set{setterMethodNameSuffix}";
                    var setCapabilityId = $"{package}/{typeName}.{setMethodName}";

                    capabilities.Add(new AtsCapabilityInfo
                    {
                        CapabilityId = setCapabilityId,
                        MethodName = setMethodName,
                        OwningTypeName = typeName,
                        Description = $"Sets the {property.Name} property",
                        Documentation = propertyDocumentation,
                        IsExperimental = isExperimental,
                        Parameters = [
                            new AtsParameterInfo
                            {
                                Name = "context",
                                Type = contextTypeRef,
                                IsOptional = false,
                                IsNullable = false,
                                IsCallback = false,
                                DefaultValue = null
                            },
                            new AtsParameterInfo
                            {
                                Name = "value",
                                Type = setterTypeRef,
                                IsOptional = false,
                                IsNullable = false,
                                IsCallback = false,
                                Documentation = propertyDocumentation,
                                DefaultValue = null
                            }
                        ],
                        ReturnType = contextTypeRef,
                        TargetTypeId = typeId,
                        TargetType = contextTypeRef,
                        TargetParameterName = "context",
                        ReturnsBuilder = false,
                        CapabilityKind = AtsCapabilityKind.PropertySetter,
                        SourceLocation = $"{fullName}.{property.Name}",
                        RunSyncOnBackgroundThread = false
                    });

                    // Register property for runtime dispatch
                    properties[setCapabilityId] = property;
                }
            }
            catch (InvalidOperationException ex)
            {
                // Property-level error - record diagnostic and continue with other properties
                diagnostics.Add(AtsDiagnostic.Error(ex.Message, $"{fullName}.{property.Name}"));
            }
        }

        // Scan instance methods (either via ExposeMethods=true or member-level [AspireExport])
        // Create context type ref once for all methods with full inheritance info
        var instanceContextTypeRef = CreateHandleTypeRef(contextType);

        foreach (var method in contextType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
        {
            // Skip static methods
            if (method.IsStatic)
            {
                continue;
            }

            // Skip property accessors and special runtime methods
            // IsSpecialName catches property accessors (get_/set_), operators, etc.
            if (method.IsSpecialName ||
                method.Name == "GetType" || method.Name == "ToString" ||
                method.Name == "Equals" || method.Name == "GetHashCode")
            {
                continue;
            }

            // Skip generic method definitions (methods with type parameters like Subscribe<T>)
            // These can't be expressed in ATS since generic types are not supported
            if (method.IsGenericMethod)
            {
                continue;
            }

            // Check for [AspireExportIgnore]
            if (HasExportIgnoreAttribute(method))
            {
                continue;
            }

            // Check if method should be exported
            // ExposeMethods=true exports public only; explicit [AspireExport] can export internal too
            var memberExportAttr = GetAspireExportAttribute(method);
            var effectiveRunSyncOnBackgroundThread = (memberExportAttr?.RunSyncOnBackgroundThread ?? false) ||
                (typeExportAttr?.RunSyncOnBackgroundThread ?? false);
            if (!ShouldExportMember(method.IsPublic, exposeAllMethods, memberExportAttr))
            {
                continue;
            }

            // Wrap individual method processing in try/catch to capture member-level errors
            try
            {
                // Get custom method name from attribute if specified
                var customMethodName = memberExportAttr?.Id;
                var methodNameOverride = memberExportAttr?.MethodName;

                // Generate method capability
                // If explicit [AspireExport("id")] with custom Id, use that directly (like static exports)
                // If auto-exposed via ExposeMethods=true, use TypeName.methodName pattern to avoid collisions
                string methodCapabilityName;
                string methodCapabilityId;

                if (customMethodName != null)
                {
                    // Explicit export - use the custom Id directly
                    methodCapabilityName = customMethodName;
                    methodCapabilityId = $"{package}/{customMethodName}";
                }
                else if (exposeAllMethods)
                {
                    // Auto-exposed via ExposeMethods=true - use TypeName.methodName pattern to avoid collisions
                    var camelCaseMethodName = ToCamelCase(method.Name);
                    methodCapabilityName = $"{typeName}.{camelCaseMethodName}";
                    methodCapabilityId = $"{package}/{methodCapabilityName}";
                }
                else
                {
                    // Explicit [AspireExport] without Id - use plain methodName like static exports
                    var camelCaseMethodName = ToCamelCase(method.Name);
                    methodCapabilityName = camelCaseMethodName;
                    methodCapabilityId = $"{package}/{camelCaseMethodName}";
                }

                // Build parameters (first parameter is the context/instance)
                var paramInfos = new List<AtsParameterInfo>
                {
                    new AtsParameterInfo
                    {
                        Name = "context",
                        Type = instanceContextTypeRef,
                        IsOptional = false,
                        IsNullable = false,
                        IsCallback = false,
                        DefaultValue = null
                    }
                };

                // The method documentation contains all <param> entries, so load it once and
                // project each parameter's documentation from the shared parsed member element.
                var methodDocumentation = GetXmlDocumentation(method, memberExportAttr?.Description);
                var description = memberExportAttr?.Description ?? methodDocumentation?.Summary ?? $"Invokes the {method.Name} method";
                var paramIndex = 0;
                var hasUnmappedRequiredParam = false;
                foreach (var param in method.GetParameters())
                {
                    var paramInfo = CreateParameterInfo(param, paramIndex, assemblyExportedTypeCache, GetParameterDocumentation(methodDocumentation, param.Name));
                    if (paramInfo is null)
                    {
                        // Parameter type couldn't be mapped - skip if required
                        if (!param.IsOptional)
                        {
                            hasUnmappedRequiredParam = true;
                            break;
                        }
                        // Skip optional parameters with unmapped types
                        continue;
                    }
                    paramInfos.Add(paramInfo);
                    paramIndex++;
                }

                // Skip capability if a required parameter couldn't be mapped
                if (hasUnmappedRequiredParam)
                {
                    continue;
                }

                // Get return type
                var returnTypeRef = CreateReturnTypeRef(method, assemblyExportedTypeCache);

                var obsoleteData = AttributeDataReader.GetObsoleteData(method);
                var isExperimental = AttributeDataReader.HasExperimentalData(method);

                // Get simple method name (without type prefix)
                var simpleMethodName = methodNameOverride ?? customMethodName ?? ToCamelCase(method.Name);

                capabilities.Add(new AtsCapabilityInfo
                {
                    CapabilityId = methodCapabilityId,
                    MethodName = simpleMethodName,
                    OwningTypeName = typeName,
                    Description = description,
                    Documentation = methodDocumentation,
                    IsExperimental = isExperimental,
                    IsObsolete = obsoleteData is not null,
                    ObsoleteMessage = obsoleteData?.Message,
                    Parameters = paramInfos,
                    ReturnType = returnTypeRef ?? CreateVoidTypeRef(),
                    TargetTypeId = typeId,
                    TargetType = instanceContextTypeRef,
                    TargetParameterName = "context",
                    ReturnsBuilder = false,
                    CapabilityKind = AtsCapabilityKind.InstanceMethod,
                    SourceLocation = $"{contextType.FullName}.{method.Name}",
                    RunSyncOnBackgroundThread = effectiveRunSyncOnBackgroundThread
                });

                // Register method for runtime dispatch
                methods[methodCapabilityId] = method;
            }
            catch (InvalidOperationException ex)
            {
                // Method-level error - record diagnostic and continue with other methods
                diagnostics.Add(AtsDiagnostic.Error(ex.Message, $"{contextType.FullName}.{method.Name}"));
            }
        }

        return new ContextTypeCapabilitiesResult
        {
            Capabilities = capabilities,
            Diagnostics = diagnostics,
            Methods = methods,
            Properties = properties
        };
    }

    private static bool IsInheritedPropertyExportedByBaseType(Type contextType, PropertyInfo property)
    {
        var declaringType = property.DeclaringType;
        if (declaringType is null || declaringType == contextType)
        {
            return false;
        }

        var memberExportAttr = GetAspireExportAttribute(property);
        var isPublic = property.GetMethod?.IsPublic == true;

        for (var baseType = contextType.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (!declaringType.IsAssignableFrom(baseType))
            {
                continue;
            }

            var exposeAllProperties = HasExposePropertiesAttribute(baseType);
            var baseTypeScansMembers =
                exposeAllProperties ||
                HasExposeMethodsAttribute(baseType) ||
                GetAspireExportAttribute(baseType) is not null;
            if (baseTypeScansMembers && ShouldExportMember(isPublic, exposeAllProperties, memberExportAttr))
            {
                return true;
            }
        }

        return false;
    }

    private static AtsCapabilityInfo? CreateCapabilityInfo(
        MethodInfo method,
        AspireExportData exportAttr,
        string assemblyName,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        out AtsDiagnostic? diagnostic)
    {
        diagnostic = null;
        var methodLocation = $"{method.DeclaringType?.FullName ?? method.DeclaringType?.Name ?? "Unknown"}.{method.Name}";

        // Get method name from attribute, falling back to the camelCase of the method name
        var rawId = exportAttr.Id;
        string methodNameFromAttr;
        if (rawId is not null)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                diagnostic = AtsDiagnostic.Warning(
                    $"[AspireExport] attribute on '{methodLocation}' has an empty method name argument",
                    methodLocation);
                return null;
            }
            methodNameFromAttr = rawId;
        }
        else
        {
            methodNameFromAttr = ToCamelCase(method.Name);
        }

        // Get named arguments
        var methodNameOverride = exportAttr.MethodName;
        var obsoleteData = AttributeDataReader.GetObsoleteData(method);
        var isExperimental = AttributeDataReader.HasExperimentalData(method);

        var methodName = methodNameOverride ?? methodNameFromAttr;
        // New format: {AssemblyName}/{methodName}
        var capabilityId = $"{assemblyName}/{methodNameFromAttr}";

        var parameters = method.GetParameters().ToList();

        string? extendsTypeId = null;
        AtsTypeRef? extendsTypeRef = null;
        string? targetParameterName = null;
        if (parameters.Count > 0)
        {
            var firstParam = parameters[0];
            var firstParamType = firstParam.ParameterType;

            // Check if this is IResourceBuilder<T> where T is an unresolved generic parameter
            if (IsUnresolvedGenericResourceBuilder(firstParamType))
            {
                // Skip - can't generate concrete builders for unresolved generic type parameters
                // This is expected, not a warning
                return null;
            }

            extendsTypeRef = CreateTypeRef(firstParamType, enumCollector: null, assemblyExportedTypeCache);
            var firstParamTypeId = extendsTypeRef?.TypeId ?? MapToAtsTypeId(firstParamType, assemblyExportedTypeCache);
            if (firstParamTypeId != null)
            {
                extendsTypeId = firstParamTypeId;
                // Capture the parameter name for code generation (e.g., "builder", "resource")
                targetParameterName = firstParam.Name;
            }
        }

        // Build parameters (skip first if it's a handle type)
        var paramInfos = new List<AtsParameterInfo>();
        var skipFirst = extendsTypeId != null;
        var paramList = skipFirst ? parameters.Skip(1) : parameters;

        var methodDocumentation = GetXmlDocumentation(method, exportAttr.Description);
        var description = exportAttr.Description ?? methodDocumentation?.Summary;
        var paramIndex = 0;
        foreach (var param in paramList)
        {
            var parameterDocumentation = GetParameterDocumentation(methodDocumentation, param.Name);
            var paramInfo = CreateParameterInfo(param, paramIndex, assemblyExportedTypeCache, parameterDocumentation);
            if (paramInfo is null)
            {
                // Parameter type couldn't be mapped - skip if required
                if (!param.IsOptional)
                {
                    // Required parameter with unmapped type - skip this capability
                    diagnostic = AtsDiagnostic.Warning(
                        $"Capability '{capabilityId}' skipped: parameter '{param.Name}' has unmapped type '{param.ParameterType.FullName}'",
                        methodLocation);
                    return null;
                }
                // Skip optional parameters with unmapped types
                continue;
            }
            paramInfos.Add(paramInfo);
            paramIndex++;
        }

        // Get return type
        var returnTypeRef = CreateReturnTypeRef(method, assemblyExportedTypeCache);
        var returnTypeId = MapToAtsTypeId(method.ReturnType, assemblyExportedTypeCache);

        // Only set ReturnsBuilder if the return type is actually a resource builder type
        var returnsBuilder = returnTypeId != null && IsResourceBuilderType(method.ReturnType);

        var capability = new AtsCapabilityInfo
        {
            CapabilityId = capabilityId,
            MethodName = methodName,
            Description = description,
            Documentation = methodDocumentation,
            IsExperimental = isExperimental,
            IsObsolete = obsoleteData is not null,
            ObsoleteMessage = obsoleteData?.Message,
            Parameters = paramInfos,
            ReturnType = returnTypeRef ?? CreateVoidTypeRef(),
            TargetTypeId = extendsTypeId,
            TargetType = extendsTypeRef,
            TargetParameterName = targetParameterName,
            ReturnsBuilder = returnsBuilder,
            SourceLocation = methodLocation,
            RunSyncOnBackgroundThread = exportAttr.RunSyncOnBackgroundThread ||
                (method.DeclaringType is not null && (GetAspireExportAttribute(method.DeclaringType)?.RunSyncOnBackgroundThread ?? false))
        };

        SetCapabilityExcludedTargetTypesIfSupported(
            capability,
            GetExportExcludedTargetTypesIfSupported(exportAttr));

        return capability;
    }

    internal static IReadOnlyList<Type> GetExportExcludedTargetTypesIfSupported(object exportData)
    {
        return GetExcludedTargetTypesIfSupported(
            exportData,
            nameof(AspireExportData.ExcludeTargetTypes));
    }

    internal static IReadOnlyList<Type> GetCapabilityExcludedTargetTypesIfSupported(object capability)
    {
        return GetExcludedTargetTypesIfSupported(
            capability,
            nameof(AtsCapabilityInfo.ExcludedTargetTypes));
    }

    internal static void SetCapabilityExcludedTargetTypesIfSupported(
        object capability,
        IReadOnlyList<Type> excludedTargetTypes)
    {
        var property = GetOptionalExcludedTargetTypesProperty(
            capability,
            nameof(AtsCapabilityInfo.ExcludedTargetTypes));

        if (property is null)
        {
            return;
        }

        if (property.SetMethod is not { IsPublic: true })
        {
            throw new MissingMemberException(
                $"The runtime property '{capability.GetType().FullName}.{property.Name}' does not have a public setter.");
        }

        property.SetValue(capability, excludedTargetTypes);
    }

    private static IReadOnlyList<Type> GetExcludedTargetTypesIfSupported(
        object instance,
        string propertyName)
    {
        var property = GetOptionalExcludedTargetTypesProperty(instance, propertyName);
        if (property is null)
        {
            return [];
        }

        if (property.GetMethod is not { IsPublic: true } ||
            property.GetValue(instance) is not IReadOnlyList<Type> excludedTargetTypes)
        {
            throw new MissingMemberException(
                $"The runtime property '{instance.GetType().FullName}.{property.Name}' does not have the expected public getter.");
        }

        return excludedTargetTypes;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The installed CLI roots the force-shared contract when this property exists.")]
    private static PropertyInfo? GetOptionalExcludedTargetTypesProperty(
        object instance,
        string propertyName)
    {
        // Aspire.TypeSystem is force-shared from the installed CLI. A newer RemoteHost can therefore
        // run against an older contract with the same assembly identity but without these additive
        // properties. Probe by name so target exclusions are skipped instead of failing the scan.
        var property = instance.GetType().GetProperty(propertyName);
        if (property is not null && property.PropertyType != typeof(IReadOnlyList<Type>))
        {
            throw new MissingMemberException(
                $"The runtime property '{instance.GetType().FullName}.{property.Name}' does not have the expected type.");
        }

        return property;
    }

    private static AtsParameterInfo? CreateParameterInfo(
        ParameterInfo param,
        int paramIndex,
        AssemblyExportedTypeCache assemblyExportedTypeCache,
        AtsDocumentationInfo? documentation = null)
    {
        var paramType = param.ParameterType;
        var paramName = string.IsNullOrEmpty(param.Name) ? $"arg{paramIndex}" : param.Name;

        // Check for [AspireUnion] attribute on the parameter
        var unionAttr = GetAspireUnionAttribute(param);
        if (unionAttr != null)
        {
            // Create union type from attribute
            var unionTypeRef = CreateUnionTypeRef(unionAttr, $"parameter '{paramName}'", assemblyExportedTypeCache);
            return new AtsParameterInfo
            {
                Name = paramName,
                Type = unionTypeRef,
                IsOptional = param.IsOptional,
                IsNullable = false,
                IsCallback = false,
                Documentation = documentation,
                DefaultValue = param.HasDefaultValue ? param.DefaultValue : null
            };
        }

        // Check if this is a delegate type (callbacks are inferred from delegate types)
        var isCallback = typeof(Delegate).IsAssignableFrom(paramType);

        // Create type reference
        var typeRef = CreateTypeRef(paramType, enumCollector: null, assemblyExportedTypeCache);

        // Map the type - return null if unmapped (unless it's a callback)
        var atsTypeId = MapToAtsTypeId(paramType, assemblyExportedTypeCache);
        if (atsTypeId is null && !isCallback)
        {
            // Can't map this parameter type - skip it
            return null;
        }

        // Extract callback signature if this is a callback parameter
        IReadOnlyList<AtsCallbackParameterInfo>? callbackParameters = null;
        AtsTypeRef? callbackReturnType = null;

        if (isCallback)
        {
            (callbackParameters, callbackReturnType) = ExtractCallbackSignature(paramType, assemblyExportedTypeCache);
        }

        // Check if nullable (Nullable<T>)
        var isNullable = Nullable.GetUnderlyingType(paramType) != null;

        // For callbacks, create a callback type ref
        var finalTypeRef = isCallback
            ? new AtsTypeRef { TypeId = "callback", Category = AtsTypeCategory.Callback }
            : typeRef;

        return new AtsParameterInfo
        {
            Name = paramName,
            Type = finalTypeRef,
            IsOptional = param.IsOptional,
            IsNullable = isNullable,
            IsCallback = isCallback,
            CallbackParameters = callbackParameters,
            CallbackReturnType = callbackReturnType,
            Documentation = documentation,
            DefaultValue = param.HasDefaultValue ? param.DefaultValue : null
        };
    }

    /// <summary>
    /// Extracts the callback signature (parameters and return type) from a delegate type.
    /// </summary>
    private static (IReadOnlyList<AtsCallbackParameterInfo>? Parameters, AtsTypeRef? ReturnType) ExtractCallbackSignature(
        Type delegateType,
        AssemblyExportedTypeCache assemblyExportedTypeCache)
    {
        // Find the Invoke method on the delegate type
        var invokeMethod = delegateType.GetMethod("Invoke");
        if (invokeMethod is null)
        {
            // Fallback for well-known delegate types when Invoke method isn't available
            // (e.g., when loading from reference assemblies without full type definitions)
            return ExtractWellKnownDelegateSignature(delegateType, assemblyExportedTypeCache);
        }

        // Extract parameters
        var parameters = new List<AtsCallbackParameterInfo>();
        var invokeDocumentation = GetXmlDocumentation(invokeMethod);
        foreach (var param in invokeMethod.GetParameters())
        {
            var paramType = param.ParameterType;
            var paramTypeRef = CreateTypeRef(paramType, enumCollector: null, assemblyExportedTypeCache);
            if (paramTypeRef != null)
            {
                parameters.Add(new AtsCallbackParameterInfo
                {
                    Name = param.Name ?? $"arg{param.Position}",
                    Type = paramTypeRef,
                    Documentation = GetParameterDocumentation(invokeDocumentation, param.Name)
                });
            }
        }

        // Extract return type
        var returnType = invokeMethod.ReturnType;
        AtsTypeRef? returnTypeRef;

        if (returnType == typeof(void))
        {
            returnTypeRef = new AtsTypeRef { TypeId = AtsConstants.Void, Category = AtsTypeCategory.Primitive };
        }
        else if (returnType == typeof(Task))
        {
            returnTypeRef = new AtsTypeRef { TypeId = AtsConstants.Void, Category = AtsTypeCategory.Primitive };
        }
        else if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            // Task<T> - get the inner type
            var innerType = returnType.GetGenericArguments().FirstOrDefault();
            returnTypeRef = innerType is not null
                ? CreateTypeRef(innerType, enumCollector: null, assemblyExportedTypeCache)
                    ?? new AtsTypeRef { TypeId = AtsConstants.Void, Category = AtsTypeCategory.Primitive }
                : new AtsTypeRef { TypeId = AtsConstants.Void, Category = AtsTypeCategory.Primitive };
        }
        else
        {
            returnTypeRef = CreateTypeRef(returnType, enumCollector: null, assemblyExportedTypeCache)
                    ?? new AtsTypeRef { TypeId = AtsConstants.Void, Category = AtsTypeCategory.Primitive }
                ;
        }

        return (parameters, returnTypeRef);
    }

    /// <summary>
    /// Extracts signature from well-known delegate types based on their generic type definition.
    /// Used as fallback when the Invoke method isn't available from metadata.
    /// </summary>
    private static (IReadOnlyList<AtsCallbackParameterInfo>? Parameters, AtsTypeRef? ReturnType) ExtractWellKnownDelegateSignature(
        Type delegateType,
        AssemblyExportedTypeCache assemblyExportedTypeCache)
    {
        if (!delegateType.IsGenericType)
        {
            return (null, null);
        }

        var genericDef = delegateType.GetGenericTypeDefinition();
        var genericDefFullName = genericDef.FullName ?? "";
        var genericArgs = delegateType.GetGenericArguments().ToList();
        if (genericArgs.Count == 0)
        {
            return (null, null);
        }

        var voidTypeRef = new AtsTypeRef { TypeId = AtsConstants.Void, Category = AtsTypeCategory.Primitive };

        // Action<T>, Action<T1, T2>, etc. - all params are inputs, void return
        if (genericDefFullName.StartsWith("System.Action`", StringComparison.Ordinal))
        {
            var parameters = new List<AtsCallbackParameterInfo>();
            for (var i = 0; i < genericArgs.Count; i++)
            {
                var paramType = genericArgs[i];
                var paramTypeRef = CreateTypeRef(paramType, enumCollector: null, assemblyExportedTypeCache);
                if (paramTypeRef != null)
                {
                    parameters.Add(new AtsCallbackParameterInfo
                    {
                        Name = $"arg{i}",
                        Type = paramTypeRef
                    });
                }
            }
            return (parameters, voidTypeRef);
        }

        // Func<TResult>, Func<T, TResult>, Func<T1, T2, TResult>, etc.
        // Last generic arg is return type, rest are parameters
        if (genericDefFullName.StartsWith("System.Func`", StringComparison.Ordinal))
        {
            var parameters = new List<AtsCallbackParameterInfo>();
            for (var i = 0; i < genericArgs.Count - 1; i++)
            {
                var paramType = genericArgs[i];
                var paramTypeRef = CreateTypeRef(paramType, enumCollector: null, assemblyExportedTypeCache);
                if (paramTypeRef != null)
                {
                    parameters.Add(new AtsCallbackParameterInfo
                    {
                        Name = $"arg{i}",
                        Type = paramTypeRef
                    });
                }
            }

            var funcReturnType = genericArgs[^1];
            AtsTypeRef returnTypeRef;

            if (funcReturnType == typeof(void))
            {
                returnTypeRef = voidTypeRef;
            }
            else if (funcReturnType == typeof(Task))
            {
                returnTypeRef = voidTypeRef;
            }
            else if (funcReturnType.IsGenericType && funcReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                // Task<T> - get the inner type
                var innerType = funcReturnType.GetGenericArguments().FirstOrDefault();
                returnTypeRef = innerType is not null
                    ? CreateTypeRef(innerType, enumCollector: null, assemblyExportedTypeCache) ?? voidTypeRef
                    : voidTypeRef;
            }
            else
            {
                returnTypeRef = CreateTypeRef(funcReturnType, enumCollector: null, assemblyExportedTypeCache) ?? voidTypeRef;
            }

            return (parameters, returnTypeRef);
        }

        return (null, null);
    }

    /// <summary>
    /// Maps a CLR type to an ATS type ID.
    /// All type mapping logic is centralized here.
    /// </summary>
    public static string? MapToAtsTypeId(Type type) => MapToAtsTypeId(type, assemblyExportedTypeCache: null);

    private static string? MapToAtsTypeId(Type type, AssemblyExportedTypeCache? assemblyExportedTypeCache)
    {
        // Handle void
        if (type == typeof(void))
        {
            return null;
        }

        // Handle Task (async void)
        if (type == typeof(Task))
        {
            return null;
        }

        // Handle ValueTask (async void)
        if (type == typeof(ValueTask))
        {
            return null;
        }

        // Handle Task<T> - extract T
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var genericArgs = type.GetGenericArguments();
            if (genericArgs.Length > 0)
            {
                return MapToAtsTypeId(genericArgs[0], assemblyExportedTypeCache);
            }
        }

        // Handle ValueTask<T> - extract T
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            var genericArgs = type.GetGenericArguments();
            if (genericArgs.Length > 0)
            {
                return MapToAtsTypeId(genericArgs[0], assemblyExportedTypeCache);
            }
        }

        // Handle primitives using FrozenSet lookup
        if (AtsConstants.IsPrimitiveType(type))
        {
            return GetPrimitiveTypeId(type);
        }

        // Handle object type - maps to 'any' in TypeScript
        if (type == typeof(object))
        {
            return AtsConstants.Any;
        }

        if (type == typeof(IDictionary))
        {
            return AtsConstants.DictTypeId(AtsConstants.String, AtsConstants.Any);
        }

        if (type == typeof(IList))
        {
            return AtsConstants.ListTypeId(AtsConstants.Any);
        }

        // Handle enum types
        if (type.IsEnum)
        {
            return AtsConstants.EnumTypeId(type.FullName ?? type.Name);
        }

        // Handle Nullable<T> - unwrap
        var underlyingType = Nullable.GetUnderlyingType(type);
        if (underlyingType != null)
        {
            return MapToAtsTypeId(underlyingType, assemblyExportedTypeCache);
        }

        // Handle Dictionary<K,V> - mutable dictionary
        if (type.IsGenericType)
        {
            var genericDef = type.GetGenericTypeDefinition();
            var genericArgs = type.GetGenericArguments();

            if (genericDef == typeof(Dictionary<,>) || genericDef == typeof(IDictionary<,>))
            {
                if (genericArgs.Length == 2)
                {
                    var keyTypeName = genericArgs[0].Name;
                    var valueTypeName = genericArgs[1].Name;
                    return AtsConstants.DictTypeId(keyTypeName, valueTypeName);
                }
            }

            // Handle IReadOnlyDictionary<K,V> - immutable (serialized copy)
            if (genericDef == typeof(IReadOnlyDictionary<,>))
            {
                return "object"; // Serialized as JSON object copy
            }

            // Handle List<T> - mutable list
            if (genericDef == typeof(List<>) || genericDef == typeof(IList<>))
            {
                if (genericArgs.Length == 1)
                {
                    var elementTypeName = genericArgs[0].Name;
                    return AtsConstants.ListTypeId(elementTypeName);
                }
            }

            // Handle IReadOnlyList<T>, IReadOnlyCollection<T>, IEnumerable<T> - immutable (array)
            if (genericDef == typeof(IReadOnlyList<>) || genericDef == typeof(IReadOnlyCollection<>) || genericDef == typeof(IEnumerable<>))
            {
                if (genericArgs.Length == 1)
                {
                    var elementTypeId = MapToAtsTypeId(genericArgs[0], assemblyExportedTypeCache);
                    return elementTypeId != null ? $"{elementTypeId}[]" : null;
                }
            }

            // Handle IResourceBuilder<T>
            if (IsResourceBuilderType(genericDef))
            {
                if (genericArgs.Length > 0)
                {
                    var resourceType = genericArgs[0];

                    // If T is a generic parameter, use its constraint type
                    if (resourceType.IsGenericParameter)
                    {
                        var constraints = resourceType.GetGenericParameterConstraints();
                        if (constraints.Length > 0)
                        {
                            return AtsTypeMapping.DeriveTypeId(constraints[0]);
                        }
                    }

                    return AtsTypeMapping.DeriveTypeId(resourceType);
                }
            }
        }

        // Handle arrays - return as typed array (serialized copy)
        if (type.IsArray)
        {
            var elementType = type.GetElementType();
            if (elementType != null)
            {
                var elementTypeId = MapToAtsTypeId(elementType, assemblyExportedTypeCache);
                return elementTypeId != null ? $"{elementTypeId}[]" : null;
            }
            return null;
        }

        // Check for [AspireDto] attribute
        if (HasAspireDtoAttribute(type))
        {
            return AtsTypeMapping.DeriveTypeId(type);
        }

        // Check for type-level or assembly-level [AspireExport] attributes
        if (GetAspireExportAttribute(type) != null || IsAssemblyExportedType(type, assemblyExportedTypeCache))
        {
            return AtsTypeMapping.DeriveTypeId(type);
        }

        // No mapping found - return null to indicate unmapped type
        return null;
    }

    /// <summary>
    /// Gets the ATS type ID for a primitive CLR type.
    /// </summary>
    private static string? GetPrimitiveTypeId(Type type)
    {
        if (type == typeof(string))
        {
            return AtsConstants.String;
        }
        if (type == typeof(char))
        {
            return AtsConstants.Char;
        }
        if (type == typeof(bool))
        {
            return AtsConstants.Boolean;
        }

        // All numeric types map to "number"
        if (type == typeof(int) || type == typeof(long) || type == typeof(double) ||
            type == typeof(float) || type == typeof(short) || type == typeof(byte) ||
            type == typeof(decimal) || type == typeof(ushort) || type == typeof(uint) ||
            type == typeof(ulong) || type == typeof(sbyte))
        {
            return AtsConstants.Number;
        }

        // Date/time types
        if (type == typeof(DateTime))
        {
            return AtsConstants.DateTime;
        }
        if (type == typeof(DateTimeOffset))
        {
            return AtsConstants.DateTimeOffset;
        }
        if (type == typeof(DateOnly))
        {
            return AtsConstants.DateOnly;
        }
        if (type == typeof(TimeOnly))
        {
            return AtsConstants.TimeOnly;
        }
        if (type == typeof(TimeSpan))
        {
            return AtsConstants.TimeSpan;
        }

        // Other scalar types
        if (type == typeof(Guid))
        {
            return AtsConstants.Guid;
        }
        if (type == typeof(Uri))
        {
            return AtsConstants.Uri;
        }
        if (type == typeof(CancellationToken))
        {
            return AtsConstants.CancellationToken;
        }

        return null;
    }

    private static bool CanWriteAfterInitialization(PropertyInfo property)
    {
        return property.CanWrite &&
            property.SetMethod?.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)) != true;
    }

    /// <summary>
    /// Checks if a type is IResourceBuilder&lt;T&gt;.
    /// </summary>
    private static bool IsResourceBuilderType(Type type)
    {
        return HostingTypeHelpers.IsResourceBuilderType(type);
    }

    /// <summary>
    /// Creates an AtsTypeRef from a CLR type with full type metadata.
    /// </summary>
    public static AtsTypeRef? CreateTypeRef(Type? type) =>
        CreateTypeRef(type, enumCollector: null, assemblyExportedTypeCache: null);

    /// <summary>
    /// Creates an AtsTypeRef for void return type.
    /// </summary>
    private static AtsTypeRef CreateVoidTypeRef() => new AtsTypeRef
    {
        TypeId = AtsConstants.Void,
        Category = AtsTypeCategory.Primitive
    };

    private static AtsTypeRef? CreateReturnTypeRef(MethodInfo method, AssemblyExportedTypeCache assemblyExportedTypeCache)
    {
        var typeRef = CreateTypeRef(method.ReturnType, enumCollector: null, assemblyExportedTypeCache);
        if (typeRef is null)
        {
            return null;
        }

        var nullability = new NullabilityInfoContext().Create(method.ReturnParameter);
        // CreateTypeRef unwraps async results. Read the matching T annotation, not the Task's
        // nullability: Task<string?> is non-nullable, but its serialized result can be null.
        while (nullability.Type.IsGenericType &&
            (nullability.Type.GetGenericTypeDefinition() == typeof(Task<>) ||
             nullability.Type.GetGenericTypeDefinition() == typeof(ValueTask<>)))
        {
            nullability = nullability.GenericTypeArguments[0];
        }

        return WithNullability(typeRef, nullability.Type, nullability.ReadState);
    }

    private static AtsTypeRef WithNullability(AtsTypeRef typeRef, Type declaredType, NullabilityState nullabilityState)
    {
        var isNullable = nullabilityState == NullabilityState.Nullable ||
            Nullable.GetUnderlyingType(declaredType) is not null;
        if (!isNullable)
        {
            return typeRef;
        }

        return new AtsTypeRef
        {
            TypeId = typeRef.TypeId,
            ClrType = typeRef.ClrType,
            Category = typeRef.Category,
            IsInterface = typeRef.IsInterface,
            IsNullable = true,
            ElementType = typeRef.ElementType,
            KeyType = typeRef.KeyType,
            ValueType = typeRef.ValueType,
            IsReadOnly = typeRef.IsReadOnly,
            UnionTypes = typeRef.UnionTypes,
            ImplementedInterfaces = typeRef.ImplementedInterfaces,
            BaseType = typeRef.BaseType
        };
    }

    /// <summary>
    /// Creates an AtsTypeRef from a CLR type, optionally collecting enum types.
    /// </summary>
    private static AtsTypeRef? CreateTypeRef(
        Type? type,
        EnumCollector? enumCollector,
        AssemblyExportedTypeCache? assemblyExportedTypeCache)
    {
        if (type == null)
        {
            return null;
        }

        // Handle void - no type ref
        if (type == typeof(void))
        {
            return null;
        }

        // Handle Task (async void) - no type ref
        if (type == typeof(Task))
        {
            return null;
        }

        // Handle ValueTask (async void) - no type ref
        if (type == typeof(ValueTask))
        {
            return null;
        }

        // Handle Task<T> - unwrap to inner type
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var genericArgs = type.GetGenericArguments();
            if (genericArgs.Length > 0)
            {
                return CreateTypeRef(genericArgs[0], enumCollector, assemblyExportedTypeCache);
            }
            return null;
        }

        // Handle ValueTask<T> - unwrap to inner type
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            var genericArgs = type.GetGenericArguments();
            if (genericArgs.Length > 0)
            {
                return CreateTypeRef(genericArgs[0], enumCollector, assemblyExportedTypeCache);
            }
            return null;
        }

        // Handle Nullable<T> - unwrap to inner type
        var underlyingType = Nullable.GetUnderlyingType(type);
        if (underlyingType != null)
        {
            var typeRef = CreateTypeRef(underlyingType, enumCollector, assemblyExportedTypeCache);
            return typeRef is null ? null : WithNullability(typeRef, type, NullabilityState.Nullable);
        }

        // Handle primitives
        var primitiveTypeId = GetPrimitiveTypeId(type);
        if (primitiveTypeId != null)
        {
            return new AtsTypeRef { TypeId = primitiveTypeId, ClrType = type, Category = AtsTypeCategory.Primitive };
        }

        // Handle object type - maps to 'any' in TypeScript
        if (type == typeof(object))
        {
            return new AtsTypeRef { TypeId = AtsConstants.Any, ClrType = type, Category = AtsTypeCategory.Primitive };
        }

        if (type == typeof(IDictionary))
        {
            return new AtsTypeRef
            {
                TypeId = AtsConstants.DictTypeId(AtsConstants.String, AtsConstants.Any),
                ClrType = type,
                Category = AtsTypeCategory.Dict,
                KeyType = new AtsTypeRef { TypeId = AtsConstants.String, ClrType = typeof(string), Category = AtsTypeCategory.Primitive },
                ValueType = new AtsTypeRef { TypeId = AtsConstants.Any, ClrType = typeof(object), Category = AtsTypeCategory.Primitive },
                IsReadOnly = false
            };
        }

        if (type == typeof(IList))
        {
            return new AtsTypeRef
            {
                TypeId = AtsConstants.ListTypeId(AtsConstants.Any),
                ClrType = type,
                Category = AtsTypeCategory.List,
                ElementType = new AtsTypeRef { TypeId = AtsConstants.Any, ClrType = typeof(object), Category = AtsTypeCategory.Primitive }
            };
        }

        // Handle enum types
        if (type.IsEnum)
        {
            // Collect enum type info for code generation
            enumCollector?.Add(type);

            return new AtsTypeRef
            {
                TypeId = AtsConstants.EnumTypeId(type.FullName ?? type.Name),
                ClrType = type,
                Category = AtsTypeCategory.Enum
            };
        }

        // Handle generic types (Dictionary, List, IResourceBuilder, etc.)
        if (type.IsGenericType)
        {
            var genericDef = type.GetGenericTypeDefinition();
            var genericArgs = type.GetGenericArguments();

            // Handle Dictionary<K,V> - mutable dictionary
            if (genericDef == typeof(Dictionary<,>) || genericDef == typeof(IDictionary<,>))
            {
                if (genericArgs.Length == 2)
                {
                    var keyTypeRef = CreateTypeRef(genericArgs[0], enumCollector, assemblyExportedTypeCache);
                    var valueTypeRef = CreateTypeRef(genericArgs[1], enumCollector, assemblyExportedTypeCache);
                    if (keyTypeRef != null && valueTypeRef != null)
                    {
                        return new AtsTypeRef
                        {
                            TypeId = AtsConstants.DictTypeId(keyTypeRef.TypeId, valueTypeRef.TypeId),
                            ClrType = type,
                            Category = AtsTypeCategory.Dict,
                            KeyType = keyTypeRef,
                            ValueType = valueTypeRef,
                            IsReadOnly = false
                        };
                    }
                }
                return null;
            }

            // Handle IReadOnlyDictionary<K,V> - immutable dictionary (serialized copy)
            if (genericDef == typeof(IReadOnlyDictionary<,>))
            {
                if (genericArgs.Length == 2)
                {
                    var keyTypeRef = CreateTypeRef(genericArgs[0], enumCollector, assemblyExportedTypeCache);
                    var valueTypeRef = CreateTypeRef(genericArgs[1], enumCollector, assemblyExportedTypeCache);
                    if (keyTypeRef != null && valueTypeRef != null)
                    {
                        return new AtsTypeRef
                        {
                            TypeId = AtsConstants.DictTypeId(keyTypeRef.TypeId, valueTypeRef.TypeId),
                            ClrType = type,
                            Category = AtsTypeCategory.Dict,
                            KeyType = keyTypeRef,
                            ValueType = valueTypeRef,
                            IsReadOnly = true
                        };
                    }
                }
                return null;
            }

            // Handle List<T> - mutable list
            if (genericDef == typeof(List<>) || genericDef == typeof(IList<>))
            {
                if (genericArgs.Length == 1)
                {
                    var elementTypeRef = CreateTypeRef(genericArgs[0], enumCollector, assemblyExportedTypeCache);
                    if (elementTypeRef != null)
                    {
                        return new AtsTypeRef
                        {
                            TypeId = AtsConstants.ListTypeId(elementTypeRef.TypeId),
                            ClrType = type,
                            Category = AtsTypeCategory.List,
                            ElementType = elementTypeRef
                        };
                    }
                }
                return null;
            }

            // Handle IReadOnlyList<T>, IReadOnlyCollection<T>, IEnumerable<T> - immutable (serialized copy as array)
            if (genericDef == typeof(IReadOnlyList<>) || genericDef == typeof(IReadOnlyCollection<>) || genericDef == typeof(IEnumerable<>))
            {
                if (genericArgs.Length == 1)
                {
                    var elementTypeRef = CreateTypeRef(genericArgs[0], enumCollector, assemblyExportedTypeCache);
                    if (elementTypeRef != null)
                    {
                        return new AtsTypeRef
                        {
                            TypeId = AtsConstants.ArrayTypeId(elementTypeRef.TypeId),
                            ClrType = type,
                            Category = AtsTypeCategory.Array,
                            ElementType = elementTypeRef,
                            IsReadOnly = true
                        };
                    }
                }
                return null;
            }

            // Handle IResourceBuilder<T>
            if (IsResourceBuilderType(genericDef))
            {
                if (genericArgs.Length > 0)
                {
                    var resourceType = genericArgs[0];

                    // If T is a generic parameter, use the constraint type
                    if (resourceType.IsGenericParameter)
                    {
                        var constraints = resourceType.GetGenericParameterConstraints();
                        if (constraints.Length > 0)
                        {
                            var constraintType = constraints[0];
                            return CreateHandleTypeRef(constraintType);
                        }
                    }

                    return CreateHandleTypeRef(resourceType);
                }
            }
        }

        // Handle arrays - serialized copy
        if (type.IsArray)
        {
            var elementType = type.GetElementType();
            if (elementType != null)
            {
                var elementTypeRef = CreateTypeRef(elementType, enumCollector, assemblyExportedTypeCache);
                if (elementTypeRef != null)
                {
                    return new AtsTypeRef
                    {
                        TypeId = AtsConstants.ArrayTypeId(elementTypeRef.TypeId),
                        ClrType = type,
                        Category = AtsTypeCategory.Array,
                        ElementType = elementTypeRef,
                        IsReadOnly = true
                    };
                }
            }
            return null;
        }

        // Check for [AspireDto] attribute - DTOs are serialized as JSON objects
        if (HasAspireDtoAttribute(type))
        {
            return new AtsTypeRef
            {
                TypeId = AtsTypeMapping.DeriveTypeId(type),
                ClrType = type,
                Category = AtsTypeCategory.Dto,
                IsInterface = type.IsInterface
            };
        }

        // Check for type-level or assembly-level [AspireExport] attributes - these are handle types
        if (GetAspireExportAttribute(type) != null || IsAssemblyExportedType(type, assemblyExportedTypeCache))
        {
            return new AtsTypeRef
            {
                TypeId = AtsTypeMapping.DeriveTypeId(type),
                ClrType = type,
                Category = AtsTypeCategory.Handle,
                IsInterface = type.IsInterface
            };
        }

        // Unknown type - mark for validation in pass 2
        return new AtsTypeRef
        {
            TypeId = AtsTypeMapping.DeriveTypeId(type),
            ClrType = type,
            Category = AtsTypeCategory.Unknown,
            IsInterface = type.IsInterface
        };
    }

    /// <summary>
    /// Derives the method name from a capability ID.
    /// Format: {Package}/{MethodName} (e.g., "Aspire.Hosting.Redis/addRedis" -> "addRedis")
    /// </summary>
    public static string DeriveMethodName(string capabilityId)
    {
        var slashIndex = capabilityId.LastIndexOf('/');
        return slashIndex >= 0 ? capabilityId[(slashIndex + 1)..] : capabilityId;
    }

    /// <summary>
    /// Derives the package name from a capability ID.
    /// Format: {Package}/{MethodName} (e.g., "Aspire.Hosting.Redis/addRedis" -> "Aspire.Hosting.Redis")
    /// </summary>
    public static string DerivePackage(string capabilityId)
    {
        var slashIndex = capabilityId.IndexOf('/');
        return slashIndex >= 0 ? capabilityId[..slashIndex] : capabilityId;
    }

    /// <summary>
    /// Checks if a type is IResourceBuilder&lt;T&gt; where T is a generic parameter
    /// with no constraints (truly unresolvable).
    /// </summary>
    private static bool IsUnresolvedGenericResourceBuilder(Type type)
    {
        // Check if this is IResourceBuilder<T>
        if (!type.IsGenericType)
        {
            return false;
        }

        var genericDef = type.GetGenericTypeDefinition();
        if (!IsResourceBuilderType(genericDef))
        {
            return false;
        }

        var genericArgs = type.GetGenericArguments();
        if (genericArgs.Length == 0)
        {
            return false;
        }

        var resourceType = genericArgs[0];

        // If T is not a generic parameter, it's resolved
        if (!resourceType.IsGenericParameter)
        {
            return false;
        }

        // T is a generic parameter - check if it has any constraints
        var constraints = resourceType.GetGenericParameterConstraints();

        // If T has constraints, use them (MapToAtsTypeId will pick the first constraint)
        // Expansion will handle mapping interface constraints to concrete types
        return constraints.Length == 0;
    }

    /// <summary>
    /// Collects ALL interfaces implemented by a type, including inherited interfaces.
    /// Recursively populates ImplementedInterfaces for each interface.
    /// </summary>
    private static List<AtsTypeRef> CollectAllInterfaces(Type type)
    {
        var allInterfaces = new List<AtsTypeRef>();

        // GetInterfaces() returns all interfaces including inherited ones
        foreach (var iface in type.GetInterfaces())
        {
            // Internal and explicitly ignored interfaces are implementation abstractions, not generated
            // language base classes. GetInterfaces() returns the flattened set, so public ATS interfaces
            // they extend are still collected directly and the resource's language-facing contract is preserved.
            if (!iface.IsVisible || AttributeDataReader.HasAspireExportIgnoreData(iface))
            {
                continue;
            }

            var ifaceTypeId = AtsTypeMapping.DeriveTypeId(iface);

            // Recursively collect interfaces that this interface extends
            var nestedInterfaces = CollectAllInterfaces(iface);

            allInterfaces.Add(new AtsTypeRef
            {
                TypeId = ifaceTypeId,
                ClrType = iface,
                Category = AtsTypeCategory.Handle,
                IsInterface = true,
                ImplementedInterfaces = nestedInterfaces
            });
        }

        return allInterfaces;
    }

    /// <summary>
    /// Collects the base type hierarchy for a type (from immediate base up to Resource/Object).
    /// This is used for expanding capabilities targeting base types to derived types.
    /// Each base type includes its own ImplementedInterfaces and BaseType for full hierarchy info.
    /// </summary>
    private static List<AtsTypeRef> CollectBaseTypeHierarchy(Type type)
    {
        var baseTypes = new List<AtsTypeRef>();

        // Walk up the inheritance chain
        var currentBase = type.BaseType;
        while (currentBase != null)
        {
            // Stop at system types
            var baseFullName = currentBase.FullName;
            if (baseFullName == null ||
                baseFullName == "System.Object" ||
                baseFullName.StartsWith("System.", StringComparison.Ordinal) ||
                baseFullName.StartsWith("Microsoft.", StringComparison.Ordinal))
            {
                break;
            }

            // Use CreateHandleTypeRef to get full inheritance info for each base type
            baseTypes.Add(CreateHandleTypeRef(currentBase));

            currentBase = currentBase.BaseType;
        }

        return baseTypes;
    }

    /// <summary>
    /// Creates an AtsTypeRef for a handle type with base type and interfaces populated.
    /// Recursively populates base types and interfaces.
    /// </summary>
    private static AtsTypeRef CreateHandleTypeRef(Type type)
    {
        var typeId = AtsTypeMapping.DeriveTypeId(type);
        var baseType = type.BaseType;
        AtsTypeRef? baseTypeRef = null;

        if (baseType != null && baseType != typeof(object))
        {
            var baseFullName = baseType.FullName;
            if (baseFullName != null &&
                !baseFullName.StartsWith("System.", StringComparison.Ordinal) &&
                !baseFullName.StartsWith("Microsoft.", StringComparison.Ordinal))
            {
                // Recursively create the base type ref with its own interfaces and base type
                baseTypeRef = CreateHandleTypeRef(baseType);
            }
        }

        return new AtsTypeRef
        {
            TypeId = typeId,
            ClrType = type,
            Category = AtsTypeCategory.Handle,
            IsInterface = type.IsInterface,
            ImplementedInterfaces = CollectAllInterfaces(type),
            BaseType = baseTypeRef
        };
    }

    /// <summary>
    /// Collects concrete resource types from a capability method's parameters and return type.
    /// These types are needed for expansion but may not have [AspireExport] attributes.
    /// </summary>
    private static void CollectResourceTypesFromCapability(
        MethodInfo method,
        Dictionary<string, Type> discoveredTypes)
    {
        // Check all parameters (including callback parameters)
        foreach (var param in method.GetParameters())
        {
            CollectResourceTypeFromType(param.ParameterType, discoveredTypes);
        }

        // Check return type
        CollectResourceTypeFromType(method.ReturnType, discoveredTypes);

        // Also collect constraint types from generic parameters
        // This handles cases like WithLifetime<T>(...) where T : ContainerResource
        // Without this, ContainerResource wouldn't be discovered as a type
        if (method.IsGenericMethodDefinition)
        {
            foreach (var genericParam in method.GetGenericArguments())
            {
                foreach (var constraint in genericParam.GetGenericParameterConstraints())
                {
                    // Only add if it's a class constraint (not interface or struct)
                    // and if it's a resource type (inherits from IResource)
                    if (!constraint.IsInterface && !constraint.IsValueType)
                    {
                        var typeId = AtsTypeMapping.DeriveTypeId(constraint);
                        discoveredTypes.TryAdd(typeId, constraint);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Recursively collects resource types from any type reference.
    /// Handles IResourceBuilder, Action, Func, Task, and other wrapper types.
    /// </summary>
    private static void CollectResourceTypeFromType(
        Type type,
        Dictionary<string, Type> discoveredTypes)
    {
        if (!type.IsGenericType)
        {
            return;
        }

        var genericDef = type.GetGenericTypeDefinition();
        var genericArgs = type.GetGenericArguments();

        // Handle Task<T> - unwrap and recurse
        if (genericDef == typeof(Task<>))
        {
            if (genericArgs.Length > 0)
            {
                CollectResourceTypeFromType(genericArgs[0], discoveredTypes);
            }
            return;
        }

        // Handle IResourceBuilder<T> - this is what we're looking for
        if (IsResourceBuilderType(genericDef))
        {
            if (genericArgs.Length > 0)
            {
                var resourceType = genericArgs[0];
                if (!resourceType.IsGenericParameter)
                {
                    var typeId = AtsTypeMapping.DeriveTypeId(resourceType);
                    discoveredTypes.TryAdd(typeId, resourceType);
                }
            }
            return;
        }

        // Handle Action<T>, Action<T1, T2>, etc. - recurse into generic args
        var genericDefName = genericDef.FullName;
        if (genericDefName?.StartsWith("System.Action`", StringComparison.Ordinal) == true)
        {
            foreach (var arg in genericArgs)
            {
                CollectResourceTypeFromType(arg, discoveredTypes);
            }
            return;
        }

        // Handle Func<T>, Func<T1, T2, TResult>, etc. - recurse into generic args
        if (genericDefName?.StartsWith("System.Func`", StringComparison.Ordinal) == true)
        {
            foreach (var arg in genericArgs)
            {
                CollectResourceTypeFromType(arg, discoveredTypes);
            }
            return;
        }

        // Handle Nullable<T>
        var underlyingType = Nullable.GetUnderlyingType(type);
        if (underlyingType != null)
        {
            CollectResourceTypeFromType(underlyingType, discoveredTypes);
            return;
        }

        // For other delegate types, try to get the Invoke method
        if (typeof(Delegate).IsAssignableFrom(type))
        {
            var invokeMethod = type.GetMethod("Invoke");
            if (invokeMethod != null)
            {
                foreach (var cbParam in invokeMethod.GetParameters())
                {
                    CollectResourceTypeFromType(cbParam.ParameterType, discoveredTypes);
                }
                CollectResourceTypeFromType(invokeMethod.ReturnType, discoveredTypes);
            }
        }
    }

    private static AspireExportData? GetAspireExportAttribute(Type type)
    {
        return AttributeDataReader.GetAspireExportData(type);
    }

    private static AspireExportData? GetAspireExportAttribute(MethodInfo method)
    {
        return AttributeDataReader.GetAspireExportData(method);
    }

    /// <summary>
    /// Checks if a type has [AspireExport(ExposeProperties = true)] attribute.
    /// </summary>
    private static bool HasExposePropertiesAttribute(Type type)
    {
        var attr = AttributeDataReader.GetAspireExportData(type);
        return attr?.ExposeProperties == true;
    }

    /// <summary>
    /// Checks if a type has [AspireExport(ExposeMethods = true)] attribute.
    /// </summary>
    private static bool HasExposeMethodsAttribute(Type type)
    {
        var attr = AttributeDataReader.GetAspireExportData(type);
        return attr?.ExposeMethods == true;
    }

    /// <summary>
    /// Checks if a property has [AspireExportIgnore] attribute.
    /// </summary>
    private static bool HasExportIgnoreAttribute(PropertyInfo property)
    {
        return AttributeDataReader.HasAspireExportIgnoreData(property) ||
               (property.DeclaringType is not null && AttributeDataReader.HasAspireExportIgnoreData(property.DeclaringType));
    }

    /// <summary>
    /// Checks if a method has [AspireExportIgnore] attribute.
    /// </summary>
    private static bool HasExportIgnoreAttribute(MethodInfo method)
    {
        return AttributeDataReader.HasAspireExportIgnoreData(method) ||
               (method.DeclaringType is not null && AttributeDataReader.HasAspireExportIgnoreData(method.DeclaringType));
    }

    /// <summary>
    /// Determines if a member should be exported based on visibility and attributes.
    /// Explicit [AspireExport] can export public + internal members.
    /// Auto-expose (ExposeMethods/ExposeProperties=true) only exports public members.
    /// </summary>
    private static bool ShouldExportMember(bool isPublic, bool exposeAll, AspireExportData? exportAttr)
    {
        // Explicit [AspireExport] can export public + internal members
        if (exportAttr != null)
        {
            return true;
        }

        // Auto-expose only exports public members
        return exposeAll && isPublic;
    }

    /// <summary>
    /// Gets [AspireExport] attribute from a property (for member-level export).
    /// </summary>
    private static AspireExportData? GetAspireExportAttribute(PropertyInfo property)
    {
        return AttributeDataReader.GetAspireExportData(property);
    }

    /// <summary>
    /// Gets [AspireUnion] attribute from a parameter.
    /// </summary>
    private static AspireUnionData? GetAspireUnionAttribute(ParameterInfo parameter)
    {
        return AttributeDataReader.GetAspireUnionData(parameter);
    }

    /// <summary>
    /// Gets [AspireUnion] attribute from a property.
    /// </summary>
    private static AspireUnionData? GetAspireUnionAttribute(PropertyInfo property)
    {
        return AttributeDataReader.GetAspireUnionData(property);
    }

    /// <summary>
    /// Checks if a type has [AspireDto] attribute.
    /// </summary>
    private static bool HasAspireDtoAttribute(Type type)
    {
        return AttributeDataReader.HasAspireDtoData(type);
    }

    /// <summary>
    /// Creates a union type ref from an [AspireUnion] attribute.
    /// Throws if any type in the union is not a valid ATS type.
    /// </summary>
    private static AtsTypeRef CreateUnionTypeRef(
        AspireUnionData unionAttr,
        string context,
        AssemblyExportedTypeCache? assemblyExportedTypeCache)
    {
        if (unionAttr.Types.Length < 2)
        {
            throw new InvalidOperationException(
                $"[AspireUnion] on {context} has {unionAttr.Types.Length} type(s). Union must have at least 2 types.");
        }

        // Create type refs for each union member using the Types array directly
        var unionTypes = new List<AtsTypeRef>();
        foreach (var memberType in unionAttr.Types)
        {
            var typeRef = CreateTypeRef(memberType, enumCollector: null, assemblyExportedTypeCache);
            if (typeRef == null)
            {
                var typeName = memberType.FullName ?? memberType.Name;
                throw new InvalidOperationException(
                    $"Type '{typeName}' in [AspireUnion] on {context} is not a valid ATS type. " +
                    $"Union members must be primitives, handles, DTOs, or collections thereof.");
            }
            unionTypes.Add(typeRef);
        }

        return new AtsTypeRef
        {
            TypeId = string.Join("|", unionTypes.Select(u => u.TypeId)),
            Category = AtsTypeCategory.Union,
            UnionTypes = unionTypes
        };
    }

    /// <summary>
    /// Converts a PascalCase property name to camelCase.
    /// </summary>
    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>
    /// Cache of loaded XML documentation indexed by assembly location.
    /// </summary>
    private static readonly ConcurrentDictionary<string, XDocument?> s_xmlDocCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Type, byte> s_assemblyExportedTypeCache = new();
    private static readonly JsonSerializerOptions s_exportedValueSerializerOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                typeInfo =>
                {
                    if (typeInfo.Kind != JsonTypeInfoKind.Object)
                    {
                        return;
                    }

                    for (var i = typeInfo.Properties.Count - 1; i >= 0; i--)
                    {
                        if (typeInfo.Properties[i].AttributeProvider is PropertyInfo propertyInfo &&
                            HasExportIgnoreAttribute(propertyInfo))
                        {
                            typeInfo.Properties.RemoveAt(i);
                        }
                    }
                }
            }
        }
    };

    private static AssemblyExportedTypeCache CreateAssemblyExportedTypeCache(IEnumerable<Assembly> assemblies)
    {
        var currentExportedTypes = new HashSet<Type>();

        foreach (var assembly in assemblies)
        {
            foreach (var export in AttributeDataReader.GetAspireExportDataAll(assembly))
            {
                if (export.Type is { } exportedType)
                {
                    currentExportedTypes.Add(exportedType);
                    s_assemblyExportedTypeCache.TryAdd(exportedType, 0);
                }
            }
        }

        return new AssemblyExportedTypeCache(currentExportedTypes);
    }

    /// <summary>
    /// Loads the XML documentation file (.xml) for the given assembly, if available.
    /// </summary>
    public static XDocument? LoadXmlDocumentation(Assembly assembly)
    {
        var assemblyLocation = assembly.Location;
        if (string.IsNullOrEmpty(assemblyLocation))
        {
            return null;
        }

        return s_xmlDocCache.GetOrAdd(assemblyLocation, static location =>
        {
            var xmlPath = Path.ChangeExtension(location, ".xml");

            if (File.Exists(xmlPath))
            {
                try
                {
                    return XDocument.Load(xmlPath);
                }
                catch (System.Xml.XmlException ex)
                {
                    // Ignore malformed XML doc files; descriptions will be omitted
                    System.Diagnostics.Debug.WriteLine($"Failed to load XML documentation for {location}: {ex.Message}");
                }
            }

            return null;
        });
    }

    /// <summary>
    /// Extracts the summary text for a given member from the XML documentation.
    /// </summary>
    /// <param name="xmlDoc">The loaded XML documentation, or null.</param>
    /// <param name="memberName">The documentation member name (e.g., "T:Namespace.TypeName" or "P:Namespace.TypeName.Property").</param>
    public static string? GetXmlDocSummary(XDocument? xmlDoc, string memberName)
    {
        var memberElement = FindXmlDocumentationMember(xmlDoc, memberName);
        return FormatXmlDocumentationElement(memberElement?.Element("summary"));
    }

    private static AtsDocumentationInfo? GetXmlDocumentation(MemberInfo? member, string? fallbackSummary = null)
    {
        if (member is null)
        {
            return CreateFallbackDocumentation(fallbackSummary);
        }

        var memberName = GetXmlDocumentationMemberName(member);
        if (memberName is null)
        {
            return CreateFallbackDocumentation(fallbackSummary);
        }

        return GetXmlDocumentation(LoadXmlDocumentation(GetMemberAssembly(member)), memberName, fallbackSummary);
    }

    private static AtsDocumentationInfo? GetXmlDocumentation(XDocument? xmlDoc, string memberName, string? fallbackSummary = null)
    {
        var memberElement = FindXmlDocumentationMember(xmlDoc, memberName);
        var documentation = CreateDocumentation(memberElement, fallbackSummary);
        if (documentation is not null)
        {
            return documentation;
        }

        return CreateFallbackDocumentation(fallbackSummary);
    }

    private static XElement? FindXmlDocumentationMember(XDocument? xmlDoc, string memberName)
    {
        if (xmlDoc is null)
        {
            return null;
        }

        return xmlDoc.Descendants("member")
            .FirstOrDefault(m => string.Equals(m.Attribute("name")?.Value, memberName, StringComparison.Ordinal));
    }

    private static AtsDocumentationInfo? CreateDocumentation(XElement? memberElement, string? fallbackSummary)
    {
        if (memberElement is null)
        {
            return null;
        }

        var summary = FormatXmlDocumentationElement(GetDocumentationElement(memberElement, "summary", out var hasAtsSummary));
        if (!hasAtsSummary)
        {
            summary ??= NormalizeDocumentationText(fallbackSummary);
        }

        var remarks = FormatXmlDocumentationElement(GetDocumentationElement(memberElement, "remarks", out var hasAtsRemarks), preserveLineBreaks: true);
        var returns = FormatXmlDocumentationElement(GetDocumentationElement(memberElement, "returns", out var hasAtsReturns));
        var standardParameters = CreateParameterDocumentation(memberElement.Elements("param"));
        var atsParameterElements = memberElement.Elements("ats-param").ToList();
        var atsParameterNames = atsParameterElements
            .Select(param => param.Attribute("name")?.Value)
            .Where(static name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.Ordinal);
        var parameters = standardParameters
            .Where(param => !atsParameterNames.Contains(param.Name))
            .Concat(CreateParameterDocumentation(atsParameterElements))
            .ToList();

        var hasAtsDocumentation =
            hasAtsSummary ||
            hasAtsRemarks ||
            hasAtsReturns ||
            atsParameterNames.Count > 0;

        if (!hasAtsDocumentation &&
            summary is null &&
            remarks is null &&
            returns is null &&
            parameters.Count == 0)
        {
            return null;
        }

        return new AtsDocumentationInfo
        {
            Summary = summary,
            Remarks = remarks,
            Returns = returns,
            Parameters = parameters
        };
    }

    private static XElement? GetDocumentationElement(XElement memberElement, string tagName, out bool hasAtsOverride)
    {
        var atsElement = memberElement.Element($"ats-{tagName}");
        hasAtsOverride = atsElement is not null;
        return atsElement ?? memberElement.Element(tagName);
    }

    private static List<AtsParameterDocumentationInfo> CreateParameterDocumentation(IEnumerable<XElement> parameters)
    {
        return parameters
            .Select(param => new AtsParameterDocumentationInfo
            {
                Name = param.Attribute("name")?.Value ?? string.Empty,
                Description = FormatXmlDocumentationElement(param) ?? string.Empty
            })
            .Where(static param => param.Name.Length > 0 && param.Description.Length > 0)
            .ToList();
    }

    private static AtsDocumentationInfo? CreateFallbackDocumentation(string? fallbackSummary)
    {
        var summary = NormalizeDocumentationText(fallbackSummary);
        return summary is null ? null : new AtsDocumentationInfo { Summary = summary };
    }

    private static AtsDocumentationInfo? GetParameterDocumentation(AtsDocumentationInfo? documentation, string? parameterName)
    {
        if (documentation is null || string.IsNullOrEmpty(parameterName))
        {
            return null;
        }

        var parameter = documentation.Parameters.FirstOrDefault(p => string.Equals(p.Name, parameterName, StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(parameter?.Description)
            ? null
            : new AtsDocumentationInfo { Summary = parameter.Description };
    }

    private static string? FormatXmlDocumentationElement(XElement? element, bool preserveLineBreaks = false)
    {
        if (element is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        AppendXmlDocumentationNodes(builder, element.Nodes());
        return NormalizeDocumentationText(builder.ToString(), preserveLineBreaks);
    }

    private static void AppendXmlDocumentationNodes(StringBuilder builder, IEnumerable<XNode> nodes)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case XText text:
                    builder.Append(text.Value);
                    break;

                case XElement element:
                    AppendXmlDocumentationElement(builder, element);
                    break;
            }
        }
    }

    private static void AppendXmlDocumentationElement(StringBuilder builder, XElement element)
    {
        switch (element.Name.LocalName)
        {
            case "c":
                builder.Append('`');
                AppendXmlDocumentationNodes(builder, element.Nodes());
                builder.Append('`');
                break;

            case "code":
                builder.AppendLine();
                builder.AppendLine("```");
                builder.Append(element.Value.Trim('\r', '\n'));
                builder.AppendLine();
                builder.Append("```");
                builder.AppendLine();
                break;

            case "para":
                builder.AppendLine();
                AppendXmlDocumentationNodes(builder, element.Nodes());
                builder.AppendLine();
                break;

            case "paramref":
            case "typeparamref":
                builder.Append('`');
                builder.Append(element.Attribute("name")?.Value);
                builder.Append('`');
                break;

            case "see":
            case "seealso":
                AppendSeeDocumentationElement(builder, element);
                break;

            case "ats-see":
            case "ats-seealso":
                AppendAtsReferenceDocumentationElement(builder, element);
                break;

            case "list":
                AppendListDocumentationElement(builder, element);
                break;

            default:
                AppendXmlDocumentationNodes(builder, element.Nodes());
                break;
        }
    }

    private static void AppendAtsReferenceDocumentationElement(StringBuilder builder, XElement element)
    {
        var cref = element.Attribute("cref")?.Value;
        if (string.IsNullOrWhiteSpace(cref))
        {
            AppendXmlDocumentationNodes(builder, element.Nodes());
            return;
        }

        if (!TryParseAtsDocumentationReference(cref, out var kind, out var target))
        {
            var fallbackText = NormalizeDocumentationText(element.Value);
            builder.Append(string.IsNullOrWhiteSpace(fallbackText) ? cref : fallbackText);
            return;
        }

        var explicitText = NormalizeDocumentationText(element.Value);
        builder.Append("{@ats-ref ").Append(kind).Append(':').Append(target);
        if (!string.IsNullOrWhiteSpace(explicitText))
        {
            builder.Append('|').Append(explicitText);
        }

        builder.Append('}');
    }

    private static bool TryParseAtsDocumentationReference(string value, out string kind, out string target)
    {
        if (value.StartsWith("!:", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        var separatorIndex = value.IndexOf(':', StringComparison.Ordinal);
        if (separatorIndex < 1 || separatorIndex == value.Length - 1)
        {
            kind = string.Empty;
            target = string.Empty;
            return false;
        }

        kind = value[..separatorIndex];
        target = value[(separatorIndex + 1)..];

        return kind is "type" or "method" or "field" && IsValidAtsDocumentationReferenceTarget(target);
    }

    private static bool IsValidAtsDocumentationReferenceTarget(string target)
    {
        var segmentStart = true;

        foreach (var c in target)
        {
            if (c == '.')
            {
                if (segmentStart)
                {
                    return false;
                }

                segmentStart = true;
                continue;
            }

            if (segmentStart)
            {
                if (!(char.IsAsciiLetter(c) || c == '_'))
                {
                    return false;
                }

                segmentStart = false;
                continue;
            }

            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return !segmentStart;
    }

    private static void AppendSeeDocumentationElement(StringBuilder builder, XElement element)
    {
        var langword = element.Attribute("langword")?.Value;
        if (!string.IsNullOrWhiteSpace(langword))
        {
            builder.Append('`').Append(langword).Append('`');
            return;
        }

        var explicitText = NormalizeDocumentationText(element.Value);
        if (!string.IsNullOrWhiteSpace(explicitText))
        {
            builder.Append(explicitText);
            return;
        }

        var cref = element.Attribute("cref")?.Value;
        if (!string.IsNullOrWhiteSpace(cref))
        {
            builder.Append('`').Append(GetFriendlyCrefName(cref)).Append('`');
        }
    }

    private static void AppendListDocumentationElement(StringBuilder builder, XElement element)
    {
        foreach (var item in element.Elements("item"))
        {
            var term = FormatXmlDocumentationElement(item.Element("term"));
            var description = FormatXmlDocumentationElement(item.Element("description"));

            builder.AppendLine();
            builder.Append("- ");
            if (!string.IsNullOrWhiteSpace(term))
            {
                builder.Append(term);
                if (!string.IsNullOrWhiteSpace(description))
                {
                    builder.Append(": ");
                }
            }

            builder.Append(description);
        }
    }

    private static string GetFriendlyCrefName(string cref)
    {
        var value = cref.Length > 2 && cref[1] == ':' ? cref[2..] : cref;
        var parenIndex = value.IndexOf('(', StringComparison.Ordinal);
        if (parenIndex >= 0)
        {
            value = value[..parenIndex];
        }

        var lastSeparatorIndex = Math.Max(value.LastIndexOf('.'), value.LastIndexOf('#'));
        return lastSeparatorIndex >= 0 ? value[(lastSeparatorIndex + 1)..] : value;
    }

    private static string? NormalizeDocumentationText(string? text, bool preserveLineBreaks = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var normalizedLines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(static line => string.Join(' ', line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)))
            .Where(static line => line.Length > 0);

        var normalized = string.Join(preserveLineBreaks ? '\n' : ' ', normalizedLines);

        return normalized.Length == 0 ? null : normalized.Replace("*/", "* /", StringComparison.Ordinal);
    }

    private static Assembly GetMemberAssembly(MemberInfo member)
    {
        return member switch
        {
            Type type => type.Assembly,
            _ => member.Module.Assembly
        };
    }

    private static string? GetXmlDocumentationMemberName(MemberInfo member)
    {
        return member switch
        {
            Type type => $"T:{GetXmlDocumentationTypeName(type)}",
            FieldInfo field when field.DeclaringType is not null => $"F:{GetXmlDocumentationTypeName(field.DeclaringType)}.{field.Name}",
            PropertyInfo property when property.DeclaringType is not null => $"P:{GetXmlDocumentationTypeName(property.DeclaringType)}.{property.Name}",
            MethodBase method when method.DeclaringType is not null => GetXmlDocumentationMethodName(method),
            _ => null
        };
    }

    private static string GetXmlDocumentationMethodName(MethodBase method)
    {
        var builder = new StringBuilder("M:");
        builder.Append(GetXmlDocumentationTypeName(method.DeclaringType!));
        builder.Append('.');
        builder.Append(method.IsConstructor ? "#ctor" : method.Name);

        if (method.IsGenericMethod)
        {
            builder.Append("``");
            builder.Append(method.GetGenericArguments().Length);
        }

        var parameters = method.GetParameters();
        if (parameters.Length > 0)
        {
            builder.Append('(');
            builder.AppendJoin(",", parameters.Select(parameter => GetXmlDocumentationParameterTypeName(parameter.ParameterType)));
            builder.Append(')');
        }

        return builder.ToString();
    }

    private static string GetXmlDocumentationTypeName(Type type)
    {
        if (type.IsGenericParameter)
        {
            return type.DeclaringMethod is not null ? $"``{type.GenericParameterPosition}" : $"`{type.GenericParameterPosition}";
        }

        if (type.IsByRef)
        {
            return $"{GetXmlDocumentationTypeName(type.GetElementType()!)}@";
        }

        if (type.IsPointer)
        {
            return $"{GetXmlDocumentationTypeName(type.GetElementType()!)}*";
        }

        if (type.IsArray)
        {
            return $"{GetXmlDocumentationTypeName(type.GetElementType()!)}[]";
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            var typeDefinitionName = GetXmlDocumentationTypeName(type.GetGenericTypeDefinition());
            var tickIndex = typeDefinitionName.IndexOf('`', StringComparison.Ordinal);
            if (tickIndex >= 0)
            {
                typeDefinitionName = typeDefinitionName[..tickIndex];
            }

            return $"{typeDefinitionName}{{{string.Join(",", type.GetGenericArguments().Select(GetXmlDocumentationTypeName))}}}";
        }

        return (type.FullName ?? type.Name).Replace('+', '.');
    }

    private static string GetXmlDocumentationParameterTypeName(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } nullableUnderlyingType)
        {
            return $"System.Nullable{{{GetXmlDocumentationTypeName(nullableUnderlyingType)}}}";
        }

        return GetXmlDocumentationTypeName(type);
    }

    private static bool IsAssemblyExportedType(Type type, AssemblyExportedTypeCache? assemblyExportedTypeCache)
    {
        if (assemblyExportedTypeCache?.Contains(type) == true)
        {
            return true;
        }

        if (s_assemblyExportedTypeCache.ContainsKey(type))
        {
            return true;
        }

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            foreach (var export in AttributeDataReader.GetAspireExportDataAll(assembly))
            {
                if (export.Type == type)
                {
                    s_assemblyExportedTypeCache.TryAdd(type, 0);
                    return true;
                }
            }
        }

        return false;
    }

}
