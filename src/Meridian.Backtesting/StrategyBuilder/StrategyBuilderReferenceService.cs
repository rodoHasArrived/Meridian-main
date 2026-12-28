using System.Text.Json;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Backtesting;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>How an instrument's symbol resolved against the Security Master.</summary>
public enum StrategyBuilderInstrumentStatus
{
    /// <summary>Found and active.</summary>
    Resolved,

    /// <summary>Found, but recorded as inactive.</summary>
    Inactive,

    /// <summary>No security carries this ticker.</summary>
    NotFound,

    /// <summary>The Security Master is not configured on this host, so nothing could be looked up.</summary>
    Unavailable
}

/// <summary>An identifier a security is known by.</summary>
public sealed record StrategyBuilderIdentifier(string Kind, string Value);

/// <summary>
/// What the Security Master records about one of a definition's instruments: who it is, its
/// terms, and the values and dates a strategy expression can read for it.
/// </summary>
/// <param name="Alias">Alias in the definition.</param>
/// <param name="Symbol">Symbol in the definition.</param>
/// <param name="Status">How the symbol resolved.</param>
/// <param name="ReferenceConstants">Values readable as <c>Alias.name</c>.</param>
/// <param name="ReferenceDates">Dates readable as <c>Alias.days_to_name</c>.</param>
/// <param name="Distributions">Confirmed cash distributions per share, oldest first, that feed the dividend fields.</param>
/// <param name="UnsupportedActions">
/// Corporate actions on record that a backtest cannot apply (a spin-off, for example), as
/// <c>type on date</c>. A run whose window contains one is refused by the engine.
/// </param>
public sealed record StrategyBuilderInstrumentCard(
    string Alias,
    string Symbol,
    StrategyBuilderInstrumentStatus Status,
    IReadOnlyDictionary<string, double> ReferenceConstants,
    IReadOnlyDictionary<string, DateOnly> ReferenceDates,
    IReadOnlyList<StrategyCashDistribution> Distributions,
    IReadOnlyList<string> UnsupportedActions)
{
    internal IReadOnlyList<StrategyBuilderSecurityTermInput> VersionedInputs { get; init; } = [];

    /// <summary>
    /// Uncancelled corporate actions on record, announced or confirmed, other than cash distributions
    /// and renames: each may change what one share is, so a per-share amount reported for an earlier
    /// period may not be on the basis of a later price.
    /// </summary>
    internal IReadOnlyList<(DateOnly ExDate, string Type)> ShareBasisActions { get; init; } = [];

    /// <summary>Security Master identifier.</summary>
    public Guid? SecurityId { get; init; }

    /// <summary>Recorded name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Asset class, for example <c>Equity</c>.</summary>
    public string? AssetClass { get; init; }

    /// <summary>Equity classification, for example <c>Preferred</c>.</summary>
    public string? Classification { get; init; }

    /// <summary>Trading currency.</summary>
    public string? Currency { get; init; }

    /// <summary>Issuer name.</summary>
    public string? Issuer { get; init; }

    /// <summary>Exchange or primary listing venue.</summary>
    public string? Exchange { get; init; }

    /// <summary>Country of risk.</summary>
    public string? Country { get; init; }

    /// <summary>Legacy single dividend label of a preferred share (Cumulative when known to accumulate, else Fixed or Floating); see <c>is_cumulative</c>.</summary>
    public string? DividendType { get; init; }
    public string? DividendCalculation { get; init; }
    public string? DividendAccumulation { get; init; }

    /// <summary>Recorded dividend frequency.</summary>
    public string? DividendFrequency { get; init; }

    /// <summary>Composite credit rating.</summary>
    public string? CreditRating { get; init; }

    /// <summary>Identifiers currently on record (ticker, CUSIP, ISIN, FIGI and others).</summary>
    public IReadOnlyList<StrategyBuilderIdentifier> Identifiers { get; init; } = [];
}

/// <summary>Everything looked up for a definition's instruments.</summary>
/// <param name="SecurityMasterAvailable">False when no Security Master is configured.</param>
/// <param name="Instruments">One card per instrument, in declaration order.</param>
/// <param name="Data">The same values in the form the engine compiles against.</param>
/// <param name="Diagnostics">Findings about the instruments, addressed like validation findings.</param>
public sealed record StrategyBuilderReferenceResult(
    bool SecurityMasterAvailable,
    IReadOnlyList<StrategyBuilderInstrumentCard> Instruments,
    StrategyReferenceData Data,
    IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics);

