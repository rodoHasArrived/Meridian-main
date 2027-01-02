using System.Globalization;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.SecurityMaster;
using Meridian.DataIntegration.Monitoring;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using FSharpQuoteEventWrapper = Meridian.FSharp.Interop.QuoteEventWrapper;
using FSharpQuoteValidator = Meridian.FSharp.Interop.QuoteValidator;
using FSharpTradeEventWrapper = Meridian.FSharp.Interop.TradeEventWrapper;
using FSharpTradeValidator = Meridian.FSharp.Interop.TradeValidator;
using QuoteValidation = Meridian.FSharp.Validation.QuoteValidator;
using ValidationClock = Meridian.FSharp.Validation.ValidationTypes.ValidationClock;
using TradeValidation = Meridian.FSharp.Validation.TradeValidator;

namespace Meridian.Application.Pipeline;

/// <summary>
/// Validates <see cref="MarketEvent"/> instances by delegating to the F# Railway-Oriented
/// validation pipeline (<c>Meridian.FSharp.Validation</c>).
/// </summary>
/// <remarks>
/// <para>Trade and BBO-quote events are validated against the F# validators.
/// Other live events pass through. Replay also checks event availability, matching
/// payload types and completed intervals before any tick projection.</para>
///
/// <para>Per-symbol relaxation is opt-in: add <c>"UseRelaxedValidation": true</c> to a symbol's
/// entry in <c>appsettings.json</c> to apply the historical (lenient) F# preset — useful for
/// illiquid instruments, preferreds, or wide-spread options where the default 5-minute timestamp
/// window or strict spread check would produce excessive false positives.</para>
///
/// <para>Live validation outcomes are tracked by <see cref="ValidationMetrics"/> and exported to
/// Prometheus by the Application metrics adapter on the periodic update cycle.</para>
/// </remarks>
[ImplementsAdr("ADR-007", "F# validation gate before WAL/sink persistence")]
public sealed class FSharpEventValidator : IEventValidator
{
    private readonly IReadOnlySet<string> _relaxedSymbols;
    private readonly TradeValidation.TradeValidationConfig _tradeConfig;
    private readonly QuoteValidation.QuoteValidationConfig _quoteConfig;
    private static readonly TradeValidation.TradeValidationConfig HistoricalTrade = TradeValidation.TradeValidationConfigModule.CreateHistorical();
    private static readonly QuoteValidation.QuoteValidationConfig HistoricalQuote = QuoteValidation.QuoteValidationConfigModule.CreateHistorical();
    private readonly ILogger<FSharpEventValidator> _logger;

