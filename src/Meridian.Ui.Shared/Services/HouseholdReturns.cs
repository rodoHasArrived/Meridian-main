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

    // Transfers between institutions can take a few business days to arrive.
    private const int TransferDays = 5;

    // A sync part way through a day leaves that day unconfirmed until the next one, so the latest dates may not qualify yet.
    private const int ClosingDatesTried = 10;

    private readonly Dictionary<(Guid Account, DateOnly From, DateOnly To), AccountReturnHistory> _read = [];

    internal sealed record Account(Guid Id, string Name);

    internal async Task<FamilyReturnScopeDto> MeasureAsync(
        string kind, string id, string name, IReadOnlyList<Account> accounts, CancellationToken ct)
    {
        FamilyReturnScopeDto Withheld(IReadOnlyList<string> missing)
            => new(kind, id, name, accounts.Count, currency, null, null, null, null, null, [], missing, []);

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

        var common = dates.Values.Aggregate(static (left, right) => [.. left.Intersect(right)]).Order().ToArray();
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
            notes.AddRange(atEnd);
            notes.Add($"Ends {Iso(common[closing])}, because deposits and withdrawals are not confirmed for the later balances yet.");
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
            if (history.Currency is { } code && !string.Equals(code, currency, StringComparison.OrdinalIgnoreCase))
                blockers.Add($"{account.Name}: cannot measure {code} balances in {currency}. Supply converted valuations and flows.");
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
            var byDate = history.Valuations.ToDictionary(static point => point.Date, static point => point.Value);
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

        var paired = Pair(flows);
        var unpaired = flows.Where(flow => flow.IsTransfer && !paired.ContainsKey(flow)
            && (flow.Counterparty is null || accounts.Any(a => a.Id == flow.Counterparty))).ToArray();
        // Both sides between the same two balances: the money was in the group at each valuation.
        // Otherwise it was in transit at one of them, and the two sides stay as money out and back in.
        int Interval(DateOnly date) => Array.FindIndex(period, day => date <= day);
        flows.RemoveAll(flow => paired.TryGetValue(flow, out var other) && Interval(flow.Date) == Interval(other.Date));

        var oneSided = accounts.Count < 2 || unpaired.Length == 0 ? []
            : await FindOneSidedAsync(unpaired, accounts, period[0], period[^1], ct).ConfigureAwait(false);
        var onBalanceDates = flows.Count(flow => values.ContainsKey(flow.Date));
        var points = period.Select(date => new ReturnValuationPoint(date, values[date], currency, ReturnInputBasis.Posted)).ToArray();
        var external = flows.Select(flow => new ReturnExternalFlow(flow.Date, flow.Amount, currency, ReturnInputBasis.Posted)).ToArray();
        var figures = new[] { ReturnMeasurement.timeWeighted(currency, points, external), ReturnMeasurement.moneyWeighted(currency, points, external) }
            .Select(figure => PerformanceReturnFigures.ToDto(figure, Source))
            .Select(figure => oneSided.Count == 0 ? figure : figure with
            {
                Status = nameof(ReturnFigureStatus.ReviewRequired),
                Value = null,
                AnnualizedValue = null,
                CandidateRates = [],
                Reasons = [.. figure.Reasons, .. oneSided]
            }).ToArray();
        if (onBalanceDates > 0)
            notes.Add($"{onBalanceDates} deposit, withdrawal or transfer row(s) share a date with a balance. Each is taken as already in that balance. If it was not, this return is wrong.");

        return scope with
        {
            PeriodStart = period[0],
            PeriodEnd = period[^1],
            OpeningValue = values[period[0]],
            ClosingValue = values[period[^1]],
            NetPaidIn = flows.Sum(static flow => flow.Amount),
            Figures = figures,
            Notes = [.. notes.Distinct(StringComparer.Ordinal)]
        };
    }

    /// <summary>
    /// A transfer with no other side may have gone to an account in this group that did not record it, and
    /// then the group's value would show a gain or loss that did not happen. A side found in another of the
    /// household's accounts settles it: for this group the money really left or arrived.
    /// </summary>
    private async Task<List<string>> FindOneSidedAsync(
        IReadOnlyList<AccountCapitalFlow> unpaired, IReadOnlyList<Account> accounts, DateOnly opening, DateOnly closing,
        CancellationToken ct)
    {
        var candidates = new List<AccountCapitalFlow>();
        var broker = unpaired.Where(flow => flow.TransferJournal is null).ToArray();
        if (broker.Length > 0)
        {
            var start = DateOnly.FromDayNumber(Math.Max(0, broker.Min(flow => flow.Date.DayNumber) - TransferDays));
            var end = DateOnly.FromDayNumber(Math.Min(DateOnly.MaxValue.DayNumber, broker.Max(flow => flow.Date.DayNumber) + TransferDays));
            var included = accounts.Select(a => a.Id).ToHashSet();
            foreach (var account in household)
            {
                // An observation inside the measured scope must not replace a conflicting governed leg.
                var observed = await source.ReadCapitalFlowsAsync(account.Id, start, end, ct).ConfigureAwait(false);
                candidates.AddRange(observed.Where(flow => !included.Contains(account.Id) ||
                    flow.Date <= opening || flow.Date > closing));
            }
        }

        var oneSided = new List<string>();
        foreach (var flow in unpaired.OrderBy(static flow => flow.Date))
        {
            if (flow.TransferJournal is { } journal)
            {
                oneSided.Add($"Review both statement revisions for transfer {flow.TransactionId} on {Iso(flow.Date)}. The reciprocal entry for journal {journal} is missing or changed.");
                continue;
            }
            if (Nearest(flow, candidates) is { } other)
            {
                candidates.Remove(other);
                continue;
            }

            var name = household.FirstOrDefault(account => account.Id == flow.AccountId)?.Name ?? "An account";
            oneSided.Add(string.Create(CultureInfo.InvariantCulture,
                $"{name} moved {Math.Abs(flow.Amount):0.00######} {currency} {(flow.Amount < 0m ? "out" : "in")} by transfer on {Iso(flow.Date)}, and no other account shows the other side. Choose dates that do not include it, or sync the other account."));
        }

        return oneSided;
    }

    private static Dictionary<AccountCapitalFlow, AccountCapitalFlow> Pair(IReadOnlyList<AccountCapitalFlow> flows)
    {
        var pairs = new Dictionary<AccountCapitalFlow, AccountCapitalFlow>();
        // Only transfers may cancel. A posted pair must share its journal and counterparties.
        foreach (var flow in flows.Where(static flow => flow.IsTransfer).OrderBy(static flow => flow.Date))
        {
            if (pairs.ContainsKey(flow) || Nearest(flow, flows.Where(candidate => !pairs.ContainsKey(candidate))) is not { } other)
                continue;
            pairs[flow] = other;
            pairs[other] = flow;
        }

        return pairs;
    }

    private static AccountCapitalFlow? Nearest(AccountCapitalFlow flow, IEnumerable<AccountCapitalFlow> candidates)
        => candidates.Where(other => other.AccountId != flow.AccountId && flow.IsTransfer && other.IsTransfer
                && flow.TransferJournal == other.TransferJournal
                && (flow.TransferJournal is null || (flow.Date == other.Date &&
                    flow.OtherEconomicId == other.EconomicId && flow.OtherRevision == other.Revision &&
                    other.OtherEconomicId == flow.EconomicId && other.OtherRevision == flow.Revision))
                && (flow.Counterparty is null || flow.Counterparty == other.AccountId)
                && (other.Counterparty is null || other.Counterparty == flow.AccountId)
                && other.Amount == -flow.Amount && flow.Amount != 0m
                && Math.Abs(other.Date.DayNumber - flow.Date.DayNumber) <= TransferDays)
            .OrderBy(other => Math.Abs(other.Date.DayNumber - flow.Date.DayNumber))
            .ThenByDescending(static other => other.IsTransfer)
            .ThenBy(static other => other.TransactionId, StringComparer.Ordinal)
            .FirstOrDefault();

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
