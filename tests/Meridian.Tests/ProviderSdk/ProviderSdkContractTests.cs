using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Http;
using Meridian.ProviderSdk;
using Xunit;

namespace Meridian.Tests.ProviderSdk;

/// <summary>
/// Direct coverage of ProviderSdk helpers that carry behaviour rather than data: granularity
/// parsing shared by the CLI, endpoints and checkpoint keys; the per-capability safety defaults
/// that decide whether a provider may fail over; and the shared HTTP header helpers.
/// </summary>
public sealed class ProviderSdkContractTests
{
    [Theory]
    [InlineData("1m", DataGranularity.Minute1)]
    [InlineData("1-min", DataGranularity.Minute1)]
    [InlineData(" 5min ", DataGranularity.Minute5)]
    [InlineData("minute_15", DataGranularity.Minute15)]
    [InlineData("30M", DataGranularity.Minute30)]
    [InlineData("Hourly", DataGranularity.Hour1)]
    [InlineData("4h", DataGranularity.Hour4)]
    [InlineData("1d", DataGranularity.Daily)]
    [InlineData("WEEKLY", DataGranularity.Weekly)]
    [InlineData("1month", DataGranularity.Monthly)]
    [InlineData("Minute5", DataGranularity.Minute5)]
    public void TryParseValue_AcceptsAliasesAndMemberNames(string text, DataGranularity expected)
    {
        DataGranularityExtensions.TryParseValue(text, out var granularity).Should().BeTrue();
        granularity.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("fortnightly")]
    [InlineData("1")]
    [InlineData("42")]
    [InlineData("-1")]
    [InlineData("---")]
    [InlineData(" _-_ ")]
    public void TryParseValue_RefusesUnknownAndNumericText(string? text)
    {
        // An integer string used to parse as whatever enum value it named, including undefined
        // ones: "1" silently meant Minute5 and "42" produced a granularity with no definition.
        DataGranularityExtensions.TryParseValue(text, out _).Should().BeFalse();
        DataGranularityExtensions.ParseValueOrDefault(text, DataGranularity.Hour4).Should().Be(DataGranularity.Hour4);
    }

    [Fact]
    public void EveryGranularity_RoundTripsThroughItsConfigAndUiSpellings()
    {
        foreach (var granularity in Enum.GetValues<DataGranularity>())
        {
            DataGranularityExtensions.TryParseValue(granularity.ToConfigValue(), out var fromConfig).Should().BeTrue();
            fromConfig.Should().Be(granularity, $"{granularity} must survive its config spelling");

            // Checkpoint keys are written with ToUiValue and read back with TryParseValue.
            DataGranularityExtensions.TryParseValue(granularity.ToUiValue(), out var fromUi).Should().BeTrue();
            fromUi.Should().Be(granularity, $"{granularity} must survive its UI spelling");
        }
    }

    [Fact]
    public void Intraday_AndDurations_AreConsistent()
    {
        foreach (var granularity in Enum.GetValues<DataGranularity>())
        {
            granularity.IsIntraday().Should().Be(granularity.ToTimeSpan() < TimeSpan.FromDays(1),
                $"{granularity} is intraday exactly when its bar is shorter than a day");
        }

        DataGranularity.Minute15.ToTimeSpan().Should().Be(TimeSpan.FromMinutes(15));
        DataGranularity.Hour4.ToAlpacaTimeframe().Should().Be("4Hour");
        DataGranularity.Minute1.ToStorageFilePrefix().Should().NotBe(DataGranularity.Minute5.ToStorageFilePrefix());
    }

    [Theory]
    [InlineData(ProviderCapabilityKind.OrderExecution, true)]
    [InlineData(ProviderCapabilityKind.BankStatements, true)]
    [InlineData(ProviderCapabilityKind.ExecutionHistory, false)]
    [InlineData(ProviderCapabilityKind.AccountBalances, false)]
    [InlineData(ProviderCapabilityKind.AccountPositions, false)]
    [InlineData(ProviderCapabilityKind.CashTransactions, false)]
    [InlineData(ProviderCapabilityKind.PnLStream, false)]
    public void AccountAndExecutionCapabilities_NeverFailOverAutomatically(ProviderCapabilityKind capability, bool productionReady)
    {
        // Silently routing orders or account state to a different connection would act on, or
        // report, the wrong account.
        var policy = ProviderSafetyPolicy.DefaultFor(capability);

        policy.Mode.Should().Be(ProviderSafetyMode.NoAutomaticFailover);
        policy.RequireExplicitBinding.Should().BeTrue();
        policy.RequireProductionReady.Should().Be(productionReady);
    }

