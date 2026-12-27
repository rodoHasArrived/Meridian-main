using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Restricted, reviewed numeric projections. Never a live capture facility, entitlement
/// checker, general secret scanner, or legal decision engine. No account or order recording
/// is admitted. Caller supplies a synthetic substitute and a fixed review-as-of date.</summary>
internal static class ReviewedResponseReplay
{
    public const string DailyBar = "daily-bar";
    public const string OptionQuote = "option-quote";
    public const string EconomicRate = "economic-rate";
    public const string CorporateDividend = "corporate-dividend";

    public sealed record Approval(string Provider, string LicenseEvidence, string ReviewReference,
        bool RedistributionAllowed, DateOnly? ValidThrough = null, IReadOnlyList<string>? AllowedFormats = null,
        bool DerivedValuesAllowed = false, bool CaptureAuthorized = false, bool SanitizationReviewed = false,
        DateOnly? CapturedOn = null, string? SourceSchemaRevision = null);

    public sealed record Replay(string Body, string Origin, string? ReviewReference,
        string? LicenseEvidenceDigest = null, string? Format = null,
        string? SourceProvider = null, string? SourceSchemaRevision = null);

    public static Replay ImportDailyBar(string recordedBody, Approval? approval, string syntheticSubstitute, DateOnly reviewAsOf)
        => Import(DailyBar, recordedBody, approval, syntheticSubstitute, reviewAsOf);

