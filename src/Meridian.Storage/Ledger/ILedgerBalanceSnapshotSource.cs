using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Reads account balances from an authenticated immutable close checkpoint and the remaining
/// journal population without materializing every historical journal.
/// </summary>
/// <remarks>
/// The question is what the accounts held at an instant, so journals are selected by when they occurred and
/// not by <see cref="JournalAccountingDate"/>. At a period end that can differ from the period's own books by
/// an automatic fill whose trade date is not its UTC day. Read the period's close snapshot for those.
/// </remarks>
public interface ILedgerBalanceSnapshotSource
{
    Task<IReadOnlyDictionary<LedgerAccount, decimal>> ReadTrialBalanceAsOfAsync(
        Guid ledgerBookId,
        DateTimeOffset asOfUtc,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null,
        CancellationToken ct = default);
}
