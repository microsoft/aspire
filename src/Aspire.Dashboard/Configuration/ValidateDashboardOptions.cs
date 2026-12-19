// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aspire.Dashboard.Configuration;

public sealed class ValidateDashboardOptions : IValidateOptions<DashboardOptions>
{
    private readonly ILogger _logger;

    public ValidateDashboardOptions() : this(NullLogger<ValidateDashboardOptions>.Instance)
    {
    }

    public ValidateDashboardOptions(ILogger<ValidateDashboardOptions> logger)
    {
        _logger = logger;
    }

    public ValidateOptionsResult Validate(string? name, DashboardOptions options)
    {
        _logger.LogDebug($"Validating {nameof(DashboardOptions)}.");

        var errorMessages = new List<string>();

        if (options.Data.PersistenceModeParseError is { } persistenceModeParseError)
        {
            errorMessages.Add(persistenceModeParseError);
        }
        else if (!Enum.IsDefined(options.Data.PersistenceMode))
        {
            errorMessages.Add($"Unexpected dashboard persistence mode: {options.Data.PersistenceMode}");
        }

        if (options.Recording.Enabled)
        {
            ValidateRecordingOptions(options, errorMessages);
        }

        if (!string.IsNullOrEmpty(options.Import.FilePath))
        {
            if (!File.Exists(options.Import.FilePath) && !Directory.Exists(options.Import.FilePath))
            {
                errorMessages.Add($"The telemetry file to import was not found: '{options.Import.FilePath}'. Check the {DashboardConfigNames.ImportFilePathName.ConfigKey} value.");
            }

            // Imported telemetry is copied into the current run. A persisted run would keep that copy in the run history,
            // which is surprising for a file that is only being viewed. Checked here, on the bound options, so every way of
            // setting the persistence mode (environment variable, config key, config file) is covered.
            if (options.Data.PersistenceMode != DashboardPersistenceMode.None)
            {
                errorMessages.Add($"Importing a telemetry file requires the dashboard persistence mode '{nameof(DashboardPersistenceMode.None)}'. Remove the {DashboardConfigNames.DashboardPersistenceModeName.ConfigKey} value.");
            }
        }

        if (!options.Frontend.TryParseOptions(out var frontendParseErrorMessage))
        {
            errorMessages.Add(frontendParseErrorMessage);
        }

        switch (options.Frontend.AuthMode)
        {
            case FrontendAuthMode.Unsecured:
                break;
            case FrontendAuthMode.OpenIdConnect:
                if (!options.Frontend.OpenIdConnect.TryParseOptions(out var messages))
                {
                    errorMessages.AddRange(messages);
                }
                break;
            case FrontendAuthMode.BrowserToken:
                if (string.IsNullOrEmpty(options.Frontend.BrowserToken))
                {
                    errorMessages.Add($"BrowserToken is required when frontend authentication mode is browser token. Specify a {DashboardConfigNames.DashboardFrontendBrowserTokenName.ConfigKey} value.");
                }
                break;
            case null:
                errorMessages.Add($"Frontend endpoint authentication is not configured. Either specify {DashboardConfigNames.DashboardUnsecuredAllowAnonymousName.ConfigKey}=true, or specify {DashboardConfigNames.DashboardFrontendAuthModeName.ConfigKey}. Possible values: {string.Join(", ", typeof(FrontendAuthMode).GetEnumNames())}");
                break;
            default:
                errorMessages.Add($"Unexpected frontend authentication mode: {options.Otlp.AuthMode}");
                break;
        }

        if (options.Frontend.MaxConsoleLogCount <= 0)
        {
            errorMessages.Add($"{DashboardConfigNames.DashboardFrontendMaxConsoleLogCountName.ConfigKey} must be greater than zero.");
        }

        if (!options.Otlp.TryParseOptions(out var otlpParseErrorMessage))
        {
            errorMessages.Add(otlpParseErrorMessage);
        }

        // Only validate OTLP auth mode if at least one OTLP endpoint is configured
        var hasOtlpEndpoint = !string.IsNullOrEmpty(options.Otlp.GrpcEndpointUrl) || !string.IsNullOrEmpty(options.Otlp.HttpEndpointUrl);
        if (hasOtlpEndpoint)
        {
            switch (options.Otlp.AuthMode)
            {
                case OtlpAuthMode.Unsecured:
                    break;
                case OtlpAuthMode.ApiKey:
                    if (string.IsNullOrEmpty(options.Otlp.PrimaryApiKey))
                    {
                        errorMessages.Add($"PrimaryApiKey is required when OTLP authentication mode is API key. Specify a {DashboardConfigNames.DashboardOtlpPrimaryApiKeyName.ConfigKey} value.");
                    }
                    if (options.Otlp.SecondaryApiKey is { Length: 0 })
                    {
                        errorMessages.Add($"SecondaryApiKey must not be empty when OTLP authentication mode is API key. Remove {DashboardConfigNames.DashboardOtlpSecondaryApiKeyName.ConfigKey} or specify a non-empty value.");
                    }
                    break;
                case OtlpAuthMode.ClientCertificate:
                    for (var i = 0; i < options.Otlp.AllowedCertificates.Count; i++)
                    {
                        var allowedCertRule = options.Otlp.AllowedCertificates[i];
                        if (string.IsNullOrEmpty(allowedCertRule.Thumbprint))
                        {
                            errorMessages.Add($"Thumbprint on allow certificate rule is not configured. Specify a {DashboardConfigNames.DashboardOtlpAllowedCertificatesName.ConfigKey}:{i}:Thumbprint value.");
                        }
                    }
                    break;
                case null:
                    errorMessages.Add($"OTLP endpoint authentication is not configured. Either specify {DashboardConfigNames.DashboardUnsecuredAllowAnonymousName.ConfigKey}=true, or specify {DashboardConfigNames.DashboardOtlpAuthModeName.ConfigKey}. Possible values: {string.Join(", ", typeof(OtlpAuthMode).GetEnumNames())}");
                    break;
                default:
                    errorMessages.Add($"Unexpected OTLP authentication mode: {options.Otlp.AuthMode}");
                    break;
            }
        }

        if (!options.Api.TryParseOptions(out var apiParseErrorMessage))
        {
            errorMessages.Add(apiParseErrorMessage);
        }

        // Validate API auth configuration
        var effectiveApiAuthMode = options.Api.AuthMode;

        if (effectiveApiAuthMode is ApiAuthMode.ApiKey)
        {
            // PrimaryApiKey should always be present when AuthMode is ApiKey because
            // PostConfigureDashboardOptions generates a key when one isn't specified.
            if (string.IsNullOrEmpty(options.Api.PrimaryApiKey))
            {
                errorMessages.Add($"PrimaryApiKey is required when API authentication mode is ApiKey. Specify Dashboard:Api:PrimaryApiKey.");
            }
        }

        if (!options.ResourceServiceClient.TryParseOptions(out var resourceServiceClientParseErrorMessage))
        {
            errorMessages.Add(resourceServiceClientParseErrorMessage);
        }

        // Only validate resource service configuration if we have a URI to connect to.
        // If we do not, then the dashboard will run without resources, but still show OTEL data.
        if (options.ResourceServiceClient.GetUri() != null)
        {
            switch (options.ResourceServiceClient.AuthMode)
            {
                case ResourceClientAuthMode.Unsecured:
                    break;
                case ResourceClientAuthMode.ApiKey:
                    if (string.IsNullOrWhiteSpace(options.ResourceServiceClient.ApiKey))
                    {
                        errorMessages.Add($"{DashboardConfigNames.ResourceServiceClientAuthModeName.ConfigKey} is \"{nameof(ResourceClientAuthMode.ApiKey)}\", but no {DashboardConfigNames.ResourceServiceClientApiKeyName.ConfigKey} is configured.");
                    }
                    break;
                case ResourceClientAuthMode.Certificate:
                    switch (options.ResourceServiceClient.ClientCertificate.Source)
                    {
                        case DashboardClientCertificateSource.File:
                            if (string.IsNullOrEmpty(options.ResourceServiceClient.ClientCertificate.FilePath))
                            {
                                errorMessages.Add($"{DashboardConfigNames.ResourceServiceClientCertificateSourceName.ConfigKey} is \"File\", but no {DashboardConfigNames.ResourceServiceClientCertificateFilePathName.ConfigKey} is configured.");
                            }
                            break;
                        case DashboardClientCertificateSource.KeyStore:
                            if (string.IsNullOrEmpty(options.ResourceServiceClient.ClientCertificate.Subject))
                            {
                                errorMessages.Add($"{DashboardConfigNames.ResourceServiceClientCertificateSourceName.ConfigKey} is \"KeyStore\", but no {DashboardConfigNames.ResourceServiceClientCertificateSubjectName.ConfigKey} is configured.");
                            }
                            break;
                        case null:
                            errorMessages.Add($"The resource service client is configured to use certificates, but no certificate source is specified. Specify {DashboardConfigNames.ResourceServiceClientCertificateSourceName.ConfigKey}. Possible values: {string.Join(", ", typeof(DashboardClientCertificateSource).GetEnumNames())}");
                            break;
                        default:
                            errorMessages.Add($"Unexpected resource service client certificate source: {options.ResourceServiceClient.ClientCertificate.Source}");
                            break;
                    }
                    break;
                case null:
                    errorMessages.Add($"Resource service client authentication is not configured. Specify {DashboardConfigNames.ResourceServiceClientAuthModeName.ConfigKey}. Possible values: {string.Join(", ", typeof(ResourceClientAuthMode).GetEnumNames())}");
                    break;
                default:
                    errorMessages.Add($"Unexpected resource service client authentication mode: {options.ResourceServiceClient.AuthMode}");
                    break;
            }
        }

        return errorMessages.Count > 0
            ? ValidateOptionsResult.Fail(errorMessages)
            : ValidateOptionsResult.Success;
    }

