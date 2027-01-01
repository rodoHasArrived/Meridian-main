using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Shared;
using AggregateTimeframe = Meridian.Domain.Models.AggregateTimeframe;

namespace Meridian.Infrastructure.Adapters.Alpaca;

public partial class AlpacaMarketDataClient
{
    internal Uri EquityEndpoint => AlpacaEndpoints.WssUri(Options.UseSandbox, Options.EquitiesFeed);

    private volatile bool _controlRefused;

    private static int ControlCode(JsonElement element) =>
        element.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var parsed) ? parsed : 0;

    // An explicit denial is terminal even if the same batch reports a transient error.
    private static int ControlPriority(JsonElement element) => ControlCode(element) switch
    {
        409 => 5,
        402 => 4,
        401 => 3,
        400 or 403 or 405 or 410 or 412 or 413 => 2,
        406 => 1,
        _ => 0
    };

    // Only 409 explicitly says the subscription lacks access to this data source.
    private static StreamControlRejection ClassifyRejection(int code) => code switch
    {
        401 => StreamControlRejection.NotAuthenticated,
        402 => StreamControlRejection.AuthenticationFailed,
        405 => StreamControlRejection.SymbolLimit,
        406 => StreamControlRejection.ConnectionLimit,
        409 => StreamControlRejection.InsufficientSubscription,
        410 => StreamControlRejection.InvalidChannel,
        _ => StreamControlRejection.Other
    };

    private void RejectAmbiguousControl()
    {
        RecordParseFailure();
        RefuseControl(new JsonException("Alpaca control message contains duplicate fields."));
    }

    private void RefuseControl(Exception error)
    {
        lock (_controlSync)
        {
            _controlRefused = _connectionGeneration != 0;
            if (_pendingSubscription?.Completion.TrySetException(error) == true)
                return;
            _subscriptionsInitialized = false;
            if (_pendingSubscription is { } pending)
                pending.Invalidated = true;
        }
        ReportConnectionFailureAsync(error).ObserveException(Log, "Alpaca rejected control frame");
    }

    private bool HasChannelProof(JsonElement element, string? kind)
    {
        // Recorded parser fixtures have no transport or subscription state.
        if (Volatile.Read(ref _connectionGeneration) == 0)
            return true;
        var channel = kind switch
        {
            "t" or "c" or "x" => "trades",
            "q" => "quotes",
            "b" => "bars",
            "u" => "updatedBars",
            "d" => "dailyBars",
            _ => null
        };
        if (channel is null)
            return true;
        lock (_controlSync)
        {
            // An acknowledgment and its first tick can share a frame. The receive
            // loop can also run before the waiter has committed that snapshot.
            var state = _pendingSubscription is { Invalidated: false, Completion.Task.IsCompletedSuccessfully: true } pending
                ? pending.Expected : _subscriptionsInitialized ? _sentSubscriptions : null;
            return !_controlRefused && state != null && state.TryGetValue(channel, out var symbols) &&
                element.TryGetProperty("S", out var symbol) && symbol.ValueKind == JsonValueKind.String &&
                (symbols.Contains(symbol.GetString()!) || symbols.Contains("*"));
        }
    }

    // Control messages have already been examined as one complete frame. Data
    // admission cannot complete, fault or cancel a pending subscription waiter.
    private void AdmitElement(JsonElement element, bool admitted, bool inspectNames)
    {
        string? kind = null;
        string? symbol = null;
        try
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new JsonException();
            if (admitted && inspectNames && StreamControlFields.HasAmbiguousNames(element))
            {
                kind = "ambiguous";
                throw new JsonException();
            }
            kind = StreamControlFields.ReadToken(element, "T"u8) ?? throw new JsonException("Missing or invalid Alpaca message type.");
            if (kind is not ("success" or "error" or "subscription") &&
                (!admitted || _canPublish?.Invoke() == false || !HasChannelProof(element, kind)))
            {
                _tradeCollector.RecordUncommitted(MarketDataSources.Alpaca,
                    element.TryGetProperty("S", out var ticker) && ticker.ValueKind == JsonValueKind.String ? ticker.GetString() : null,
                    element.GetRawText());
                return;
            }
            if (ProviderId is "alpaca-options-stream" or "alpaca-crypto-stream" && kind is "t" or "q")
            {
                symbol = RequiredText(element, "S");
                var time = SourceTime(element);
                if (time == default || time > DateTimeOffset.UtcNow.AddMinutes(5))
                    throw new JsonException();
                if (kind == "t" && (element.GetProperty("p").GetDecimal() <= 0 ||
                    (ProviderId == "alpaca-crypto-stream" ? element.GetProperty("i").GetInt64() <= 0 : element.GetProperty("s").GetInt64() <= 0)))
                    throw new JsonException();
                if (kind == "q" && (element.GetProperty("bp").GetDecimal() < 0 || element.GetProperty("ap").GetDecimal() < 0))
                    throw new JsonException();
                if (ProviderId == "alpaca-options-stream")
                {
                    if (kind == "t")
                        ValidateOptionalVenue(element, "x");
                    else
                    {
                        ValidateOptionalVenue(element, "bx");
                        ValidateOptionalVenue(element, "ax");
                    }
                }
            }
            if (ProviderId == "alpaca" && kind is "t" or "q" or "c" or "x" or "b" or "u" or "d")
            {
                symbol = RequiredText(element, "S");
                var time = SourceTime(element);
                if (time == default || time > DateTimeOffset.UtcNow.AddMinutes(5))
                    throw new JsonException();
                if (kind == "t")
                {
                    // Without the native ID this equity print could survive a cancel
                    // on disk but disappear from the next live session rebuild.
                    if (element.GetProperty("i").GetInt64() <= 0)
                        throw new JsonException();
                    if (element.TryGetProperty("c", out var conditions) && (conditions.ValueKind != JsonValueKind.Array ||
                        conditions.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.String)))
                        throw new JsonException();
                    if (element.TryGetProperty("z", out _))
                        _ = RequiredText(element, "z");
                    if (element.TryGetProperty("x", out _))
                        _ = RequiredText(element, "x");
                }
                // Some official prices carry zero size. Only the report path
                // in HandleMessage may consume such a row.
                if (kind == "t" && (element.GetProperty("p").GetDecimal() <= 0 || element.GetProperty("s").GetInt64() < 0))
                    throw new JsonException();
                if (kind == "q" && (element.GetProperty("bp").GetDecimal() < 0 || element.GetProperty("ap").GetDecimal() < 0 ||
                    element.GetProperty("ap").GetDecimal() > 0 && element.GetProperty("bp").GetDecimal() > element.GetProperty("ap").GetDecimal() ||
                    element.GetProperty("bs").GetInt64() < 0 || element.GetProperty("as").GetInt64() < 0))
                    throw new JsonException();
            }
            HandleMessage(element);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or OverflowException)
        {
            RecordParseFailure();
            var safeKind = kind is "t" or "q" or "c" or "x" or "b" or "u" or "d" ? kind : "unknown";
            Log.Warning("Rejected Alpaca {Kind} element ({Reason}). Coverage uncertain", safeKind, error.GetType().Name);
            _tradeCollector.RejectObservation(MarketDataSources.Alpaca, safeKind, symbol);
        }
    }

    private static void ValidateOptionalVenue(JsonElement message, string key)
    {
        if (message.TryGetProperty(key, out var code) && code.ValueKind != JsonValueKind.Null)
            _ = RequiredText(message, key);
    }

    private static string RequiredText(JsonElement message, string key)
    {
        var text = message.GetProperty(key).GetString();
        return !string.IsNullOrWhiteSpace(text) && text.Length <= 50 && !text.Any(char.IsControl) && !text.Contains('|')
            ? text : throw new JsonException("Invalid source identifier.");
    }

    private static DateTimeOffset SourceTime(JsonElement message) => AlpacaObservationTime.TryRead(message, out var time, out _)
        ? time : throw new JsonException("Invalid source time.");

    private void HandleAmendment(JsonElement message, string kind)
    {
        var time = SourceTime(message);
        var symbol = RequiredText(message, "S");
        var venue = RequiredText(message, "x");
        var tape = message.TryGetProperty("z", out _) ? RequiredText(message, "z") : null;
        var correction = kind == "c";
        var original = message.GetProperty(correction ? "oi" : "i").GetInt64();
        var price = message.GetProperty(correction ? "op" : "p").GetDecimal();
        var size = message.GetProperty(correction ? "os" : "s").GetInt64();
        var action = correction ? "correction" : RequiredText(message, "a");
        long? replacement = correction ? message.GetProperty("ci").GetInt64() : null;
        decimal? newPrice = correction ? message.GetProperty("cp").GetDecimal() : null;
        long? newSize = correction ? message.GetProperty("cs").GetInt64() : null;
        if (price <= 0 || size < 0 || original <= 0 || replacement <= 0 || replacement == original ||
            newPrice <= 0 || newSize < 0 || !correction && action is not ("C" or "E") ||
            time == default || time > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new JsonException("Invalid trade amendment.");

        static string[]? Conditions(JsonElement row, string key) => row.TryGetProperty(key, out var conditions)
            ? conditions.EnumerateArray().Select(c => c.GetString() ?? throw new JsonException()).ToArray() : null;

        var originalId = original.ToString(CultureInfo.InvariantCulture);
        var replacementId = replacement?.ToString(CultureInfo.InvariantCulture);
        var originalConditions = Conditions(message, "oc");
        var replacementConditions = Conditions(message, "cc");
        var originalReport = AlpacaPriceReports.Classify(Options.Feed, venue, tape, originalId, originalConditions);
        var correctedReport = AlpacaPriceReports.Classify(Options.Feed, venue, tape, replacementId, replacementConditions);
        if (size == 0 && originalReport is null || newSize == 0 && correctedReport is null)
            throw new JsonException("A stock execution requires positive size.");

        var amendment = new TradeAmendment(time, symbol, Options.Feed, UsEquityTradeDate.ResolveAlpaca(time), venue, tape,
            originalId, price, size, originalConditions, action, replacementId, newPrice, newSize, replacementConditions)
        {
            ReportingFacilityCode = ReadUtpFacility(message, Options.Feed, venue, tape),
            CorrectedPriceReport = correctedReport
        };
        var observation = correction ? "correction" : "cancellation";
        if (RejectForDataQuality(observation, ProviderDataQualityValidator.ValidateObservationClock(
            ProviderId, symbol, time, _validationProfile, enforceLatency: false)))
        {
            _tradeCollector.RejectObservation(MarketDataSources.Alpaca, observation, symbol);
            return;
        }
        _tradeCollector.OnAmendment(MarketDataSources.Alpaca, amendment);
    }

    private void HandleBar(JsonElement message, string kind)
    {
        var symbol = RequiredText(message, "S");
        if (!Subscriptions.HasSubscription(symbol, "trades") && !Subscriptions.HasSubscription("*", "trades"))
            return;
        var start = SourceTime(message);
        var daily = kind == "d";
        var end = daily ? start.AddDays(1) : start.AddMinutes(1);
        var bar = new AggregateBar(symbol, start, end,
            message.GetProperty("o").GetDecimal(), message.GetProperty("h").GetDecimal(),
            message.GetProperty("l").GetDecimal(), message.GetProperty("c").GetDecimal(),
            message.GetProperty("v").GetInt64(), message.GetProperty("vw").GetDecimal(),
            message.GetProperty("n").GetInt32(), daily ? AggregateTimeframe.Day : AggregateTimeframe.Minute,
            MarketDataSources.Alpaca)
        { Feed = Options.Feed, IsPartial = daily };
        // A daily update is a partial window. It is observed before the nominal end.
        if (start == default || start > DateTimeOffset.UtcNow.AddMinutes(5) || bar.Vwap < 0 || bar.TradeCount < 0)
            throw new JsonException("Invalid equity bar.");
        var issues = daily
            ? ProviderDataQualityValidator.ValidateObservationClock(ProviderId, symbol, start,
                _validationProfile, enforceLatency: false)
            : ProviderDataQualityValidator.ValidateAggregate(ProviderId, bar, profile: _validationProfile);
        if (RejectForDataQuality("aggregate", issues))
        {
            _tradeCollector.RejectObservation(MarketDataSources.Alpaca, kind, symbol);
            return;
        }
        if (!_tradeCollector.PublishBar(bar, daily ? start : end))
            _tradeCollector.RecordUnpublishedBar(bar);
    }
}

