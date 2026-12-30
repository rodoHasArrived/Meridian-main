using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.Backtesting;

/// <summary>How far a way of backtesting supports an instrument.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacktestSupportState>))]
public enum BacktestSupportState
{
    /// <summary>The replay values it on its own terms.</summary>
    Supported,

    /// <summary>It replays, but the stated simplification applies to every result.</summary>
    SupportedWithLimits,

    /// <summary>The asset class alone does not decide it; the security's own terms do.</summary>
    DependsOnTerms,

    /// <summary>The run is refused. No configuration change helps.</summary>
    Unsupported,

    /// <summary>What the symbol is could not be read, so nothing can be said.</summary>
    Unknown
}

/// <summary>Names of the ways Meridian can backtest an instrument.</summary>
public static class BacktestPaths
{
    /// <summary>A coded strategy on the native engine.</summary>
    public const string NativeReplay = "NativeReplay";

    /// <summary>A strategy described as data in the Strategy Builder.</summary>
    public const string StrategyDefinition = "StrategyDefinition";

    /// <summary>A native run over raw prices that settles the Security Master's own corporate actions.</summary>
    public const string CanonicalCorporateActions = "CanonicalCorporateActions";

    public static IReadOnlyList<string> All { get; } = [NativeReplay, StrategyDefinition, CanonicalCorporateActions];
}

/// <summary>Whether one way of backtesting (<see cref="BacktestPaths"/>) supports an instrument, and why.</summary>
public sealed record BacktestPathSupportDto(string Path, BacktestSupportState State, string Reason);

/// <summary>Backtest support for an asset class before any particular security is considered.</summary>
public sealed record BacktestAssetClassSupportDto(
    string AssetClass,
    SecurityLotUnitKind LotUnit,
    IReadOnlyList<BacktestPathSupportDto> Paths);

/// <summary>How a symbol resolved when its backtest support was assessed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacktestSymbolResolution>))]
public enum BacktestSymbolResolution
{
    Resolved,

    /// <summary>No security is known to have carried the ticker; the engine replays it as plain shares.</summary>
    NotFound,

    /// <summary>The Security Master is absent, or did not answer for this symbol.</summary>
    Unavailable
}

/// <summary>Backtest support for one symbol, from the terms the Security Master records for it.</summary>
public sealed record BacktestSymbolSupportDto(
    string Symbol,
    BacktestSymbolResolution Resolution,
    IReadOnlyList<BacktestPathSupportDto> Paths,
    Guid? SecurityId = null,
    string? DisplayName = null,
    string? AssetClass = null,
    string? Currency = null,
    bool IsInactive = false)
{
    /// <summary>
    /// Set when nothing about the security had been recorded by the assessed date, so the answer reads
    /// later-recorded terms, exactly as the engine does.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReplayTermsRecordedLater? TermsRecordedLater { get; init; }
}

/// <summary>Backtest support by asset class and, when symbols were asked for, by symbol.</summary>
public sealed record BacktestInstrumentSupportReportDto(
    DateTimeOffset AsOf,
    IReadOnlyList<BacktestSymbolSupportDto> Symbols,
    IReadOnlyList<BacktestAssetClassSupportDto> AssetClasses,
    IReadOnlyList<string> Limitations);

/// <summary>
/// The one rule for which instruments a backtest can price. The engine and simulated portfolio
/// refuse through it, and preflight, the Strategy Builder and every support report read it, so
/// what Meridian says it can backtest is what it will actually run.
/// </summary>
public static class BacktestInstrumentSupport
{
    /// <summary>What no support answer establishes; shown with every report.</summary>
    public static IReadOnlyList<string> Limitations { get; } =
    [
        "Support says the engine can price the instrument. It does not say price history is stored for it.",
        "Prices are not converted between currencies; backtests assume USD.",
        "A result never grants authority to trade the instrument on paper or live."
    ];

