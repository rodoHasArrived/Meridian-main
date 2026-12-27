using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.ProviderSdk;
using Meridian.DataIntegration.Credentials;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// A template-probe certification (Tiingo, Polygon, OpenFIGI) is published only against the
/// credential generation that was probed, so a key rotated or deleted while the vendor call is in
/// flight is never certified.
/// </summary>
[Collection("Sequential")]
public sealed class TemplateProbeCertificationTests : IDisposable
{
    private static readonly ProviderCredentialScope Owner = new("tenant-a", "tiingo-connection", "tiingo-account", "production");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-template-cert", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ProbeOfTheCurrentKey_IsVerified()
    {
        var (lifecycle, _) = await CreateAsync(onProbe: null);

        var result = await lifecycle.VerifyForCertificationAsync("tiingo");

        result.VerificationOutcome.Should().Be(ProviderVerificationOutcome.Verified);
    }

    [Fact]
    public async Task KeyRotatedWhileTheProbeIsInFlight_IsNotCertified()
    {
        FileProviderCredentialStore? vault = null;
        var (lifecycle, store) = await CreateAsync(onProbe: () => vault!.SaveScopedAsync(Key("rotated-key"), Owner));
        vault = store;

        var result = await lifecycle.VerifyForCertificationAsync("tiingo");

        result.VerificationOutcome.Should().Be(ProviderVerificationOutcome.Failed);
        result.Checks.Should().Contain(check => check.Contains("changed during verification", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeyDeletedWhileTheProbeIsInFlight_IsNotCertified()
    {
        FileProviderCredentialStore? vault = null;
        var (lifecycle, store) = await CreateAsync(onProbe: () => vault!.DeleteScopedAsync("tiingo", Owner));
        vault = store;

        var result = await lifecycle.VerifyForCertificationAsync("tiingo");

        result.VerificationOutcome.Should().Be(ProviderVerificationOutcome.Failed);
    }

    private async Task<(ProviderConnectionLifecycleService Lifecycle, FileProviderCredentialStore Store)> CreateAsync(Func<Task>? onProbe)
    {
        Directory.CreateDirectory(_root);
        var config = new ConfigStore(Path.Combine(_root, "config.json"));
        await config.SaveAsync(new Meridian.Core.Config.AppConfig(DataRoot: _root));
        await new ProviderConnectionService(config.CoreStore).UpsertForTenantAsync(
            new(Owner.ConnectionId, "tiingo", "Tiingo", ExternalAccountId: Owner.ExternalAccountId),
            Owner.TenantId,
            Owner.Environment);
        var store = new FileProviderCredentialStore(_root);
        await store.SaveScopedAsync(Key("original-key"), Owner);
        var lifecycle = new ProviderConnectionLifecycleService(store, config,
            NullLogger<ProviderConnectionLifecycleService>.Instance,
            httpClientFactory: new ProbeFactory(onProbe),
            ownershipScope: Owner);
        return (lifecycle, store);
    }

    private static ProviderCredentialSaveRequest Key(string key)
        => new("tiingo", new Dictionary<string, string?> { ["ApiKey"] = key }, "production", "operator");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class ProbeFactory(Func<Task>? onProbe) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ProbeHandler(onProbe));
    }

    private sealed class ProbeHandler(Func<Task>? onProbe) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (onProbe is not null)
                await onProbe();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new[] { new { close = 101.25m } })
            };
        }
    }
}
