// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Components.ConformanceTests;
using Aspire.Components.TestUtilities;
using Azure.Core;
using Azure.Core.Extensions;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Aspire.Azure.Security.KeyVault.Tests;

public class SecretClientConformanceTests : ConformanceTests<SecretClient, AzureSecurityKeyVaultSettings>
{
    // Roles: Key Vault Secrets User
    private const string VaultUri = ConformanceConstants.VaultUri;

    private static readonly Lazy<bool> s_canConnectToServer = new(() => GetCanConnectToServer(GetCanConnect));

    protected override ServiceLifetime ServiceLifetime => ServiceLifetime.Singleton;

    protected override string ActivitySourceName => "Azure.Security.KeyVault.Secrets.SecretClient";

    protected override RequiredLogCategory[] RequiredLogCategories => [new("Azure.Core")];

    protected override bool SupportsKeyedRegistrations => true;

    protected override bool CanConnectToServer => s_canConnectToServer.Value;

    protected override string ValidJsonConfig => """
        {
          "Aspire": {
            "Azure": {
              "Security": {
                "KeyVault": {
                  "VaultUri": "http://YOUR_URI",
                  "DisableHealthChecks": true,
                  "DisableTracing": false,
                  "HealthCheckSecretName": "health-probe",
                  "HealthCheckCreateSecretWhenNotFound": true,
                  "ClientOptions": {
                    "DisableChallengeResourceVerification": true,
                    "Retry": {
                      "Mode": "Exponential",
                      "Delay": "00:03"
                    }
                  }
                }
              }
            }
          }
        }
        """;

    protected override (string json, string error)[] InvalidJsonToErrorMessage => new[]
        {
            ("""{"Aspire": { "Azure": { "Security":{ "KeyVault": { "VaultUri": "YOUR_URI"}}}}}""", "Value does not match format \"uri\""),
            ("""{"Aspire": { "Azure": { "Security":{ "KeyVault": { "VaultUri": "http://YOUR_URI", "DisableHealthChecks": "true"}}}}}""", "Value is \"string\" but should be \"boolean\""),
            ("""{"Aspire": { "Azure": { "Security":{ "KeyVault": { "VaultUri": "http://YOUR_URI", "HealthCheckCreateSecretWhenNotFound": "true"}}}}}""", "Value is \"string\" but should be \"boolean\""),
            ("""{"Aspire": { "Azure": { "Security":{ "KeyVault": { "VaultUri": "http://YOUR_URI", "ClientOptions": {"Retry": {"Mode": "Fast"}}}}}}}""", "Value should match one of the values specified by the enum"),
            ("""{"Aspire": { "Azure": { "Security":{ "KeyVault": { "VaultUri": "http://YOUR_URI", "ClientOptions": {"Retry": {"NetworkTimeout": "3S"}}}}}}}""", "The string value is not a match for the indicated regular expression")
        };

    protected override void PopulateConfiguration(ConfigurationManager configuration, string? key = null)
        => configuration.AddInMemoryCollection(new KeyValuePair<string, string?>[]
        {
            new(CreateConfigKey("Aspire:Azure:Security:KeyVault", key, "VaultUri"), VaultUri),
            new(CreateConfigKey("Aspire:Azure:Security:KeyVault", key, "ClientOptions:Retry:MaxRetries"), "0")
        });

    protected override void RegisterComponent(HostApplicationBuilder builder, Action<AzureSecurityKeyVaultSettings>? configure = null, string? key = null)
    {
        if (key is null)
        {
            builder.AddAzureKeyVaultClient("secrets", configure);
        }
        else
        {
            builder.AddKeyedAzureKeyVaultClient(key, configure);
        }
    }

