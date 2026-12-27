using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>Corporate-action difference types reported by the three-way comparison.</summary>
public static class ThreeWayCorporateActionClassification
{
    public const string Unbooked = "UnbookedCorporateAction";
    public const string Matched = "CorporateActionMatched";
    public const string CoverageUnavailable = "CorporateActionCoverageUnavailable";
}

/// <summary>
/// Finds broker corporate actions the ledger has not booked. Cash legs pair with a posted journal by
/// broker activity id, then by symbol, amount and date. Share legs are judged by outcome: an action
/// is unbooked only while the ledger and broker still hold different share counts and no lot
/// restatement is posted for the symbol, so a split booked by any route is never reported.
/// </summary>
public static class ThreeWayCorporateActionMatcher
{
    public const string Measure = "corporate-action";

    /// <param name="ledger">Ledger operands after coverage checks.</param>
    /// <param name="broker">Broker operands after coverage checks.</param>
    /// <param name="shareChecks">The ledger/broker quantity checks from the same comparison.</param>
    /// <param name="cashTolerance">Largest cash difference treated as the same action.</param>
    /// <param name="dateToleranceDays">Days allowed between the broker's effective date and the posting date.</param>
    public static IReadOnlyList<ThreeWayReconciliationCheckDto> Match(
        ThreeWaySourceSnapshotDto ledger,
        ThreeWaySourceSnapshotDto broker,
        IReadOnlyList<ThreeWayReconciliationCheckDto> shareChecks,
        decimal cashTolerance,
        int dateToleranceDays)
    {
        // Receipts and sources from before corporate-action capture keep their earlier comparison.
        if (ledger.CorporateActions is null && broker.CorporateActions is null)
            return [];
        if (ledger.CorporateActions is not { } posted || broker.CorporateActions is not { } reported
            || ledger.CoverageFailures.Count > 0 || broker.CoverageFailures.Count > 0)
        {
            return [NotCompared("coverage", null,
                "Corporate-action evidence is incomplete for the ledger or broker, so corporate actions were not compared.", [])];
        }

        var checks = new List<ThreeWayReconciliationCheckDto>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<ThreeWayCorporateActionDto>();
        foreach (var action in reported.Where(action => action.CashAmount is not null))
        {
            if (!string.Equals(action.Currency, "USD", StringComparison.OrdinalIgnoreCase))
                checks.Add(NotCompared("cash:" + action.BrokerActivityId, action.Symbol,
                    $"Broker {action.ActionType} for {action.Symbol} is in {action.Currency}; only USD cash is compared.", [action]));
            else
                pending.Add(action);
        }

        // 1. The journal names the broker activity: it is that action, whatever amount was posted.
        foreach (var action in pending.ToArray())
        {
            if (Take(entry => entry.BrokerActivityId is { } id && id == action.BrokerActivityId) is not { } entry)
                continue;
            pending.Remove(action);
            var difference = Math.Abs((entry.CashAmount ?? 0m) - action.CashAmount!.Value);
            checks.Add(Cash(action, entry, difference <= cashTolerance, cashTolerance,
                difference <= cashTolerance ? "Broker corporate-action cash and the posted journal agree."
                    : $"The journal posted for this {action.ActionType} moved {entry.CashAmount ?? 0m} cash; the broker reports {action.CashAmount}."));
        }

        // 2. Same symbol and amount, close in date; the nearest date wins.
        foreach (var action in pending.ToArray())
        {
            if (TakeByAmount(action, action.CashAmount!.Value) is not { } entry)
                continue;
            pending.Remove(action);
            checks.Add(Cash(action, entry, true, cashTolerance, "Broker corporate-action cash and the posted journal agree."));
        }

        // 3. A dividend and its withholding are separate broker rows but are often booked net in one journal.
        foreach (var group in pending.GroupBy(action => (Symbol: action.Symbol?.ToUpperInvariant(), action.EffectiveDate))
                     .Where(group => group.Count() > 1).ToArray())
        {
            if (TakeByAmount(group.First(), group.Sum(action => action.CashAmount!.Value)) is not { } entry)
                continue;
            foreach (var action in group.ToArray())
            {
                pending.Remove(action);
                checks.Add(Cash(action, entry, true, cashTolerance, "The posted journal books this and the related broker rows as one net amount."));
            }
        }

        foreach (var action in pending)
            checks.Add(Cash(action, null, false, cashTolerance,
                $"Broker {action.ActionType} of {action.CashAmount} {action.Currency} for {action.Symbol} on {action.EffectiveDate:yyyy-MM-dd} has no posted journal."));

        foreach (var group in reported.Where(action => !ThreeWayCorporateActionSources.IsCashOnly(action.ActionType)
                         && (action.ShareQuantity is { } quantity && quantity != 0m || action.CashAmount is null))
                     .GroupBy(action => (Symbol: action.Symbol?.ToUpperInvariant(), action.EffectiveDate, action.ActionType)))
            checks.Add(Shares(group.Key.Symbol, group.Key.EffectiveDate, group.Key.ActionType, group.ToArray(),
                posted, shareChecks, dateToleranceDays));
        return checks;

        ThreeWayCorporateActionDto? Take(Func<ThreeWayCorporateActionDto, bool> predicate, DateOnly? near = null)
        {
            var entry = posted.Where(candidate => !used.Contains(candidate.ActionKey) && predicate(candidate))
                .OrderBy(candidate => near is { } date ? Math.Abs(candidate.EffectiveDate.DayNumber - date.DayNumber) : 0)
                .FirstOrDefault();
            if (entry is not null)
                used.Add(entry.ActionKey);
            return entry;
        }

        ThreeWayCorporateActionDto? TakeByAmount(ThreeWayCorporateActionDto action, decimal amount)
            => Take(entry => SameSymbol(entry.Symbol, action.Symbol) && entry.CashAmount is { } cash
                && Math.Abs(cash - amount) <= cashTolerance
                && WithinDays(entry.EffectiveDate, action.EffectiveDate, dateToleranceDays), action.EffectiveDate);
    }

