// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Aspire.Hosting;

namespace Aspire.Dashboard.Configuration;

public sealed class DashboardOptions
{
    internal const string DefaultApplicationName = "Aspire";

    public string? ApplicationName { get; set; }
    public string? LaunchContext { get; set; }
    public OtlpOptions Otlp { get; set; } = new();
    public ApiOptions Api { get; set; } = new();
    public FrontendOptions Frontend { get; set; } = new();
    public ResourceServiceClientOptions ResourceServiceClient { get; set; } = new();
    public TelemetryLimitOptions TelemetryLimits { get; set; } = new();
    public UIOptions UI { get; set; } = new();
    public DashboardDataOptions Data { get; set; } = new();
    public RecordingOptions Recording { get; set; } = new();
    public ImportOptions Import { get; set; } = new();

    internal string GetApplicationNameOrDefault() => GetApplicationNameOrDefault(ApplicationName);

    internal static string GetApplicationNameOrDefault(string? applicationName) =>
        string.IsNullOrWhiteSpace(applicationName) ? DefaultApplicationName : applicationName;
}

public sealed class DashboardDataOptions
{
    // Configure this to a location whose permissions protect persisted Dashboard data from undesirable accounts.
    public string? Directory { get; set; }
    public DashboardPersistenceMode PersistenceMode { get; set; }

    internal string? PersistenceModeParseError { get; set; }
}

public enum DashboardPersistenceMode
{
    None,
    Run,
    Resume
}

/// <summary>
/// Options for the headless recording mode used by <c>aspire otel record</c>.
/// </summary>
/// <remarks>
/// In recording mode the dashboard runs without its UI. It ingests OTLP into a temporary SQLite store that
/// enforces <see cref="MaxSizeBytes"/>, and when it stops writes the store to the <see cref="OutputPath"/> directory
/// as OTLP JSON Lines files, one per signal.
/// </remarks>
public sealed class RecordingOptions
{
    public const long DefaultMaxSizeBytes = 200L * 1024 * 1024;

    // Below this the fixed cost of the schema, indexes and resource metadata leaves little room for telemetry,
    // so the rolling policy would evict almost everything it receives.
    public const long MinimumMaxSizeBytes = 1024 * 1024;

    public bool Enabled { get; set; }
    /// <summary>
    /// Gets or sets the directory the recording is written to. It must not exist, or be empty.
    /// </summary>
    public string? OutputPath { get; set; }
    public long MaxSizeBytes { get; set; } = DefaultMaxSizeBytes;
    public RecordingWhenFull WhenFull { get; set; } = RecordingWhenFull.Rolling;

    /// <summary>
    /// Gets or sets the key required by the recording stop endpoint.
    /// </summary>
    public string? ControlApiKey { get; set; }

    /// <summary>
    /// Gets or sets the path of a JSON file that describes the running recorder: its process, resolved
    /// endpoints and final status. The CLI reads it to report endpoints and to stop detached recordings.
    /// </summary>
    public string? StateFilePath { get; set; }

    /// <summary>
    /// Gets or sets the process ID of the attached <c>aspire otel record</c> that launched the recorder, or
    /// <see langword="null"/> for a detached recorder. It's written to the state file so other CLI processes leave the
    /// state file to that launcher, which reads it after the recorder exits.
    /// </summary>
    public int? LauncherProcessId { get; set; }
}

public enum RecordingWhenFull
{
    /// <summary>
    /// Evict the oldest telemetry to make room, so the recording keeps the most recent data.
    /// </summary>
    Rolling,

    /// <summary>
    /// Drop new telemetry, so the recording keeps the beginning of the session.
    /// </summary>
    Stop
}

/// <summary>
/// Options for importing a telemetry file when the dashboard starts.
/// </summary>
public sealed class ImportOptions
{
    /// <summary>
    /// Gets or sets the path of telemetry to load at startup: a recording directory, an OTLP JSON Lines file
    /// (<c>.jsonl</c>), or a dashboard export (<c>.zip</c> or <c>.json</c>).
    /// </summary>
    public string? FilePath { get; set; }
}

// Don't set values after validating/parsing options.
public sealed class ResourceServiceClientOptions
{
    private Uri? _parsedUrl;
    private byte[]? _apiKeyBytes;

    public string? Url { get; set; }
    public ResourceClientAuthMode? AuthMode { get; set; }
    public ResourceServiceClientCertificateOptions ClientCertificate { get; set; } = new();
    public string? ApiKey { get; set; }

