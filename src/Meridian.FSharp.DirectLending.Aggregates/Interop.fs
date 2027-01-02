namespace Meridian.FSharp.DirectLending.Aggregates

open System
open Meridian.Contracts.DirectLending

module DirectLendingAggregateInterop =
    let CreateLoan (loanId: Guid) (request: CreateLoanRequest) (recordedAt: DateTimeOffset) =
        ContractAggregate.createLoan loanId request.FacilityName request.Borrower request.EffectiveDate request.Terms recordedAt

    let AmendTerms (contract: LoanContractDetailDto) (servicing: LoanServicingStateDto) (request: AmendLoanTermsRequest) (recordedAt: DateTimeOffset) =
        ContractAggregate.amendTerms contract servicing request.Terms request.AmendmentReason recordedAt

    let ActivateLoan (contract: LoanContractDetailDto) (servicing: LoanServicingStateDto) (request: ActivateLoanRequest) =
        ContractAggregate.activateLoan contract servicing request.ActivationDate

    let BookDrawdownAt recordedAt lotId (servicing: LoanServicingStateDto) (request: BookDrawdownRequest) =
        ServicingAggregate.bookDrawdown recordedAt lotId servicing request.Amount request.TradeDate request.SettleDate request.ExternalRef

    let BookDrawdown (servicing: LoanServicingStateDto) (request: BookDrawdownRequest) =
        BookDrawdownAt DateTimeOffset.UtcNow (Guid.NewGuid()) servicing request

    let ApplyRateResetAt recordedAt (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyRateResetRequest) =
        ServicingAggregate.applyRateReset recordedAt servicing terms request.EffectiveDate request.ObservedRate request.SpreadBps request.SourceRef

    let ApplyRateReset (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyRateResetRequest) =
        ApplyRateResetAt DateTimeOffset.UtcNow servicing terms request

    let ApplyPrincipalPaymentAt recordedAt (servicing: LoanServicingStateDto) (request: ApplyPrincipalPaymentRequest) =
        ServicingAggregate.applyPrincipalPayment recordedAt servicing request.Amount request.EffectiveDate

    let ApplyPrincipalPayment (servicing: LoanServicingStateDto) (request: ApplyPrincipalPaymentRequest) =
        ApplyPrincipalPaymentAt DateTimeOffset.UtcNow servicing request

    let PreviewMixedPayment (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyMixedPaymentRequest) =
        ServicingAggregate.previewMixedPayment servicing terms request.Amount request.Breakdown request.EffectiveDate

    let ApplyMixedPaymentAt recordedAt cashTransactionId (allocationIds: Guid array) (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyMixedPaymentRequest) =
        ServicingAggregate.applyMixedPayment recordedAt cashTransactionId allocationIds servicing terms request.Amount request.Breakdown request.EffectiveDate

    let ApplyMixedPayment (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyMixedPaymentRequest) =
        ApplyMixedPaymentAt DateTimeOffset.UtcNow (Guid.NewGuid()) (Array.init 8 (fun _ -> Guid.NewGuid())) servicing terms request

    let ApplyUnappliedCashAt recordedAt (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyUnappliedCashRequest) =
        ServicingAggregate.applyUnappliedCash recordedAt servicing terms request.Amount request.Breakdown request.EffectiveDate

    let ApplyUnappliedCash (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ApplyUnappliedCashRequest) =
        ApplyUnappliedCashAt DateTimeOffset.UtcNow servicing terms request

    let RefundUnappliedCashAt recordedAt (servicing: LoanServicingStateDto) (request: RefundUnappliedCashRequest) =
        ServicingAggregate.refundUnappliedCash recordedAt servicing request.Amount request.EffectiveDate

    let RefundUnappliedCash (servicing: LoanServicingStateDto) (request: RefundUnappliedCashRequest) =
        RefundUnappliedCashAt DateTimeOffset.UtcNow servicing request

    let AssessFeeAt recordedAt (servicing: LoanServicingStateDto) (request: AssessFeeRequest) =
        ServicingAggregate.assessFee recordedAt servicing request.Amount request.EffectiveDate

    let AssessFee (servicing: LoanServicingStateDto) (request: AssessFeeRequest) =
        AssessFeeAt DateTimeOffset.UtcNow servicing request

    let ApplyWriteOffAt recordedAt (servicing: LoanServicingStateDto) (request: ApplyWriteOffRequest) =
        ServicingAggregate.applyWriteOff recordedAt servicing request.Amount request.EffectiveDate request.Reason

    let ApplyWriteOff (servicing: LoanServicingStateDto) (request: ApplyWriteOffRequest) =
        ApplyWriteOffAt DateTimeOffset.UtcNow servicing request

    let PostDailyAccrualAt recordedAt entryId (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: PostDailyAccrualRequest) =
        ServicingAggregate.postDailyAccrual recordedAt entryId servicing terms request.AccrualDate

    let PostDailyAccrual (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: PostDailyAccrualRequest) =
        PostDailyAccrualAt DateTimeOffset.UtcNow (Guid.NewGuid()) servicing terms request

    let TryChargePrepaymentPenaltyAt recordedAt (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ChargePrepaymentPenaltyRequest) =
        ServicingAggregate.tryChargePrepaymentPenalty recordedAt servicing terms request.OutstandingPrincipal request.EffectiveDate

    let ChargePrepaymentPenalty (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: ChargePrepaymentPenaltyRequest) =
        TryChargePrepaymentPenaltyAt DateTimeOffset.UtcNow servicing terms request
        |> function
           | Ok decision -> decision
           | Error PrepaymentForbidden -> invalidOp "Prepayment is not permitted under the current loan terms."
           | Error NegativePrincipal -> invalidOp "Principal cannot be negative."

    let ApplyScheduledRateResetAt recordedAt (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (resetDate: DateOnly) (fixingObservationDate: DateOnly) (fixingRate: decimal) (sourceRef: string) =
        ServicingAggregate.applyScheduledRateReset recordedAt
            servicing
            terms
            resetDate
            { ObservationDate = fixingObservationDate
              RateFraction = fixingRate
              SourceRef = sourceRef
              FixingId = Nullable()
              FixingRevision = Nullable() }

    let ApplyScheduledRateReset (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (resetDate: DateOnly) (fixingObservationDate: DateOnly) (fixingRate: decimal) (sourceRef: string) =
        ApplyScheduledRateResetAt DateTimeOffset.UtcNow servicing terms resetDate fixingObservationDate fixingRate sourceRef

    /// Applies a scheduled reset from a stored fixing, retaining the fixing's identity and revision.
    let ApplyScheduledRateResetFromFixingAt recordedAt (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (resetDate: DateOnly) (fixing: DirectLendingIndexFixingDto) (sourceRef: string) =
        ServicingAggregate.applyScheduledRateReset recordedAt
            servicing
            terms
            resetDate
            { ObservationDate = fixing.ObservationDate
              RateFraction = fixing.RateFraction
              SourceRef = sourceRef
              FixingId = Nullable fixing.FixingId
              FixingRevision = Nullable fixing.Revision }

    let ApplyScheduledRateResetFromFixing (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (resetDate: DateOnly) (fixing: DirectLendingIndexFixingDto) (sourceRef: string) =
        ApplyScheduledRateResetFromFixingAt DateTimeOffset.UtcNow servicing terms resetDate fixing sourceRef

    let CapitalizePikAt recordedAt (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: CapitalizePikRequest) =
        ServicingAggregate.capitalizePik recordedAt servicing terms request.CapitalizationDate

    let CapitalizePik (servicing: LoanServicingStateDto) (terms: DirectLendingTermsDto) (request: CapitalizePikRequest) =
        CapitalizePikAt DateTimeOffset.UtcNow servicing terms request
