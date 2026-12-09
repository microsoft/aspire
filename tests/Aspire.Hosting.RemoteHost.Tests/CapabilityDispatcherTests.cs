// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Dashboard.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.CodeGeneration.Python;
using Aspire.Hosting.RemoteHost.Ats;
using Aspire.TestUtilities;
using Aspire.TypeSystem;
using Xunit;

namespace Aspire.Hosting.RemoteHost.Tests;

public class CapabilityDispatcherTests
{
    [Fact]
    public async Task Invoke_OptionalLaunchGroupReference_PreservesResourceBuilderTypes()
    {
        var builder = DistributedApplication.CreateBuilder();
        var dependent = builder.AddExecutable("frontend", "unused", ".");
        var dependency = builder.AddContainer("backend", "unused");
        await using var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(DistributedApplication).Assembly]);
        var dependentHandle = handles.Register(dependent, AtsTypeMapping.DeriveTypeId(dependent.Resource.GetType()));
        var dependencyHandle = handles.Register(dependency, AtsTypeMapping.DeriveTypeId(dependency.Resource.GetType()));

        var result = await dispatcher.InvokeAsync("Aspire.Hosting/withOptionalLaunchGroupReference", new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = dependentHandle },
            ["dependency"] = new JsonObject { ["$handle"] = dependencyHandle }
        });

        Assert.NotNull(result);
        Assert.True(handles.TryGet(result["$handle"]!.GetValue<string>(), out var returnedBuilder, out _));
        Assert.Same(dependent, returnedBuilder);
        var reference = Assert.Single(dependent.Resource.Annotations.OfType<ResourceRelationshipAnnotation>());
        Assert.Same(dependency.Resource, reference.Resource);
        Assert.Equal(KnownRelationshipTypes.Reference, reference.Type);
        var optional = Assert.Single(dependent.Resource.Annotations.OfType<OptionalLaunchGroupDependencyAnnotation>());
        Assert.Same(dependency.Resource, optional.Resource);
        Assert.Empty(dependent.Resource.Annotations.OfType<WaitAnnotation>());
    }

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public async Task Invoke_OptionalLaunchGroupReference_FromGeneratedPython()
    {
        var hostingAssembly = typeof(DistributedApplication).Assembly;
        var context = AtsCapabilityScanner.ScanAssemblies([hostingAssembly]).ToAtsContext();
        var module = new AtsPythonCodeGenerator().GenerateDistributedApplication(context)["aspire_app.py"];
        var builder = DistributedApplication.CreateBuilder();
        var dependent = builder.AddExecutable("frontend", "unused", ".");
        var dependency = builder.AddContainer("backend", "unused");
        await using var handles = new HandleRegistry();
        var dependentHandle = handles.Register(dependent, AtsTypeMapping.DeriveTypeId(dependent.Resource.GetType()));
        var dependencyHandle = handles.Register(dependency, AtsTypeMapping.DeriveTypeId(dependency.Resource.GetType()));
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [hostingAssembly]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("python3")
            {
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                ArgumentList =
                {
                    "-c",
                    """
                    import json, sys, types
                    module = types.ModuleType("aspire_app")
                    sys.modules["aspire_app"] = module
                    exec(compile(sys.stdin.buffer.read(), "aspire_app.py", "exec"), module.__dict__)
                    client = module.AspireClient("unused")

                    class Socket:
                        def sendall(self, message):
                            _, payload = message.split(b"\r\n\r\n", 1)
                            request = json.loads(payload)
                            print(json.dumps(request["params"]), flush=True)
                            client._pending_results[request["id"]] = (request["params"][1]["builder"], None)
                            client._pending_requests[request["id"]].set()

                    client._socket = Socket()
                    client._connected = True
                    dependent = module.ExecutableResource(module.Handle({
                        "$handle": sys.argv[1],
                        "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ExecutableResource"
                    }), client)
                    dependency = module.ContainerResource(module.Handle({
                        "$handle": sys.argv[2],
                        "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ContainerResource"
                    }), client)
                    assert dependent.with_optional_launch_group_reference(dependency) is dependent
                    """,
                    dependentHandle,
                    dependencyHandle
                }
            }
        };
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardInput.WriteAsync(module.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, $"Generated Python call failed: {await output}{await error}");

            var request = JsonNode.Parse(await output)!.AsArray();
            Assert.Equal("Aspire.Hosting/withOptionalLaunchGroupReference", request[0]!.GetValue<string>());
            var result = await dispatcher.InvokeAsync(request[0]!.GetValue<string>(), request[1]!.AsObject());

            Assert.NotNull(result);
            Assert.True(handles.TryGet(result["$handle"]!.GetValue<string>(), out var returnedBuilder, out _));
            Assert.Same(dependent, returnedBuilder);
            var optional = Assert.Single(dependent.Resource.Annotations.OfType<OptionalLaunchGroupDependencyAnnotation>());
            Assert.Same(dependency.Resource, optional.Resource);
            Assert.Empty(dependent.Resource.Annotations.OfType<WaitAnnotation>());
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AnnotatedContextCallbackUsesContextCancellationWithoutChangingOrdinaryCallbacks(bool overrideTimeout, bool nullContext)
    {
        await using var handles = new HandleRegistry();
        using var cancellation = new CancellationTokenSource();
        var invoker = new TestCallbackInvoker();
        var (_, factory) = CreateTestMarshallerWithCallbacks(handles, invoker, typeof(TestCancellationTokenContext).Assembly);
        using var factoryLifetime = factory;
        var callback = Assert.IsType<Func<TestCancellationTokenContext?, Task>>(factory.CreateProxy(
            "context", typeof(Func<TestCancellationTokenContext?, Task>), overrideTimeout ? Timeout.InfiniteTimeSpan : null));
        var context = nullContext ? null : new TestCancellationTokenContext { CancellationToken = cancellation.Token };

        await callback(context);

        Assert.Equal(overrideTimeout && !nullContext ? cancellation.Token : CancellationToken.None, invoker.LastCancellationToken);
    }

    [Theory]
    [InlineData("invokeCallback", null)]
    [InlineData("invokeCallbackWithExtendedTimeout", 2000)]
    [InlineData("invokeCallbackWithInfiniteTimeout", Timeout.Infinite)]
    public async Task Invoke_CallbackParameterTimeoutOverridesConfiguredDefault(string methodName, int? millisecondsTimeout)
    {
        await using var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var callbackFactoryLifetime = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithCallback).Assembly]);

        dispatcher.Invoke($"Aspire.Hosting.RemoteHost.Tests/{methodName}", new JsonObject { ["callback"] = "callback" });

        Assert.Single(invoker.Invocations);
        Assert.Equal(millisecondsTimeout is { } timeout ? TimeSpan.FromMilliseconds(timeout) : (TimeSpan?)null, invoker.LastTimeout);
    }

    [Fact]
    public async Task Invoke_ContextMethodCallbackParameterTimeoutOverridesConfiguredDefault()
    {
        await using var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker, typeof(TestCancellationTokenContext).Assembly);
        using var callbackFactoryLifetime = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCancellationTokenContext).Assembly]);
        var handle = handles.Register(new TestCancellationTokenContext(), "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestCancellationTokenContext");

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/contextCallbackWithInfiniteTimeout", new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handle },
            ["callback"] = "callback"
        });

        Assert.Single(invoker.Invocations);
        Assert.Equal(Timeout.InfiniteTimeSpan, invoker.LastTimeout);
    }

    [Theory]
    [InlineData("project")]
    [InlineData("csharp")]
    [InlineData("dotnet")]
    public async Task Invoke_RadiusWithContainerImage_PreservesBuilderAndReplacesImage(string resourceKind)
    {
        var builder = DistributedApplication.CreateBuilder();
        IResourceBuilder<IDotnetProgramResource> resource = resourceKind switch
        {
            "project" => builder.AddResource(new ProjectResource("api")),
            "csharp" => builder.AddResource(new CSharpAppResource("api")),
            "dotnet" => builder.AddResource(new global::Aspire.Hosting.Dotnet.DotnetProjectResource("api", ".")),
            _ => throw new ArgumentOutOfRangeException(nameof(resourceKind))
        };
        await using var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles),
            [typeof(DistributedApplication).Assembly, typeof(RadiusExtensions).Assembly, typeof(DotnetProjectHostingExtensions).Assembly]);
        var handleId = handles.Register(resource, AtsTypeMapping.DeriveTypeId(resource.Resource.GetType()));

        foreach (var image in new[] { "localhost:5001/api:v1", "ghcr.io/owner/api:v2" })
        {
            var result = await dispatcher.InvokeAsync("Aspire.Hosting.Radius/withContainerImage", new JsonObject
            {
                ["builder"] = new JsonObject { ["$handle"] = handleId },
                ["image"] = image
            });

            Assert.NotNull(result);
            var returnedHandleId = result["$handle"]!.GetValue<string>();
            Assert.True(handles.TryGet(returnedHandleId, out var returnedBuilder, out _));
            Assert.Same(resource, returnedBuilder);
            Assert.Same(resource.Resource, Assert.IsAssignableFrom<IResourceBuilder<IResource>>(returnedBuilder).Resource);
            var annotation = Assert.Single(resource.Resource.Annotations.OfType<ContainerImageAnnotation>());
            if (image == "localhost:5001/api:v1")
            {
                Assert.Equal("localhost:5001", annotation.Registry);
                Assert.Equal("api", annotation.Image);
                Assert.Equal("v1", annotation.Tag);
            }
            else
            {
                Assert.Equal("ghcr.io", annotation.Registry);
                Assert.Equal("owner/api", annotation.Image);
                Assert.Equal("v2", annotation.Tag);
            }
        }
    }

    [Fact]
    [RequiresTools(["python3"])]
    [SkipOnPlatform(TestPlatforms.Windows, "Uses the Unix Python executable.")]
    public Task Invoke_WithTerminal_PythonCallbackPreservesAutoFitOnUnix()
        => Invoke_WithTerminal_PythonCallbackPreservesAutoFit("python3");

    [Fact]
    [RequiresTools(["python"])]
    [SkipOnPlatform(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.FreeBSD, "Uses the Windows Python executable.")]
    public Task Invoke_WithTerminal_PythonCallbackPreservesAutoFitOnWindows()
        => Invoke_WithTerminal_PythonCallbackPreservesAutoFit("python");

    private static async Task Invoke_WithTerminal_PythonCallbackPreservesAutoFit(string pythonExecutable)
    {
        var hostingAssembly = typeof(TerminalResourceBuilderExtensions).Assembly;
        var context = AtsCapabilityScanner.ScanAssemblies([hostingAssembly]).ToAtsContext();
        var module = new AtsPythonCodeGenerator().GenerateDistributedApplication(context)["aspire_app.py"];
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(pythonExecutable)
            {
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                ArgumentList =
                {
                    "-c",
                    """
                    import json, sys, types
                    module = types.ModuleType("aspire_app")
                    sys.modules["aspire_app"] = module
                    exec(compile(sys.stdin.buffer.read(), "aspire_app.py", "exec"), module.__dict__)
                    client = module.AspireClient("unused")
                    results = []
                    def invoke(capability, args, kwargs=None):
                        assert capability == "Aspire.Hosting/withTerminal"
                        callback = client._callback_registry[args["configure"]]
                        results.append(callback({"p0": {"columns": 132, "rows": 50}}, client))
                        return args["builder"]
                    client.invoke_capability = invoke
                    handle = module.Handle({"$handle": "resource", "$type": "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ExecutableResource"})
                    resource = module.ExecutableResource(handle, client)
                    resource.with_terminal(configure=lambda options: None)
                    resource.with_terminal(configure=lambda options: options.__setitem__("columns", 132))
                    resource.with_terminal(configure=lambda options: options.update(rows=50))
                    resource.with_terminal(configure=lambda options: options.update(columns=200))
                    print(json.dumps(results))
                    """
                }
            }
        };
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardInput.WriteAsync(module.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, $"Python callback failed: {await output}{await error}");
            var results = JsonNode.Parse(await output)!.AsArray();
            Assert.Equal(4, results.Count);
            for (var index = 0; index < results.Count; index++)
            {
                var builder = DistributedApplication.CreateBuilder();
                var resource = builder.AddExecutable("terminal", "myapp", ".");
                await using var handles = new HandleRegistry();
                var invoker = new TestCallbackInvoker { ResultToReturn = results[index] };
                var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker, hostingAssembly);
                using var callbackFactoryLifetime = callbackFactory;
                var dispatcher = new CapabilityDispatcher(handles, marshaller, [hostingAssembly]);
                var handle = handles.Register(resource, "Aspire.Hosting/Aspire.Hosting.ApplicationModel.IResourceBuilder");

                dispatcher.Invoke("Aspire.Hosting/withTerminal", new JsonObject
                {
                    ["builder"] = new JsonObject { ["$handle"] = handle },
                    ["configure"] = "configure-terminal"
                });

                var annotation = Assert.Single(resource.Resource.Annotations.OfType<TerminalAnnotation>());
                Assert.Equal(index == 3 ? 200 : 132, annotation.Options.Columns);
                Assert.Equal(50, annotation.Options.Rows);
                var properties = TerminalResourceSnapshotProperties.AddTerminalProperties(resource.Resource, resource.Resource.Name, []);
                Assert.Equal(index == 0 ? "true" : "false", Assert.Single(properties, p => p.Name == "terminal.autoFit").Value);
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Theory]
    [InlineData(null, 132, 50)]
    [InlineData("{}", 132, 50)]
    [InlineData("""{"columns":200}""", 200, 50)]
    [InlineData("""{"rows":60}""", 132, 60)]
    [InlineData("""{"columns":200,"rows":60}""", 200, 60)]
    [InlineData("""{"columns":200.0,"rows":60.0}""", 200, 60)]
    [InlineData("""{"columns":1,"rows":1}""", 1, 1)]
    [InlineData("""{"columns":132,"rows":50}""", 132, 50)]
    public async Task Invoke_WithTerminal_ConfiguresDimensions(string? optionsJson, int columns, int rows)
    {
        var export = typeof(TerminalResourceBuilderExtensions).GetMethod(nameof(TerminalResourceBuilderExtensions.WithTerminal))!
            .GetCustomAttributes(typeof(AspireExportAttribute), inherit: false).Cast<AspireExportAttribute>().Single();
        Assert.True(export.RunSyncOnBackgroundThread);

        var builder = DistributedApplication.CreateBuilder();
        var resource = builder.AddExecutable("terminal", "myapp", ".");
        await using var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker
        {
            ResultToReturn = optionsJson is null ? null : new JsonObject { ["p0"] = JsonNode.Parse(optionsJson) }
        };
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker, typeof(TerminalResourceBuilderExtensions).Assembly);
        using var callbackFactoryLifetime = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TerminalResourceBuilderExtensions).Assembly]);
        var handleId = handles.Register(resource, "Aspire.Hosting/Aspire.Hosting.ApplicationModel.IResourceBuilder");
        var args = new JsonObject { ["builder"] = new JsonObject { ["$handle"] = handleId } };
        if (optionsJson is not null)
        {
            args["configure"] = "configure-terminal";
        }

        var result = dispatcher.Invoke("Aspire.Hosting/withTerminal", args);

        Assert.NotNull(result);
        var resultHandle = result["$handle"]!.GetValue<string>();
        Assert.True(handles.TryGet(resultHandle, out var returnedBuilder, out _));
        Assert.Same(resource, returnedBuilder);
        if (optionsJson is null)
        {
            Assert.Empty(invoker.Invocations);
        }
        else
        {
            var invocation = Assert.Single(invoker.Invocations);
            Assert.Equal("configure-terminal", invocation.CallbackId);
            Assert.Equal(132, invocation.Args!["p0"]!["columns"]!.GetValue<int>());
            Assert.Equal(50, invocation.Args!["p0"]!["rows"]!.GetValue<int>());
        }

        var annotation = Assert.Single(resource.Resource.Annotations.OfType<TerminalAnnotation>());
        Assert.Equal(columns, annotation.Options.Columns);
        Assert.Equal(rows, annotation.Options.Rows);
        Assert.Equal(optionsJson is not null && optionsJson != "{}", annotation.Options.HasExplicitDimensions);
    }

    [Theory]
    [InlineData("""{"columns":0}""", AtsErrorCodes.InvalidArgument)]
    [InlineData("""{"columns":-1}""", AtsErrorCodes.InvalidArgument)]
    [InlineData("""{"rows":0}""", AtsErrorCodes.InvalidArgument)]
    [InlineData("""{"rows":-1}""", AtsErrorCodes.InvalidArgument)]
    [InlineData("""{"columns":0.0}""", AtsErrorCodes.InvalidArgument)]
    [InlineData("""{"rows":-1.0}""", AtsErrorCodes.InvalidArgument)]
    [InlineData("""{"columns":1.5}""", AtsErrorCodes.TypeMismatch)]
    [InlineData("""{"rows":2147483648.0}""", AtsErrorCodes.TypeMismatch)]
    public async Task Invoke_WithTerminal_RejectsInvalidDimensions(string optionsJson, string errorCode)
    {
        var builder = DistributedApplication.CreateBuilder();
        var resource = builder.AddExecutable("terminal", "myapp", ".");
        await using var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker
        {
            ResultToReturn = new JsonObject { ["p0"] = JsonNode.Parse(optionsJson) }
        };
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker, typeof(TerminalResourceBuilderExtensions).Assembly);
        using var callbackFactoryLifetime = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TerminalResourceBuilderExtensions).Assembly]);
        var handleId = handles.Register(resource, "Aspire.Hosting/Aspire.Hosting.ApplicationModel.IResourceBuilder");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = handleId },
            ["configure"] = "configure-terminal"
        };

        var exception = Assert.Throws<CapabilityException>(() => dispatcher.Invoke("Aspire.Hosting/withTerminal", args));

        Assert.Equal(errorCode, exception.Error.Code);
        Assert.Empty(resource.Resource.Annotations.OfType<TerminalAnnotation>());
    }

    [Fact]
    public void Register_AddsCapabilityThatCanBeInvoked()
    {
        var dispatcher = CreateDispatcher();
        CapabilityHandler handler = (args, handles) => Task.FromResult<JsonNode?>(JsonValue.Create("result"));

        dispatcher.Register("test/capability@1", handler);

        Assert.True(dispatcher.HasCapability("test/capability@1"));
    }

    [Fact]
    public void HasCapability_ReturnsFalseForUnregisteredCapability()
    {
        var dispatcher = CreateDispatcher();

        Assert.False(dispatcher.HasCapability("nonexistent/capability@1"));
    }

    [Fact]
    public void GetCapabilityIds_ReturnsAllRegisteredCapabilities()
    {
        var dispatcher = CreateDispatcher();
        dispatcher.Register("test/cap1@1", (_, _) => Task.FromResult<JsonNode?>(null));
        dispatcher.Register("test/cap2@1", (_, _) => Task.FromResult<JsonNode?>(null));

        var ids = dispatcher.GetCapabilityIds().ToList();

        Assert.Contains("test/cap1@1", ids);
        Assert.Contains("test/cap2@1", ids);
    }

    [Fact]
    public void Invoke_CallsRegisteredHandler()
    {
        var dispatcher = CreateDispatcher();
        var called = false;
        dispatcher.Register("test/capability@1", (args, handles) =>
        {
            called = true;
            return Task.FromResult<JsonNode?>(JsonValue.Create("success"));
        });

        dispatcher.Invoke("test/capability@1", null);

        Assert.True(called);
    }

    [Fact]
    public void Invoke_PassesArgumentsToHandler()
    {
        var dispatcher = CreateDispatcher();
        string? receivedName = null;
        dispatcher.Register("test/capability@1", (args, handles) =>
        {
            receivedName = args?["name"]?.GetValue<string>();
            return Task.FromResult<JsonNode?>(null);
        });

        dispatcher.Invoke("test/capability@1", new JsonObject { ["name"] = "test-value" });

        Assert.Equal("test-value", receivedName);
    }

    [Fact]
    public void Invoke_ReturnsHandlerResult()
    {
        var dispatcher = CreateDispatcher();
        dispatcher.Register("test/capability@1", (_, _) => Task.FromResult<JsonNode?>(JsonValue.Create(42)));

        var result = dispatcher.Invoke("test/capability@1", null);

        Assert.NotNull(result);
        Assert.Equal(42, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_ThrowsCapabilityNotFoundForUnregisteredCapability()
    {
        var dispatcher = CreateDispatcher();

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("nonexistent/capability@1", null));

        Assert.Equal(AtsErrorCodes.CapabilityNotFound, ex.Error.Code);
    }

    [Fact]
    public void Invoke_WrapsHandlerExceptionsAsInternalError()
    {
        var dispatcher = CreateDispatcher();
        dispatcher.Register("test/capability@1", (_, _) =>
        {
            throw new InvalidOperationException("Handler failed");
#pragma warning disable CS0162 // Unreachable code detected - needed for return type inference
            return Task.FromResult<JsonNode?>(null);
#pragma warning restore CS0162
        });

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("test/capability@1", null));

        Assert.Equal(AtsErrorCodes.InternalError, ex.Error.Code);
        Assert.Contains("Handler failed", ex.Message);
    }

    [Fact]
    public void Invoke_PropagatesCapabilityExceptionsDirectly()
    {
        var dispatcher = CreateDispatcher();
        dispatcher.Register("test/capability@1", (_, _) =>
        {
            throw CapabilityException.InvalidArgument("test/capability@1", "param", "Bad value");
#pragma warning disable CS0162 // Unreachable code detected - needed for return type inference
            return Task.FromResult<JsonNode?>(null);
#pragma warning restore CS0162
        });

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("test/capability@1", null));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
    }

    [Fact]
    public void Invoke_ConvertsInvalidCastToTypeMismatch()
    {
        var dispatcher = CreateDispatcher();
        dispatcher.Register("test/capability@1", (_, _) =>
        {
            throw new InvalidCastException("Cannot cast to expected type");
#pragma warning disable CS0162 // Unreachable code detected - needed for return type inference
            return Task.FromResult<JsonNode?>(null);
#pragma warning restore CS0162
        });

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("test/capability@1", null));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
    }

    [Fact]
    public void Invoke_ConvertsArgumentExceptionToInvalidArgument()
    {
        var dispatcher = CreateDispatcher();
        dispatcher.Register("test/capability@1", (_, _) =>
            Task.FromException<JsonNode?>(
                new ArgumentException("A parameter value is required when publishValueAsDefault is true.", "publishValueAsDefault")));

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("test/capability@1", null));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
        Assert.Equal("publishValueAsDefault", ex.Error.Details?.Parameter);
        Assert.Contains("A parameter value is required", ex.Message);
    }

    [Fact]
    public void Constructor_ScansAssemblyForAspireExportAttributes()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);

        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/testMethod"));
    }

    [Fact]
    public void Invoke_CanCallScannedCapability()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "hello" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/testMethod", args);

        Assert.NotNull(result);
        Assert.Equal("HELLO", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_HandlesOptionalParameters()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["required"] = "test" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withOptional", args);

        Assert.NotNull(result);
        Assert.Equal("test:default", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_UsesProvidedOptionalParameter()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["required"] = "test", ["optional"] = "custom" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withOptional", args);

        Assert.NotNull(result);
        Assert.Equal("test:custom", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_ArgumentExceptionInImplementation_BecomesInvalidArgument()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "test" };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/throwsArgumentException", args));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
        Assert.Equal("value", ex.Error.Details?.Parameter);
        Assert.Contains("The value is invalid", ex.Message);
    }

    // Context type tests
    [Fact]
    public void Constructor_RegistersContextTypeProperties()
    {
        var dispatcher = CreateDispatcher(typeof(TestContextType).Assembly);

        // Properties should be registered with getter capabilities using derived type IDs
        // Type ID = {AssemblyName}/{FullTypeName}
        // Capability ID = {Package}/{TypeName}.{propertyName} (camelCase, no "get" prefix)
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.name"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.count"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.isEnabled"));
    }

    [Fact]
    public void Constructor_SkipsNonAtsCompatibleProperties()
    {
        var dispatcher = CreateDispatcher(typeof(TestContextType).Assembly);

        // IDisposable is not ATS-compatible, so this property should be skipped
        Assert.False(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.nonAtsProperty"));
    }

    [Fact]
    public void Invoke_ContextTypePropertyReturnsValue()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestContextType).Assembly]);

        // Create and register a context object
        // Type ID = {AssemblyName}/{FullTypeName}
        var context = new TestContextType { Name = "test-name", Count = 100 };
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestContextType");
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        var nameResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.name", args);
        var countResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.count", args);

        Assert.NotNull(nameResult);
        Assert.Equal("test-name", nameResult.GetValue<string>());
        Assert.NotNull(countResult);
        Assert.Equal(100, countResult.GetValue<int>());
    }

    [Fact]
    public void Invoke_ContextTypePropertyThrowsWhenContextMissing()
    {
        var dispatcher = CreateDispatcher(typeof(TestContextType).Assembly);

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.name", null));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
        Assert.Contains("context", ex.Message);
    }

    [Fact]
    public void Invoke_ContextTypePropertyThrowsWhenContextNotHandle()
    {
        var dispatcher = CreateDispatcher(typeof(TestContextType).Assembly);
        var args = new JsonObject { ["context"] = "not-a-handle" };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.name", args));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
    }

    [Fact]
    public void Invoke_ContextTypePropertyThrowsWhenHandleNotFound()
    {
        var dispatcher = CreateDispatcher(typeof(TestContextType).Assembly);
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestContextType:999" } };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.name", args));

        Assert.Equal(AtsErrorCodes.HandleNotFound, ex.Error.Code);
    }

    [Fact]
    public void Invoke_CancellationTokenPropertyResultCanBePassedToCapability()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestCancellationTokenContext).Assembly]);
        using var cts = new CancellationTokenSource();

        var context = new TestCancellationTokenContext { CancellationToken = cts.Token };
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestCancellationTokenContext");
        var getArgs = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        var tokenResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestCancellationTokenContext.cancellationToken", getArgs);

        Assert.NotNull(tokenResult);
        cts.Cancel();

        var invokeArgs = new JsonObject { ["cancellationToken"] = tokenResult };
        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/canObserveCancellation", invokeArgs);

        Assert.NotNull(result);
        Assert.True(result.GetValue<bool>());
    }

    [Fact]
    public void Constructor_RegistersVersionedContextTypeProperties()
    {
        var dispatcher = CreateDispatcher(typeof(VersionedContextType).Assembly);

        // Versioned context type properties should also be registered with derived type ID
        // Capability ID = {Package}/{TypeName}.{propertyName} (camelCase, no "get" prefix)
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/VersionedContextType.value"));
    }

    /// <summary>
    /// Tests that context type properties whose type is another context type are registered.
    /// This simulates the EnvironmentCallbackContext.ExecutionContext scenario.
    /// </summary>
    [Fact]
    public void Constructor_RegistersNestedContextTypeProperties()
    {
        var dispatcher = CreateDispatcher(typeof(TestParentContextType).Assembly);

        // The TestParentContextType has a NestedContext property of type TestNestedContextType
        // This capability should be registered because TestNestedContextType is a valid ATS type
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestParentContextType.nestedContext"),
            "NestedContext property capability should be registered");
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestParentContextType.name"),
            "Name property capability should be registered");

        // The nested type's properties should also be registered
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestNestedContextType.operation"),
            "Nested context type's Operation property should be registered");
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestNestedContextType.isPublishMode"),
            "Nested context type's IsPublishMode property should be registered");
    }

    /// <summary>
    /// Tests that getting a context type property that returns another context type works.
    /// </summary>
    [Fact]
    public void Invoke_NestedContextTypePropertyReturnsHandle()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestParentContextType).Assembly]);

        // Create and register the parent context with a nested context
        var nestedContext = new TestNestedContextType { Operation = "Publish", IsPublishMode = true };
        var parentContext = new TestParentContextType(nestedContext) { Name = "parent-context" };
        var handleId = handles.Register(parentContext, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestParentContextType");
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        // Get the nested context property - should return a handle
        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestParentContextType.nestedContext", args);

        Assert.NotNull(result);
        // The result should be a handle reference to the nested context
        var handleRef = result.AsObject();
        Assert.NotNull(handleRef);
        Assert.True(handleRef.ContainsKey("$handle"), "Result should be a handle reference");
        Assert.True(handleRef.ContainsKey("$type"), "Result should have a type");
        var nestedHandleId = handleRef["$handle"]!.GetValue<string>();
        var nestedTypeId = handleRef["$type"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{32}$", nestedHandleId);
        Assert.Same(nestedContext, handles.GetObject(nestedHandleId));
        // Type ID is in the $type field
        Assert.StartsWith("Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestNestedContextType", nestedTypeId);

        // Verify we can use the returned handle to access the nested context's properties
        var nestedArgs = new JsonObject { ["context"] = new JsonObject { ["$handle"] = nestedHandleId } };
        var operationResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestNestedContextType.operation", nestedArgs);
        Assert.NotNull(operationResult);
        Assert.Equal("Publish", operationResult.GetValue<string>());
    }

    /// <summary>
    /// Tests that EnvironmentCallbackContext.executionContext capability is registered.
    /// This is the exact scenario that was failing at runtime.
    /// </summary>
    [Fact]
    public void Constructor_RegistersEnvironmentCallbackContextExecutionContextCapability()
    {
        // Scan the Aspire.Hosting assembly which contains both:
        // - EnvironmentCallbackContext (has ExecutionContext property)
        // - DistributedApplicationExecutionContext (the property type)
        var dispatcher = CreateDispatcher(typeof(AspireExportAttribute).Assembly);

        // EnvironmentCallbackContext.ExecutionContext should be registered
        // Capability ID format: {Namespace}/{TypeName}.{camelCasePropertyName}
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.ApplicationModel/EnvironmentCallbackContext.executionContext"),
            "EnvironmentCallbackContext.executionContext capability should be registered");

        // Other EnvironmentCallbackContext ATS-facing properties should also be registered
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.ApplicationModel/EnvironmentCallbackContext.environment"),
            "EnvironmentCallbackContext.environment should be registered");

        // DistributedApplicationExecutionContext properties should also be registered
        Assert.True(dispatcher.HasCapability("Aspire.Hosting/DistributedApplicationExecutionContext.operation"),
            "DistributedApplicationExecutionContext.operation should be registered");
        Assert.True(dispatcher.HasCapability("Aspire.Hosting/DistributedApplicationExecutionContext.isPublishMode"),
            "DistributedApplicationExecutionContext.isPublishMode should be registered");
        Assert.True(dispatcher.HasCapability("Aspire.Hosting/DistributedApplicationExecutionContext.isRunMode"),
            "DistributedApplicationExecutionContext.isRunMode should be registered");
    }

    // Property setter tests
    [Fact]
    public void Constructor_RegistersPropertySetters()
    {
        var dispatcher = CreateDispatcher(typeof(TestContextType).Assembly);

        // Property setters should be registered with "set" prefix and PascalCase property name
        // Capability ID = {Package}/{TypeName}.set{PropertyName}
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.setName"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.setCount"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestContextType.setIsEnabled"));
    }

    [Fact]
    public void Invoke_PropertySetterUpdatesValue()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestContextType).Assembly]);

        // Create and register a context object
        var context = new TestContextType { Name = "original-name" };
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestContextType");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["value"] = "new-name"
        };

        // Invoke the setter
        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.setName", args);

        // Verify the value was updated
        Assert.Equal("new-name", context.Name);
    }

    [Fact]
    public void Invoke_PropertySetterUpdatesIntValue()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestContextType).Assembly]);

        var context = new TestContextType { Count = 10 };
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestContextType");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["value"] = 99
        };

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.setCount", args);

        Assert.Equal(99, context.Count);
    }

    [Fact]
    public void Invoke_PropertySetterUpdatesBoolValue()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestContextType).Assembly]);

        var context = new TestContextType { IsEnabled = true };
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestContextType");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["value"] = false
        };

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.setIsEnabled", args);

        Assert.False(context.IsEnabled);
    }

    [Fact]
    public void Invoke_PropertySetterThrowsWhenValueMissing()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestContextType).Assembly]);

        var context = new TestContextType();
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestContextType");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId }
            // Missing "value" parameter
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestContextType.setName", args));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
        Assert.Contains("value", ex.Message);
    }

    // Instance method tests
    [Fact]
    public void Constructor_RegistersInstanceMethods()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeWithMethods).Assembly);

        // Instance methods should be registered with capability ID format: {Package}/{TypeName}.{methodName}
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.doSomething"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.calculateSum"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.processAsync"));
    }

    [Fact]
    public void Invoke_InstanceMethodCallsMethodOnContext()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeWithMethods).Assembly]);

        var context = new TestTypeWithMethods();
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestTypeWithMethods");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId }
        };

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.doSomething", args);

        Assert.True(context.WasCalled);
    }

    [Fact]
    public void Invoke_InstanceMethodWithParameters()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeWithMethods).Assembly]);

        var context = new TestTypeWithMethods();
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestTypeWithMethods");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["a"] = 5,
            ["b"] = 7
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.calculateSum", args);

        Assert.NotNull(result);
        Assert.Equal(12, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_AsyncInstanceMethod()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeWithMethods).Assembly]);

        var context = new TestTypeWithMethods();
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestTypeWithMethods");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["input"] = "test"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.processAsync", args);

        Assert.NotNull(result);
        Assert.Equal("TEST", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_ValueTaskInstanceMethod()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeWithMethods).Assembly]);

        var context = new TestTypeWithMethods();
        var handleId = handles.Register(context, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestTypeWithMethods");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["input"] = "value-task"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.processValueTaskAsync", args);

        Assert.NotNull(result);
        Assert.Equal("VALUE-TASK", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_StaticValueTaskMethod()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "value-task" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/asyncValueTaskWithResult", args);

        Assert.NotNull(result);
        Assert.Equal("VALUE-TASK", result.GetValue<string>());
    }

    [Fact]
    public void Constructor_SkipsNonPublicMethods()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeWithMethods).Assembly);

        // Private methods should not be exposed
        Assert.False(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.privateMethod"));
    }

    [Fact]
    public void Constructor_SkipsSpecialMethods()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeWithMethods).Assembly);

        // Property getters/setters via ExposeMethods should not create duplicate capabilities
        // (they are handled by ExposeProperties separately)
        // Object methods like ToString, GetHashCode should be skipped
        Assert.False(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.toString"));
        Assert.False(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.getHashCode"));
        Assert.False(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.equals"));
        Assert.False(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/TestTypeWithMethods.getType"));
    }

    // Callback parameter tests
    [Fact]
    public void Invoke_MethodWithCallbackParameter()
    {
        var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithCallback).Assembly]);

        var args = new JsonObject
        {
            ["value"] = "test-input",
            ["callback"] = "my-callback-id"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withCallback", args);

        // The method should have been called with the callback proxy
        // The callback proxy invokes our TestCallbackInvoker
        Assert.NotNull(result);
        Assert.Equal("PROCESSED: test-input", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_MethodWithCallbackParameter_InvokesCallback()
    {
        var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithCallback).Assembly]);

        var args = new JsonObject
        {
            ["callback"] = "progress-callback"
        };

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/invokeCallback", args);

        // Verify the callback was invoked
        Assert.Single(invoker.Invocations);
        Assert.Equal("progress-callback", invoker.Invocations[0].CallbackId);
    }

    [Fact]
    public void Invoke_MethodWithCallbackParameter_PassesArgsToCallback()
    {
        var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithCallback).Assembly]);

        var args = new JsonObject
        {
            ["callback"] = "typed-callback"
        };

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/invokeTypedCallback", args);

        Assert.Single(invoker.Invocations);
        var callbackArgs = invoker.Invocations[0].Args as JsonObject;
        Assert.NotNull(callbackArgs);
        // Callback arguments are passed with positional keys (p0, p1, p2, ...)
        Assert.Equal("hello from C#", callbackArgs["p0"]?.GetValue<string>());
    }

    [Fact]
    public void Invoke_MethodWithAsyncCallback()
    {
        var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker { ResultToReturn = JsonValue.Create(42) };
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithCallback).Assembly]);

        var args = new JsonObject
        {
            ["callback"] = "async-callback"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withAsyncCallback", args);

        Assert.NotNull(result);
        Assert.Equal(42, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_SyncCapabilityWithoutBackgroundThreadOptIn_RunsInline()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly);
        var callerThreadId = Environment.CurrentManagedThreadId;

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/syncInlineThreadProbe", null);

        Assert.NotNull(result);
        Assert.Equal(callerThreadId, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_SyncCapabilityWithBackgroundThreadOptIn_RunsOnBackgroundThread()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly);
        var callerThreadId = Environment.CurrentManagedThreadId;

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/syncBackgroundThreadProbe", null);

        Assert.NotNull(result);
        Assert.NotEqual(callerThreadId, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_TaskCapabilityWithBackgroundThreadOptIn_RunsOnBackgroundThread()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly);
        var callerThreadId = Environment.CurrentManagedThreadId;

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/taskBackgroundThreadProbe", null);

        Assert.NotNull(result);
        Assert.NotEqual(callerThreadId, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_NonGenericTaskCapabilityWithBackgroundThreadOptIn_RunsOnBackgroundThread()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly);
        var callerThreadId = Environment.CurrentManagedThreadId;

        TestCapabilitiesWithBackgroundThreadDispatch.ResetLastObservedThreadId();

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/nonGenericTaskBackgroundThreadProbe", null);

        Assert.NotEqual(callerThreadId, TestCapabilitiesWithBackgroundThreadDispatch.LastObservedThreadId);
    }

    [Fact]
    public void Invoke_ValueTaskCapabilityWithBackgroundThreadOptIn_RunsOnBackgroundThread()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly);
        var callerThreadId = Environment.CurrentManagedThreadId;

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/valueTaskBackgroundThreadProbe", null);

        Assert.NotNull(result);
        Assert.NotEqual(callerThreadId, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_NonGenericValueTaskCapabilityWithBackgroundThreadOptIn_RunsOnBackgroundThread()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly);
        var callerThreadId = Environment.CurrentManagedThreadId;

        TestCapabilitiesWithBackgroundThreadDispatch.ResetLastObservedThreadId();

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/nonGenericValueTaskBackgroundThreadProbe", null);

        Assert.NotEqual(callerThreadId, TestCapabilitiesWithBackgroundThreadDispatch.LastObservedThreadId);
    }

    [Fact]
    public void Invoke_AsyncReturningCapabilityWithBackgroundThreadOptIn_InvokesSyncCallbackOnBackgroundThread()
    {
        var handles = new HandleRegistry();
        var invoker = new TestCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly]);
        var callerThreadId = Environment.CurrentManagedThreadId;

        TestCapabilitiesWithBackgroundThreadDispatch.ResetLastObservedThreadId();

        dispatcher.Invoke(
            "Aspire.Hosting.RemoteHost.Tests/invokeSyncCallbackFromAsyncBackgroundThreadProbe",
            new JsonObject { ["callback"] = "background-callback" });

        Assert.NotEqual(callerThreadId, TestCapabilitiesWithBackgroundThreadDispatch.LastObservedThreadId);
        Assert.Single(invoker.Invocations);
        Assert.Equal("background-callback", invoker.Invocations[0].CallbackId);
    }

    [Fact]
    public void Invoke_AsyncReturningCapabilityWithBackgroundThreadOptIn_DoesNotRunSyncCallbackOnCallerSynchronizationContext()
    {
        var handles = new HandleRegistry();
        var invoker = new TestSynchronizationContextCallbackInvoker();
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithBackgroundThreadDispatch).Assembly]);
        var callerSynchronizationContext = new SynchronizationContext();
        var originalSynchronizationContext = SynchronizationContext.Current;

        try
        {
            SynchronizationContext.SetSynchronizationContext(callerSynchronizationContext);

            dispatcher.Invoke(
                "Aspire.Hosting.RemoteHost.Tests/invokeSyncCallbackFromAsyncBackgroundThreadProbe",
                new JsonObject { ["callback"] = "background-callback" });
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(originalSynchronizationContext);
        }

        Assert.Single(invoker.Invocations);
        Assert.NotSame(callerSynchronizationContext, invoker.LastObservedSynchronizationContext);
    }

    [Fact]
    public async Task InvokeAsync_ConcurrentCapabilityInvocations_DoNotOverlap()
    {
        // Guest SDKs can issue un-awaited capability calls that the JSON-RPC server dispatches
        // concurrently. Their synchronous invocations mutate shared builder state, so they must not overlap.
        TestCapabilitiesWithInvocationGate.Reset();
        var dispatcher = CreateDispatcher(typeof(TestCapabilitiesWithInvocationGate).Assembly);
        const string capabilityId = "Aspire.Hosting.RemoteHost.Tests/gateProbe";

        var first = Task.Run(() => dispatcher.InvokeAsync(capabilityId, new JsonObject { ["name"] = "first" }));
        Assert.True(TestCapabilitiesWithInvocationGate.FirstEntered.Wait(TimeSpan.FromSeconds(30)));

        var second = dispatcher.InvokeAsync(capabilityId, new JsonObject { ["name"] = "second" });
        var secondCompletedWhileFirstRunning = second.IsCompleted;
        var maxActiveWhileFirstRunning = TestCapabilitiesWithInvocationGate.MaxActiveInvocations;

        TestCapabilitiesWithInvocationGate.ReleaseFirst.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(secondCompletedWhileFirstRunning);
        Assert.Equal(1, maxActiveWhileFirstRunning);
        Assert.Equal(1, TestCapabilitiesWithInvocationGate.MaxActiveInvocations);
        Assert.Equal(["first", "second"], TestCapabilitiesWithInvocationGate.EnteredOrder);
    }

    [Theory]
    [InlineData("invokeCallbackFromGatedInvocation")]
    [InlineData("invokeOffloadedCallbackFromGatedInvocation")]
    [InlineData("invokeCallbackWithTimeoutFromGatedInvocation")]
    public async Task InvokeAsync_CallbackFromSynchronousInvocation_CanReenterDispatcher(string capability)
    {
        TestCapabilitiesWithInvocationGate.Reset();
        var handles = new HandleRegistry();
        CapabilityDispatcher? dispatcher = null;
        var invoker = new ReentrantCallbackInvoker(() => Task.Run(() => dispatcher!.InvokeAsync(
            "Aspire.Hosting.RemoteHost.Tests/gateProbe",
            new JsonObject { ["name"] = "nested" })));
        var (marshaller, callbackFactory) = CreateTestMarshallerWithCallbacks(handles, invoker);
        using var _ = callbackFactory;
        dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithInvocationGate).Assembly]);

        await Task.Run(() => dispatcher.InvokeAsync(
            $"Aspire.Hosting.RemoteHost.Tests/{capability}",
            new JsonObject { ["callback"] = "reentrant-callback" })).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, invoker.InvocationCount);
        Assert.Equal(["nested"], TestCapabilitiesWithInvocationGate.EnteredOrder);
    }

    [Fact]
    public void Invoke_MethodWithoutCallbackFactory_ThrowsForCallbackParameter()
    {
        var handles = new HandleRegistry();
        // No callback factory provided - use marshaller that throws on callback access
        var marshaller = CreateTestMarshaller(handles);
        var dispatcher = new CapabilityDispatcher(handles, marshaller, [typeof(TestCapabilitiesWithCallback).Assembly]);

        var args = new JsonObject
        {
            ["value"] = "test",
            ["callback"] = "some-callback"
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withCallback", args));

        Assert.Equal(AtsErrorCodes.InvalidArgument, ex.Error.Code);
        Assert.Contains("callback", ex.Message.ToLower());
    }

    // Async capability handler tests
    [Fact]
    public void Constructor_ScansAsyncMethods()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);

        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/asyncVoid"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/asyncWithResult"));
        Assert.True(dispatcher.HasCapability("Aspire.Hosting.RemoteHost.Tests/asyncThrows"));
    }

    [Fact]
    public void Invoke_HandlesAsyncVoidMethod()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "test" };

        // Should not throw - async void (Task) methods complete successfully
        // Note: may return the awaited Task's internal result or null
        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/asyncVoid", args);
    }

    [Fact]
    public void Invoke_HandlesAsyncMethodWithResult()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "hello" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/asyncWithResult", args);

        Assert.NotNull(result);
        Assert.Equal("HELLO", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_HandlesAsyncMethodThatThrows()
    {
        var dispatcher = CreateDispatcher(typeof(TestCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "test" };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/asyncThrows", args));

        Assert.Equal(AtsErrorCodes.InternalError, ex.Error.Code);
        Assert.Contains("Async error", ex.Message);
    }

    // Array Marshalling tests
    [Fact]
    public void Invoke_AcceptsArrayParameter()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject
        {
            ["values"] = new JsonArray { 1, 2, 3, 4, 5 }
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/sumArray", args);

        Assert.NotNull(result);
        Assert.Equal(15, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_ReturnsArrayResult()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject { ["count"] = 3 };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnArray", args);

        Assert.NotNull(result);
        var resultArray = result as JsonArray;
        Assert.NotNull(resultArray);
        Assert.Equal(3, resultArray.Count);
        Assert.Equal("item0", resultArray[0]?.GetValue<string>());
        Assert.Equal("item1", resultArray[1]?.GetValue<string>());
        Assert.Equal("item2", resultArray[2]?.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptsReadOnlyListParameter()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject
        {
            ["values"] = new JsonArray { 10, 20, 30 }
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptReadOnlyList", args);

        Assert.NotNull(result);
        Assert.Equal(60, result.GetValue<int>());
    }

    // Union type tests
    [Fact]
    public void Invoke_AcceptsUnionWithString()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "hello" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptUnion", args);

        Assert.NotNull(result);
        Assert.Equal("hello", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptsUnionWithInt()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject { ["value"] = 42 };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptUnion", args);

        Assert.NotNull(result);
        Assert.Equal("42", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptsUnionWithDtoObject()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject
        {
            ["value"] = new JsonObject
            {
                ["label"] = "dto-value"
            }
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptDtoUnion", args);

        Assert.NotNull(result);
        Assert.Equal("dto-value", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptsUnionWithEnumValue()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject { ["value"] = nameof(TestDispatchEnum.ValueB) };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptEnumStringUnion", args);

        Assert.NotNull(result);
        Assert.Equal("enum:ValueB", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptsUnionWithStringThatIsNotEnumValue()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject { ["value"] = "/usr/local/lib/redis/modules/redisearch.so" };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptEnumStringUnion", args);

        Assert.NotNull(result);
        Assert.Equal("string:/usr/local/lib/redis/modules/redisearch.so", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_EnumStringUnionWithUnsupportedObject_ThrowsTypeMismatch()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject
        {
            ["value"] = new JsonObject
            {
                ["label"] = "unexpected"
            }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptEnumStringUnion", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Equal("value", ex.Error.Details?.Parameter);
        Assert.Equal("TestDispatchEnum | String", ex.Error.Details?.Expected);
        Assert.Equal("object", ex.Error.Details?.Actual);
    }

    [Fact]
    public void Invoke_AcceptsUnionWithBuilderBackedHandle()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly]);

        var resource = new TestResourceWithProperties("union-resource");
        var builder = new TestResourceBuilder<TestResourceWithProperties>(resource);
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithProperties");
        var args = new JsonObject
        {
            ["value"] = new JsonObject { ["$handle"] = handleId }
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptHandleUnion", args);

        Assert.NotNull(result);
        Assert.Equal("union-resource", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_UnwrapsResourceBuilderHandleForNonResourceInterfaceParameter()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly]);

        var builder = new TestResourceBuilder<TestExpressionValueResource>(new TestExpressionValueResource("expression-resource"));
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestExpressionValueResource");
        var args = new JsonObject
        {
            ["value"] = new JsonObject { ["$handle"] = handleId }
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptExpressionValue", args);

        Assert.NotNull(result);
        Assert.Equal("expression-resource", result.GetValue<string>());
    }

    [Fact]
    public async Task Invoke_WithEnvironment_AcceptsResourceHandleMatchedOnlyThroughExpressionValue()
    {
        var appBuilder = DistributedApplication.CreateBuilder();
        var container = appBuilder.AddContainer("api", "my-api");
        var expressionResource = appBuilder.AddResource(new TestExpressionValueResource("secret"));
        await using var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(DistributedApplication).Assembly]);
        var containerHandleId = handles.Register(container, "Aspire.Hosting/Aspire.Hosting.ApplicationModel.ContainerResource");
        var valueHandleId = handles.Register(expressionResource, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestExpressionValueResource");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = containerHandleId },
            ["name"] = "SECRET",
            ["value"] = new JsonObject { ["$handle"] = valueHandleId }
        };

        dispatcher.Invoke("Aspire.Hosting/withEnvironment", args);

        var environmentVariables = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            container.Resource,
            environmentVariables);
        foreach (var annotation in container.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            await annotation.Callback(context);
        }

        Assert.Same(expressionResource.Resource, environmentVariables["SECRET"]);
    }

    [Fact]
    public void Invoke_UnionWithUnsupportedArray_ThrowsTypeMismatch()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject
        {
            ["value"] = new JsonArray { 1, 2, 3 }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptUnion", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Equal("value", ex.Error.Details?.Parameter);
        Assert.Equal("String | Int32", ex.Error.Details?.Expected);
        Assert.Equal("array", ex.Error.Details?.Actual);
    }

    [Fact]
    public void Invoke_UnionWithUnsupportedObject_ThrowsTypeMismatch()
    {
        var dispatcher = CreateDispatcher(typeof(TestTypeCategoryCapabilities).Assembly);
        var args = new JsonObject
        {
            ["value"] = new JsonObject
            {
                ["label"] = "unexpected"
            }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptUnion", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Equal("value", ex.Error.Details?.Parameter);
        Assert.Equal("String | Int32", ex.Error.Details?.Expected);
        Assert.Equal("object", ex.Error.Details?.Actual);
    }

    // List operations tests
    [Fact]
    public void Invoke_ReturnsMutableListAsHandle()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly]);

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableList", null);

        // Mutable lists should be returned as handles
        Assert.NotNull(result);
        var resultObj = result as JsonObject;
        Assert.NotNull(resultObj);
        Assert.True(resultObj.ContainsKey("$handle"));
    }

    [Fact]
    public void Invoke_ListGet_ReturnsItemAtIndex()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a list and get its handle
        var listResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableList", null);
        var listHandle = (listResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(listHandle);

        // Get item at index 1
        var args = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle },
            ["index"] = 1
        };

        var result = dispatcher.Invoke("Aspire.Hosting/List.get", args);

        Assert.NotNull(result);
        Assert.Equal("second", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_ListGet_ReturnsItemFromTypedList()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        var listResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnTypedMutableList", null);
        var listHandle = (listResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(listHandle);

        var args = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle },
            ["index"] = 1
        };

        var result = dispatcher.Invoke("Aspire.Hosting/List.get", args);

        Assert.NotNull(result);
        Assert.Equal(20, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_ListRemoveAt_RemovesItem()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a list and get its handle
        var listResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableList", null);
        var listHandle = (listResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(listHandle);

        // Remove item at index 1 ("second")
        var removeArgs = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle },
            ["index"] = 1
        };
        var removeResult = dispatcher.Invoke("Aspire.Hosting/List.removeAt", removeArgs);

        Assert.NotNull(removeResult);
        Assert.True(removeResult.GetValue<bool>());

        // Verify length is now 2
        var lengthArgs = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle }
        };
        var lengthResult = dispatcher.Invoke("Aspire.Hosting/List.length", lengthArgs);

        Assert.NotNull(lengthResult);
        Assert.Equal(2, lengthResult.GetValue<int>());
    }

    [Fact]
    public void Invoke_ListLength_ReturnsCount()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a list and get its handle
        var listResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableList", null);
        var listHandle = (listResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(listHandle);

        var args = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle }
        };

        var result = dispatcher.Invoke("Aspire.Hosting/List.length", args);

        Assert.NotNull(result);
        Assert.Equal(3, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_ListClear_RemovesAllItems()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a list and get its handle
        var listResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableList", null);
        var listHandle = (listResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(listHandle);

        // Clear the list
        var clearArgs = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle }
        };
        dispatcher.Invoke("Aspire.Hosting/List.clear", clearArgs);

        // Verify length is 0
        var lengthArgs = new JsonObject
        {
            ["list"] = new JsonObject { ["$handle"] = listHandle }
        };
        var lengthResult = dispatcher.Invoke("Aspire.Hosting/List.length", lengthArgs);

        Assert.NotNull(lengthResult);
        Assert.Equal(0, lengthResult.GetValue<int>());
    }

    // Dict operations tests
    [Fact]
    public void Invoke_ReturnsMutableDictAsHandle()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly]);

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableDict", null);

        // Mutable dicts should be returned as handles
        Assert.NotNull(result);
        var resultObj = result as JsonObject;
        Assert.NotNull(resultObj);
        Assert.True(resultObj.ContainsKey("$handle"));
    }

    [Fact]
    public void Invoke_DictGet_ReturnsValueForKey()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a dict and get its handle
        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        // Get value for "key1"
        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle },
            ["key"] = "key1"
        };

        var result = dispatcher.Invoke("Aspire.Hosting/Dict.get", args);

        Assert.NotNull(result);
        Assert.Equal("value1", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_DictGet_ReturnsValueFromTypedDictionary()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnTypedMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle },
            ["key"] = "key1"
        };

        var result = dispatcher.Invoke("Aspire.Hosting/Dict.get", args);

        Assert.NotNull(result);
        Assert.Equal(10, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_DictGet_ReturnsValueFromIntKeyDictionary()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnIntKeyMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle },
            ["key"] = 1
        };

        var result = dispatcher.Invoke("Aspire.Hosting/Dict.get", args);

        Assert.NotNull(result);
        Assert.Equal("one", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_DictRemove_RemovesKey()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a dict and get its handle
        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        // Remove "key1"
        var removeArgs = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle },
            ["key"] = "key1"
        };
        var removeResult = dispatcher.Invoke("Aspire.Hosting/Dict.remove", removeArgs);

        Assert.NotNull(removeResult);
        Assert.True(removeResult.GetValue<bool>());

        // Verify count is now 1
        var countArgs = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle }
        };
        var countResult = dispatcher.Invoke("Aspire.Hosting/Dict.count", countArgs);

        Assert.NotNull(countResult);
        Assert.Equal(1, countResult.GetValue<int>());
    }

    [Fact]
    public void Invoke_DictHas_ReturnsTrueForExistingKey()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a dict and get its handle
        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        // Check for existing key
        var hasArgs = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle },
            ["key"] = "key1"
        };
        var hasResult = dispatcher.Invoke("Aspire.Hosting/Dict.has", hasArgs);

        Assert.NotNull(hasResult);
        Assert.True(hasResult.GetValue<bool>());

        // Check for non-existing key
        var hasArgs2 = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle },
            ["key"] = "nonexistent"
        };
        var hasResult2 = dispatcher.Invoke("Aspire.Hosting/Dict.has", hasArgs2);

        Assert.NotNull(hasResult2);
        Assert.False(hasResult2.GetValue<bool>());
    }

    [Fact]
    public void Invoke_DictKeys_ReturnsAllKeys()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a dict and get its handle
        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle }
        };

        var result = dispatcher.Invoke("Aspire.Hosting/Dict.keys", args);

        Assert.NotNull(result);
        var keysArray = result as JsonArray;
        Assert.NotNull(keysArray);
        Assert.Equal(2, keysArray.Count);
        Assert.Contains("key1", keysArray.Select(k => k?.GetValue<string>()));
        Assert.Contains("key2", keysArray.Select(k => k?.GetValue<string>()));
    }

    [Fact]
    public void Invoke_DictKeys_ReturnsAllIntKeys()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnIntKeyMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle }
        };

        var result = dispatcher.Invoke("Aspire.Hosting/Dict.keys", args);

        Assert.NotNull(result);
        var keysArray = Assert.IsType<JsonArray>(result);
        Assert.Equal(2, keysArray.Count);
        Assert.Contains(1, keysArray.Select(k => k?.GetValue<int>()));
        Assert.Contains(2, keysArray.Select(k => k?.GetValue<int>()));
    }

    [Fact]
    public void Invoke_DictToObject_ThrowsForNonStringKeyDictionary()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnIntKeyMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle }
        };

        var ex = Assert.Throws<CapabilityException>(() => dispatcher.Invoke("Aspire.Hosting/Dict.toObject", args));
        Assert.Contains("only supports string-key dictionaries", ex.Message);
    }

    [Fact]
    public void Invoke_DictCount_ReturnsEntryCount()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestTypeCategoryCapabilities).Assembly, typeof(AspireExportAttribute).Assembly]);

        // Create a dict and get its handle
        var dictResult = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnMutableDict", null);
        var dictHandle = (dictResult as JsonObject)?["$handle"]?.GetValue<string>();
        Assert.NotNull(dictHandle);

        var args = new JsonObject
        {
            ["dict"] = new JsonObject { ["$handle"] = dictHandle }
        };

        var result = dispatcher.Invoke("Aspire.Hosting/Dict.count", args);

        Assert.NotNull(result);
        Assert.Equal(2, result.GetValue<int>());
    }

    [Fact]
    public void Invoke_AcceptEnum_DispatchesEnumFromString()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestEnumCapabilities).Assembly]);

        var args = new JsonObject
        {
            ["value"] = "ValueB" // Enum as string
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptEnum", args);

        Assert.NotNull(result);
        Assert.Equal("Received: ValueB", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptEnum_DispatchesEnumFromStringCaseInsensitive()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestEnumCapabilities).Assembly]);

        var args = new JsonObject
        {
            ["value"] = "valuec" // lowercase
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptEnum", args);

        Assert.NotNull(result);
        Assert.Equal("Received: ValueC", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_ReturnEnum_ReturnsEnumAsString()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestEnumCapabilities).Assembly]);

        var args = new JsonObject
        {
            ["name"] = "ValueA"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/returnEnum", args);

        Assert.NotNull(result);
        Assert.Equal("ValueA", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptOptionalEnum_WithValue()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestEnumCapabilities).Assembly]);

        var args = new JsonObject
        {
            ["value"] = "ValueB"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptOptionalEnum", args);

        Assert.NotNull(result);
        Assert.Equal("Received: ValueB", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_AcceptOptionalEnum_WithoutValue()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestEnumCapabilities).Assembly]);

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/acceptOptionalEnum", new JsonObject());

        Assert.NotNull(result);
        Assert.Equal("No value", result.GetValue<string>());
    }

    [Fact]
    public void GetDto_DeserializesEnumPropertyFromString()
    {
        var args = new JsonObject
        {
            ["dto"] = new JsonObject
            {
                ["label"] = "test-item",
                ["status"] = "ValueB"
            }
        };

        var result = args.GetDto<TestDtoWithEnum>("dto");

        Assert.NotNull(result);
        Assert.Equal("test-item", result.Label);
        Assert.Equal(TestDispatchEnum.ValueB, result.Status);
    }

    [Fact]
    public void GetDto_DeserializesEnumPropertyFromStringCaseInsensitive()
    {
        var args = new JsonObject
        {
            ["dto"] = new JsonObject
            {
                ["label"] = "item",
                ["status"] = "valuec"
            }
        };

        var result = args.GetDto<TestDtoWithEnum>("dto");

        Assert.NotNull(result);
        Assert.Equal(TestDispatchEnum.ValueC, result.Status);
    }

    [Fact]
    public void GetDto_DeserializesTimeSpanPropertyFromMilliseconds()
    {
        var args = new JsonObject
        {
            ["dto"] = new JsonObject
            {
                ["label"] = "item",
                ["timeout"] = 90_000
            }
        };

        var result = args.GetDto<TestDtoWithEnum>("dto");

        Assert.NotNull(result);
        Assert.Equal(TimeSpan.FromSeconds(90), result.Timeout);
    }

    [Fact]
    public async Task Invoke_YarpClusterDtoCapabilities_ApplyTimeSpansFromMilliseconds()
    {
        // Mirrors the polyglot YARP AppHost fixtures, which send ATS TimeSpan values as milliseconds.
        var yarpAssembly = typeof(Yarp.YarpCluster).Assembly;
        await using var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [yarpAssembly]);
        var cluster = new Yarp.YarpCluster("backend", "http://localhost:5000");
        var handle = handles.Register(cluster, "Aspire.Hosting.Yarp/Aspire.Hosting.Yarp.YarpCluster");

        dispatcher.Invoke("Aspire.Hosting.Yarp/withForwarderRequestConfig", new JsonObject
        {
            ["cluster"] = new JsonObject { ["$handle"] = handle },
            ["config"] = new JsonObject { ["activityTimeout"] = 3_000 }
        });
        dispatcher.Invoke("Aspire.Hosting.Yarp/withHealthCheckConfig", new JsonObject
        {
            ["cluster"] = new JsonObject { ["$handle"] = handle },
            ["config"] = new JsonObject
            {
                ["active"] = new JsonObject { ["interval"] = 5_000, ["timeout"] = 2_000 },
                ["passive"] = new JsonObject { ["reactivationPeriod"] = 10_000 }
            }
        });

        Assert.Equal(TimeSpan.FromSeconds(3), cluster.ClusterConfig.HttpRequest?.ActivityTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), cluster.ClusterConfig.HealthCheck?.Active?.Interval);
        Assert.Equal(TimeSpan.FromSeconds(2), cluster.ClusterConfig.HealthCheck?.Active?.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(10), cluster.ClusterConfig.HealthCheck?.Passive?.ReactivationPeriod);
    }

    [Fact]
    public void GetDto_ReturnsNullWhenPropertyMissing()
    {
        var args = new JsonObject();

        var result = args.GetDto<TestDtoWithEnum>("dto");

        Assert.Null(result);
    }

    // Builder-to-resource unwrapping tests
    // These test the scenario where a handle contains an IResourceBuilder<T> but the
    // property/method being invoked is declared on the resource type T.
    // This happens in TypeScript polyglot apps when ATS maps both IResourceBuilder<T>
    // and T to the same type ID.
    [Fact]
    public void Invoke_PropertyGetter_ResolvesBuilderToResource()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithProperties).Assembly]);

        // Create a resource and wrap it in a builder, but register the BUILDER in the handle registry
        var resource = new TestResourceWithProperties("test-resource") { Color = "blue" };
        var builder = new TestResourceBuilder<TestResourceWithProperties>(resource);
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithProperties");
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        // Invoke the property getter - the property is on TestResourceWithProperties, but handle contains the builder
        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithProperties.color", args);

        Assert.NotNull(result);
        Assert.Equal("blue", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_PropertySetter_ResolvesBuilderToResource()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithProperties).Assembly]);

        var resource = new TestResourceWithProperties("test-resource") { Color = "red" };
        var builder = new TestResourceBuilder<TestResourceWithProperties>(resource);
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithProperties");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["value"] = "green"
        };

        dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithProperties.setColor", args);

        Assert.Equal("green", resource.Color);
    }

    [Fact]
    public void Invoke_InstanceMethod_ResolvesBuilderToResource()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithMethods).Assembly]);

        var resource = new TestResourceWithMethods("test-resource");
        var builder = new TestResourceBuilder<TestResourceWithMethods>(resource);
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithMethods");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = handleId },
            ["prefix"] = "hello"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithMethods.greet", args);

        Assert.NotNull(result);
        Assert.Equal("hello, test-resource!", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_PropertyGetter_WorksDirectlyOnResource()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithProperties).Assembly]);

        // When the handle contains the resource directly (not wrapped in a builder), it should still work
        var resource = new TestResourceWithProperties("test-resource") { Color = "yellow" };
        var handleId = handles.Register(resource, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithProperties");
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithProperties.color", args);

        Assert.NotNull(result);
        Assert.Equal("yellow", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_PropertyGetter_ResolvesInheritedPropertyViaBuilder()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithProperties).Assembly]);

        var resource = new TestResourceWithProperties("my-resource") { Color = "red" };
        var builder = new TestResourceBuilder<TestResourceWithProperties>(resource);
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithProperties");
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithProperties.name", args);

        Assert.NotNull(result);
        Assert.Equal("my-resource", result.GetValue<string>());
    }

    [Fact]
    public void Invoke_PropertyGetter_ThrowsWhenHandleIsUnrelatedType()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithProperties).Assembly]);

        var handleId = handles.Register("not-a-resource", "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestResourceWithProperties");
        var args = new JsonObject { ["context"] = new JsonObject { ["$handle"] = handleId } };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithProperties.color", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Contains("parameter 'context'", ex.Message);
        Assert.Contains("TestResourceWithProperties", ex.Message);
    }

    [Fact]
    public void Invoke_TypeMismatch_UsesResourceNamesInsteadOfClrTypes()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestPolyglotErrorCapabilities).Assembly]);

        var target = new TestResourceWithProperties("frontend");
        var wrongSource = new TestResourceWithProperties("backend");
        var targetHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(target), "target-type");
        var sourceHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(wrongSource), "source-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = targetHandleId },
            ["source"] = new JsonObject { ["$handle"] = sourceHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withReference", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Contains("Could not invoke 'withReference' on resource 'frontend'", ex.Message);
        Assert.Contains("parameter 'source' expects a resource builder for a resource with a connection string", ex.Message);
        Assert.Contains("a resource builder for a TestResourceWithProperties named 'backend'", ex.Message);
        Assert.DoesNotContain("Aspire.Hosting.", ex.Message);
    }

    [Fact]
    public void Invoke_InternalError_IsWrappedWithTargetResourceAndScrubbedMethodName()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestPolyglotErrorCapabilities).Assembly]);

        var resource = new TestResourceWithProperties("api");
        var builderHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(resource), "target-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = builderHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withEndpoint", args));

        Assert.Equal(AtsErrorCodes.InternalError, ex.Error.Code);
        Assert.Contains("Could not invoke 'withEndpoint' on resource 'api'", ex.Message);
        Assert.Contains("Multiple calls to withEndpoint can conflict.", ex.Message);
        Assert.DoesNotContain("WithEndpoint", ex.Message);
    }

    [Fact]
    public void Invoke_GenericBuilderCapability_AllowsBuilderHandleAndPreservesUnderlyingMessage()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestGenericPolyglotErrorCapabilities).Assembly]);

        var resource = new TestEndpointResource("officiator");
        var builderHandleId = handles.Register(new TestResourceBuilder<TestEndpointResource>(resource), "target-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = builderHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withHttpEndpoint", args));

        Assert.Equal(AtsErrorCodes.InternalError, ex.Error.Code);
        Assert.Contains("Endpoint with name 'http' already exists on resource 'officiator'.", ex.Message);
        Assert.Contains("Multiple calls to withEndpoint", ex.Message);
        Assert.DoesNotContain("WithEndpoint", ex.Message);
    }

    [Fact]
    public void Invoke_GenericBuilderCapability_TypeMismatchUsesConstraintDescription()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestGenericPolyglotErrorCapabilities).Assembly]);

        var resource = new TestEndpointResource("officiator");
        var resourceHandleId = handles.Register(resource, "target-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = resourceHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withHttpEndpoint", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Contains("expects a resource builder for a resource with endpoints", ex.Message);
        Assert.Contains("got resource 'officiator'", ex.Message);
    }

    [Fact]
    public void Invoke_GenericBuilderCapability_WithIncompatibleBuilderHandle_UsesFriendlyTypeMismatch()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestGenericPolyglotErrorCapabilities).Assembly]);

        var resource = new TestResourceWithProperties("backend");
        var builderHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(resource), "target-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = builderHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withHttpEndpoint", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Contains("expects a resource builder for a resource with endpoints", ex.Message);
        Assert.Contains("got a resource builder for a TestResourceWithProperties named 'backend'", ex.Message);
        Assert.Equal("builder", ex.Error.Details?.Parameter);
        Assert.Equal("a resource builder for a resource with endpoints", ex.Error.Details?.Expected);
        Assert.Equal("a resource builder for a TestResourceWithProperties named 'backend'", ex.Error.Details?.Actual);
    }

    [Fact]
    public void Invoke_PropertySetter_WithHandleValue_UsesTargetAndActualResourceNames()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestResourceWithProperties).Assembly]);

        var target = new TestResourceWithProperties("frontend");
        var wrongValue = new TestResourceWithProperties("backend");
        var targetHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(target), "target-type");
        var valueHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(wrongValue), "value-type");
        var args = new JsonObject
        {
            ["context"] = new JsonObject { ["$handle"] = targetHandleId },
            ["value"] = new JsonObject { ["$handle"] = valueHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/TestResourceWithProperties.setColor", args));

        Assert.Equal(AtsErrorCodes.TypeMismatch, ex.Error.Code);
        Assert.Contains("Could not invoke 'setColor' on resource 'frontend'", ex.Message);
        Assert.Contains("parameter 'value' expects a string", ex.Message);
        Assert.Contains("named 'backend'", ex.Message);
        Assert.Equal("value", ex.Error.Details?.Parameter);
        Assert.Equal("a string", ex.Error.Details?.Expected);
        Assert.Equal("a resource builder for a TestResourceWithProperties named 'backend'", ex.Error.Details?.Actual);
    }

    [Fact]
    public void Invoke_TypeMismatch_PopulatesFriendlyErrorDetails()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestPolyglotErrorCapabilities).Assembly]);

        var target = new TestResourceWithProperties("frontend");
        var wrongSource = new TestResourceWithProperties("backend");
        var targetHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(target), "target-type");
        var sourceHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(wrongSource), "source-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = targetHandleId },
            ["source"] = new JsonObject { ["$handle"] = sourceHandleId }
        };

        var ex = Assert.Throws<CapabilityException>(() =>
            dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/withReference", args));

        Assert.Equal("source", ex.Error.Details?.Parameter);
        Assert.Equal("a resource builder for a resource with a connection string", ex.Error.Details?.Expected);
        Assert.Equal("a resource builder for a TestResourceWithProperties named 'backend'", ex.Error.Details?.Actual);
    }

    [Fact]
    public void PolyglotFormatter_CreateInternalError_UsesBuilderHandleResourceName()
    {
        var handles = new HandleRegistry();
        var resource = new TestResourceWithProperties("orders");
        var builderHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(resource), "target-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = builderHandleId }
        };

        var ex = PolyglotCapabilityErrorFormatter.CreateInternalError(
            "Aspire.Hosting.RemoteHost.Tests/withEndpoint",
            "withEndpoint",
            "WithEndpoint",
            args,
            handles,
            new InvalidOperationException("WithEndpoint failed.\r\nTry again."),
            targetParameterName: "builder");

        var capabilityException = ex.ToCapabilityException();

        Assert.Equal(AtsErrorCodes.InternalError, capabilityException.Error.Code);
        Assert.Equal("Could not invoke 'withEndpoint' on resource 'orders': withEndpoint failed. Try again.", capabilityException.Message);
        Assert.DoesNotContain("WithEndpoint", capabilityException.Message);
    }

    [Fact]
    public void PolyglotFormatter_CreateInternalError_StripsBareCarriageReturnArtifacts()
    {
        var handles = new HandleRegistry();
        var resource = new TestResourceWithProperties("orders");
        var builderHandleId = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(resource), "target-type");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = builderHandleId }
        };

        var ex = PolyglotCapabilityErrorFormatter.CreateInternalError(
            "Aspire.Hosting.RemoteHost.Tests/withEndpoint",
            "withEndpoint",
            "WithEndpoint",
            args,
            handles,
            new InvalidOperationException("The service collection cannot be modified because it is read-only.\r"),
            targetParameterName: "builder");

        var capabilityException = ex.ToCapabilityException();

        Assert.Equal(
            "Could not invoke 'withEndpoint' on resource 'orders': The service collection cannot be modified because it is read-only.",
            capabilityException.Message);
        Assert.DoesNotContain('\r', capabilityException.Message);
    }

    [Fact]
    public void PolyglotFormatter_CreateTypeMismatch_UsesBuilderResourceNames()
    {
        var handles = new HandleRegistry();
        var target = new TestResourceWithProperties("frontend");
        var wrongSource = new TestResourceWithProperties("backend");
        var args = new JsonObject
        {
            ["builder"] = new JsonObject { ["$handle"] = handles.Register(new TestResourceBuilder<TestResourceWithProperties>(target), "target-type") }
        };

        var ex = PolyglotCapabilityErrorFormatter.CreateTypeMismatch(
            "Aspire.Hosting.RemoteHost.Tests/withReference",
            "withReference",
            args,
            handles,
            "source",
            typeof(IResourceBuilder<IResourceWithConnectionString>),
            new TestResourceBuilder<TestResourceWithProperties>(wrongSource),
            "builder");

        var capabilityException = ex.ToCapabilityException();

        Assert.Equal(AtsErrorCodes.TypeMismatch, capabilityException.Error.Code);
        Assert.Contains("Could not invoke 'withReference' on resource 'frontend'", capabilityException.Message);
        Assert.Contains("resource builder for a TestResourceWithProperties named 'backend'", capabilityException.Message);
        Assert.Equal("a resource builder for a resource with a connection string", capabilityException.Error.Details?.Expected);
        Assert.Equal("a resource builder for a TestResourceWithProperties named 'backend'", capabilityException.Error.Details?.Actual);
    }

    [Fact]
    public void PolyglotFormatter_CreateInternalError_WithoutTargetHandle_OmitsResourceContext()
    {
        var handles = new HandleRegistry();

        var ex = PolyglotCapabilityErrorFormatter.CreateInternalError(
            "Aspire.Hosting.RemoteHost.Tests/createGlobal",
            "createGlobal",
            "CreateGlobal",
            args: null,
            handles,
            new InvalidOperationException("CreateGlobal failed."));

        var capabilityException = ex.ToCapabilityException();

        Assert.Equal("Could not invoke 'createGlobal': createGlobal failed.", capabilityException.Message);
        Assert.DoesNotContain("on resource", capabilityException.Message);
    }

    // Regression test for https://github.com/microsoft/aspire/issues/17273 — TypeScript
    // and other polyglot app host users may not have the .NET SDK available, so the
    // Kestrel-generated `dotnet dev-certs` guidance is replaced with `aspire certs trust`
    // and the fwlink is replaced with an aspire.dev docs link when surfacing through the
    // polyglot capability layer.
    [Fact]
    public void PolyglotFormatter_CreateInternalError_RewritesKestrelDevCertGuidanceForPolyglotHosts()
    {
        var handles = new HandleRegistry();

        const string KestrelMessage =
            "Unable to configure HTTPS endpoint. No server certificate was specified, " +
            "and the default developer certificate could not be found or is out of date. " +
            "To generate a developer certificate run 'dotnet dev-certs https'. " +
            "To trust the certificate (Windows and macOS only) run 'dotnet dev-certs https --trust'. " +
            "For more information on configuring HTTPS see https://go.microsoft.com/fwlink/?linkid=848054.";

        var ex = PolyglotCapabilityErrorFormatter.CreateInternalError(
            "Aspire.Hosting/run",
            "run",
            "RunAsync",
            args: null,
            handles,
            new InvalidOperationException(KestrelMessage));

        var capabilityException = ex.ToCapabilityException();

        Assert.DoesNotContain("dotnet dev-certs", capabilityException.Message);
        Assert.DoesNotContain("go.microsoft.com/fwlink", capabilityException.Message);
        Assert.Contains("aspire certs trust", capabilityException.Message);
        Assert.Contains("https://aspire.dev/docs/", capabilityException.Message);
    }

    [Fact]
    public void Invoke_StaticMethodTakingRawResource_UnwrapsBuilderHandle()
    {
        var handles = new HandleRegistry();
        var dispatcher = new CapabilityDispatcher(handles, CreateTestMarshaller(handles), [typeof(TestRawResourceCapabilities).Assembly]);

        var resource = new TestConnectionStringResource("mydb");
        var builder = new TestResourceBuilder<TestConnectionStringResource>(resource);
        var handleId = handles.Register(builder, "Aspire.Hosting.RemoteHost.Tests/Aspire.Hosting.RemoteHost.Tests.TestConnectionStringResource");

        var args = new JsonObject
        {
            ["resource"] = new JsonObject { ["$handle"] = handleId },
            ["key"] = "Host"
        };

        var result = dispatcher.Invoke("Aspire.Hosting.RemoteHost.Tests/findConnectionPropertyKey", args);

        Assert.NotNull(result);
        Assert.Equal("Host", result.GetValue<string>());
    }

    private static CapabilityDispatcher CreateDispatcher(params System.Reflection.Assembly[] assemblies)
    {
        var handles = new HandleRegistry();
        var marshaller = CreateTestMarshaller(handles);
        return new CapabilityDispatcher(handles, marshaller, assemblies);
    }

    private static AtsMarshaller CreateTestMarshaller(HandleRegistry? handles = null, CancellationTokenRegistry? ctRegistry = null)
    {
        handles ??= new HandleRegistry();
        ctRegistry ??= new CancellationTokenRegistry();
        var context = new AtsContext { Capabilities = [], HandleTypes = [], DtoTypes = [], EnumTypes = [] };
        return new AtsMarshaller(handles, context, ctRegistry, new Lazy<AtsCallbackProxyFactory>(() => throw new NotImplementedException()));
    }

    private static (AtsMarshaller Marshaller, AtsCallbackProxyFactory CallbackFactory) CreateTestMarshallerWithCallbacks(
        HandleRegistry handles,
        ICallbackInvoker invoker,
        params System.Reflection.Assembly[] assemblies)
    {
        var ctRegistry = new CancellationTokenRegistry();
        var context = AtsCapabilityScanner.ScanAssemblies(assemblies).ToAtsContext();
        AtsCallbackProxyFactory? callbackFactory = null;
        var marshaller = new AtsMarshaller(handles, context, ctRegistry, new Lazy<AtsCallbackProxyFactory>(() => callbackFactory!));
        callbackFactory = new AtsCallbackProxyFactory(invoker, handles, ctRegistry, marshaller);
        return (marshaller, callbackFactory);
    }
}