    private static void ValidateRecordingOptions(DashboardOptions options, List<string> errorMessages)
    {
        var recording = options.Recording;
        if (string.IsNullOrWhiteSpace(recording.OutputPath))
        {
            errorMessages.Add($"Recording is enabled but no output path is configured. Specify a {DashboardConfigNames.RecordingOutputPathName.ConfigKey} value.");
        }

        if (recording.MaxSizeBytes < RecordingOptions.MinimumMaxSizeBytes)
        {
            errorMessages.Add($"{DashboardConfigNames.RecordingMaxSizeBytesName.ConfigKey} must be at least {RecordingOptions.MinimumMaxSizeBytes} bytes.");
        }

        if (!Enum.IsDefined(recording.WhenFull))
        {
            errorMessages.Add($"Unexpected recording when-full policy: {recording.WhenFull}. Possible values: {string.Join(", ", typeof(RecordingWhenFull).GetEnumNames())}");
        }

        if (string.IsNullOrEmpty(recording.ControlApiKey))
        {
            errorMessages.Add($"Recording is enabled but no control API key is configured. Specify a {DashboardConfigNames.RecordingControlApiKeyName.ConfigKey} value.");
        }

        // The recording is a temporary store that is copied to the output file when the recorder stops. Persisted
        // run modes would keep a second copy in the dashboard data directory and apply their own retention to it.
        if (options.Data.PersistenceMode != DashboardPersistenceMode.None)
        {
            errorMessages.Add($"Recording requires the dashboard persistence mode '{nameof(DashboardPersistenceMode.None)}'. Remove the {DashboardConfigNames.DashboardPersistenceModeName.ConfigKey} value.");
        }

        if (!string.IsNullOrEmpty(options.Import.FilePath))
        {
            errorMessages.Add($"Recording can't be combined with a startup import. Remove the {DashboardConfigNames.ImportFilePathName.ConfigKey} value.");
        }
    }
}