    public Uri? GetUri() => _parsedUrl;

    internal byte[] GetApiKeyBytes() => _apiKeyBytes ?? throw new InvalidOperationException($"{nameof(ApiKey)} is not available.");

    internal bool TryParseOptions([NotNullWhen(false)] out string? errorMessage)
    {
        if (!string.IsNullOrEmpty(Url))
        {
            if (!Uri.TryCreate(Url, UriKind.Absolute, out _parsedUrl))
            {
                errorMessage = $"Failed to parse resource service client endpoint URL '{Url}'.";
                return false;
            }
        }

        _apiKeyBytes = ApiKey != null ? Encoding.UTF8.GetBytes(ApiKey) : null;

        errorMessage = null;
        return true;
    }
}

public sealed class ResourceServiceClientCertificateOptions
{
    public DashboardClientCertificateSource? Source { get; set; }
    public string? FilePath { get; set; }
    public string? Password { get; set; }
    public string? Subject { get; set; }
    public string? Store { get; set; }
    public StoreLocation? Location { get; set; }
}

public sealed class AllowedCertificateRule
{
    public string? Thumbprint { get; set; }
}

// Don't set values after validating/parsing options.
public sealed class OtlpOptions
{
    private BindingAddress? _parsedGrpcEndpointAddress;
    private BindingAddress? _parsedHttpEndpointAddress;
    private byte[]? _primaryApiKeyBytes;
    private byte[]? _secondaryApiKeyBytes;

    public string? PrimaryApiKey { get; set; }
    public string? SecondaryApiKey { get; set; }
    public OtlpAuthMode? AuthMode { get; set; }
    public string? GrpcEndpointUrl { get; set; }

    public string? HttpEndpointUrl { get; set; }

    public List<AllowedCertificateRule> AllowedCertificates { get; set; } = new();

    public bool SuppressUnsecuredMessage { get; set; }

    public BindingAddress? GetGrpcEndpointAddress()
    {
        return _parsedGrpcEndpointAddress;
    }

    public BindingAddress? GetHttpEndpointAddress()
    {
        return _parsedHttpEndpointAddress;
    }

    public byte[] GetPrimaryApiKeyBytes()
    {
        Debug.Assert(_primaryApiKeyBytes is not null, "Should have been parsed during validation.");
        return _primaryApiKeyBytes;
    }

    public byte[]? GetSecondaryApiKeyBytes() => _secondaryApiKeyBytes;

    public OtlpCors Cors { get; set; } = new();

    internal bool TryParseOptions([NotNullWhen(false)] out string? errorMessage)
    {
        // OTLP endpoints are optional - telemetry can be imported via the UI
        if (!string.IsNullOrEmpty(GrpcEndpointUrl) && !OptionsHelpers.TryParseBindingAddress(GrpcEndpointUrl, out _parsedGrpcEndpointAddress))
        {
            errorMessage = $"Failed to parse OTLP gRPC endpoint URL '{GrpcEndpointUrl}'.";
            return false;
        }

        if (!string.IsNullOrEmpty(HttpEndpointUrl) && !OptionsHelpers.TryParseBindingAddress(HttpEndpointUrl, out _parsedHttpEndpointAddress))
        {
            errorMessage = $"Failed to parse OTLP HTTP endpoint URL '{HttpEndpointUrl}'.";
            return false;
        }

        if (string.IsNullOrEmpty(HttpEndpointUrl) && !string.IsNullOrEmpty(Cors.AllowedOrigins))
        {
            errorMessage = $"CORS configured without an OTLP HTTP endpoint. Either remove CORS configuration or specify a {DashboardConfigNames.DashboardOtlpHttpUrlName.EnvVarName} value.";
            return false;
        }

        _primaryApiKeyBytes = PrimaryApiKey != null ? Encoding.UTF8.GetBytes(PrimaryApiKey) : null;
        _secondaryApiKeyBytes = SecondaryApiKey != null ? Encoding.UTF8.GetBytes(SecondaryApiKey) : null;

        errorMessage = null;
        return true;
    }
}

/// <summary>
/// Options for Dashboard API authentication.
/// </summary>
public sealed class ApiOptions
{
    private byte[]? _primaryApiKeyBytes;
    private byte[]? _secondaryApiKeyBytes;
    private bool? _disabled;

    /// <summary>
    /// Gets or sets whether the Telemetry HTTP API is enabled.
    /// When false, the /api/telemetry/* endpoints are not registered.
    /// Defaults to true.
    /// </summary>
    [Obsolete("Use Disabled instead.")]
    public bool? Enabled
    {
        get => _disabled is null ? null : !_disabled;
        set => _disabled = value is null ? null : !value;
    }