    /// <summary>
    /// Asset classes whose orders a strategy definition can size. It divides money by the quoted
    /// price to get whole shares, which is wrong for a percent-of-par quote or a contract multiplier.
    /// </summary>
    private static readonly HashSet<string> ShareSizedAssetClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        SecurityAssetClassNames.Equity, SecurityAssetClassNames.InvestmentFund, "Fund", "Etf", "DepositaryReceipt"
    };

    /// <summary>Whether positions of the class are plain share counts.</summary>
    public static bool IsShareSized(string? assetClass) => assetClass is not null && ShareSizedAssetClasses.Contains(assetClass);

    /// <summary>
    /// Whether the native engine can value a lot: shares or fund units at the quote, or face value
    /// at a percentage of par, with no contract multiplier.
    /// </summary>
    public static bool CanPriceLot(SecurityLotUnitKind unitKind, decimal multiplier)
        => PricesLotUnit(unitKind) && multiplier == 1m;

    /// <summary>Whether canonical corporate-action replay accepts the security.</summary>
    public static bool CanReplayCanonically(string? assetClass, string? currency, bool isActive)
        => isActive && IsCanonicalEquity(assetClass) && IsUsd(currency);

    /// <summary>Support for every catalogued asset class, by name.</summary>
    public static IReadOnlyList<BacktestAssetClassSupportDto> DescribeAssetClasses()
        => SecurityAssetClassCatalog.All
            .OrderBy(static descriptor => descriptor.AssetClass, StringComparer.Ordinal)
            .Select(static descriptor => new BacktestAssetClassSupportDto(
                descriptor.AssetClass, descriptor.LotUnit, ForAssetClass(descriptor.AssetClass)))
            .ToArray();

    /// <summary>Support for an asset class when no particular security is known.</summary>
    public static IReadOnlyList<BacktestPathSupportDto> ForAssetClass(string? assetClass)
    {
        var native = NativeForClass(assetClass);
        return
        [
            native,
            Definition(assetClass, native),
            IsCanonicalEquity(assetClass)
                ? new(BacktestPaths.CanonicalCorporateActions, BacktestSupportState.SupportedWithLimits,
                    "Accepts active securities that trade in USD.")
                : CanonicalRefusal(assetClass)
        ];
    }

    /// <summary>Support for a security, from its recorded class, terms, currency and status.</summary>
    public static IReadOnlyList<BacktestPathSupportDto> ForSecurity(
        string? assetClass, JsonElement? assetSpecificTerms, string? currency, bool isActive)
    {
        var native = NativeForSecurity(assetClass, assetSpecificTerms);
        var definition = Definition(assetClass, native);
        if (!IsUsd(currency))
        {
            var note = string.IsNullOrWhiteSpace(currency)
                ? "Its currency is not recorded, and the replay assumes USD."
                : $"It trades in {currency.Trim().ToUpperInvariant()}, and the replay treats its prices as USD.";
            native = WithNote(native, note);
            definition = WithNote(definition, note);
        }

        return
        [
            native,
            definition,
            CanReplayCanonically(assetClass, currency, isActive)
                ? new(BacktestPaths.CanonicalCorporateActions, BacktestSupportState.Supported, "An active equity that trades in USD.")
                : IsCanonicalEquity(assetClass)
                    ? new(BacktestPaths.CanonicalCorporateActions, BacktestSupportState.Unsupported,
                        isActive ? "Canonical replay accepts only securities that trade in USD." : "Canonical replay accepts only active securities.")
                    : CanonicalRefusal(assetClass)
        ];
    }

    /// <summary>
    /// Support for a symbol no security carries. <paramref name="ownerUnknown"/> says why when the ticker is
    /// recorded but no security held it for certain.
    /// </summary>
    public static IReadOnlyList<BacktestPathSupportDto> ForUnregisteredSymbol(string? ownerUnknown = null)
    {
        var assumed = ownerUnknown ?? "Not in the Security Master, so the replay assumes plain USD shares. If it is anything else, the results are wrong.";
        return
        [
            new(BacktestPaths.NativeReplay, BacktestSupportState.SupportedWithLimits, assumed),
            new(BacktestPaths.StrategyDefinition, BacktestSupportState.SupportedWithLimits, assumed),
            new(BacktestPaths.CanonicalCorporateActions, BacktestSupportState.Unsupported, "Canonical replay needs a security in the Security Master.")
        ];
    }

    /// <summary>A symbol whose identity stops every replay, for example an owner without terms on the date.</summary>
    public static IReadOnlyList<BacktestPathSupportDto> ForRefusedSymbol(string reason)
        => [.. BacktestPaths.All.Select(path => new BacktestPathSupportDto(path, BacktestSupportState.Unsupported, reason))];

    /// <summary>Support for a symbol the Security Master could not be asked about.</summary>
    public static IReadOnlyList<BacktestPathSupportDto> ForUnreadableSymbol()
        => BacktestPaths.All
            .Select(static path => new BacktestPathSupportDto(path, BacktestSupportState.Unknown,
                "The Security Master could not be read, so what this symbol is was not checked."))
            .ToArray();

    /// <summary>The support entry for one of <see cref="BacktestPaths"/>.</summary>
    public static BacktestPathSupportDto For(this IReadOnlyList<BacktestPathSupportDto> paths, string path)
        => paths.First(entry => string.Equals(entry.Path, path, StringComparison.Ordinal));

    private static BacktestPathSupportDto NativeForClass(string? assetClass)
    {
        if (!SecurityAssetClassCatalog.TryGet(assetClass, out var descriptor))
            return Native(BacktestSupportState.Unsupported, "It is not a registered asset class, so how to price it is unknown.");
        if (!PricesLotUnit(descriptor.LotUnit))
            return LotRefusal(descriptor.LotUnit);
        return descriptor.LotMultiplierTermKey is { } term
            ? Native(BacktestSupportState.DependsOnTerms, $"Replays only when the security's '{term}' is 1; the engine applies no contract multiplier.")
            : Priced(descriptor);
    }

    private static BacktestPathSupportDto NativeForSecurity(string? assetClass, JsonElement? terms)
    {
        var forClass = NativeForClass(assetClass);
        if (forClass.State == BacktestSupportState.Unsupported || !SecurityAssetClassCatalog.TryGet(assetClass, out var descriptor))
            return forClass;
        if (!LotQuantity.TryFor(assetClass, 1m, terms, out var lot, out var error))
            return Native(BacktestSupportState.Unsupported, error);
        return CanPriceLot(lot.UnitKind, lot.Multiplier)
            ? Priced(descriptor)
            : Native(BacktestSupportState.Unsupported,
                FormattableString.Invariant($"One lot is {lot.Multiplier} units, and the engine applies no contract multiplier."));
    }

    private static BacktestPathSupportDto Priced(SecurityAssetClassDescriptor descriptor)
    {
        if (descriptor.QuoteConvention == SecurityQuoteConvention.Balance)
        {
            return Native(BacktestSupportState.SupportedWithLimits,
                "Carried at its balance elsewhere in Meridian, but the replay reads stored prices as a percentage of par.");
        }

        if (descriptor.LotUnit == SecurityLotUnitKind.FaceValue)
        {
            return Native(BacktestSupportState.SupportedWithLimits,
                "Quantity is face value and prices are a percentage of par. Accrued interest is not modelled.");
        }

        return IsShareSized(descriptor.AssetClass)
            ? Native(BacktestSupportState.Supported, "Priced per share or fund unit.")
            : Native(BacktestSupportState.SupportedWithLimits,
                $"Each unit is valued at its stored price; no pricing model specific to {descriptor.AssetClass} is applied.");
    }

    private static BacktestPathSupportDto Definition(string? assetClass, BacktestPathSupportDto native)
    {
        if (!IsShareSized(assetClass))
        {
            return new(BacktestPaths.StrategyDefinition, BacktestSupportState.Unsupported,
                "A strategy definition sizes orders as whole shares at the quoted price, so it can trade only shares and funds.");
        }

        return native with { Path = BacktestPaths.StrategyDefinition };
    }

    private static BacktestPathSupportDto WithNote(BacktestPathSupportDto support, string note)
        => support.State is BacktestSupportState.Unsupported
            ? support
            : support with { State = BacktestSupportState.SupportedWithLimits, Reason = $"{support.Reason} {note}" };

    private static BacktestPathSupportDto Native(BacktestSupportState state, string reason)
        => new(BacktestPaths.NativeReplay, state, reason);

    private static BacktestPathSupportDto LotRefusal(SecurityLotUnitKind unitKind)
        => Native(BacktestSupportState.Unsupported, unitKind switch
        {
            SecurityLotUnitKind.Contracts => "Held as contracts with a multiplier, which the engine cannot price.",
            SecurityLotUnitKind.Notional => "Held as a notional amount, which the engine has no pricing model for.",
            SecurityLotUnitKind.CurrencyAmount => "Held as a currency amount, which the engine has no pricing model for.",
            SecurityLotUnitKind.Commitment => "Held as a commitment, which the engine has no pricing model for.",
            _ => $"Held in {unitKind}, which the engine has no pricing model for."
        });

    private static BacktestPathSupportDto CanonicalRefusal(string? assetClass)
        => new(BacktestPaths.CanonicalCorporateActions, BacktestSupportState.Unsupported,
            string.IsNullOrWhiteSpace(assetClass) ? "Canonical replay accepts only equities." : $"Canonical replay accepts only equities, not {assetClass}.");

    private static bool PricesLotUnit(SecurityLotUnitKind unitKind)
        => unitKind is SecurityLotUnitKind.Shares or SecurityLotUnitKind.Units or SecurityLotUnitKind.FaceValue;

    // An alias or miscased name is not the canonical record the canonical replay binds to.
    private static bool IsCanonicalEquity(string? assetClass)
        => SecurityAssetClassCatalog.TryGet(assetClass, out var descriptor)
            && descriptor.SupportsEquityClassification
            && string.Equals(assetClass, descriptor.AssetClass, StringComparison.OrdinalIgnoreCase);

    private static bool IsUsd(string? currency) => string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase);
}