/// <summary>
/// Simulates a guest callback that calls back into the remote host before completing.
/// </summary>
internal sealed class ReentrantCallbackInvoker(Func<Task> onInvoke) : ICallbackInvoker
{
    private int _invocationCount;

    public int InvocationCount => Volatile.Read(ref _invocationCount);
    public bool IsConnected => true;

    public async Task<TResult> InvokeAsync<TResult>(string callbackId, JsonNode? args, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _invocationCount);
        await onInvoke().ConfigureAwait(false);
        return default!;
    }

    public Task InvokeAsync(string callbackId, JsonNode? args, CancellationToken cancellationToken = default)
        => InvokeAsync<JsonNode?>(callbackId, args, cancellationToken);

    public Task<TResult> InvokeAsync<TResult>(string callbackId, JsonNode? args, CancellationToken cancellationToken, TimeSpan timeout)
        => InvokeAsync<TResult>(callbackId, args, cancellationToken);
}

/// <summary>
/// Captures the synchronization context observed by callback invocation.
/// </summary>
internal sealed class TestSynchronizationContextCallbackInvoker : ICallbackInvoker
{
    public List<(string CallbackId, JsonNode? Args)> Invocations { get; } = [];
    public SynchronizationContext? LastObservedSynchronizationContext { get; private set; }
    public bool IsConnected => true;

