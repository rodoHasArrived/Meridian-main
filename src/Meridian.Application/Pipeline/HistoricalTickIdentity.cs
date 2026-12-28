using System.Globalization;
using System.Text;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.Pipeline;

/// <summary>
/// The ledger already scopes keys by source, symbol and event type. A row number
/// assigned during a historical request has no meaning in a different request.
/// </summary>
internal static class HistoricalTickIdentity
{
    public static bool IsAlpaca(string source) =>
        string.Equals(source, MarketDataSources.Alpaca, StringComparison.OrdinalIgnoreCase);

    public static string Trade(HistoricalTrade print)
    {
        // Preserve the stored key for feeds with a provider sequence (Polygon).
        if (print.Origin is { } native && !IsAlpaca(print.Source))
            return Sha256Digest.ComputeUtf8(FormattableString.Invariant(
                $"tick:v1|{native.Feed}|{native.TradingDate:yyyyMMdd}|{native.Exchange?.Id}|{native.ReportingFacilityId}|{print.TradeId.Length}:{print.TradeId}|{native.SipNanoseconds}|{print.SequenceNumber}|{print.Price:G29}|{print.Size}|{print.ExactSize:G29}"));

        // Unstamped historical payloads stay in a separate namespace. Their
        // local placeholders describe retained content, never provider IDs.
        var id = print.TradeId;
        var feed = print.Origin?.Feed;
        var facility = print.Origin?.ReportingFacilityCode;
        var key = new StringBuilder();
        key.Append(CultureInfo.InvariantCulture, $"tick:v2|{feed?.Length}:{feed}|{print.Origin?.TradingDate:yyyyMMdd}|{print.Timestamp.UtcTicks}|{print.NanosecondRemainder}");
        key.Append(CultureInfo.InvariantCulture, $"|{print.TradeIdSource}|{id.Length}:{id}|{print.Exchange?.Length}:{print.Exchange}|{print.Tape?.Length}:{print.Tape}");
        key.Append(CultureInfo.InvariantCulture, $"|{print.ArrivalId?.Length}:{print.ArrivalId}|{facility?.Length}:{facility}|{print.ProviderUpdate?.Length}:{print.ProviderUpdate}");
        key.Append(CultureInfo.InvariantCulture, $"|{print.Price:G29}|{print.Size}|{print.ExactSize:G29}|{print.Conditions?.Length}");
        if (print.Conditions is { } codes)
        {
            foreach (var code in codes)
                key.Append(CultureInfo.InvariantCulture, $":{code?.Length}:{code}");
        }
        return Sha256Digest.ComputeUtf8(key.ToString());
    }

    // Use the same clock, venue, condition and size rules as the streaming book.
    public static string Quote(HistoricalQuote quote) =>
        new BboQuotePayload(quote.Timestamp, quote.Symbol, quote.BidPrice, quote.BidSize,
            quote.AskPrice, quote.AskSize, MidPrice: null, Spread: null, SequenceNumber: 0)
        {
            Origin = new QuoteOrigin(quote.Feed ?? "", quote.SizeUnit, null, null, null, null, null, null)
            {
                BidExchangeCode = quote.BidExchange,
                AskExchangeCode = quote.AskExchange,
                RawConditions = quote.Conditions,
                TapeCode = quote.Tape,
                NanosecondRemainder = quote.NanosecondRemainder
            }
        }.NativeIdentity()!;
}
