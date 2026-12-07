// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Aspire.Hosting.Foundry;

/// <summary>
/// Describes an open-weight model (for example, from the Hugging Face Hub) that can be deployed to Microsoft Foundry managed compute.
/// </summary>
[Experimental(FoundryManagedComputeDiagnostics.ExperimentalId, UrlFormat = FoundryManagedComputeDiagnostics.UrlFormat)]
public class FoundryManagedComputeModel
{
    /// <summary>
    /// The registry that publishes Hugging Face models to Microsoft Foundry.
    /// </summary>
    public const string HuggingFaceRegistry = "azure-huggingface";

    /// <summary>
    /// Gets the registry model name, for example <c>google--gemma-4-26b-a4b-it</c>.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets the registry model version.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// Gets the registry that publishes the model. Defaults to <see cref="HuggingFaceRegistry"/>.
    /// </summary>
    public string Registry { get; init; } = HuggingFaceRegistry;

    /// <summary>
    /// Gets the Hugging Face Hub ID, for example <c>google/gemma-4-26B-A4B-it</c>, when known.
    /// </summary>
    public string? HuggingFaceId { get; init; }

    /// <summary>
    /// Gets the deployment templates that can serve this model.
    /// </summary>
    public IReadOnlyList<FoundryManagedComputeDeploymentTemplate> DeploymentTemplates { get; init; } = [];

    /// <summary>
    /// Gets the name of the template used when none is specified. It must be one of <see cref="DeploymentTemplates"/>.
    /// </summary>
    public string? DefaultDeploymentTemplate { get; init; }

    /// <summary>
    /// Gets the model asset ID used by the ARM <c>properties.model</c> field.
    /// </summary>
    public string ModelUri => $"azureml://registries/{Registry}/models/{Name}/versions/{Version}";

