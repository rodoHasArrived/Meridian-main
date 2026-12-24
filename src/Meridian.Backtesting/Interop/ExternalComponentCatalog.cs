using Meridian.Platform.Scheduling;

namespace Meridian.Backtesting.Interop;

/// <summary>How an external component reaches Meridian.</summary>
public enum ExternalIntegrationMechanism
{
    /// <summary>Upstream source was copied into Meridian and adapted; Meridian maintains the copy.</summary>
    SelectiveSourcePort,

    /// <summary>An upstream package is referenced through central package management.</summary>
    PackageReference,

    /// <summary>
    /// The unmodified upstream package runs in a separate process the operator installs; Meridian
    /// exchanges documents with it and never loads it into the Meridian process.
    /// </summary>
    IsolatedProcess,

    /// <summary>Meridian's own implementation, listed so every run names its engine the same way.</summary>
    MeridianNative,

    /// <summary>Upstream reference data is embedded with its values unchanged and only compared against.</summary>
    EmbeddedReferenceData
}

/// <summary>
/// Identity, version and licensing record for a piece of external financial technology Meridian
/// uses. Every ported schedule and every external engine run carries one, so a result always
/// says which upstream code and version produced it.
/// </summary>
/// <param name="Id">Stable component identifier.</param>
/// <param name="DisplayName">Operator-facing name.</param>
/// <param name="UpstreamRepository">Canonical upstream repository URL.</param>
/// <param name="UpstreamPath">File or module within the upstream repository, when narrower than the whole repository.</param>
/// <param name="PinnedVersion">Release or package version Meridian is pinned to, when there is one.</param>
/// <param name="UpstreamCommit">Upstream commit inspected or ported, when known.</param>
/// <param name="License">SPDX license identifier of the upstream component.</param>
/// <param name="Mechanism">How the component is integrated.</param>
/// <param name="ModifiedByMeridian">True when Meridian changed the upstream code it carries.</param>
/// <param name="RequiresOperatorInstall">True when the component is not shipped with Meridian and must be installed separately.</param>
public sealed record ExternalComponentDescriptor(
    string Id,
    string DisplayName,
    string UpstreamRepository,
    string? UpstreamPath,
    string? PinnedVersion,
    string? UpstreamCommit,
    string License,
    ExternalIntegrationMechanism Mechanism,
    bool ModifiedByMeridian,
    bool RequiresOperatorInstall);

/// <summary>The external components this integration layer knows about.</summary>
public static class ExternalComponentCatalog
{
    /// <summary>Broker fee schedules ported from LEAN's <c>Common/Orders/Fees</c>.</summary>
    public static ExternalComponentDescriptor LeanFeeModels { get; } = new(
        Id: "quantconnect.lean.fee-models",
        DisplayName: "QuantConnect LEAN broker fee models",
        UpstreamRepository: "https://github.com/QuantConnect/Lean",
        UpstreamPath: "Common/Orders/Fees",
        PinnedVersion: null,
        UpstreamCommit: "0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9",
        License: "Apache-2.0",
        Mechanism: ExternalIntegrationMechanism.SelectiveSourcePort,
        ModifiedByMeridian: true,
        RequiresOperatorInstall: false);

    /// <summary>
    /// LEAN's equity limit-fill rule (<c>EquityFillModel.LimitFill</c>), ported as the
    /// <see cref="LimitFillConventions.TradeThroughGapAtOpen"/> reference convention.
    /// </summary>
    public static ExternalComponentDescriptor LeanEquityLimitFill { get; } = new(
        Id: "quantconnect.lean.equity-limit-fill",
        DisplayName: "QuantConnect LEAN equity limit-fill rule",
        UpstreamRepository: "https://github.com/QuantConnect/Lean",
        UpstreamPath: LeanEquityLimitFillRule.UpstreamPath,
        PinnedVersion: null,
        UpstreamCommit: "0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9",
        License: "Apache-2.0",
        Mechanism: ExternalIntegrationMechanism.SelectiveSourcePort,
        ModifiedByMeridian: true,
        RequiresOperatorInstall: false);

    /// <summary>
    /// LEAN's equity stop-market and stop-limit rules (<c>EquityFillModel.StopMarketFill</c> /
    /// <c>StopLimitFill</c>), ported as reference stop conventions.
    /// </summary>
    public static ExternalComponentDescriptor LeanEquityStopFill { get; } = new(
        Id: "quantconnect.lean.equity-stop-fill",
        DisplayName: "QuantConnect LEAN equity stop-fill rules",
        UpstreamRepository: "https://github.com/QuantConnect/Lean",
        UpstreamPath: LeanEquityStopFillRule.UpstreamPath,
        PinnedVersion: null,
        UpstreamCommit: "0ab297a8e6fe1f5468a13e4d4a4d4c7a47cd01f9",
        License: "Apache-2.0",
        Mechanism: ExternalIntegrationMechanism.SelectiveSourcePort,
        ModifiedByMeridian: true,
        RequiresOperatorInstall: false);

    /// <summary>
    /// LEAN's day time-in-force expiry (<c>DayTimeInForce.IsOrderExpired</c>, equity and crypto
    /// branches), ported as the <see cref="TimeInForceConventions.DayExpiresAtFirstSessionCloseAfterSubmission"/>
    /// reference convention.
    /// </summary>
    public static ExternalComponentDescriptor LeanDayTimeInForce { get; } = new(
        Id: "quantconnect.lean.day-time-in-force",
        DisplayName: "QuantConnect LEAN day time-in-force expiry",
        UpstreamRepository: "https://github.com/QuantConnect/Lean",
        UpstreamPath: LeanDayTimeInForceRule.UpstreamPath,
        PinnedVersion: null,
        UpstreamCommit: LeanDayTimeInForceRule.UpstreamCommit,
        License: "Apache-2.0",
        Mechanism: ExternalIntegrationMechanism.SelectiveSourcePort,
        ModifiedByMeridian: true,
        RequiresOperatorInstall: false);

