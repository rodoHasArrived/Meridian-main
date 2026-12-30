using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    private async Task LockAcquisitionDisposalAuthorityAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, AtomicTaxLotJournalCommand command, CancellationToken ct)
    {
        if (command.MutationKind is not (AtomicTaxLotMutationKind.Acquisition or AtomicTaxLotMutationKind.Disposal))
        {
            if (command.ReferenceVersions is not null)
                throw new LedgerValidationException("Acquisition/disposal reference authority cannot be supplied for another mutation kind.");
            return;
        }

        if (command.ReferenceVersions is not { SecurityMasterVersion: > 0, BookPositionVersion: > 0 } versions)
            throw new LedgerValidationException("New acquisition and disposal postings require positive retained reference authority versions.");
        if (_backfillSecurityMaster?.Invoke() is not PostgresSecurityMasterStore securities
            || _backfillPositions?.Invoke() is not PostgresAssetOperationsProjectionStore positions)
            throw new LedgerValidationException("Acquisition/disposal reference authority requires PostgreSQL Security Master and book-position stores.");

        // The caller holds the book and period. Both reference stores enlist in this same
        // transaction and reject a different database; lot locks follow these reference locks.
        var scope = ResolveAtomicAssetScope(command.Journal);
        var security = await securities.LockForLotPostingAsync(connection, transaction, scope.SecurityId, ct).ConfigureAwait(false);
        var position = await positions.LockForLotPostingAsync(connection, transaction, scope.BookPositionId, ct).ConfigureAwait(false);
        var book = await LoadLedgerBookAsync(connection, transaction, command.LedgerBookId, ct).ConfigureAwait(false);
        var timestamp = command.Journal.Entry.Timestamp;
        var date = command.Journal.Entry.Metadata.EffectiveDate
            ?? throw new LedgerValidationException("Acquisition/disposal reference authority requires a governed journal effective date.");
        if (security is null || security.SecurityId != scope.SecurityId || security.Version != versions.SecurityMasterVersion
            || security.EffectiveFrom > timestamp
            || !(security.Status == SecurityStatusDto.Active && (security.EffectiveTo is null || security.EffectiveTo >= timestamp)
                || command.MutationKind == AtomicTaxLotMutationKind.Disposal && security.Status == SecurityStatusDto.Inactive))
            throw new LedgerValidationException("Acquisition/disposal Security Master reference authority is missing, inactive or stale; rebuild and review the draft.");
        if (command.MutationKind == AtomicTaxLotMutationKind.Acquisition && security.Version > 1
            && await securities.WasRetiredAtAcquisitionAsync(connection, transaction, security.SecurityId,
                security.Version, date, timestamp, ct).ConfigureAwait(false))
            throw new LedgerValidationException("The acquisition falls inside a Security Master retirement interval.");
        if (position is null || book is null || position.PositionId != scope.BookPositionId
            || position.SecurityId != scope.SecurityId || position.Version != versions.BookPositionVersion
            || (command.Direction == OpenLotDirection.Short
                ? position.PositionSide is not (BookPositionSides.Short or BookPositionSides.Liability)
                : position.PositionSide is not (BookPositionSides.Long or BookPositionSides.Asset))
            || !string.Equals(position.Status, "Active", StringComparison.OrdinalIgnoreCase)
            || position.EffectiveFrom > date || (position.EffectiveTo is { } positionEnd && positionEnd < date))
            throw new LedgerValidationException("Acquisition/disposal book-position reference authority is missing, inactive or stale; rebuild and review the draft.");

        var context = position.BookContext;
        if (context.LedgerBookId != command.LedgerBookId || context.FundProfileId != book.FundProfileId
            || context.FundStructureNodeId != book.FundStructureNodeId || context.FundStructureNodeKind != book.FundStructureNodeKind
            || context.BaseCurrency != book.BaseCurrency || context.AccountingBasis != book.AccountingBasis
            || context.AccountingPolicyId != book.AccountingPolicyId || context.AccountingPolicyVersion != book.AccountingPolicyVersion
            || (context.PeriodId is { } periodId && periodId != command.Journal.PeriodId)
            || book.BaseCurrency != ResolveAtomicFunctionalCurrency(command.Journal))
            throw new LedgerValidationException("Acquisition/disposal reference authority must match the complete authoritative ledger-book and period scope.");
        if (command.AcquisitionLot?.Acquisition is { } acquisition && security.Currency != acquisition.AcquisitionCurrency)
            throw new LedgerValidationException("Acquisition reference authority currency must match the retained acquisition currency.");
        if (command.AcquisitionLot?.Acquisition is { } basisAcquisition
            && !LotQuantityBasisRules.Permits(security.AssetClass, basisAcquisition.QuantityBasis))
            throw new LedgerValidationException(
                $"Acquisition quantity basis {basisAcquisition.QuantityBasis} is not valid for Security Master asset class "
                + $"'{security.AssetClass}': only face-value classes are booked by face.");
        if (command.AcquisitionLot?.Acquisition?.BondIncome is { } adoptedIncome)
        {
            try
            {
                foreach (var line in command.Journal.Entry.Lines)
                {
                    BondIncomeBookedPrecision.RequireRepresentable(line.Debit);
                    BondIncomeBookedPrecision.RequireRepresentable(line.Credit);
                    if (line.Currency is not { } currency)
                        continue;
                    BondIncomeBookedPrecision.RequireRepresentable(currency.TransactionDebit);
                    BondIncomeBookedPrecision.RequireRepresentable(currency.TransactionCredit);
                }
            }
            catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message); }
            var lot = command.AcquisitionLot;
            Guid owner;
            try
            { owner = BondIncomeAcquisitionOwnership.ResolveAccount(book.FundStructureNodeId, book.FundStructureNodeKind, position); }
            catch (ArgumentException exception) { throw new LedgerValidationException(exception.Message); }
            var ownerId = owner.ToString("D");
            if (lot.Account.FinancialAccountId != ownerId || lot.TaxLotRecordId == Guid.Empty || string.IsNullOrWhiteSpace(lot.LotId)
                || command.Journal.Entry.Lines.Any(line => line.Account.FinancialAccountId != ownerId
                    || line.Account.Symbol is not null && line.Account != lot.Account
                    || line.Dimensions?.AccountId != ownerId || line.Dimensions.BookId != book.LedgerBookId.ToString("D")
                    || line.Dimensions.InstrumentId != security.SecurityId || line.Dimensions.PositionId != position.PositionId
                    || line.Dimensions.TaxLotId != lot.LotId))
                throw new LedgerValidationException("Adopted acquisition birth journal requires exact locked financial-account, book, security, position and actual lot ownership.");
            var authority = _bondIncomeAuthority?.Invoke()
                ?? throw new LedgerValidationException("Adopted bond acquisition requires authoritative income policy verification.");
            await authority.RequireAcquisitionPolicyAsync(book.LedgerBookId, command.AcquisitionLot.AcquiredDate,
                adoptedIncome, command.AcquisitionLot.Acquisition.TransactionCostBasis, ct).ConfigureAwait(false);
        }
        if (command.Journal.PostingCommand?.ActionOrigin == Meridian.Contracts.Workstation.OperationsActionOriginDto.AuthorizedSystem
            && (!SecurityAssetClassCatalog.TryGet(security.AssetClass, out var descriptor) || !descriptor.SupportsEquityClassification
                || security.AssetClass != descriptor.AssetClass || security.Currency != "USD"))
            throw new LedgerValidationException("Automatic fill grants authorize USD cash equities only.");
    }
}