    /// <summary>
    /// Gets the registry model name for a Hugging Face Hub ID. For example, <c>google/gemma-4-26B-A4B-it</c>
    /// becomes <c>google--gemma-4-26b-a4b-it</c>.
    /// </summary>
    /// <param name="huggingFaceId">The Hugging Face Hub ID.</param>
    /// <returns>The registry model name.</returns>
    public static string GetRegistryModelName(string huggingFaceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(huggingFaceId);

        return huggingFaceId.Trim().ToLowerInvariant().Replace("/", "--", StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves a deployment template by exact name or by suffix, for example <c>256k-nvidia-a100</c>.
    /// </summary>
    /// <param name="nameOrSuffix">
    /// An exact template name, or a suffix of one. When <see langword="null"/>, <see cref="DefaultDeploymentTemplate"/> is used,
    /// or the only template when the model has exactly one and no default.
    /// </param>
    /// <returns>The matching deployment template.</returns>
    /// <exception cref="InvalidOperationException">No template, or more than one template, matches.</exception>
    /// <remarks>
    /// Template names follow the <c>{registry-model-name}--{suffix}</c> convention used by the
    /// <see href="https://github.com/huggingface/hf-azure">hf-azure</see> CLI, which also accepts suffixes.
    /// </remarks>
    public FoundryManagedComputeDeploymentTemplate ResolveDeploymentTemplate(string? nameOrSuffix = null)
    {
        if (string.IsNullOrWhiteSpace(nameOrSuffix))
        {
            if (DefaultDeploymentTemplate is null)
            {
                if (DeploymentTemplates.Count == 1)
                {
                    return DeploymentTemplates[0];
                }

                throw new InvalidOperationException(
                    $"Model '{Name}' has no default deployment template. Specify one with WithDeploymentTemplate(). Available: {FormatTemplates()}.");
            }

            nameOrSuffix = DefaultDeploymentTemplate;
        }

        var exact = DeploymentTemplates.FirstOrDefault(t => string.Equals(t.Name, nameOrSuffix, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        // Registry model names may contain '.', but template names replace it with '-', for example
        // "ibm-granite--granite-4.2-30b" is served by "ibm-granite--granite-4-2-30b--128k-nvidia-2xa100".
        var prefixed = $"{Name.Replace('.', '-')}--{nameOrSuffix}";
        var matches = DeploymentTemplates
            .Where(t => string.Equals(t.Name, prefixed, StringComparison.OrdinalIgnoreCase)
                || t.Name.EndsWith($"--{nameOrSuffix}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException(
                $"Deployment template '{nameOrSuffix}' was not found for model '{Name}'. Available: {FormatTemplates()}."),
            _ => throw new InvalidOperationException(
                $"Deployment template '{nameOrSuffix}' is ambiguous for model '{Name}'. Matches: {string.Join(", ", matches.Select(m => m.Name))}.")
        };
    }

    /// <inheritdoc />
    public override string ToString() => $"{Name}@{Version}";

    private string FormatTemplates()
        => DeploymentTemplates.Count == 0 ? "(none)" : string.Join(", ", DeploymentTemplates.Select(t => t.Name));
}

/// <summary>
/// A Microsoft Foundry managed compute deployment template: the serving recipe (engine, context length, and hardware) for a model.
/// </summary>
/// <param name="Name">The template name, for example <c>google--gemma-4-26b-a4b-it--256k-nvidia-a100</c>.</param>
/// <param name="AcceleratorType">The ARM accelerator type, for example <c>A100_80GB</c>.</param>
/// <param name="AcceleratorCount">The number of GPUs per model instance.</param>
/// <param name="Registry">The registry that publishes the template.</param>
[Experimental(FoundryManagedComputeDiagnostics.ExperimentalId, UrlFormat = FoundryManagedComputeDiagnostics.UrlFormat)]
public sealed partial record FoundryManagedComputeDeploymentTemplate(
    string Name,
    string AcceleratorType,
    int AcceleratorCount = 1,
    string Registry = FoundryManagedComputeModel.HuggingFaceRegistry)
{
    /// <summary>
    /// Gets the template asset ID used by the ARM <c>properties.deploymentTemplate</c> field.
    /// </summary>
    public string Uri => $"azureml://registries/{Registry}/deploymenttemplates/{Name}/labels/latest";

    /// <summary>
    /// Creates a template and infers its accelerator from the name suffix.
    /// </summary>
    /// <param name="name">The template name.</param>
    /// <param name="registry">The registry that publishes the template.</param>
    /// <returns>The template, or <see langword="null"/> when the suffix doesn't name a known managed compute GPU.</returns>
    /// <remarks>
    /// The public model catalog doesn't expose accelerator metadata, so it's inferred from the template naming convention.
    /// </remarks>
    public static FoundryManagedComputeDeploymentTemplate? FromName(string name, string registry = FoundryManagedComputeModel.HuggingFaceRegistry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        // Template names end with an optional vendor, an optional GPU count, and the GPU model, for example:
        //   google--gemma-4-26b-a4b-it--256k-nvidia-a100       -> 1 x A100_80GB
        //   ibm-granite--granite-4-2-30b--128k-nvidia-2xa100   -> 2 x A100_80GB
        //   some-org--some-model--32k-amd-mi300x               -> 1 x MI300_192GB
        var match = AcceleratorSuffix().Match(name);
        if (!match.Success)
        {
            return null;
        }

        var count = match.Groups["count"].Success ? int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture) : 1;
        string? type = match.Groups["gpu"].Value.ToLowerInvariant() switch
        {
            "a100" => "A100_80GB",
            "h100" => "H100_80GB",
            "h200" => "H200_141GB",
            "mi300x" => "MI300_192GB",
            _ => null
        };

        return type is null ? null : new(name, type, count, registry);
    }

    [GeneratedRegex(@"-(?:(?:nvidia|amd)-)?(?:(?<count>\d+)x)?(?<gpu>a100|h100|h200|mi300x)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AcceleratorSuffix();
}
