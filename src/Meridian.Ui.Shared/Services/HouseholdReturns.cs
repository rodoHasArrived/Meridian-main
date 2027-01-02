using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;
using Meridian.Ui.Shared.Contracts;

namespace Meridian.Ui.Shared.Services;

/// <summary>An account's whole value at the end of a day.</summary>
public sealed record AccountValuation(DateOnly Date, decimal Value);

/// <summary>Money paid into (+) or taken out of (-) one account.</summary>
public sealed record AccountCapitalFlow(Guid AccountId, string TransactionId, DateOnly Date, decimal Amount, bool IsTransfer)
{
    /// <summary>Null for legacy callers supplying normalized amounts. An unknown source unit is empty.</summary>
    public string? Currency { get; init; }

    /// <summary>A transfer suggested only by free text cannot be used as matching evidence.</summary>
    public bool TransferUnconfirmed { get; init; }
    public Guid? TransferJournal { get; init; }
    public Guid? Counterparty { get; init; }
    public string? EconomicId { get; init; }
    public string? Revision { get; init; }
    public string? OtherEconomicId { get; init; }
    public string? OtherRevision { get; init; }
}

/// <summary>
/// One account between two dates. Any blocker means the period cannot be measured, because a deposit or a
/// transfer could be mistaken for a gain.
/// </summary>
public sealed record AccountReturnHistory(
    IReadOnlyList<AccountValuation> Valuations,
    IReadOnlyList<AccountCapitalFlow> Flows,
    IReadOnlyList<string> Blockers,
    IReadOnlyList<string> Notes)
{
    public string? Currency { get; init; }
    public IReadOnlyList<ReturnMovement> Movements { get; init; } = [];
}

/// <summary>Reads retained balances and confirmed cash activity for accounts the caller may already read.</summary>
public interface IAccountReturnHistorySource
{
    /// <summary>Only available when reads share a normalized, revision-pinned projection.</summary>
    IScopedTransferEvidenceReader? ScopedEvidence => null;

    Task<IReadOnlyList<DateOnly>> ReadValuationDatesAsync(Guid fundAccountId, DateOnly? from, DateOnly? to, CancellationToken ct);

