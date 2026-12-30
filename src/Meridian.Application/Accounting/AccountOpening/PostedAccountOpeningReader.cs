using System.Globalization;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.Accounting.AccountOpening;

public sealed record PostedAccountOpeningLot(
    Guid SecurityId, string Symbol, string LotId, DateOnly AcquiredDate, DateOnly HoldingPeriodStart, decimal Quantity, decimal Cost);

/// <param name="StatementDate">Last day whose activity the opening already includes.</param>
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
        var set = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, EffectiveFrom: openingDate, EffectiveTo: openingDate)
        {
            FinancialAccountIds = [accountId.ToString("D")],
            RuleIds = [LedgerAccountOpeningMetadata.RuleId]
        }, ct).ConfigureAwait(false);
        var lots = set.Where(static record => record.Entry.Metadata.SecurityId is not null).Select(static record =>
        {
            var metadata = record.Entry.Metadata;
            return new PostedAccountOpeningLot(metadata.SecurityId!.Value, metadata.Symbol ?? throw Unreadable("symbol"),
                Tag(record, LedgerAccountOpeningMetadata.LotIdTag), Date(record, LedgerAccountOpeningMetadata.AcquiredDateTag),
                Date(record, LedgerAccountOpeningMetadata.HoldingPeriodStartTag),
                decimal.Parse(Tag(record, LedgerAccountOpeningMetadata.QuantityTag), NumberStyles.Number, CultureInfo.InvariantCulture),
                record.Entry.Lines.Sum(static line => line.Debit));
        });
        return new(accountId, Date(opening, LedgerAccountOpeningMetadata.StatementDateTag), openingId, opening.PeriodId, opening.CreatedAt,
            opening.Entry.Metadata.EvidenceReferences.FirstOrDefault()?.RetainedBy, LedgerAccountOpeningMetadata.IsSelfAttested(opening.Entry.Metadata),
            set.Count, set.Where(static record => record.Entry.Metadata.SecurityId is null).Sum(static record => record.Entry.Lines.Sum(static line => line.Debit)),
            [.. lots.OrderBy(static lot => lot.Symbol, StringComparer.Ordinal).ThenBy(static lot => lot.AcquiredDate).ThenBy(static lot => lot.LotId, StringComparer.Ordinal)]);
    }

    private static string Tag(LedgerJournalEntryRecord record, string key)
        => record.Entry.Metadata.Tags?.GetValueOrDefault(key) ?? throw Unreadable(key);

    private static DateOnly Date(LedgerJournalEntryRecord record, string key)
        => DateOnly.ParseExact(Tag(record, key), "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static InvalidDataException Unreadable(string what) => new($"The posted account opening is missing its {what}.");
}
