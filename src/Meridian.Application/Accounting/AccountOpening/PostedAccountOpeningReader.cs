using System.Globalization;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.AccountOpening;

public sealed record PostedAccountOpeningLot(
    Guid SecurityId, string Symbol, string LotId, DateOnly AcquiredDate, DateOnly HoldingPeriodStart, decimal Quantity, decimal Cost)
{
    public Guid? JournalEntryId { get; init; }
}

/// <summary>
/// An original posting in one period. StatementDate is the last day whose activity the opening
/// already includes. The opening journal is the cash journal, or the first acquisition without cash.
/// </summary>
public sealed record PostedAccountOpening(
    Guid AccountId, DateOnly StatementDate, Guid JournalEntryId, Guid PeriodId, DateTimeOffset PostedAt, string? PostedBy, bool SelfAttested,
    int Journals, decimal Cash, IReadOnlyList<PostedAccountOpeningLot> Lots);

/// <summary>Reads a posted opening back from its journals, so later sales of the lots never change it.</summary>
public sealed class PostedAccountOpeningReader(ILedgerJournalStore journals)
{
    /// <summary>Returns null when the account has no opening from a statement in this book.</summary>
    public async Task<PostedAccountOpening?> ReadAsync(Guid ledgerBookId, Guid accountId, CancellationToken ct = default)
    {
        var openingId = AccountOpeningCommandBuilder.OpeningJournalId(ledgerBookId, accountId);
        if ((await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, JournalEntryId: openingId), ct).ConfigureAwait(false))
            .SingleOrDefault() is not { } opening)
            return null;
        var openingDate = opening.Entry.Metadata.EffectiveDate ?? throw Unreadable("opening date");
        var statementDate = Date(opening, LedgerAccountOpeningMetadata.StatementDateTag);
        var attestation = Tag(opening, LedgerAccountOpeningMetadata.AttestationTag);
        if (attestation is not (LedgerAccountOpeningMetadata.SelfAttested or LedgerAccountOpeningMetadata.SeparateUsers)
            || statementDate.DayNumber != openingDate.DayNumber - 1)
            throw new InvalidDataException("The posted opening has an invalid attestation or statement date.");
        var set = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, EffectiveFrom: openingDate, EffectiveTo: openingDate)
        {
            FinancialAccountIds = [accountId.ToString("D")],
            RuleIds = [LedgerAccountOpeningMetadata.RuleId]
        }, ct).ConfigureAwait(false);
        // The writer admits one atomic set in a single period. A mixed set must never become a
        // receipt, even if a caller does not follow any of its individual journal links.
        if (opening.PeriodId == Guid.Empty || opening.Entry.JournalEntryId != openingId
            || !set.Any(record => record.Entry.JournalEntryId == openingId)
            || set.Any(record => record.PeriodId != opening.PeriodId || record.Entry.JournalEntryId == Guid.Empty
                || record.Entry.Metadata.EffectiveDate != openingDate
                || !Guid.TryParse(record.Entry.Metadata.FinancialAccountId, out var account) || account != accountId
                || Date(record, LedgerAccountOpeningMetadata.StatementDateTag) != statementDate
                || Tag(record, LedgerAccountOpeningMetadata.AttestationTag) != attestation)
            || set.Select(static record => record.Entry.JournalEntryId).Distinct().Count() != set.Count)
            throw new InvalidDataException("The posted opening journals do not form one consistent set.");
        var lots = set.Where(static record => record.Entry.Metadata.SecurityId is not null).Select(static record =>
        {
            var metadata = record.Entry.Metadata;
            if (!decimal.TryParse(Tag(record, LedgerAccountOpeningMetadata.QuantityTag), NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var quantity) || quantity <= 0m)
                throw new InvalidDataException("The posted opening has an invalid lot quantity.");
            return new PostedAccountOpeningLot(metadata.SecurityId!.Value, metadata.Symbol ?? throw Unreadable("symbol"),
                Tag(record, LedgerAccountOpeningMetadata.LotIdTag), Date(record, LedgerAccountOpeningMetadata.AcquiredDateTag),
                Date(record, LedgerAccountOpeningMetadata.HoldingPeriodStartTag), quantity, record.Entry.Lines.Sum(static line => line.Debit))
            {
                JournalEntryId = record.Entry.JournalEntryId
            };
        });
        return new(accountId, statementDate, openingId, opening.PeriodId, opening.CreatedAt,
            opening.Entry.Metadata.EvidenceReferences.FirstOrDefault()?.RetainedBy, LedgerAccountOpeningMetadata.IsSelfAttested(opening.Entry.Metadata),
            set.Count, set.Where(static record => record.Entry.Metadata.SecurityId is null).Sum(static record => record.Entry.Lines.Sum(static line => line.Debit)),
            [.. lots.OrderBy(static lot => lot.Symbol, StringComparer.Ordinal).ThenBy(static lot => lot.AcquiredDate).ThenBy(static lot => lot.LotId, StringComparer.Ordinal)]);
    }

    private static string Tag(LedgerJournalEntryRecord record, string key)
        => record.Entry.Metadata.Tags?.GetValueOrDefault(key) ?? throw Unreadable(key);

    private static DateOnly Date(LedgerJournalEntryRecord record, string key)
        => DateOnly.TryParseExact(Tag(record, key), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new InvalidDataException($"The posted opening has an invalid {key}.");

    private static InvalidDataException Unreadable(string what) => new($"The posted account opening is missing its {what}.");
}