    /// <summary>
    /// Gets or sets whether the Telemetry HTTP API is disabled.
    /// When true, the /api/telemetry/* endpoints are not registered.
    /// Defaults to false.
    /// </summary>
    public bool? Disabled
    {
        get => _disabled;
        set => _disabled = value;
    }

    /// <summary>
    /// Gets or sets the authentication mode for API endpoints.
    /// </summary>
    public ApiAuthMode? AuthMode { get; set; }

    /// <summary>
    /// Gets or sets the primary API key for authentication.
    /// </summary>
    public string? PrimaryApiKey { get; set; }

    /// <summary>
    /// Gets or sets the secondary API key for authentication (for key rotation).
    /// </summary>
    public string? SecondaryApiKey { get; set; }

    public byte[] GetPrimaryApiKeyBytes()
    {
        Debug.Assert(_primaryApiKeyBytes is not null, "Should have been parsed during validation.");
        return _primaryApiKeyBytes;
    }

    public byte[]? GetPrimaryApiKeyBytesOrNull() => _primaryApiKeyBytes;

    public byte[]? GetSecondaryApiKeyBytes() => _secondaryApiKeyBytes;

    internal bool TryParseOptions([NotNullWhen(false)] out string? errorMessage)
    {
        _primaryApiKeyBytes = PrimaryApiKey != null ? Encoding.UTF8.GetBytes(PrimaryApiKey) : null;
        _secondaryApiKeyBytes = SecondaryApiKey != null ? Encoding.UTF8.GetBytes(SecondaryApiKey) : null;
        errorMessage = null;
        return true;
    }
}

public sealed class OtlpCors
{
    public string? AllowedOrigins { get; set; }
    public string? AllowedHeaders { get; set; }

    [MemberNotNullWhen(true, nameof(AllowedOrigins))]
    public bool IsCorsEnabled => !string.IsNullOrEmpty(AllowedOrigins);
}

// Don't set values after validating/parsing options.
public sealed class FrontendOptions
{
    private List<BindingAddress>? _parsedEndpointAddresses;
    private byte[]? _browserTokenBytes;

    public string? EndpointUrls { get; set; }
    public FrontendAuthMode? AuthMode { get; set; }
    public string? BrowserToken { get; set; }

    // Public URL could be different from the endpoint URL (e.g., when behind a proxy).
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Gets or sets whether WebSocket compression is disabled for the Blazor connection.
    /// </summary>
    /// <remarks>
    /// Defaults to false. Disable compression for reverse proxies that don't support compressed WebSocket messages.
    /// </remarks>
    public bool DisableWebSocketCompression { get; set; }

    /// <summary>
    /// Gets and sets the limit on the number of console log messages retained in the viewer and database.
    /// </summary>
    /// <remarks>
    /// The viewer retains at most this many messages. The database limit is shared across resources.
    /// When either limit is exceeded, the oldest messages are removed.
    /// Defaults to 100,000.
    /// </remarks>
    public int MaxConsoleLogCount { get; set; } = 100_000;

    public OpenIdConnectOptions OpenIdConnect { get; set; } = new();

    public byte[]? GetBrowserTokenBytes() => _browserTokenBytes;

    public IReadOnlyList<BindingAddress> GetEndpointAddresses()
    {
        Debug.Assert(_parsedEndpointAddresses is not null, "Should have been parsed during validation.");
        return _parsedEndpointAddresses;
    }

    internal bool TryParseOptions([NotNullWhen(false)] out string? errorMessage)
    {
        if (string.IsNullOrEmpty(EndpointUrls))
        {
            errorMessage = $"One or more frontend endpoint URLs are not configured. Specify an {DashboardConfigNames.DashboardFrontendUrlName.ConfigKey} value.";
            return false;
        }
        else
        {
            var parts = EndpointUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var addresses = new List<BindingAddress>(parts.Length);
            foreach (var part in parts)
            {
                if (OptionsHelpers.TryParseBindingAddress(part, out var bindingAddress))
                {
                    addresses.Add(bindingAddress);
                }
                else
                {
                    errorMessage = $"Failed to parse frontend endpoint URLs '{EndpointUrls}'.";
                    return false;
                }
            }
            _parsedEndpointAddresses = addresses;
        }

        _browserTokenBytes = BrowserToken != null ? Encoding.UTF8.GetBytes(BrowserToken) : null;

        errorMessage = null;
        return true;
    }
}

