using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Platform.Scheduling;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// A thinly traded preferred share can go many minutes without a quote. The freshness monitor
/// must judge it against its configured liquidity profile, and only during the exchange's real
/// regular session (daylight saving, holidays and early closes included).
/// </summary>
public sealed class DataFreshnessSlaMonitorSessionAndLiquidityTests
{
    private static SlaConfig Config(bool skipOutsideMarketHours = false) => new()
    {
        DefaultFreshnessThresholdSeconds = 10,
        CheckIntervalSeconds = 3600,
        SkipOutsideMarketHours = skipOutsideMarketHours,
        AlertCooldownSeconds = 0
    };

    [Fact]
    public void SynchronizeSymbols_AppliesLiquidityProfileThreshold()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(Config(), clock);

        monitor.SynchronizeSymbols(
            ["SPY", "ZRT-PD"],
            new Dictionary<string, LiquidityProfile>(StringComparer.OrdinalIgnoreCase) { ["zrt-pd"] = LiquidityProfile.Minimal });
        monitor.RecordEvent("SPY");
        monitor.RecordEvent("ZRT-PD");
        clock.Advance(TimeSpan.FromMinutes(5));

        monitor.GetSymbolStatus("ZRT-PD")!.ThresholdSeconds.Should().Be(3600);
        monitor.GetSymbolStatus("ZRT-PD")!.State.Should().Be(SlaState.Healthy, "five quiet minutes is normal for a minimal-liquidity preferred");
        monitor.GetSymbolStatus("SPY")!.ThresholdSeconds.Should().Be(10, "a symbol without a profile keeps the default");
        monitor.GetSymbolStatus("SPY")!.State.Should().Be(SlaState.Violation);
    }

    [Fact]
    public void SynchronizeSymbols_ExplicitSymbolThresholdWinsOverProfile()
    {
        var config = Config() with
        {
            SymbolThresholds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ZRT-PD"] = 90 }
        };
        using var monitor = new DataFreshnessSlaMonitor(config, new FakeTimeProvider());

        monitor.SynchronizeSymbols(["ZRT-PD"], new Dictionary<string, LiquidityProfile> { ["ZRT-PD"] = LiquidityProfile.Minimal });
        monitor.RecordEvent("ZRT-PD");

        monitor.GetSymbolStatus("ZRT-PD")!.ThresholdSeconds.Should().Be(90);
    }

    [Fact]
    public void SynchronizeSymbols_RetainedSymbolKeepsHistoryAndTakesNewProfileThreshold()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(Config(), clock);
        monitor.SynchronizeSymbols(["ZRT-PD"]);
        monitor.RecordEvent("ZRT-PD");
        clock.Advance(TimeSpan.FromSeconds(30));
        monitor.GetSymbolStatus("ZRT-PD")!.State.Should().Be(SlaState.Violation);

        monitor.SynchronizeSymbols(["ZRT-PD"], new Dictionary<string, LiquidityProfile> { ["ZRT-PD"] = LiquidityProfile.Low });

        var status = monitor.GetSymbolStatus("ZRT-PD")!;
        status.ThresholdSeconds.Should().Be(600);
        status.LastEventTime.Should().Be(clock.GetUtcNow().AddSeconds(-30), "the receipt history survives a profile change");
        status.State.Should().Be(SlaState.Healthy);

        monitor.SynchronizeSymbols(["ZRT-PD"]);
        monitor.GetSymbolStatus("ZRT-PD")!.ThresholdSeconds.Should().Be(10, "removing the profile restores the default");
    }

    [Theory]
    [InlineData("2026-12-07T14:00:00Z", false)] // Monday 09:00 EST: before the 09:30 open, though after the fixed 13:30 UTC window opens
    [InlineData("2026-12-07T14:45:00Z", true)]  // Monday 09:45 EST
    [InlineData("2026-12-07T20:30:00Z", true)]  // Monday 15:30 EST: after the fixed 20:00 UTC close
    [InlineData("2026-12-07T21:15:00Z", false)] // Monday 16:15 EST
    [InlineData("2026-07-06T13:45:00Z", true)]  // Monday 09:45 EDT
    [InlineData("2026-11-26T16:00:00Z", false)] // Thanksgiving
    [InlineData("2026-11-27T17:30:00Z", true)]  // Day after Thanksgiving, 12:30 EST
    [InlineData("2026-11-27T18:30:00Z", false)] // Day after Thanksgiving, after the 13:00 early close
    [InlineData("2026-12-05T16:00:00Z", false)] // Saturday
    public void IsMarketOpen_WithCalendar_FollowsTheExchangeSession(string utc, bool expected)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture));
        using var monitor = new DataFreshnessSlaMonitor(Config(skipOutsideMarketHours: true), clock, new TradingCalendar());

        monitor.IsMarketOpen().Should().Be(expected);
    }

    [Fact]
    public void IsMarketOpen_WithoutCalendar_KeepsTheFixedUtcWindow()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(Config(skipOutsideMarketHours: true), clock);

        monitor.IsMarketOpen().Should().BeTrue("the fixed window opens at 13:30 UTC");
    }

    [Fact]
    public void Holiday_DoesNotReportAStaleViolation()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 25, 20, 30, 0, TimeSpan.Zero));
        using var monitor = new DataFreshnessSlaMonitor(Config(skipOutsideMarketHours: true), clock, new TradingCalendar());
        monitor.SynchronizeSymbols(["ZRT-PD"]);
        monitor.RecordEvent("ZRT-PD");

        clock.SetUtcNow(new DateTimeOffset(2026, 11, 26, 16, 0, 0, TimeSpan.Zero));

        monitor.GetSymbolStatus("ZRT-PD")!.State.Should().NotBe(SlaState.Violation, "the exchange is closed on Thanksgiving");
        monitor.CurrentViolations.Should().Be(0);
    }
}