    public Task<TResult> InvokeAsync<TResult>(string callbackId, JsonNode? args, CancellationToken cancellationToken = default)
    {
        LastObservedSynchronizationContext = SynchronizationContext.Current;
        Invocations.Add((callbackId, args));

        return Task.FromResult(default(TResult)!);
    }

    public Task<TResult> InvokeAsync<TResult>(string callbackId, JsonNode? args, CancellationToken cancellationToken, TimeSpan timeout) =>
        InvokeAsync<TResult>(callbackId, args, cancellationToken);

    public Task InvokeAsync(string callbackId, JsonNode? args, CancellationToken cancellationToken = default)
    {
        LastObservedSynchronizationContext = SynchronizationContext.Current;
        Invocations.Add((callbackId, args));

        return Task.CompletedTask;
    }
}

/// <summary>
/// Test capabilities for scanning.
/// </summary>
internal static class TestCapabilities
{
    /// <ats-summary>Test method</ats-summary>
    [AspireExport]
    public static string TestMethod(string value)
    {
        return value.ToUpperInvariant();
    }

    /// <ats-summary>Method with optional parameter</ats-summary>
    [AspireExport]
    public static string WithOptional(string required, string optional = "default")
    {
        return $"{required}:{optional}";
    }

    [AspireExport]
    public static string ThrowsArgumentException(string value)
    {
        throw new ArgumentException("The value is invalid", nameof(value));
    }

