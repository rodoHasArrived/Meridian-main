using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meridian.Identity.Auth;
using Meridian.Platform.Monitoring;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Tests.Integration.EndpointTests;

/// <summary>
/// Locks the response fields the workstation's Paused connections list reads.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CircuitBreakerDashboardEndpointTests : IDisposable, IClassFixture<EndpointTestFixture>
{
    private readonly EndpointTestFixture _fixture;
    private readonly HttpClient _client;

    public CircuitBreakerDashboardEndpointTests(EndpointTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreatePermittedClient(UserPermission.ViewDiagnostics);
    }

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task Dashboard_ReportsTimeLeftOnlyWhileThePauseIsInForce()
    {
        var status = _fixture.Services.GetRequiredService<CircuitBreakerStatusService>();
        status.RecordStateTransition("active-pause", CircuitBreakerState.Open, "BadGateway", breakDuration: TimeSpan.FromHours(1));
        status.RecordStateTransition("ended-pause", CircuitBreakerState.Open, breakDuration: TimeSpan.Zero);

        var response = await _client.GetAsync("/api/resilience/circuit-breakers");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("overallHealth").GetString().Should().Be("Red");
        json.RootElement.GetProperty("timestamp").ValueKind.Should().Be(JsonValueKind.String);
        var breakers = json.RootElement.GetProperty("breakers").EnumerateArray()
            .ToDictionary(breaker => breaker.GetProperty("name").GetString()!);

        var active = breakers["active-pause"];
        active.GetProperty("state").GetString().Should().Be("Open");
        active.GetProperty("tripCount").GetInt32().Should().Be(1);
        active.GetProperty("lastError").GetString().Should().Be("BadGateway");
        active.GetProperty("lastStateChange").ValueKind.Should().Be(JsonValueKind.String);
        active.GetProperty("cooldownRemaining").GetString().Should().MatchRegex(@"^\d{2}:\d{2}:\d{2}(\.\d+)?$");

        var ended = breakers["ended-pause"];
        ended.GetProperty("state").GetString().Should().Be("Open");
        if (ended.TryGetProperty("cooldownRemaining", out var remaining))
        {
            remaining.ValueKind.Should().Be(JsonValueKind.Null);
        }
    }
}