    private static ThreeWayReconciliationCheckDto Cash(ThreeWayCorporateActionDto action,
        ThreeWayCorporateActionDto? entry, bool matched, decimal tolerance, string explanation)
        => new($"{Measure}:cash:{action.BrokerActivityId}", Measure, null, action.Symbol, "ledger", "broker",
            entry?.CashAmount, action.CashAmount, tolerance, matched ? "Matched" : "Break", explanation)
        {
            Classification = matched ? ThreeWayCorporateActionClassification.Matched : ThreeWayCorporateActionClassification.Unbooked,
            EvidenceIds = Evidence([action], entry is null ? [] : [entry])
        };

    private static ThreeWayReconciliationCheckDto Shares(string? symbol, DateOnly date, string actionType,
        IReadOnlyList<ThreeWayCorporateActionDto> actions, IReadOnlyList<ThreeWayCorporateActionDto> posted,
        IReadOnlyList<ThreeWayReconciliationCheckDto> shareChecks, int dateToleranceDays)
    {
        var id = $"shares:{symbol ?? "unknown"}:{date:yyyy-MM-dd}:{actionType}";
        if (symbol is null)
            return NotCompared(id, null, $"Broker {actionType} on {date:yyyy-MM-dd} names no symbol, so share counts were not compared.", actions);
        var difference = shareChecks.FirstOrDefault(check => check.Measure == "quantity" && check.LeftSource == "ledger"
            && check.RightSource == "broker" && string.Equals(check.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
        var entries = posted.Where(entry => entry.ActionType == ThreeWayCorporateActionSources.PostedLotAction
            && SameSymbol(entry.Symbol, symbol) && WithinDays(entry.EffectiveDate, date, dateToleranceDays)).ToArray();
        var booked = entries.Length > 0;
        var agrees = difference is null or { Status: "Matched" };
        return new($"{Measure}:{id}", Measure, difference?.SecurityId, symbol, "ledger", "broker",
            difference?.LeftAmount, difference?.RightAmount, difference?.Tolerance ?? 0m, agrees || booked ? "Matched" : "Break",
            agrees ? $"Ledger and broker share counts agree after the broker {actionType}."
                : booked ? $"A lot restatement is posted for this {actionType}; the remaining share difference has another cause."
                : $"Broker reported {actionType} for {symbol} on {date:yyyy-MM-dd}; no lot restatement is posted and share counts differ by {difference!.RightAmount - difference.LeftAmount}.")
        {
            Classification = agrees || booked ? ThreeWayCorporateActionClassification.Matched : ThreeWayCorporateActionClassification.Unbooked,
            EvidenceIds = Evidence(actions, entries)
        };
    }

    private static ThreeWayReconciliationCheckDto NotCompared(string id, string? symbol, string explanation,
        IReadOnlyList<ThreeWayCorporateActionDto> actions)
        => new($"{Measure}:{id}", Measure, null, symbol, "ledger", "broker", null, null, 0m,
            ThreeWayFillMatcher.NotComparedStatus, explanation)
        {
            Classification = ThreeWayCorporateActionClassification.CoverageUnavailable,
            EvidenceIds = Evidence(actions, [])
        };

    private static string[] Evidence(IEnumerable<ThreeWayCorporateActionDto> actions, IEnumerable<ThreeWayCorporateActionDto> entries)
        => actions.Select(action => "broker-activity:" + action.BrokerActivityId)
            .Concat(entries.SelectMany(entry => entry.JournalEntryIds).Select(id => "journal-entry:" + id))
            .Distinct(StringComparer.Ordinal).ToArray();

    // A journal without a symbol is not matched on amount alone: it could be any cash movement.
    private static bool SameSymbol(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool WithinDays(DateOnly left, DateOnly right, int days)
        => Math.Abs(left.DayNumber - right.DayNumber) <= days;
}
