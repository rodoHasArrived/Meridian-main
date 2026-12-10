using System.Text.Json;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

/// <summary>Restricted import of reviewed daily OHLCV recordings. No live capture or raw-body persistence.
/// Unknown rights, unreviewed content, and unsupported shapes use an explicitly synthetic substitute.</summary>
internal static class ReviewedResponseReplay
{
    public sealed record Approval(string Provider, string LicenseEvidence, string ReviewReference, bool RedistributionAllowed);
    public sealed record Replay(string Body, string Origin, string? ReviewReference);

    public static Replay ImportDailyBar(string recordedBody, Approval? approval, string syntheticSubstitute)
    {
        if (approval is not { RedistributionAllowed: true } || string.IsNullOrWhiteSpace(approval.Provider)
            || string.IsNullOrWhiteSpace(approval.LicenseEvidence) || string.IsNullOrWhiteSpace(approval.ReviewReference)
            || recordedBody.Length > 1_000_000)
            return new(syntheticSubstitute, "synthetic-substitute", null);
        try
        {
            using var doc = JsonDocument.Parse(recordedBody);
            var row = doc.RootElement;
            // Explicit projection; no arbitrary strings, unknown fields, headers, URLs, cookies, tokens,
            // original symbols, or account identifiers can travel from the captured response.
            var open = row.GetProperty("o").GetDecimal();
            var high = row.GetProperty("h").GetDecimal();
            var low = row.GetProperty("l").GetDecimal();
            var close = row.GetProperty("c").GetDecimal();
            var volume = row.GetProperty("v").GetInt64();
            if (low <= 0 || high < Math.Max(open, close) || low > Math.Min(open, close) || volume < 0)
                return new(syntheticSubstitute, "synthetic-substitute", null);
            return new(JsonSerializer.Serialize(new { symbol = "ZZSYN-REPLAY", o = open, h = high, l = low, c = close, v = volume }),
                "reviewed-projection", approval.ReviewReference);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            return new(syntheticSubstitute, "synthetic-substitute", null);
        }
    }
}