    /// <ats-summary>Async method returning Task</ats-summary>
    [AspireExport("asyncVoid")]
    public static async Task AsyncVoidMethod(string value)
    {
        await Task.Delay(1);
        _ = value; // Use the parameter to avoid warning
    }

    /// <ats-summary>Async method returning Task&lt;T&gt;</ats-summary>
    [AspireExport]
    public static async Task<string> AsyncWithResult(string value)
    {
        await Task.Delay(1);
        return value.ToUpperInvariant();
    }

    /// <ats-summary>Async method returning ValueTask&lt;T&gt;</ats-summary>
    [AspireExport]
    public static async ValueTask<string> AsyncValueTaskWithResult(string value)
    {
        await Task.Delay(1);
        return value.ToUpperInvariant();
    }

    /// <ats-summary>Async method that throws</ats-summary>
    [AspireExport]
    public static async Task<string> AsyncThrows(string value)
    {
        await Task.Delay(1);
        throw new InvalidOperationException("Async error: " + value);
    }

    /// <ats-summary>Tests cancellation token round-tripping</ats-summary>
    [AspireExport]
    public static bool CanObserveCancellation(CancellationToken cancellationToken)
    {
        return cancellationToken.IsCancellationRequested;
    }
}

/// <summary>
/// Test capabilities that exercise polyglot-specific error shaping.
/// </summary>
internal static class TestPolyglotErrorCapabilities
{
    /// <ats-summary>Adds a reference to another resource</ats-summary>
    [AspireExport("withReference")]
    public static void WithReference(IResourceBuilder<TestResourceWithProperties> builder, IResourceBuilder<IResourceWithConnectionString> source)
    {
        _ = builder;
        _ = source;
    }

