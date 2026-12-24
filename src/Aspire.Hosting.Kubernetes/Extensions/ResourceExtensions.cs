// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma warning disable ASPIRECOMPUTE002 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Kubernetes.Annotations;
using Aspire.Hosting.Kubernetes.Resources;

namespace Aspire.Hosting.Kubernetes.Extensions;

internal static class ResourceExtensions
{
    internal static Deployment ToDeployment(this IResource resource, KubernetesResource context)
    {
        var deployment = new Deployment
        {
            Metadata =
            {
                Name = resource.Name.ToDeploymentName(),
                Labels = context.Labels.ToDictionary(),
            },
            Spec =
            {
                Selector = new(context.Labels.ToDictionary()),
                Replicas = resource.GetReplicaCount(),
                Template = resource.ToPodTemplateSpec(context),
                Strategy = new()
                {
                    Type = "RollingUpdate",
                    RollingUpdate = new()
                    {
                        MaxUnavailable = 1,
                        MaxSurge = 1,
                    },
                },
            },
        };

        return deployment;
    }

    internal static StatefulSet ToStatefulSet(this IResource resource, KubernetesResource context)
    {
        var statefulSet = new StatefulSet
        {
            Metadata =
            {
                Name = resource.Name.ToStatefulSetName(),
                Labels = context.Labels.ToDictionary(),
            },
            Spec =
            {
                Selector = new(context.Labels.ToDictionary()),
                Replicas = resource.GetReplicaCount(),
                Template = resource.ToPodTemplateSpec(context),
            },
        };

        return statefulSet;
    }

    internal static Secret? ToSecret(this IResource resource, KubernetesResource context)
    {
        if (context.Secrets.Count == 0)
        {
            return null;
        }

        var secret = new Secret
        {
            Metadata =
            {
                Name = resource.Name.ToSecretName(),
                Labels = context.Labels.ToDictionary(),
            },
        };

        var processedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in context.Secrets.Where(kvp => !processedKeys.Contains(kvp.Key)))
        {
            // If the value itself contains Helm expressions, use it directly in the template
            // Otherwise use the expression to reference values.yaml
            var expression = kvp.Value.ValueContainsHelmExpression
                ? kvp.Value.ValueString! // If it contains an expression, its not null
                : kvp.Value.Expression   // All secret values are strings
                  ?? string.Empty;

            // Quote the evaluated result so JSON or other embedded quotes remain valid YAML.
            expression = expression.EnsureStringOutput();
            secret.StringData[kvp.Key] = expression.ContainsHelmExpression()
                ? expression.ToQuotedHelmTemplateExpression()
                : expression;
            processedKeys.Add(kvp.Key);
        }

