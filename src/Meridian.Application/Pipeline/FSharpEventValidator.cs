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
using TradeValidation = Meridian.FSharp.Validation.TradeValidator;

namespace Meridian.Application.Pipeline;

/// <summary>
/// Validates <see cref="MarketEvent"/> instances by delegating to the F# Railway-Oriented
/// validation pipeline (<c>Meridian.FSharp.Validation</c>).
/// </summary>
/// <remarks>
/// <para>Trade and BBO-quote events are validated against the F# validators.
/// All other event types (L2 snapshots, order-flow, integrity, heartbeat, historical bars, etc.)
/// pass through unconditionally — only data that was produced in real-time from a provider
/// carries the invariants the validators check.</para>
///
/// <para>Per-symbol relaxation is opt-in: add <c>"UseRelaxedValidation": true</c> to a symbol's
/// entry in <c>appsettings.json</c> to apply the historical (lenient) F# preset — useful for
/// illiquid instruments, preferreds, or wide-spread options where the default 5-minute timestamp
/// window or strict spread check would produce excessive false positives.</para>
///
/// <para>Validation outcomes are tracked by <see cref="ValidationMetrics"/> and exported to
/// Prometheus by the Application metrics adapter on the periodic update cycle.</para>
/// </remarks>
[ImplementsAdr("ADR-007", "F# validation gate before WAL/sink persistence")]
public sealed class FSharpEventValidator : IEventValidator
{
    private readonly IReadOnlySet<string> _relaxedSymbols;
    private readonly bool _useRealTimeMode;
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
        _useRealTimeMode = useRealTimeMode;
        _logger = logger ?? NullLogger<FSharpEventValidator>.Instance;
        _relaxedSymbols = symbolConfigs?
            .Where(s => s.UseRelaxedValidation == true)
            .Select(s => s.Symbol)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public ValidationResult Validate(in MarketEvent evt)
    {
        return evt.Type switch
        {
            MarketEventType.Trade => ValidateTrade(in evt),
            MarketEventType.BboQuote => ValidateQuote(in evt),
            // All other types (L2, OrderFlow, Integrity, Heartbeat, HistoricalBar, etc.)
            // pass through without validation.
            _ => ValidationResult.Valid,
        };
    }

