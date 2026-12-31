using FluentAssertions;
using Meridian.Ui.Services;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Meridian.Ui.Tests.Services;

public sealed class SetupWizardServiceTests
{
    [Theory]
    [InlineData("apiKey", """{"status":"OK","results":{"ticker":"AAPL"}}""", true)]
    [InlineData("ApiKey", """{"status":"OK","results":{"ticker":"AAPL"}}""", true)]
    [InlineData("apiKey", """{"status":"OK","results":{"ticker":"SPY"}}""", false)]
    [InlineData("apiKey", """{"status":"response-secret"}""", false)]
    [InlineData("apiKey", "{}", false)]
    [InlineData("apiKey", null, false)]
    public async Task PolygonSetupRequiresReferenceEvidenceAndKeepsTheKeyInAHeader(
        string field, string? body, bool success)
    {
        using var handler = new ReferenceHandler(body);
        using var client = new HttpClient(handler);
        var result = await SetupWizardService.TestPolygonAsync(client, new() { [field] = "fixture" }, default);
        handler.Calls.Should().Be(1);
        result.Success.Should().Be(success);
        JsonSerializer.Serialize(result).Should().NotContain("response-secret").And.NotContain("fixture");
        if (success)
            result.StatusMessage.Should().ContainEquivalentOf("reference").And.Contain("Streaming access remains unverified");
    }

    [Fact]
    public async Task ConflictingKeysStopTheProbeBeforeSendingARequest()
    {
        using var handler = new ReferenceHandler(null);
        using var client = new HttpClient(handler);
        var result = await SetupWizardService.TestPolygonAsync(client, new() { ["apiKey"] = "one", ["ApiKey"] = "two" }, default);
        result.Success.Should().BeFalse();
        handler.Calls.Should().Be(0);
    }

    private sealed class ReferenceHandler(string? body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.AbsoluteUri.Should().Be("https://api.polygon.io/v3/reference/tickers/AAPL");
            request.Headers.Authorization!.ToString().Should().Be("Bearer fixture");
            Calls++;
            if (body is null)
                throw new HttpRequestException("response-secret");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData("Alpaca", "alpaca", "KeyId", "keyId")]
    [InlineData("Polygon", "polygon", "ApiKey", "apiKey")]
    [InlineData("Tiingo", "tiingo", "ApiKey", "token")]
    [InlineData("Finnhub", "finnhub", "ApiKey", "apiKey")]
    [InlineData("Alpha Vantage", "alphavantage", "ApiKey", "apiKey")]
    public async Task SaveCredentials_UsesAuthenticatedApiAndPreservesEnvironment(string provider, string canonical, string field, string inputName)
    {
        using var handler = new CredentialHandler(HttpStatusCode.OK);
        using var api = new ApiClientService(new CredentialClientFactory(handler));
        var service = new SetupWizardService(apiClient: api);
        var names = new[] { "ALPACA__KEYID", "ALPACA__SECRETKEY", "POLYGON__APIKEY", "TIINGO__TOKEN", "FINNHUB__APIKEY", "ALPHAVANTAGE__APIKEY" };
        var before = names.ToDictionary(n => n, n => Environment.GetEnvironmentVariable(n));
        var userBefore = OperatingSystem.IsWindows() ? names.ToDictionary(n => n, n => Environment.GetEnvironmentVariable(n, EnvironmentVariableTarget.User)) : null;
        await service.SaveCredentialsAsync(provider, new Dictionary<string, string>
        {
            [inputName] = "retained-vault-secret",
            ["secretKey"] = "retained-vault-secondary",
            ["useSandbox"] = "true"
        }, connectionId: "connection /A&connectionId=B");
        handler.Method.Should().Be(HttpMethod.Put);
        handler.Url.Should().Contain($"/api/providers/{canonical}/credentials?connectionId=connection%20%2FA%26connectionId%3DB");
        using var body = JsonDocument.Parse(handler.Body!);
        body.RootElement.GetProperty("credentials").GetProperty(field).GetString().Should().Be("retained-vault-secret");
        if (canonical == "alpaca")
            body.RootElement.GetProperty("environment").GetString().Should().Be("paper");
        foreach (var name in names)
        {
            (Environment.GetEnvironmentVariable(name) == before[name]).Should().BeTrue("the wizard must not persist secrets in process environment");
            if (userBefore is not null)
                (Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) == userBefore[name]).Should().BeTrue("the wizard must not persist secrets in user environment");
        }
    }

    [Fact]
    public async Task SaveCredentials_RefusedApiDoesNotReportSuccessOrEchoResponseSecrets()
    {
        using var handler = new CredentialHandler(HttpStatusCode.Forbidden);
        using var api = new ApiClientService(new CredentialClientFactory(handler));
        var service = new SetupWizardService(apiClient: api);
        var save = () => service.SaveCredentialsAsync("Polygon", new Dictionary<string, string> { ["apiKey"] = "request-secret" });
        var error = (await save.Should().ThrowAsync<InvalidOperationException>()).Which;
        error.ToString().Should().NotContain("response-secret").And.NotContain("request-secret");
    }

    private sealed class CredentialClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    [Theory]
    [InlineData("{\"providerId\":\"finnhub\",\"credentialState\":3}")]
    [InlineData("{\"providerId\":\"polygon\",\"credentialState\":5}")]
    [InlineData("{\"providerId\":\"polygon\",\"credentialState\":2}")]
    [InlineData("{\"providerId\":\"polygon\",\"credentialState\":0}")]
    [InlineData("{\"providerId\":\"polygon\"}")]
    [InlineData("{\"credentialState\":3}")]
    public async Task SaveCredentials_RequiresAMatchingConfiguredAcknowledgement(string acknowledgement)
    {
        using var handler = new CredentialHandler(HttpStatusCode.OK, acknowledgement);
        using var api = new ApiClientService(new CredentialClientFactory(handler));
        var service = new SetupWizardService(apiClient: api);

        var save = () => service.SaveCredentialsAsync("Polygon", new Dictionary<string, string> { ["apiKey"] = "request-secret" });

        var error = (await save.Should().ThrowAsync<InvalidOperationException>()).Which;
        error.ToString().Should().NotContain("request-secret");
    }

    private sealed class CredentialHandler(HttpStatusCode status, string? okBody = null) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Url { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Method = request.Method;
            Url = request.RequestUri!.AbsoluteUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            // By default the service acknowledges the requested provider's canonical ID.
            var requested = request.RequestUri.AbsolutePath.Split('/')[3];
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(
                status == HttpStatusCode.OK ? okBody ?? $"{{\"providerId\":\"{requested}\",\"credentialState\":3}}" : "response-secret", Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public void GetSetupPresets_UsesStrategyLabelForRetainedResearcherPreset()
    {
        var service = new SetupWizardService();

        var preset = service.GetSetupPresets()
            .Should()
            .ContainSingle(candidate => candidate.Id == "researcher")
            .Subject;

        preset.Name.Should().Be("Strategy Analyst");
        preset.Name.Should().NotContain("Research");
        preset.Description.Should().Contain("strategy-data");
    }
}
