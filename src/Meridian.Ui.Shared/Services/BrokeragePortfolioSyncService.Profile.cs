using Meridian.Application.ProviderRouting;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class BrokeragePortfolioSyncService
{
    // ResolveLinkAsync can infer an account from its display code. Only an explicit current
    // pointer can attest a profile. Do not seed legacy link history during a profile read.
    internal async Task<ProfileBrokerDto?> ReadProfileBrokerAsync(Guid id, IReadOnlySet<Guid> peers,
        AccountBalanceSnapshotDto? balance, DateTimeOffset now, List<string> notices, CancellationToken ct)
    {
        var link = await LoadLinkAsync(id, ct).ConfigureAwait(false);
        if (link?.LinkId is not { } linkId || linkId == Guid.Empty || link.LinkedAt > now ||
            link.ComparisonScope is not null || ComparisonProvider(link.ProviderId))
        {
            notices.Add("No verified broker link for account permissions. Inferred and comparison-only links are excluded.");
            return null;
        }

        // Read only the explicit link headers. Fetch a full report for the selected account alone.
        var links = new List<BrokerReportedAccountStateDto> { BrokerReportedAccountState.NotReported(id, link, now) };
        foreach (var peer in peers)
        {
            ct.ThrowIfCancellationRequested();
            if (peer != id && await LoadLinkAsync(peer, ct).ConfigureAwait(false) is { ComparisonScope: null } other &&
                !ComparisonProvider(other.ProviderId))
                links.Add(BrokerReportedAccountState.NotReported(peer, other, now));
        }
        if (BrokerFinancingCapacity.GroupSameAccount(links).Any(group => group.Length > 1 && group.Any(row => row.FundAccountId == id)))
        {
            notices.Add("Multiple accounts in this fund share a broker link. Permissions are unknown.");
            return null;
        }

        bool? matches = balance?.Source?.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase) == true
            ? WasReadThrough(balance, link, beforeAnyRelink: false) : null;
        var broker = new ProfileBrokerDto(linkId, link.ProviderId, link.Environment, link.LinkedAt, link.AccountKind, null, matches);
        var evidence = await GetAccountingEvidenceAsync(id, ct).ConfigureAwait(false);
        if (evidence is null || !SameLink(link, evidence.Link) || IsComparisonEvidence(evidence) ||
            evidence.AccountState is not { ReportedAt: { } reported } state ||
            state.Environment is not null && state.Environment != link.Environment ||
            state.SyncedAt != evidence.SyncedAt || state.SyncedAt < link.LinkedAt)
        {
            notices.Add("No matching report for the current broker link. Permissions are unknown.");
            return broker;
        }

        var future = BrokerObservationFreshness.IsFutureDated(reported, now)
            || BrokerObservationFreshness.IsFutureDated(state.SyncedAt, now);
        var freshness = future ? BrokerObservationFreshnessDto.Stale : BrokerObservationFreshness.Classify(reported, now, StaleAfter);
        if (freshness != BrokerObservationFreshnessDto.Current)
            notices.Add(future ? "The broker report has a future timestamp." : "Broker permissions are from a stale report.");
        if (!state.IsComplete)
            notices.Add("The broker report is incomplete. Only reported fields are shown.");

        return broker with { Report = DescribeProfileReport(state, reported, freshness) };
    }

    internal static ProfileBrokerReportDto DescribeProfileReport(BrokerReportedAccountStateDto state,
        DateTimeOffset reported, BrokerObservationFreshnessDto freshness)
    {
        // A gap in the monetary evidence must not erase an independent restriction.
        var currency = string.IsNullOrWhiteSpace(state.Currency) ? null : state.Currency;
        string? Money(decimal? amount) => currency is null ? null : PhysicalAccountProfileQuery.Amount(amount);
        return new(reported, state.SyncedAt, freshness, state.IsComplete, state.MarginRegime,
            state.TradingBlocked, state.TransfersBlocked, state.AccountBlocked, state.ShortingEnabled,
            state.OptionsApprovedLevel, state.OptionsTradingLevel, state.Restrictions is { Count: > 0 } ? state.Restrictions.Count : null,
            currency, Money(state.SettledCash), Money(state.UnsettledCash), Money(state.BuyingPower),
            Money(state.MarginDebit), Money(state.InitialMargin), Money(state.MaintenanceMargin), Money(state.ExcessLiquidity));
    }
}
