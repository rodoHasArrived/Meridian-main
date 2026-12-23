using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api.Quality;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Identity.Auth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// Integration tests for negative-path and edge-case behaviour across
/// health, status, config, backfill, and provider endpoints.
/// Part of B2 (tranche 1): increase endpoint integration coverage with
/// negative-path behaviour verification.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NegativePathEndpointTests : IDisposable, IClassFixture<EndpointTestFixture>
{
    private readonly HttpClient _client;
    private readonly HttpClient _backfillClient;
    private readonly HttpClient _providerClient;
    // SEC-001: configuration routes now require ViewConfig/ModifyConfig. Config-specific negative
    // paths use an authorized client so the handler (not the authorization gate) produces the
    // asserted 400/200 responses.
    private readonly HttpClient _configClient;
    // W9-GOV-008: the health and diagnostics reads now declare ViewDiagnostics -- /api/health/storage
    // returns the absolute storage root path, so the family is not an open read. These negative paths
    // assert payload shape, so they use an authorized client rather than being reduced to a 401 check.
    private readonly HttpClient _healthClient;
    private readonly HttpClient _analyticsClient;
    private readonly IServiceProvider _services;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public NegativePathEndpointTests(EndpointTestFixture fixture)
    {
        _client = fixture.CreateNoRedirectClient();
        _backfillClient = fixture.CreatePermittedClient(
            UserPermission.ViewHistoricalData,
            UserPermission.TriggerBackfill);
        _providerClient = fixture.CreatePermittedClient(UserPermission.ManageProviders);
        _configClient = fixture.CreatePermittedClient(UserPermission.ViewConfig, UserPermission.ModifyConfig);
        _healthClient = fixture.CreateSessionClient(UserPermission.ViewDiagnostics);
        _analyticsClient = fixture.CreatePermittedClient(UserPermission.ViewAnalytics);
        _services = fixture.Services;
    }

    public void Dispose()
    {
        _client.Dispose();
        _backfillClient.Dispose();
        _providerClient.Dispose();
        _configClient.Dispose();
        _healthClient.Dispose();
        _analyticsClient.Dispose();
    }

    // ================================================================
    // Health / Status negative paths
    // ================================================================

    #region Health & Status Endpoints

    [Fact]
    public async Task NonExistentRoute_ReturnsNotFound()
    {
        var response = await _client.GetAsync("/api/does-not-exist");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task HealthDetailed_ReturnsExpectedStatusCodes()
    {
        var response = await _healthClient.GetAsync("/api/health/detailed");
        // Should return 200, 503, or 501 depending on service availability
        response.StatusCode.Should().BeOneOf(
            HttpStatusCode.OK,
            HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.NotImplemented);
    }

    [Fact]
    public async Task HealthSummary_ReturnsJsonWithRequiredFields()
    {
        var response = await _healthClient.GetAsync("/api/health/summary");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        var json = await DeserializeAsync(response);
        json.Should().ContainKey("status");
        json.Should().ContainKey("timestamp");
        json.Should().ContainKey("storageHealthy");
        json.Should().ContainKey("pipelineActive");
    }

    [Fact]
    public async Task HealthProviders_ReturnsJsonWithProvidersArray()
    {
        var response = await _healthClient.GetAsync("/api/health/providers");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        var json = await DeserializeAsync(response);
        json.Should().ContainKey("providers");
    }

    [Fact]
    public async Task HealthProviderDiagnostics_NonExistentProvider_ReturnsNotFound()
    {
        var response = await _healthClient.GetAsync("/api/health/providers/nonexistent-provider-xyz");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task HealthStorage_ReturnsJsonWithExpectedFields()
    {
        var response = await _healthClient.GetAsync("/api/health/storage");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await DeserializeAsync(response);
        json.Should().ContainKey("rootPath");
        json.Should().ContainKey("exists");
        json.Should().ContainKey("totalBytes");
        json.Should().ContainKey("fileCount");
        json.Should().ContainKey("usageAsOf");
        json.Should().ContainKey("namingConvention");
        json.Should().ContainKey("compressionEnabled");
        json.Should().ContainKey("diskTotalBytes");
        json.Should().ContainKey("diskAvailableBytes");
        json.Should().ContainKey("diskUsedPercent");
        json.Should().ContainKey("timestamp");
    }

    [Fact]
    public async Task HealthStorage_DeserializesIntoTheSharedDesktopContract()
    {
        var response = await _healthClient.GetAsync("/api/health/storage");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();

        // The desktop client reads this route with DesktopJsonOptions.Api into the shared contract;
        // every field the endpoint writes must land on it, not on a look-alike shape.
        var contract = JsonSerializer.Deserialize<Meridian.Contracts.Api.StorageHealthResponse>(
            body, Meridian.Ui.Services.DesktopJsonOptions.Api);
        using var raw = JsonDocument.Parse(body);
        var root = raw.RootElement;

        contract.Should().NotBeNull();
        contract!.RootPath.Should().Be(root.GetProperty("rootPath").GetString());
        contract.Exists.Should().Be(root.GetProperty("exists").GetBoolean());
        contract.TotalBytes.Should().Be(root.GetProperty("totalBytes").GetInt64());
        contract.FileCount.Should().Be(root.GetProperty("fileCount").GetInt32());
        contract.NamingConvention.Should().Be(root.GetProperty("namingConvention").GetString());
        contract.Timestamp.Should().NotBe(default);
    }

    [Fact]
    public async Task HealthEvents_ReturnsAListOfAlerts()
    {
        var response = await _healthClient.GetAsync("/api/health/events?limit=5");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.ValueKind.Should().Be(JsonValueKind.Array, "the desktop health page reads a list of events");
    }

    [Fact]
    public async Task HealthObjectives_ReportsUptimeAsNotMeasuredRatherThanHealthy()
    {
        var response = await _healthClient.GetAsync("/api/health/objectives");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var uptime = body.RootElement.GetProperty("objectives").EnumerateArray()
            .Single(objective => objective.GetProperty("id").GetString() == "SLO-AV-001");
        uptime.GetProperty("state").GetString().Should().Be("not-measured");
        uptime.GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Status_ReturnsJsonWithMetricsBlock()
    {
        var response = await _healthClient.GetAsync("/api/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await DeserializeAsync(response);
        json.Should().ContainKey("uptime");
        json.Should().ContainKey("metrics");
    }

    [Fact]
    public async Task Errors_WithZeroCount_ReturnsOk()
    {
        var response = await _healthClient.GetAsync("/api/errors?count=0");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Errors_WithNegativeCount_ReturnsOk()
    {
        // Negative count parameter is tolerated; handler clamps to reasonable value
        var response = await _healthClient.GetAsync("/api/errors?count=-1");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Errors_WithNonNumericCount_ReturnsBadRequest()
    {
        var response = await _healthClient.GetAsync("/api/errors?count=abc");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Connections_ReturnsJsonWithExpectedShape()
    {
        var response = await _healthClient.GetAsync("/api/connections");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    public async Task ProviderLatency_ReturnsJsonResponse()
    {
        var response = await _providerClient.GetAsync("/api/providers/latency");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    #endregion

    // ================================================================
    // Configuration negative paths
    // ================================================================

    #region Config Negative Paths

    [Fact]
    public async Task UpdateDataSource_WithEmptyBody_ReturnsBadRequest()
    {
        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _configClient.PostAsync("/api/config/datasource", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdateDataSource_WithNullValue_ReturnsBadRequest()
    {
        var payload = new { DataSource = (string?)null };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _configClient.PostAsync("/api/config/datasource", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddSymbol_WithNullBody_ReturnsBadRequest()
    {
        var content = new StringContent("null", Encoding.UTF8, "application/json");
        var response = await _configClient.PostAsync("/api/config/symbols", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AddSymbol_WithWhitespaceSymbol_ReturnsBadRequest()
    {
        var payload = new { Symbol = "   ", SubscribeTrades = true };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _configClient.PostAsync("/api/config/symbols", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeleteSymbol_NonExistentSymbol_ReturnsOk()
    {
        // Deleting a non-existent symbol is idempotent — returns OK
        var response = await _configClient.DeleteAsync("/api/config/symbols/NONEXISTENT_SYMBOL_ZZZ");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AddSymbol_WithUnderscore_ReturnsBadRequestAndPreservesConfiguration()
    {
        var beforeResponse = await _configClient.GetAsync("/api/config");
        beforeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await DeserializeAsync(beforeResponse);
        var payload = new { Symbol = "TEST_NEG_PATH", SubscribeTrades = false };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        var response = await _configClient.PostAsync("/api/config/symbols", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var afterResponse = await _configClient.GetAsync("/api/config");
        afterResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await DeserializeAsync(afterResponse);
        after["symbols"].GetRawText().Should().Be(before["symbols"].GetRawText(),
            "a rejected symbol must not change the saved subscription list");
    }

    [Fact]
    public async Task GetConfig_ReturnsConsistentDataAfterModification()
    {
        // Add a symbol, retrieve config, verify presence
        var payload = new { Symbol = "TEST-NEG-PATH", SubscribeTrades = false, SubscribeDepth = false, DepthLevels = 5, SecurityType = "STK", Exchange = "SMART", Currency = "USD" };
        var addContent = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var addResponse = await _configClient.PostAsync("/api/config/symbols", addContent);
        addResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var configResponse = await _configClient.GetAsync("/api/config");
        configResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await DeserializeAsync(configResponse);
        var symbols = json["symbols"].EnumerateArray()
            .Select(s => s.GetProperty("symbol").GetString())
            .ToList();
        symbols.Should().Contain("TEST-NEG-PATH");

        // Clean up
        await _configClient.DeleteAsync("/api/config/symbols/TEST-NEG-PATH");
    }

    [Fact]
    public async Task UpdateStorage_WithPathTraversal_ReturnsBadRequest()
    {
        var payload = new { DataRoot = "../../../etc", NamingConvention = "BySymbol", DatePartition = "Daily", IncludeProvider = false, Compress = false };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _configClient.PostAsync("/api/config/storage", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    // ================================================================
    // Backfill negative paths
    // ================================================================

    #region Backfill Negative Paths

    [Fact]
    public async Task RunBackfill_WithEmptySymbols_ReturnsBadRequest()
    {
        var payload = new { Provider = "stooq", Symbols = Array.Empty<string>() };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/backfill/run", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RunBackfill_WithInvalidSymbolFormat_ReturnsBadRequest()
    {
        var payload = new { Provider = "stooq", Symbols = new[] { "INVALID SYMBOL WITH SPACES!!!" } };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/backfill/run", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RunBackfill_WithReversedDateRange_ReturnsBadRequest()
    {
        var payload = new { Provider = "stooq", Symbols = new[] { "SPY" }, From = "2024-12-31", To = "2024-01-01" };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/backfill/run", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RunBackfill_WithTooManySymbols_ReturnsBadRequest()
    {
        var symbols = Enumerable.Range(1, 101).Select(i => $"SYM{i}").ToArray();
        var payload = new { Provider = "stooq", Symbols = symbols };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/backfill/run", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task PreviewBackfill_WithEmptySymbols_ReturnsBadRequest()
    {
        var payload = new { Provider = "stooq", Symbols = Array.Empty<string>() };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/backfill/run/preview", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BackfillStatus_WhenNoBackfillRun_ReturnsNotFound()
    {
        // No backfill has been run in test fixture — expect 404
        var response = await _backfillClient.GetAsync("/api/backfill/status");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task BackfillProviders_ReturnsJsonArray()
    {
        var response = await _backfillClient.GetAsync("/api/backfill/providers");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    public async Task BackfillProgress_WhenNoActiveBackfill_ReturnsTypedEmptySnapshot()
    {
        var response = await _backfillClient.GetAsync("/api/backfill/progress");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await DeserializeAsync(response);
        json.Should().ContainKey("lastRun");
        json["lastRun"].ValueKind.Should().Be(JsonValueKind.Null);
        json.Should().ContainKey("isActive");
        json["isActive"].GetBoolean().Should().BeFalse();
        json.Should().ContainKey("providerProgress");
        json["providerProgress"].GetProperty("totalSymbols").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task BackfillGapFill_WithEmptySymbols_ReturnsBadRequest()
    {
        var payload = new { Symbols = Array.Empty<string>() };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/backfill/gap-fill", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AnalyticsGaps_Post_IsNotAllowed()
    {
        // Gap analysis is a read: the route answers GET only. Desktop and browser clients must not POST.
        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _analyticsClient.PostAsync("/api/analytics/gaps", content);
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task AnalyticsGaps_Get_ReturnsSharedContractFilteredBySymbol()
    {
        var quality = _services.GetService<DataQualityMonitoringService>();
        quality.Should().NotBeNull("the endpoint host registers data-quality monitoring");

        // Unique symbols so other tests sharing this host cannot affect the counts.
        var symbol = $"GAPT{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var otherSymbol = $"GAPO{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var (sym, eventType) in new[] { (symbol, "Trade"), (symbol, "HistoricalBar"), (otherSymbol, "Trade") })
        {
            quality!.GapAnalyzer.RecordEvent(sym, eventType, start);
            quality.GapAnalyzer.RecordEvent(sym, eventType, start.AddMinutes(45));
        }

        var response = await _analyticsClient.GetAsync($"/api/analytics/gaps?symbol={symbol.ToLowerInvariant()}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize<AnalyticsGapsResponse>(raw, JsonOptions);
        body.Should().NotBeNull();
        body!.MonitoringAvailable.Should().BeTrue();
        body.Symbol.Should().Be(symbol);
        body.Gaps.Should().HaveCount(2).And.OnlyContain(g => g.Symbol == symbol);
        body.TotalGaps.Should().Be(2);
        body.TotalGapDuration.Should().Be(TimeSpan.FromMinutes(90));
        body.Gaps.Should().ContainSingle(g => g.EventType == "HistoricalBar")
            .Which.IsBarBackfillRepairable.Should().BeTrue();
        body.Gaps.Should().ContainSingle(g => g.EventType == "Trade")
            .Which.IsBarBackfillRepairable.Should().BeFalse("the daily-bar repair never refills trades");
        body.Gaps.Should().OnlyContain(g => g.GapEnd - g.GapStart == TimeSpan.FromMinutes(45));
        body.SymbolSummaries.Should().ContainSingle()
            .Which.Should().Be(new AnalyticsGapSymbolSummary(symbol, 2, TimeSpan.FromMinutes(90)));

        // The wire names are the contract's camelCase names.
        var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(raw, JsonOptions)!;
        json.Should().ContainKeys("analysisTime", "symbol", "monitoringAvailable", "totalGaps", "totalGapDuration", "gaps", "symbolSummaries");
    }

    [Fact]
    public async Task AnalyticsGapsRepair_WithNoSymbols_ReturnsBadRequestInsteadOfQueued()
    {
        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/analytics/gaps/repair", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("queued");
    }

    [Fact]
    public async Task AnalyticsGapsRepair_WithInvertedWindow_ReturnsBadRequest()
    {
        var payload = new { Symbols = new[] { "SPY" }, From = "2026-02-01", To = "2026-01-01" };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _backfillClient.PostAsync("/api/analytics/gaps/repair", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BackfillScheduleById_NonExistent_ReturnsNotFound()
    {
        var response = await _backfillClient.GetAsync("/api/backfill/schedules/nonexistent-schedule-id-xyz");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteBackfillSchedule_NonExistent_ReturnsNotFoundOr503()
    {
        var response = await _backfillClient.DeleteAsync("/api/backfill/schedules/nonexistent-schedule-id-xyz");
        // 404 if schedule manager available but ID not found; 503 if manager unavailable
        response.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.ServiceUnavailable);
    }

    #endregion

    // ================================================================
    // Provider negative paths
    // ================================================================

    #region Provider Negative Paths

    [Fact]
    public async Task GetProviderMetricsById_NonExistent_ReturnsNotFound()
    {
        var response = await _providerClient.GetAsync("/api/providers/metrics/nonexistent-provider-id");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetProviderCatalogById_NonExistent_ReturnsNotFound()
    {
        var response = await _providerClient.GetAsync("/api/providers/catalog/nonexistent-provider-id");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ToggleDataSource_NonExistent_ReturnsNotFound()
    {
        var payload = new { Enabled = true };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _providerClient.PostAsync("/api/config/data-sources/nonexistent-id/toggle", content);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UpsertDataSource_WithEmptyName_ReturnsBadRequest()
    {
        var payload = new { Name = "", Provider = "Alpaca", Enabled = true, Type = "RealTime", Priority = 10 };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _providerClient.PostAsync("/api/config/data-sources", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SwitchProvider_WithEmptyName_ReturnsBadRequest()
    {
        var payload = new { ProviderName = "", SaveAsDefault = false };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _providerClient.PostAsync("/api/providers/switch", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SwitchProvider_WithInvalidName_ReturnsBadRequest()
    {
        var payload = new { ProviderName = "NotARealProvider", SaveAsDefault = false };
        var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await _providerClient.PostAsync("/api/providers/switch", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GetProviderByName_NonExistent_ReturnsNotFound()
    {
        var response = await _providerClient.GetAsync("/api/providers/nonexistent-provider-xyz");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetProviderComparison_ReturnsJsonWithProviders()
    {
        var response = await _providerClient.GetAsync("/api/providers/comparison");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await DeserializeAsync(response);
        json.Should().ContainKey("providers");
        json.Should().ContainKey("totalProviders");
    }

    [Fact]
    public async Task GetProviderStatus_ReturnsJsonArray()
    {
        var response = await _providerClient.GetAsync("/api/providers/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    public async Task GetProviderCatalog_WithTypeFilter_ReturnsOk()
    {
        var response = await _providerClient.GetAsync("/api/providers/catalog?type=streaming");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetProviderCatalog_WithInvalidTypeFilter_ReturnsOk()
    {
        // Invalid type filter falls through to default (all providers)
        var response = await _providerClient.GetAsync("/api/providers/catalog?type=invalidtype");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    #endregion

    // ================================================================
    // Cross-cutting negative paths
    // ================================================================

    #region Cross-Cutting

    [Theory]
    [InlineData("/api/health")]
    [InlineData("/api/status")]
    [InlineData("/api/errors")]
    [InlineData("/api/backpressure")]
    [InlineData("/api/connections")]
    public async Task GetEndpoint_ReturnsJsonContentType(string endpoint)
    {
        // Every route in this sweep but /api/health now declares the operational permissions, so the
        // content-type contract is exercised through a permitted client. /api/health is an open read
        // and passes on either client.
        var response = await _healthClient.GetAsync(endpoint);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    // The health family carries the same content-type contract but declares ViewDiagnostics, so it is
    // exercised through the permitted client rather than dropped from the sweep. /api/health itself
    // stays above: it is the liveness alias and declares an open read.
    [Theory]
    [InlineData("/api/health/summary")]
    [InlineData("/api/health/providers")]
    [InlineData("/api/health/storage")]
    [InlineData("/api/health/events")]
    [InlineData("/api/health/objectives")]
    public async Task GetHealthEndpoint_ReturnsJsonContentType(string endpoint)
    {
        var response = await _healthClient.GetAsync(endpoint);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    // The provider reads carry the same content-type contract but require a platform permission,
    // so they are exercised through the permitted client rather than dropped from the sweep.
    [Theory]
    [InlineData("/api/providers/latency")]
    [InlineData("/api/providers/status")]
    [InlineData("/api/providers/comparison")]
    public async Task GetProviderEndpoint_ReturnsJsonContentType(string endpoint)
    {
        var response = await _providerClient.GetAsync(endpoint);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Theory]
    [InlineData("/api/config")]
    [InlineData("/api/config/derivatives")]
    [InlineData("/api/config/data-sources")]
    public async Task ConfigGetEndpoints_ReturnJson(string endpoint)
    {
        var response = await _configClient.GetAsync(endpoint);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    public async Task PostToGetOnlyEndpoint_ReturnsMethodNotAllowed()
    {
        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await _healthClient.PostAsync("/api/status", content);
        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    #endregion

    private static async Task<Dictionary<string, JsonElement>> DeserializeAsync(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(content, JsonOptions)!;
    }
}