    [Fact]
    public void ReconciliationFeeds_StayWithinOneInstitution_AndMarketDataFailsOverOnHealth()
    {
        var reconciliation = ProviderSafetyPolicy.DefaultFor(ProviderCapabilityKind.ReconciliationFeed);
        var marketData = ProviderSafetyPolicy.DefaultFor(ProviderCapabilityKind.RealtimeMarketData);

        reconciliation.Mode.Should().Be(ProviderSafetyMode.SameInstitutionOnly);
        reconciliation.RequireExplicitBinding.Should().BeTrue();
        marketData.Mode.Should().Be(ProviderSafetyMode.HealthAwareFailover);
        marketData.RequireExplicitBinding.Should().BeFalse();
    }

    // Every capability kind must be classified here on purpose. Adding a kind to
    // ProviderCapabilityKind fails EveryCapabilityKind_HasADeliberateSafetyClassification until
    // its expected safety mode is recorded, so a financing or transfer capability cannot inherit
    // automatic failover by accident.
    private static readonly IReadOnlyDictionary<ProviderCapabilityKind, ProviderSafetyMode> ExpectedSafetyModes =
        new Dictionary<ProviderCapabilityKind, ProviderSafetyMode>
        {
            [ProviderCapabilityKind.RealtimeMarketData] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.HistoricalBars] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.HistoricalTrades] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.HistoricalQuotes] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.SymbolSearch] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.ReferenceData] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.SecurityMasterSeed] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.CorporateActions] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.OptionsChain] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.OrderExecution] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.ExecutionHistory] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.AccountBalances] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.AccountPositions] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.CashTransactions] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.BankStatements] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.ReconciliationFeed] = ProviderSafetyMode.SameInstitutionOnly,
            [ProviderCapabilityKind.FactorSchedule] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.TradingCalendar] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.News] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.Scanner] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.PnLStream] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.MarketRules] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.InstrumentDiscovery] = ProviderSafetyMode.HealthAwareFailover,
            [ProviderCapabilityKind.SettlementStatus] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.MarginAndFinancing] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.SecuritiesBorrow] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.TaxLots] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.Documents] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.OrderPreview] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.OrderCancellation] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.OrderStatus] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.FinancingTerms] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.BorrowAvailability] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.MarginRequirements] = ProviderSafetyMode.NoAutomaticFailover,
            [ProviderCapabilityKind.CollateralHoldings] = ProviderSafetyMode.NoAutomaticFailover,
        };

    [Fact]
    public void EveryCapabilityKind_HasADeliberateSafetyClassification()
    {
        var defined = Enum.GetValues<ProviderCapabilityKind>();

        defined.Should().BeEquivalentTo(
            ExpectedSafetyModes.Keys,
            "each new ProviderCapabilityKind needs an explicit safety classification in this test and in ProviderSafetyPolicy.DefaultFor");

        foreach (var capability in defined)
        {
            var policy = ProviderSafetyPolicy.DefaultFor(capability);

            policy.Capability.Should().Be(capability);
            policy.Mode.Should().Be(ExpectedSafetyModes[capability], $"{capability} has a recorded safety classification");
            if (policy.Mode != ProviderSafetyMode.HealthAwareFailover)
            {
                policy.RequireExplicitBinding.Should().BeTrue($"{capability} does not fail over, so it must be bound explicitly");
            }
        }
    }

    [Fact]
    public void UnlistedCapabilityKind_FailsClosed()
    {
        // Stands in for a kind added to the enum without an entry in DefaultFor.
        var unlisted = (ProviderCapabilityKind)byte.MaxValue;

        var policy = ProviderSafetyPolicy.DefaultFor(unlisted);

        policy.Mode.Should().Be(ProviderSafetyMode.NoAutomaticFailover);
        policy.RequireExplicitBinding.Should().BeTrue();
        policy.AllowedFailoverConnectionIds.Should().BeNull();
    }
}
