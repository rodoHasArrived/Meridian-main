using Meridian.FSharp.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// Double-entry accounting ledger.
/// Holds all <see cref="JournalEntry"/> records posted during a run and provides
/// account-balance queries, filtered journal views, and trial-balance summaries.
/// </summary>
/// <remarks>
/// <para>
/// Every economic event (fill, commission, margin interest, transfers, etc.) is recorded as
/// a balanced journal entry: the sum of debits always equals the sum of credits.
/// </para>
/// <para>
/// Normal-balance rules followed here:
/// <list type="bullet">
///   <item><term>Asset / Expense</term><description>Debit-normal (debit increases, credit decreases).</description></item>
///   <item><term>Liability / Equity / Revenue</term><description>Credit-normal (credit increases, debit decreases).</description></item>
/// </list>
/// </para>
/// </remarks>
public sealed class Ledger : IReadOnlyLedger
{
    private readonly List<JournalEntry> _journal = [];
    private readonly IReadOnlyList<JournalEntry> _journalView;
    private readonly HashSet<Guid> _journalEntryIds = [];
    private readonly HashSet<Guid> _ledgerEntryIds = [];
    private readonly Dictionary<LedgerAccount, AccountTotals> _accountTotals = [];
    private readonly Dictionary<LedgerAccount, List<AccountBalanceSnapshot>> _accountBalanceSnapshots = [];
    private readonly Dictionary<LedgerAccount, List<AccountLinePosting>> _accountLines = [];
    private readonly Dictionary<(LedgerAccount Account, string ScopeKey), DimensionalBalanceSeries>
        _dimensionalBalanceSnapshots = [];
    private readonly Dictionary<string, HashSet<DimensionalBalanceSeries>>
        _dimensionalBalanceSeriesIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ScopedLedgerLinePosting>>
        _dimensionalPostingIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ScopedLedgerLinePosting>>
        _financialAccountPostingIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LedgerPostingCountSnapshot> _postingCountSnapshots = [];
    private long _ledgerLineSequence;
    private long _journalPostingSequence;

    /// <summary>
    /// Creates an unbound ledger that accepts any account and lines without currency detail.
    /// </summary>
    /// <remarks>
    /// Transitional: fund, partnership, consolidation, lending and workbench callers still post
    /// accounts outside the posting chart. New posting paths must use
    /// <see cref="Ledger(LedgerPolicy)"/> so unknown accounts and missing currency fail closed.
    /// </remarks>
    public Ledger()
    {
        _journalView = _journal.AsReadOnly();
    }

    /// <summary>
    /// Creates a ledger bound to <paramref name="policy"/>: every line must use an account
    /// registered in the policy's chart and carry currency detail in its functional currency.
    /// </summary>
    public Ledger(LedgerPolicy policy)
        : this()
    {
        Policy = policy ?? throw new ArgumentNullException(nameof(policy));
    }

    /// <summary>The posting rules this ledger enforces, or <c>null</c> for a transitional unbound ledger.</summary>
    public LedgerPolicy? Policy { get; }

    private Action<JournalEntry>[] _postingObservers = [];

    /// <summary>
    /// Registers a callback that receives every journal entry after it has been validated and
    /// posted, in posting order. Used to stream a ledger into a durable journal log. Observers run
    /// synchronously on the posting thread, so they must hand work off rather than block on I/O.
    /// </summary>
    public void AddPostingObserver(Action<JournalEntry> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        _postingObservers = [.. _postingObservers, observer];
    }

    /// <summary>All journal entries in chronological posting order.</summary>
    public IReadOnlyList<JournalEntry> Journal => _journalView;

    /// <summary>All accounts that have been posted to, in first-seen order.</summary>
    public IReadOnlyCollection<LedgerAccount> Accounts => _accountTotals.Keys;

    /// <summary>Total number of journal entries posted to this ledger.</summary>
    public int JournalEntryCount => _journal.Count;

    /// <summary>Total number of individual ledger entry lines (debit/credit rows) posted.</summary>
    public int TotalLedgerEntryCount => _ledgerEntryIds.Count;

    /// <summary>
    /// Posts a <see cref="JournalEntry"/> to the ledger.
    /// </summary>
    /// <param name="entry">The journal entry to post.</param>
    /// <exception cref="LedgerValidationException">Thrown when the entry fails validation.</exception>
    public void Post(JournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        ValidateJournalEntry(entry);

        var postingSequence = ++_journalPostingSequence;
        InsertJournalEntry(entry);
        _journalEntryIds.Add(entry.JournalEntryId);

        foreach (var line in entry.Lines)
        {
            _ledgerEntryIds.Add(line.EntryId);

            if (!_accountTotals.TryGetValue(line.Account, out var totals))
                totals = AccountTotals.Empty;

            _accountTotals[line.Account] = totals.Add(line.Debit, line.Credit, entry.Timestamp);
            var snapshot = AddAccountBalanceSnapshot(line);
            AddAccountLinePosting(entry, line, snapshot.Sequence);
            AddDimensionalBalanceSnapshot(line, snapshot);
            AddScopedPostingIndexes(entry.JournalEntryId, line, snapshot.Sequence);
        }

        AddPostingCountSnapshot(entry, postingSequence);

        foreach (var observer in _postingObservers)
            observer(entry);
    }

