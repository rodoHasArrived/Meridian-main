using System.Globalization;
using Meridian.Contracts.Operations;
using Meridian.DataIntegration.Credentials;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Says whether a vendor still answers historical requests made with a connection's own key. It states the
/// last answer and the last refusal with their times, and never turns a refusal into a reason the vendor
/// did not give: a 403 can be the plan, the symbol or the dates asked for.
/// </summary>
public static class ProviderHistoricalAccessVerdict
{
    /// <summary>A last word older than this is marked stale. Most hosts ask for daily history once a day.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    internal const string NothingObserved =
        "No historical request with this connection's key has been answered or refused since this host started, so whether the vendor allows it is unknown.";

    public static IReadOnlyList<HistoricalAccessObservation> Read(ProviderHistoricalAccessLog log, string tenantId, string providerFamilyId, string connectionId)
        => log.ForConnection(ProviderProvenanceLabels.ConnectionId(
            ProviderCredentialCatalog.NormalizeProviderId(providerFamilyId), tenantId, connectionId));

    public static bool Covers(ProviderCapabilityKind capability)
        => capability is ProviderCapabilityKind.HistoricalBars or ProviderCapabilityKind.HistoricalQuotes or ProviderCapabilityKind.HistoricalTrades;

    public static (string Entitlement, string Reason, DateTimeOffset? LastAnswered, bool Stale) Describe(
        ProviderCapabilityKind capability, IReadOnlyList<HistoricalAccessObservation> observations, DateTimeOffset now)
    {
        var own = observations.Where(observation => observation.Capability == capability).ToArray();
        if (own.Length == 0)
            return (ProviderConnectionEntitlementReportBuilder.NotApplicable, NothingObserved, null, false);

        var refused = own.Where(static observation => observation.IsRefused).ToArray();
        var entitlement = refused.Length == 0 ? ProviderConnectionEntitlementReportBuilder.VendorAnswered
            : refused.Length == own.Length ? ProviderConnectionEntitlementReportBuilder.VendorRefused
            : ProviderConnectionEntitlementReportBuilder.VendorRefusedSome;
        // A refusal is the finding, so its age decides. Otherwise the most recent answer does.
        var decisive = refused.Length > 0
            ? refused.Max(static observation => observation.RefusedAt!.Value)
            : own.Max(static observation => observation.AnsweredAt!.Value);
        var stale = now - decisive > StaleAfter || decisive > now;
        var reason = string.Join(" ", own.Select(Sentence));
        if (stale)
            reason += " That is more than 24 hours old or dated in the future, so it is what the vendor last said and not what it says now.";
        return (entitlement, reason, own.Max(static observation => observation.AnsweredAt), stale);
    }

    private static string Sentence(HistoricalAccessObservation observation)
    {
        var request = observation.Request == "history" ? "price history" : observation.Request;
        if (observation.IsRefused)
        {
            var before = observation.AnsweredAt is { } answered
                ? $"It was last answered at {Format(answered)}."
                : "It has not been answered since this host started.";
            return $"The last request for {request} was refused at {Format(observation.RefusedAt!.Value)}: {Why(observation.Refusal)} {before}";
        }

        var earlier = observation.RefusedAt is { } refusedAt
            ? $" An earlier one was refused at {Format(refusedAt)}: {Why(observation.Refusal)}"
            : string.Empty;
        return $"The last request for {request} was answered at {Format(observation.AnsweredAt!.Value)}.{earlier}";
    }

    private static string Why(HistoricalAccessRefusal? refusal) => refusal switch
    {
        HistoricalAccessRefusal.CredentialsRefused => "the vendor did not accept the key.",
        HistoricalAccessRefusal.PlanLimit => "the vendor said the plan does not include it.",
        _ => "the vendor said it is not permitted, which can be the plan, the symbol or the dates asked for."
    };

    private static string Format(DateTimeOffset value)
        => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