    protected override void SetHealthCheck(AzureSecurityKeyVaultSettings options, bool enabled)
        => options.DisableHealthChecks = !enabled;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(null, true)]
    public void DisableHealthChecksControlsRegistration(bool? disableHealthChecks, bool useKeyed)
    {
        // The inherited unkeyed toggle cases are not run on every test platform.
        var builder = Host.CreateEmptyApplicationBuilder(null);
        if (useKeyed)
        {
            PopulateConfiguration(builder.Configuration, "key1");
            PopulateConfiguration(builder.Configuration, "key2");
            RegisterComponent(builder, ConfigureSettings, "key1");
            RegisterComponent(builder, ConfigureSettings, "key2");
        }
        else
        {
            PopulateConfiguration(builder.Configuration);
            RegisterComponent(builder, ConfigureSettings);
        }

        using var host = builder.Build();
        var service = host.Services.GetService<HealthCheckService>();
        if (disableHealthChecks is true)
        {
            Assert.Null(service);
        }
        else
        {
            Assert.NotNull(service);
            var names = host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
                .Select(registration => registration.Name)
                .Order(StringComparer.Ordinal);
            string[] expectedNames = useKeyed ? ["Azure_SecretClient_key1", "Azure_SecretClient_key2"] : ["Azure_SecretClient"];
            Assert.Equal(expectedNames, names);
        }

        void ConfigureSettings(AzureSecurityKeyVaultSettings settings)
        {
            if (disableHealthChecks is bool value)
            {
                settings.DisableHealthChecks = value;
            }
        }
    }

    public override async Task HealthCheckReportsExpectedStatus(string? key)
    {
        // The shared test checks an IsAlive sentinel, but the Secrets probe treats a missing probe secret as healthy.
        await VerifyStatusAsync(404, HealthStatus.Healthy);
        await VerifyStatusAsync(403, HealthStatus.Unhealthy);

        async Task VerifyStatusAsync(int statusCode, HealthStatus expected)
        {
            var transport = new MockTransport(new MockResponse(statusCode));
            var builder = Host.CreateEmptyApplicationBuilder(null);
            if (key is null)
            {
                builder.AddAzureKeyVaultClient("secrets", ConfigureSettings, ConfigureClient);
            }
            else
            {
                builder.AddKeyedAzureKeyVaultClient(key, ConfigureSettings, ConfigureClient);
            }

            using var host = builder.Build();
            var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

            Assert.Equal(expected, report.Status);
            var entry = Assert.Single(report.Entries);
            Assert.Equal(key is null ? "Azure_SecretClient" : $"Azure_SecretClient_{key}", entry.Key);
            Assert.Equal(expected, entry.Value.Status);
            Assert.Equal(RequestMethod.Get, Assert.Single(transport.Requests).Method);

            static void ConfigureSettings(AzureSecurityKeyVaultSettings settings)
            {
                settings.VaultUri = new Uri("https://health-probe.vault.azure.net/");
                settings.Credential = new FoundryTestTokenCredential();
            }

            void ConfigureClient(IAzureClientBuilder<SecretClient, SecretClientOptions> client)
                => client.ConfigureOptions(options => options.Transport = transport);
        }
    }

    protected override void SetMetrics(AzureSecurityKeyVaultSettings options, bool enabled)
        => throw new NotImplementedException();

    // Only the activity probe needs to choose credentials based on vault reachability. Offline, avoid the
    // DefaultAzureCredential chain, which can take longer than the RemoteExecutor timeout.
    protected override void ConfigureActivitySourceTestOptions(AzureSecurityKeyVaultSettings options)
        => options.Credential = CanConnectToServer ? new DefaultAzureCredential() : UnavailableTokenCredential.Instance;

    protected override void SetTracing(AzureSecurityKeyVaultSettings options, bool enabled)
        => options.DisableTracing = !enabled;

    protected override void TriggerActivity(SecretClient service)
        => service.GetSecret("IsAlive");

    [Fact]
    public void TracingEnablesTheRightActivitySource()
        => RemoteInvokeWithLogging(() => ActivitySourceTest(key: null), Output);

    [Fact]
    public void TracingEnablesTheRightActivitySource_Keyed()
        => RemoteInvokeWithLogging(() => ActivitySourceTest(key: "key"), Output);

    private static bool GetCanConnect()
    {
        SecretClientOptions clientOptions = new();
        clientOptions.Retry.MaxRetries = 0; // don't enable retries (test runs few times faster)
        SecretClient secretClient = new(new Uri(VaultUri), new DefaultAzureCredential(), clientOptions);

        try
        {
            return secretClient.GetSecret("IsAlive").Value.Value == "true";
        }
        catch (Exception)
        {
            return false;
        }
    }
}
