using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>Posts one purchase that the ledger keeps as several lots, so that all of them are retained or none are.</summary>
public interface ILedgerPurchaseSetStore
{
    /// <summary>A purchase that is already posted is refused; it is never repeated or extended.</summary>
    Task PostPurchaseAsync(IReadOnlyList<AtomicTaxLotJournalCommand> lots, CancellationToken ct = default);
}

public sealed partial class PostgresLedgerJournalStore : ILedgerPurchaseSetStore
{
    /// <summary>Lots one purchase can need so that each has an exact cost per share.</summary>
    public const int MaximumPurchaseLots = 10;

    /// <inheritdoc />
    public async Task PostPurchaseAsync(IReadOnlyList<AtomicTaxLotJournalCommand> lots, CancellationToken ct = default)
    {
        RequireWriteTenant();
        ArgumentNullException.ThrowIfNull(lots);
        if (lots.Count is 0 or > MaximumPurchaseLots)
            throw new LedgerValidationException($"A purchase needs one to {MaximumPurchaseLots} lots.");
        var commands = lots.Select(NormalizeAndValidateAtomicTaxLotCommand).ToArray();
        ValidatePurchaseSet(commands);
        var writes = commands.Select(static lot => lot.Journal).ToArray();
        await LedgerPostingRetry.RunAsync(async token =>
        {
            await PostLotSetOnceAsync(cash: null, commands, writes, "purchase", token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private static void ValidatePurchaseSet(AtomicTaxLotJournalCommand[] lots)
    {
        if (lots.Any(static lot => lot.MutationKind != AtomicTaxLotMutationKind.Acquisition || lot.Direction != OpenLotDirection.Long
                || lot.AcquisitionLot!.Acquisition is null || !OpenLotCarryingAccounts.Matches(lot.AcquisitionLot.Account, lot.Direction)))
            throw new LedgerValidationException("A purchase supports long lots with complete acquisition facts only.");
        var first = lots[0];
        var date = first.Journal.Entry.Metadata.EffectiveDate;
        if (date is null || first.Journal.LedgerBookId is null
            || lots.Any(lot => lot.Journal.LedgerBookId != first.Journal.LedgerBookId || lot.Journal.PeriodId != first.Journal.PeriodId
                || lot.Journal.PostingKind != LedgerPostingKindDto.Originating || lot.Journal.Entry.Metadata.EffectiveDate != date
                || lot.AcquisitionLot!.AcquiredDate != date || lot.AcquisitionLot.Account != first.AcquisitionLot!.Account
                || lot.AcquisitionLot.BookPositionId != first.AcquisitionLot.BookPositionId || lot.ExpectedPeriodVersion != first.ExpectedPeriodVersion))
            throw new LedgerValidationException("Every lot of a purchase must belong to one book, account, position, period and trade date.");
        if (lots.Select(static lot => lot.Journal.Entry.JournalEntryId).Distinct().Count() != lots.Length
            || lots.Select(static lot => lot.AcquisitionLot!.TaxLotRecordId).Distinct().Count() != lots.Length)
            throw new LedgerValidationException("A purchase repeats a journal or a lot.");
    }
}