    /// <ats-summary>Adds an endpoint</ats-summary>
    [AspireExport("withEndpoint")]
    public static void WithEndpoint(IResourceBuilder<TestResourceWithProperties> builder)
    {
        _ = builder;
        throw new InvalidOperationException("Multiple calls to WithEndpoint can conflict.");
    }
}

internal static class TestGenericPolyglotErrorCapabilities
{
    /// <ats-summary>Adds an HTTP endpoint</ats-summary>
    [AspireExport("withHttpEndpoint")]
    public static void WithHttpEndpoint<T>(IResourceBuilder<T> builder) where T : IResourceWithEndpoints
    {
        throw new DistributedApplicationException(
            $"Endpoint with name 'http' already exists on resource '{builder.Resource.Name}'. Endpoint name may not have been explicitly specified and was derived automatically from scheme argument (e.g. 'http', 'https', or 'tcp'). Multiple calls to WithEndpoint (and related methods) may result in a conflict if name argument is not specified. Each endpoint must have a unique name. For more information on networking in Aspire see: https://aka.ms/aspire/networking");
    }
}

/// <summary>
/// Test context type for context type tests.
/// </summary>
[AspireExport(ExposeProperties = true)]
internal sealed class TestContextType
{
    public string Name { get; set; } = "default-name";
    public int Count { get; set; } = 42;
    public bool IsEnabled { get; set; } = true;

