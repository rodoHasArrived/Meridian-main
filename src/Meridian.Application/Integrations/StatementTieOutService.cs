using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Reconciliation;
using Meridian.PortfolioRecords.FundAccounts;

namespace Meridian.Application.Integrations;

public sealed record RecordedPosition(string Symbol, decimal Quantity)
{
    public string? PositionId { get; init; }
    public string? Name { get; init; }
    public string? AssetClass { get; init; }
    public string? Currency { get; init; }

    /// <summary>Null when the broker gave no value.</summary>
    public decimal? MarketValue { get; init; }
    public decimal? UnrealizedGain { get; init; }
}

/// <param name="IsComplete">False when the broker did not certify that the list holds every position.</param>
public sealed record RecordedPositions(IReadOnlyList<RecordedPosition> Positions, bool IsComplete, DateTimeOffset ReadAt);

/// <summary>Reads the positions retained together with one synced or read-only balance, or null when none are.</summary>
public delegate Task<RecordedPositions?> RecordedPositionReader(Guid accountId, AccountBalanceSnapshotDto balance, CancellationToken ct);

/// <summary>
/// Checks one account against its accepted statement for a date the operator chooses. Cash and the quantity
/// of every position are compared with the balance Meridian recorded separately for that date. A statement
/// is never compared with itself.
/// </summary>
public sealed class StatementTieOutService(IFundAccountService accounts, RecordedPositionReader positions, TimeProvider? timeProvider = null)
{
    private const string CashCategory = "Cash";
    private const string PositionCategory = "Positions";
    private const string ValueCategory = "SecuritiesValue";
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Compares without recording. A null date means the latest accepted statement.</summary>
    public async Task<StatementTieOutDto?> ReviewAsync(Guid accountId, DateOnly? statementDate, CancellationToken ct = default)
        => (await CompareAsync(accountId, statementDate, ct).ConfigureAwait(false))?.View;

