using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Reports debt whose day count or payment frequency differs from the issuer's other securities
/// (rules IC001 and IC002). A single unusual convention is often a keying mistake no field rule can
/// see, and sometimes correct, so the finding is Info: it opens no exception case and blocks nothing.
/// <para>
/// A security is compared with the issuer's other active securities of the same class, currency and
/// coupon type (a floater pays on a different basis than a fixed bond by design). It is reported only
/// when at least <see cref="MinimumPeers"/> others declare the convention and at least
/// <see cref="MajorityShare"/> of them agree. The issuer is matched by its recorded name, ignoring
/// case and punctuation; two spellings of one issuer are two groups, never a false match.
/// </para>
/// </summary>
internal static class SecurityIssuerConventionRule
{
    public const string DayCountRuleId = "IC001";
    public const string PaymentFrequencyRuleId = "IC002";
    public const int MinimumPeers = 4;
    public const decimal MajorityShare = 0.8m;

    public static IEnumerable<DataQualityRuleViolationDto> Evaluate(
        IReadOnlyList<SecurityProjectionRecord> securities, DateTimeOffset now)
    {
        var groups = securities
            .Where(static security => security.Status == SecurityStatusDto.Active)
            .Select(static security => (Security: security, Key: PeerGroup(security)))
            .Where(static entry => entry.Key is not null)
            .GroupBy(static entry => entry.Key!, static entry => entry.Security, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var peers = group.ToArray();
            if (peers.Length <= MinimumPeers)
            {
                continue;
            }

            foreach (var violation in Outliers(peers, DayCountRuleId, "Day Count Unlike Issuer's Others", "dayCount", "day count",
                static terms => SecurityTermConventions.ReadDayCount(terms) is { } dayCount ? DayCountConventions.TermLabel(dayCount) : null, now)
                .Concat(Outliers(peers, PaymentFrequencyRuleId, "Payment Frequency Unlike Issuer's Others", "paymentFrequency", "payment frequency",
                    static terms => SecurityTermConventions.ReadPaymentFrequency(terms)?.ToString(), now)))
            {
                yield return violation;
            }
        }
    }

    private static IEnumerable<DataQualityRuleViolationDto> Outliers(
        SecurityProjectionRecord[] peers, string ruleId, string ruleName, string key, string label,
        Func<JsonElement, string?> read, DateTimeOffset now)
    {
        var declared = peers
            .Select(peer => (Peer: peer, Value: read(peer.AssetSpecificTerms)))
            .Where(static entry => entry.Value is not null)
            .ToArray();
        var others = declared.Length - 1;
        if (others < MinimumPeers)
        {
            yield break;
        }

        var majority = declared.GroupBy(static entry => entry.Value!, StringComparer.Ordinal)
            .OrderByDescending(static values => values.Count())
            .ThenBy(static values => values.Key, StringComparer.Ordinal)
            .First();
        // For a security outside the majority, every majority member is one of its "others".
        if (majority.Count() < MajorityShare * others)
        {
            yield break;
        }

        foreach (var (peer, value) in declared.Where(entry => !string.Equals(entry.Value, majority.Key, StringComparison.Ordinal)))
        {
            yield return new DataQualityRuleViolationDto(
                ruleId, ruleName, DataQualityRuleCategory.ValueConsistency, peer.SecurityId, $"assetSpecificTerms.{key}",
                $"{majority.Count()} of this issuer's {others} other active {peer.Currency} {peer.AssetClass} securities use {label} "
                + $"{majority.Key}; this one uses {value}. Check it against the offering document; it may be correct.",
                DataQualityRuleSeverity.Info, now);
        }
    }

    private static string? PeerGroup(SecurityProjectionRecord security)
    {
        if (!SecurityAssetClassCatalog.TryGet(security.AssetClass, out var descriptor)
            || !descriptor.UsesFaceValueLots
            || SecurityAssetTermsSchema.Field(descriptor.AssetClass, "dayCount") is null
            || ReadText(security.AssetSpecificTerms, "issuerName") is not { } issuer)
        {
            return null;
        }

        var issuerKey = new string(issuer.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return issuerKey.Length == 0 || string.IsNullOrWhiteSpace(security.Currency)
            ? null
            : string.Join('|', descriptor.AssetClass, security.Currency.Trim().ToUpperInvariant(),
                ReadText(security.AssetSpecificTerms, "couponType") ?? "Fixed", issuerKey);
    }

    private static string? ReadText(JsonElement terms, string key)
        => terms.ValueKind == JsonValueKind.Object
           && terms.TryGetProperty(key, out var value)
           && value.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;
}
