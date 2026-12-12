using System.Text.Json;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Application.SecurityMaster.Valuation;

internal static partial class AssetPositionValuationAccounting
{
    private static async Task<JsonElement> VerifyAccruedBasisAsync(ILedgerJournalStore ledger,
        IBondIncomePreparationEvidenceStore? evidenceStore, AccountCashForecastScopeDto? owner,
        AssetPositionMarketValuationRequest request, LedgerBookDto book, SecurityDetailDto security,
        IReadOnlyList<LedgerTaxLotRecord> retainedLots, IReadOnlyList<ScopedLine> rows, decimal face, decimal accruedBalance,
        DateOnly accrualStart, DateOnly accrualEnd, CancellationToken ct)
    {
        if (ledger is not IBondCouponRecognitionStore receipts || evidenceStore is null || owner is null
            || owner.AccountId != request.AccountId || owner.BookId != request.LedgerBookId.ToString("D")
            || owner.BaseCurrency != book.BaseCurrency || string.IsNullOrWhiteSpace(owner.TenantId) || string.IsNullOrWhiteSpace(owner.CompanyId))
            throw new InvalidOperationException("Configure scoped retained bond-income evidence and posted coupon receipts to establish the accrued carrying basis.");
        if (retainedLots.Count == 0 || retainedLots.Select(lot => lot.TaxLotRecordId).Distinct().Count() != retainedLots.Count)
            throw new InvalidOperationException("A complete unambiguous canonical lot population is required for the position.");
        var lots = retainedLots.Select(lot => lot.ToOpenLot()).ToArray();
        if (lots.Sum(lot => lot.OpenQuantity) != face)
            throw new InvalidOperationException("Canonical open lot face does not cover the retained position face exactly.");
        var artifacts = new List<BondIncomePreparationArtifactDto>();
        var postedReceipts = new List<BondCouponRecognitionReceiptDto>();
        var births = new List<AtomicTaxLotJournalResult>();
        var coveredAccruedLines = new HashSet<Guid>();
        decimal accountedAccrued = 0m;
        foreach (var retainedLot in retainedLots.OrderBy(lot => lot.TaxLotRecordId))
        {
            var lot = lots.Single(item => item.TaxLotRecordId == retainedLot.TaxLotRecordId);
            if (lot.SecurityId != request.SecurityId || lot.BookPositionId != request.PositionId || lot.LedgerBookId != book.LedgerBookId
                || retainedLot.Account.FinancialAccountId != request.AccountId
                || retainedLot.Account.SecurityId is { } accountSecurity && accountSecurity != request.SecurityId
                || lot.Acquisition.QuantityBasis != LotQuantityBasis.Face || lot.Acquisition.Direction != OpenLotDirection.Long
                || lot.OpenQuantity <= 0m || lot.OpenQuantity != lot.OriginalQuantity || lot.CurrentFactor is not (null or 1m)
                || lot.Acquisition.FaceValueTerms is not { BookedFactor: 1m, ParBasis: 100m }
                || lot.Acquisition.AcquisitionCurrency != book.BaseCurrency || lot.Acquisition.FunctionalCurrency != book.BaseCurrency
                || lot.Acquisition.AcquisitionFxRateToFunctional != 1m || lot.Acquisition.CorporateActionLineage is not null
                || lot.AcquiredDate < accrualStart || lot.AcquiredDate > request.ValuationDate
                || lot.Acquisition.BondIncome is not { PurchasedAccruedInterest: 0m })
                throw new InvalidOperationException("This first carrying comparison supports unchanged positive face lots acquired in the active accrual period with explicit zero purchased accrued interest. Prior coupon clearing, purchased invoice accrual, disposals and corporate-action continuity require the next evidence adapter.");
            if (retainedLot.OriginatingMutationBatchId is not { } birthId || retainedLot.SourceJournalEntryId is not { } birthJournal)
                throw new InvalidOperationException("The canonical lot has no retained acquisition journal/mutation identity.");
            var birth = await ledger.GetAtomicTaxLotPostingAsync(birthId, ct).ConfigureAwait(false);
            if (birth is null || birth.MutationKind != AtomicTaxLotMutationKind.Acquisition || birth.MutationBatchId != birthId
                || birth.Journal.Entry.JournalEntryId != birthJournal || birth.Journal.Entry.Metadata.EffectiveDate != lot.AcquiredDate
                || !birth.Mutations.Any(mutation => mutation.TaxLotRecordId == lot.TaxLotRecordId
                    && mutation.MutationKind == AtomicTaxLotMutationKind.Acquisition && mutation.LotBefore is null
                    && mutation.LotAfter.Acquisition is { } acquisition && Same(acquisition, lot.Acquisition))
                || !rows.Any(row => row.Component == "Principal" && row.Journal.Entry.JournalEntryId == birthJournal
                    && Same(row.Journal, birth.Journal))
                || birth.Journal.Entry.Lines.Any(line => line.Account.Name == LedgerAccounts.AccruedInterestReceivableAccountName))
                throw new InvalidOperationException("The actual atomic acquisition does not prove the lot's explicit zero accrued opening and posted principal.");
            births.Add(birth);
            var lotRows = rows.Where(row => row.Component == "AccruedInterest" && row.Line.Dimensions?.TaxLotId == lot.LotId).ToArray();
            if (lotRows.Length == 0)
                throw new InvalidOperationException("An open lot lacks an attributed posted accrued observation; its balance is unavailable, not zero.");
            var sources = new List<(ScopedLine Row, BondCouponRecognitionInstructionDto Instruction)>();
            foreach (var journalGroup in lotRows.GroupBy(row => row.Journal.Entry.JournalEntryId))
            {
                var row = journalGroup.First();
                var journal = row.Journal;
                var evidence = journal.Entry.Metadata.EvidenceReferences.Where(item => item.SourceSystem == "Meridian.BondCouponRecognition").ToArray();
                if (evidence.Length != 1 || journal.SourceEventId is not { } eventId || evidence[0].EvidenceVersion is not > 0
                    || evidence[0].SubjectType != AssetAccountingEvidenceSubjects.Event || evidence[0].SubjectId != eventId.ToString("D")
                    || journal.PostingKind != LedgerPostingKindDto.Originating || journal.SourceJournalEntryId is not null)
                    throw new InvalidOperationException("Every accrued contribution needs its exact native posted coupon source; manual/legacy or correction balances remain unavailable for comparison.");
                var artifact = await evidenceStore.ReadVerifiedAsync(ToRetained(evidence[0]), owner, journal.PeriodId,
                    eventId, evidence[0].EvidenceVersion!.Value, ct).ConfigureAwait(false);
                var instruction = artifact.CouponRecognition
                    ?? throw new InvalidOperationException("The posted source is not a typed coupon-recognition calculation.");
                var receipt = await receipts.GetCouponRecognitionReceiptAsync(owner, lot.TaxLotRecordId,
                    BondCouponRecognitionCalculator.Fingerprint(instruction), ct).ConfigureAwait(false);
                if (receipt is null || receipt.JournalEntryId != journal.Entry.JournalEntryId
                    || receipt.ReceiptId != BondCouponRecognitionCalculator.Fingerprint(instruction)
                    || instruction.ModelVersion != BondCouponRecognitionCalculator.ModelVersion
                    || instruction.IncomeInstruction.CalculationVersion != BondIncomeCalculator.ModelVersion
                    || !Same(receipt.Instruction, instruction) || instruction.EventId != eventId || instruction.Scope != owner
                    || instruction.Request.PeriodId != journal.PeriodId || instruction.Request.ThroughDate != journal.Entry.Metadata.EffectiveDate
                    || instruction.ReversalTarget is not null || instruction.TerminalCashAuthority is not null
                    || instruction.IncomeInstruction.ExpectedLot.TaxLotRecordId != lot.TaxLotRecordId
                    || !Same(instruction.IncomeInstruction.ExpectedLot.Acquisition, lot.Acquisition)
                    || instruction.IncomeInstruction.ExpectedLot.OpenQuantity != lot.OpenQuantity
                    || instruction.IncomeInstruction.ExpectedLot.BookPositionId != lot.BookPositionId
                    || instruction.IncomeInstruction.ExpectedLot.SecurityId != lot.SecurityId)
                    throw new InvalidOperationException("The prepared coupon source does not bind the actual posted receipt and exact unchanged lot.");
                if (instruction.AccountMappings is not { } mapping
                    || instruction.Accounts.SingleOrDefault(account => account.Path == mapping.Receivable)?.LedgerName is not { } receivableName
                    || journalGroup.Any(item => item.Line.Account.Name != receivableName)
                    || journalGroup.Sum(item => item.Line.Debit - item.Line.Credit)
                        != instruction.Lines.Where(line => line.AccountId == mapping.Receivable).Sum(line => line.Debit - line.Credit))
                    throw new InvalidOperationException("The posted accrued lines do not match their original retained account mapping and effects.");
                foreach (var item in journalGroup)
                    coveredAccruedLines.Add(item.Line.EntryId);
                artifacts.Add(artifact);
                postedReceipts.Add(receipt);
                sources.Add((row, instruction));
            }
            var last = sources.OrderBy(item => item.Instruction.Request.ThroughDate).ThenBy(item => item.Row.Journal.GlobalSequence).Last();
            var latest = last.Instruction;
            var income = latest.IncomeInstruction.BondIncome;
            if (latest.Request.ThroughDate != request.SettlementDate || income is null
                || income.Policy.ModelVersion != BondIncomeCalculator.ModelVersion
                || income.Policy.AccrualPolicyVersion is not (null or BondIncomeCalculator.SeparatedAccrualPolicyVersion)
                || income.ThroughDate != request.SettlementDate || latest.IncomeInstruction.AsOfDate != request.SettlementDate
                // Native income retains the whole holding entitlement at acquisition settlement;
                // its as-of cutoff and amortization projection identify the recognition date.
                || income.CurrentProjection.Context.SettlementDate != lot.AcquiredDate
                || DateOnly.FromDateTime(income.CurrentProjection.Context.AsOf.UtcDateTime) != request.ValuationDate
                || income.AmortizationProjection.Context.SettlementDate != request.SettlementDate
                || DateOnly.FromDateTime(income.AmortizationProjection.Context.AsOf.UtcDateTime) != request.ValuationDate
                || income.AcquisitionDate != lot.AcquiredDate || income.LedgerBookId != book.LedgerBookId
                || income.AccountingPolicyId != book.AccountingPolicyId || income.AccountingPolicyVersion != book.AccountingPolicyVersion
                || !Guid.TryParse(request.AccountId, out var accountId) || income.AccountId != accountId
                || income.CurrentProjection.Currency != book.BaseCurrency || income.CurrentProjection.SecurityId != security.SecurityId
                || income.CurrentProjection.OriginalFace != lot.OpenQuantity || income.CurrentProjection.IsBlocked
                || latest.IncomeInstruction.Security.SecurityId != security.SecurityId
                || latest.IncomeInstruction.Security.Version != security.Version
                // Typed evidence and PostgreSQL jsonb can change JSON whitespace/property order.
                // Compare the exact-version economics using the existing continuation convention;
                // the native model below still validates original retained security evidence hashes.
                || !JsonElement.DeepEquals(latest.IncomeInstruction.Security.CommonTerms, security.CommonTerms)
                || !JsonElement.DeepEquals(SecurityTermsEnvelope.WithoutRedundantDeclaredFormat(latest.IncomeInstruction.Security.AssetSpecificTerms),
                    SecurityTermsEnvelope.WithoutRedundantDeclaredFormat(security.AssetSpecificTerms))
                || !income.CurrentProjection.CashFlows.Any(flow => flow.AccrualStart == accrualStart && flow.AccrualEnd == accrualEnd)
                || income.CurrentProjection.HasDetachedCoupon == true || income.CurrentProjection.HasPaidActiveCoupon == true
                || income.CurrentProjection.DeferredCouponInterest is not (null or 0m) || income.TerminalEntitlement is not null
                || income.PurchasedCouponTail is not null || income.AcquisitionAccruedInterest != 0m
                || latest.PriorReceivableSettled != 0m || latest.PriorPayableSettled != 0m || latest.Cash.Count != 0
                || latest.CumulativePayableEarned != 0m || BondIncomeCouponRounding.EarnedFlows(income).Count != 0
                || BondIncomeCouponRounding.DeferredEarnedFlows(income).Count != 0)
                throw new InvalidOperationException("Recorded coupon evidence is stale, uses different economics, or includes earned/deferred/paid coupons outside the active settlement accrual period.");
            if (latest.BookedTargets is not { PolicyVersion: BondIncomeBookedPrecision.PolicyVersion } targets
                || targets.BookedReceivableEarned != latest.CumulativeReceivableEarned
                || targets.BookedReceivableEarned != BondIncomeBookedPrecision.RoundTarget(targets.RawReceivableEarned)
                || lotRows.Sum(row => row.Line.Debit - row.Line.Credit) != latest.CumulativeReceivableEarned)
                throw new InvalidOperationException("Posted accrued balance does not reconcile with its exact adopted accounting target; market accrual is not substituted.");
            // The same adopted model validates producer semantics (policy, acquisition evidence,
            // projections and booked targets). A fingerprint alone cannot validate financial inputs.
            _ = OpenLotAmortization.Project(latest.IncomeInstruction);
            accountedAccrued += latest.CumulativeReceivableEarned;
        }
        if (rows.Any(row => row.Component == "AccruedInterest" && !coveredAccruedLines.Contains(row.Line.EntryId))
            || accountedAccrued != accruedBalance)
            throw new InvalidOperationException("The lot-level evidence does not explain every accrued carrying contribution.");
        return JsonSerializer.SerializeToElement(new
        {
            lots,
            acquisitionReceipts = births,
            couponSources = artifacts,
            couponReceipts = postedReceipts,
            Basis = "Current-period canonical lots; explicit zero purchased accrual; adopted posted coupon targets; no prior or deferred unpaid coupon."
        }, AssetPositionValuationIdentity.JsonOptions);
    }

    private static bool Same<T>(T left, T right)
        => JsonElement.DeepEquals(JsonSerializer.SerializeToElement(left), JsonSerializer.SerializeToElement(right));

    private static RetainedEvidenceIdentityDto ToRetained(JournalEvidenceReference item)
        => new(item.EvidenceId, item.Uri, item.ContentHash ?? "", item.SourceSystem, item.SourceReference ?? "",
            item.ReviewStatus ?? "", item.ReviewedBy ?? "", item.ReviewedAtUtc ?? default, item.EffectiveDate ?? default,
            item.EvidenceVersion ?? 0, item.RetainedAtUtc, item.RetainedBy, item.SubjectType ?? "", item.SubjectId ?? "");
}
