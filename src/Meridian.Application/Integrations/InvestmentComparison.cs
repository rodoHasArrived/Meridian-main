using System.Globalization;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;

namespace Meridian.Application.Integrations;

/// <summary>Compare observations without merging positions or inferring zero from a missing row.</summary>
internal sealed record InvestmentComparison(string? Broker, DateTimeOffset? ReadAt, string Status,
    IReadOnlyList<InvestmentComparisonRow> Rows)
{
    internal static InvestmentComparison Build(PlaidInvestmentTarget target, PlaidHoldingRead? source,
        FundAccountBrokerageSyncActivityDto? activity)
    {
        if (source is null)
            return new(null, null, "No accessible Plaid observation", []);
        if (target.BrokerLinkId is not { } id || id == Guid.Empty || activity is null ||
            activity.FundAccountId != target.FundAccountId || activity.Link.FundAccountId != target.FundAccountId ||
            activity.Status.FundAccountId != target.FundAccountId || activity.Link.LinkId != id || activity.Status.LinkId != id ||
            activity.Link.ProviderId != activity.Status.ProviderId || activity.Link.ExternalAccountId != activity.Status.ExternalAccountId ||
            activity.Link.Environment != activity.Status.Environment || !activity.Status.IsLinked ||
            activity.Status.PortfolioReceived != true || activity.Status.PositionCount != activity.Positions.Count ||
            activity.SyncedAt < activity.Link.LinkedAt || activity.PortfolioRetrievedAt < activity.Link.LinkedAt)
        {
            return new(null, null, target.BrokerLinkId is null ? "No direct broker selected" : "Current broker positions unavailable",
                source.Holdings.Select(h => Row("No broker comparison", h, null)).ToArray());
        }

        var read = activity.PortfolioRetrievedAt ?? activity.SyncedAt;
        var age = DateTimeOffset.UtcNow - read;
        var state = new List<string>();
        if (activity.Status.IsStale || age > TimeSpan.FromMinutes(30) || age < TimeSpan.Zero)
            state.Add("Stale broker observation");
        if (activity.Status.PortfolioComplete != true)
            state.Add("Broker coverage incomplete or unknown");
        if (activity.PortfolioRetrievedAt is null)
            state.Add("Sync time only");
        if ((read - source.ReadAt).Duration() > TimeSpan.FromMinutes(30))
            state.Add("Read times over 30 minutes apart");
        return new(activity.Link.ProviderId, read, state.Count == 0 ? "Broker positions received" : string.Join(" · ", state),
            Compare(source.Holdings, activity.Positions));
    }

    private static string Normalize(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;

    private static string? MajorCurrency(string? stated) =>
        ProviderCurrencyCodes.TryNormalizeMajorUnit(stated, out var code, out _) && CurrencyCodeCatalog.IsRecognized(code)
            ? code : null;

    private static InvestmentComparisonRow Row(string reason, InvestmentHoldingObservation? holding, FundAccountBrokeragePositionDto? broker)
        => new(reason, holding is null ? null : holding with { Currency = MajorCurrency(holding.Currency) },
            broker?.Symbol, broker?.Quantity.ToString(CultureInfo.InvariantCulture), MajorCurrency(broker?.Currency), broker?.Security?.SecurityId.ToString("D"));

    internal static IReadOnlyList<InvestmentComparisonRow> Compare(
        IReadOnlyList<InvestmentHoldingObservation> holdings, IReadOnlyList<FundAccountBrokeragePositionDto> positions)
    {
        var rows = new List<InvestmentComparisonRow>();
        var identifiers = holdings.SelectMany((h, i) => new[]
        {
            (Key: ("ISIN", Normalize(h.Isin)), Index: i),
            (Key: ("CUSIP", Normalize(h.Cusip)), Index: i),
            (Key: ("SYMBOL", Normalize(h.Symbol)), Index: i)
        }).Where(x => x.Key.Item2.Length != 0).ToLookup(x => x.Key, x => x.Index);

        // Resolve each side once. A many-to-one match is ambiguous even when quantities happen to agree.
        var candidates = new List<(int Holding, int Broker, bool Symbol, bool Conflict)>();
        for (var i = 0; i < positions.Count; i++)
        {
            var position = positions[i];
            var kind = Normalize(position.Security?.MatchedIdentifierKind);
            var value = Normalize(position.Security?.MatchedIdentifierValue);
            var strong = kind is "ISIN" or "CUSIP" && value.Length > 0;
            var matches = strong ? identifiers[(kind, value)] : [];
            var symbolOnly = !matches.Any();
            if (symbolOnly)
                matches = identifiers[("SYMBOL", Normalize(position.Symbol))];
            foreach (var match in matches)
            {
                var h = holdings[match];
                var other = kind == "ISIN" ? h.Isin : h.Cusip;
                candidates.Add((match, i, symbolOnly, strong && symbolOnly && !string.IsNullOrWhiteSpace(other)));
            }
        }
        var byHolding = candidates.ToLookup(c => c.Holding);
        var byBroker = candidates.ToLookup(c => c.Broker);
        var paired = new HashSet<int>();
        for (var i = 0; i < holdings.Count; i++)
        {
            var holding = holdings[i];
            var found = byHolding[i].ToArray();
            if (found.Length == 0)
            {
                rows.Add(Row(string.IsNullOrWhiteSpace(holding.Symbol) ? "Unresolved identifier" : "Plaid observation only", holding, null));
                continue;
            }
            var match = found[0];
            if (found.Length > 1 || byBroker[match.Broker].Skip(1).Any() || match.Conflict)
            {
                rows.Add(Row(match.Conflict ? "Conflicting identifiers" : "Ambiguous identifier", holding, null));
                continue;
            }
            var position = positions[match.Broker];
            paired.Add(match.Broker);
            var sourceCurrency = MajorCurrency(holding.Currency);
            var brokerCurrency = MajorCurrency(position.Currency);
            var classification = sourceCurrency is null || brokerCurrency is null
                ? "Currency not reported or ambiguous" : sourceCurrency != brokerCurrency
                    ? "Currency differs" : holding.Quantity == position.Quantity ? "Same quantity" : "Quantity differs";
            rows.Add(Row(match.Symbol ? classification + " (symbol only)" : classification, holding, position));
        }
        for (var i = 0; i < positions.Count; i++)
        {
            if (!paired.Contains(i))
                rows.Add(Row(byBroker[i].Any() ? "Ambiguous or conflicting identifier" : "Broker observation only", null, positions[i]));
        }
        return rows;
    }
}