    /// <summary>Returns all individual ledger lines posted to <paramref name="account"/>.</summary>
    public IReadOnlyList<LedgerEntry> GetEntries(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetEntries(account, from: null, to: null);
    }

    /// <summary>
    /// Returns all individual ledger lines posted to <paramref name="account"/> within the supplied time range.
    /// </summary>
    public IReadOnlyList<LedgerEntry> GetEntries(LedgerAccount account, DateTimeOffset? from, DateTimeOffset? to)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureValidRange(from, to);

        if (!_accountLines.TryGetValue(account, out var postings))
            return [];

        var (start, end) = FindAccountLineRange(postings, from, to);
        var result = new List<LedgerEntry>(end - start);
        for (var index = start; index < end; index++)
            result.Add(postings[index].Line);

        return result;
    }

    /// <summary>
    /// Returns the net balance for <paramref name="account"/> using normal-balance rules.
    /// Assets and expenses carry debit-normal balances (debits − credits).
    /// Liabilities, equity, and revenues carry credit-normal balances (credits − debits).
    /// </summary>
    public decimal GetBalance(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);

        return _accountTotals.TryGetValue(account, out var totals)
            ? CalculateNetBalance(account, totals.Debits, totals.Credits)
            : 0m;
    }

    /// <summary>
    /// Returns the balance for <paramref name="account"/> considering only postings on or before <paramref name="timestamp"/>.
    /// </summary>
    public decimal GetBalanceAsOf(LedgerAccount account, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (!_accountBalanceSnapshots.TryGetValue(account, out var snapshots))
        {
            return 0m;
        }

        var index = LastAccountBalanceSnapshotAtOrBefore(snapshots, timestamp);
        return index < 0
            ? 0m
            : CalculateNetBalance(account, snapshots[index].Debits, snapshots[index].Credits);
    }

    /// <summary>
    /// Returns journal entries matching the supplied range and optional description filter.
    /// </summary>
    public IReadOnlyList<JournalEntry> GetJournalEntries(
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        string? descriptionContains = null)
    {
        return GetJournalEntries(new LedgerQuery(from, to, descriptionContains));
    }

    /// <summary>
    /// Returns journal entries matching the supplied structured query.
    /// </summary>
    public IReadOnlyList<JournalEntry> GetJournalEntries(LedgerQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        EnsureValidRange(query.From, query.To);

        IEnumerable<JournalEntry> filtered = _journal;

        if (query.From is not null || query.To is not null)
            filtered = filtered.Where(entry => IsWithinRange(entry.Timestamp, query.From, query.To));

        if (!string.IsNullOrWhiteSpace(query.DescriptionContains))
            filtered = filtered.Where(entry => entry.Description.Contains(query.DescriptionContains, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.ActivityType))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.ActivityType, query.ActivityType, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.Symbol))
        {
            var normalizedSymbol = query.Symbol.Trim().ToUpperInvariant();
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.Symbol, normalizedSymbol, StringComparison.OrdinalIgnoreCase));
        }

        if (query.OrderId is not null)
            filtered = filtered.Where(entry => entry.Metadata.OrderId == query.OrderId);

        if (query.FillId is not null)
            filtered = filtered.Where(entry => entry.Metadata.FillId == query.FillId);

        if (query.SecurityId is not null)
            filtered = filtered.Where(entry => entry.Metadata.SecurityId == query.SecurityId);

        if (!string.IsNullOrWhiteSpace(query.ProjectId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.ProjectId, query.ProjectId, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.LedgerBook))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.LedgerBook, query.LedgerBook, StringComparison.OrdinalIgnoreCase));

        if (query.LedgerView is not null)
            filtered = filtered.Where(entry => entry.Metadata.LedgerView == query.LedgerView);

        if (!string.IsNullOrWhiteSpace(query.ScenarioId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.ScenarioId, query.ScenarioId, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.StrategyId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.StrategyId, query.StrategyId, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.FinancialAccountId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.FinancialAccountId, query.FinancialAccountId, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.CounterpartyAccountId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.CounterpartyAccountId, query.CounterpartyAccountId, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.Institution))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.Institution, query.Institution, StringComparison.OrdinalIgnoreCase));

        if (query.AccountType is not null)
            filtered = filtered.Where(entry => entry.Lines.Any(l => l.Account.AccountType == query.AccountType.Value));

        if (query.EffectiveDate is not null)
            filtered = filtered.Where(entry => entry.Metadata.EffectiveDate == query.EffectiveDate.Value);

        if (!string.IsNullOrWhiteSpace(query.IdempotencyKey))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.IdempotencyKey, query.IdempotencyKey.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.FundEventId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.FundEventId, query.FundEventId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.FundEventType))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.FundEventType, query.FundEventType.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.CapitalAccountId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.CapitalAccountId, query.CapitalAccountId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.InvestorId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.InvestorId, query.InvestorId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.PaymentIntentId))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.PaymentIntentId, query.PaymentIntentId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query.SettlementReference))
            filtered = filtered.Where(entry => string.Equals(entry.Metadata.SettlementReference, query.SettlementReference.Trim(), StringComparison.OrdinalIgnoreCase));

        if (query.LineDimensions is not null)
            filtered = filtered.Where(entry => entry.Lines.Any(line => MatchesLineDimensions(line.Dimensions, query.LineDimensions)));

        if (!string.IsNullOrWhiteSpace(query.RunId))
        {
            // Run ids are compared ordinally, as the posted-run ledger source compares them.
            var runId = query.RunId.Trim();
            filtered = filtered.Where(entry =>
                entry.Metadata.Tags is { } tags
                && tags.TryGetValue(LedgerQuery.StrategyRunIdTag, out var entryRunId)
                && string.Equals(entryRunId, runId, StringComparison.Ordinal));
        }

        return filtered.ToList();
    }

    /// <summary>
    /// Returns whether the ledger contains postings for <paramref name="account"/>.
    /// </summary>
    public bool HasAccount(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return _accountTotals.ContainsKey(account);
    }

    /// <summary>
    /// Returns a summarized view of a posted account, including totals and posting metadata.
    /// Accounts with no activity return a zero-valued summary.
    /// </summary>
    public LedgerAccountSummary GetAccountSummary(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (!_accountTotals.TryGetValue(account, out var totals))
            return LedgerAccountSummary.Empty(account);

        return new LedgerAccountSummary(
            account,
            CalculateNetBalance(account, totals.Debits, totals.Credits),
            totals.Debits,
            totals.Credits,
            totals.EntryCount,
            totals.FirstPostedAt,
            totals.LastPostedAt);
    }

    /// <summary>
    /// Returns account summaries for every posted account, optionally filtered by account type and account scope.
    /// </summary>
    public IReadOnlyList<LedgerAccountSummary> SummarizeAccounts(
        LedgerAccountType? accountType = null,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
    {
        if (lineDimensions is not null)
        {
            return BuildAccountTotalsFromLines(timestamp: null, accountType, financialAccountId, lineDimensions)
                .Select(pair => BuildAccountSummary(pair.Key, pair.Value))
                .OrderBy(summary => summary.Account.AccountType)
                .ThenBy(summary => summary.Account.Name, StringComparer.Ordinal)
                .ThenBy(summary => summary.Account.Symbol, StringComparer.Ordinal)
                .ThenBy(summary => summary.Account.FinancialAccountId, StringComparer.Ordinal)
                .ToList();
        }

        return _accountTotals
            .Where(pair => accountType is null || pair.Key.AccountType == accountType)
            .Where(pair => MatchesFinancialAccount(pair.Key, financialAccountId))
            .Select(pair => BuildAccountSummary(pair.Key, pair.Value))
            .OrderBy(summary => summary.Account.AccountType)
            .ThenBy(summary => summary.Account.Name, StringComparer.Ordinal)
            .ThenBy(summary => summary.Account.Symbol, StringComparer.Ordinal)
            .ThenBy(summary => summary.Account.FinancialAccountId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Returns a trial balance mapping every account that has been posted to its net balance.
    /// If accounting is correct the sum of asset and expense balances equals the sum of liability,
    /// equity, and revenue balances (the accounting equation holds).
    /// </summary>
    public IReadOnlyDictionary<LedgerAccount, decimal> TrialBalance(
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
    {
        if (LedgerLineDimensionSetNormalizer.Canonicalize(lineDimensions) is { } canonicalDimensions)
            return BuildTrialBalanceFromDimensionSnapshots(timestamp: null, financialAccountId, canonicalDimensions);

        var result = new Dictionary<LedgerAccount, decimal>(_accountTotals.Count);
        foreach (var (account, totals) in _accountTotals)
        {
            if (!MatchesFinancialAccount(account, financialAccountId))
                continue;

            result[account] = CalculateNetBalance(account, totals.Debits, totals.Credits);
        }

        return result;
    }

    /// <summary>
    /// Returns a trial balance as of the supplied timestamp.
    /// </summary>
    public IReadOnlyDictionary<LedgerAccount, decimal> TrialBalanceAsOf(
        DateTimeOffset timestamp,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
    {
        if (LedgerLineDimensionSetNormalizer.Canonicalize(lineDimensions) is { } canonicalDimensions)
            return BuildTrialBalanceFromDimensionSnapshots(timestamp, financialAccountId, canonicalDimensions);

        var result = new Dictionary<LedgerAccount, decimal>();
        foreach (var (account, snapshots) in _accountBalanceSnapshots)
        {
            if (!MatchesFinancialAccount(account, financialAccountId))
                continue;

            var index = LastAccountBalanceSnapshotAtOrBefore(snapshots, timestamp);
            if (index < 0)
                continue;

            result[account] = CalculateNetBalance(account, snapshots[index].Debits, snapshots[index].Credits);
        }

        return result;
    }

    private IReadOnlyDictionary<LedgerAccount, decimal> BuildTrialBalanceFromDimensionSnapshots(
        DateTimeOffset? timestamp,
        string? financialAccountId,
        LedgerLineDimensionSet lineDimensions)
    {
        var result = new Dictionary<LedgerAccount, decimal>();
        var candidateSeries = FindCandidateDimensionSeries(lineDimensions);
        if (candidateSeries is null)
            return result;

        foreach (var series in candidateSeries)
        {
            if (!MatchesFinancialAccount(series.Account, financialAccountId) ||
                !MatchesLineDimensions(series.Dimensions, lineDimensions))
            {
                continue;
            }

            var index = timestamp is null
                ? series.Snapshots.Count - 1
                : LastAccountBalanceSnapshotAtOrBefore(series.Snapshots, timestamp.Value);
            if (index < 0)
                continue;

            var snapshot = series.Snapshots[index];
            result.TryGetValue(series.Account, out var current);
            result[series.Account] = current +
                CalculateNetBalance(series.Account, snapshot.Debits, snapshot.Credits);
        }

        return result;
    }

    /// <summary>
    /// Returns running-balance checkpoints for an account in chronological order.
    /// </summary>
    public IReadOnlyList<LedgerBalancePoint> GetRunningBalance(LedgerAccount account, DateTimeOffset? from = null, DateTimeOffset? to = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        EnsureValidRange(from, to);

        var points = new List<LedgerBalancePoint>();
        if (!_accountLines.TryGetValue(account, out var postings))
            return points;

        var runningBalance = from.HasValue
            ? GetBalanceAsOf(account, from.Value.AddTicks(-1))
            : 0m;

        var (index, end) = FindAccountLineRange(postings, from, to);
        while (index < end)
        {
            // An account's lines from one journal are contiguous in the index, in line order.
            var journalEntry = postings[index].Journal;
            var debit = 0m;
            var credit = 0m;
            for (; index < end && ReferenceEquals(postings[index].Journal, journalEntry); index++)
            {
                debit += postings[index].Line.Debit;
                credit += postings[index].Line.Credit;
            }

            if (debit == 0m && credit == 0m)
                continue;

            runningBalance += CalculateNetBalance(account, debit, credit);
            points.Add(new LedgerBalancePoint(
                journalEntry.Timestamp,
                journalEntry.JournalEntryId,
                journalEntry.Description,
                debit,
                credit,
                runningBalance,
                journalEntry.Metadata));
        }

        return points;
    }

    /// <summary>
    /// Returns point-in-time balances and posting counts.
    /// </summary>
    public LedgerSnapshot SnapshotAsOf(
        DateTimeOffset timestamp,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
    {
        var canonicalDimensions = LedgerLineDimensionSetNormalizer.Canonicalize(lineDimensions);
        var balances = TrialBalanceAsOf(timestamp, financialAccountId, canonicalDimensions);
        if (string.IsNullOrWhiteSpace(financialAccountId) && canonicalDimensions is null)
        {
            var index = LastPostingCountSnapshotAtOrBefore(timestamp);
            return index < 0
                ? new LedgerSnapshot(timestamp, balances, 0, 0)
                : new LedgerSnapshot(
                    timestamp,
                    balances,
                    _postingCountSnapshots[index].JournalCount,
                    _postingCountSnapshots[index].LedgerEntryCount);
        }

        var (journalCount, ledgerEntryCount) = GetScopedPostingCountsAsOf(
            timestamp,
            financialAccountId,
            canonicalDimensions);

        return new LedgerSnapshot(timestamp, balances, journalCount, ledgerEntryCount);
    }

    /// <summary>
    /// Creates a balanced <see cref="JournalEntry"/> from a list of (account, debit, credit) tuples
    /// and immediately posts it. All lines share the same journal entry ID and timestamp.
    /// </summary>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="lines"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="description"/> is null or whitespace, or when <paramref name="lines"/> is empty.
    /// </exception>
    public void PostLines(
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit)> lines)
        => PostLines(timestamp, description, lines, metadata: null);

    /// <summary>
    /// Creates and posts a balanced journal entry with optional audit metadata.
    /// </summary>
    public void PostLines(
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit)> lines,
        JournalEntryMetadata? metadata)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (string.IsNullOrWhiteSpace(description))
            throw new ArgumentException("Journal entry description must not be null or whitespace.", nameof(description));
        if (lines.Count == 0)
            throw new ArgumentException("A journal entry must have at least one line.", nameof(lines));

        var journalId = Guid.NewGuid();
        var entries = lines
            .Select(l => CreatePostingLine(journalId, timestamp, l.account, l.debit, l.credit, description, null,
                StampFunctionalCurrency(l.debit, l.credit)))
            .ToList();

        Post(new JournalEntry(journalId, timestamp, description, entries, metadata));
    }

    /// <summary>
    /// Creates and posts a balanced journal entry with optional line-level dimensional accounting scope.
    /// </summary>
    public void PostLines(
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit, LedgerLineDimensionSet? dimensions)> lines,
        JournalEntryMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (string.IsNullOrWhiteSpace(description))
            throw new ArgumentException("Journal entry description must not be null or whitespace.", nameof(description));
        if (lines.Count == 0)
            throw new ArgumentException("A journal entry must have at least one line.", nameof(lines));

        var journalId = Guid.NewGuid();
        var entries = lines
            .Select(l => CreatePostingLine(journalId, timestamp, l.account, l.debit, l.credit, description, l.dimensions,
                StampFunctionalCurrency(l.debit, l.credit)))
            .ToList();

        Post(new JournalEntry(journalId, timestamp, description, entries, metadata));
    }

    /// <summary>
    /// Creates and posts a balanced journal entry whose lines carry explicit transaction-currency
    /// detail alongside their functional (base) debit/credit amounts.
    /// </summary>
    public void PostLines(
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit, LedgerLineDimensionSet? dimensions, LedgerEntryCurrency? currency)> lines,
        JournalEntryMetadata? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (string.IsNullOrWhiteSpace(description))
            throw new ArgumentException("Journal entry description must not be null or whitespace.", nameof(description));
        if (lines.Count == 0)
            throw new ArgumentException("A journal entry must have at least one line.", nameof(lines));

        var journalId = Guid.NewGuid();
        var entries = lines
            .Select(l => CreatePostingLine(journalId, timestamp, l.account, l.debit, l.credit, description, l.dimensions, l.currency))
            .ToList();

        Post(new JournalEntry(journalId, timestamp, description, entries, metadata));
    }

    private LedgerEntry CreatePostingLine(Guid journalId, DateTimeOffset timestamp, LedgerAccount account,
        decimal debit, decimal credit, string description, LedgerLineDimensionSet? dimensions, LedgerEntryCurrency? currency)
        => new(Guid.NewGuid(), journalId, timestamp, account, debit, credit, description, dimensions, currency)
        {
            ChartAccount = Policy?.Chart.GetPostingReference(account)
        };

    // Lines posted without currency detail are stated in the bound functional currency. Stamping it
    // here makes that explicit on the persisted line instead of leaving readers to infer it.
    // Invalid amounts are left to LedgerEntry, so its validation message is unchanged.
    private LedgerEntryCurrency? StampFunctionalCurrency(decimal debit, decimal credit)
        => Policy is null || debit < 0m || credit < 0m || (debit == 0m) == (credit == 0m)
            ? null
            : Policy.FunctionalAmount(debit, credit);

    private static LedgerAccountSummary BuildAccountSummary(LedgerAccount account, AccountTotals totals)
        => new(
            account,
            CalculateNetBalance(account, totals.Debits, totals.Credits),
            totals.Debits,
            totals.Credits,
            totals.EntryCount,
            totals.FirstPostedAt,
            totals.LastPostedAt);

    private IReadOnlyDictionary<LedgerAccount, AccountTotals> BuildAccountTotalsFromLines(
        DateTimeOffset? timestamp,
        LedgerAccountType? accountType,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions)
    {
        var result = new Dictionary<LedgerAccount, AccountTotals>();

        foreach (var journalEntry in _journal)
        {
            if (timestamp is not null && journalEntry.Timestamp > timestamp.Value)
                continue;

            foreach (var line in journalEntry.Lines)
            {
                if (accountType is not null && line.Account.AccountType != accountType.Value)
                    continue;

                if (!MatchesFinancialAccount(line.Account, financialAccountId))
                    continue;

                if (!MatchesLineDimensions(line.Dimensions, lineDimensions))
                    continue;

                result.TryGetValue(line.Account, out var current);
                result[line.Account] = current.Add(line.Debit, line.Credit, journalEntry.Timestamp);
            }
        }

        return result;
    }

    private AccountBalanceSnapshot AddAccountBalanceSnapshot(LedgerEntry line)
    {
        if (!_accountBalanceSnapshots.TryGetValue(line.Account, out var snapshots))
        {
            snapshots = [];
            _accountBalanceSnapshots[line.Account] = snapshots;
        }

        var snapshot = new AccountBalanceSnapshot(
            line.Timestamp,
            ++_ledgerLineSequence,
            line.Debit,
            line.Credit,
            Debits: 0m,
            Credits: 0m);
        var index = FindAccountBalanceInsertIndex(snapshots, snapshot);
        snapshots.Insert(index, snapshot);
        RecalculateAccountBalanceSnapshots(snapshots, index);
        return snapshot;
    }

    private void AddAccountLinePosting(JournalEntry entry, LedgerEntry line, long sequence)
    {
        if (!_accountLines.TryGetValue(line.Account, out var postings))
        {
            postings = [];
            _accountLines[line.Account] = postings;
        }

        // Same order as the journal: posting timestamp, then posting order (the line sequence
        // is monotonic across posts), so equal-timestamp journals keep their posting order.
        var posting = new AccountLinePosting(entry, sequence, line);
        if (postings.Count == 0 || CompareAccountLinePostings(postings[^1], posting) <= 0)
        {
            postings.Add(posting);
            return;
        }

        var low = 0;
        var high = postings.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (CompareAccountLinePostings(postings[mid], posting) <= 0)
                low = mid + 1;
            else
                high = mid;
        }

        postings.Insert(low, posting);
    }

    /// <summary>Returns the half-open index range of postings whose journal timestamp lies in [from, to].</summary>
    private static (int Start, int End) FindAccountLineRange(
        List<AccountLinePosting> postings,
        DateTimeOffset? from,
        DateTimeOffset? to)
    {
        var start = from is { } lower ? FirstAccountLineAtOrAfter(postings, lower) : 0;
        var end = to is { } upper ? FirstAccountLineAfter(postings, upper) : postings.Count;
        return (start, Math.Max(start, end));
    }

    private static int FirstAccountLineAtOrAfter(List<AccountLinePosting> postings, DateTimeOffset timestamp)
    {
        var low = 0;
        var high = postings.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (postings[mid].Journal.Timestamp < timestamp)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private static int FirstAccountLineAfter(List<AccountLinePosting> postings, DateTimeOffset timestamp)
    {
        var low = 0;
        var high = postings.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (postings[mid].Journal.Timestamp <= timestamp)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private static int CompareAccountLinePostings(AccountLinePosting left, AccountLinePosting right)
    {
        var timestamp = left.Journal.Timestamp.CompareTo(right.Journal.Timestamp);
        return timestamp != 0 ? timestamp : left.Sequence.CompareTo(right.Sequence);
    }

    private void AddDimensionalBalanceSnapshot(
        LedgerEntry line,
        AccountBalanceSnapshot snapshot)
    {
        var dimensions = LedgerLineDimensionSetNormalizer.Canonicalize(line.Dimensions);
        if (dimensions is null)
            return;

        var key = (line.Account, LedgerLineDimensionSetFields.BuildScopeKey(dimensions));
        if (!_dimensionalBalanceSnapshots.TryGetValue(key, out var series))
        {
            series = new DimensionalBalanceSeries(line.Account, dimensions, []);
            _dimensionalBalanceSnapshots[key] = series;
            foreach (var field in LedgerLineDimensionSetFields.Enumerate(dimensions))
            {
                var indexKey = BuildDimensionIndexKey(field);
                if (!_dimensionalBalanceSeriesIndex.TryGetValue(indexKey, out var indexedSeries))
                {
                    indexedSeries = [];
                    _dimensionalBalanceSeriesIndex[indexKey] = indexedSeries;
                }

                indexedSeries.Add(series);
            }
        }

        var index = FindAccountBalanceInsertIndex(series.Snapshots, snapshot);
        series.Snapshots.Insert(index, snapshot);
        RecalculateAccountBalanceSnapshots(series.Snapshots, index);
    }

    private IReadOnlyCollection<DimensionalBalanceSeries>? FindCandidateDimensionSeries(
        LedgerLineDimensionSet dimensions)
    {
        HashSet<DimensionalBalanceSeries>? smallest = null;
        foreach (var field in LedgerLineDimensionSetFields.Enumerate(dimensions))
        {
            if (!_dimensionalBalanceSeriesIndex.TryGetValue(BuildDimensionIndexKey(field), out var candidates))
                return null;

            if (smallest is null || candidates.Count < smallest.Count)
                smallest = candidates;
        }

        return smallest;
    }

    private void AddScopedPostingIndexes(Guid journalEntryId, LedgerEntry line, long sequence)
    {
        var dimensions = LedgerLineDimensionSetNormalizer.Canonicalize(line.Dimensions);
        var posting = new ScopedLedgerLinePosting(
            line.Timestamp,
            sequence,
            journalEntryId,
            line.Account,
            dimensions);

        if (!string.IsNullOrWhiteSpace(line.Account.FinancialAccountId))
        {
            var financialAccountId = line.Account.FinancialAccountId.Trim();
            if (!_financialAccountPostingIndex.TryGetValue(financialAccountId, out var postings))
            {
                postings = [];
                _financialAccountPostingIndex[financialAccountId] = postings;
            }

            InsertScopedPosting(postings, posting);
        }

        if (dimensions is null)
            return;

        foreach (var field in LedgerLineDimensionSetFields.Enumerate(dimensions))
        {
            var indexKey = BuildDimensionIndexKey(field);
            if (!_dimensionalPostingIndex.TryGetValue(indexKey, out var postings))
            {
                postings = [];
                _dimensionalPostingIndex[indexKey] = postings;
            }

            InsertScopedPosting(postings, posting);
        }
    }

    private (int JournalCount, int LedgerEntryCount) GetScopedPostingCountsAsOf(
        DateTimeOffset timestamp,
        string? financialAccountId,
        LedgerLineDimensionSet? dimensions)
    {
        IReadOnlyList<ScopedLedgerLinePosting>? candidates = null;
        if (!string.IsNullOrWhiteSpace(financialAccountId))
        {
            if (!_financialAccountPostingIndex.TryGetValue(financialAccountId.Trim(), out var accountPostings))
                return (0, 0);

            candidates = accountPostings;
        }

        if (dimensions is not null)
        {
            foreach (var field in LedgerLineDimensionSetFields.Enumerate(dimensions))
            {
                if (!_dimensionalPostingIndex.TryGetValue(BuildDimensionIndexKey(field), out var dimensionPostings))
                    return (0, 0);

                if (candidates is null || dimensionPostings.Count < candidates.Count)
                    candidates = dimensionPostings;
            }
        }

        if (candidates is null)
            return (0, 0);

        var journalIds = new HashSet<Guid>();
        var ledgerEntryCount = 0;
        var lastIndex = LastScopedPostingAtOrBefore(candidates, timestamp);
        for (var index = 0; index <= lastIndex; index++)
        {
            var posting = candidates[index];
            if (!MatchesFinancialAccount(posting.Account, financialAccountId) ||
                !MatchesLineDimensions(posting.Dimensions, dimensions))
            {
                continue;
            }

            journalIds.Add(posting.JournalEntryId);
            ledgerEntryCount++;
        }

        return (journalIds.Count, ledgerEntryCount);
    }

    private static void InsertScopedPosting(
        List<ScopedLedgerLinePosting> postings,
        ScopedLedgerLinePosting posting)
    {
        var low = 0;
        var high = postings.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (CompareScopedPostings(postings[mid], posting) <= 0)
                low = mid + 1;
            else
                high = mid;
        }

        postings.Insert(low, posting);
    }

    private static int LastScopedPostingAtOrBefore(
        IReadOnlyList<ScopedLedgerLinePosting> postings,
        DateTimeOffset timestamp)
    {
        var low = 0;
        var high = postings.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            if (postings[mid].Timestamp <= timestamp)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private static string BuildDimensionIndexKey(LedgerDimensionField field)
        => $"{field.Name.ToUpperInvariant()}\u001f{field.Value.ToUpperInvariant()}";

    private static int FindAccountBalanceInsertIndex(
        IReadOnlyList<AccountBalanceSnapshot> snapshots,
        AccountBalanceSnapshot snapshot)
    {
        var low = 0;
        var high = snapshots.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (CompareAccountBalanceSnapshots(snapshots[mid], snapshot) <= 0)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private static void RecalculateAccountBalanceSnapshots(List<AccountBalanceSnapshot> snapshots, int startIndex)
    {
        var debits = startIndex > 0 ? snapshots[startIndex - 1].Debits : 0m;
        var credits = startIndex > 0 ? snapshots[startIndex - 1].Credits : 0m;

        for (var index = startIndex; index < snapshots.Count; index++)
        {
            var snapshot = snapshots[index];
            debits += snapshot.DebitDelta;
            credits += snapshot.CreditDelta;
            snapshots[index] = snapshot with { Debits = debits, Credits = credits };
        }
    }

    private void InsertJournalEntry(JournalEntry entry)
    {
        var low = 0;
        var high = _journal.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (_journal[mid].Timestamp <= entry.Timestamp)
                low = mid + 1;
            else
                high = mid;
        }

        _journal.Insert(low, entry);
    }

    private void AddPostingCountSnapshot(JournalEntry entry, long postingSequence)
    {
        var snapshot = new LedgerPostingCountSnapshot(
            entry.Timestamp,
            postingSequence,
            JournalDelta: 1,
            LedgerEntryDelta: entry.Lines.Count,
            JournalCount: 0,
            LedgerEntryCount: 0);
        var index = FindPostingCountInsertIndex(snapshot);
        _postingCountSnapshots.Insert(index, snapshot);
        RecalculatePostingCountSnapshots(index);
    }

    private int FindPostingCountInsertIndex(LedgerPostingCountSnapshot snapshot)
    {
        var low = 0;
        var high = _postingCountSnapshots.Count;
        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (ComparePostingCountSnapshots(_postingCountSnapshots[mid], snapshot) <= 0)
                low = mid + 1;
            else
                high = mid;
        }

        return low;
    }

    private void RecalculatePostingCountSnapshots(int startIndex)
    {
        var journalCount = startIndex > 0 ? _postingCountSnapshots[startIndex - 1].JournalCount : 0;
        var ledgerEntryCount = startIndex > 0 ? _postingCountSnapshots[startIndex - 1].LedgerEntryCount : 0;

        for (var index = startIndex; index < _postingCountSnapshots.Count; index++)
        {
            var snapshot = _postingCountSnapshots[index];
            journalCount += snapshot.JournalDelta;
            ledgerEntryCount += snapshot.LedgerEntryDelta;
            _postingCountSnapshots[index] = snapshot with
            {
                JournalCount = journalCount,
                LedgerEntryCount = ledgerEntryCount
            };
        }
    }

    private void ValidateJournalEntry(JournalEntry entry)
    {
        var validation = LedgerInterop.ValidateJournalEntry(
            entry.JournalEntryId,
            entry.Timestamp,
            entry.Description,
            entry.Lines.Select(ToLedgerLineInput),
            _journalEntryIds,
            _ledgerEntryIds);

        if (!validation.IsValid)
            throw new LedgerValidationException(validation.Errors[0]);

        // The shared posting kernel validates the functional numeric amounts. Currency
        // evidence is carried by C# lines, so enforce its invariants before mutating indexes.
        if (!entry.IsBalanced)
            throw new LedgerValidationException("Journal entry does not balance in its declared currencies.");

        if (Policy is not null)
            ValidateAgainstPolicy(entry, Policy);
    }

    private static void ValidateAgainstPolicy(JournalEntry entry, LedgerPolicy policy)
    {
        foreach (var line in entry.Lines)
        {
            if (!policy.Chart.TryGetRegistered(line.Account, out _))
            {
                throw new LedgerValidationException(
                    $"Ledger entry '{line.EntryId}' posts to account '{line.Account}' ({line.Account.AccountType}), " +
                    "which is not registered in the chart of accounts.");
            }

            if (line.ChartAccount is not null && line.ChartAccount != policy.Chart.GetPostingReference(line.Account))
                throw new LedgerValidationException($"Ledger entry '{line.EntryId}' has conflicting chart account evidence.");

            if (line.Currency is null)
            {
                throw new LedgerValidationException(
                    $"Ledger entry '{line.EntryId}' has no currency; a bound ledger requires explicit " +
                    $"{policy.FunctionalCurrency} currency detail on every line.");
            }

            if (!string.Equals(line.Currency.FunctionalCurrency, policy.FunctionalCurrency, StringComparison.Ordinal))
            {
                throw new LedgerValidationException(
                    $"Ledger entry '{line.EntryId}' is stated in functional currency '{line.Currency.FunctionalCurrency}' " +
                    $"but the ledger's functional currency is '{policy.FunctionalCurrency}'.");
            }
        }
    }

    private static bool MatchesFinancialAccount(LedgerAccount account, string? financialAccountId)
        => string.IsNullOrWhiteSpace(financialAccountId)
            || string.Equals(account.FinancialAccountId, financialAccountId.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool MatchesLineDimensions(LedgerLineDimensionSet? actual, LedgerLineDimensionSet? expected)
        => LedgerLineDimensionSetNormalizer.Matches(actual, expected);

    private static bool HasValue(string? value)
        => !string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// Calculates the normal-balance net amount for an account using the shared posting kernel.
    /// </summary>
    public static decimal CalculateNetBalance(LedgerAccount account, decimal debits, decimal credits)
    {
        ArgumentNullException.ThrowIfNull(account);
        return CalculateNetBalance(account.AccountType, debits, credits);
    }

    /// <summary>
    /// Calculates the normal-balance net amount for an account type using the shared posting kernel.
    /// This is the single sanctioned entrypoint for debit/credit balance math; callers must not
    /// reimplement the <c>Asset/Expense =&gt; debits - credits</c> rule locally (see the
    /// <c>LedgerNetBalanceCentralizationTests</c> architecture guard).
    /// </summary>
    public static decimal CalculateNetBalance(LedgerAccountType accountType, decimal debits, decimal credits)
        => LedgerInterop.CalculateNetBalance((int)accountType, debits, credits);

    private static int LastAccountBalanceSnapshotAtOrBefore(
        IReadOnlyList<AccountBalanceSnapshot> snapshots,
        DateTimeOffset timestamp)
    {
        var low = 0;
        var high = snapshots.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            if (snapshots[mid].Timestamp <= timestamp)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private int LastPostingCountSnapshotAtOrBefore(DateTimeOffset timestamp)
    {
        var low = 0;
        var high = _postingCountSnapshots.Count - 1;
        var result = -1;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            if (_postingCountSnapshots[mid].Timestamp <= timestamp)
            {
                result = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return result;
    }

    private static int CompareAccountBalanceSnapshots(AccountBalanceSnapshot left, AccountBalanceSnapshot right)
    {
        var timestamp = left.Timestamp.CompareTo(right.Timestamp);
        return timestamp != 0 ? timestamp : left.Sequence.CompareTo(right.Sequence);
    }

    private static int ComparePostingCountSnapshots(LedgerPostingCountSnapshot left, LedgerPostingCountSnapshot right)
    {
        var timestamp = left.Timestamp.CompareTo(right.Timestamp);
        return timestamp != 0 ? timestamp : left.Sequence.CompareTo(right.Sequence);
    }

    private static int CompareScopedPostings(ScopedLedgerLinePosting left, ScopedLedgerLinePosting right)
    {
        var timestamp = left.Timestamp.CompareTo(right.Timestamp);
        return timestamp != 0 ? timestamp : left.Sequence.CompareTo(right.Sequence);
    }

    private static LedgerLineInput ToLedgerLineInput(LedgerEntry line) =>
        new()
        {
            EntryId = line.EntryId,
            JournalEntryId = line.JournalEntryId,
            Timestamp = line.Timestamp,
            AccountName = line.Account.Name,
            AccountType = (int)line.Account.AccountType,
            Symbol = line.Account.Symbol ?? string.Empty,
            FinancialAccountId = line.Account.FinancialAccountId ?? string.Empty,
            Debit = line.Debit,
            Credit = line.Credit,
            Description = line.Description,
            FunctionalCurrency = line.Currency?.FunctionalCurrency ?? string.Empty,
        };

    private static bool IsWithinRange(DateTimeOffset timestamp, DateTimeOffset? from, DateTimeOffset? to)
        => (!from.HasValue || timestamp >= from.Value) && (!to.HasValue || timestamp <= to.Value);

    private static void EnsureValidRange(DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is not null && to is not null && from > to)
            throw new ArgumentException("The start of the range must be less than or equal to the end of the range.");
    }

    private readonly record struct AccountTotals(
        decimal Debits,
        decimal Credits,
        int EntryCount,
        DateTimeOffset? FirstPostedAt,
        DateTimeOffset? LastPostedAt)
    {
        public static AccountTotals Empty => new(0m, 0m, 0, null, null);

        public AccountTotals Add(decimal debit, decimal credit, DateTimeOffset timestamp)
        {
            var firstPostedAt = FirstPostedAt is null || timestamp < FirstPostedAt ? timestamp : FirstPostedAt;
            var lastPostedAt = LastPostedAt is null || timestamp > LastPostedAt ? timestamp : LastPostedAt;
            return new AccountTotals(Debits + debit, Credits + credit, EntryCount + 1, firstPostedAt, lastPostedAt);
        }
    }

    private readonly record struct AccountBalanceSnapshot(
        DateTimeOffset Timestamp,
        long Sequence,
        decimal DebitDelta,
        decimal CreditDelta,
        decimal Debits,
        decimal Credits);

    /// <summary>One posted line in an account's journal-ordered line index.</summary>
    private readonly record struct AccountLinePosting(
        JournalEntry Journal,
        long Sequence,
        LedgerEntry Line);

    private sealed record DimensionalBalanceSeries(
        LedgerAccount Account,
        LedgerLineDimensionSet Dimensions,
        List<AccountBalanceSnapshot> Snapshots);

    private readonly record struct ScopedLedgerLinePosting(
        DateTimeOffset Timestamp,
        long Sequence,
        Guid JournalEntryId,
        LedgerAccount Account,
        LedgerLineDimensionSet? Dimensions);

    private readonly record struct LedgerPostingCountSnapshot(
        DateTimeOffset Timestamp,
        long Sequence,
        int JournalDelta,
        int LedgerEntryDelta,
        int JournalCount,
        int LedgerEntryCount);
}
