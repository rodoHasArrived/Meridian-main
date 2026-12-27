using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// States, inside the export itself, whether its figures are final. An export of an open or
/// soft-closed period is <see cref="Provisional"/>: later postings can change it. An export of a
/// hard-closed period is <see cref="BoundToClose"/> only when it names the immutable close
/// snapshot retained with that close, so a reader can tie the file to the closed books.
/// </summary>
public sealed record GeneralLedgerCloseBinding(
    string State,
    string? CloseSnapshotSha256,
    Guid? CloseEventId,
    long? ClosePeriodVersion,
    DateTimeOffset? ClosedAt,
    string Detail)
{
    public const string Provisional = "Provisional";
    public const string BoundToClose = "BoundToClose";
    public const string ClosedUnbound = "ClosedUnbound";

    private const string HardClosed = "HardClosed";

    public static GeneralLedgerCloseBinding For(LedgerAccountingPeriod period, LedgerPeriodCloseSnapshot? closeSnapshot)
    {
        ArgumentNullException.ThrowIfNull(period);
        if (!string.Equals(period.Status, HardClosed, StringComparison.Ordinal))
        {
            // A snapshot of an earlier close does not describe a period that has since reopened.
            return new(Provisional, null, null, null, null,
                $"The period is {period.Status}, not hard-closed; these figures can still change and are not final.");
        }

        if (closeSnapshot is null)
        {
            return new(ClosedUnbound, null, null, null, null,
                "The period is hard-closed, but no retained close snapshot was available to bind this export to.");
        }

        if (closeSnapshot.PeriodId != period.PeriodId || closeSnapshot.LedgerBookId != period.LedgerBookId
            || closeSnapshot.PeriodVersion != period.Version)
        {
            throw new LedgerValidationException(
                "The close snapshot belongs to another period, ledger book or period version than the exported period.");
        }

        // Refuses a snapshot whose retained bytes no longer match its hash or scope.
        closeSnapshot.VerifyIntegrity();
        return new(BoundToClose, closeSnapshot.ContentHashSha256, closeSnapshot.CloseEventId, closeSnapshot.PeriodVersion,
            closeSnapshot.ClosedAt, "The period is hard-closed and this export names the close snapshot retained with that close.");
    }
}