    // This property should be skipped - IDisposable is not ATS-compatible
    public IDisposable? NonAtsProperty { get; set; }
}

[AspireExport(ExposeProperties = true)]
internal sealed class TestCancellationTokenContext
{
    public CancellationToken CancellationToken { get; set; }

    [AspireExport("contextCallbackWithInfiniteTimeout")]
    public Task InvokeCallback([AspireCallbackTimeout(Timeout.Infinite)] Func<Task> callback)
    {
        CancellationToken.ThrowIfCancellationRequested();
        return callback();
    }
}

/// <summary>
/// Test context type to verify context properties work.
/// </summary>
[AspireExport(ExposeProperties = true)]
internal sealed class VersionedContextType
{
    public string Value { get; set; } = "v2";
}

/// <summary>
/// Test nested context type - simulates DistributedApplicationExecutionContext.
/// This type is used as a property type in another context type.
/// </summary>
[AspireExport(ExposeProperties = true)]
internal sealed class TestNestedContextType
{
    public string Operation { get; set; } = "Run";
    public bool IsPublishMode { get; set; }
}

/// <summary>
/// Test parent context type - simulates EnvironmentCallbackContext.
/// Has a property whose type is another context type (TestNestedContextType).
/// </summary>
[AspireExport(ExposeProperties = true)]
internal sealed class TestParentContextType
{
    public TestParentContextType(TestNestedContextType nestedContext)
    {
        NestedContext = nestedContext ?? throw new ArgumentNullException(nameof(nestedContext));
    }

