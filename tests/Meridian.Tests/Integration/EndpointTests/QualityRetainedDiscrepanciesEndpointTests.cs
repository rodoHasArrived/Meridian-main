using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Identity.Auth;
using Meridian.Contracts.DataQuality;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// <c>GET /api/quality/comparison/retained/{symbol}</c>: the persisted discrepancies and the coverage the
/// agreement ribbon draws "not covered" hours from, as the browser receives them.
/// </summary>
public sealed class QualityRetainedDiscrepanciesEndpointTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T15:30:00Z");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "retained-endpoint", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static string Route(string symbol, string date) =>
        UiApiRoutes.WithParam(UiApiRoutes.QualityComparisonRetained, "symbol", symbol) + "?date=" + date;

    [Fact]
    public async Task RetainedDay_ReturnsRecordsWithReceiptTime_AndCoverage()
    {
        var clock = new ManualClock(Now);
        using var comparison = new CrossProviderComparisonService();
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0 }, clock);
        store.Attach(comparison);
        clock.UtcNow = Now.AddMinutes(5);
        store.Record(Discrepancy("SPY", Now.AddMinutes(-3), 1.5m));
        clock.UtcNow = Now.AddMinutes(6);
        store.Record(Discrepancy("QQQ", Now, 2m));
        clock.UtcNow = Now.AddMinutes(10);
        await store.FlushAsync();
        await using var app = await CreateHostAsync(store, UserPermission.ViewHistoricalData);
        using var client = app.GetTestClient();

        var response = await client.GetAsync(Route("spy", "2026-12-01"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        root.GetProperty("symbol").GetString().Should().Be("SPY");
        root.GetProperty("utcDate").GetString().Should().Be("2026-12-01");
        root.GetProperty("retentionEnabled").GetBoolean().Should().BeTrue();
        root.GetProperty("truncated").GetBoolean().Should().BeFalse();
        var record = root.GetProperty("records").EnumerateArray().Should().ContainSingle().Subject;
        record.GetProperty("observedAt").GetDateTimeOffset().Should().Be(Now.AddMinutes(-3));
        record.GetProperty("recordedAt").GetDateTimeOffset().Should().Be(Now.AddMinutes(5));

        var coverage = root.GetProperty("coverage");
        coverage.GetProperty("known").GetBoolean().Should().BeTrue();
        coverage.GetProperty("firstCoveredAt").GetDateTimeOffset().Should().Be(Now);
        coverage.GetProperty("lastCoveredAt").GetDateTimeOffset().Should().Be(Now.AddMinutes(10));
        coverage.GetProperty("intervals").GetArrayLength().Should().Be(1);
        coverage.GetProperty("droppedCount").GetInt64().Should().Be(0);
        coverage.GetProperty("dayCapReached").GetBoolean().Should().BeFalse();
        store.Detach(comparison);
    }

    [Fact]
    public async Task DayTheStoreNeverCovered_ReportsUnknownCoverage_AndAnEmptyDay()
    {
        await using var store = new JsonlProviderDiscrepancyStore(_root, clock: new ManualClock(Now));
        await using var app = await CreateHostAsync(store, UserPermission.ViewDiagnostics);
        using var client = app.GetTestClient();

        var response = await client.GetAsync(Route("SPY", "2026-11-30"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("records").GetArrayLength().Should().Be(0);
        var coverage = json.RootElement.GetProperty("coverage");
        coverage.GetProperty("known").GetBoolean().Should().BeFalse();
        coverage.GetProperty("intervals").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task HostWithoutAStore_SaysRetentionIsOff_WithoutCoverage()
    {
        await using var app = await CreateHostAsync(store: null, UserPermission.ViewHistoricalData);
        using var client = app.GetTestClient();

        var response = await client.GetAsync(Route("SPY", "2026-12-01"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("retentionEnabled").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("records").GetArrayLength().Should().Be(0);
        // The quality context omits nulls; the browser reads an absent coverage as "not reported".
        if (json.RootElement.TryGetProperty("coverage", out var coverage))
            coverage.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task MalformedDate_IsRejected_AndMissingPermission_IsForbidden()
    {
        await using var store = new JsonlProviderDiscrepancyStore(_root, clock: new ManualClock(Now));
        await using (var app = await CreateHostAsync(store, UserPermission.ViewHistoricalData))
        {
            using var client = app.GetTestClient();
            (await client.GetAsync(Route("SPY", "12-01-2026"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        await using (var app = await CreateHostAsync(store, UserPermission.None))
        {
            using var client = app.GetTestClient();
            (await client.GetAsync(Route("SPY", "2026-12-01"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    private static ProviderDiscrepancyRecord Discrepancy(string symbol, DateTimeOffset observedAt, decimal percent) =>
        new(symbol, "Trade", "Price", "PriceDifference", "alpaca", "polygon", "100.0000", "101.0000", percent, 0.5,
            null, false, "High", observedAt);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static async Task<WebApplication> CreateHostAsync(JsonlProviderDiscrepancyStore? store, UserPermission permission)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new DataQualityMonitoringService(new DataQualityMonitoringConfig()));
        if (store is not null)
            builder.Services.AddSingleton(store);

        var app = builder.Build();
        // Composed without the session middleware: stamp the permission snapshot the filter reads.
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            await next();
        });
        app.MapDataQualityEndpoints(app.Services.GetRequiredService<DataQualityMonitoringService>());
        await app.StartAsync();
        return app;
    }
}