/// <summary>Recognize US equity price reports across Alpaca's stock trade routes.</summary>
internal static class AlpacaPriceReports
{
    internal static bool IsReportCondition(string code) => code is "M" or "Q" or "9";

    public static EquityPriceReportKind? Classify(string feed, string? venue, string? tape, string? id,
        string[]? conditions)
    {
        if (conditions is null || !UsEquityTradeDate.IsAlpacaStockFeed(feed) ||
            !Array.Exists(conditions, IsReportCondition))
            return null;

        if (EquityPriceReport.ClassifyAlpaca(tape, conditions) is not { } kind ||
            conditions.Count(IsReportCondition) != 1 ||
            conditions.Any(static c => c.Length != 1 || char.IsControl(c[0])) ||
            venue is not { Length: 1 } || char.IsWhiteSpace(venue[0]) || char.IsControl(venue[0]) ||
            string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl))
            throw new JsonException("Invalid official equity price report.");
        return kind;
    }

    public static EquityPriceReport? Read(string feed, string symbol, DateTimeOffset timestamp, byte remainder,
        string? venue, string? tape, string? id, string[]? conditions, decimal price, long size, bool historical,
        string? reportingFacility = null, string? update = null)
    {
        if (Classify(feed, venue, tape, id, conditions) is not { } kind)
            return null;
        if (price <= 0 || size < 0)
            throw new JsonException("Invalid official equity price.");
        return new(timestamp, symbol, kind, feed, venue!, tape!, id!, price, size, conditions!, remainder,
            historical, reportingFacility, update);
    }
}

/// <summary>Decode the same RFC 3339 source clock on the wire and during historical retrieval.</summary>
internal static class AlpacaObservationTime
{
    public static bool TryRead(JsonElement observation, out DateTimeOffset timestamp, out byte remainder)
    {
        timestamp = default;
        remainder = 0;
        // JsonElement truncates at one tick. Rounding an eight- or nine-digit
        // fraction could advance the observation into the next trading date.
        if (!observation.TryGetProperty("t", out var value) || value.ValueKind != JsonValueKind.String ||
            !value.TryGetDateTimeOffset(out timestamp))
            return false;

        var text = value.GetString()!;
        if (text.Length < 20 || text[10] != 'T' ||
            !(text[^1] == 'Z' || text.Length >= 25 && text[^6] is '+' or '-' && text[^3] == ':'))
            return false;
        if (text[19] != '.')
            return true;
        var fraction = text.AsSpan(20, text.Length - 20 - (text[^1] == 'Z' ? 1 : 6));
        if (fraction.Length > 9)
            return false;
        if (fraction.Length >= 8)
            remainder = (byte)((fraction[7] - '0') * 10 + (fraction.Length == 9 ? fraction[8] - '0' : 0));
        return true;
    }
}
