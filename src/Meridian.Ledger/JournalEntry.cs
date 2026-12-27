using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// A balanced group of <see cref="LedgerEntry"/> lines representing a single economic event.
/// Per double-entry accounting rules the sum of debits must equal the sum of credits
/// (<see cref="IsBalanced"/>).
/// </summary>
public sealed record JournalEntry
{
    /// <summary>Unique identifier for this journal entry.</summary>
    public Guid JournalEntryId { get; private init; }

    /// <summary>When the underlying economic event occurred (replay / simulated time).</summary>
    public DateTimeOffset Timestamp { get; private init; }

    /// <summary>Human-readable description of the economic event.</summary>
    public string Description { get; private init; }

    /// <summary>The individual debit/credit lines that make up this entry.</summary>
    public IReadOnlyList<LedgerEntry> Lines { get; private init; }

    /// <summary>
    /// Optional audit metadata that links the journal entry back to trading-domain events.
    /// </summary>
    public JournalEntryMetadata Metadata { get; private init; }

    /// <summary>
    /// Initializes a new <see cref="JournalEntry"/> with validation.
    /// </summary>
    /// <exception cref="LedgerValidationException">
    /// Thrown when <paramref name="description"/> is null or whitespace,
    /// when <paramref name="lines"/> is null or empty,
    /// or when any line metadata is inconsistent with the journal entry.
    /// </exception>
    public JournalEntry(
        Guid journalEntryId,
        DateTimeOffset timestamp,
        string description,
        IReadOnlyList<LedgerEntry> lines,
        JournalEntryMetadata? metadata = null)
    {
        if (string.IsNullOrWhiteSpace(description))
            throw new LedgerValidationException("Journal entry description must not be null or whitespace.");

        ArgumentNullException.ThrowIfNull(lines);

        var frozenLines = ReadOnlyCollectionHelpers.FreezeList(lines);

        if (frozenLines.Count == 0)
            throw new LedgerValidationException("A journal entry must have at least one line.");

        var seenEntryIds = new HashSet<Guid>();
        foreach (var line in frozenLines)
        {
            ArgumentNullException.ThrowIfNull(line);

            if (line.JournalEntryId != journalEntryId)
            {
                throw new LedgerValidationException(
                    $"Ledger entry '{line.EntryId}' references journal entry '{line.JournalEntryId}' but expected '{journalEntryId}'.");
            }

            if (line.Timestamp != timestamp)
            {
                throw new LedgerValidationException(
                    $"Ledger entry '{line.EntryId}' timestamp '{line.Timestamp:O}' does not match journal timestamp '{timestamp:O}'.");
            }

            if (!string.Equals(line.Description, description, StringComparison.Ordinal))
            {
                throw new LedgerValidationException(
                    $"Ledger entry '{line.EntryId}' description must match the journal description.");
            }

            if (line.ChartAccount is { } chart &&
                (string.IsNullOrWhiteSpace(chart.NodeId) || string.IsNullOrWhiteSpace(chart.Revision) ||
                 chart.AccountCode is not null && string.IsNullOrWhiteSpace(chart.AccountCode)))
                throw new LedgerValidationException($"Ledger entry '{line.EntryId}' has incomplete chart account evidence.");

            if (!seenEntryIds.Add(line.EntryId))
                throw new LedgerValidationException($"Ledger entry '{line.EntryId}' is duplicated within the journal entry.");
        }

        JournalEntryId = journalEntryId;
        Timestamp = timestamp;
        Description = description;
        Lines = frozenLines;
        Metadata = metadata?.Normalize() ?? new JournalEntryMetadata();
    }

    /// <summary>
    /// Returns this entry with <paramref name="tags"/> as its metadata tags, keeping its already
    /// validated lines and already normalized metadata. The tags must be frozen, compare keys
    /// ignoring case and be trimmed, as <see cref="JournalEntryMetadata.Normalize"/> leaves them.
    /// </summary>
    internal JournalEntry WithNormalizedTags(IReadOnlyDictionary<string, string> tags)
        => this with { Metadata = Metadata with { Tags = tags } };

    /// <summary>Returns this entry and its lines at another time, keeping every other validated fact.</summary>
    internal JournalEntry WithTimestamp(DateTimeOffset timestamp)
        => this with
        {
            Timestamp = timestamp,
            Lines = ReadOnlyCollectionHelpers.FreezeList(Lines.Select(line => line.WithTimestamp(timestamp)).ToArray())
        };

    /// <summary>
    /// Tolerance used when comparing total debits to total credits.
    /// Prevents false negatives caused by separate rounding paths.
    /// </summary>
    private const decimal BalanceTolerance = LedgerToleranceConstants.Balance;

    /// <summary>
    /// Returns <c>true</c> when debits approximately equal credits in one functional currency
    /// (within <see cref="BalanceTolerance"/>). Legacy lines without currency detail inherit
    /// that journal currency; explicitly different functional currencies can never offset.
    /// Transaction currencies may differ for a foreign-exchange transaction: their amounts
    /// are converted by each leg's recorded rate before this balance is measured. When every
    /// line declares the same transaction currency, that currency must also balance; differing
    /// conversion rates cannot hide a missing transaction-currency leg.
    /// </summary>
    public bool IsBalanced
    {
        get
        {
            var totalDebit = 0m;
            var totalCredit = 0m;
            string? functionalCurrency = null;
            string? transactionCurrency = null;
            var singleTransactionCurrency = true;
            var allCurrenciesDeclared = true;
            var transactionDebit = 0m;
            var transactionCredit = 0m;
            foreach (var line in Lines)
            {
                if (line.Currency is { } currency)
                {
                    functionalCurrency ??= currency.FunctionalCurrency;
                    if (!string.Equals(functionalCurrency, currency.FunctionalCurrency, StringComparison.Ordinal))
                        return false;

                    transactionCurrency ??= currency.TransactionCurrency;
                    singleTransactionCurrency &= transactionCurrency == currency.TransactionCurrency;
                    transactionDebit += currency.TransactionDebit;
                    transactionCredit += currency.TransactionCredit;
                }
                else
                    allCurrenciesDeclared = false;

                totalDebit += line.Debit;
                totalCredit += line.Credit;
            }

            return Math.Abs(totalDebit - totalCredit) <= BalanceTolerance &&
                (!allCurrenciesDeclared || !singleTransactionCurrency ||
                 Math.Abs(transactionDebit - transactionCredit) <= BalanceTolerance);
        }
    }
}