    /// <summary>
    /// Property whose type is another context type - simulates ExecutionContext property.
    /// </summary>
    public TestNestedContextType NestedContext { get; }

    public string Name { get; set; } = "parent";
}

/// <summary>
/// Test type for instance method tests.
/// </summary>
[AspireExport(ExposeMethods = true)]
internal sealed class TestTypeWithMethods
{
    public bool WasCalled { get; private set; }

    public void DoSomething()
    {
        WasCalled = true;
    }

#pragma warning disable CA1822 // Mark members as static - testing instance methods
    public int CalculateSum(int a, int b)
    {
        return a + b;
    }

    public async Task<string> ProcessAsync(string input)
    {
        await Task.Delay(1);
        return input.ToUpperInvariant();
    }

    public async ValueTask<string> ProcessValueTaskAsync(string input)
    {
        await Task.Delay(1);
        return input.ToUpperInvariant();
    }

    // This should NOT be exposed - private method
#pragma warning disable IDE0051 // Remove unused private member - testing that private methods are not exposed
    private void PrivateMethod()
    {
    }
#pragma warning restore IDE0051
#pragma warning restore CA1822
}

/// <summary>
/// Test capabilities with callback parameters.
/// </summary>
internal static class TestCapabilitiesWithCallback
{
    /// <summary>
    /// A method that accepts a callback but doesn't invoke it.
    /// </summary>
    /// <ats-summary>Method with callback parameter</ats-summary>
    [AspireExport]
    public static string WithCallback(string value, Action callback)
    {
        // The callback is provided but we don't invoke it in this test
        _ = callback;
        return $"PROCESSED: {value}";
    }

    /// <summary>
    /// A method that invokes the callback.
    /// </summary>
    /// <ats-summary>Method that invokes callback</ats-summary>
    [AspireExport]
    public static void InvokeCallback(Func<Task> callback)
    {
        callback().GetAwaiter().GetResult();
    }

    [AspireExport]
    public static Task InvokeCallbackWithExtendedTimeout([AspireCallbackTimeout(2000)] Func<Task> callback) => callback();

    [AspireExport]
    public static Task InvokeCallbackWithInfiniteTimeout([AspireCallbackTimeout(Timeout.Infinite)] Func<Task> callback) => callback();

    /// <summary>
    /// A method that invokes a typed callback with arguments.
    /// </summary>
    /// <ats-summary>Method that invokes typed callback</ats-summary>
    [AspireExport]
    public static void InvokeTypedCallback(Func<string, Task> callback)
    {
        callback("hello from C#").GetAwaiter().GetResult();
    }

    /// <summary>
    /// A method with an async callback that returns a value.
    /// </summary>
    /// <ats-summary>Method with async callback returning value</ats-summary>
    [AspireExport]
    public static int WithAsyncCallback(Func<Task<int>> callback)
    {
        return callback().GetAwaiter().GetResult();
    }
}

internal static class TestCapabilitiesWithBackgroundThreadDispatch
{
    public static int LastObservedThreadId { get; private set; }

    public static void ResetLastObservedThreadId()
    {
        LastObservedThreadId = 0;
    }

