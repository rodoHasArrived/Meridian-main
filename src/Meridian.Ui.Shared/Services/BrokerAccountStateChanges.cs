using System.Globalization;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>One condition a broker reported for an account, and the last report that still showed it.</summary>
/// <param name="State">The first report that showed this condition, as the broker gave it.</param>
/// <param name="LastConfirmedAt">The broker's time on the latest report in which nothing tracked had changed.</param>
/// <param name="LastConfirmed">
/// The latest report that still showed this condition, when it is not <paramref name="State"/>. Its
/// amounts are the ones in force just before the next change.
/// </param>
public sealed record BrokerAccountConditionEntry(
    BrokerReportedAccountStateDto State, DateTimeOffset LastConfirmedAt, BrokerReportedAccountStateDto? LastConfirmed = null);

/// <summary>
/// The conditions one linked broker account has reported, oldest first. A new entry is kept only
/// when a tracked permission, restriction, reported figure or margin condition differs from the
/// entry before it; balances that merely move are not history here.
/// </summary>
public sealed record BrokerAccountConditionHistory(
    Guid FundAccountId,
    string ProviderId,
    string ExternalAccountId,
    string? ConnectionId,
    string? Environment,
    Guid? LinkId,
    IReadOnlyList<BrokerAccountConditionEntry> Conditions,
    bool EarlierDropped = false);

/// <summary>A visible linked account and the history retained for its current link, if any.</summary>
/// <param name="History">Null when nothing is retained yet, or when <paramref name="Readable"/> is false.</param>
/// <param name="Readable">False when a history file exists for the link and could not be read or does not name it.</param>
public sealed record BrokerAccountConditionSource(
    BrokerReportedAccountStateDto Account,
    BrokerAccountConditionHistory? History,
    bool Readable);

/// <summary>
/// Compares consecutive broker account reports and says what differed: permissions, blocks,
/// restrictions, which figures the broker reports at all, whether there is a loan, and which side
/// of the maintenance requirement the account is on.
/// </summary>
/// <remarks>
/// Pure functions over retained broker observations. "Not reported" is never read as "no", "not
/// blocked" or zero, so a value that disappears is its own finding. Nothing here contacts a broker,
/// authorizes anything or is read by a control.
/// </remarks>
public static class BrokerAccountStateChanges
{
    /// <summary>Conditions kept per link. The oldest is dropped, and said to be dropped, beyond this.</summary>
    public const int RetainedConditionLimit = 200;

    /// <summary>Transitions returned by one read, newest first.</summary>
    public const int TransitionLimit = 250;

    private const string Blocked = "Blocked";
    private const string NotBlocked = "Not blocked";

    internal const string ScopeNote =
        "Each change is the difference between two reports Meridian retained when the account was synced. It happened at the broker between those two times; a value that changed and changed back between syncs was not seen.";

    internal const string AuthorityNote =
        "This is a record of what brokers reported. It authorizes nothing and blocks nothing: order admission and the risk rules apply their own checks.";

    /// <summary>
    /// What differs between two reports for the same account. Empty when either report carries no
    /// account evidence: a sync that retained nothing says nothing about the account.
    /// </summary>
    public static IReadOnlyList<BrokerAccountChangeDto> Compare(
        BrokerReportedAccountStateDto previous, BrokerReportedAccountStateDto current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        if (previous.ReportedAt is null || current.ReportedAt is null)
            return [];

        var changes = new List<BrokerAccountChangeDto>();
        Text(changes, "Account status", previous.Status, current.Status);
        Text(changes, "Margin type", previous.MarginRegime, current.MarginRegime);
        Permission(changes, "Trading block", previous, current, previous.TradingBlocked, current.TradingBlocked, restrictive: true, Blocked, NotBlocked);
        Permission(changes, "Account block", previous, current, previous.AccountBlocked, current.AccountBlocked, restrictive: true, Blocked, NotBlocked);
        Permission(changes, "Transfer block", previous, current, previous.TransfersBlocked, current.TransfersBlocked, restrictive: true, Blocked, NotBlocked);
        Permission(changes, "Short selling", previous, current, previous.ShortingEnabled, current.ShortingEnabled, restrictive: false, "Enabled", "Not enabled");
        Level(changes, "Approved options level", previous.OptionsApprovedLevel, current.OptionsApprovedLevel);
        Level(changes, "Options trading level", previous.OptionsTradingLevel, current.OptionsTradingLevel);
        Restrictions(changes, previous.Restrictions, current.Restrictions, current.IsComplete);
        Text(changes, "Reporting currency", Currency(previous), Currency(current));

        Coverage(changes, "Equity", previous.Equity, current.Equity);
        Coverage(changes, "Cash", previous.Cash, current.Cash);
        Coverage(changes, "Settled cash", previous.SettledCash, current.SettledCash);
        Coverage(changes, "Buying power", previous.BuyingPower, current.BuyingPower);
        Coverage(changes, "Initial margin", previous.InitialMargin, current.InitialMargin);
        Coverage(changes, "Maintenance margin", previous.MaintenanceMargin, current.MaintenanceMargin);
        Coverage(changes, "Excess liquidity", previous.ExcessLiquidity, current.ExcessLiquidity);

        Borrowing(changes, previous, current);
        Maintenance(changes, previous, current);
        return changes;
    }

