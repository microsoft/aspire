// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Reflection;
using System.Text;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.RemoteHost;
using Aspire.TestUtilities;
using Aspire.TypeSystem;
using Aspire.Hosting.CodeGeneration.TypeScript.Tests.TestTypes;

namespace Aspire.Hosting.CodeGeneration.Python.Tests;

public class AtsPythonCodeGeneratorTests
{
    private readonly AtsPythonCodeGenerator _generator = new();

    // The test types are compiled into this assembly via Compile Include
    private const string TestTypesAssemblyName = "Aspire.Hosting.CodeGeneration.Python.Tests";

    [Fact]
    public void Language_ReturnsPython()
    {
        Assert.Equal("Python", _generator.Language);
    }

    [Fact]
    public void GeneratedCode_IncludesSliceHandleApi()
    {
        var source = _generator.GenerateDistributedApplication(CreateContextFromBothAssemblies())["aspire_app.py"];

        Assert.Contains("Aspire.Hosting/addSlice", source);
        Assert.Contains("Aspire.Hosting/withSlices", source);
        Assert.Contains("def with_slices(self, slices: typing.Iterable[SliceHandle])", source);
        Assert.Contains("Aspire.Hosting.ApplicationModel/SliceHandle.withDisplayName", source);
        Assert.Contains("Aspire.Hosting.ApplicationModel/SliceHandle.withDescription", source);
        Assert.Contains("Aspire.Hosting.ApplicationModel/SliceHandle.withTags", source);
    }

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedSliceHandle_ReflectsMetadataChangesOnUnix()
        => GeneratedSliceHandle_ReflectsMetadataChanges("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedSliceHandle_ReflectsMetadataChangesOnWindows()
        => GeneratedSliceHandle_ReflectsMetadataChanges("python");

    private Task GeneratedSliceHandle_ReflectsMetadataChanges(string pythonExecutable)
    {
        var files = _generator.GenerateDistributedApplication(CreateContextFromBothAssemblies());
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import aspire_app

            client = aspire_app.AspireClient("unused")
            state = {"tags": []}

            def invoke_capability(capability_id, args):
                if capability_id == "Aspire.Hosting.ApplicationModel/SliceHandle.tags":
                    return state["tags"]
                assert capability_id == "Aspire.Hosting.ApplicationModel/SliceHandle.withTags"
                state["tags"] = args["tags"]
                return slice_handle

            client.invoke_capability = invoke_capability
            slice_handle = aspire_app.SliceHandle(
                aspire_app.Handle({
                    "$handle": "slice",
                    "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.SliceHandle"
                }),
                client
            )
            assert slice_handle.tags == []
            slice_handle.with_tags(["backend"])
            assert slice_handle.tags == ["backend"]
            """);
    }

    [Fact]
    public async Task GenerateDistributedApplication_WithTestTypes_GeneratesCorrectOutput()
    {
        // Arrange
        var atsContext = CreateContextFromTestAssembly();

        // Act
        var files = _generator.GenerateDistributedApplication(atsContext);

        // Assert
        Assert.Contains("aspire_app.py", files.Keys);
        Assert.Contains("pyproject.toml", files.Keys);

        await Verify(files["aspire_app.py"], extension: "py")
            .UseFileName("AtsGeneratedAspire");
    }

    [Fact]
    public void GenerateDistributedApplication_WithTestTypes_IncludesExportedValues()
    {
        var atsContext = CreateContextFromTestAssembly();

        Assert.Contains(atsContext.ExportedValues, value => string.Join(".", value.PathSegments) == "TestConfigs.Default");
        Assert.Contains(atsContext.ExportedValues, value => string.Join(".", value.PathSegments) == "TestConfigs.Profiles.Development");

        var files = _generator.GenerateDistributedApplication(atsContext);
        var aspirePy = files["aspire_app.py"];

        Assert.Contains("TestConfigs = types.SimpleNamespace()", aspirePy);
        Assert.Contains("TestConfigs.Default =", aspirePy);
        Assert.Contains("TestConfigs.Profiles = types.SimpleNamespace()", aspirePy);
        Assert.Contains("TestConfigs.Profiles.Development =", aspirePy);
    }

    [Fact]
    public void GenerateDistributedApplication_WithTestTypes_IncludesCapabilities()
    {
        // Arrange
        var capabilities = ScanCapabilitiesFromTestAssembly();

        // Assert that capabilities are discovered
        Assert.NotEmpty(capabilities);

        // Check for specific capabilities (uses AssemblyName/methodName format)
        // The test types are in TypeScript.Tests assembly
        Assert.Contains(capabilities, c => c.CapabilityId == $"{TestTypesAssemblyName}/addTestRedis");
        Assert.Contains(capabilities, c => c.CapabilityId == $"{TestTypesAssemblyName}/withPersistence");
        Assert.Contains(capabilities, c => c.CapabilityId == $"{TestTypesAssemblyName}/withOptionalString");
    }

    [Fact]
    public void GenerateDistributedApplication_WithTestTypes_DeriveCorrectMethodNames()
    {
        // Arrange
        var capabilities = ScanCapabilitiesFromTestAssembly();

        // Assert method names are derived correctly
        var addTestRedis = capabilities.First(c => c.CapabilityId == $"{TestTypesAssemblyName}/addTestRedis");
        Assert.Equal("addTestRedis", addTestRedis.MethodName);

        var withPersistence = capabilities.First(c => c.CapabilityId == $"{TestTypesAssemblyName}/withPersistence");
        Assert.Equal("withPersistence", withPersistence.MethodName);
    }

    [Fact]
    public void GenerateDistributedApplication_WithTestTypes_CapturesParameters()
    {
        // Arrange
        var capabilities = ScanCapabilitiesFromTestAssembly();

        // Assert parameters are captured
        var addTestRedis = capabilities.First(c => c.CapabilityId == $"{TestTypesAssemblyName}/addTestRedis");
        Assert.Equal(2, addTestRedis.Parameters.Count);
        Assert.Equal("Aspire.Hosting/Aspire.Hosting.IDistributedApplicationBuilder", addTestRedis.TargetTypeId);
        Assert.Contains(addTestRedis.Parameters, p => p.Name == "name" && p.Type?.TypeId == "string");
        Assert.Contains(addTestRedis.Parameters, p => p.Name == "port" && p.IsOptional);
    }

    [Fact]
    public void Scanner_ReturnsBuilder_TrueForResourceBuilderReturnTypes()
    {
        // Verify that ReturnsBuilder is correctly set to true for methods
        // that return IResourceBuilder<T>
        var capabilities = ScanCapabilitiesFromTestAssembly();

        // addTestRedis returns IResourceBuilder<TestRedisResource> - should have ReturnsBuilder = true
        var addTestRedis = capabilities.FirstOrDefault(c => c.CapabilityId == $"{TestTypesAssemblyName}/addTestRedis");
        Assert.NotNull(addTestRedis);
        Assert.True(addTestRedis.ReturnsBuilder,
            "addTestRedis returns IResourceBuilder<T> but ReturnsBuilder is false - fluent chaining won't work");

        // withPersistence also returns IResourceBuilder<T>
        var withPersistence = capabilities.FirstOrDefault(c => c.CapabilityId == $"{TestTypesAssemblyName}/withPersistence");
        Assert.NotNull(withPersistence);
        Assert.True(withPersistence.ReturnsBuilder,
            "withPersistence returns IResourceBuilder<T> but ReturnsBuilder is false - fluent chaining won't work");
    }

    [Fact]
    public async Task Scanner_AddTestRedis_HasCorrectTypeMetadata()
    {
        // Verify the entire capability object for addTestRedis
        var capabilities = ScanCapabilitiesFromTestAssembly();

        var addTestRedis = capabilities.FirstOrDefault(c => c.CapabilityId == $"{TestTypesAssemblyName}/addTestRedis");
        Assert.NotNull(addTestRedis);

        await Verify(addTestRedis).UseFileName("AddTestRedisCapability");
    }

    [Fact]
    public async Task Scanner_WithPersistence_HasCorrectExpandedTargets()
    {
        // Verify the entire capability object for withPersistence
        var capabilities = ScanCapabilitiesFromTestAssembly();

        var withPersistence = capabilities.FirstOrDefault(c => c.CapabilityId == $"{TestTypesAssemblyName}/withPersistence");
        Assert.NotNull(withPersistence);

        await Verify(withPersistence).UseFileName("WithPersistenceCapability");
    }

    [Fact]
    public async Task Scanner_WithOptionalString_HasCorrectExpandedTargets()
    {
        // Verify withOptionalString (targets IResource, should expand to TestRedisResource)
        var capabilities = ScanCapabilitiesFromTestAssembly();

        var withOptionalString = capabilities.FirstOrDefault(c => c.CapabilityId == $"{TestTypesAssemblyName}/withOptionalString");
        Assert.NotNull(withOptionalString);

        await Verify(withOptionalString).UseFileName("WithOptionalStringCapability");
    }

    [Fact]
    public async Task Scanner_HostingAssembly_AddContainerCapability()
    {
        // Verify the addContainer capability from the real Aspire.Hosting assembly
        var capabilities = ScanCapabilitiesFromHostingAssembly();

        var addContainer = capabilities.FirstOrDefault(c => c.CapabilityId == "Aspire.Hosting/addContainer");
        Assert.NotNull(addContainer);

        await Verify(addContainer).UseFileName("HostingAddContainerCapability");
    }

    [Fact]
    public void RuntimeType_ContainerResource_IsNotInterface()
    {
        // Verify that ContainerResource.IsInterface returns false using runtime reflection
        var containerResourceType = typeof(ContainerResource);

        Assert.NotNull(containerResourceType);
        Assert.False(containerResourceType.IsInterface, "ContainerResource should NOT be an interface");
    }

    [Fact]
    public void TwoPassScanning_DeduplicatesCapabilities()
    {
        // Verify that when the same capability appears in multiple assemblies,
        // ScanAssemblies deduplicates by CapabilityId.
        var capabilities = ScanCapabilitiesFromBothAssemblies();

        // Each capability ID should appear only once
        var duplicates = capabilities
            .GroupBy(c => c.CapabilityId)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        Assert.Empty(duplicates);
    }

    [Fact]
    public void TwoPassScanning_MergesHandleTypesFromAllAssemblies()
    {
        // Verify that ScanAssemblies collects handle types from all assemblies
        var result = CreateContextFromBothAssemblies();

        // Should have types from Aspire.Hosting (ContainerResource, etc.)
        var containerResourceType = result.HandleTypes
            .FirstOrDefault(t => t.AtsTypeId.Contains("ContainerResource") && !t.AtsTypeId.Contains("IContainer"));
        Assert.NotNull(containerResourceType);

        // Should have types from test assembly (TestRedisResource)
        var testRedisType = result.HandleTypes
            .FirstOrDefault(t => t.AtsTypeId.Contains("TestRedisResource"));
        Assert.NotNull(testRedisType);

        // TestRedisResource should have IResourceWithEnvironment in its interfaces
        // (inherited via ContainerResource)
        var hasEnvironmentInterface = testRedisType.ImplementedInterfaces
            .Any(i => i.TypeId.Contains("IResourceWithEnvironment"));
        Assert.True(hasEnvironmentInterface,
            "TestRedisResource should implement IResourceWithEnvironment via ContainerResource");
    }

    [Fact]
    public async Task TwoPassScanning_GeneratesWithEnvironmentOnTestRedisBuilder()
    {
        // End-to-end test: verify that environment methods appear on resources
        // in the generated Python when using 2-pass scanning.
        var atsContext = CreateContextFromBothAssemblies();

        // Generate Python
        var files = _generator.GenerateDistributedApplication(atsContext);
        var aspirePy = files["aspire_app.py"];

        // Verify environment-related methods appear (method names may vary by generator)
        Assert.Contains("with_env", aspirePy);

        // Snapshot for detailed verification
        await Verify(aspirePy, extension: "py")
            .UseFileName("TwoPassScanningGeneratedAspire");
    }

    [Fact]
    public void GeneratedCode_UsesSnakeCaseMethodNames()
    {
        // Verify that the generated Python code uses snake_case for method names
        var atsContext = CreateContextFromBothAssemblies();

        var files = _generator.GenerateDistributedApplication(atsContext);
        var aspirePy = files["aspire_app.py"];

        // Python should use snake_case, not camelCase
        Assert.Contains("add_test_redis", aspirePy);
        Assert.Contains("with_env", aspirePy);
        Assert.DoesNotContain("addTestRedis(", aspirePy);
        Assert.DoesNotContain("withEnv(", aspirePy);
    }

    [Fact]
    public void GeneratedCode_HasCreateBuilderFunction()
    {
        // Verify that the generated Python code has a create_builder function
        var atsContext = CreateContextFromBothAssemblies();

        var files = _generator.GenerateDistributedApplication(atsContext);
        var aspirePy = files["aspire_app.py"];

        Assert.Contains("def create_builder", aspirePy);
    }

    [Fact]
    public void GeneratedCode_CreateBuilderDefaultsAppHostFilePathFromEnvironment()
    {
        var atsContext = CreateContextFromBothAssemblies();

        var files = _generator.GenerateDistributedApplication(atsContext);
        var aspirePy = files["aspire_app.py"];

        Assert.Contains("app_host_file_path: str | None = None", aspirePy);
        Assert.Contains("effective_options['appHostFilePath'] = app_host_file_path", aspirePy);
        Assert.Contains("app_host_file_path = os.environ.get('ASPIRE_APPHOST_FILEPATH')", aspirePy);
    }

    [Fact]
    public void GeneratedCode_UsesTypeHints()
    {
        // Verify that the generated Python code uses type hints
        var atsContext = CreateContextFromBothAssemblies();

        var files = _generator.GenerateDistributedApplication(atsContext);
        var aspirePy = files["aspire_app.py"];

        // Python type hints use -> for return types and : for parameters
        Assert.Contains("->", aspirePy);
        Assert.Contains(": str", aspirePy);
    }

    [Fact]
    public void GeneratedCode_SanitizesPythonKeywordIdentifiers()
    {
        var files = _generator.GenerateDistributedApplication(CreateContextWithKeywordParameter());
        var aspirePy = files["aspire_app.py"];

        Assert.Contains("with_from", aspirePy);
        Assert.Contains("from_", aspirePy);
        Assert.DoesNotContain("def with_from(self, from: str)", aspirePy);
        Assert.DoesNotContain("\n    from: str", aspirePy);
    }

    [Fact]
    public void GeneratedCode_PreservesAcronymsInSnakeCaseIdentifiers()
    {
        var files = _generator.GenerateDistributedApplication(CreateContextWithAcronymIdentifiers());
        var aspirePy = files["aspire_app.py"];

        Assert.Contains("def with_something_ai(self, something_ai: str)", aspirePy);
        Assert.DoesNotContain("with_something_a_i", aspirePy);
        Assert.DoesNotContain("something_a_i", aspirePy);
    }

    [Fact]
    public void GeneratedCode_SanitizesClrGenericNamesInInheritance()
    {
        var files = _generator.GenerateDistributedApplication(CreateContextWithGenericInheritance());
        var aspirePy = files["aspire_app.py"];

        Assert.DoesNotContain("Culture=neutral", aspirePy);
        Assert.DoesNotContain("PublicKeyToken", aspirePy);
        Assert.DoesNotContain("Version=", aspirePy);
    }

    [Fact]
    public void GeneratedCode_DistinguishesOmittedAndExplicitNoneForNullableUnionParameters()
    {
        var files = _generator.GenerateDistributedApplication(CreateContextWithNullableUnionParameters());
        var aspirePy = files["aspire_app.py"];

        Assert.Contains(
            """
            # Optional parameters with non-null defaults use this sentinel so omission remains distinct from explicit None.
            _ASPIRE_UNSET = object()
            """,
            aspirePy);
        Assert.Contains(
            "def with_nullable_unions(client: AspireClient, optional_union: int | None | str = None, nullable_union: int | None | str = typing.cast(int | None | str, _ASPIRE_UNSET), nullable_items: typing.Sequence[int | None] | None = None)",
            aspirePy);
        Assert.Contains(
            """
                if optional_union is not None:
                    rpc_args['optionalUnion'] = optional_union
                if nullable_union is not _ASPIRE_UNSET:
                    rpc_args['nullableUnion'] = nullable_union
            """,
            aspirePy);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("tuple")]
    [InlineData("set")]
    [InlineData("dictionary")]
    [InlineData("keys_only_mapping")]
    [InlineData("generator")]
    [InlineData("empty_generator")]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedSlicesKeyword_AcceptsIterablesOnUnix(string iterableKind)
        => GeneratedSlicesKeyword_AcceptsIterables("python3", iterableKind);

    [Theory]
    [InlineData("list")]
    [InlineData("tuple")]
    [InlineData("set")]
    [InlineData("dictionary")]
    [InlineData("keys_only_mapping")]
    [InlineData("generator")]
    [InlineData("empty_generator")]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedSlicesKeyword_AcceptsIterablesOnWindows(string iterableKind)
        => GeneratedSlicesKeyword_AcceptsIterables("python", iterableKind);

    private Task GeneratedSlicesKeyword_AcceptsIterables(string pythonExecutable, string iterableKind)
    {
        var files = _generator.GenerateDistributedApplication(CreateContextFromBothAssemblies());
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            $"iterable_kind = '{iterableKind}'{Environment.NewLine}" +
            """
            import json
            import typing
            from collections.abc import Mapping
            import aspire_app

            client = aspire_app.AspireClient("unused")
            handle = aspire_app.Handle({"$handle": "resource", "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ExecutableResource"})
            catalog_slice = aspire_app.SliceHandle(aspire_app.Handle({
                "$handle": "slice-catalog",
                "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.SliceHandle",
            }), client)
            basket_slice = aspire_app.SliceHandle(aspire_app.Handle({
                "$handle": "slice-basket",
                "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.SliceHandle",
            }), client)
            calls = []

            class Socket:
                def sendall(self, message):
                    # Keep the real marshalling, JSON encoder, and request/response path.
                    header, payload = message.split(b"\r\n\r\n", 1)
                    assert header == f"Content-Length: {len(payload)}".encode()
                    request = json.loads(payload)
                    assert request["method"] == "invokeCapability"
                    capability_id, args = request["params"]
                    calls.append((capability_id, args))
                    client._pending_results[request["id"]] = (args["builder"], None)
                    client._pending_requests[request["id"]].set()

            client._socket = Socket()
            client._connected = True

            def ignored_value():
                raise AssertionError("A mapping value was accessed for an iterable argument")
                yield

            class KeysOnlyMapping(Mapping):
                def __init__(self, keys):
                    self._keys = keys

                def __iter__(self):
                    return iter(self._keys)

                def __len__(self):
                    return len(self._keys)

                def __getitem__(self, key):
                    raise AssertionError(f"Unexpected access to mapping value for {key}")

            create_groups = {
                "list": lambda: [catalog_slice, basket_slice],
                "tuple": lambda: (catalog_slice, basket_slice),
                "set": lambda: {catalog_slice, basket_slice},
                "dictionary": lambda: {catalog_slice: ignored_value(), basket_slice: ignored_value()},
                "keys_only_mapping": lambda: KeysOnlyMapping([catalog_slice, basket_slice]),
                "generator": lambda: (slice_handle for slice_handle in [catalog_slice, basket_slice]),
                "empty_generator": lambda: (slice_handle for slice_handle in []),
            }[iterable_kind]
            for use_fluent in (False, True):
                groups = create_groups()
                if use_fluent:
                    resource = aspire_app.ExecutableResource(handle, client)
                    assert resource.with_slices(groups) is resource
                else:
                    resource = aspire_app.ExecutableResource(handle, client, slices=groups)
                assert resource.handle.to_json() == handle.to_json()
                capability_id, args = calls.pop()
                assert capability_id == "Aspire.Hosting/withSlices"
                assert args["builder"] == handle.to_json()
                expected = [] if iterable_kind == "empty_generator" else [
                    catalog_slice.handle.to_json(),
                    basket_slice.handle.to_json(),
                ]
                actual = args["slices"]
                assert isinstance(actual, list), actual
                assert (sorted(actual, key=lambda item: item["$handle"]) if iterable_kind == "set" else actual) == (
                    sorted(expected, key=lambda item: item["$handle"]) if iterable_kind == "set" else expected
                )

            for groups in (
                "catalog",
                [catalog_slice, 42],
                42,
                (slice_handle for slice_handle in [catalog_slice, 42]),
                {catalog_slice: 1, 42: 2},
            ):
                try:
                    aspire_app.ExecutableResource(handle, client, slices=groups)
                    raise AssertionError("Invalid slices was accepted")
                except TypeError as error:
                    message = str(error)
                    assert "Invalid type for option 'slices'" in message, message
                assert calls == []

            callback = lambda context: None
            aspire_app.ExecutableResource(handle, client, pipeline_step_factory=("build", callback))
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withPipelineStepFactory"
            assert args["stepName"] == "build" and "callback" in args

            aspire_app.ExecutableResource(handle, client, pipeline_step_factory={
                "step_name": "deploy",
                "callback": callback,
                "depends_on": (name for name in ["build"]),
                "tags": {"release"},
            })
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withPipelineStepFactory"
            assert args["stepName"] == "deploy" and "callback" in args
            assert args["dependsOn"] == ["build"]
            assert args["tags"] == ["release"]

            aspire_app.ExecutableResource(handle, client, pipeline_step_factory={
                "step_name": "publish",
                "callback": callback,
                "depends_on": {"build": ignored_value(), "deploy": ignored_value()},
                "tags": {"release": ignored_value()},
                "unused": ignored_value(),
            })
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withPipelineStepFactory"
            assert args["stepName"] == "publish" and "callback" in args
            assert args["dependsOn"] == ["build", "deploy"]
            assert args["tags"] == ["release"]

            aspire_app.ExecutableResource(handle, client, env_vars={"MODE": "production", "REGION": "west"})
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting.CodeGeneration.Python.Tests/withEnvironmentVariables"
            assert args["variables"] == {"MODE": "production", "REGION": "west"}
            assert calls == []

            resource.with_env_vars({"MODE": "production", "REGION": "west"})
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting.CodeGeneration.Python.Tests/withEnvironmentVariables"
            assert args["variables"] == {"MODE": "production", "REGION": "west"}

            resource.with_pipeline_step_factory(
                "deploy", callback, depends_on=(name for name in ["build"]), tags={"release"}
            )
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withPipelineStepFactory"
            assert args["stepName"] == "deploy" and args["callback"] in client._callback_registry
            assert args["dependsOn"] == ["build"] and args["tags"] == ["release"]
            assert set(args) == {"builder", "stepName", "callback", "dependsOn", "tags"}

            resource.with_pipeline_step_factory("deploy", callback, depends_on=None, tags=None)
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withPipelineStepFactory"
            assert set(args) == {"builder", "stepName", "callback"}

            resource.with_parent_relationship(resource)
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withBuilderParentRelationship"
            assert args["parent"] == handle.to_json()

            resource.with_slices([catalog_slice])
            capability_id, args = calls.pop()
            assert capability_id == "Aspire.Hosting/withSlices"
            assert args["slices"] == [catalog_slice.handle.to_json()]
            try:
                resource.with_slices(42)
                raise AssertionError("A scalar was converted to a collection")
            except TypeError:
                pass
            assert calls == []

            assert aspire_app._normalize_argument(
                (name for name in ["catalog", "basket"]), typing.Iterable[str] | None
            ) == ["catalog", "basket"]
            assert aspire_app._normalize_argument(
                KeysOnlyMapping(["catalog", "basket"]), typing.Iterable[str] | None
            ) == ["catalog", "basket"]
            assert aspire_app._normalize_argument(
                {"catalog": (name for name in ["api", "cache"])}, typing.Mapping[str, typing.Iterable[str]] | None
            ) == {"catalog": ["api", "cache"]}
            assert aspire_app._normalize_argument(None, typing.Iterable[str] | None) is None
            assert aspire_app._validate_type({"catalog": ["api", "cache"]}, typing.Mapping[str, typing.Iterable[str]])
            assert aspire_app._validate_type({"catalog": ["api"]}, typing.Mapping[str, typing.Iterable[str]] | None)
            assert not aspire_app._validate_type({"catalog": ["api", 42]}, typing.Mapping[str, typing.Iterable[str]])
            assert client._marshal_transport_value(
                aspire_app._normalize_constructor_value({"mode": "production"})
            ) == {"mode": "production"}
            """);
    }

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedTerminalCallback_ReturnsMutatedDtoOnUnix()
        => GeneratedTerminalCallback_ReturnsMutatedDto("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedTerminalCallback_ReturnsMutatedDtoOnWindows()
        => GeneratedTerminalCallback_ReturnsMutatedDto("python");

    private Task GeneratedTerminalCallback_ReturnsMutatedDto(string pythonExecutable)
    {
        var context = CreateContextFromBothAssemblies();
        var files = _generator.GenerateDistributedApplication(new AtsContext
        {
            Capabilities = context.Capabilities,
            HandleTypes = context.HandleTypes,
            EnumTypes = context.EnumTypes,
            DtoTypes =
            [
                .. context.DtoTypes,
                new AtsDtoTypeInfo
                {
                    Name = "ATerminalKeywordOptions",
                    TypeId = "Tests/ATerminalKeywordOptions",
                    Properties =
                    [
                        new AtsDtoPropertyInfo
                        {
                            Name = "Global",
                            Type = new AtsTypeRef
                            {
                                TypeId = context.DtoTypes.Single(t => t.Name == "TerminalOptions").TypeId,
                                Category = AtsTypeCategory.Dto
                            }
                        }
                    ]
                }
            ]
        });
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import json
            import typing
            import aspire_app

            assert typing.get_type_hints(aspire_app.TerminalOptions) == {"columns": int, "rows": int}
            assert typing.get_type_hints(aspire_app.ATerminalKeywordOptions) == {"global": aspire_app.TerminalOptions}
            assert aspire_app.ATerminalKeywordOptions.__optional_keys__ == {"global"}
            client = aspire_app.AspireClient("unused")
            handle = aspire_app.Handle({"$handle": "resource", "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ExecutableResource"})
            results = []

            def configure(options):
                assert options == {"columns": 132, "rows": 50}
                options["columns"] = 200

            def invoke_capability(capability_id, args, kwargs=None):
                assert capability_id == "Aspire.Hosting/withTerminal"
                if "configure" in args:
                    callback = client._callback_registry[args["configure"]]
                    payload = json.loads('{"p0":{"columns":132,"rows":50}}')
                    result = callback(payload, client)
                    assert json.loads(json.dumps(result)) == {"p0": {"columns": 200}}
                    results.append(result)
                return args["builder"]

            client.invoke_capability = invoke_capability
            resource = aspire_app.ExecutableResource(handle, client)
            assert resource.with_terminal() is resource
            assert resource.with_terminal(configure=configure) is resource
            aspire_app.ExecutableResource(handle, client, terminal=configure)
            assert len(results) == 2

            for callback, expected in [
                (lambda options: None, {}),
                (lambda options: options.__setitem__("columns", 132), {"columns": 132}),
                (lambda options: options.update(rows=50), {"rows": 50}),
                (lambda options: options.setdefault("columns", 200), {}),
            ]:
                callback_id = client.register_callback(callback, dto_writeback=True)
                actual = client._callback_registry[callback_id]({"p0": {"columns": 132, "rows": 50}}, client)
                assert actual == {"p0": expected}, actual

            def configure_nested(options):
                options["nested"]["name"] = "updated"
                options["values"].append(2)
            callback_id = client.register_callback(configure_nested, dto_writeback=True)
            actual = client._callback_registry[callback_id]({"p0": {"nested": {"name": "original"}, "values": [1], "untouched": True}}, client)
            assert actual == {"p0": {"nested": {"name": "updated"}, "values": [1, 2]}}, actual

            # A nullable value-returning callback must still return null, not its arguments.
            callback_id = client.register_callback(lambda value: None)
            assert client._callback_registry[callback_id]({"p0": {"value": 1}}, client) is None

            # Builder defaults must use the same wire names as the generated options DTO.
            aspire_app._get_client = lambda **kwargs: client
            aspire_app.DistributedApplicationBuilder = lambda client, options: options
            options = {
                "args": ["explicit"],
                "projectDirectory": "/explicit",
                "appHostFilePath": "/explicit/apphost.py",
            }
            actual = aspire_app.create_builder(
                options=options.copy(),
                container_registry_override="registry",
                disable_dashboard=True,
                dashboard_application_name="terminal",
                allow_unsecured_transport=True,
                enable_resource_logging=True,
            )
            assert actual == {
                **options,
                "containerRegistryOverride": "registry",
                "disableDashboard": True,
                "dashboardApplicationName": "terminal",
                "allowUnsecuredTransport": True,
                "enableResourceLogging": True,
            }, actual
            """);
    }

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedAksNodePoolCallbacks_ReturnMutatedDtosOnUnix()
        => GeneratedAksNodePoolCallbacks_ReturnMutatedDtos("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedAksNodePoolCallbacks_ReturnMutatedDtosOnWindows()
        => GeneratedAksNodePoolCallbacks_ReturnMutatedDtos("python");

    private Task GeneratedAksNodePoolCallbacks_ReturnMutatedDtos(string pythonExecutable)
    {
        var context = AtsCapabilityScanner.ScanAssemblies(
        [
            typeof(DistributedApplication).Assembly,
            typeof(global::Aspire.Hosting.Kubernetes.KubernetesNodePoolResource).Assembly,
            typeof(global::Aspire.Hosting.Azure.Kubernetes.AksNodePoolConfig).Assembly
        ]).ToAtsContext();
        var files = _generator.GenerateDistributedApplication(context);
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import json
            import typing
            import aspire_app

            assert typing.get_type_hints(aspire_app.AksNodePoolConfig) == {
                "name": str, "vmSize": str, "minCount": int, "maxCount": int,
                "mode": aspire_app.AksNodePoolMode, "osSku": str | None
            }
            client = aspire_app.AspireClient("unused")
            handle = aspire_app.Handle({"$handle": "aks", "$type": "Aspire.Hosting.Azure.Kubernetes/Aspire.Hosting.Azure.Kubernetes.AzureKubernetesEnvironmentResource"})
            results = []

            def configure(options):
                assert options["name"] in ("system", "workers")
                assert options["mode"] == ("System" if options["name"] == "system" else "User")
                assert options["vmSize"] == "Standard_D2s_v5"
                assert options["minCount"] == 1 and options["maxCount"] == 3
                assert options["osSku"] is None
                options["minCount"] = 2
                options["maxCount"] = 5
                options["osSku"] = "AzureLinux"

            def invoke_capability(capability_id, args, kwargs=None):
                assert capability_id in (
                    "Aspire.Hosting.Azure.Kubernetes/withSystemNodePool",
                    "Aspire.Hosting.Azure.Kubernetes/addNodePool",
                )
                callback = client._callback_registry[args["configure"]]
                name = args.get("name", "system")
                mode = "System" if name == "system" else "User"
                payload = json.loads(json.dumps({"p0": {
                    "name": name, "vmSize": "Standard_D2s_v5", "minCount": 1,
                    "maxCount": 3, "mode": mode, "osSku": None
                }}))
                result = callback(payload, client)
                assert json.loads(json.dumps(result)) == {"p0": {
                    "minCount": 2, "maxCount": 5, "osSku": "AzureLinux"
                }}
                results.append(result)
                return args["builder"]

            client.invoke_capability = invoke_capability
            resource = aspire_app.AzureKubernetesEnvironmentResource(handle, client)
            assert resource.with_system_node_pool(configure) is resource
            resource.add_node_pool("workers", configure)
            assert len(results) == 2
            """);
    }

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedCallback_WrapsGenericResourceBuilderHandleOnUnix()
        => GeneratedCallback_WrapsGenericResourceBuilderHandle("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedCallback_WrapsGenericResourceBuilderHandleOnWindows()
        => GeneratedCallback_WrapsGenericResourceBuilderHandle("python");

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedConstructor_PreservesFalsyOptionsOnUnix()
        => GeneratedConstructor_PreservesFalsyOptions("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedConstructor_PreservesFalsyOptionsOnWindows()
        => GeneratedConstructor_PreservesFalsyOptions("python");

    [Theory]
    [InlineData("list")]
    [InlineData("tuple")]
    [InlineData("range")]
    [InlineData("rejects_non_sequences")]
    [InlineData("readonly_mapping")]
    [InlineData("optional_sequence")]
    [InlineData("constructor_options")]
    [InlineData("defaultdict_options")]
    [InlineData("sequence_union")]
    [InlineData("mapping_union")]
    [InlineData("typed_dict_union")]
    [InlineData("typed_dict_union_validates_fields")]
    [InlineData("any_union")]
    [InlineData("callable_iterator")]
    [InlineData("constructor_callable_iterator")]
    [InlineData("callback_union_preserves_iterator")]
    [InlineData("standalone_export")]
    [InlineData("property_setter")]
    [InlineData("binary_values")]
    [InlineData("nested_sequence_union")]
    [InlineData("mutable_collection_round_trip")]
    [InlineData("dto_nested_collections")]
    [InlineData("union_validates_alternatives")]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedCollectionParameters_PreserveJsonShapeOnUnix(string scenario)
        => GeneratedCollectionParameters_PreserveJsonShape("python3", scenario);

    [Theory]
    [InlineData("list")]
    [InlineData("tuple")]
    [InlineData("range")]
    [InlineData("rejects_non_sequences")]
    [InlineData("readonly_mapping")]
    [InlineData("optional_sequence")]
    [InlineData("constructor_options")]
    [InlineData("defaultdict_options")]
    [InlineData("sequence_union")]
    [InlineData("mapping_union")]
    [InlineData("typed_dict_union")]
    [InlineData("typed_dict_union_validates_fields")]
    [InlineData("any_union")]
    [InlineData("callable_iterator")]
    [InlineData("constructor_callable_iterator")]
    [InlineData("callback_union_preserves_iterator")]
    [InlineData("standalone_export")]
    [InlineData("property_setter")]
    [InlineData("binary_values")]
    [InlineData("nested_sequence_union")]
    [InlineData("mutable_collection_round_trip")]
    [InlineData("dto_nested_collections")]
    [InlineData("union_validates_alternatives")]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedCollectionParameters_PreserveJsonShapeOnWindows(string scenario)
        => GeneratedCollectionParameters_PreserveJsonShape("python", scenario);

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedNullableReturns_PreserveJsonNullOnUnix()
        => GeneratedNullableReturns_PreserveJsonNull("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedNullableReturns_PreserveJsonNullOnWindows()
        => GeneratedNullableReturns_PreserveJsonNull("python");

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task GeneratedCode_PreservesUnicodeWithLegacyStdinEncodingOnUnix()
        => GeneratedCode_PreservesUnicodeWithLegacyStdinEncoding("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task GeneratedCode_PreservesUnicodeWithLegacyStdinEncodingOnWindows()
        => GeneratedCode_PreservesUnicodeWithLegacyStdinEncoding("python");

    private Task GeneratedCollectionParameters_PreserveJsonShape(string pythonExecutable, string scenario)
    {
        var context = CreateContextWithCollectionCapabilities();
        var files = _generator.GenerateDistributedApplication(context);
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            $"scenario = '{scenario}'{Environment.NewLine}" +
            """
            import json
            import typing
            from collections import defaultdict
            from types import MappingProxyType
            import aspire_app

            client = aspire_app.AspireClient("unused")
            handle = aspire_app.Handle({
                "$handle": "resource",
                "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ExecutableResource",
            })
            calls = []

            class Socket:
                def sendall(self, message):
                    # Stub the reply at the socket so the real client still encodes the request.
                    header, payload = message.split(b"\r\n\r\n", 1)
                    assert header == f"Content-Length: {len(payload)}".encode()
                    request = json.loads(payload)
                    assert request["method"] == "invokeCapability"
                    capability, args = request["params"]
                    calls.append((capability, args))
                    client._pending_results[request["id"]] = (args.get("builder"), None)
                    client._pending_requests[request["id"]].set()

            client._socket = Socket()
            client._connected = True
            resource = aspire_app.ExecutableResource(handle, client)
            items = ["build", "restore"]
            options = {"build": "debug", "restore": "cached"}

            class CallableIterator:
                def __init__(self):
                    self.items = iter(items)

                def __iter__(self):
                    return self

                def __next__(self):
                    return next(self.items)

                def __call__(self, context):
                    return list(self)

            def assert_type_error(action, message):
                try:
                    action()
                except TypeError as error:
                    assert str(error) == message, str(error)
                else:
                    raise AssertionError(f"Expected TypeError: {message}")

            def sequence_error(name, kind):
                return f"'{name}' expects a sequence such as a list or tuple, not {kind}"

            if scenario == "rejects_non_sequences":
                generator = (item for item in items)
                for value, kind in (
                    (generator, "a generator"),
                    (iter(items), "a list_iterator"),
                    (set(items), "a set"),
                    (options, "a dict"),
                    ("build", "a str"),
                    (CallableIterator(), "a CallableIterator"),
                ):
                    assert_type_error(lambda: resource.with_args(value), sequence_error("args", kind))
                assert next(generator) == items[0]
                assert calls == [], calls
            elif scenario == "defaultdict_options":
                hidden_options = defaultdict(int)
                aspire_app.ExecutableResource(handle, client, hidden_on_completion=hidden_options)
                assert calls == [("Aspire.Hosting/withHiddenOnCompletion", {
                    "builder": handle.to_json(),
                    "exitCode": None,
                    "exitCodes": None,
                })], calls
                assert not hidden_options, hidden_options
            elif scenario == "sequence_union":
                assert resource.with_iterable_union(tuple(items)) is resource
                assert_type_error(
                    lambda: resource.with_iterable_union(item for item in items), sequence_error("items", "a generator"))
                assert calls == [("Tests/withIterableUnion", {
                    "builder": handle.to_json(),
                    "items": items,
                })], calls
            elif scenario == "mapping_union":
                resource.with_mapping_union(options)
                resource.with_reversed_mapping_union(MappingProxyType(options))
                resource.with_mapping_union({"build": 1})
                resource.with_mapping_union(tuple(items))
                assert_type_error(
                    lambda: resource.with_mapping_union(iter(items)),
                    "'items' expects a sequence such as a list or tuple or a mapping such as a dict, not a list_iterator")
                assert calls == [
                    ("Tests/withMappingUnion", {"builder": handle.to_json(), "items": options}),
                    ("Tests/withReversedMappingUnion", {"builder": handle.to_json(), "items": options}),
                    ("Tests/withMappingUnion", {"builder": handle.to_json(), "items": {"build": 1}}),
                    ("Tests/withMappingUnion", {"builder": handle.to_json(), "items": items}),
                ], calls
            elif scenario == "typed_dict_union":
                config = {"name": "build"}
                resource.with_typed_dict_union(MappingProxyType(config))
                resource.with_typed_dict_union(tuple(items))
                assert_type_error(
                    lambda: resource.with_typed_dict_union(item for item in items),
                    "'items' expects a sequence such as a list or tuple or a mapping matching TestConfigDto, not a generator")
                assert calls == [
                    ("Tests/withTypedDictUnion", {"builder": handle.to_json(), "items": config}),
                    ("Tests/withTypedDictUnion", {"builder": handle.to_json(), "items": items}),
                ], calls
            elif scenario == "typed_dict_union_validates_fields":
                class Config(typing.TypedDict):
                    name: str
                    aliases: typing.NotRequired[typing.Sequence[str]]

                union = typing.Sequence[str] | Config
                error = "'items' expects a sequence such as a list or tuple or a mapping matching Config, not a dict"
                assert aspire_app._normalize_argument({"name": "build"}, union, "items") == {"name": "build"}
                assert aspire_app._normalize_argument({"name": "build", "aliases": ("a",)}, union, "items") == {
                    "name": "build", "aliases": ["a"],
                }
                assert_type_error(lambda: aspire_app._normalize_argument({"aliases": ["build"]}, union, "items"), error)
                assert_type_error(
                    lambda: aspire_app._normalize_argument({"name": "build", "aliases": [1]}, union, "items"), error)
                assert_type_error(
                    lambda: resource.with_typed_dict_union({"name": 7}),
                    "'items' expects a sequence such as a list or tuple or a mapping matching TestConfigDto, not a dict")
                assert calls == [], calls
            elif scenario == "any_union":
                mixed_items = ["build", 1, {"restore": (None,)}]
                resource.with_any_union(tuple(mixed_items))
                resource.with_any_union(1)
                assert_type_error(
                    lambda: resource.with_any_union(item for item in mixed_items), sequence_error("items", "a generator"))
                assert_type_error(lambda: resource.with_any_union([{1, 2}]), sequence_error("items", "a set"))
                assert calls == [
                    ("Tests/withAnyUnion", {"builder": handle.to_json(), "items": ["build", 1, {"restore": [None]}]}),
                    ("Tests/withAnyUnion", {"builder": handle.to_json(), "items": 1}),
                ], calls
            elif scenario == "callable_iterator":
                assert_type_error(lambda: resource.with_args(CallableIterator()), sequence_error("args", "a CallableIterator"))
                assert_type_error(
                    lambda: resource.with_iterable_union(CallableIterator()), sequence_error("items", "a CallableIterator"))
                callback = CallableIterator()
                resource.with_callable_union(callback)
                [(capability, args)] = calls
                assert capability == "Tests/withCallableUnion", calls
                assert args["items"].startswith("callback_"), args
                assert next(callback) == items[0]
            elif scenario == "constructor_callable_iterator":
                aspire_app.ExecutableResource(
                    handle, client, args=tuple(items), args_callback=CallableIterator(),
                    pipeline_step_factory={"step_name": "deploy", "callback": CallableIterator(), "depends_on": items},
                )
                [(capability, args), (callback_capability, callback_args), (step_capability, step_args)] = calls
                assert (capability, args) == ("Aspire.Hosting/withArgs", {
                    "builder": handle.to_json(), "args": items,
                }), calls
                assert callback_capability == "Aspire.Hosting/withArgsCallback", calls
                assert step_capability == "Aspire.Hosting/withPipelineStepFactory", calls
                assert step_args["dependsOn"] == items, calls
                for callback_id in (callback_args["callback"], step_args["callback"]):
                    assert client._callback_registry[callback_id]({"p0": None}, client) == items
                rejected = CallableIterator()
                assert_type_error(
                    lambda: aspire_app.ExecutableResource(handle, client, pipeline_step_factory={
                        "step_name": "deploy", "callback": CallableIterator(), "depends_on": rejected,
                    }),
                    "Invalid type for option 'pipeline_step_factory'. "
                    "Expected: (str, Callable[[PipelineStepContext], None]) or PipelineStepFactoryParameters")
                assert list(rejected) == items
                for invalid_args in (["build", 42], (item for item in items), CallableIterator()):
                    assert_type_error(
                        lambda: aspire_app.ExecutableResource(handle, client, args=invalid_args),
                        "Invalid type for option 'args'. Expected: Sequence[str]")
                assert len(calls) == 3, calls
            elif scenario == "callback_union_preserves_iterator":
                callback = CallableIterator()
                resource.with_collection_or_callback(callback)
                aspire_app.ExecutableResource(handle, client, collection_or_callback=CallableIterator())
                assert len(calls) == 2, calls
                for capability, args in calls:
                    assert capability == "Tests/withCollectionOrCallback", calls
                    assert args["items"].startswith("callback_"), args
                    assert client._callback_registry[args["items"]]({"p0": None}, client) == items
            elif scenario == "standalone_export":
                aspire_app.send_collection(client)
                aspire_app.send_collection(client, tuple(items))
                assert_type_error(
                    lambda: aspire_app.send_collection(client, (item for item in items)), sequence_error("items", "a generator"))
                assert calls == [
                    ("Tests/sendCollection", {}),
                    ("Tests/sendCollection", {"items": items}),
                ], calls
            elif scenario == "property_setter":
                resource.collection = tuple(items)

                def assign_generator():
                    resource.collection = (item for item in items)

                assert_type_error(assign_generator, sequence_error("value", "a generator"))
                assert calls == [("Tests/setCollection", {
                    "context": handle.to_json(),
                    "value": items,
                })], calls
            elif scenario == "binary_values":
                resource.with_any_union([b"a", bytearray(b"b")])
                resource.with_collection_or_callback(b"ab")
                assert calls == [
                    ("Tests/withAnyUnion", {"builder": handle.to_json(), "items": ["YQ==", "Yg=="]}),
                    ("Tests/withCollectionOrCallback", {"builder": handle.to_json(), "items": "YWI="}),
                ], calls
                normalized = aspire_app._normalize_argument({"key": b"a"}, typing.Mapping[str, typing.Any], "items")
                assert json.dumps(normalized, cls=aspire_app._AspireJSONEncoder) == '{"key": "YQ=="}', normalized
            elif scenario == "nested_sequence_union":
                for union in (
                    typing.Sequence[str] | typing.Mapping[str, typing.Sequence[str]],
                    typing.Mapping[str, typing.Sequence[str]] | typing.Sequence[str],
                ):
                    assert aspire_app._normalize_argument({"catalog": tuple(items)}, union, "items") == {"catalog": items}
                    assert aspire_app._normalize_argument(tuple(items), union, "items") == items
                    assert_type_error(
                        lambda: aspire_app._normalize_argument({"catalog": iter(items)}, union, "items"),
                        sequence_error("items", "a list_iterator"))
                union = typing.Sequence[typing.Sequence[typing.Sequence[int]]] | typing.Sequence[typing.Sequence[int]]
                assert aspire_app._normalize_argument([(1, 2)], union, "items") == [[1, 2]]
                assert aspire_app._normalize_argument(([(1, 2)],), union, "items") == [[[1, 2]]]
                assert_type_error(
                    lambda: aspire_app._normalize_argument([iter([1, 2])], union, "items"),
                    sequence_error("items", "a list_iterator"))
            elif scenario == "dto_nested_collections":
                resource.with_process_command("test", "Test", {
                    "successExitCodes": range(2),
                    "environmentVariables": MappingProxyType(options),
                    "createProcessSpec": CallableIterator(),
                })
                aspire_app.ExecutableResource(
                    handle, client, process_command=("test", "Test", {"successExitCodes": (0, 1)}))
                assert_type_error(
                    lambda: resource.with_process_command("test", "Test", {"arguments": (item for item in items)}),
                    sequence_error("options", "a generator"))
                [(capability, args), (constructor_capability, constructor_args)] = calls
                assert capability == constructor_capability == "Aspire.Hosting/withProcessCommand", calls
                spec_callback = args["options"].pop("createProcessSpec")
                assert spec_callback.startswith("callback_"), args
                assert args["options"] == {"successExitCodes": [0, 1], "environmentVariables": options}, args
                assert constructor_args["options"] == {"successExitCodes": [0, 1]}, constructor_args
            elif scenario == "union_validates_alternatives":
                union = typing.Sequence[str] | typing.Sequence[typing.Sequence[int]]
                assert aspire_app._normalize_argument([range(2)], union, "items") == [[0, 1]]
                assert aspire_app._normalize_argument(("a",), union, "items") == ["a"]
                # No alternative validates, so the first shape that fits is sent for the server to reject.
                assert aspire_app._normalize_argument([1.5], union, "items") == [1.5]

                class CallableList(list):
                    def __call__(self, context):
                        return list(self)

                resource.with_collection_or_callback(CallableList(items))
                resource.with_collection_or_callback(CallableList([1, 2]))
                [(_, callback_args), (_, list_args)] = calls
                assert client._callback_registry[callback_args["items"]]({"p0": None}, client) == items
                assert list_args["items"] == [1, 2], list_args
            elif scenario == "mutable_collection_round_trip":
                context = aspire_app.TestMutableCollectionContext(handle, client)
                counts_handle = aspire_app.Handle({"$handle": "counts", "$type": "Aspire.Hosting/Dict<String,Int32>"})
                tags_handle = aspire_app.Handle({"$handle": "tags", "$type": "Aspire.Hosting/List<String>"})
                context.counts = aspire_app.AspireDict(counts_handle, client)
                context.tags = aspire_app.AspireList(tags_handle, client)
                setter_prefix = "Aspire.Hosting.CodeGeneration.TypeScript.Tests.TestTypes/TestMutableCollectionContext"
                assert calls == [
                    (f"{setter_prefix}.setCounts", {"context": handle.to_json(), "value": counts_handle.to_json()}),
                    (f"{setter_prefix}.setTags", {"context": handle.to_json(), "value": tags_handle.to_json()}),
                ], calls
            elif scenario == "readonly_mapping":
                command_service = aspire_app.ResourceCommandService(handle, client)
                command_service.execute_command("app", "restart", arguments=MappingProxyType(options))
                assert_type_error(
                    lambda: command_service.execute_command("app", "restart", arguments=list(options.items())),
                    "'arguments' expects a mapping such as a dict, not a list")
                assert calls == [("Aspire.Hosting/executeResourceCommand", {
                    "resourceCommandService": handle.to_json(),
                    "resource": "app",
                    "commandName": "restart",
                    "arguments": options,
                })], calls
            elif scenario in ("optional_sequence", "constructor_options"):
                callback = CallableIterator()
                if scenario == "optional_sequence":
                    assert resource.with_pipeline_step_factory(
                        "deploy", callback, depends_on=tuple(items), tags=("release",),
                    ) is resource
                else:
                    resource = aspire_app.ExecutableResource(handle, client, pipeline_step_factory=MappingProxyType({
                        "step_name": "deploy",
                        "callback": callback,
                        "depends_on": tuple(items),
                        "tags": ("release",),
                    }))
                [(capability, args)] = calls
                assert capability == "Aspire.Hosting/withPipelineStepFactory", calls
                assert args["builder"] == resource.handle.to_json() == handle.to_json(), args
                assert args["stepName"] == "deploy", args
                assert args["callback"].startswith("callback_"), args
                assert args["dependsOn"] == items, args
                assert args["tags"] == ["release"], args
            else:
                args = {
                    "list": lambda: items,
                    "tuple": lambda: tuple(items),
                    "range": lambda: range(2),
                }[scenario]()
                assert resource.with_args(args) is resource
                [(capability, payload)] = calls
                assert capability == "Aspire.Hosting/withArgs", calls
                assert payload["builder"] == handle.to_json(), payload
                assert payload["args"] == ([0, 1] if scenario == "range" else items), payload
            """);
    }

    private Task GeneratedCode_PreservesUnicodeWithLegacyStdinEncoding(string pythonExecutable)
    {
        var files = _generator.GenerateDistributedApplication(CreateContextFromTestAssembly());
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import sys
            import aspire_app

            assert sys.stdin.encoding == "cp1252"
            assert aspire_app.TestConfigs.UnicodeGreeting == "\u4f60\u597d\u3053\u3093\u306b\u3061\u306f"
            """,
            standardIoEncoding: "cp1252:surrogateescape");
    }