        return secret;
    }

    internal static ConfigMap? ToConfigMap(this IResource resource, KubernetesResource context)
    {
        if (context.EnvironmentVariables.Count == 0)
        {
            return null;
        }

        var configMap = new ConfigMap
        {
            Metadata =
            {
                Name = resource.Name.ToConfigMapName(),
                Labels = context.Labels.ToDictionary(),
            },
        };

        var processedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kvp in context.EnvironmentVariables.Where(kvp => !processedKeys.Contains(kvp.Key)))
        {
            var expression = kvp.Value.ValueContainsHelmExpression
                             ? kvp.Value.ValueString! // If it contains an expression, its not null
                             : kvp.Value.Expression   // All configmap values are strings
                               ?? string.Empty;

            // Values can contain JSON, quotes, or newlines. YAML quoting must apply to
            // the complete Helm result, not to the unevaluated substitution.
            expression = expression.EnsureStringOutput();
            configMap.Data[kvp.Key] = expression.ContainsHelmExpression()
                ? expression.ToQuotedHelmTemplateExpression()
                : expression;
            processedKeys.Add(kvp.Key);
        }

        return configMap;
    }

    internal static Service? ToService(this IResource resource, KubernetesResource context)
    {
        if (context.EndpointMappings.Count == 0)
        {
            return null;
        }

        var service = new Service
        {
            Metadata =
            {
                Name = resource.Name.ToServiceName(),
                Labels = context.Labels.ToDictionary(),
            },
            Spec =
            {
                Selector = context.Labels.ToDictionary(),
                Type = context.Parent.DefaultServiceType,
            },
        };

        // Defense-in-depth: deduplicate ports by underlying value and protocol.
        // The primary fix is in ProcessEndpoints() which skips the DefaultHttpsEndpoint
        // (matching the core framework's SetBothPortsEnvVariables behavior). This dedup
        // remains as a safety net for edge cases where multiple endpoints might still
        // resolve to the same port value.
        // See: https://github.com/microsoft/aspire/issues/14029
        var addedPorts = new HashSet<(string Port, string Protocol)>();
        foreach (var (_, mapping) in context.EndpointMappings)
        {
            // De-duplication keys on the container target port (mapping.Port), not the exposed
            // Service port (mapping.ServicePort). This assumes a container target port uniquely
            // identifies a Service port, which holds because endpoint allocation does not let two
            // endpoints on the same resource share a target port. If that assumption ever changes,
            // two endpoints with the same target port but different Service ports would collapse to
            // a single Service port entry here, and a by-name Ingress backend referencing the dropped
            // endpoint would dangle.
            var portValue = mapping.Port.ValueString ?? mapping.Port.ToScalar();
            var portKey = (portValue, mapping.Protocol);
            if (!addedPorts.Add(portKey))
            {
                continue; // Skip duplicate port/protocol combinations
            }

            service.Spec.Ports.Add(
                new()
                {
                    Name = mapping.Name,
                    Port = new((mapping.ServicePort ?? mapping.Port).ToScalar()),
                    TargetPort = new(mapping.Port.ToScalar()),
                    Protocol = mapping.Protocol,
                });
        }

        return service;
    }

    private static PodTemplateSpecV1 ToPodTemplateSpec(this IResource resource, KubernetesResource context)
    {
        var podTemplateSpec = new PodTemplateSpecV1
        {
            Metadata =
            {
                Labels = context.Labels.ToDictionary(),
            },
            Spec =
            {
                Containers =
                {
                    resource.ToContainerV1(context),
                },
            },
        };

        return podTemplateSpec.WithPodSpecVolumes(context);
    }

    private static PodTemplateSpecV1 WithPodSpecVolumes(this PodTemplateSpecV1 podTemplateSpec, KubernetesResource context)
    {
        if (context.Volumes.Count == 0)
        {
            return podTemplateSpec;
        }

        // Look up first-class persistent volume bindings on the workload. When a
        // ContainerMountAnnotation matches a binding by name, the publisher routes the
        // pod's volumes[] entry through the binding's generated PVC instead of the
        // environment's default storage type.
        Dictionary<string, KubernetesPersistentVolumeBindingAnnotation>? bindingsByVolumeName = null;
        if (context.TargetResource.TryGetAnnotationsOfType<KubernetesPersistentVolumeBindingAnnotation>(out var volumeBindings))
        {
            bindingsByVolumeName = new Dictionary<string, KubernetesPersistentVolumeBindingAnnotation>(StringComparer.Ordinal);
            foreach (var binding in volumeBindings)
            {
                bindingsByVolumeName[binding.Volume.Name] = binding;
            }
        }

        // Volume names must be unique in a pod, so publish a volume that is mounted at several paths once.
        foreach (var mounts in context.Volumes.GroupBy(volume => volume.Name))
        {
            var volume = mounts.First();
            var podVolume = new VolumeV1
            {
                Name = volume.Name,
            };

            if (bindingsByVolumeName is not null && bindingsByVolumeName.TryGetValue(volume.Name, out var binding))
            {
                // Route the pod's volumes[] entry through the PV resource's canonical
                // PVC name. We call GetClaimName() rather than reading GeneratedClaim
                // because this method runs during the workload-compose loop, while
                // GeneratedClaim is only populated later by ProcessPersistentVolumeResources.
                // Centralizing name derivation on the resource keeps this claimName
                // in lockstep with BuildPersistentVolumeClaim's metadata.name.
                podVolume.PersistentVolumeClaim = new()
                {
                    ClaimName = binding.Volume.GetClaimName(),
                    // Propagate the mount's read-only flag to the pod's volume source so
                    // Kubernetes rejects writes at the mount layer even if some other
                    // container in the pod forgets to set volumeMounts[i].readOnly.
                    // See https://kubernetes.io/docs/reference/kubernetes-api/config-and-storage-resources/persistent-volume-claim-v1/#PersistentVolumeClaimVolumeSource.
                    ReadOnly = mounts.All(mount => mount.ReadOnly == true) ? true : null,
                };
                podTemplateSpec.Spec.Volumes.Add(podVolume);
                continue;
            }

            switch (context.Parent.DefaultStorageType.ToLowerInvariant())
            {
                case "emptydir":
                    podVolume.EmptyDir = new();
                    break;

                case "hostpath":
                    podVolume.HostPath = new()
                    {
                        Path = volume.MountPath,
                        Type = "Directory",
                    };
                    break;

                case "pvc":
                    // Only emit a PersistentVolumeClaim — the cluster's StorageClass
                    // (named by DefaultStorageClassName or the cluster default) drives
                    // dynamic provisioning of the backing PersistentVolume. Statically
                    // pre-provisioned PVs are only emitted by the first-class
                    // KubernetesPersistentVolumeResource path above; emitting a bare PV
                    // here would be missing a PersistentVolumeSource (csi/hostPath/local
                    // /nfs/...) and would be rejected by `kubectl apply`. See
                    // https://kubernetes.io/docs/concepts/storage/persistent-volumes/#dynamic.
                    var pvc = CreatePersistentVolumeClaim(context, volume);
                    podVolume.PersistentVolumeClaim = new()
                    {
                        ClaimName = pvc.Metadata.Name,
                    };
                    break;

                default:
                    throw new InvalidOperationException($"Unsupported storage type: {context.Parent.DefaultStorageType}");
            }

            podTemplateSpec.Spec.Volumes.Add(podVolume);
        }

        return podTemplateSpec;
    }

    private static ContainerV1 ToContainerV1(this IResource resource, KubernetesResource context)
    {
        var container = new ContainerV1
        {
            Name = resource.Name,
            ImagePullPolicy = context.Parent.DefaultImagePullPolicy,
        };

        return container
            .WithContainerImage(context)
            .WithContainerEntrypoint(context)
            .WithContainerArgs(context)
            .WithContainerEnvironmentalVariables(context)
            .WithContainerSecrets(context)
            .WithContainerPorts(context)
            .WithContainerVolumes(context)
            .WithContainerProbes(context);
    }

    private static ContainerV1 WithContainerVolumes(this ContainerV1 container, KubernetesResource context)
    {
        if (context.Volumes.Count == 0)
        {
            return container;
        }

        foreach (var volume in context.Volumes)
        {
            container.VolumeMounts.Add(
                new()
                {
                    Name = volume.Name,
                    MountPath = volume.MountPath,
                    // Only serialize readOnly when true; the K8s default is false and
                    // emitting `readOnly: false` on every mount would churn every
                    // published manifest that did not previously set it.
                    ReadOnly = volume.ReadOnly == true ? true : null,
                });
        }

        return container;
    }

    private static ContainerV1 WithContainerPorts(this ContainerV1 container, KubernetesResource context)
    {
        if (context.EndpointMappings.Count == 0)
        {
            return container;
        }

        // Defense-in-depth: deduplicate container ports (same rationale as ToService() above).
        var addedPorts = new HashSet<(string Port, string Protocol)>();
        foreach (var (_, mapping) in context.EndpointMappings)
        {
            var portValue = mapping.Port.ValueString ?? mapping.Port.ToScalar();
            var portKey = (portValue, mapping.Protocol);
            if (!addedPorts.Add(portKey))
            {
                continue;
            }

            container.Ports.Add(
                new()
                {
                    Name = mapping.Name,
                    ContainerPort = new(mapping.Port.ToScalar()),
                    Protocol = mapping.Protocol,
                });
        }

        return container;
    }

    private static ContainerV1 WithContainerImage(this ContainerV1 container, KubernetesResource context)
    {
        container.Image = context.GetContainerImageName(context.TargetResource);

        return container;
    }

    private static ContainerV1 WithContainerEntrypoint(this ContainerV1 container, KubernetesResource context)
    {
        if (context.TargetResource is ContainerResource { Entrypoint: { } entrypoint })
        {
            container.Command.Add(entrypoint);
        }

        return container;
    }

    private static ContainerV1 WithContainerArgs(this ContainerV1 container, KubernetesResource context)
    {
        if (context.Commands.Count == 0)
        {
            return container;
        }

        foreach (var command in context.Commands)
        {
            container.Args.Add(command);
        }

        return container;
    }

    private static ContainerV1 WithContainerEnvironmentalVariables(this ContainerV1 container, KubernetesResource context)
    {
        if (context.EnvironmentVariables.Count > 0)
        {
            container.EnvFrom.Add(
                new()
                {
                    ConfigMapRef = new()
                    {
                        Name = context.TargetResource.Name.ToConfigMapName(),
                    },
                });
        }

        return container;
    }

    private static ContainerV1 WithContainerSecrets(this ContainerV1 container, KubernetesResource context)
    {
        if (context.Secrets.Count > 0)
        {
            container.EnvFrom.Add(
                new()
                {
                    SecretRef = new()
                    {
                        Name = context.TargetResource.Name.ToSecretName(),
                    },
                });
        }

        return container;
    }

    private static ContainerV1 WithContainerProbes(this ContainerV1 container, KubernetesResource context)
    {
        if (context.Probes.Count == 0)
        {
            return container;
        }

        foreach (var (probeType, probe) in context.Probes)
        {
            switch (probeType)
            {
                case ProbeType.Startup:
                    container.StartupProbe = probe;
                    break;

                case ProbeType.Readiness:
                    container.ReadinessProbe = probe;
                    break;

                case ProbeType.Liveness:
                    container.LivenessProbe = probe;
                    break;
            }
        }

        return container;
    }

    private static PersistentVolumeClaim CreatePersistentVolumeClaim(KubernetesResource context, VolumeMountV1 volume)
    {
        var pvcName = context.TargetResource.Name.ToPvcName(volume.Name);

        if (context.PersistentVolumeClaims.FirstOrDefault(pvc => pvc.Metadata.Name == pvcName) is { } existingVolumeClaim)
        {
            return existingVolumeClaim;
        }

        var pvc = new PersistentVolumeClaim
        {
            Metadata =
            {
                Name = pvcName,
                Labels = context.Labels.ToDictionary(),
            },
            Spec = new()
            {
                Resources = new(),
            },
        };

        pvc.Spec.AccessModes.Add(context.Parent.DefaultStorageReadWritePolicy);
        pvc.Spec.Resources.Requests.Add("storage", context.Parent.DefaultStorageSize);

        if (!string.IsNullOrEmpty(context.Parent.DefaultStorageClassName))
        {
            pvc.Spec.StorageClassName = context.Parent.DefaultStorageClassName;
        }

        context.PersistentVolumeClaims.Add(pvc);

        return pvc;
    }
}
