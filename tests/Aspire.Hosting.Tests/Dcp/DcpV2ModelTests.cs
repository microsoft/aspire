// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.Hosting.Dcp.Model;
using k8s;
using Microsoft.DotNet.RemoteExecutor;
using V2 = Aspire.Hosting.Dcp.Model.V2;

namespace Aspire.Hosting.Tests.Dcp;

public class DcpV2ModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SchemaInitializationIsIndependentOfFirstVersionUsed(bool v2First)
    {
        RemoteExecutor.Invoke(static value =>
        {
            if (bool.Parse(value))
            {
                V2.Namespace.Create("app");
            }
            else
            {
                Container.Create("container", "image");
            }

            Assert.True(Aspire.Hosting.Dcp.Model.Dcp.Schema.TryGet<V2.Namespace>(out var v2));
            Assert.Equal("usvc-dev.developer.microsoft.com/v2", v2.GroupVersion.ToString());
            Assert.Equal(ResourceScope.Cluster, v2.Scope);
            Assert.True(Aspire.Hosting.Dcp.Model.Dcp.Schema.TryGet<Container>(out var v1));
            Assert.Equal("usvc-dev.developer.microsoft.com/v1", v1.GroupVersion.ToString());
        }, v2First.ToString()).Dispose();
    }

    // Payloads follow the structs shipped in DCP 0.28.0 (1c584d4d), including embedded Go structs,
    // numeric file modes, nullable exit codes and fixed-width metav1.MicroTime timestamps.
    public static TheoryData<string, string> Payloads => new()
    {
        { "Namespace", """
            {
              "status": {
                "phase": "Active",
                "conditions": [{"type":"Ready","status":"True","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:00Z","reason":"NamespaceActive","message":"Ready"}]
              }
            }
            """ },
        { "LogicalService", """
            {
              "spec": {"protocol":"UDP","address":"::1","port":8080,"addressAllocationMode":"IPv6ZeroOne"},
              "status": {
                "phase":"Running",
                "effectiveAddresses":[{"address":"127.0.0.1","port":8080},{"address":"::1","port":8080}],
                "proxylessEndpointRef":"app/backend",
                "conditions":[{"type":"Ready","status":"True","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:00Z","reason":"Ready","message":"Ready"}]
              }
            }
            """ },
        { "ServiceEndpoint", """
            {
              "spec": {"serviceRef":"app/service","addresses":[{"address":"127.0.0.1","port":8081},{"address":"::1","port":8081}]}
            }
            """ },
        { "LogicalContainerNetwork", """
            {
              "spec": {"networkName":"backend","mode":"persistent","lifecycleKey":"network-key","network":{"ipv6":true,"labels":[{"key":"app","value":"demo"}]}},
              "status": {
                "phase":"Ready","physicalNetworkRef":"app/network-physical","lifecycleKey":"network-key",
                "networkID":"network-id","networkName":"backend","driver":"bridge","ipv6":true,
                "subnets":["172.20.0.0/16","fd00::/64"],"gateways":["172.20.0.1","fd00::1"],"containerIDs":["container-id"],
                "createdAt":"2026-11-09T12:00:00.123456Z",
                "conditions":[{"type":"Ready","status":"True","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:00Z","reason":"Ready","message":"Ready"}]
              }
            }
            """ },
        { "LogicalContainer", """
            {
              "spec": {
                "containerName":"backend","mode":"persistent","lifecycleKey":"container-key",
                "container": {
                  "image":{
                    "image":"demo:latest","pullPolicy":"bestEffort","buildPolicy":"ifNeeded","pullRetryLimit":0,
                    "build":{
                      "contextArchive":{"source":"/src/context.tar","sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"},
                      "digest":"build-key","dockerfile":"Dockerfile","tags":["demo:latest"],"args":[{"name":"CONFIG","value":"Release"}],
                      "secrets":[{"type":"env","id":"token","source":"BUILD_TOKEN","value":"test-value"},{"type":"file","id":"config","source":"/src/config"}],
                      "stage":"final","labels":[{"key":"build","value":"demo"}],"platform":"linux/arm64","baseImages":["base:latest"]
                    }
                  },
                  "entrypoint":"/app/start","command":["--port","{{ portForServing \"http\" }}"],
                  "runArgs":["--env-file","/config/runtime.env","--label","literal={{ portForServing \"http\" }}"],
                  "env":[{"name":"EMPTY","value":""}],
                  "volumeMounts":[{"type":"bind","source":"/src","target":"/workspace","readOnly":true},{"type":"volume","volumeRef":"app/data","target":"/data"}],
                  "networks":[{"networkRef":"app/network","aliases":["backend"]}],
                  "createFiles":[{"destination":"/config","defaultOwner":1000,"defaultGroup":1000,"umask":0,"entries":[
                    {"type":"directory","name":"nested","owner":0,"group":0,"mode":493,"entries":[{"type":"file","name":"app.txt","contents":"hello"}]},
                    {"type":"file","name":"copy.txt","source":"/src/copy.txt","continueOnError":true},
                    {"type":"openssl","name":"cert.pem","rawContents":"Y2VydA=="}
                  ]}],
                  "labels":[{"key":"app","value":"demo"}]
                },
                "ports":[
                  {"name":"http","serviceRef":"app/service","containerPort":80,"hostPort":8081,"hostIP":"127.0.0.1","address":"localhost"},
                  {"name":"admin","service":{"name":"admin","protocol":"TCP","address":"127.0.0.1","port":8082,"addressAllocationMode":"IPv4ZeroOne"},"containerPort":81}
                ],
                "monitorPID":4294967295,"monitorTimestamp":"2026-11-09T12:00:00.000000Z","stop":true
              },
              "status": {
                "effectiveCommand":["--port","80"],"effectiveEntrypoint":["/app/start"],
                "effectiveEnv":[{"name":"IMAGE_DEFAULT","value":"image"},{"name":"ENV_FILE_VALUE","value":"file"},{"name":"EMPTY","value":""}],
                "ports":[{"name":"http","serviceRef":"app/service","address":"localhost","port":80}],
                "startupLogs":{"name":"image","uid":"image-uid","stdoutFile":"/logs/build.out","stderrFile":"/logs/build.err","raw":true,"available":true,"complete":true},
                "runtimeLogs":{"name":"container","uid":"container-uid","containerID":"container-id","available":true},
                "phase":"Exited","physicalContainerRef":"app/container-physical","imageRef":"app/image",
                "containerID":"container-id","containerName":"backend","image":"demo:latest","lifecycleKey":"container-key",
                "createdAt":"2026-11-09T12:00:00.123456Z","startedAt":"2026-11-09T12:00:01.000000Z","finishedAt":"2026-11-09T12:00:02.000000Z","exitCode":0,
                "portMappings":[{"containerPort":80,"protocol":"TCP","hostIP":"127.0.0.1","hostPort":8081}],
                "conditions":[{"type":"Ready","status":"False","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:02Z","reason":"Completed","message":"Exited"}]
              }
            }
            """ },
        { "LogicalProcess", """
            {
              "spec": {
                "processName":"demo/server:1","mode":"persistent","lifecycleKey":"process-key",
                "process":{"executablePath":"/usr/bin/server","args":["--port","{{ portForServing \"http\" }}"],"workingDirectory":"/src","ambientEnvironment":{"behavior":"Inherit"},"env":[{"name":"EMPTY","value":""}]},
                "ports":[
                  {"name":"http","serviceRef":"app/service","address":"localhost","port":8081},
                  {"name":"admin","service":{"name":"admin","protocol":"TCP","address":"localhost","port":8082,"addressAllocationMode":"Localhost"},"port":8083}
                ],
                "monitorPID":4294967294,"monitorTimestamp":"2026-11-09T12:00:00.123456Z","stop":true
              },
              "status": {
                "effectiveArgs":["--port","8081"],"effectiveEnv":[{"name":"INHERITED","value":"ambient"},{"name":"EMPTY","value":""}],
                "ports":[{"name":"http","serviceRef":"app/service","address":"localhost","port":8081}],
                "runtimeLogs":{"name":"process","uid":"process-uid","stdoutFile":"/logs/process.out","stderrFile":"/logs/process.err","raw":true,"available":true,"complete":true},
                "phase":"Exited","physicalProcessRef":"app/process-physical","lifecycleKey":"process-key","pid":4294967295,
                "identityTimestamp":"2026-11-09T12:00:00.000000Z","finishedAt":"2026-11-09T12:00:02.000000Z","exitCode":0,
                "conditions":[{"type":"Ready","status":"False","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:02Z","reason":"Completed","message":"Exited"}]
              }
            }
            """ },
        { "LogicalContainerExec", """
            {
              "spec":{"containerRef":"app/container","execution":{"command":"/bin/sh","args":["-c","echo hello"],"workingDirectory":"/app","env":[{"name":"EMPTY","value":""}],"envFiles":["/config/env"]}},
              "status":{
                "phase":"Exited","startedAt":"2026-11-09T12:00:00.000000Z","finishedAt":"2026-11-09T12:00:01.000000Z","exitCode":0,
                "conditions":[{"type":"Ready","status":"False","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:01Z","reason":"Completed","message":"Done"}],
                "physicalExecRef":"app/exec-physical","containerID":"container-id",
                "runtimeLogs":{"name":"exec","uid":"exec-uid","stdoutFile":"/logs/exec.out","stderrFile":"/logs/exec.err","available":true,"complete":true}
              }
            }
            """ },
        { "PhysicalContainerVolume", """
            {
              "spec":{"volumeName":"data","removeRuntimeVolumeOnDelete":true,"labels":[{"key":"app","value":"demo"}]},
              "status":{
                "phase":"Ready","volumeID":"volume-id","driver":"local","mountPoint":"/volumes/data","scope":"local","createdAt":"2026-11-09T12:00:00.123456Z",
                "conditions":[{"type":"Ready","status":"True","observedGeneration":1,"lastTransitionTime":"2026-11-09T12:00:00Z","reason":"VolumeAvailable","message":"Ready"}]
              }
            }
            """ },
        { "LogicalContainerTunnelProxy", """
            {
              "spec":{
                "networkRef":"app/network","aliases":["host"],"baseImage":"example.invalid/base:latest",
                "tunnels":[{"name":"api","serverServiceRef":"app/api-host","clientServiceRef":"app/api-container"}]
              },
              "status":{
                "phase":"Running","physicalContainerRef":"app/proxy-container","physicalImageRef":"app/proxy-image",
                "containerID":"proxy-id","image":"proxy:latest","pid":4294967295,"tunnelConfigurationVersion":2,
                "tunnelStatuses":[
                  {"name":"api","tunnelID":4294967295,"state":"Ready","clientProxyAddresses":[{"address":"172.20.0.2","port":8080}],"timestamp":"2026-12-22T12:00:00.123456Z"},
                  {"name":"pending","state":"NotReady","errorMessage":"Waiting for service","timestamp":null}
                ],
                "conditions":[{"type":"Ready","status":"True","observedGeneration":2,"lastTransitionTime":"2026-12-22T12:00:00Z","reason":"Running","message":"Ready"}]
              }
            }
            """ },
        { "ProjectProcess", """
            {
              "spec":{
                "rootDirectory":"/src","start":false,"stop":true,
                "process":{
                  "executablePath":"/usr/bin/server","args":["--port","{{ portForServing \"http\" }}"],
                  "workingDirectory":"/src","ambientEnvironment":{"behavior":"DoNotInherit"},"env":[{"name":"VALUE","value":"application"}],
                  "ports":[{"name":"http","port":0,"service":{"name":"http","addressAllocationMode":"Proxyless"}}]
                },
                "debugAdapter":{
                  "directory":"/adapters/host","args":["adapter","--port","{{port}}","--source","{{sourceDirectory}}"],
                  "mode":"tcp-connect-shared","env":[{"name":"ADAPTER_ONLY","value":"adapter"}],"connectionTimeout":"10s"
                }
              },
              "status":{
                "effectiveArgs":["--port","8080"],"effectiveEnv":[{"name":"VALUE","value":"application"}],
                "ports":[{"name":"http","serviceRef":"project-http","address":"localhost","port":8080}],
                "phase":"Exited","finishedAt":"2026-12-22T12:00:01.000000Z","sourceDirectory":"/src",
                "debug":{
                  "executions":[{
                    "id":"execution","phase":"Exited","pid":4294967295,"identityTimestamp":"2026-12-22T12:00:00.123456Z",
                    "finishedAt":"2026-12-22T12:00:01.000000Z","exitCode":0,
                    "conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-12-22T12:00:01Z","reason":"Completed","message":"Exited"}]
                  }],
                  "sessions":[{
                    "id":"stream","clientSessionID":"client-1","executionID":"execution","phase":"Exited","finishedAt":"2026-12-22T12:00:01.000000Z",
                    "processTrackingUnconfirmed":true,"processTrackingMessage":"Target identity unavailable",
                    "progress":{
                      "phase":"Disconnected","streamsConnected":true,"initializeRequested":true,"launchRequested":true,"launchSucceeded":true,
                      "attachRequested":true,"attachSucceeded":true,"adapterInitialized":true,"processReported":true,
                      "clientTerminating":true,"adapterTerminating":true,"resourceTerminating":true,"debuggeeExited":true,"debuggeeExitCode":0,
                      "clientDisconnected":true,"adapterDisconnected":true,"clientDisconnectMessage":"Client closed","adapterDisconnectMessage":"Adapter closed","message":"Disconnected"
                    },
                    "processes":[{
                      "id":"target","name":"server","pid":4294967294,"attached":true,"identityTimestamp":"2026-12-22T12:00:00.654321Z",
                      "trackingError":"Target unavailable","observation":{"phase":"Exited","finishedAt":"2026-12-22T12:00:01.000000Z","message":"Exit observed"}
                    }],
                    "conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-12-22T12:00:01Z","reason":"Completed","message":"Closed"}]
                  }],
                  "clientSessions":[
                    {"clientSessionID":"","phase":"Exited","finishedAt":"2026-12-22T12:00:01.000000Z"},
                    {"clientSessionID":"client-1","phase":"Exited","finishedAt":"2026-12-22T12:00:01.000000Z"}
                  ]
                },
                "conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-12-22T12:00:01Z","reason":"Completed","message":"Run ended"}]
              }
            }
            """ },
        { "ProjectContainer", """
            {
              "spec":{
                "rootDirectory":"/src","start":true,
                "container":{
                  "image":{"image":"app:latest","pullPolicy":"never"},
                  "entrypoint":"/app/server","command":["--port","{{ portForServing \"http\" }}"],"runArgs":["--env-file","/config/env"],
                  "env":[{"name":"VALUE","value":"application"}],"volumeMounts":[{"type":"volume","volumeRef":"data","target":"/data"}],
                  "networks":[{"networkRef":"network","aliases":["app"]}],
                  "createFiles":[{"destination":"/config","umask":0,"entries":[{"name":"app.txt","contents":"configuration"}]}],
                  "labels":[{"key":"app","value":"demo"}],"ports":[{"name":"http","containerPort":8080,"serviceRef":"http"}]
                },
                "debugAdapter":{
                  "directory":"/adapters/container","args":["{{adapterDirectory}}/adapter","--port","{{port}}"],
                  "mode":"tcp-connect","env":[{"name":"ADAPTER_ONLY","value":"adapter"}],"connectionTimeout":"30s",
                  "containerDirectory":"/opt/adapter","executableFiles":["adapter"],"defaultOwner":1000,"defaultGroup":1000,"umask":0,
                  "tcp":{"port":4711},"captureOutput":true
                },
                "source":{"containerDirectory":"/workspace","bind":true,"readOnly":true}
              },
              "status":{
                "phase":"Exited","effectiveArgs":["--port","8080"],"effectiveEnv":[{"name":"VALUE","value":"application"}],
                "ports":[{"name":"http","serviceRef":"http","address":"localhost","port":8080}],
                "physicalContainerRef":"project-container","containerRuntime":"docker","debugAdapterPort":4711,"debugAdapterAddress":"127.0.0.1:50000",
                "imageRef":"image","containerID":"container-id","containerName":"project","image":"app:latest",
                "createdAt":"2026-12-22T12:00:00.000000Z","startedAt":"2026-12-22T12:00:00.123456Z",
                "finishedAt":"2026-12-22T12:00:01.000000Z","exitCode":0,"sourceDirectory":"/workspace",
                "portMappings":[{"containerPort":8080,"protocol":"TCP","hostIP":"127.0.0.1","hostPort":50001}],
                "startupLogs":{"name":"image","uid":"image-uid","stdoutFile":"/logs/build.out","stderrFile":"/logs/build.err","complete":true,"available":true},
                "runtimeLogs":{"name":"container","uid":"container-uid","containerID":"container-id","complete":true,"available":true},
                "debug":{
                  "executions":[{"id":"primary","phase":"Exited","primary":true,"finishedAt":"2026-12-22T12:00:01.000000Z","exitCode":0}],
                  "sessions":[{
                    "id":"stream","executionID":"primary","phase":"Exited","finishedAt":"2026-12-22T12:00:01.000000Z",
                    "processes":[{"id":"target","name":"server","pid":123,"containerID":"container-id","observation":{"phase":"Unknown","message":"Unavailable"}}]
                  }]
                },
                "conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-12-22T12:00:01Z","reason":"Completed","message":"Run ended"}]
              }
            }
            """ }
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public async Task RoundTripsGoContracts(string kind, string payload)
    {
        var source = JsonNode.Parse(payload)!.AsObject();
        source["apiVersion"] = "usvc-dev.developer.microsoft.com/v2";
        source["kind"] = kind;
        source["metadata"] = new JsonObject { ["name"] = "resource", ["namespace"] = kind == "Namespace" ? null : "app" };
        var json = source.ToJsonString();
        CustomResource resource = kind switch
        {
            "Namespace" => KubernetesJson.Deserialize<V2.Namespace>(json),
            "LogicalService" => KubernetesJson.Deserialize<V2.LogicalService>(json),
            "ServiceEndpoint" => KubernetesJson.Deserialize<V2.ServiceEndpoint>(json),
            "LogicalContainerNetwork" => KubernetesJson.Deserialize<V2.LogicalContainerNetwork>(json),
            "LogicalContainer" => KubernetesJson.Deserialize<V2.LogicalContainer>(json),
            "LogicalProcess" => KubernetesJson.Deserialize<V2.LogicalProcess>(json),
            "LogicalContainerExec" => KubernetesJson.Deserialize<V2.LogicalContainerExec>(json),
            "PhysicalContainerVolume" => KubernetesJson.Deserialize<V2.PhysicalContainerVolume>(json),
            "LogicalContainerTunnelProxy" => KubernetesJson.Deserialize<V2.LogicalContainerTunnelProxy>(json),
            "ProjectProcess" => KubernetesJson.Deserialize<V2.ProjectProcess>(json),
            "ProjectContainer" => KubernetesJson.Deserialize<V2.ProjectContainer>(json),
            _ => throw new InvalidOperationException(kind)
        };
        var serialized = KubernetesJson.Serialize(resource);
        var result = JsonNode.Parse(serialized)!;

        // A snapshot alone could bless a missing DTO property. Also check that every supplied
        // spec/status field survives deserialization and reserialization.
        Assert.True(JsonNode.DeepEquals(source["spec"], result["spec"]), serialized);
        Assert.True(JsonNode.DeepEquals(source["status"], result["status"]), serialized);
        await Verify(result.ToJsonString(new() { WriteIndented = true }), "json").UseParameters(kind);
    }

    [Fact]
    public async Task RequestedConfigurationAndEffectiveSnapshotsRemainIndependent()
    {
        var process = KubernetesJson.Deserialize<V2.LogicalProcess>("""
            {
              "metadata":{"name":"resource","namespace":"app"},
              "spec":{
                "processName":"demo/{{ identity }}/server:1",
                "process":{"executablePath":"/usr/bin/server","args":["{{ portForServing \"http\" }}"],"env":[{"name":"ADDRESS","value":"{{ addressForServing \"http\" }}"}]}
              },
              "status":{
                "effectiveArgs":["8081",""],
                "effectiveEnv":[{"name":"ADDRESS","value":"localhost"},{"name":"INHERITED","value":"ambient"},{"name":"EMPTY","value":""}]
              }
            }
            """);
        var container = KubernetesJson.Deserialize<V2.LogicalContainer>("""
            {
              "spec":{
                "container":{
                  "entrypoint":"/override","command":["{{ portForServing \"http\" }}",""],
                  "runArgs":["--env-file","/config/a file.env","--label","literal={{ portForServing \"http\" }}"],
                  "env":[{"name":"ADDRESS","value":"{{ addressForServing \"http\" }}"}]
                }
              },
              "status":{
                "effectiveCommand":["8081",""],"effectiveEntrypoint":["/image-entrypoint","--serve"],
                "effectiveEnv":[{"name":"ADDRESS","value":"localhost"},{"name":"IMAGE_DEFAULT","value":"image"},{"name":"ENV_FILE_VALUE","value":"file"},{"name":"EMPTY","value":""}]
              }
            }
            """);

        Assert.Equal("demo/{{ identity }}/server:1", process.Spec.ProcessName);
        Assert.Equal(["{{ portForServing \"http\" }}"], process.Spec.Process!.Args);
        Assert.Equal(["8081", ""], process.Status!.EffectiveArgs);
        Assert.Equal(["ADDRESS", "INHERITED", "EMPTY"], process.Status.EffectiveEnv!.Select(e => e.Name));
        Assert.Equal(["localhost", "ambient", ""], process.Status.EffectiveEnv!.Select(e => e.Value));
        Assert.Equal("/override", container.Spec.Container!.Entrypoint);
        Assert.Equal(["{{ portForServing \"http\" }}", ""], container.Spec.Container.Command);
        Assert.Equal(["--env-file", "/config/a file.env", "--label", "literal={{ portForServing \"http\" }}"], container.Spec.Container.RunArgs);
        Assert.Equal(["8081", ""], container.Status!.EffectiveCommand);
        Assert.Equal(["/image-entrypoint", "--serve"], container.Status.EffectiveEntrypoint);
        Assert.Equal(["ADDRESS", "IMAGE_DEFAULT", "ENV_FILE_VALUE", "EMPTY"], container.Status.EffectiveEnv!.Select(e => e.Name));
        Assert.Equal(["localhost", "image", "file", ""], container.Status.EffectiveEnv!.Select(e => e.Value));
        await Verify(new JsonObject
        {
            ["process"] = JsonNode.Parse(KubernetesJson.Serialize(process)),
            ["container"] = JsonNode.Parse(KubernetesJson.Serialize(container))
        }.ToJsonString(new() { WriteIndented = true }), "json");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingEffectiveSnapshotsAreNotDerivedFromSpec(bool explicitlyEmpty)
    {
        var process = KubernetesJson.Deserialize<V2.LogicalProcess>("""
            {"spec":{"process":{"executablePath":"/usr/bin/server","args":["requested"],"env":[{"name":"VALUE","value":"requested"}]}}}
            """);
        var container = KubernetesJson.Deserialize<V2.LogicalContainer>("""
            {"spec":{"container":{"entrypoint":"/override","command":["requested"],"env":[{"name":"VALUE","value":"requested"}]}}}
            """);
        process.Status = KubernetesJson.Deserialize<V2.LogicalProcessStatus>(explicitlyEmpty
            ? """{"effectiveArgs":[],"effectiveEnv":[]}"""
            : """{"effectiveArgs":null,"effectiveEnv":null}""");
        container.Status = KubernetesJson.Deserialize<V2.LogicalContainerStatus>(explicitlyEmpty
            ? """{"effectiveCommand":[],"effectiveEntrypoint":[],"effectiveEnv":[]}"""
            : "{}");

        if (explicitlyEmpty)
        {
            Assert.Empty(process.Status.EffectiveArgs!);
            Assert.Empty(process.Status.EffectiveEnv!);
            Assert.Empty(container.Status.EffectiveCommand!);
            Assert.Empty(container.Status.EffectiveEntrypoint!);
            Assert.Empty(container.Status.EffectiveEnv!);
        }
        else
        {
            Assert.Null(process.Status.EffectiveArgs);
            Assert.Null(process.Status.EffectiveEnv);
            Assert.Null(container.Status.EffectiveCommand);
            Assert.Null(container.Status.EffectiveEntrypoint);
            Assert.Null(container.Status.EffectiveEnv);
        }
        await Verify(new JsonObject
        {
            ["process"] = JsonNode.Parse(KubernetesJson.Serialize(process.Status)),
            ["container"] = JsonNode.Parse(KubernetesJson.Serialize(container.Status))
        }.ToJsonString(new() { WriteIndented = true }), "json").UseParameters(explicitlyEmpty);
    }

    [Fact]
    public async Task LogicalLifecycleStatusSeparatesPhaseFromReadiness()
    {
        var allocated = KubernetesJson.Deserialize<V2.LogicalServiceStatus>("""
            {
              "phase":"Running","effectiveAddresses":[{"address":"127.0.0.1","port":8080}],
              "conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-11-09T12:00:00Z","reason":"Allocated","message":"No backing endpoints."}]
            }
            """);
        var ready = KubernetesJson.Deserialize<V2.LogicalServiceStatus>("""
            {
              "phase":"Running","effectiveAddresses":[{"address":"127.0.0.1","port":8080}],
              "conditions":[{"type":"Ready","status":"True","lastTransitionTime":"2026-11-09T12:00:00Z","reason":"Ready","message":"Backend available."}]
            }
            """);
        var paused = KubernetesJson.Deserialize<V2.LogicalContainerStatus>("""
            {"phase":"Running","conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-11-09T12:00:00Z","reason":"Paused","message":"Runtime container paused."}]}
            """);
        var missingExecution = KubernetesJson.Deserialize<V2.LogicalContainerExecStatus>("""
            {"phase":"Unknown","exitCode":null,"conditions":[{"type":"Ready","status":"False","lastTransitionTime":"2026-11-09T12:00:00Z","reason":"Missing","message":"Backing execution missing."}]}
            """);

        Assert.Equal(V2.LogicalServicePhase.Running, allocated.Phase);
        Assert.Equal(V2.LogicalServiceReason.Allocated, Assert.Single(allocated.Conditions!).Reason);
        Assert.Equal("False", Assert.Single(allocated.Conditions!).Status);
        Assert.Equal(V2.LogicalServicePhase.Running, ready.Phase);
        Assert.Equal(V2.LogicalServiceReason.Ready, Assert.Single(ready.Conditions!).Reason);
        Assert.Equal("True", Assert.Single(ready.Conditions!).Status);
        Assert.Equal(V2.LogicalContainerPhase.Running, paused.Phase);
        Assert.Equal(V2.LogicalContainerReason.Paused, Assert.Single(paused.Conditions!).Reason);
        Assert.Equal(V2.LogicalContainerExecPhase.Unknown, missingExecution.Phase);
        Assert.Equal(V2.LogicalContainerExecReason.Missing, Assert.Single(missingExecution.Conditions!).Reason);
        Assert.Null(missingExecution.ExitCode);
        await Verify(new JsonObject
        {
            ["allocated"] = JsonNode.Parse(KubernetesJson.Serialize(allocated)),
            ["ready"] = JsonNode.Parse(KubernetesJson.Serialize(ready)),
            ["paused"] = JsonNode.Parse(KubernetesJson.Serialize(paused)),
            ["missingExecution"] = JsonNode.Parse(KubernetesJson.Serialize(missingExecution))
        }.ToJsonString(new() { WriteIndented = true }), "json");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0s")]
    [InlineData("1m30.5s")]
    [InlineData("1ns")]
    public async Task DebugAdapterDurationAndDefaultsUseGoWireFormat(string? duration)
    {
        var source = new JsonObject { ["directory"] = "/adapter", ["args"] = new JsonArray("adapter") };
        if (duration is not null)
        {
            source["connectionTimeout"] = duration;
        }
        var adapter = KubernetesJson.Deserialize<V2.DebugAdapterConfig>(source.ToJsonString());

        Assert.Equal(duration, adapter.ConnectionTimeout);
        Assert.Null(adapter.Mode);

        // Go metav1.Duration is a duration string such as "1m30.5s", never a JSON number.
        // Check the emitted shape independently of the object round trip.
        var json = JsonNode.Parse(KubernetesJson.Serialize(adapter))!;
        if (duration is null)
        {
            Assert.Null(json["connectionTimeout"]);
        }
        else
        {
            Assert.Equal(duration, json["connectionTimeout"]!.GetValue<string>());
        }
        await Verify(json.ToJsonString(new() { WriteIndented = true }), "json").UseParameters(duration);
    }

    [Fact]
    public async Task ProjectOptionsPreserveExplicitFalseAndZeroValues()
    {
        var process = KubernetesJson.Deserialize<V2.ProjectProcessSpec>("""
            {"rootDirectory":"/src","start":false,"process":{"executablePath":"/app"},"debugAdapter":null}
            """);
        var container = KubernetesJson.Deserialize<V2.ProjectContainerSpec>("""
            {
              "rootDirectory":"/src","container":{},"debugAdapter":{
                "directory":"/adapter","args":["adapter"],"mode":"tcp-connect-shared","connectionTimeout":"0s","umask":0,"tcp":{}
              }
            }
            """);
        var options = KubernetesJson.Deserialize<V2.ProjectDebugOptions>("""{"clientSessionID":"client-1.child"}""");
        var client = KubernetesJson.Deserialize<V2.ProjectDebugClientSessionStatus>("""{"clientSessionID":"","phase":"Running"}""");

        Assert.False(process.Start);
        Assert.Null(process.DebugAdapter);
        Assert.Null(container.Start);
        Assert.Equal("0s", container.DebugAdapter!.ConnectionTimeout);
        Assert.Equal(0u, container.DebugAdapter.Umask);
        Assert.Equal(0, container.DebugAdapter.Tcp!.Port);
        Assert.False(container.DebugAdapter.CaptureOutput);
        Assert.Equal("client-1.child", options.ClientSessionId);
        Assert.Equal("", client.ClientSessionId);
        await Verify(new JsonObject
        {
            ["process"] = JsonNode.Parse(KubernetesJson.Serialize(process)),
            ["container"] = JsonNode.Parse(KubernetesJson.Serialize(container)),
            ["debugOptions"] = JsonNode.Parse(KubernetesJson.Serialize(options)),
            ["defaultClient"] = JsonNode.Parse(KubernetesJson.Serialize(client)),
            ["omittedDebugOptions"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.ProjectDebugOptions()))
        }.ToJsonString(new() { WriteIndented = true }), "json");
    }

    [Fact]
    public async Task FactoriesAndDefaultsPreserveOmissionAndPointerZeroValues()
    {
        CustomResource[] resources =
        [
            V2.Namespace.Create("app"),
            V2.LogicalService.Create("service", "app"),
            V2.ServiceEndpoint.Create("endpoint", "app", "service"),
            V2.LogicalContainerNetwork.Create("network", "app"),
            V2.LogicalContainer.Create("container", "app"),
            V2.LogicalProcess.Create("process", "app"),
            V2.LogicalContainerExec.Create("exec", "app", "container"),
            V2.PhysicalContainerVolume.Create("volume", "app", "data"),
            V2.LogicalContainerTunnelProxy.Create("proxy", "app", "network"),
            V2.ProjectProcess.Create("project-process", "app", "/src"),
            V2.ProjectContainer.Create("project-container", "app", "/src")
        ];
        var output = new JsonObject();
        foreach (var resource in resources)
        {
            Assert.Equal("usvc-dev.developer.microsoft.com/v2", resource.ApiVersion);
            Assert.Equal(resource is V2.Namespace ? null : "app", resource.Metadata.NamespaceProperty);
            output[resource.Kind] = JsonNode.Parse(KubernetesJson.Serialize(resource));
        }

        output["pointerZeroes"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.LogicalContainerSpec
        {
            MonitorPid = 0,
            Container = new()
            {
                Image = new() { PullRetryLimit = 0 },
                CreateFiles = [new() { Umask = 0, Entries = [new() { Name = "file", Owner = 0, Group = 0 }] }]
            }
        }));
        output["allocatedProcessPort"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.LogicalProcessPort { Name = "http" }));
        output["unknownProcessExitCode"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.LogicalProcessStatus { Phase = V2.LogicalProcessPhase.Exited }));
        output["successfulProcessExitCode"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.LogicalProcessStatus { ExitCode = 0 }));
        output["containerPortRange"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.ContainerPortSpec
        {
            ContainerPort = 8000, HostPort = 9000, RangeSize = 3, HostIp = "::1", Protocol = "UDP"
        }));
        output["existingImageRef"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.LogicalContainerConfig { ImageRef = "app/image" }));
        output["directoryBuild"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.ContainerBuildContext { Context = "/src" }));
        output["inlineArchive"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.ContainerBuildContextArchive { RawContents = "dGFy" }));
        output["existingProcess"] = JsonNode.Parse(KubernetesJson.Serialize(new V2.LogicalProcessSpec
        {
            Mode = V2.LogicalProcessMode.Existing,
            Pid = 4294967295,
            IdentityTimestamp = new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc)
        }));
        await Verify(output.ToJsonString(new() { WriteIndented = true }), "json");
    }

    [Theory]
    [InlineData("2026-11-09T12:00:00.000000Z")]
    [InlineData("2026-11-09T13:00:00.000000+01:00")]
    public void ReadsMicroTimeOffsetsAndNulls(string timestamp)
    {
        var process = KubernetesJson.Deserialize<V2.LogicalProcessStatus>($$"""{"identityTimestamp":"{{timestamp}}","finishedAt":null,"exitCode":null}""");

        Assert.Equal(new DateTime(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc), process.IdentityTimestamp);
        Assert.Null(process.FinishedAt);
        Assert.Null(process.ExitCode);
    }

    [Fact]
    public async Task V1FactoriesKeepTheirContracts()
    {
        var container = Container.Create("container", "image");
        var executable = Executable.Create("process", "/bin/server");
        var service = Service.Create("service");
        await Verify(new JsonObject
        {
            ["container"] = JsonNode.Parse(KubernetesJson.Serialize(container)),
            ["executable"] = JsonNode.Parse(KubernetesJson.Serialize(executable)),
            ["service"] = JsonNode.Parse(KubernetesJson.Serialize(service))
        }.ToJsonString(new() { WriteIndented = true }), "json");
    }
}
