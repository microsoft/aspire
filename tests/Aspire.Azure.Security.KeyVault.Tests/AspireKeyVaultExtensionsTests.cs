// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Aspire.Components.TestUtilities;
using Azure.Core;
using Azure.Security.KeyVault.Certificates;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Aspire.Azure.Security.KeyVault.Tests;

public class AspireKeyVaultExtensionsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VaultUriCanBeSetInCode(bool useKeyed)
    {
        var vaultUri = new Uri(ConformanceConstants.VaultUri);

        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>("ConnectionStrings:secrets", "https://unused.vault.azure.net/")
        ]);

        if (useKeyed)
        {
            builder.AddKeyedAzureKeyVaultClient("secrets", settings => settings.VaultUri = vaultUri);
        }
        else
        {
            builder.AddAzureKeyVaultClient("secrets", settings => settings.VaultUri = vaultUri);
        }

        using var host = builder.Build();
        var client = useKeyed ?
            host.Services.GetRequiredKeyedService<SecretClient>("secrets") :
            host.Services.GetRequiredService<SecretClient>();

        Assert.Equal(vaultUri, client.VaultUri);
    }

    [Theory]
    [InlineData(true, "secrets", "ConnectionStrings:secrets")]
    [InlineData(false, "secrets", "ConnectionStrings:secrets")]
    [InlineData(true, "9-secrets.name", "ConnectionStrings:_9_secrets_name")]
    [InlineData(false, "9-secrets.name", "ConnectionStrings:_9_secrets_name")]
    public void ConnectionNameWinsOverConfigSection(bool useKeyed, string connectionName, string connectionStringKey)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        var key = useKeyed ? connectionName : "unused";
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>($"Aspire:Azure:Security:KeyVault:{key}:VaultUri", "unused"),
            new KeyValuePair<string, string?>(connectionStringKey, ConformanceConstants.VaultUri)
        ]);

        if (useKeyed)
        {
            builder.AddKeyedAzureKeyVaultClient(connectionName);
        }
        else
        {
            builder.AddAzureKeyVaultClient(connectionName);
        }

        using var host = builder.Build();
        var client = useKeyed ?
            host.Services.GetRequiredKeyedService<SecretClient>(connectionName) :
            host.Services.GetRequiredService<SecretClient>();

        Assert.Equal(new Uri(ConformanceConstants.VaultUri), client.VaultUri);
    }

    [Theory]
    [InlineData(null, "AzureKeyVaultSecretsHealthCheck")]
    [InlineData("health-probe", "health-probe")]
    public async Task HealthCheckUsesConfiguredSecretName(string? configuredName, string expectedName)
    {
        var transport = new MockTransport(new MockResponse(404));
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>("ConnectionStrings:secrets", ConformanceConstants.VaultUri)
        ]);

        builder.AddAzureKeyVaultClient(
            "secrets",
            configureSettings: configuredName is null ? null : settings => settings.HealthCheckSecretName = configuredName,
            configureClientBuilder: client => client.ConfigureOptions(options => options.Transport = transport));

        using var host = builder.Build();
        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, report.Status);
        var request = Assert.Single(transport.Requests);
        Assert.Equal(RequestMethod.Get, request.Method);
        Assert.Equal($"/secrets/{expectedName}", request.Uri.ToUri().AbsolutePath);
    }

    [Fact]
    public async Task HealthCheckCreatesConfiguredSecretWhenNotFound()
    {
        // The Azure SDK caches authentication challenges by vault authority across clients.
        var vaultUri = $"https://health-probe-{Guid.NewGuid():N}.vault.azure.net/";
        string? createdSecretValue = null;
        var transport = new MockTransport(request =>
        {
            if (!request.Headers.TryGetValue("Authorization", out _))
            {
                return new MockResponse(401).AddHeader("WWW-Authenticate",
                    """Bearer authorization="https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000", resource="https://vault.azure.net" """);
            }

            if (request.Method.Equals(RequestMethod.Get))
            {
                return new MockResponse(404);
            }

            using var content = new MemoryStream();
            var requestContent = request.Content ?? throw new InvalidOperationException($"No content for {request.Method} {request.Uri}.");
            requestContent.WriteTo(content, CancellationToken.None);
            content.Position = 0;
            using var document = JsonDocument.Parse(content);
            createdSecretValue = document.RootElement.GetProperty("value").GetString();

            return CreateResponse($$"""
                {
                    "value": "named-probe",
                    "id": "{{vaultUri}}secrets/named-probe/1a78b8580ee548c3be0d146aab3817e2"
                }
                """);
        });
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>("ConnectionStrings:secrets", vaultUri),
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:HealthCheckSecretName", "global-probe"),
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:HealthCheckCreateSecretWhenNotFound", "false"),
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:secrets:HealthCheckSecretName", "named-probe"),
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:secrets:HealthCheckCreateSecretWhenNotFound", "true")
        ]);

        builder.AddKeyedAzureKeyVaultClient(
            "secrets",
            configureSettings: settings => settings.Credential = new FoundryTestTokenCredential(),
            configureClientBuilder: client => client.ConfigureOptions(options => options.Transport = transport));

        using var host = builder.Build();
        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Null(Assert.Single(report.Entries).Value.Exception);
        Assert.Equal(HealthStatus.Healthy, report.Status);
        Assert.Collection(transport.Requests,
            request =>
            {
                Assert.Equal(RequestMethod.Get, request.Method);
                Assert.Equal("/secrets/named-probe", request.Uri.ToUri().AbsolutePath);
            },
            request =>
            {
                Assert.Equal(RequestMethod.Get, request.Method);
                Assert.Equal("/secrets/named-probe", request.Uri.ToUri().AbsolutePath);
            },
            request =>
            {
                Assert.Equal(RequestMethod.Put, request.Method);
                Assert.Equal("/secrets/named-probe", request.Uri.ToUri().AbsolutePath);
            });
        Assert.Equal("named-probe", createdSecretValue);
    }

    [Fact]
    public void AddAzureKeyVaultSecretsReadsNamedSettings()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:VaultUri", "https://unused.vault.azure.net/"),
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:secrets:VaultUri", ConformanceConstants.VaultUri),
            new KeyValuePair<string, string?>("Aspire:Azure:Security:KeyVault:secrets:ClientOptions:DisableChallengeResourceVerification", "true")
        ]);
        var transport = new MockTransport(CreateResponse("""{ "value": [], "nextLink": null }"""));
        var disableVerification = false;

        builder.Configuration.AddAzureKeyVaultSecrets("secrets", configureClientOptions: o =>
        {
            disableVerification = o.DisableChallengeResourceVerification;
            o.Transport = transport;
        });

        Assert.Equal(new Uri(ConformanceConstants.VaultUri).Host, Assert.Single(transport.Requests).Uri.Host);
        Assert.True(disableVerification);
    }

    [Theory]
    [InlineData("secrets", "ConnectionStrings:secrets")]
    [InlineData("9-secrets.name", "ConnectionStrings:_9_secrets_name")]
    public void AddsKeyVaultSecretsToConfig(string connectionName, string connectionStringKey)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>(connectionStringKey, ConformanceConstants.VaultUri)
        ]);

        builder.Configuration.AddAzureKeyVaultSecrets(connectionName, configureClientOptions: o =>
        {
            o.Transport = new MockTransport(
                CreateResponse("""
                    {
                        "value": [
                            {
                                "id": "https://aspiretests.vault.azure.net/secrets/super-secret-1",
                                "attributes": {
                                    "enabled": true,
                                    "created": 1697066435,
                                    "updated": 1697066435,
                                    "recoveryLevel": "Recoverable+Purgeable",
                                    "recoverableDays": 90
                                }
                            },
                            {
                                "id": "https://aspiretests.vault.azure.net/secrets/super-secret-2",
                                "attributes": {
                                    "enabled": true,
                                    "created": 1692910062,
                                    "updated": 1692910062,
                                    "recoveryLevel": "Recoverable+Purgeable",
                                    "recoverableDays": 90
                                }
                            }
                        ],
                        "nextLink": null
                    }
                    """),
                CreateResponse("""
                    {
                        "value": "Secret 1 Value",
                        "id": "https://aspiretests.vault.azure.net/secrets/super-secret-1/1a78b8580ee548c3be0d146aab3817e2",
                        "attributes": {
                            "enabled": true,
                            "created": 1697066435,
                            "updated": 1697066435,
                            "recoveryLevel": "Recoverable+Purgeable",
                            "recoverableDays": 90
                        }
                    }
                    """),
                CreateResponse("""
                    {
                        "value": "Secret 2 Value",
                        "id": "https://aspiretests.vault.azure.net/secrets/super-secret-2/9b8cc4d1ba7941a9b62c3168a17c039f",
                        "attributes": {
                            "enabled": true,
                            "created": 1692910062,
                            "updated": 1692910062,
                            "recoveryLevel": "Recoverable+Purgeable",
                            "recoverableDays": 90
                        }
                    }
                    """));
        });

        Assert.Equal("Secret 1 Value", builder.Configuration["super-secret-1"]);
        Assert.Equal("Secret 2 Value", builder.Configuration["super-secret-2"]);
    }

    private static MockResponse CreateResponse(string content)
    {
        var buffer = Encoding.UTF8.GetBytes(content);
        var response = new MockResponse(200)
        {
            ClientRequestId = Guid.NewGuid().ToString(),
            ContentStream = new MemoryStream(buffer),
        };

        // Add headers matching current response headers from Key Vault.
        response.AddHeader(new HttpHeader("Cache-Control", "no-cache"));
        response.AddHeader(new HttpHeader("Content-Length", buffer.Length.ToString(CultureInfo.InvariantCulture)));
        response.AddHeader(new HttpHeader("Content-Type", "application/json; charset=utf-8"));
        response.AddHeader(new HttpHeader("Date", DateTimeOffset.UtcNow.ToString("r", CultureInfo.InvariantCulture)));
        response.AddHeader(new HttpHeader("Expires", "-1"));
        response.AddHeader(new HttpHeader("Pragma", "no-cache"));
        response.AddHeader(new HttpHeader("Server", "Microsoft-IIS/10.0"));
        response.AddHeader(new HttpHeader("Strict-Transport-Security", "max-age=31536000;includeSubDomains"));
        response.AddHeader(new HttpHeader("X-AspNet-Version", "4.0.30319"));
        response.AddHeader(new HttpHeader("X-Content-Type-Options", "nosniff"));
        response.AddHeader(new HttpHeader("x-ms-keyvault-network-info", "addr=122.117.106.78;act_addr_fam=InterNetwork;"));
        response.AddHeader(new HttpHeader("x-ms-keyvault-region", "westus"));
        response.AddHeader(new HttpHeader("x-ms-keyvault-service-version", "1.1.0.875"));
        response.AddHeader(new HttpHeader("x-ms-request-id", response.ClientRequestId));
        response.AddHeader(new HttpHeader("X-Powered-By", "ASP.NET"));

        return response;
    }

    [Fact]
    public void CanAddMultipleKeyedServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>("ConnectionStrings:secrets1", ConformanceConstants.VaultUri),
            new KeyValuePair<string, string?>("ConnectionStrings:secrets2", "https://aspiretests2.vault.azure.net/"),
            new KeyValuePair<string, string?>("ConnectionStrings:secrets3", "https://aspiretests3.vault.azure.net/")
        ]);

        builder.AddAzureKeyVaultClient("secrets1");
        builder.AddKeyedAzureKeyVaultClient("secrets2");
        builder.AddKeyedAzureKeyVaultClient("secrets3");

        using var host = builder.Build();

        // Unkeyed services don't work with keyed services. See https://github.com/microsoft/aspire/issues/3890
        //var client1 = host.Services.GetRequiredService<SecretClient>();
        var client2 = host.Services.GetRequiredKeyedService<SecretClient>("secrets2");
        var client3 = host.Services.GetRequiredKeyedService<SecretClient>("secrets3");

        //Assert.NotSame(client1, client2);
        //Assert.NotSame(client1, client3);
        Assert.NotSame(client2, client3);

        //Assert.Equal(new Uri(ConformanceTests.VaultUri), client1.VaultUri);
        Assert.Equal(new Uri("https://aspiretests2.vault.azure.net/"), client2.VaultUri);
        Assert.Equal(new Uri("https://aspiretests3.vault.azure.net/"), client3.VaultUri);
    }

    [Fact]
    public void CanAddMultipleClientTypes()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        var connectionName = "keyVaultMultipleClients";

        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>($"ConnectionStrings:{connectionName}", ConformanceConstants.VaultUri)
        ]);

        builder.AddAzureKeyVaultClient(connectionName);
        builder.AddAzureKeyVaultKeyClient(connectionName);
        builder.AddAzureKeyVaultCertificateClient(connectionName);

        using var host = builder.Build();

        var secretClient = host.Services.GetRequiredService<SecretClient>();
        var keyClient = host.Services.GetRequiredService<KeyClient>();
        var certClient = host.Services.GetRequiredService<CertificateClient>();

        var vaultUri = new Uri(ConformanceConstants.VaultUri);

        Assert.Equal(vaultUri, secretClient.VaultUri);
        Assert.Equal(vaultUri, keyClient.VaultUri);
        Assert.Equal(vaultUri, certClient.VaultUri);
    }

    [Fact]
    public void CanAddMultipleKeyedClients()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        var secretClientName = "secret-client";
        var secretClientUri = "https://aspiretests1.vault.azure.net/";

        var keyClientName = "key-client";
        var keyClientUri = "https://aspiretests2.vault.azure.net/";

        var certClientName = "cert-client";
        var certClientUri = "https://aspiretests3.vault.azure.net/";

        builder.Configuration.AddInMemoryCollection([
            new KeyValuePair<string, string?>($"ConnectionStrings:{secretClientName}", secretClientUri),
            new KeyValuePair<string, string?>($"ConnectionStrings:{keyClientName}", keyClientUri),
            new KeyValuePair<string, string?>($"ConnectionStrings:{certClientName}", certClientUri)
        ]);

        builder.AddKeyedAzureKeyVaultClient(secretClientName);
        builder.AddKeyedAzureKeyVaultKeyClient(keyClientName);
        builder.AddKeyedAzureKeyVaultCertificateClient(certClientName);

        using var host = builder.Build();

        var secretClient = host.Services.GetRequiredKeyedService<SecretClient>(secretClientName);
        var keyClient = host.Services.GetRequiredKeyedService<KeyClient>(keyClientName);
        var certClient = host.Services.GetRequiredKeyedService<CertificateClient>(certClientName);

        Assert.NotEqual(secretClient.VaultUri, keyClient.VaultUri);
        Assert.NotEqual(keyClient.VaultUri, certClient.VaultUri);

        Assert.Equal(secretClient.VaultUri, new Uri(secretClientUri));
        Assert.Equal(keyClient.VaultUri, new Uri(keyClientUri));
        Assert.Equal(certClient.VaultUri, new Uri(certClientUri));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddingUnnamedKeyedSecretClientShouldThrow(bool isNull)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        var name = isNull ? null! : string.Empty;

        var action = () => builder.AddKeyedAzureKeyVaultClient(name);

        var exception = isNull
                    ? Assert.Throws<ArgumentNullException>(action)
                    : Assert.Throws<ArgumentException>(action);

        Assert.Equal(nameof(name), exception.ParamName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddingUnnamedKeyedKeyClientShouldThrow(bool isNull)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        var name = isNull ? null! : string.Empty;

        var action = () => builder.AddKeyedAzureKeyVaultKeyClient(name);

        var exception = isNull
                    ? Assert.Throws<ArgumentNullException>(action)
                    : Assert.Throws<ArgumentException>(action);

        Assert.Equal(nameof(name), exception.ParamName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddingUnnamedKeyedCertificateClientShouldThrow(bool isNull)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);

        var name = isNull ? null! : string.Empty;

        var action = () => builder.AddKeyedAzureKeyVaultCertificateClient(name);

        var exception = isNull
                    ? Assert.Throws<ArgumentNullException>(action)
                    : Assert.Throws<ArgumentException>(action);

        Assert.Equal(nameof(name), exception.ParamName);
    }
}