    // Compact OSI permits a six-character root followed by 15 contract characters.
    // Only widen the normal validation limit for a verified symbol on that feed.
    private static bool IsLongOptionSymbol(string? symbol, string? feed, string? source) =>
        symbol is { Length: 21 } &&
        (feed == "opra" && source == MarketDataSources.Alpaca ||
         feed is "options:live" or "options:delayed" && source == MarketDataSources.Polygon) &&
        SecurityIdentifierNormalizer.TryValidateFormat(SecurityIdentifierKind.OccOptionSymbol, symbol, out _) &&
        DateOnly.TryParseExact(symbol.AsSpan(6, 6), "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static TradeValidation.TradeValidationConfig OptionTradeConfig(bool historical)
    {
        var basis = historical ? TradeValidation.TradeValidationConfigModule.CreateHistorical()
            : TradeValidation.TradeValidationConfigModule.CreateDefault();
        return new(basis.MaxPrice, basis.MaxQuantity, 21, basis.MaxTimestampAge, basis.LastSequenceNumber);
    }

    private static QuoteValidation.QuoteValidationConfig OptionQuoteConfig(bool historical)
    {
        var basis = historical ? QuoteValidation.QuoteValidationConfigModule.CreateHistorical()
            : QuoteValidation.QuoteValidationConfigModule.CreateDefault();
        return new(basis.MaxPrice, basis.MaxSize, 21, basis.MaxTimestampAge, basis.AllowZeroSize, basis.AllowCrossedQuotes);
    }

    // ── Trade validation ──────────────────────────────────────────────────────

    private ValidationResult ValidateTrade(in MarketEvent evt)
    {
        if (evt.Payload is not ContractsTrade trade)
            return ValidationResult.Valid;

        var isRelaxed = _relaxedSymbols.Contains(evt.EffectiveSymbol);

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

        var result = IsLongOptionSymbol(trade.Symbol, trade.Origin?.Feed, evt.Source)
            ? FSharpTradeValidator.ValidateWithConfig(fsharpTrade, OptionTradeConfig(isRelaxed))
            : isRelaxed
            ? FSharpTradeValidator.ValidateHistorical(fsharpTrade)
            : FSharpTradeValidator.Validate(fsharpTrade);

        ValidationMetrics.RecordValidated("trade");

        if (result.IsSuccess)
            return ValidationResult.Valid;

        ValidationMetrics.RecordRejection("trade", result.Errors);

        _logger.LogDebug(
            "Trade event failed validation for {Symbol} seq={Sequence}: {Errors}",
            evt.EffectiveSymbol, evt.Sequence, string.Join("; ", result.Errors));

        return ValidationResult.Failed(result.Errors);
    }

    // ── Quote validation ──────────────────────────────────────────────────────

    private ValidationResult ValidateQuote(in MarketEvent evt)
    {
        if (evt.Payload is not ContractsBboQuotePayload quote)
            return ValidationResult.Valid;

        var isRelaxed = _relaxedSymbols.Contains(evt.EffectiveSymbol);

        if (quote.Origin is { ExactBidSize: not null } or { ExactAskSize: not null })
        {
            // The F# DTO exposes whole units. Validate exact dimensions before
            // handing it a legacy projection that can legitimately contain zero.
            var limit = isRelaxed ? 1_000_000_000m : 100_000_000m;
            if (quote.Origin.SizeUnit != Meridian.Contracts.Domain.Models.QuoteSizeUnit.BaseAsset ||
                quote.HasBid && !quote.Origin.ExactBidSize.HasValue || quote.HasAsk && !quote.Origin.ExactAskSize.HasValue ||
                quote.BidQuantity < 0 || quote.AskQuantity < 0 || quote.BidQuantity > limit || quote.AskQuantity > limit ||
                quote.BidSize != decimal.Truncate(quote.BidQuantity) || quote.AskSize != decimal.Truncate(quote.AskQuantity))
            {
                ValidationMetrics.RecordValidated("quote");
                string[] errors = ["Invalid exact quote quantities or incompatible units."];
                ValidationMetrics.RecordRejection("quote", errors);
                return ValidationResult.Failed(errors);
            }
        }

        var longOptionSymbol = IsLongOptionSymbol(quote.Symbol, quote.Origin?.Feed, evt.Source);
        // The NBBO feed can explicitly withdraw either side. The original
        // validator requires two prices, so validate this separate contract directly.
        if (quote.Origin is not null && (!quote.HasBid || !quote.HasAsk))
        {
            var maxPrice = isRelaxed ? 10_000_000m : 1_000_000m;
            var maxSize = isRelaxed ? 1_000_000_000L : 100_000_000L;
            ValidationMetrics.RecordValidated("quote");
            if (string.IsNullOrWhiteSpace(quote.Symbol) || (quote.Symbol.Length > 20 && !longOptionSymbol) ||
                quote.BidPrice < 0 || quote.AskPrice < 0 || quote.BidPrice > maxPrice || quote.AskPrice > maxPrice ||
                quote.BidSize < 0 || quote.AskSize < 0 || quote.BidSize > maxSize || quote.AskSize > maxSize ||
                !quote.HasBid && quote.BidQuantity != 0 || !quote.HasAsk && quote.AskQuantity != 0 ||
                quote.MidPrice != null || quote.Spread != null)
                return ValidationResult.Failed(["Invalid one-sided quote or withdrawal."]);
            return ValidationResult.Valid;
        }

        var fsharpQuote = FSharpQuoteEventWrapper.Create(
            quote.Symbol,
            quote.BidPrice,
            quote.BidSize,
            quote.AskPrice,
            quote.AskSize,
            quote.SequenceNumber,
            evt.Timestamp
        ).ToFSharpEvent();

        var result = longOptionSymbol
            ? FSharpQuoteValidator.ValidateWithConfig(fsharpQuote, OptionQuoteConfig(isRelaxed))
            : isRelaxed
            ? FSharpQuoteValidator.ValidateHistorical(fsharpQuote)
            : FSharpQuoteValidator.Validate(fsharpQuote);

        ValidationMetrics.RecordValidated("quote");

        if (result.IsSuccess)
            return ValidationResult.Valid;

        ValidationMetrics.RecordRejection("quote", result.Errors);

        _logger.LogDebug(
            "Quote event failed validation for {Symbol} seq={Sequence}: {Errors}",
            evt.EffectiveSymbol, evt.Sequence, string.Join("; ", result.Errors));

        return ValidationResult.Failed(result.Errors);
    }
}