    /// <summary>
    /// Initialises the validator.
    /// </summary>
    /// <param name="symbolConfigs">
    /// Optional array of configured symbols. Symbols with <c>UseRelaxedValidation = true</c>
    /// are validated with the lenient historical preset instead of the default preset.
    /// </param>
    /// <param name="useRealTimeMode">
    /// When <see langword="true"/>, the strict real-time preset is applied for non-relaxed symbols
    /// (5-second max timestamp age). When <see langword="false"/> (default), the standard default
    /// preset is used (5-minute max timestamp age).
    /// </param>
    /// <param name="logger">Optional logger.</param>
    public FSharpEventValidator(
        SymbolConfig[]? symbolConfigs = null,
        bool useRealTimeMode = false,
        ILogger<FSharpEventValidator>? logger = null)
    {
        _tradeConfig = useRealTimeMode
            ? TradeValidation.TradeValidationConfigModule.CreateRealTimeUnsequenced()
            : TradeValidation.TradeValidationConfigModule.CreateDefault();
        _quoteConfig = useRealTimeMode
            ? QuoteValidation.QuoteValidationConfigModule.CreateStrict()
            : QuoteValidation.QuoteValidationConfigModule.CreateDefault();
        _logger = logger ?? NullLogger<FSharpEventValidator>.Instance;
        _relaxedSymbols = symbolConfigs?
            .Where(s => s.UseRelaxedValidation == true)
            .Select(s => s.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public ValidationResult Validate(in MarketEvent evt) => ValidateAt(in evt, DateTimeOffset.UtcNow);

    /// <summary>Validate at an explicit receipt time using live skew and age bounds.</summary>
    public ValidationResult ValidateAt(in MarketEvent evt, DateTimeOffset asOf)
    {
        var result = ValidateWithClock(in evt, ValidationClock.NewLive(asOf));
        // Only live ingestion contributes to stream-health and dead-letter counters.
        var label = evt.Type switch
        {
            MarketEventType.Trade when evt.Payload is ContractsTrade => "trade",
            MarketEventType.BboQuote when evt.Payload is ContractsBboQuotePayload => "quote",
            _ => null,
        };
        if (label is not null)
        {
            ValidationMetrics.RecordValidated(label);
            if (!result.IsValid)
                ValidationMetrics.RecordRejection(label, result.Errors);
        }
        return result;
    }

    /// <summary>Backtest cutoff with zero forward skew for both receipt and observation time.</summary>
    public ValidationResult ValidateReplayAt(in MarketEvent evt, DateTimeOffset cutoff)
    {
        var relaxed = _relaxedSymbols.Contains(evt.EffectiveSymbol);
        var maxAge = evt.Type switch
        {
            MarketEventType.Trade => (relaxed ? HistoricalTrade : _tradeConfig).MaxTimestampAge,
            MarketEventType.BboQuote or MarketEventType.Quote => (relaxed ? HistoricalQuote : _quoteConfig).MaxTimestampAge,
            _ => TimeSpan.MaxValue,
        };
        var availability = Meridian.FSharp.Interop.ReplayValidator.Validate(cutoff, evt.Type, evt.Payload,
            evt.Timestamp, evt.ReceivedAtUtc, evt.ExchangeTimestamp, maxAge);
        return availability.IsSuccess
            ? ValidateWithClock(in evt, ValidationClock.NewReplay(cutoff))
            : ValidationResult.Failed(availability.Errors);
    }

    private ValidationResult ValidateWithClock(in MarketEvent evt, ValidationClock clock)
    {
        return evt.Type switch
        {
            MarketEventType.Trade => ValidateTrade(in evt, clock),
            MarketEventType.BboQuote => ValidateQuote(in evt, clock),
            MarketEventType.Quote when clock.IsReplay => ValidateQuote(in evt, clock),
            _ => ValidationResult.Valid,
        };
    }

    // Compact OSI permits a six-character root followed by 15 contract characters.
    // Only widen the normal validation limit for a verified symbol on that feed.
    private static bool IsLongOptionSymbol(string? symbol, string? feed, string? source) =>
        symbol is { Length: >= 16 and <= 21 } &&
        (feed == "opra" && source == MarketDataSources.Alpaca ||
         feed is "options:live" or "options:delayed" && source == MarketDataSources.Polygon) &&
        SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol, out _) &&
        DateOnly.TryParseExact(symbol.AsSpan(symbol.Length - 15, 6), "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static TradeValidation.TradeValidationConfig OptionTradeConfig(TradeValidation.TradeValidationConfig basis)
    {
        return new(basis.MaxPrice, basis.MaxQuantity, 21, basis.MaxTimestampAge, basis.LastSequenceNumber);
    }

    private static QuoteValidation.QuoteValidationConfig OptionQuoteConfig(QuoteValidation.QuoteValidationConfig basis)
    {
        return new(basis.MaxPrice, basis.MaxSize, 21, basis.MaxTimestampAge, basis.AllowZeroSize, basis.AllowCrossedQuotes);
    }

    // ── Trade validation ──────────────────────────────────────────────────────

    private ValidationResult ValidateTrade(in MarketEvent evt, ValidationClock clock)
    {
        if (evt.Payload is not ContractsTrade trade)
            return ValidationResult.Valid;

        var isRelaxed = _relaxedSymbols.Contains(evt.EffectiveSymbol);

        var config = isRelaxed ? HistoricalTrade : _tradeConfig;
        if (trade.ExactSize is { } quantity && (quantity < 0 || quantity > config.MaxQuantity))
        {
            string[] errors = ["Exact trade quantity is outside the configured range."];
            return ValidationResult.Failed(errors);
        }

        // Build the F# TradeEvent via the interop wrapper (zero-allocation path uses struct fields).
        var fsharpTrade = FSharpTradeEventWrapper.Create(
            trade.Symbol,
            trade.Price,
            // The legacy validator takes whole-share bounds. Round up for the bound
            // check only. Never use this integer in a financial calculation.
            trade.ExactSize is { } exact ? checked((long)decimal.Ceiling(exact)) : trade.Size,
            (int)trade.Aggressor,   // AggressorSide: Unknown=0, Buy=1, Sell=2 maps 1:1 to F# enum
            trade.SequenceNumber,
            evt.Timestamp
        ).ToFSharpEvent();

        if (IsLongOptionSymbol(trade.Symbol, trade.Origin?.Feed, evt.Source))
            config = OptionTradeConfig(config);
        var result = FSharpTradeValidator.ValidateWithClock(clock, fsharpTrade, config, trade.Timestamp);

        if (result.IsSuccess)
            return ValidationResult.Valid;

        _logger.LogDebug(
            "Trade event failed validation for {Symbol} seq={Sequence}: {Errors}",
            evt.EffectiveSymbol, evt.Sequence, string.Join("; ", result.Errors));

        return ValidationResult.Failed(result.Errors);
    }

    // ── Quote validation ──────────────────────────────────────────────────────

    private ValidationResult ValidateQuote(in MarketEvent evt, ValidationClock clock)
    {
        if (evt.Payload is not ContractsBboQuotePayload quote)
            return ValidationResult.Valid;

        var isRelaxed = _relaxedSymbols.Contains(evt.EffectiveSymbol);

        var config = isRelaxed ? HistoricalQuote : _quoteConfig;
        if (quote.Origin is { ExactBidSize: not null } or { ExactAskSize: not null })
        {
            // The F# DTO exposes whole units. Validate exact dimensions before
            // handing it a legacy projection that can legitimately contain zero.
            var limit = config.MaxSize;
            if (quote.Origin.SizeUnit != Meridian.Contracts.Domain.Models.QuoteSizeUnit.BaseAsset ||
                quote.HasBid && !quote.Origin.ExactBidSize.HasValue || quote.HasAsk && !quote.Origin.ExactAskSize.HasValue ||
                quote.BidQuantity < 0 || quote.AskQuantity < 0 || quote.BidQuantity > limit || quote.AskQuantity > limit ||
                quote.BidSize != decimal.Truncate(quote.BidQuantity) || quote.AskSize != decimal.Truncate(quote.AskQuantity))
            {
                string[] errors = ["Invalid exact quote quantities or incompatible units."];
                return ValidationResult.Failed(errors);
            }
        }

        if (IsLongOptionSymbol(quote.Symbol, quote.Origin?.Feed, evt.Source))
            config = OptionQuoteConfig(config);
        // The NBBO feed can explicitly withdraw either side. The original
        // validator requires two prices, so validate this separate contract directly.
        if (quote.Origin is not null && (!quote.HasBid || !quote.HasAsk))
        {
            var maxPrice = config.MaxPrice;
            var maxSize = config.MaxSize;
            var timestamp = FSharpQuoteValidator.ValidateObservationTime(clock, config.MaxTimestampAge, evt.Timestamp, quote.Timestamp);
            if (!timestamp.IsSuccess)
                return ValidationResult.Failed(timestamp.Errors);
            if (string.IsNullOrWhiteSpace(quote.Symbol) || quote.Symbol.Length > config.MaxSymbolLength ||
                quote.BidPrice < 0 || quote.AskPrice < 0 || quote.BidPrice > maxPrice || quote.AskPrice > maxPrice ||
                quote.BidSize < 0 || quote.AskSize < 0 || quote.BidSize > maxSize || quote.AskSize > maxSize ||
                !quote.HasBid && quote.BidQuantity != 0 || !quote.HasAsk && quote.AskQuantity != 0 ||
                !config.AllowZeroSize && (quote.HasBid && quote.BidQuantity == 0 || quote.HasAsk && quote.AskQuantity == 0) ||
                quote.MidPrice != null || quote.Spread != null)
            {
                string[] errors = ["Invalid one-sided quote or withdrawal."];
                return ValidationResult.Failed(errors);
            }
            return ValidationResult.Valid;
        }

        var fsharpQuote = FSharpQuoteEventWrapper.Create(
            quote.Symbol,
            quote.BidPrice,
            // Preserve positive fractions in the whole-unit bounds check.
            (long)decimal.Ceiling(quote.BidQuantity),
            quote.AskPrice,
            (long)decimal.Ceiling(quote.AskQuantity),
            quote.SequenceNumber,
            evt.Timestamp
        ).ToFSharpEvent();

        var result = FSharpQuoteValidator.ValidateWithClock(clock, fsharpQuote, config, quote.Timestamp);

        if (result.IsSuccess)
            return ValidationResult.Valid;

        _logger.LogDebug(
            "Quote event failed validation for {Symbol} seq={Sequence}: {Errors}",
            evt.EffectiveSymbol, evt.Sequence, string.Join("; ", result.Errors));

        return ValidationResult.Failed(result.Errors);
    }
}