    /// <summary>
    /// The history after one more report, or null when the report adds nothing: it carries no
    /// account evidence, repeats or predates a report already compared, or is dated further ahead
    /// of its own sync than clocks differ.
    /// </summary>
    public static BrokerAccountConditionHistory? Append(
        BrokerAccountConditionHistory? history, BrokerReportedAccountStateDto state, int limit = RetainedConditionLimit)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (limit < 2)
            throw new ArgumentOutOfRangeException(nameof(limit), "At least two conditions are needed to show a change.");
        if (state.ReportedAt is not { } reportedAt)
            return null;
        // A report dated in the future would make every later, correctly dated report look like a replay.
        if (BrokerObservationFreshness.IsFutureDated(reportedAt, state.SyncedAt))
            return null;

        if (history is null || history.Conditions.Count == 0)
        {
            return new BrokerAccountConditionHistory(
                state.FundAccountId, state.ProviderId, state.ExternalAccountId, state.ConnectionId,
                state.Environment, state.LinkId, [new(state, reportedAt)]);
        }

        var last = history.Conditions[^1];
        if (reportedAt <= last.LastConfirmedAt)
            return null;

        if (Compare(last.State, state).Count == 0)
        {
            return history with
            {
                Conditions = [.. history.Conditions.Take(history.Conditions.Count - 1), last with { LastConfirmedAt = reportedAt, LastConfirmed = state }]
            };
        }