    private Task GeneratedNullableReturns_PreserveJsonNull(string pythonExecutable)
    {
        var files = _generator.GenerateDistributedApplication(CreateContextFromBothAssemblies());
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import json
            import typing
            import aspire_app

            client = aspire_app.AspireClient("unused")
            handle = aspire_app.Handle({"$handle": "resource", "$type": "unused"})
            context = aspire_app.TestReturnValueContext(handle, client)
            parameter = aspire_app.ParameterResource(handle, client)

            for method in (
                context.get_nullable_string,
                context.get_nullable_string_task,
                context.get_nullable_string_value_task,
                parameter.try_get_current_value,
            ):
                assert typing.get_type_hints(method)["return"] == str | None
                for response in ('null', '""', '"value"'):
                    client.invoke_capability = lambda *args, **kwargs: json.loads(response)
                    assert method() == json.loads(response)

            for method in (context.get_string, context.get_string_task, context.get_string_value_task):
                assert typing.get_type_hints(method)["return"] is str
            """);
    }

    private Task GeneratedConstructor_PreservesFalsyOptions(string pythonExecutable)
    {
        var files = _generator.GenerateDistributedApplication(CreateContextFromBothAssemblies());
        return ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import aspire_app

            client = aspire_app.AspireClient("unused")
            invocations = []

            def invoke_capability(capability_id, args, kwargs=None):
                invocations.append((capability_id, args))
                resource_types = {
                    "Aspire.Hosting/addParameter": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ParameterResource",
                    "Aspire.Hosting.CodeGeneration.Python.Tests/addTestRedis":
                        "Aspire.Hosting.CodeGeneration.Python.Tests/Aspire.Hosting.CodeGeneration.TypeScript.Tests.TestTypes.TestRedisResource",
                }
                if capability_id in resource_types:
                    return aspire_app._wrap_if_handle(
                        {"$handle": "resource", "$type": resource_types[capability_id]}, client, kwargs
                    )
                return args["builder"]

            client.invoke_capability = invoke_capability
            builder = aspire_app.DistributedApplicationBuilder(client, {})

            for options in ({}, {"as_required": None}, {"as_required": False}, {"as_optional": None}, {"as_optional": False}):
                invocations.clear()
                builder.add_parameter("api-key", **options)
                assert [call[0] for call in invocations] == ["Aspire.Hosting/addParameter"], invocations

            for option, capability in (("as_optional", "Aspire.Hosting/asOptional"), ("as_required", "Aspire.Hosting/asRequired")):
                invocations.clear()
                builder.add_parameter("api-key", **{option: True})
                assert [call[0] for call in invocations] == [
                    "Aspire.Hosting/addParameter",
                    capability,
                ], invocations

            invocations.clear()
            builder.add_parameter("api-key", description="")
            assert invocations[-1][0] == "Aspire.Hosting/withDescription", invocations
            assert invocations[-1][1]["description"] == "", invocations

            invocations.clear()
            builder.add_test_redis("cache", image_tag="")
            assert invocations[-1][0] == "Aspire.Hosting/withImageTag", invocations
            assert invocations[-1][1]["tag"] == "", invocations

            invocations.clear()
            aspire_app.ProjectResource(
                aspire_app.Handle({"$handle": "project", "$type": "unused"}),
                client,
                replicas=0,
            )
            assert len(invocations) == 1, invocations
            assert invocations[0][0] == "Aspire.Hosting/withReplicas", invocations
            assert invocations[0][1]["replicas"] == 0, invocations

            for value in (False, None):
                invocations.clear()
                builder.add_test_redis("cache", optional_string=value, persistence=value)
                assert [call[0] for call in invocations] == [
                    "Aspire.Hosting.CodeGeneration.Python.Tests/addTestRedis",
                ], invocations

            for value in ({}, True):
                invocations.clear()
                builder.add_test_redis("cache", optional_string=value)
                assert [call[0] for call in invocations] == [
                    "Aspire.Hosting.CodeGeneration.Python.Tests/addTestRedis",
                    "Aspire.Hosting.CodeGeneration.Python.Tests/withOptionalString",
                ], invocations
            """);
    }

    private async Task GeneratedCallback_WrapsGenericResourceBuilderHandle(string pythonExecutable)
    {
        var files = _generator.GenerateDistributedApplication(CreateContextFromTestAssembly());
        await ExecuteGeneratedPythonAsync(pythonExecutable, files["aspire_app.py"],
            """
            import aspire_app

            client = aspire_app.AspireClient("unused")
            invocations = []

            def invoke_capability(capability_id, args, kwargs=None):
                invocations.append(capability_id)
                if capability_id.endswith("/withPythonBuilderCallback"):
                    callback = client._callback_registry[args["configure"]]
                    callback({
                        "p0": {
                            "$handle": "callback-resource",
                            "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.IResourceBuilder`1[[Aspire.Hosting.CodeGeneration.TypeScript.Tests.TestTypes.TestRedisResource, Aspire.Hosting.CodeGeneration.Python.Tests, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null]]"
                        }
                    }, client)
                return args["builder"]

            client.invoke_capability = invoke_capability
            resource = aspire_app.TestRedisResource(
                aspire_app.Handle({
                    "$handle": "resource",
                    "$type": "Aspire.Hosting.CodeGeneration.Python.Tests/Aspire.Hosting.CodeGeneration.TypeScript.Tests.TestTypes.TestRedisResource"
                }),
                client
            )
            resource.with_python_builder_callback(lambda configured: configured.with_persistence())

            assert invocations == [
                "Aspire.Hosting.CodeGeneration.Python.Tests/withPythonBuilderCallback",
                "Aspire.Hosting.CodeGeneration.Python.Tests/withPersistence",
            ]
            """);
    }

    private static async Task ExecuteGeneratedPythonAsync(string pythonExecutable, string module, string script, string? standardIoEncoding = null)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(pythonExecutable)
        {
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        if (standardIoEncoding is not null)
        {
            process.StartInfo.Environment["PYTHONIOENCODING"] = standardIoEncoding;
        }
        process.StartInfo.ArgumentList.Add("-c");
        process.StartInfo.ArgumentList.Add(
            """
            import sys
            import types

            module = types.ModuleType("aspire_app")
            sys.modules["aspire_app"] = module
            # Compile source bytes as UTF-8, independent of the platform's stdin text encoding.
            exec(compile(sys.stdin.buffer.read(), "aspire_app.py", "exec"), module.__dict__)

            """ + Environment.NewLine + script);
        process.Start();
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(module);
        process.StandardInput.Close();
        await process.WaitForExitAsync();

        Assert.True(
            process.ExitCode == 0,
            $"Python validation failed.{Environment.NewLine}{await standardOutput}{await standardError}");
    }

    private static List<AtsCapabilityInfo> ScanCapabilitiesFromTestAssembly()
    {
        var testAssembly = LoadTestAssembly();

        // Scan capabilities from the test assembly
        var result = AtsCapabilityScanner.ScanAssembly(testAssembly);
        return result.Capabilities;
    }

    private static AtsContext CreateContextFromTestAssembly()
    {
        var testAssembly = LoadTestAssembly();

        // Scan capabilities from the test assembly
        var result = AtsCapabilityScanner.ScanAssembly(testAssembly);
        return result.ToAtsContext();
    }

    private static Assembly LoadTestAssembly()
    {
        // Get the test assembly at runtime (TypeScript tests assembly has the TestTypes)
        return typeof(TestRedisResource).Assembly;
    }

    private static List<AtsCapabilityInfo> ScanCapabilitiesFromHostingAssembly()
    {
        var hostingAssembly = typeof(DistributedApplication).Assembly;
        var result = AtsCapabilityScanner.ScanAssembly(hostingAssembly);
        return result.Capabilities;
    }

    private static List<AtsCapabilityInfo> ScanCapabilitiesFromBothAssemblies()
    {
        var (testAssembly, hostingAssembly) = LoadBothAssemblies();

        // Use ScanAssemblies for proper cross-assembly expansion
        var result = AtsCapabilityScanner.ScanAssemblies([hostingAssembly, testAssembly]);
        return result.Capabilities;
    }

    private static AtsContext CreateContextFromBothAssemblies()
    {
        var (testAssembly, hostingAssembly) = LoadBothAssemblies();

        // Use ScanAssemblies for proper cross-assembly expansion and enum collection
        var result = AtsCapabilityScanner.ScanAssemblies([hostingAssembly, testAssembly]);
        return result.ToAtsContext();
    }

    private static (Assembly testAssembly, Assembly hostingAssembly) LoadBothAssemblies()
    {
        var testAssembly = typeof(TestRedisResource).Assembly;
        var hostingAssembly = typeof(DistributedApplication).Assembly;
        return (testAssembly, hostingAssembly);
    }

    private static AtsContext CreateContextWithKeywordParameter()
    {
        var resourceType = new AtsTypeRef
        {
            TypeId = "Tests/KeywordResource",
            ClrType = typeof(KeywordResource),
            Category = AtsTypeCategory.Handle
        };

        return new AtsContext
        {
            Capabilities =
            [
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/withFrom",
                    MethodName = "withFrom",
                    Parameters =
                    [
                        new AtsParameterInfo
                        {
                            Name = "builder",
                            Type = resourceType
                        },
                        new AtsParameterInfo
                        {
                            Name = "from",
                            Type = new AtsTypeRef
                            {
                                TypeId = AtsConstants.String,
                                Category = AtsTypeCategory.Primitive
                            }
                        }
                    ],
                    ReturnType = resourceType,
                    TargetTypeId = resourceType.TypeId,
                    TargetType = resourceType,
                    TargetParameterName = "builder",
                    ExpandedTargetTypes = [resourceType],
                    ReturnsBuilder = true,
                    CapabilityKind = AtsCapabilityKind.Method
                }
            ],
            HandleTypes =
            [
                new AtsTypeInfo
                {
                    AtsTypeId = resourceType.TypeId,
                    ClrType = typeof(KeywordResource)
                }
            ],
            DtoTypes = [],
            EnumTypes = []
        };
    }

    private static AtsContext CreateContextWithAcronymIdentifiers()
    {
        var resourceType = new AtsTypeRef
        {
            TypeId = "Tests/AcronymResource",
            ClrType = typeof(AcronymResource),
            Category = AtsTypeCategory.Handle
        };

        return new AtsContext
        {
            Capabilities =
            [
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/withSomethingAI",
                    MethodName = "withSomethingAI",
                    Parameters =
                    [
                        new AtsParameterInfo
                        {
                            Name = "builder",
                            Type = resourceType
                        },
                        new AtsParameterInfo
                        {
                            Name = "somethingAI",
                            Type = new AtsTypeRef
                            {
                                TypeId = AtsConstants.String,
                                Category = AtsTypeCategory.Primitive
                            }
                        }
                    ],
                    ReturnType = resourceType,
                    TargetTypeId = resourceType.TypeId,
                    TargetType = resourceType,
                    TargetParameterName = "builder",
                    ExpandedTargetTypes = [resourceType],
                    ReturnsBuilder = true,
                    CapabilityKind = AtsCapabilityKind.Method
                }
            ],
            HandleTypes =
            [
                new AtsTypeInfo
                {
                    AtsTypeId = resourceType.TypeId,
                    ClrType = typeof(AcronymResource)
                }
            ],
            DtoTypes = [],
            EnumTypes = []
        };
    }

    private static AtsContext CreateContextWithGenericInheritance()
    {
        var genericBaseType = typeof(GenericBaseResource<GenericTypeArgument<int, string>>);
        var genericInterfaceType = typeof(IGenericResource<GenericTypeArgument<int, string>>);

        var genericBaseTypeRef = new AtsTypeRef
        {
            TypeId = genericBaseType.AssemblyQualifiedName!,
            ClrType = genericBaseType,
            Category = AtsTypeCategory.Handle
        };

        var genericInterfaceTypeRef = new AtsTypeRef
        {
            TypeId = genericInterfaceType.AssemblyQualifiedName!,
            ClrType = genericInterfaceType,
            Category = AtsTypeCategory.Handle,
            IsInterface = true
        };

        var resourceType = new AtsTypeRef
        {
            TypeId = "Tests/GenericResource",
            ClrType = typeof(GenericResource),
            Category = AtsTypeCategory.Handle,
            BaseType = genericBaseTypeRef,
            ImplementedInterfaces = [genericInterfaceTypeRef]
        };

        return new AtsContext
        {
            Capabilities =
            [
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/configureGenericResource",
                    MethodName = "configureGenericResource",
                    Parameters =
                    [
                        new AtsParameterInfo
                        {
                            Name = "builder",
                            Type = resourceType
                        }
                    ],
                    ReturnType = new AtsTypeRef
                    {
                        TypeId = AtsConstants.Void,
                        Category = AtsTypeCategory.Primitive
                    },
                    TargetTypeId = resourceType.TypeId,
                    TargetType = resourceType,
                    TargetParameterName = "builder",
                    ExpandedTargetTypes = [resourceType],
                    CapabilityKind = AtsCapabilityKind.Method
                }
            ],
            HandleTypes =
            [
                new AtsTypeInfo
                {
                    AtsTypeId = resourceType.TypeId,
                    ClrType = typeof(GenericResource),
                    BaseTypeHierarchy = [genericBaseTypeRef],
                    ImplementedInterfaces = [genericInterfaceTypeRef]
                },
                new AtsTypeInfo
                {
                    AtsTypeId = genericBaseTypeRef.TypeId,
                    ClrType = genericBaseType
                },
                new AtsTypeInfo
                {
                    AtsTypeId = genericInterfaceTypeRef.TypeId,
                    ClrType = genericInterfaceType,
                    IsInterface = true
                }
            ],
            DtoTypes = [],
            EnumTypes = []
        };
    }

    private static AtsContext CreateContextWithCollectionCapabilities()
    {
        var context = CreateContextFromBothAssemblies();
        var resource = new AtsTypeRef
        {
            TypeId = "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ExecutableResource",
            ClrType = typeof(ExecutableResource),
            Category = AtsTypeCategory.Handle
        };

        var strings = SequenceOf(AtsConstants.String);
        var mapping = new AtsTypeRef
        {
            TypeId = "Tests/StringMapping",
            Category = AtsTypeCategory.Dict,
            IsReadOnly = true,
            KeyType = Primitive(AtsConstants.String),
            ValueType = Primitive(AtsConstants.String)
        };
        var dto = new AtsTypeRef { TypeId = "Tests/TestConfigDto", Category = AtsTypeCategory.Dto };
        var none = Primitive(AtsConstants.Void);
        var callback = new AtsTypeRef { TypeId = "Tests/CollectionCallback", Category = AtsTypeCategory.Callback };

        return new AtsContext
        {
            Capabilities =
            [
                .. context.Capabilities,
                CollectionMethod("withIterableUnion", UnionOf(SequenceOf(AtsConstants.Number), strings)),
                CollectionMethod("withMappingUnion", UnionOf(strings, mapping)),
                CollectionMethod("withReversedMappingUnion", UnionOf(mapping, strings)),
                CollectionMethod("withTypedDictUnion", UnionOf(strings, dto)),
                CollectionMethod("withAnyUnion", UnionOf(SequenceOf(AtsConstants.Any), Primitive(AtsConstants.Number))),
                CollectionMethod("withCallableUnion", UnionOf(callback, strings)),
                CollectionMethod("withCollectionOrCallback", UnionOf(SequenceOf(AtsConstants.Number), callback)),
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/sendCollection",
                    MethodName = "sendCollection",
                    Parameters = [new AtsParameterInfo { Name = "items", Type = strings, IsOptional = true }],
                    ReturnType = none
                },
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/getCollection",
                    MethodName = "collection",
                    Parameters = [new AtsParameterInfo { Name = "context", Type = resource }],
                    ReturnType = strings,
                    TargetTypeId = resource.TypeId,
                    TargetType = resource,
                    TargetParameterName = "context",
                    ExpandedTargetTypes = [resource],
                    CapabilityKind = AtsCapabilityKind.PropertyGetter
                },
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/setCollection",
                    MethodName = "setCollection",
                    Parameters =
                    [
                        new AtsParameterInfo { Name = "context", Type = resource },
                        new AtsParameterInfo { Name = "value", Type = strings }
                    ],
                    ReturnType = none,
                    TargetTypeId = resource.TypeId,
                    TargetType = resource,
                    TargetParameterName = "context",
                    ExpandedTargetTypes = [resource],
                    CapabilityKind = AtsCapabilityKind.PropertySetter
                }
            ],
            HandleTypes = context.HandleTypes,
            DtoTypes =
            [
                .. context.DtoTypes,
                new AtsDtoTypeInfo
                {
                    Name = "TestConfigDto",
                    TypeId = dto.TypeId,
                    Properties = [new AtsDtoPropertyInfo { Name = "Name", Type = Primitive(AtsConstants.String) }]
                }
            ],
            EnumTypes = context.EnumTypes,
            ExportedValues = context.ExportedValues
        };

        AtsCapabilityInfo CollectionMethod(string name, AtsTypeRef type) => new()
        {
            CapabilityId = $"Tests/{name}",
            MethodName = name,
            Parameters =
            [
                new AtsParameterInfo { Name = "builder", Type = resource },
                new AtsParameterInfo { Name = "items", Type = type }
            ],
            ReturnType = resource,
            TargetTypeId = resource.TypeId,
            TargetType = resource,
            TargetParameterName = "builder",
            ExpandedTargetTypes = [resource],
            ReturnsBuilder = true,
            CapabilityKind = AtsCapabilityKind.Method
        };

        static AtsTypeRef UnionOf(params AtsTypeRef[] types) => new()
        {
            TypeId = $"Tests/UnionOf{string.Join("+", types.Select(type => type.TypeId))}",
            Category = AtsTypeCategory.Union,
            UnionTypes = types
        };

        static AtsTypeRef SequenceOf(string typeId) => new()
        {
            TypeId = $"Tests/SequenceOf{typeId}",
            Category = AtsTypeCategory.Array,
            ElementType = Primitive(typeId)
        };

        static AtsTypeRef Primitive(string typeId) => new() { TypeId = typeId, Category = AtsTypeCategory.Primitive };
    }

    private static AtsContext CreateContextWithNullableUnionParameters()
    {
        var unionType = new AtsTypeRef
        {
            TypeId = "Tests/NullableUnion",
            Category = AtsTypeCategory.Union,
            UnionTypes =
            [
                new AtsTypeRef
                {
                    TypeId = "Tests/NestedNullableUnion",
                    Category = AtsTypeCategory.Union,
                    UnionTypes =
                    [
                        new AtsTypeRef
                        {
                            TypeId = AtsConstants.Number,
                            Category = AtsTypeCategory.Primitive,
                            IsNullable = true
                        }
                    ]
                },
                new AtsTypeRef
                {
                    TypeId = AtsConstants.String,
                    Category = AtsTypeCategory.Primitive
                }
            ]
        };

        return new AtsContext
        {
            Capabilities =
            [
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests/withNullableUnions",
                    MethodName = "withNullableUnions",
                    Parameters =
                    [
                        new AtsParameterInfo
                        {
                            Name = "optionalUnion",
                            Type = unionType,
                            IsOptional = true
                        },
                        new AtsParameterInfo
                        {
                            Name = "nullableUnion",
                            Type = unionType,
                            IsOptional = true,
                            IsNullable = true,
                            DefaultValue = 1
                        },
                        new AtsParameterInfo
                        {
                            Name = "nullableItems",
                            Type = new AtsTypeRef
                            {
                                TypeId = "Tests/NullableItems",
                                Category = AtsTypeCategory.Array,
                                ElementType = new AtsTypeRef
                                {
                                    TypeId = AtsConstants.Number,
                                    Category = AtsTypeCategory.Primitive,
                                    IsNullable = true
                                }
                            },
                            IsOptional = true
                        }
                    ],
                    ReturnType = new AtsTypeRef
                    {
                        TypeId = AtsConstants.Void,
                        Category = AtsTypeCategory.Primitive
                    },
                    CapabilityKind = AtsCapabilityKind.Method
                }
            ],
            HandleTypes = [],
            DtoTypes = [],
            EnumTypes = []
        };
    }

    [Fact]
    public void GeneratedCode_DisambiguatesParameterMappingsWhenCapabilityIdMatchesMethodName()
    {
        // A capability declared with a bare [AspireExport] has a capability ID whose trailing segment
        // is its method name, so the capability-ID fallback collapses onto the method name it was
        // meant to escape. Builder classes are emitted in name order, so CollidingAlphaResource
        // claims VolumeParameters and the bare CollidingBetaResource capability has to be qualified
        // by its declaring namespace. Snapshot coverage cannot reach this: the shipped volume
        // capabilities happen to emit in the opposite order.
        var files = _generator.GenerateDistributedApplication(CreateContextWithCollidingParameterMappings());

        // The generator composes output with StringBuilder.AppendLine, which writes Environment.NewLine,
        // so the raw text is CRLF on Windows and LF elsewhere. Normalize before matching the multi-line
        // expectations below, which assert exact field order and so cannot be collapsed to single lines.
        var aspirePy = files["aspire_app.py"].ReplaceLineEndings("\n");

        Assert.Contains("class VolumeParameters(typing.TypedDict, total=False):\n    target: typing.Required[str]\n    name: typing.Required[str]\n    env: typing.Required[str]\n    is_read_only: bool", aspirePy);
        Assert.Contains("class TestsBetaVolumeParameters(typing.TypedDict, total=False):\n    target: typing.Required[str]\n    name: str\n    is_read_only: bool", aspirePy);
    }

    private static AtsContext CreateContextWithCollidingParameterMappings()
    {
        var stringType = new AtsTypeRef
        {
            TypeId = AtsConstants.String,
            Category = AtsTypeCategory.Primitive
        };

        var boolType = new AtsTypeRef
        {
            TypeId = AtsConstants.Boolean,
            Category = AtsTypeCategory.Primitive
        };

        var projectType = new AtsTypeRef
        {
            TypeId = "Tests/CollidingAlphaResource",
            ClrType = typeof(CollidingAlphaResource),
            Category = AtsTypeCategory.Handle
        };

        var containerType = new AtsTypeRef
        {
            TypeId = "Tests/CollidingBetaResource",
            ClrType = typeof(CollidingBetaResource),
            Category = AtsTypeCategory.Handle
        };

        return new AtsContext
        {
            Capabilities =
            [
                // Emitted first (name order), so this claims VolumeParameters for its own shape.
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests.Alpha/withAlphaVolume",
                    MethodName = "withVolume",
                    Parameters =
                    [
                        new AtsParameterInfo { Name = "builder", Type = projectType },
                        new AtsParameterInfo { Name = "target", Type = stringType },
                        new AtsParameterInfo { Name = "name", Type = stringType },
                        new AtsParameterInfo { Name = "env", Type = stringType },
                        new AtsParameterInfo { Name = "isReadOnly", Type = boolType, IsOptional = true }
                    ],
                    ReturnType = projectType,
                    TargetTypeId = projectType.TypeId,
                    TargetType = projectType,
                    TargetParameterName = "builder",
                    ExpandedTargetTypes = [projectType],
                    ReturnsBuilder = true,
                    CapabilityKind = AtsCapabilityKind.Method
                },
                // Bare-export shape: the capability ID also ends in withVolume, so it has no
                // capability-ID fallback and must be qualified by its declaring namespace.
                new AtsCapabilityInfo
                {
                    CapabilityId = "Tests.Beta/withVolume",
                    MethodName = "withVolume",
                    Parameters =
                    [
                        new AtsParameterInfo { Name = "builder", Type = containerType },
                        new AtsParameterInfo { Name = "target", Type = stringType },
                        new AtsParameterInfo { Name = "name", Type = stringType, IsOptional = true },
                        new AtsParameterInfo { Name = "isReadOnly", Type = boolType, IsOptional = true }
                    ],
                    ReturnType = containerType,
                    TargetTypeId = containerType.TypeId,
                    TargetType = containerType,
                    TargetParameterName = "builder",
                    ExpandedTargetTypes = [containerType],
                    ReturnsBuilder = true,
                    CapabilityKind = AtsCapabilityKind.Method
                }
            ],
            HandleTypes =
            [
                new AtsTypeInfo
                {
                    AtsTypeId = projectType.TypeId,
                    ClrType = typeof(CollidingAlphaResource)
                },
                new AtsTypeInfo
                {
                    AtsTypeId = containerType.TypeId,
                    ClrType = typeof(CollidingBetaResource)
                }
            ],
            DtoTypes = [],
            EnumTypes = []
        };
    }

    private sealed class KeywordResource;

    private sealed class AcronymResource;

    private interface IGenericResource<T>;

    private abstract class GenericBaseResource<T>;

    private sealed class GenericTypeArgument<TLeft, TRight>;

    private sealed class GenericResource : GenericBaseResource<GenericTypeArgument<int, string>>, IGenericResource<GenericTypeArgument<int, string>>;

    private sealed class CollidingAlphaResource : IResource
    {
        public string Name => nameof(CollidingAlphaResource);

        public ResourceAnnotationCollection Annotations { get; } = [];
    }

    private sealed class CollidingBetaResource : IResource
    {
        public string Name => nameof(CollidingBetaResource);

        public ResourceAnnotationCollection Annotations { get; } = [];
    }
}