    public static Replay Import(string format, string recordedBody, Approval? approval, string syntheticSubstitute, DateOnly reviewAsOf)
    {
        Replay Substitute() => new(SafeSubstitute(format, syntheticSubstitute), "synthetic-substitute", null, Format: SafeFormat(format));
        if (format is not (DailyBar or OptionQuote or EconomicRate or CorporateDividend)
            || approval is not { RedistributionAllowed: true, DerivedValuesAllowed: true, CaptureAuthorized: true, SanitizationReviewed: true }
            || approval.ValidThrough is not { } expires || expires < reviewAsOf || reviewAsOf == default
            || approval.CapturedOn is not { } captured || captured == default || captured > reviewAsOf
            || !CertificationReportStore.SafeToken(approval.SourceSchemaRevision)
            || approval.AllowedFormats?.Contains(format, StringComparer.Ordinal) != true
            || approval.AllowedFormats.Count > 4 || !CertificationReportStore.SafeToken(approval.Provider)
            || string.IsNullOrWhiteSpace(approval.LicenseEvidence) || approval.LicenseEvidence.Length > 2048
            || string.IsNullOrWhiteSpace(approval.ReviewReference) || approval.ReviewReference.Length > 2048
            || recordedBody is null || Encoding.UTF8.GetByteCount(recordedBody) > 1_000_000)
            return Substitute();
        try
        {
            using var doc = JsonDocument.Parse(recordedBody);
            var row = doc.RootElement;
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != row.EnumerateObject().Count())
                return Substitute();
            object? projection = format switch
            {
                DailyBar => ProjectDailyBar(row),
                OptionQuote => ProjectOptionQuote(row),
                EconomicRate => ProjectRate(row),
                CorporateDividend => ProjectDividend(row),
                _ => null
            };
            return projection is null ? Substitute() : new(JsonSerializer.Serialize(projection),
                "reviewed-projection", Digest(approval.ReviewReference), Digest(approval.LicenseEvidence), format,
                approval.Provider, approval.SourceSchemaRevision);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return Substitute();
        }
    }

    /// <summary>All pages/messages share one reviewed schema and rights scope. One rejected frame
    /// makes the entire sequence synthetic; partial licensed/unlicensed replay is never admitted.</summary>
    public static IReadOnlyList<Replay> ImportSequence(string format, IReadOnlyList<string> recordedBodies,
        Approval? approval, IReadOnlyList<string> syntheticSubstitutes, DateOnly reviewAsOf)
    {
        if (recordedBodies.Count is < 1 or > 64 || recordedBodies.Count != syntheticSubstitutes.Count
            || recordedBodies.Any(x => x is null) || recordedBodies.Sum(x => (long)Encoding.UTF8.GetByteCount(x)) > 8_000_000
            || syntheticSubstitutes.Sum(x => x is null ? 0 : (long)Encoding.UTF8.GetByteCount(x)) > 8_000_000)
            throw new ArgumentException("Replay sequence must be bounded and have one synthetic substitute per frame.");
        var frames = recordedBodies.Select((body, index) => Import(format, body, approval, syntheticSubstitutes[index], reviewAsOf)).ToArray();
        return frames.All(x => x.Origin == "reviewed-projection") ? frames
            : syntheticSubstitutes.Select(body => new Replay(SafeSubstitute(format, body), "synthetic-substitute", null, Format: SafeFormat(format))).ToArray();
    }

    private static string SafeFormat(string format) => format is DailyBar or OptionQuote or EconomicRate or CorporateDividend ? format : "unsupported";

    private static string SafeSubstitute(string format, string body)
    {
        if (body is null || Encoding.UTF8.GetByteCount(body) > 1_000_000)
            return "{}";
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
            var row = document.RootElement;
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != row.EnumerateObject().Count())
                return "{}";
            if (!row.EnumerateObject().Any())
                return "{}";
            if (!row.TryGetProperty("synthetic", out var marker) || marker.ValueKind != JsonValueKind.True)
                return "{}";
            if (row.EnumerateObject().Count() == 1)
                return "{\"synthetic\":true}";
            object? projection = format switch
            {
                DailyBar => ProjectDailyBar(row),
                OptionQuote => ProjectOptionQuote(row),
                EconomicRate => ProjectRate(row),
                CorporateDividend => ProjectDividend(row),
                _ => null
            };
            return projection is null ? "{\"synthetic\":true}" : JsonSerializer.Serialize(projection);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return "{}";
        }
    }

    private static object? ProjectDailyBar(JsonElement row)
    {
        var open = row.GetProperty("o").GetDecimal();
        var high = row.GetProperty("h").GetDecimal();
        var low = row.GetProperty("l").GetDecimal();
        var close = row.GetProperty("c").GetDecimal();
        var volume = row.GetProperty("v").GetInt64();
        return low <= 0 || high < Math.Max(open, close) || low > Math.Min(open, close) || volume < 0
            ? null : new { symbol = "ZZSYN-REPLAY", o = open, h = high, l = low, c = close, v = volume };
    }

    private static object? ProjectOptionQuote(JsonElement row)
    {
        var bid = OptionalNumber(row, "bid");
        var ask = OptionalNumber(row, "ask");
        var strike = row.GetProperty("strike").GetDecimal();
        var multiplier = row.GetProperty("multiplier").GetInt32();
        var right = row.GetProperty("right").GetString();
        if (strike <= 0 || multiplier <= 0 || right is not ("call" or "put") ||
            bid is < 0 || ask is < 0 || (bid.HasValue && ask.HasValue && ask < bid))
            return null;
        // Original expiry and root are not redistributed. This projection supplies a synthetic
        // date only to the fixture; it is not native contract identity or contractual authority.
        return new { symbol = "ZZSYN-OPTION", expiration = "2027-12-17", strike, multiplier, right, bid, ask };
    }

    private static object? ProjectRate(JsonElement row)
    {
        var value = row.GetProperty("value").GetDecimal();
        var unit = row.GetProperty("unit").GetString();
        return unit is not ("percent" or "annual-fraction" or "index-level") || (unit == "index-level" && value <= 0)
            ? null : new { series = "ZZSYN-RATE", date = "2026-03-02", value, unit };
    }

    private static object? ProjectDividend(JsonElement row)
    {
        var amount = row.GetProperty("amount").GetDecimal();
        var currency = row.GetProperty("currency").GetString();
        if (amount < 0 || currency is not ("USD" or "EUR" or "GBP" or "CAD"))
            return null;
        return new { symbol = "ZZSYN-DIVIDEND", ex_date = "2026-03-02", amount, currency };
    }

    private static decimal? OptionalNumber(JsonElement row, string name)
        => !row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ? null : value.GetDecimal();

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