    /// <summary>Compares again and records the result, so what is kept always reflects the current records.</summary>
    public async Task<StatementTieOutDto?> RecordAsync(Guid accountId, DateOnly statementDate, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (statementDate > DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            throw new ArgumentOutOfRangeException(nameof(statementDate), "The statement date is in the future.");
        if (await CompareAsync(accountId, statementDate, ct).ConfigureAwait(false) is not { } comparison)
            return null;

        await accounts.RecordStatementTieOutAsync(new(accountId, statementDate, actor, comparison.Checks), ct).ConfigureAwait(false);
        return await ReviewAsync(accountId, statementDate, ct).ConfigureAwait(false);
    }

    private async Task<Comparison?> CompareAsync(Guid accountId, DateOnly? requested, CancellationToken ct)
    {
        if (await accounts.GetAccountAsync(accountId, ct).ConfigureAwait(false) is not { } account)
            return null;

        var history = await accounts.GetBalanceHistoryAsync(accountId, ct: ct).ConfigureAwait(false);
        var separateDates = history.Where(static row => !StatementBalanceSource.IsStatement(row.Source))
            .Select(static row => row.AsOfDate).ToHashSet();
        var dates = history.Where(static row => StatementBalanceSource.IsStatement(row.Source))
            .Select(static row => row.AsOfDate).Distinct().OrderDescending()
            .Select(date => new StatementTieOutDateDto(date, separateDates.Contains(date))).ToArray();
        var date = requested ?? dates.FirstOrDefault()?.Date;
        var runs = await accounts.GetReconciliationRunsAsync(accountId, ct).ConfigureAwait(false);
        var results = (await accounts.GetReconciliationResultsForAccountsAsync([accountId], ct: ct).ConfigureAwait(false))
            .ToLookup(static result => result.ReconciliationRunId);
        var last = StatementTieOut.Latest(runs, results) is { } recorded
            ? new StatementTieOutRecordDto(recorded.Run.AsOfDate, StatementTieOut.CurrentStatus(recorded.Run, recorded.Status, history),
                recorded.Run.RequestedAt, recorded.Run.RequestedBy)
            : null;

        var onDate = history.Where(row => row.AsOfDate == date).OrderByDescending(static row => row.RecordedAt).ToArray();
        var notes = new List<string>();
        var checks = new List<StatementTieOutCheck>();
        if (onDate.FirstOrDefault(static row => StatementBalanceSource.IsStatement(row.Source)) is not { } statement)
        {
            checks.Add(new(StatementTieOut.Missing, CashCategory, null, null, date is null
                ? "No statement has been accepted for this account. Import one and accept its holdings."
                : $"No statement has been accepted for {IsoDate(date.Value)}. Import it and accept its holdings, or choose another date."));
        }
        else if ((onDate.FirstOrDefault(static row => IsSynced(row)) ?? onDate.FirstOrDefault(static row => ObservedBalanceSource.IsObserved(row.Source))
                ?? onDate.FirstOrDefault(static row => !StatementBalanceSource.IsStatement(row.Source)))
            is not { } separate)
        {
            checks.Add(new(StatementTieOut.OnlyRecord, CashCategory, null, statement.CashBalance,
                $"The statement is the only record for {IsoDate(statement.AsOfDate)}, so there is nothing separate to check it against."));
        }
        else
        {
            var openSymbols = runs.Where(run => run.AsOfDate == statement.AsOfDate)
                .SelectMany(run => results[run.ReconciliationRunId])
                .Where(static result => result.IsOpenBreak)
                .Select(static result => StatementTieOut.SymbolOf(result.CheckLabel)).OfType<string>();
            await AddComparisonsAsync(account.AccountId, statement, separate, openSymbols, checks, notes, ct).ConfigureAwait(false);
        }

        var status = StatusOf(checks);
        var view = new StatementTieOutDto(accountId, account.DisplayName, onDate.FirstOrDefault()?.Currency ?? account.BaseCurrency, date, status,
            Summarize(status, checks), [.. checks.Where(static check => check.Label is not (StatementTieOut.Missing or StatementTieOut.OnlyRecord)).Select(Row)],
            notes, dates, last);
        return new Comparison(view, checks);
    }

    private async Task AddComparisonsAsync(Guid accountId, AccountBalanceSnapshotDto statement, AccountBalanceSnapshotDto separate,
        IEnumerable<string> openSymbols, List<StatementTieOutCheck> checks, List<string> notes, CancellationToken ct)
    {
        var date = IsoDate(statement.AsOfDate);
        if (!SameCurrency(statement.Currency, separate.Currency))
        {
            var reason = $"The statement is in {statement.Currency} and the recorded balance is in {separate.Currency}, so they cannot be compared.";
            checks.Add(new(StatementTieOut.Cash, CashCategory, null, statement.CashBalance, reason));
            checks.Add(new(StatementTieOut.Positions, PositionCategory, null, null, reason));
            return;
        }

        checks.Add(new(StatementTieOut.Cash, CashCategory, separate.CashBalance, statement.CashBalance,
            $"Recorded cash compared with the statement's closing cash for {date}."));

        var stated = await ReadStatedPositionsAsync(accountId, statement, ct).ConfigureAwait(false);
        var recorded = IsSynced(separate) || ObservedBalanceSource.IsObserved(separate.Source) ? await positions(accountId, separate, ct).ConfigureAwait(false) : null;
        // Interest a broker reports apart from its positions is part of what a statement values them at.
        var recordedValue = separate.SecuritiesMarketValue + (separate.AccruedInterest ?? 0m);
        var statedValue = statement.SecuritiesMarketValue + (statement.AccruedInterest ?? 0m);
        if (stated is null)
        {
            checks.Add(new(StatementTieOut.Positions, PositionCategory, null, null,
                "The statement's accepted positions could not be matched to its balance, so quantities were not compared."));
        }
        else if (recorded is null)
        {
            // Without the positions, the value is the only evidence about the holdings.
            checks.Add(new(StatementTieOut.SecuritiesValue, ValueCategory, recordedValue, statedValue,
                "No positions were kept with the recorded balance, so the total value of the securities was compared instead of each quantity.",
                Tolerance: 0.01m * stated.Count));
            return;
        }
        else
        {
            var recordedBySymbol = Quantities(recorded.Positions);
            // A position that has since disappeared from both sides agrees at zero, which settles its earlier break.
            foreach (var symbol in stated.Keys.Union(recordedBySymbol.Keys).Union(openSymbols).Order(StringComparer.Ordinal))
            {
                decimal? held = recordedBySymbol.TryGetValue(symbol, out var quantity) ? quantity : recorded.IsComplete ? 0m : null;
                checks.Add(new(StatementTieOut.Position(symbol), PositionCategory, held, stated.GetValueOrDefault(symbol),
                    held is null
                        ? "The broker did not confirm that its position list was complete, so a missing position is not proof of a difference."
                        : $"Recorded quantity compared with the statement's quantity for {date}."));
            }
        }

        if (recordedValue is { } value && statedValue is { } statementValue && value != statementValue)
            notes.Add($"The securities are valued at {Money(value, statement.Currency)} in the recorded balance and {Money(statementValue, statement.Currency)} on the statement. "
                + "Prices were taken at different times, so a value difference alone is not counted as a difference.");
        if (recorded is not null)
            notes.Add($"The broker was read at {recorded.ReadAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. "
                + "A trade or payment later that day would show as a difference.");
    }

    private async Task<IReadOnlyDictionary<string, decimal>?> ReadStatedPositionsAsync(
        Guid accountId, AccountBalanceSnapshotDto statement, CancellationToken ct)
    {
        var snapshot = await accounts.GetCustodianSnapshotAsync(accountId, statement.AsOfDate, ct: ct).ConfigureAwait(false);
        return snapshot?.Batch is { } batch && batch.AsOfDate == statement.AsOfDate
            && batch.Authority?.SourceEvidenceId == StatementBalanceSource.EvidenceFor(statement.ExternalReference)
                ? Quantities(snapshot.Lines.Select(static line => new RecordedPosition(line.Identifier, line.Quantity))) : null;
    }

    private static Dictionary<string, decimal> Quantities(IEnumerable<RecordedPosition> rows)
        => rows.GroupBy(static row => CanonicalSymbol(row.Symbol), StringComparer.Ordinal)
            .Select(static group => (Symbol: group.Key, Quantity: group.Sum(static row => row.Quantity)))
            .Where(static row => row.Quantity != 0m)
            .ToDictionary(static row => row.Symbol, static row => row.Quantity, StringComparer.Ordinal);

    /// <summary>Institutions write one share class as "ABC B", "ABC.B", "ABC/B" or "ABC-B".</summary>
    private static string CanonicalSymbol(string symbol)
        => string.Join('.', symbol.ToUpperInvariant().Split([' ', '.', '/', '-'], StringSplitOptions.RemoveEmptyEntries));

    // Two balances that both omit their currency are not known to share one.
    private static bool SameCurrency(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsSynced(AccountBalanceSnapshotDto row)
        => row.Source?.StartsWith("brokerage-sync:", StringComparison.OrdinalIgnoreCase) == true;

    private static StatementTieOutStatus StatusOf(List<StatementTieOutCheck> checks)
        => checks.Any(static check => check.Label == StatementTieOut.Missing) ? StatementTieOutStatus.StatementMissing
            : checks.Any(static check => check.Label == StatementTieOut.OnlyRecord) ? StatementTieOutStatus.NothingToCompare
            : checks.Any(static check => ResultOf(check) == StatementTieOutRowResult.Differs) ? StatementTieOutStatus.Differences
            : checks.All(static check => ResultOf(check) == StatementTieOutRowResult.Matches) ? StatementTieOutStatus.Matches
            : StatementTieOutStatus.Incomplete;

    private static StatementTieOutRowResult ResultOf(StatementTieOutCheck check)
        => (check.Recorded - check.Stated) is not { } difference ? StatementTieOutRowResult.NotCompared
            : Math.Abs(difference) <= check.Tolerance ? StatementTieOutRowResult.Matches : StatementTieOutRowResult.Differs;

    private static StatementTieOutRowDto Row(StatementTieOutCheck check)
        => new(check.Label, StatementTieOut.SymbolOf(check.Label) ?? check.Label switch
        {
            StatementTieOut.Cash => "Cash",
            StatementTieOut.SecuritiesValue => "Securities, total value",
            _ => "Positions"
        }, check.Recorded, check.Stated, check.Recorded - check.Stated, ResultOf(check), check.Reason);

    private static string Summarize(StatementTieOutStatus status, List<StatementTieOutCheck> checks) => status switch
    {
        StatementTieOutStatus.Matches => checks.Any(static check => check.Label == StatementTieOut.SecuritiesValue)
            ? "Cash and the total value of the securities agree with the statement. Quantities were not compared."
            : "Cash and every position quantity agree with the statement.",
        StatementTieOutStatus.Differences =>
            $"{checks.Count(static check => ResultOf(check) == StatementTieOutRowResult.Differs)} of {checks.Count} comparison(s) differ from the statement.",
        StatementTieOutStatus.Incomplete => "Nothing differs, but part of the statement could not be compared.",
        _ => checks[0].Reason
    };

    private static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Money(decimal value, string currency)
        => $"{value.ToString("#,##0.00", CultureInfo.InvariantCulture)} {currency}";

    private sealed record Comparison(StatementTieOutDto View, IReadOnlyList<StatementTieOutCheck> Checks);
}