/// <summary>
/// Looks a definition's instruments up in the Security Master and turns what it records into
/// reference data for the strategy engine and cards for the builder.
/// </summary>
/// <remarks>
/// <para>
/// Identity is resolved as of the date asked for, so a ticker that has since been reassigned
/// still resolves to the security that carried it then. Preferred and convertible terms,
/// dividend schedule and credit rating are read as currently recorded. The strategy uses the
/// reference inputs it received throughout the simulated window, and the builder warns when
/// supplying these inputs.
/// </para>
/// <para>
/// Only confirmed, uncancelled corporate actions are used, matching what the backtest engine
/// itself applies.
/// </para>
/// </remarks>
public sealed class StrategyBuilderReferenceService(ISecurityMasterQueryService? securityMaster)
{
    private static readonly HashSet<string> CashDistributionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        CorporateActionEventTypes.Dividend, CorporateActionEventTypes.SpecialDividend, CorporateActionEventTypes.ReturnOfCapital
    };

    /// <summary>Action types the backtest engine applies or safely ignores; anything else stops a run.</summary>
    private static readonly HashSet<string> AppliedActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        CorporateActionEventTypes.Dividend, CorporateActionEventTypes.SpecialDividend, CorporateActionEventTypes.ReturnOfCapital,
        CorporateActionEventTypes.StockSplit, CorporateActionEventTypes.ReverseStockSplit,
        CorporateActionEventTypes.MergerAbsorption, CorporateActionEventTypes.SymbolChange, CorporateActionEventTypes.NameChange
    };

    /// <summary>Action types that leave what one share represents unchanged.</summary>
    private static readonly HashSet<string> ShareBasisNeutralActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        CorporateActionEventTypes.Dividend, CorporateActionEventTypes.SpecialDividend, CorporateActionEventTypes.ReturnOfCapital,
        CorporateActionEventTypes.CapitalGainsDistribution, CorporateActionEventTypes.SymbolChange, CorporateActionEventTypes.NameChange,
        CorporateActionEventTypes.ConsentSolicitation
    };

    /// <summary>True when a Security Master is configured and answering.</summary>
    public bool IsAvailable => securityMaster is not null and not ISecurityMasterRuntimeStatus { IsAvailable: false };

    /// <summary>
    /// How many securities carried <paramref name="symbol"/> between two dates, both included. Null when
    /// the Security Master cannot say.
    /// </summary>
    public async Task<int?> CountOwnersAsync(string symbol, DateOnly from, DateOnly through, CancellationToken ct = default)
        => !IsAvailable ? null : (await securityMaster!.FindTickerOwnersAsync(symbol, AppliedOn.StartOf(from).Instant,
            new DateTimeOffset(through, TimeOnly.MaxValue, TimeSpan.Zero), ct).ConfigureAwait(false))?.Count;

    /// <summary>Resolves every instrument of <paramref name="definition"/> as of <paramref name="asOf"/>.</summary>
    public async Task<StrategyBuilderReferenceResult> ResolveAsync(
        StrategyDefinition definition, DateOnly asOf, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var cards = new List<StrategyBuilderInstrumentCard>();
        var diagnostics = new List<StrategyDefinitionDiagnostic>();
        var byAlias = new Dictionary<string, StrategyInstrumentReference>(StringComparer.OrdinalIgnoreCase);

        if (!IsAvailable)
        {
            if (definition.Instruments.Count > 0)
            {
                diagnostics.Add(Warning("instruments",
                    "The Security Master is not configured on this host, so instruments are not checked and no recorded terms or dividends are available."));
            }

            cards.AddRange(definition.Instruments.Select(instrument => Empty(instrument, StrategyBuilderInstrumentStatus.Unavailable)));
            return new StrategyBuilderReferenceResult(false, cards, StrategyReferenceData.Empty, diagnostics);
        }

        var asOfUtc = new DateTimeOffset(asOf.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        var usesCurrentOnlyTerms = false;
        for (var i = 0; i < definition.Instruments.Count; i++)
        {
            var instrument = definition.Instruments[i];
            var symbol = (instrument.Symbol ?? "").Trim().ToUpperInvariant();
            var path = $"instruments[{i}].symbol";
            if (symbol.Length == 0)
            {
                cards.Add(Empty(instrument, StrategyBuilderInstrumentStatus.NotFound));
                continue; // the definition validator already reports the missing symbol
            }

            var detail = await securityMaster!
                .GetByIdentifierAsync(SecurityIdentifierKind.Ticker, symbol, provider: null, ct, asOfUtc)
                .ConfigureAwait(false);
            SecurityAppliedTerms? recordedLater = null;
            string? ownerUnknown = null;
            if (detail is null)
            {
                var on = new AppliedOn(asOfUtc);
                var owners = await securityMaster.FindTickerOwnersAsync(symbol, on.Instant, on.Instant, ct).ConfigureAwait(false);
                var resolution = await SecurityReplayTerms.ResolveAsync(securityMaster, securityMaster, symbol, on, on, on, KnownOn.Now(), owners, null, ct: ct)
                    .ConfigureAwait(false);
                if (resolution.Refusal is { } refusal)
                {
                    diagnostics.Add(new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Error, path, refusal));
                    cards.Add(Empty(instrument, StrategyBuilderInstrumentStatus.NotFound));
                    continue;
                }

                detail = resolution.Security;
                ownerUnknown = resolution.OwnerUnknown;
                recordedLater = resolution.RecordedLater.LastOrDefault();
                if (resolution.Evidence is { } evidence)
                {
                    diagnostics.Add(Warning(path, $"'{symbol}' was recorded in the Security Master after {asOf:yyyy-MM-dd}. "
                        + (evidence.Basis == SecurityAppliedTermsBasis.EarliestRecorded
                            ? $"No recorded terms reach back to that date, so its earliest recorded definition is used, from {evidence.AppliesFrom:yyyy-MM-dd}."
                            : "The terms that applied then are used, as known now.")
                        + (evidence.TickerRecordedFrom is { } since ? $" It is the only security recorded with the ticker, from {since:yyyy-MM-dd}." : "")));
                }
            }

            if (detail is null)
            {
                diagnostics.Add(Warning(path, ownerUnknown
                    ?? $"'{symbol}' is not in the Security Master as of {asOf:yyyy-MM-dd}: its terms, dividends and corporate actions are unknown, and a backtest will treat it as an unverified symbol."));
                cards.Add(Empty(instrument, StrategyBuilderInstrumentStatus.NotFound));
                continue;
            }

            var card = await BuildCardAsync(instrument, symbol, detail, asOfUtc, recordedLater?.TradingParameters, ct).ConfigureAwait(false);
            cards.Add(card);
            usesCurrentOnlyTerms |= card.ReferenceConstants.Count > 0 || card.ReferenceDates.Count > 0;
            if (!string.IsNullOrWhiteSpace(instrument.Alias))
                byAlias[instrument.Alias] = new StrategyInstrumentReference(card.ReferenceConstants, card.ReferenceDates, card.Distributions);

            if (card.Status == StrategyBuilderInstrumentStatus.Inactive)
                diagnostics.Add(Warning(path, $"'{symbol}' ({card.DisplayName}) is recorded as inactive in the Security Master."));
            if (card.AssetClass is { } assetClass)
            {
                var support = BacktestInstrumentSupport.ForSecurity(
                    assetClass, detail.AssetSpecificTerms, detail.Currency, detail.Status == SecurityStatusDto.Active);
                if (support.For(BacktestPaths.StrategyDefinition) is { State: BacktestSupportState.Unsupported } refused)
                {
                    var alternative = support.For(BacktestPaths.NativeReplay).State == BacktestSupportState.Unsupported
                        ? "No other backtest can price it either."
                        : "A coded strategy on the native engine can replay it.";
                    diagnostics.Add(new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Error, path,
                        $"'{symbol}' is recorded as {assetClass}. {refused.Reason} {alternative}"));
                }
            }

            if (card.Currency is { } currency && !currency.Equals("USD", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(Warning(path,
                    $"'{symbol}' trades in {currency}. Backtests assume USD: prices are not converted, and a non-USD cash distribution on record stops the run."));
            }

            foreach (var unsupported in card.UnsupportedActions)
            {
                diagnostics.Add(Warning(path,
                    $"'{symbol}' has a corporate action the backtest engine cannot apply ({unsupported}); a run whose window includes it will be refused."));
            }
        }

        if (usesCurrentOnlyTerms)
        {
            diagnostics.Add(Warning("instruments",
                "Recorded terms (dividend rate, call and redemption terms, tick and lot size, rating) are read as they stand today; this backtest supplies these values throughout its historical window."));
        }

        return new StrategyBuilderReferenceResult(true, cards, new StrategyReferenceData(byAlias), diagnostics);
    }

    private async Task<StrategyBuilderInstrumentCard> BuildCardAsync(
        InstrumentDefinition instrument, string symbol, SecurityDetailDto detail, DateTimeOffset asOfUtc,
        TradingParametersDto? recordedLater, CancellationToken ct)
    {
        var constants = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var dates = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);

        void Constant(string name, decimal? value)
        {
            if (value is { } number)
                constants[name] = (double)number;
        }

        void Date(string name, DateOnly? value)
        {
            if (value is { } date)
                dates[name] = date;
        }

        var versionedInputs = new List<StrategyBuilderSecurityTermInput>();
        void VersionedConstant(StrategyBuilderSecurityTermField field, Guid securityId, long version, decimal? value)
        {
            if (value is not { } source)
                return;
            var operand = (double)source;
            constants[field.ReferenceField] = operand;
            versionedInputs.Add(new(securityId, version, instrument.Alias, symbol, field.TermPath, field.ReferenceField,
                source.ToString("G29", System.Globalization.CultureInfo.InvariantCulture), operand));
        }

        string? dividendType = null, dividendCalculation = null, dividendAccumulation = null;
        if (await securityMaster!.GetPreferredEquityTermsAsync(detail.SecurityId, ct).ConfigureAwait(false) is { } preferred)
        {
            VersionedConstant(StrategyBuilderSecurityTermField.DividendRate, preferred.SecurityId, preferred.Version, preferred.DividendRate);
            VersionedConstant(StrategyBuilderSecurityTermField.RedemptionPrice, preferred.SecurityId, preferred.Version, preferred.RedemptionPrice);
            Constant("liquidation_multiple", preferred.LiquidationPreferenceMultiple);
            if (preferred.IsCumulative is { } cumulative)
                constants["is_cumulative"] = cumulative ? 1d : 0d;
            Date("call", preferred.CallableDate);
            Date("redemption", preferred.RedemptionDate);
            dividendType = preferred.DividendType;
            dividendCalculation = preferred.DividendCalculation;
            dividendAccumulation = preferred.DividendAccumulation;
        }

        if (await securityMaster.GetConvertibleEquityTermsAsync(detail.SecurityId, ct).ConfigureAwait(false) is { } convertible)
        {
            VersionedConstant(StrategyBuilderSecurityTermField.ConversionRatio, convertible.SecurityId, convertible.Version, convertible.ConversionRatio);
            VersionedConstant(StrategyBuilderSecurityTermField.ConversionPrice, convertible.SecurityId, convertible.Version, convertible.ConversionPrice);
            Date("conversion_start", convertible.ConversionStartDate);
            Date("conversion_end", convertible.ConversionEndDate);
        }

        if ((recordedLater ?? await securityMaster.GetTradingParametersAsync(detail.SecurityId, asOfUtc, ct).ConfigureAwait(false)) is { } trading)
        {
            Constant("tick_size", trading.TickSize ?? trading.PriceIncrement);
            Constant("lot_size", trading.LotSize);
        }

        string? dividendFrequency = null;
        string? creditRating = null;
        if (await securityMaster.GetEconomicDefinitionByIdAsync(detail.SecurityId, ct).ConfigureAwait(false) is { } economic
            && economic.EconomicTerms.ValueKind == JsonValueKind.Object)
        {
            if (SecurityTermReader.TryGetProperty(economic.EconomicTerms, "dividendSchedule", out var schedule) && schedule.ValueKind == JsonValueKind.Object)
            {
                Constant("annual_dividend", SecurityTermReader.ReadDecimal(schedule, "annualDividendRate"));
                dividendFrequency = SecurityTermReader.ReadString(schedule, "dividendFrequency");
            }

            if (SecurityTermReader.TryGetProperty(economic.EconomicTerms, "creditRating", out var rating) && rating.ValueKind == JsonValueKind.Object)
            {
                creditRating = SecurityTermReader.ReadString(rating, "compositeRating");
                if (SecurityTermReader.TryGetProperty(rating, "isInvestmentGrade", out var investmentGrade)
                    && investmentGrade.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    constants["is_investment_grade"] = investmentGrade.GetBoolean() ? 1d : 0d;
                }
            }
        }

        // The same eligibility the engine applies: the effective, uncancelled, confirmed action.
        var effective = CorporateActionEffectiveStateProjector.ProjectEffectiveActions(
            await securityMaster.GetCorporateActionsIncludingMergedAsync(detail.SecurityId, ct).ConfigureAwait(false), asOfUtc);
        var actions = effective
            .Where(action => action.LifecycleState is null or CorporateActionLifecycleStates.Confirmed)
            .ToArray();
        var distributions = actions
            .Where(action => CashDistributionTypes.Contains(action.EventType) && action.DividendPerShare is > 0m)
            .Select(action => new StrategyCashDistribution(action.ExDate, action.DividendPerShare!.Value))
            .OrderBy(distribution => distribution.ExDate)
            .ToArray();
        var unsupported = actions
            .Where(action => !AppliedActionTypes.Contains(action.EventType))
            .OrderBy(action => action.ExDate)
            .Select(action => $"{action.EventType} on {action.ExDate:yyyy-MM-dd}")
            .ToArray();

        var common = detail.CommonTerms.ValueKind == JsonValueKind.Object ? detail.CommonTerms : default;
        var hasCommon = common.ValueKind == JsonValueKind.Object;
        return new StrategyBuilderInstrumentCard(
            instrument.Alias,
            symbol,
            detail.Status == SecurityStatusDto.Inactive ? StrategyBuilderInstrumentStatus.Inactive : StrategyBuilderInstrumentStatus.Resolved,
            constants,
            dates,
            distributions,
            unsupported)
        {
            VersionedInputs = versionedInputs,
            ShareBasisActions =
            [
                .. effective
                    .Where(action => !ShareBasisNeutralActionTypes.Contains(action.EventType))
                    .OrderBy(action => action.ExDate)
                    .Select(action => (action.ExDate, action.EventType))
            ],
            SecurityId = detail.SecurityId,
            DisplayName = detail.DisplayName,
            AssetClass = detail.AssetClass,
            Classification = detail.AssetSpecificTerms.ValueKind == JsonValueKind.Object
                ? SecurityTermReader.ReadEquityClassification(detail.AssetSpecificTerms)
                : null,
            Currency = detail.Currency,
            Issuer = hasCommon ? SecurityTermReader.ReadString(common, "issuerName") : null,
            Exchange = hasCommon ? SecurityTermReader.ReadString(common, "exchange", "primaryListingMic") : null,
            Country = hasCommon ? SecurityTermReader.ReadString(common, "countryOfRisk") : null,
            DividendType = dividendType,
            DividendCalculation = dividendCalculation,
            DividendAccumulation = dividendAccumulation,
            DividendFrequency = dividendFrequency,
            CreditRating = creditRating,
            Identifiers =
            [
                .. detail.Identifiers
                    .Where(identifier => identifier.ValidTo is null || identifier.ValidTo > asOfUtc)
                    .OrderByDescending(identifier => identifier.IsPrimary)
                    .ThenBy(identifier => identifier.Kind)
                    .Select(identifier => new StrategyBuilderIdentifier(identifier.Kind.ToString(), identifier.Value))
            ]
        };
    }

    private static StrategyBuilderInstrumentCard Empty(InstrumentDefinition instrument, StrategyBuilderInstrumentStatus status) =>
        new(
            instrument.Alias,
            (instrument.Symbol ?? "").Trim().ToUpperInvariant(),
            status,
            new Dictionary<string, double>(),
            new Dictionary<string, DateOnly>(),
            [],
            []);

    private static StrategyDefinitionDiagnostic Warning(string path, string message) =>
        new(StrategyDiagnosticSeverity.Warning, path, message);
}