    /// <ats-summary>Captures the current thread for inline sync invocation</ats-summary>
    [AspireExport]
    public static int SyncInlineThreadProbe()
    {
        return Environment.CurrentManagedThreadId;
    }

    /// <ats-summary>Captures the current thread for background-thread sync invocation</ats-summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static int SyncBackgroundThreadProbe()
    {
        return Environment.CurrentManagedThreadId;
    }

    /// <ats-summary>Captures the current thread for Task&lt;T&gt; invocation</ats-summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static Task<int> TaskBackgroundThreadProbe()
    {
        return Task.FromResult(Environment.CurrentManagedThreadId);
    }

    /// <ats-summary>Captures the current thread for Task invocation</ats-summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static Task NonGenericTaskBackgroundThreadProbe()
    {
        LastObservedThreadId = Environment.CurrentManagedThreadId;
        return Task.CompletedTask;
    }

    /// <ats-summary>Captures the current thread for ValueTask&lt;T&gt; invocation</ats-summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static ValueTask<int> ValueTaskBackgroundThreadProbe()
    {
        return ValueTask.FromResult(Environment.CurrentManagedThreadId);
    }

    /// <ats-summary>Captures the current thread for ValueTask invocation</ats-summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static ValueTask NonGenericValueTaskBackgroundThreadProbe()
    {
        LastObservedThreadId = Environment.CurrentManagedThreadId;
        return ValueTask.CompletedTask;
    }

    /// <ats-summary>Synchronously invokes a callback from a Task-returning capability</ats-summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static Task InvokeSyncCallbackFromAsyncBackgroundThreadProbe(Func<Task> callback)
    {
        LastObservedThreadId = Environment.CurrentManagedThreadId;
        callback().GetAwaiter().GetResult();

        return Task.CompletedTask;
    }
}

internal static class TestCapabilitiesWithInvocationGate
{
    private static readonly object s_lock = new();
    private static readonly List<string> s_enteredOrder = [];
    private static int s_activeInvocations;
    private static int s_maxActiveInvocations;

    public static ManualResetEventSlim FirstEntered { get; private set; } = new();
    public static ManualResetEventSlim ReleaseFirst { get; private set; } = new();

    public static int MaxActiveInvocations
    {
        get
        {
            lock (s_lock)
            {
                return s_maxActiveInvocations;
            }
        }
    }

    public static string[] EnteredOrder
    {
        get
        {
            lock (s_lock)
            {
                return [.. s_enteredOrder];
            }
        }
    }

    public static void Reset()
    {
        lock (s_lock)
        {
            s_activeInvocations = 0;
            s_maxActiveInvocations = 0;
            s_enteredOrder.Clear();
            FirstEntered = new();
            ReleaseFirst = new();
        }
    }

    /// <ats-summary>Records overlapping synchronous capability invocations</ats-summary>
    [AspireExport]
    public static void GateProbe(string name)
    {
        lock (s_lock)
        {
            s_activeInvocations++;
            s_maxActiveInvocations = Math.Max(s_maxActiveInvocations, s_activeInvocations);
            s_enteredOrder.Add(name);
        }

        try
        {
            if (name == "first")
            {
                FirstEntered.Set();
                if (!ReleaseFirst.Wait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("The first gate probe invocation was not released.");
                }
            }
        }
        finally
        {
            lock (s_lock)
            {
                s_activeInvocations--;
            }
        }
    }

    /// <ats-summary>Synchronously waits for a guest callback from a gated invocation</ats-summary>
    [AspireExport]
    public static void InvokeCallbackFromGatedInvocation(Func<Task> callback)
    {
        callback().GetAwaiter().GetResult();
    }

    /// <ats-summary>Synchronously waits for a guest callback with an explicit timeout from a gated invocation</ats-summary>
    [AspireExport]
    public static void InvokeCallbackWithTimeoutFromGatedInvocation([AspireCallbackTimeout(Timeout.Infinite)] Func<Task> callback)
    {
        callback().GetAwaiter().GetResult();
    }

    /// <ats-summary>Synchronously waits for a guest callback offloaded to the thread pool from a gated invocation</ats-summary>
    [AspireExport]
    public static void InvokeOffloadedCallbackFromGatedInvocation(Func<Task> callback)
    {
        Task.Run(callback).GetAwaiter().GetResult();
    }
}

/// <summary>
/// Test capabilities for Array, Union type, List, and Dict marshalling.
/// </summary>
internal static class TestTypeCategoryCapabilities
{
    /// <ats-summary>Sums an integer array</ats-summary>
    [AspireExport]
    public static int SumArray(int[] values)
    {
        return values.Sum();
    }

    /// <ats-summary>Returns a string array</ats-summary>
    [AspireExport]
    public static string[] ReturnArray(int count)
    {
        return Enumerable.Range(0, count).Select(i => $"item{i}").ToArray();
    }

    /// <ats-summary>Accepts a readonly list</ats-summary>
    [AspireExport("acceptReadOnlyList")]
    public static int SumReadOnlyList(IReadOnlyList<int> values)
    {
        return values.Sum();
    }

    /// <ats-summary>Accepts a union of string or int</ats-summary>
    [AspireExport]
    public static string AcceptUnion([AspireUnion(typeof(string), typeof(int))] object value)
    {
        return value.ToString()!;
    }

    /// <ats-summary>Accepts a union of DTO or string array</ats-summary>
    [AspireExport("acceptDtoUnion")]
    public static string AcceptDtoUnion([AspireUnion(typeof(TestUnionDto), typeof(string[]))] object value)
    {
        return value switch
        {
            TestUnionDto dto => dto.Label ?? string.Empty,
            string[] values => string.Join(",", values),
            _ => throw new InvalidOperationException($"Unexpected union value type: {value.GetType().Name}")
        };
    }

    /// <ats-summary>Accepts a union of enum or string</ats-summary>
    [AspireExport("acceptEnumStringUnion")]
    public static string AcceptEnumStringUnion([AspireUnion(typeof(TestDispatchEnum), typeof(string))] object value)
    {
        return value switch
        {
            TestDispatchEnum enumValue => $"enum:{enumValue}",
            string text => $"string:{text}",
            _ => throw new InvalidOperationException($"Unexpected union value type: {value.GetType().Name}")
        };
    }

    /// <ats-summary>Accepts an expression value</ats-summary>
    [AspireExport("acceptExpressionValue")]
    public static string AcceptExpressionValue(IExpressionValue value)
    {
        return value is IResource resource ? resource.Name : value.GetType().Name;
    }

    /// <ats-summary>Accepts a union of resource handle or string</ats-summary>
    [AspireExport("acceptHandleUnion")]
    public static string AcceptHandleUnion([AspireUnion(typeof(TestResourceWithProperties), typeof(string))] object value)
    {
        return value switch
        {
            TestResourceWithProperties resource => resource.Name,
            string text => text,
            _ => throw new InvalidOperationException($"Unexpected union value type: {value.GetType().Name}")
        };
    }

    /// <ats-summary>Returns a mutable List&lt;string&gt;</ats-summary>
    [AspireExport]
    public static List<object> ReturnMutableList()
    {
        return ["first", "second", "third"];
    }

    /// <ats-summary>Returns a mutable List&lt;int&gt;</ats-summary>
    [AspireExport("returnTypedMutableList")]
    public static List<int> ReturnTypedMutableList()
    {
        return [10, 20, 30];
    }

    /// <ats-summary>Returns a mutable Dictionary&lt;string, object&gt;</ats-summary>
    [AspireExport("returnMutableDict")]
    public static Dictionary<string, object> ReturnMutableDict()
    {
        return new Dictionary<string, object>
        {
            ["key1"] = "value1",
            ["key2"] = 42
        };
    }

    /// <ats-summary>Returns a mutable Dictionary&lt;string, int&gt;</ats-summary>
    [AspireExport("returnTypedMutableDict")]
    public static Dictionary<string, int> ReturnTypedMutableDict()
    {
        return new Dictionary<string, int>
        {
            ["key1"] = 10,
            ["key2"] = 20
        };
    }

    /// <ats-summary>Returns a mutable Dictionary&lt;int, string&gt;</ats-summary>
    [AspireExport("returnIntKeyMutableDict")]
    public static Dictionary<int, string> ReturnIntKeyMutableDict()
    {
        return new Dictionary<int, string>
        {
            [1] = "one",
            [2] = "two"
        };
    }
}

/// <summary>
/// Test enum for enum dispatch tests.
/// </summary>
internal enum TestDispatchEnum
{
    ValueA,
    ValueB,
    ValueC
}

/// <summary>
/// Test capabilities for enum dispatch.
/// </summary>
internal static class TestEnumCapabilities
{
    /// <ats-summary>Accepts an enum parameter</ats-summary>
    [AspireExport]
    public static string AcceptEnum(TestDispatchEnum value)
    {
        return $"Received: {value}";
    }

    /// <ats-summary>Returns an enum value</ats-summary>
    [AspireExport]
    public static TestDispatchEnum ReturnEnum(string name)
    {
        return Enum.Parse<TestDispatchEnum>(name);
    }

    /// <ats-summary>Accepts an optional enum parameter</ats-summary>
    [AspireExport]
    public static string AcceptOptionalEnum(TestDispatchEnum? value = null)
    {
        return value.HasValue ? $"Received: {value.Value}" : "No value";
    }
}

/// <summary>
/// Test DTO with an enum property for GetDto deserialization tests.
/// </summary>
internal sealed class TestDtoWithEnum
{
    public string? Label { get; set; }
    public TestDispatchEnum Status { get; set; }
    public TimeSpan? Timeout { get; set; }
}

[AspireDto]
internal sealed class TestUnionDto
{
    public string? Label { get; set; }
}

/// <summary>
/// A minimal IResourceBuilder implementation for testing builder-to-resource unwrapping.
/// </summary>
internal sealed class TestResourceBuilder<T> : IResourceBuilder<T> where T : IResource
{
    public TestResourceBuilder(T resource)
    {
        Resource = resource;
    }

    public T Resource { get; }
    public IDistributedApplicationBuilder ApplicationBuilder => throw new NotImplementedException();

    public IResourceBuilder<T> WithAnnotation<TAnnotation>(TAnnotation annotation, ResourceAnnotationMutationBehavior behavior = ResourceAnnotationMutationBehavior.Append) where TAnnotation : IResourceAnnotation
        => throw new NotImplementedException();
}

/// <summary>
/// A resource that is an <see cref="IExpressionValue"/> but not an <see cref="IResourceWithConnectionString"/>.
/// </summary>
internal sealed class TestExpressionValueResource(string name) : Resource(name), IExpressionValue
{
    public string ValueExpression => $"{{{Name}.value}}";

    public ValueTask<string?> GetValueAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("expression-value");
}

/// <summary>
/// Test resource type with properties that should be accessible via builder handles.
/// </summary>
[AspireExport(ExposeProperties = true)]
internal sealed class TestResourceWithProperties : Resource
{
    public TestResourceWithProperties(string name) : base(name) { }

    public string Color { get; set; } = "default";
}

internal sealed class TestEndpointResource : Resource, IResourceWithEndpoints
{
    public TestEndpointResource(string name) : base(name)
    {
    }
}

/// <summary>
/// Test resource type with instance methods that should be accessible via builder handles.
/// </summary>
[AspireExport(ExposeMethods = true)]
internal sealed class TestResourceWithMethods : Resource
{
    public TestResourceWithMethods(string name) : base(name) { }

    public string Greet(string prefix)
    {
        return $"{prefix}, {Name}!";
    }
}

/// <summary>
/// Test resource implementing IResourceWithConnectionString for testing
/// extension methods that take a raw resource type (not wrapped in IResourceBuilder).
/// </summary>
internal sealed class TestConnectionStringResource : Resource, IResourceWithConnectionString
{
    public TestConnectionStringResource(string name) : base(name) { }

    public ReferenceExpression ConnectionStringExpression =>
        ReferenceExpression.Create($"Host=localhost;Database={Name}");

    public IEnumerable<KeyValuePair<string, ReferenceExpression>> GetConnectionProperties()
    {
        yield return new("Host", ReferenceExpression.Create($"localhost"));
        yield return new("Database", ReferenceExpression.Create($"{Name}"));
    }
}

/// <summary>
/// Test capabilities for static methods that take raw resource types (not builder-wrapped).
/// Exercises the builder-to-resource unwrapping path in RegisterFromCapability.
/// </summary>
internal static class TestRawResourceCapabilities
{
    /// <ats-summary>Finds a matching connection property key</ats-summary>
    [AspireExport]
    public static string FindConnectionPropertyKey(this IResourceWithConnectionString resource, string key)
    {
        foreach (var prop in resource.GetConnectionProperties())
        {
            if (string.Equals(prop.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return prop.Key;
            }
        }
        return string.Empty;
    }
}