    /// <summary>
    /// NautilusTrader's backtest engine, run unmodified in an isolated Python worker the operator
    /// installs. Meridian ships only the worker script (<c>tools/interop/nautilus_worker.py</c>).
    /// </summary>
    public static ExternalComponentDescriptor NautilusTrader { get; } = new(
        Id: "nautechsystems.nautilus-trader",
        DisplayName: "NautilusTrader backtest engine",
        UpstreamRepository: "https://github.com/nautechsystems/nautilus_trader",
        UpstreamPath: null,
        PinnedVersion: NautilusWorkerOptions.SupportedEngineVersion,
        UpstreamCommit: null,
        License: "LGPL-3.0-or-later",
        Mechanism: ExternalIntegrationMechanism.IsolatedProcess,
        ModifiedByMeridian: false,
        RequiresOperatorInstall: true);

    /// <summary>Meridian's own managed backtest engine, listed so every run names its engine the same way.</summary>
    public static ExternalComponentDescriptor MeridianNative { get; } = new(
        Id: "meridian.native-backtest",
        DisplayName: "Meridian native backtest engine",
        UpstreamRepository: "https://github.com/rodoHasArrived/Meridian-main",
        UpstreamPath: "src/Meridian.Backtesting",
        PinnedVersion: null,
        UpstreamCommit: null,
        License: "MIT",
        Mechanism: ExternalIntegrationMechanism.MeridianNative,
        ModifiedByMeridian: false,
        RequiresOperatorInstall: false);

    public static ExternalComponentDescriptor PublicCryptoFees { get; } = LeanFeeModels with
    {
        Id = "quantconnect.lean.public-crypto-fees",
        DisplayName = "LEAN Public.com regular-member crypto fee tiers",
        UpstreamCommit = "58c3d0e53eae4e39b51afab36c58bba6a5fdd680",
        UpstreamPath = "Common/Orders/Fees/PublicFeeModel.cs"
    };

    public static ExternalComponentDescriptor BinanceSpotFees { get; } = PublicCryptoFees with
    {
        Id = "quantconnect.lean.binance-spot-fees",
        DisplayName = "LEAN Binance tier-one spot fees",
        UpstreamPath = "Common/Orders/Fees/BinanceFeeModel.cs"
    };

    /// <summary>
    /// US-equity per-share and broker schedules ported from LEAN's <c>Common/Orders/Fees</c> in batch 6
    /// (Wolverine, Axos, RBI, TD Ameritrade, Exante US branches), at a newer commit than the first port.
    /// </summary>
    public static ExternalComponentDescriptor LeanUsEquityFeeModels { get; } = LeanFeeModels with
    {
        Id = "quantconnect.lean.us-equity-fee-models",
        DisplayName = "LEAN US-equity broker fee models (Wolverine, Axos, RBI, TD Ameritrade, Exante)",
        UpstreamCommit = "8d37eb82315f2c806a82cf467a72e335c78bdda8"
    };

    /// <summary>
    /// Technical and market-breadth indicators ported from LEAN's <c>Indicators</c> directory into
    /// QuantScript (<c>LeanIndicatorExtensions</c>, <c>MarketBreadth</c>) where Skender.Stock.Indicators
    /// has no equivalent. <c>IndicatorCatalog</c> lists each one with its upstream file.
    /// </summary>
    public static ExternalComponentDescriptor LeanIndicators { get; } = new(
        Id: "quantconnect.lean.indicators",
        DisplayName: "QuantConnect LEAN indicators (selected ports)",
        UpstreamRepository: "https://github.com/QuantConnect/Lean",
        UpstreamPath: "Indicators",
        PinnedVersion: null,
        UpstreamCommit: "8d37eb82315f2c806a82cf467a72e335c78bdda8",
        License: "Apache-2.0",
        Mechanism: ExternalIntegrationMechanism.SelectiveSourcePort,
        ModifiedByMeridian: true,
        RequiresOperatorInstall: false);

    /// <summary>
    /// LEAN's US equity closures, early closes and session hours, embedded in <c>Meridian.Platform</c> so
    /// <see cref="ExchangeHoursCheck"/> can compare Meridian's own calendar with them.
    /// </summary>
    public static ExternalComponentDescriptor LeanUsEquityMarketHours { get; } = new(
        Id: "quantconnect.lean.us-equity-market-hours",
        DisplayName: "QuantConnect LEAN US equity exchange hours",
        UpstreamRepository: LeanUsEquityHours.UpstreamRepository,
        UpstreamPath: LeanUsEquityHours.UpstreamPath,
        PinnedVersion: null,
        UpstreamCommit: LeanUsEquityHours.UpstreamCommit,
        License: LeanUsEquityHours.License,
        Mechanism: ExternalIntegrationMechanism.EmbeddedReferenceData,
        ModifiedByMeridian: false,
        RequiresOperatorInstall: false);

    public static IReadOnlyList<ExternalComponentDescriptor> All { get; } = [LeanFeeModels, LeanUsEquityFeeModels, PublicCryptoFees, BinanceSpotFees, LeanEquityLimitFill, LeanEquityStopFill, LeanDayTimeInForce, NautilusTrader, LeanIndicators, LeanUsEquityMarketHours];
}