    Task<AccountReturnHistory> ReadReturnHistoryAsync(Guid fundAccountId, DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>Observed rows only; their absence proves nothing.</summary>
    Task<IReadOnlyList<AccountCapitalFlow>> ReadCapitalFlowsAsync(Guid fundAccountId, DateOnly from, DateOnly to, CancellationToken ct);
}

/// <summary>
/// Returns for groups of accounts from the shared kernel (<see cref="ReturnMeasurement"/>). A group is
/// valued only on dates when every account in it has a balance, and is measured only when every account's
/// deposits and withdrawals are confirmed for the whole period.
/// </summary>
internal sealed class HouseholdReturns(
    IAccountReturnHistorySource source, IReadOnlyList<HouseholdReturns.Account> household, string currency, DateOnly? from, DateOnly? to)
{
    internal const string Source = "household-balance-snapshots";

    // A sync part way through a day leaves that day unconfirmed until the next one, so the latest dates may not qualify yet.
    private const int ClosingDatesTried = 10;

    private readonly Dictionary<(Guid Account, DateOnly From, DateOnly To), AccountReturnHistory> _read = [];

    private TransferEvidenceIndex? _evidence;

    internal sealed record Account(Guid Id, string Name);

    internal async Task<FamilyReturnScopeDto> MeasureAsync(
        string kind, string id, string name, IReadOnlyList<Account> accounts, CancellationToken ct)
    {
        FamilyReturnScopeDto Withheld(IReadOnlyList<string> missing)
            => new(kind, id, name, accounts.Count, currency, null, null, null, null, null, [], missing, []);

        if (accounts.Count == 0 || accounts.Any(account => account.Id == Guid.Empty)
            || accounts.Select(account => account.Id).Distinct().Count() != accounts.Count)
            return Withheld(["A return requires a nonempty list of distinct accounts."]);
        accounts = [.. accounts.OrderBy(account => account.Id)];
        var dates = new Dictionary<Guid, IReadOnlyList<DateOnly>>();
        foreach (var account in accounts)
            dates[account.Id] = await source.ReadValuationDatesAsync(account.Id, from, to, ct).ConfigureAwait(false);
        var requested = new[] { from, to }.OfType<DateOnly>().Distinct().ToArray();
        var missingDates = accounts.SelectMany(account => requested.Where(day => !dates[account.Id].Contains(day))
            .Select(day => $"{account.Name}: supply a balance including securities for {Iso(day)}.")).ToArray();
        if (missingDates.Length > 0)
            return Withheld(missingDates);
        var tooFew = accounts.Where(account => dates[account.Id].Count < 2)
            .Select(account => dates[account.Id] is [var only]
                ? $"{account.Name}: only one recorded balance with a securities value, on {Iso(only)}. Two dates are needed."
                : $"{account.Name}: no recorded balance with a securities value.").ToArray();
        if (tooFew.Length > 0)
            return Withheld(tooFew);

        var common = dates.Values.Aggregate(static (left, right) => [.. left.Intersect(right)]).Distinct().Order().ToArray();
        if (common.Length < 2)
            return Withheld([.. accounts.Select(account =>
                $"{account.Name}: balances from {Iso(dates[account.Id][0])} to {Iso(dates[account.Id][^1])}, but fewer than two dates are shared by every account.")]);

        var (opening, closing, notes) = await FindPeriodAsync(accounts, common, ct).ConfigureAwait(false);
        if (opening < 0)
            return Withheld(notes);

        if (common[0] > dates.Values.Min(static days => days[0]))
        {
            var latest = accounts.MaxBy(account => dates[account.Id][0])!;
            notes.Insert(0, $"The accounts first share a balance on {Iso(common[0])}; {latest.Name} starts {Iso(dates[latest.Id][0])}.");
        }

        return await MeasureAsync(Withheld([]), accounts, common[opening..(closing + 1)], notes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The longest measurable period that ends at the latest possible date. Shortening a period never adds a
    /// blocker, so the opening date can be found by halving.
    /// </summary>
    private async Task<(int Opening, int Closing, List<string> Notes)> FindPeriodAsync(
        IReadOnlyList<Account> accounts, DateOnly[] common, CancellationToken ct)
    {
        var closing = common.Length - 1;
        if (from.HasValue && to.HasValue)
        {
            var missing = await BlockersAsync(accounts, common[0], common[closing], ct).ConfigureAwait(false);
            return (missing.Count == 0 ? 0 : -1, closing, missing);
        }
        var atEnd = await BlockersAsync(accounts, common[closing - 1], common[closing], ct).ConfigureAwait(false);
        var blockers = atEnd;
        for (var tried = 1; !to.HasValue && blockers.Count > 0 && tried < ClosingDatesTried && closing > 1; tried++)
        {
            closing--;
            blockers = await BlockersAsync(accounts, common[closing - 1], common[closing], ct).ConfigureAwait(false);
        }

        if (blockers.Count > 0)
            return (-1, -1, atEnd);

        var notes = new List<string>();
        if (closing < common.Length - 1)
        {
            notes.Add($"Ends {Iso(common[closing])}, because deposits and withdrawals are not confirmed for the later balances yet.");
            notes.AddRange(atEnd);
        }

        int blocked = -1, measurable = closing - 1;
        while (measurable - blocked > 1)
        {
            var middle = (blocked + measurable) / 2;
            if ((await BlockersAsync(accounts, common[middle], common[closing], ct).ConfigureAwait(false)).Count == 0)
                measurable = middle;
            else
                blocked = middle;
        }

        if (from.HasValue && measurable > 0)
            return (-1, -1, await BlockersAsync(accounts, common[0], common[closing], ct).ConfigureAwait(false));
        if (blocked >= 0)
        {
            notes.Add($"Starts {Iso(common[measurable])}. Before that:");
            notes.AddRange(await BlockersAsync(accounts, common[blocked], common[closing], ct).ConfigureAwait(false));
        }

        return (measurable, closing, notes);
    }

    private async Task<List<string>> BlockersAsync(
        IReadOnlyList<Account> accounts, DateOnly opening, DateOnly closing, CancellationToken ct)
    {
        var blockers = new List<string>();
        foreach (var account in accounts)
        {
            var history = await ReadAsync(account.Id, opening, closing, ct).ConfigureAwait(false);
            if (history.Currency is { } unit && unit != currency)
                blockers.Add($"{account.Name}: balances must be in {currency} before they can be combined.");
            if (history.Flows.Any(row => row.AccountId != account.Id))
                blockers.Add($"{account.Name}: the cash history contains another account's activity.");
            if (history.Blockers.Count > 0)
                blockers.Add($"{account.Name}, {Iso(opening)} to {Iso(closing)}: {string.Join(" ", history.Blockers)}");
        }

        return blockers;
    }

    private async Task<AccountReturnHistory> ReadAsync(Guid account, DateOnly opening, DateOnly closing, CancellationToken ct)
        => _read.TryGetValue((account, opening, closing), out var known) ? known
            : _read[(account, opening, closing)] = await source.ReadReturnHistoryAsync(account, opening, closing, ct).ConfigureAwait(false);

    private async Task<FamilyReturnScopeDto> MeasureAsync(
        FamilyReturnScopeDto scope, IReadOnlyList<Account> accounts, DateOnly[] period, List<string> notes, CancellationToken ct)
    {
        var values = period.ToDictionary(static date => date, static _ => 0m);
        var flows = new List<AccountCapitalFlow>();
        foreach (var account in accounts)
        {
            var history = await ReadAsync(account.Id, period[0], period[^1], ct).ConfigureAwait(false);
            var byDate = new Dictionary<DateOnly, decimal>();
            if (history.Valuations.Any(point => !byDate.TryAdd(point.Date, point.Value)))
                return scope with { MissingHistory = [$"{account.Name}: the balance history changed or has conflicting daily balances."] };
            foreach (var date in period)
            {
                if (!byDate.TryGetValue(date, out var value))
                    return scope with { MissingHistory = [$"{account.Name}: refresh the missing balance for {Iso(date)}."] };
                values[date] += value;
            }
            // A flow on the opening date is already in the opening value.
            flows.AddRange(history.Flows.Where(flow => flow.Date > period[0] && flow.Date <= period[^1]));
            notes.AddRange(history.Notes.Select(note => $"{account.Name}: {note}"));
        }

        var measuredCount = flows.Count;
        var observations = flows.ToList();
        if (accounts.Count > 1 && flows.Any(flow => flow.IsTransfer || flow.TransferUnconfirmed))
        {
            var authorized = household.Select(account => account.Id).Distinct().Order().ToArray();
            var selected = accounts.Select(account => account.Id).ToHashSet();
            TransferEvidenceIndex evidence;
            if (source.ScopedEvidence is { } reader)
            {
                try
                {
                    var rows = await reader.ReadAsync(authorized, [.. selected], currency, period[0], period[^1], ct)
                        .ConfigureAwait(false);
                    evidence = new([.. rows], [.. authorized], currency, ct);
                }
                catch (InvalidDataException)
                {
                    return scope with { MissingHistory = ["Transfer history is incomplete or exceeds the search limit. Check the account records and refresh returns."] };
                }
            }
            else
            {
                _evidence ??= await TransferEvidenceIndex.ReadAsync(source, authorized, currency, ct).ConfigureAwait(false);
                evidence = _evidence;
            }
            var issue = evidence.Expand(observations, selected, period[0], period[^1], ct);
            if (issue is not null)
                return scope with { MissingHistory = [issue] };
        }

        var legs = observations.Select(flow => new TransferLeg(flow.AccountId, flow.TransactionId,
            flow.Date, flow.Amount, flow.Currency ?? currency,
            flow.TransferUnconfirmed || (flow.IsTransfer && (flow.TransferJournal == Guid.Empty || flow.Counterparty == Guid.Empty))
                ? TransferEvidence.Unconfirmed
                : flow.IsTransfer ? TransferEvidence.Declared : TransferEvidence.OtherCapital)).ToArray();
        TransferLink[] links = observations.Any(flow => flow.TransferJournal.HasValue ||
            (flow.IsTransfer && (flow.Counterparty.HasValue || flow.EconomicId is not null || flow.Revision is not null
                || flow.OtherEconomicId is not null || flow.OtherRevision is not null)))
            ? [.. observations.Select(flow => new TransferLink(flow.TransferJournal ?? Guid.Empty,
                flow.Counterparty ?? Guid.Empty, flow.EconomicId, flow.Revision, flow.OtherEconomicId, flow.OtherRevision))]
            : [];
        var decisions = TransferMatching.ClassifyLinkedWithCancellation(
            currency, [.. accounts.Select(account => account.Id)], period, legs, links, ct);
        var review = new List<(AccountCapitalFlow Row, FlowTreatment Reason)>();
        var retained = new List<AccountCapitalFlow>();
        var internalLegs = 0;
        var inTransit = 0;
        for (int i = 0; i < flows.Count; i++)
        {
            var flow = flows[i];
            switch (decisions[i].Treatment)
            {
                case FlowTreatment.Internal:
                    internalLegs++;
                    break;
                case FlowTreatment.InTransit:
                    inTransit++;
                    retained.Add(flow);
                    break;
                case FlowTreatment.External:
                    retained.Add(flow);
                    break;
                default:
                    review.Add((flow, decisions[i].Treatment));
                    break;
            }
        }

        if (internalLegs > 0)
            notes.Add($"{internalLegs / 2} internal transfer(s) matched by currency, amount and date within a valuation interval.");
        if (inTransit > 0)
            notes.Add($"{inTransit / 2} transfer(s) crossed a balance date. Both sides are retained while the money was in transit.");
        flows = [.. retained.OrderBy(flow => flow.Date).ThenBy(flow => flow.AccountId).ThenBy(flow => flow.TransactionId, StringComparer.Ordinal)];
        var onBalanceDates = flows.Count(flow => values.ContainsKey(flow.Date));
        PerformanceReturnFigureDto[] figures;
        var groups = review.GroupBy(r => r.Reason).OrderBy(g => g.Key).ToArray();
        if (review.Count > 0)
        {
            // Never solve an IRR or report a rate on a subset of the cash evidence.
            // Both figures share the same reasons. Bound examples, never the evidence checked.
            var reasons = groups.SelectMany(group => group.OrderBy(r => r.Row.Date).ThenBy(r => r.Row.AccountId)
                .ThenBy(r => r.Row.TransactionId, StringComparer.Ordinal).Take(3)
                .Select(r => ReviewReason(r.Row, r.Reason, accounts, observations.Take(measuredCount)))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            figures = [.. new[] { ReturnConvention.TimeWeighted, ReturnConvention.MoneyWeighted }.Select(convention =>
                new PerformanceReturnFigureDto(convention.ToString(), nameof(ReturnFigureStatus.ReviewRequired),
                    currency, period[0], period[^1], null, null, 0, [], Source, reasons))];
        }
        else
        {
            var points = period.Select(date => new ReturnValuationPoint(date, values[date], currency, ReturnInputBasis.Posted)).ToArray();
            var external = flows.Select(flow => new ReturnExternalFlow(flow.Date, flow.Amount, currency, ReturnInputBasis.Posted)).ToArray();
            figures = [PerformanceReturnFigures.ToDto(ReturnMeasurement.timeWeighted(currency, points, external), Source),
                PerformanceReturnFigures.ToDto(ReturnMeasurement.moneyWeighted(currency, points, external), Source)];
        }
        if (onBalanceDates > 0)
            notes.Add($"{onBalanceDates} deposit, withdrawal or transfer row(s) share a date with a balance. Each is taken as already in that balance. If it was not, this return is wrong.");

        return scope with
        {
            PeriodStart = period[0],
            PeriodEnd = period[^1],
            OpeningValue = values[period[0]],
            ClosingValue = values[period[^1]],
            NetPaidIn = review.Count == 0 ? flows.Sum(static flow => flow.Amount) : null,
            Figures = figures,
            TransferReview = [.. groups.Select(group => new FamilyTransferReviewDto(group.Key.ToString(),
                group.Count(), group.Min(r => r.Row.Date), group.Max(r => r.Row.Date)))],
            Notes = [.. notes.Distinct(StringComparer.Ordinal)]
        };
    }

    private string ReviewReason(AccountCapitalFlow flow, FlowTreatment treatment, IReadOnlyList<Account> accounts,
        IEnumerable<AccountCapitalFlow> measured)
    {
        var name = accounts.First(account => account.Id == flow.AccountId).Name;
        var row = $"{name}, {Iso(flow.Date)}, {flow.TransactionId}";
        if (treatment == FlowTreatment.Ambiguous)
        {
            // Explain measured alternatives only. Never name another owner's
            // retained history or present a possible relationship as a match.
            var alternatives = measured.Where(other => TransferEvidenceIndex.Candidate(other)
                    && other.AccountId != flow.AccountId && other.Amount == -flow.Amount
                    && (string.IsNullOrWhiteSpace(other.Currency) || other.Currency == currency)
                    && Math.Abs(other.Date.DayNumber - flow.Date.DayNumber) <= TransferMatching.WindowDays)
                .OrderBy(other => other.Date).ThenBy(other => other.AccountId)
                .ThenBy(other => other.TransactionId, StringComparer.Ordinal).Take(2)
                .Select(other => $"{accounts.First(account => account.Id == other.AccountId).Name}, {Iso(other.Date)}, {other.TransactionId}")
                .ToArray();
            var examples = alternatives.Length == 0 ? " Check transfers outside this scope."
                : $" Possible opposite entries in this period include {string.Join(" and ", alternatives)}.";
            return string.Create(CultureInfo.InvariantCulture,
                $"{row}: the transfer records do not establish a unique complete pairing for {Math.Abs(flow.Amount):0.00######} {currency}.{examples}");
        }
        return treatment switch
        {
            FlowTreatment.MissingCounterparty => string.Create(CultureInfo.InvariantCulture,
                $"{name} moved {Math.Abs(flow.Amount):0.00######} {currency} {(flow.Amount < 0m ? "out" : "in")} by transfer on {Iso(flow.Date)}, and no other account shows a matching transfer. Check the other account and currency."),
            FlowTreatment.DisputedJournal => $"{row}: verify the matching posted journal and both account and event revisions.",
            FlowTreatment.DuplicateIdentity => $"{row}: the same cash transaction identity appears more than once.",
            FlowTreatment.SearchLimit => $"{row}: too many candidate transfers to verify a unique pairing. Check same-amount transfers within five days of each other and verify their posted journals.",
            _ when flow.TransferUnconfirmed => $"{row}: a transfer requires confirmed activity and a declared category. The description alone cannot identify a transfer.",
            _ => $"{row}: check the transaction identity, nonzero transfer amount and {currency} denomination."
        };
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
