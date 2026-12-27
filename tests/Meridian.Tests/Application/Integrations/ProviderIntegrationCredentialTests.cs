using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.Integrations;
using Meridian.Storage.Integrations;

namespace Meridian.Tests.Application.Integrations;

public sealed class ProviderIntegrationCredentialTests : IDisposable
{
    private const string Secret = "synthetic-secret-value";
    private const string Owner = "tenant-a";
    private const string EmptyPositions = """{"positions":[]}""";
    private readonly string _root = Directory.CreateTempSubdirectory("mdc_integration_credential_").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(ProviderIntegrationAuthTypeDto.BearerToken, "Authorization", "Bearer " + Secret)]
    [InlineData(ProviderIntegrationAuthTypeDto.ApiKey, "X-Api-Key", Secret)]
    [InlineData(ProviderIntegrationAuthTypeDto.CustomHeader, "X-Api-Key", Secret)]
    [InlineData(ProviderIntegrationAuthTypeDto.Basic, "Authorization", "Basic c3ludGhldGljLXNlY3JldC12YWx1ZQ==")]
    public async Task ConfiguredSecret_IsSent_AndNeverRetained(ProviderIntegrationAuthTypeDto type, string header, string expected)
    {
        var (request, issues) = await RunAsync(type, "https://api.example.com", 200);

        request.Headers.Should().Contain(header, expected);
        request.Path.Should().Be("/v2/positions", "the server address carries a path of its own");
        issues.Should().NotContain(issue => issue.Code == "http.status.failed");
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Should().OnlyContain(path => !File.ReadAllText(path).Contains(Secret));
    }

    [Theory]
    [InlineData(ProviderIntegrationAuthTypeDto.BearerToken, "https://elsewhere.example.com", "different address")]
    [InlineData(ProviderIntegrationAuthTypeDto.BearerToken, "https://api.example.com:8443", "different address")]
    [InlineData(ProviderIntegrationAuthTypeDto.BearerToken, null, "MERIDIAN_INTEGRATION_SECRET__ACME_KEY")]
    [InlineData(ProviderIntegrationAuthTypeDto.OAuth2, "https://api.example.com", "OAuth2")]
    public async Task SecretThatMayNotBeSent_IsWithheld_AndARefusalSaysWhy(ProviderIntegrationAuthTypeDto type, string? origin, string reason)
    {
        var (request, issues) = await RunAsync(type, origin, 401);

        request.Headers.Values.Should().NotContain(value => value.Contains(Secret));
        issues.Should().Contain(issue => issue.Code == "http.status.failed"
            && issue.SuggestedFix!.StartsWith("No credential was sent.") && issue.SuggestedFix.Contains(reason));
    }

    [Theory]
    [InlineData(401, "")]
    [InlineData(403, "<html><body>Forbidden</body></html>")]
    public async Task ARefusalWithoutAJsonBody_StillSaysWhyNoCredentialWasSent(int statusCode, string body)
    {
        var (_, issues) = await RunAsync(ProviderIntegrationAuthTypeDto.BearerToken, null, statusCode, body: body);

        issues.Should().Contain(issue => issue.Code == "http.status.failed" && issue.SuggestedFix!.StartsWith("No credential was sent."));
    }

    [Fact]
    public async Task ASuccessfulResponseThatIsNotJson_IsStillAnError()
    {
        var run = () => RunAsync(ProviderIntegrationAuthTypeDto.BearerToken, "https://api.example.com", 200, body: "<html></html>");

        await run.Should().ThrowAsync<JsonException>();
    }

    [Theory]
    [InlineData("tenant-b")]
    [InlineData(null)]
    public async Task AnotherTenantsSecret_IsWithheld_WithTheRefusalAMissingOneGets(string? caller)
    {
        var (request, issues) = await RunAsync(ProviderIntegrationAuthTypeDto.BearerToken, "https://api.example.com", 401, caller);
        var (_, missing) = await RunAsync(ProviderIntegrationAuthTypeDto.BearerToken, null, 401, caller);

        request.Headers.Values.Should().NotContain(value => value.Contains(Secret));
        var refusal = issues.Single(issue => issue.Code == "http.status.failed").SuggestedFix;
        refusal.Should().Contain("MERIDIAN_INTEGRATION_SECRET__ACME_KEY_TENANT").And.NotContain(Owner);
        refusal.Should().Be(missing.Single(issue => issue.Code == "http.status.failed").SuggestedFix,
            "a refusal must not say that another tenant uses the reference");
    }

    [Fact]
    public async Task OwningTenant_IsMatchedIgnoringCaseAndSurroundingSpaces()
    {
        var (request, _) = await RunAsync(ProviderIntegrationAuthTypeDto.BearerToken, "https://api.example.com", 200, " TENANT-A ");

        request.Headers.Should().Contain("Authorization", "Bearer " + Secret);
    }

    [Fact]
    public void EnvironmentSource_NeedsAnOriginAndATenant_AndNeverReadsEitherAsASecret()
    {
        var name = EnvironmentProviderIntegrationSecretSource.Prefix + "TEST_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        var reference = name[EnvironmentProviderIntegrationSecretSource.Prefix.Length..].Replace('_', '-').ToLowerInvariant();
        var source = new EnvironmentProviderIntegrationSecretSource();
        try
        {
            Environment.SetEnvironmentVariable(name, Secret);
            Environment.SetEnvironmentVariable(name + "_TENANT", " tenant-a ");
            source.Read(reference).Should().BeNull("a secret without an address could be sent anywhere");
            Environment.SetEnvironmentVariable(name + "_ORIGIN", "http://api.example.com");
            source.Read(reference).Should().BeNull("it may only be sent over HTTPS");
            Environment.SetEnvironmentVariable(name + "_ORIGIN", "https://api.example.com/v2");
            var secret = source.Read(reference)!;
            secret.Value.Should().Be(Secret);
            secret.AllowedOrigin.Should().Be(new Uri("https://api.example.com"));
            secret.TenantId.Should().Be("tenant-a");
            secret.ToString().Should().NotContain(Secret);
            source.Read(reference + "-origin").Should().BeNull();
            Environment.SetEnvironmentVariable(name + "_TENANT_ORIGIN", "https://api.example.com");
            Environment.SetEnvironmentVariable(name + "_TENANT_TENANT", "tenant-a");
            source.Read(reference + "-tenant").Should().BeNull();
            Environment.SetEnvironmentVariable(name + "_TENANT", null);
            source.Read(reference).Should().BeNull("a secret without a tenant would let every tenant read the data it opens");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable(name + "_ORIGIN", null);
            Environment.SetEnvironmentVariable(name + "_TENANT", null);
            Environment.SetEnvironmentVariable(name + "_TENANT_ORIGIN", null);
            Environment.SetEnvironmentVariable(name + "_TENANT_TENANT", null);
        }
    }

    private async Task<(ProviderIntegrationHttpRequest Request, IReadOnlyList<ValidationIssueDto> Issues)> RunAsync(
        ProviderIntegrationAuthTypeDto type, string? origin, int statusCode, string? caller = Owner, string body = EmptyPositions)
    {
        var template = new ProviderIntegrationTemplateCatalog().GetManifest("template-custodian-positions-v1")!;
        var endpoint = template.Endpoints.First(candidate => candidate.Capability == ProviderCapabilityKindDto.Positions) with { Path = "/positions" };
        var manifest = template with
        {
            Auth = new(type, null, [], new Dictionary<string, string> { ["baseUrl"] = "https://api.example.com/v2", ["headerName"] = "X-Api-Key" }),
            Endpoints = [endpoint]
        };
        var store = new FileProviderIntegrationManifestStore(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        IProviderIntegrationManifestStore scoped = caller is null ? store : store.ForTenant(caller);
        await scoped.SaveManifestAsync(manifest);
        var at = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        await scoped.SaveConnectionAsync(new("connection", manifest.ProviderId, manifest.ManifestId, "Synthetic", "test",
            ProviderIntegrationActivationStateDto.Draft, "acme-key", [ProviderCapabilityKindDto.Positions], "tests", at, at, null));
        var transport = new Transport(statusCode, body);
        var service = new ProviderIntegrationRestDryRunService(store, transport, null, null, new Secrets(origin));

        var result = await service.RunRestDryRunAsync(caller, new ProviderIntegrationRestDryRunRequestDto(
            "run", manifest.ManifestId, "connection", ProviderCapabilityKindDto.Positions, endpoint.EndpointKey,
            new Dictionary<string, string>(), new Dictionary<string, string>(), "tests", at, 1));

        return (transport.Request!, result.Issues);
    }

    private sealed class Secrets(string? origin) : IProviderIntegrationSecretSource
    {
        public ProviderIntegrationSecret? Read(string secretReference)
            => secretReference == "acme-key" && origin is not null ? new(Secret, new Uri(origin), Owner) : null;
        public string Describe(string secretReference) => new EnvironmentProviderIntegrationSecretSource().Describe(secretReference);
    }

    private sealed class Transport(int statusCode, string body) : IProviderIntegrationHttpTransport
    {
        public ProviderIntegrationHttpRequest? Request { get; private set; }

        public Task<ProviderIntegrationHttpResponse> SendAsync(ProviderIntegrationHttpRequest request, CancellationToken ct = default)
        {
            Request = request;
            return Task.FromResult(new ProviderIntegrationHttpResponse(statusCode, new Dictionary<string, string>(), body));
        }
    }
}
