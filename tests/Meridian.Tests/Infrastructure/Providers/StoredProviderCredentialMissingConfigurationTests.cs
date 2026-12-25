using System.Text.Json;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Application.Services;
using Meridian.Application.UI;
using Meridian.Core.Config;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Testing;
using Meridian.Tests.Ui;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Credential ownership lives in the configuration file. A file that does not exist means no
/// credentials; a file that exists but cannot be read must stop provider construction (ADR-023).
/// </summary>
[Collection(AlpacaCredentialEnvironmentCollection.Name)]
public sealed class StoredProviderCredentialMissingConfigurationTests : IDisposable
{
    private readonly TestArtifactDirectory _artifacts =
        TestArtifactDirectory.Create(nameof(StoredProviderCredentialMissingConfigurationTests));

    private string ConfigPath => Path.Combine(_artifacts.RootPath, "appsettings.json");

    public void Dispose() => _artifacts.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingFile_ResolvesNoCredentials_EvenWhenVaultAndEnvironmentHoldThem(bool prepare)
    {
        var resolver = await CreateResolverAsync();
        var prepared = prepare ? await resolver.PrepareAsync() : PreparedProviderCredentials.None;

        using (prepared.Activate())
        {
            var context = resolver.CreateContext(typeof(AlpacaHistoricalDataProvider),
                new Dictionary<string, string?> { ["ALPACA_KEY_ID"] = "configured-key" });

            context.IsAuthoritative.Should().BeTrue("factories must not fill the gap from another source");
            context.Get("ALPACA_KEY_ID").Should().BeNull();
            context.Get("ALPACA_SECRET_KEY").Should().BeNull();
            new ProviderFactory(new AppConfig(), resolver).CreateAlpacaSearchProvider(null).Should().BeNull();
        }
    }

    [Fact]
    public async Task FileCreatedLater_MakesTheProviderWideRecordAvailable()
    {
        var resolver = await CreateResolverAsync();
        resolver.CreateContext(typeof(AlpacaHistoricalDataProvider)).Get("ALPACA_KEY_ID").Should().BeNull();

        File.WriteAllText(ConfigPath, "{}");

        resolver.CreateContext(typeof(AlpacaHistoricalDataProvider)).Get("ALPACA_KEY_ID").Should().Be("vault-key");
    }

    [Theory]
    [InlineData("{ \"DataSource\": ")]
    [InlineData("")]
    public async Task CorruptFile_FailsClosed(string content)
    {
        File.WriteAllText(ConfigPath, content);
        var resolver = await CreateResolverAsync();

        var act = () => resolver.CreateContext(typeof(AlpacaHistoricalDataProvider));

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public async Task PresentButUnreadablePath_FailsClosed()
    {
        // A directory cannot be read as a file by any user, including root, while File.Exists
        // reports false for it, as it does for a file the process has no permission to reach.
        Directory.CreateDirectory(ConfigPath);
        var resolver = await CreateResolverAsync();

        var act = () => resolver.CreateContext(typeof(AlpacaHistoricalDataProvider));

        act.Should().Throw<UnauthorizedAccessException>();
    }

    private async Task<StoredProviderCredentialResolver> CreateResolverAsync()
    {
        var store = new FileProviderCredentialStore(Path.Combine(_artifacts.RootPath, "vault"), name => name switch
        {
            "MDC_PROVIDER_ALLOW_ENV_FALLBACK" => "true",
            "ALPACA_KEY_ID" => "environment-key",
            "ALPACA_SECRET_KEY" => "environment-secret",
            _ => null
        });
        await store.SaveAsync(new("alpaca", new Dictionary<string, string?>
        {
            ["KeyId"] = "vault-key",
            ["SecretKey"] = "vault-secret"
        }, "paper"));
        return new StoredProviderCredentialResolver(store, new EnvironmentCredentialResolver(),
            new ConfigStore(ConfigPath), new ProviderCredentialOwnershipPolicy(RequireExplicitOwnership: false));
    }
}