        var conditions = history.Conditions.Append(new BrokerAccountConditionEntry(state, reportedAt)).ToArray();
        var excess = conditions.Length - limit;
        return history with
        {
            Conditions = excess > 0 ? conditions[excess..] : conditions,
            EarlierDropped = history.EarlierDropped || excess > 0
        };
    }

    /// <summary>
    /// Builds the change log for accounts the caller may already see. <paramref name="sources"/>
    /// must be limited to those accounts; this function applies no access rule of its own.
    /// </summary>
    public static BrokerAccountChangeLogDto BuildLog(
        IReadOnlyList<BrokerAccountConditionSource> sources, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(sources);

        var transitions = new List<BrokerAccountStateTransitionDto>();
        var coverage = new List<BrokerAccountChangeCoverageDto>(sources.Count);
        foreach (var source in sources)
        {
            var account = source.Account;
            var conditions = source.Readable ? source.History?.Conditions ?? [] : [];
            coverage.Add(new BrokerAccountChangeCoverageDto(
                account.FundAccountId, account.ProviderId, account.ExternalAccountId,
                EnvironmentLabel(account.Environment),
                conditions.Count,
                conditions.Count == 0 ? null : conditions[0].State.ReportedAt,
                conditions.Count == 0 ? null : conditions[^1].LastConfirmedAt,
                source.Readable,
                source.Readable && source.History?.EarlierDropped == true));

            for (var index = 1; index < conditions.Count; index++)
            {
                var before = conditions[index - 1];
                var after = conditions[index];
                // Amounts in a row are those of the last report before the change, not of the first
                // report that showed the earlier condition.
                var changes = Compare(before.LastConfirmed ?? before.State, after.State);
                if (changes.Count == 0)
                    changes = Compare(before.State, after.State);
                if (changes.Count == 0)
                    continue;
                transitions.Add(new BrokerAccountStateTransitionDto(
                    account.FundAccountId, account.ProviderId, account.ExternalAccountId, account.ConnectionId,
                    EnvironmentLabel(account.Environment),
                    Currency(after.State),
                    before.State.ReportedAt!.Value, before.LastConfirmedAt, after.State.ReportedAt!.Value,
                    after.State.IsComplete,
                    changes.Any(static change => change.NeedsAttention),
                    changes));
            }
        }

        var ordered = transitions
            .OrderByDescending(static transition => transition.ReportedAt)
            .ThenBy(static transition => transition.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static transition => transition.ExternalAccountId, StringComparer.Ordinal)
            .ThenBy(static transition => transition.FundAccountId)
            .ToArray();
        var shown = ordered.Length > TransitionLimit ? ordered[..TransitionLimit] : ordered;

        var notes = new List<string> { ScopeNote, AuthorityNote };
        var unreadable = coverage.Count(static account => !account.HistoryReadable);
        if (unreadable > 0)
            notes.Add($"{Count(unreadable, "account's retained history", "accounts' retained histories")} could not be read. Changes for {(unreadable == 1 ? "it" : "them")} are unknown, not absent.");
        var none = coverage.Count(static account => account.HistoryReadable && account.RetainedConditionCount == 0);
        if (none > 0)
            notes.Add($"{Count(none, "account has", "accounts have")} no answered report retained since history began for the current link. A sync that retains an account report starts it.");
        var dropped = coverage.Count(static account => account.EarlierHistoryDropped);
        if (dropped > 0)
            notes.Add($"{Count(dropped, "account's", "accounts'")} oldest conditions were dropped to keep the history within {RetainedConditionLimit.ToString(CultureInfo.InvariantCulture)} per link.");
        if (shown.Length < ordered.Length)
            notes.Add($"The newest {TransitionLimit.ToString(CultureInfo.InvariantCulture)} of {ordered.Length.ToString(CultureInfo.InvariantCulture)} changes are shown.");
        if (shown.Any(static transition => !transition.CurrentReadComplete))
            notes.Add("Some changes come from a read the broker did not certify complete. A \"not blocked\" or \"enabled\" value in such a read may have been filled in by the adapter and is not relied on.");

        return new BrokerAccountChangeLogDto(
            generatedAt, RetainedConditionLimit,
            shown.Count(static transition => transition.NeedsAttention),
            unreadable, ordered.Length, shown,
            coverage
                .OrderBy(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static account => account.ExternalAccountId, StringComparer.Ordinal)
                .ThenBy(static account => account.FundAccountId)
                .ToArray(),
            notes);
    }

    /// <summary>
    /// A permissive value ("not blocked", "enabled") in a read the broker did not certify complete
    /// may have been filled in by the adapter, so it is taken as not reported. A value that was
    /// already permissive in a certified read does not become a finding when a later read is not
    /// certified: nothing the broker said has changed.
    /// </summary>
    private static void Permission(
        List<BrokerAccountChangeDto> changes, string subject,
        BrokerReportedAccountStateDto previous, BrokerReportedAccountStateDto current,
        bool? before, bool? after, bool restrictive, string whenTrue, string whenFalse)
    {
        if (before == after && (previous.IsComplete || !current.IsComplete))
            return;
        bool? Relied(bool? value, BrokerReportedAccountStateDto state)
            => value == !restrictive && !state.IsComplete ? null : value;
        Flag(changes, subject, Relied(before, previous), Relied(after, current), restrictive, whenTrue, whenFalse);
    }

    private static void Flag(
        List<BrokerAccountChangeDto> changes, string subject, bool? previous, bool? current,
        bool restrictive, string whenTrue, string whenFalse)
    {
        if (previous == current)
            return;
        string Say(bool value) => value ? whenTrue : whenFalse;
        var permissive = Say(!restrictive);
        if (previous is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StartedReporting, null, Say(current!.Value),
                NeedsAttention: current.Value == restrictive,
                $"{subject}: the earlier report did not say; the broker now reports \"{Say(current.Value)}\"."));
        }
        else if (current is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StoppedReporting, Say(previous.Value), null,
                NeedsAttention: true,
                $"{subject}: the broker reported \"{Say(previous.Value)}\" and the later report does not say. Not reported is not \"{permissive}\"."));
        }
        else
        {
            var narrowed = current.Value == restrictive;
            changes.Add(new(subject,
                narrowed ? BrokerAccountChangeKindDto.Narrowed : BrokerAccountChangeKindDto.Widened,
                Say(previous.Value), Say(current.Value), NeedsAttention: narrowed,
                $"{subject}: the broker reported \"{Say(previous.Value)}\" and now reports \"{Say(current.Value)}\"."));
        }
    }

    private static void Level(List<BrokerAccountChangeDto> changes, string subject, int? previous, int? current)
    {
        if (previous == current)
            return;
        static string Say(int value) => value.ToString(CultureInfo.InvariantCulture);
        if (previous is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StartedReporting, null, Say(current!.Value), false,
                $"{subject}: the earlier report did not say; the broker now reports level {Say(current.Value)}."));
        }
        else if (current is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StoppedReporting, Say(previous.Value), null, true,
                $"{subject}: the broker reported level {Say(previous.Value)} and the later report does not say."));
        }
        else
        {
            var narrowed = current < previous;
            changes.Add(new(subject,
                narrowed ? BrokerAccountChangeKindDto.Narrowed : BrokerAccountChangeKindDto.Widened,
                Say(previous.Value), Say(current.Value), narrowed,
                $"{subject}: the broker reported level {Say(previous.Value)} and now reports level {Say(current.Value)}."));
        }
    }

    // The direction of a status, margin type or currency change is the broker's vocabulary, so it is
    // reported as changed and left for the operator to read.
    private static void Text(List<BrokerAccountChangeDto> changes, string subject, string? previous, string? current)
    {
        var before = string.IsNullOrWhiteSpace(previous) ? null : previous.Trim();
        var after = string.IsNullOrWhiteSpace(current) ? null : current.Trim();
        if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
            return;
        if (before is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StartedReporting, null, after, false,
                $"{subject}: the earlier report did not say; the broker now reports \"{after}\"."));
        }
        else if (after is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StoppedReporting, before, null, true,
                $"{subject}: the broker reported \"{before}\" and the later report does not say."));
        }
        else
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.Changed, before, after, true,
                $"{subject}: the broker reported \"{before}\" and now reports \"{after}\"."));
        }
    }

    private static void Restrictions(
        List<BrokerAccountChangeDto> changes, IReadOnlyList<string>? previous, IReadOnlyList<string>? current, bool currentComplete)
    {
        static string[] Clean(IReadOnlyList<string>? values) => (values ?? [])
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        static string? Say(string[] values) => values.Length == 0 ? null : string.Join(", ", values);

        var before = Clean(previous);
        var after = Clean(current);
        var added = after.Except(before, StringComparer.OrdinalIgnoreCase).ToArray();
        var removed = before.Except(after, StringComparer.OrdinalIgnoreCase).ToArray();
        if (added.Length == 0 && removed.Length == 0)
            return;

        if (added.Length == 0 && !currentComplete)
        {
            // A read that was not certified complete may simply have left the list out.
            changes.Add(new("Restrictions", BrokerAccountChangeKindDto.StoppedReporting, Say(before), Say(after), true,
                $"Restrictions: the later read no longer lists {string.Join(", ", removed)}, but the broker did not certify it complete. The restriction is not taken as lifted."));
            return;
        }

        var parts = new List<string>(2);
        if (added.Length > 0)
            parts.Add($"added {string.Join(", ", added)}");
        if (removed.Length > 0)
            parts.Add($"no longer lists {string.Join(", ", removed)}");
        changes.Add(new("Restrictions",
            added.Length > 0 && removed.Length > 0 ? BrokerAccountChangeKindDto.Changed
                : added.Length > 0 ? BrokerAccountChangeKindDto.Narrowed : BrokerAccountChangeKindDto.Widened,
            Say(before), Say(after), NeedsAttention: added.Length > 0,
            $"Restrictions: the broker {string.Join(" and ", parts)}."));
    }

    private static void Coverage(List<BrokerAccountChangeDto> changes, string subject, decimal? previous, decimal? current)
    {
        if (previous.HasValue == current.HasValue)
            return;
        if (current is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StoppedReporting, "Reported", null, true,
                $"{subject}: the broker reported a figure before and the later report carries none. Unknown is not zero."));
        }
        else
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StartedReporting, null, "Reported", false,
                $"{subject}: the earlier report carried no figure and the later one does."));
        }
    }

    private static void Borrowing(
        List<BrokerAccountChangeDto> changes, BrokerReportedAccountStateDto previous, BrokerReportedAccountStateDto current)
    {
        const string subject = "Margin borrowing";
        var before = Currency(previous) is null ? null : previous.MarginDebit;
        var after = Currency(current) is null ? null : current.MarginDebit;
        var owedBefore = before > 0m;
        var owedNow = after > 0m;
        if (before.HasValue == after.HasValue && owedBefore == owedNow)
            return;

        if (owedNow && !owedBefore)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.BorrowingStarted,
                before is null ? null : Money(before.Value, previous), Money(after!.Value, current), true,
                before is null
                    ? $"{subject}: the earlier figures did not show whether there was a loan; the broker's figures now show {Money(after.Value, current)} borrowed."
                    : $"{subject}: the broker's figures showed no loan and now show {Money(after.Value, current)} borrowed."));
        }
        else if (owedBefore && after is not null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.BorrowingEnded,
                Money(before!.Value, previous), Money(after.Value, current), false,
                $"{subject}: the broker's figures showed {Money(before.Value, previous)} borrowed and now show no loan."));
        }
        else if (after is null)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StoppedReporting, Money(before!.Value, previous), null,
                NeedsAttention: true,
                owedBefore
                    ? $"{subject}: the broker's figures showed {Money(before.Value, previous)} borrowed and the later figures cannot show whether there is a loan. Unknown is not repaid."
                    : $"{subject}: the broker's figures showed no loan and the later figures cannot show whether there is one."));
        }
        else
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.StartedReporting, null, Money(after.Value, current), false,
                $"{subject}: the earlier figures did not show whether there was a loan; the broker's figures now show none."));
        }
    }

    private static void Maintenance(
        List<BrokerAccountChangeDto> changes, BrokerReportedAccountStateDto previous, BrokerReportedAccountStateDto current)
    {
        const string subject = "Maintenance requirement";
        var (before, beforeBasis) = BrokerFinancingCapacity.MaintenanceHeadroom(previous);
        var (after, afterBasis) = BrokerFinancingCapacity.MaintenanceHeadroom(current);
        if (after is not { } now)
            return;
        // Two headroom figures on different bases are differently defined and are not compared.
        var earlier = beforeBasis == afterBasis ? before : null;
        if (earlier is not { } was)
        {
            // A shortfall is said even when the earlier side is unknown; a figure at or above the
            // requirement with nothing to compare it with is not a recovery.
            if (now < 0m)
            {
                changes.Add(new(subject, BrokerAccountChangeKindDto.FellBelowMaintenance, null, Money(now, current), true,
                    $"{subject}: the earlier report gave no comparable headroom figure; reported headroom is now {Money(now, current)}, below the requirement on the reported figures."));
            }
            return;
        }

        if ((was < 0m) == (now < 0m))
            return;
        if (now < 0m)
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.FellBelowMaintenance,
                Money(was, previous), Money(now, current), true,
                $"{subject}: reported headroom was {Money(was, previous)} and is now {Money(now, current)}, below the requirement on the reported figures."));
        }
        else
        {
            changes.Add(new(subject, BrokerAccountChangeKindDto.RecoveredAboveMaintenance,
                Money(was, previous), Money(now, current), false,
                $"{subject}: reported headroom was {Money(was, previous)}, below the requirement, and is now {Money(now, current)}."));
        }
    }

    private static string? Currency(BrokerReportedAccountStateDto state)
        => string.IsNullOrWhiteSpace(state.Currency) ? null : state.Currency.Trim().ToUpperInvariant();

    private static string Money(decimal amount, BrokerReportedAccountStateDto state)
        => $"{amount.ToString("N2", CultureInfo.InvariantCulture)} {Currency(state)}";

    internal static string EnvironmentLabel(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment) || string.Equals(environment.Trim(), "unknown", StringComparison.OrdinalIgnoreCase))
            return BrokerFinancingCapacity.UnknownEnvironment;
        var trimmed = environment.Trim();
        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..].ToLowerInvariant();
    }

    private static string Count(int count, string singular, string plural)
        => $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? singular : plural)}";
}