public static class OptionsHelpers
{
    public static bool TryParseBindingAddress(string address, [NotNullWhen(true)] out BindingAddress? bindingAddress)
    {
        try
        {
            bindingAddress = BindingAddress.Parse(address);
            return true;
        }
        catch
        {
            bindingAddress = null;
            return false;
        }
    }
}

public sealed class TelemetryLimitOptions
{
    public int MaxLogCount { get; set; } = 100_000;
    public int MaxTraceCount { get; set; } = 100_000;
    public int MaxMetricsCount { get; set; } = 50_000; // Allows for 1 metric point per second for over 12 hours.
    public int MaxAttributeCount { get; set; } = 128;
    public int MaxAttributeLength { get; set; } = int.MaxValue;
    public int MaxSpanEventCount { get; set; } = int.MaxValue;
    public int MaxResourceCount { get; set; } = 10_000;
}

public sealed class UIOptions
{
    public bool? DisableModernDashboard { get; set; }
    public bool? DisableResourceGraph { get; set; }
    public bool? DisableImport { get; set; }
    public bool? DisableAgentHelp { get; set; }
}

// Don't set values after validating/parsing options.
public sealed class OpenIdConnectOptions
{
    private string[]? _nameClaimTypes;
    private string[]? _usernameClaimTypes;

    public string NameClaimType { get; set; } = "name";
    public string UsernameClaimType { get; set; } = "preferred_username";

    /// <summary>
    /// Gets the optional name of a claim that users authenticated via OpenID Connect are required to have.
    /// If specified, users without this claim will be rejected. If <see cref="RequiredClaimValue"/>
    /// is also specified, then the value of this claim must also match <see cref="RequiredClaimValue"/>.
    /// </summary>
    public string RequiredClaimType { get; set; } = "";

    /// <summary>
    /// Gets the optional value of the <see cref="RequiredClaimType"/> claim for users authenticated via
    /// OpenID Connect. If specified, users not having this value for the corresponding claim type are
    /// rejected.
    /// </summary>
    public string RequiredClaimValue { get; set; } = "";

    /// <summary>
    /// Gets or sets the optional value to configure the ClaimActions of <see cref="Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions"/>
    /// </summary>
    public List<ClaimAction> ClaimActions { get; set; } = new();

    public string[] GetNameClaimTypes()
    {
        Debug.Assert(_nameClaimTypes is not null, "Should have been parsed during validation.");
        return _nameClaimTypes;
    }

    public string[] GetUsernameClaimTypes()
    {
        Debug.Assert(_usernameClaimTypes is not null, "Should have been parsed during validation.");
        return _usernameClaimTypes;
    }

    internal bool TryParseOptions([NotNullWhen(false)] out IEnumerable<string>? errorMessages)
    {
        List<string>? messages = null;

        if (string.IsNullOrWhiteSpace(NameClaimType))
        {
            messages ??= [];
            messages.Add("OpenID Connect claim type for name not configured. Specify a Dashboard:Frontend:OpenIdConnect:NameClaimType value.");
        }
        else
        {
            _nameClaimTypes = NameClaimType.Split(",", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (string.IsNullOrWhiteSpace(UsernameClaimType))
        {
            messages ??= [];
            messages.Add("OpenID Connect claim type for username not configured. Specify a Dashboard:Frontend:OpenIdConnect:UsernameClaimType value.");
        }
        else
        {
            _usernameClaimTypes = UsernameClaimType.Split(",", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        for (var i = 0; i < ClaimActions.Count; i++)
        {
            var claimAction = ClaimActions[i];
            if (string.IsNullOrWhiteSpace(claimAction.ClaimType))
            {
                messages ??= [];
                messages.Add($"OpenID Connect claim action type not configured. Specify a Dashboard:Frontend:OpenIdConnect:ClaimActions:{i}:ClaimType value.");
            }

            if (string.IsNullOrWhiteSpace(claimAction.JsonKey))
            {
                messages ??= [];
                messages.Add($"OpenID Connect claim action JSON key not configured. Specify a Dashboard:Frontend:OpenIdConnect:ClaimActions:{i}:JsonKey value.");
            }
        }

        errorMessages = messages;

        return messages is null;
    }
}

public sealed class ClaimAction
{
    public string ClaimType { get; set; } = "";
    public string JsonKey { get; set; } = "";
    public string? SubKey { get; set; }
    public bool? IsUnique { get; set; }
    public string? ValueType { get; set; }
}
