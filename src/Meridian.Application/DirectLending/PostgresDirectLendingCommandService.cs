using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.DirectLending;
using Meridian.FSharp.DirectLending.Aggregates;
using Meridian.FSharp.DirectLendingInterop;
using Meridian.Instruments.AssetOperations;
using Meridian.Storage.DirectLending;
using Meridian.Storage.Ledger;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Npgsql;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Executes loan lifecycle commands against durable state and operations stores.
/// </summary>
public sealed partial class PostgresDirectLendingCommandService : IDirectLendingCommandService
{
    private readonly IDirectLendingStateStore _stateStore;
    private readonly IDirectLendingOperationsStore _operationsStore;
    private readonly IDirectLendingQueryService _queryService;
    private readonly LoanAccountingProjector _loanAccountingProjector;
    private readonly DirectLendingOptions _options;
    private readonly IAssetOperationsCommandService? _assetOperationsCommandService;
    private readonly ISecurityMasterTermsCapabilityVerifier? _termsCapabilityVerifier;
    private readonly IDirectLendingIndexFixingStore? _indexFixingStore;
    private readonly ILedgerJournalStore? _reconciliationJournalStore;
    private readonly IConfiguredLedgerAccountResolver? _reconciliationAccountResolver;
    private readonly IFundProfileTenancyRegistry? _reconciliationTenancy;

    public PostgresDirectLendingCommandService(
        IDirectLendingStateStore stateStore,
        IDirectLendingOperationsStore operationsStore,
        IDirectLendingQueryService queryService,
        LoanAccountingProjector loanAccountingProjector,
        DirectLendingOptions options,
        IAssetOperationsCommandService? assetOperationsCommandService = null,
        ISecurityMasterTermsCapabilityVerifier? termsCapabilityVerifier = null,
        IDirectLendingIndexFixingStore? indexFixingStore = null,
        ILedgerJournalStore? reconciliationJournalStore = null,
        IConfiguredLedgerAccountResolver? reconciliationAccountResolver = null,
        IFundProfileTenancyRegistry? reconciliationTenancy = null)
    {
        _stateStore = stateStore;
        _operationsStore = operationsStore;
        _queryService = queryService;
        _loanAccountingProjector = loanAccountingProjector;
        _options = options;
        _assetOperationsCommandService = assetOperationsCommandService;
        _termsCapabilityVerifier = termsCapabilityVerifier;
        _indexFixingStore = indexFixingStore;
        _reconciliationJournalStore = reconciliationJournalStore;
        _reconciliationAccountResolver = reconciliationAccountResolver;
        _reconciliationTenancy = reconciliationTenancy;
    }

    public async Task<DirectLendingCommandResult<LoanContractDetailDto>> CreateLoanAsync(CreateLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationError = DirectLendingServiceSupport.ValidateCreateRequest(request);
        if (validationError is not null)
        {
            return new DirectLendingCommandResult<LoanContractDetailDto>(null, validationError);
        }
        if (_options.RequireSecurityMasterReferenceForDurableWrites)
        {
            validationError = DirectLendingServiceSupport.ValidateSecurityMasterReferenceRequired(request.Terms);
            if (validationError is not null)
            {
                return new DirectLendingCommandResult<LoanContractDetailDto>(null, validationError);
            }
        }

        var loanId = request.LoanId.GetValueOrDefault(Guid.NewGuid());
        var existing = await _stateStore.LoadAsync(loanId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            return LoanAlreadyExists(loanId);
        }

        var decision = DirectLendingAggregateInterop.CreateLoan(loanId, request, DateTimeOffset.UtcNow);
        var contract = decision.Contract;
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.FacilityName,
            request.Borrower,
            request.EffectiveDate,
            request.Terms
        });

        try
        {
            await SaveAsync(
                loanId,
                expectedVersion: 0,
                nextVersion: 1,
                contract,
                servicing,
                eventType: "loan.created",
                effectiveDate: request.EffectiveDate,
                payload,
                metadata,
                ct: ct,
                persistenceBatch: null).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PostgresException or DirectLendingCommandException)
        {
            if (await LostCreationRaceAsync(ex, loanId, ct).ConfigureAwait(false))
                return LoanAlreadyExists(loanId);
            throw;
        }

        return DirectLendingCommandResult<LoanContractDetailDto>.Success(contract);
    }

    public async Task<DirectLendingCommandResult<LoanContractDetailDto>> AmendTermsAsync(Guid loanId, AmendLoanTermsRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validationError = DirectLendingServiceSupport.ValidateTerms(request.Terms);
        if (validationError is not null)
        {
            return new DirectLendingCommandResult<LoanContractDetailDto>(null, validationError);
        }
        if (_options.RequireSecurityMasterReferenceForDurableWrites)
        {
            validationError = DirectLendingServiceSupport.ValidateSecurityMasterReferenceRequired(request.Terms);
            if (validationError is not null)
            {
                return new DirectLendingCommandResult<LoanContractDetailDto>(null, validationError);
            }
        }

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedContractCommandAsync(loanId, "loan.terms-amended", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        var decision = DirectLendingAggregateInterop.AmendTerms(stored.Contract, stored.Servicing, request, DateTimeOffset.UtcNow);
        var contract = decision.Contract;
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.AmendmentReason,
            request.Terms,
            versionNumber = contract.CurrentTermsVersion
        });

        return await SaveContractCommandAsync(
            loanId,
            stored,
            contract,
            servicing,
            eventType: "loan.terms-amended",
            effectiveDate: null,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanContractDetailDto>> ActivateLoanAsync(Guid loanId, ActivateLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedContractCommandAsync(loanId, "loan.activated", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (DirectLendingServiceSupport.EnsureCanActivate(stored.Contract.Status) is { } activationError)
            return new DirectLendingCommandResult<LoanContractDetailDto>(null, activationError);

        var decision = DirectLendingAggregateInterop.ActivateLoan(stored.Contract, stored.Servicing, request);
        var contract = decision.Contract;
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.ActivationDate
        });

        return await SaveContractCommandAsync(
            loanId,
            stored,
            contract,
            servicing,
            eventType: "loan.activated",
            effectiveDate: request.ActivationDate,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> BookDrawdownAsync(Guid loanId, BookDrawdownRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Amount <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Drawdown amount must be positive.");
        }

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.drawdown-booked", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Drawdown amount") is { } scaleError)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, scaleError);
        }

        var activeError = DirectLendingServiceSupport.EnsureActive(stored.Contract);
        if (activeError is not null)
        {
            return new DirectLendingCommandResult<LoanServicingStateDto>(null, activeError);
        }

        if (request.Amount > stored.Servicing.AvailableToDraw)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Drawdown exceeds available commitment.");
        }

        var decision = DirectLendingAggregateInterop.BookDrawdown(stored.Servicing, request);
        var lotId = decision.LotId;
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            lotId,
            request.Amount,
            request.TradeDate,
            request.SettleDate,
            request.ExternalRef
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.drawdown-booked",
            effectiveDate: request.SettleDate,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> ApplyRateResetAsync(Guid loanId, ApplyRateResetRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.rate-reset-applied", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        var currentTerms = stored.Contract.CurrentTerms;
        if (currentTerms.RateTypeKind != RateTypeKind.Floating)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Rate resets can only be applied to floating-rate loans.");
        }

        var decision = DirectLendingAggregateInterop.ApplyRateReset(stored.Servicing, currentTerms, request);
        var spreadBps = request.SpreadBps ?? currentTerms.SpreadBps ?? 0m;
        var allInRate = decision.AllInRate;
        var servicing = decision.Servicing;

        using var payload = currentTerms.RateResetSchedule is null
            ? DirectLendingServiceSupport.CreatePayloadDocument(new
            {
                loanId,
                request.EffectiveDate,
                request.ObservedRate,
                RequestedSpreadBps = request.SpreadBps,
                SpreadBps = spreadBps,
                AllInRate = allInRate,
                request.SourceRef
            })
            : DirectLendingServiceSupport.CreatePayloadDocument(new
            {
                loanId,
                request.EffectiveDate,
                request.ObservedRate,
                RequestedSpreadBps = request.SpreadBps,
                SpreadBps = spreadBps,
                AllInRate = allInRate,
                request.SourceRef,
                ResetKind = nameof(RateResetKind.Manual)
            });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.rate-reset-applied",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    private static DirectLendingCommandResult<LoanServicingStateDto>? ValidateRemittanceRequest<T>(
        Guid loanId, T request, DirectLendingCommandMetadataDto? metadata)
    {
        if (metadata?.Remittance is not { } fence)
            return null;

        return fence.LoanId == loanId && fence.CommandId == metadata.CommandId && !metadata.ReplayFlag
            && fence.RequestHash == RemittanceFence.HashRequest(request)
            ? null
            : DirectLendingCommandResult<LoanServicingStateDto>.Failure(
                DirectLendingErrorCode.Conflict, "Remittance request differs from the authorized servicing intent.");
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> ApplyPrincipalPaymentAsync(Guid loanId, ApplyPrincipalPaymentRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateRemittanceRequest(loanId, request, metadata) is { } conflict)
            return conflict;

        if (request.Amount <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Principal payment amount must be positive.");
        }

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.principal-payment-applied", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Principal payment amount") is { } scaleError)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, scaleError);
        }

        var principalBefore = stored.Servicing.Balances.PrincipalOutstanding;
        if (principalBefore <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "No principal is outstanding.");
        }

        var decision = DirectLendingAggregateInterop.ApplyPrincipalPayment(stored.Servicing, request);
        var appliedAmount = decision.AppliedAmount;
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            RequestedAmount = request.Amount,
            AppliedAmount = appliedAmount,
            request.EffectiveDate,
            request.ExternalRef
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.principal-payment-applied",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> ApplyMixedPaymentAsync(Guid loanId, ApplyMixedPaymentRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateRemittanceRequest(loanId, request, metadata) is { } conflict)
            return conflict;

        if (request.Amount <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Payment amount must be positive.");
        }

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.mixed-payment-applied", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Payment amount") is { } scaleError)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, scaleError);
        }

        var decision = DirectLendingAggregateInterop.ApplyMixedPayment(stored.Servicing, stored.Contract.CurrentTerms, request);
        var servicing = decision.Servicing;
        var resolution = decision.Resolution;
        var cashTransactionId = decision.CashTransactionId;
        var allocations = decision.Allocations
            .Select(allocation => new DirectLendingPaymentAllocationWrite(
                cashTransactionId,
                allocation.SequenceNumber,
                allocation.TargetType,
                allocation.TargetReference,
                allocation.Amount,
                allocation.AllocationRule))
            .ToArray();

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.Amount,
            request.EffectiveDate,
            request.Breakdown,
            request.ExternalRef,
            Resolution = resolution
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.mixed-payment-applied",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct,
            persistenceBatch: new DirectLendingPersistenceBatch(
                [
                    new DirectLendingCashTransactionWrite(
                        cashTransactionId,
                        "MixedPayment",
                        request.EffectiveDate,
                        request.EffectiveDate,
                        request.EffectiveDate,
                        request.Amount,
                        stored.Contract.CurrentTerms.BaseCurrency.ToString(),
                        Counterparty: null,
                        ExternalRef: request.ExternalRef)
                ],
                allocations,
                [],
                [])).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> AssessFeeAsync(Guid loanId, AssessFeeRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateRemittanceRequest(loanId, request, metadata) is { } conflict)
            return conflict;

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.fee-assessed", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;
        if (request.Amount <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Fee amount must be positive.");
        }

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        if (DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Fee amount") is { } scaleError)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, scaleError);
        }

        var decision = DirectLendingAggregateInterop.AssessFee(stored.Servicing, request);
        var servicing = decision.Servicing;

        var feeBalanceId = Guid.NewGuid();
        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.FeeType,
            request.Amount,
            request.EffectiveDate,
            request.Note,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.fee-assessed",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            persistenceBatch: new DirectLendingPersistenceBatch(
                [],
                [],
                [
                    new DirectLendingFeeBalanceWrite(
                        feeBalanceId,
                        request.FeeType.ToString(),
                        request.EffectiveDate,
                        request.Amount,
                        request.Amount,
                        request.Note)
                ],
                []),
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> ApplyWriteOffAsync(Guid loanId, ApplyWriteOffRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.write-off-applied", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;
        if (request.Amount <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Write-off amount must be positive.");
        }

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        if (DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Write-off amount") is { } scaleError)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, scaleError);
        }

        var decision = DirectLendingAggregateInterop.ApplyWriteOff(stored.Servicing, request);
        var writeOffAmount = decision.AppliedAmount;
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            RequestedAmount = request.Amount,
            AppliedAmount = writeOffAmount,
            request.EffectiveDate,
            request.Reason,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.write-off-applied",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<DailyAccrualEntryDto>> PostDailyAccrualAsync(Guid loanId, PostDailyAccrualRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<DailyAccrualEntryDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.daily-accrual-posted", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return AccrualResult(replay, request.AccrualDate);

        var activeError = DirectLendingServiceSupport.EnsureActive(stored.Contract);
        if (activeError is not null)
        {
            return new DirectLendingCommandResult<DailyAccrualEntryDto>(null, activeError);
        }

        if (stored.Servicing.LastAccrualDate is not null && request.AccrualDate <= stored.Servicing.LastAccrualDate.Value)
        {
            return DirectLendingCommandResult<DailyAccrualEntryDto>.Failure(DirectLendingErrorCode.Validation, "Accrual date must be greater than the last accrual date.");
        }

        var annualRateResult = DirectLendingServiceSupport.ResolveAnnualRate(stored.Contract.CurrentTerms, stored.Servicing.CurrentRateReset);
        if (!annualRateResult.IsSuccess)
        {
            return new DirectLendingCommandResult<DailyAccrualEntryDto>(null, annualRateResult.Error);
        }

        if (DirectLendingServiceSupport.EnsureSupportedAccrualRate(stored.Contract.CurrentTerms, annualRateResult.Value) is { } negativeRate)
        {
            return new DirectLendingCommandResult<DailyAccrualEntryDto>(null, negativeRate);
        }

        DailyAccrualDecision decision;
        try
        {
            decision = DirectLendingAggregateInterop.PostDailyAccrual(stored.Servicing, stored.Contract.CurrentTerms, request);
        }
        catch (ArgumentException ex) when (stored.Contract.CurrentTerms.AccrualFormulaVersion == 2)
        {
            return DirectLendingCommandResult<DailyAccrualEntryDto>.Failure(DirectLendingErrorCode.Validation, ex.Message);
        }
        var servicing = decision.Servicing;
        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(
            ContractualLoanAdapter.AccrualPayload(loanId, decision.Entry, decision.PrepaidInterestConsumed));

        var saved = await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.daily-accrual-posted",
            effectiveDate: request.AccrualDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

        return AccrualResult(saved, request.AccrualDate);
    }

    private static DirectLendingCommandResult<DailyAccrualEntryDto> AccrualResult(
        DirectLendingCommandResult<LoanServicingStateDto> result, DateOnly accrualDate)
    {
        if (!result.IsSuccess)
            return new DirectLendingCommandResult<DailyAccrualEntryDto>(null, result.Error);
        var retained = result.Value!.AccrualEntries.SingleOrDefault(entry => entry.AccrualDate == accrualDate);
        return retained is not null
            ? DirectLendingCommandResult<DailyAccrualEntryDto>.Success(retained)
            : DirectLendingCommandResult<DailyAccrualEntryDto>.Failure(
                DirectLendingErrorCode.Conflict, "The committed accrual entry is unavailable; retry after recovery.");
    }

    public async Task<DirectLendingCommandResult<ProjectionRunDto>> RequestProjectionAsync(Guid loanId, DateOnly? projectionAsOf = null, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<ProjectionRunDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var runId = DirectLendingServiceSupport.CreateRunIdentity(loanId, "projection", metadata);
        var existingRuns = await _operationsStore.GetProjectionRunsAsync(loanId, ct).ConfigureAwait(false);
        var committed = existingRuns.FirstOrDefault(candidate => candidate.ProjectionRunId == runId);
        if (committed is not null)
        {
            if (projectionAsOf is { } requestedAsOf && requestedAsOf != committed.ProjectionAsOf)
                return DirectLendingCommandResult<ProjectionRunDto>.Failure(DirectLendingErrorCode.Conflict,
                    "The command identity already belongs to a projection with a different as-of date.");
            var committedFlows = await _operationsStore.GetProjectedCashFlowsAsync(runId, ct).ConfigureAwait(false);
            await _operationsStore.SaveProjectionRunAsync(committed, committedFlows, ct).ConfigureAwait(false);
            return DirectLendingCommandResult<ProjectionRunDto>.Success(committed);
        }

        var history = await _queryService.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var triggerEvent = history.LastOrDefault();
        if (triggerEvent is null)
        {
            return DirectLendingCommandResult<ProjectionRunDto>.Failure(DirectLendingErrorCode.Validation, "Projection requires at least one source event.");
        }

        var latest = existingRuns.OrderByDescending(static x => x.GeneratedAt).FirstOrDefault();
        var asOf = projectionAsOf ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var run = new ProjectionRunDto(
            runId,
            loanId,
            stored.Contract.CurrentTermsVersion,
            stored.Servicing.ServicingRevision,
            asOf,
            null,
            triggerEvent.EventId,
            "ManualRequest",
            DirectLendingServiceSupport.ComputeTermsHash(stored.Contract.CurrentTerms),
            ContractualLoanAdapter.EngineFor(stored.Contract.CurrentTerms, _options.ProjectionEngineVersion),
            ProjectionRunStatus.Completed,
            latest?.ProjectionRunId,
            DateTimeOffset.UtcNow);

        IReadOnlyList<ProjectedCashFlowDto> flows;
        try
        {
            flows = run.EngineVersion == ContractualLoanAdapter.Engine
                ? ContractualLoanAdapter.Project(stored.Contract.CurrentTerms, stored.Servicing, run)
                : BuildProjectedFlows(stored.Contract, stored.Servicing, runId, asOf);
        }
        catch (ArgumentException ex) when (run.EngineVersion == ContractualLoanAdapter.Engine)
        {
            return DirectLendingCommandResult<ProjectionRunDto>.Failure(DirectLendingErrorCode.Validation, ex.Message);
        }
        var savedRun = await _operationsStore.SaveProjectionRunAsync(run, flows, ct).ConfigureAwait(false);
        return DirectLendingCommandResult<ProjectionRunDto>.Success(savedRun);
    }

    public async Task<DirectLendingCommandResult<JournalEntryDto>> PostJournalAsync(Guid journalEntryId, CancellationToken ct = default)
    {
        var entry = await _operationsStore.MarkJournalPostedAsync(journalEntryId, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        if (entry is null)
            return DirectLendingCommandResult<JournalEntryDto>.Failure(DirectLendingErrorCode.NotFound, $"Journal '{journalEntryId}' was not found.");
        return entry.Status == JournalEntryStatus.Posted
            ? DirectLendingCommandResult<JournalEntryDto>.Success(entry)
            : DirectLendingCommandResult<JournalEntryDto>.Failure(DirectLendingErrorCode.Conflict, $"Journal '{journalEntryId}' is {entry.Status} and cannot be posted.");
    }

    public Task<DirectLendingCommandResult<ReconciliationRunDto>> ReconcileAsync(Guid loanId, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
        => ReconcileAsync(loanId, new ReconcileLoanRequest(0m, 0), metadata, ct);

    public async Task<DirectLendingCommandResult<ReconciliationRunDto>> ReconcileAsync(Guid loanId, ReconcileLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        request = LoanCashReconciliation.Normalize(request);
        var runId = DirectLendingServiceSupport.CreateRunIdentity(loanId, "reconciliation", metadata);
        var committed = (await _operationsStore.GetReconciliationRunsAsync(loanId, ct).ConfigureAwait(false))
            .FirstOrDefault(candidate => candidate.ReconciliationRunId == runId);
        if (committed is not null)
        {
            LoanCashReconciliation.EnsureReplay(committed, request);
            return DirectLendingCommandResult<ReconciliationRunDto>.Success(committed);
        }
        var state = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (state is null)
            return DirectLendingCommandResult<ReconciliationRunDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        var observedAt = DateTimeOffset.UtcNow;
        var asOf = DateOnly.FromDateTime(observedAt.UtcDateTime);
        var latestProjection = (await _operationsStore.GetProjectionRunsAsync(loanId, ct).ConfigureAwait(false))
            .OrderByDescending(static run => run.GeneratedAt).FirstOrDefault();
        if (latestProjection is null)
        {
            var projected = await RequestProjectionAsync(loanId, projectionAsOf: null, metadata, ct).ConfigureAwait(false);
            if (!projected.IsSuccess)
                return new(null, projected.Error);
            latestProjection = projected.Value!;
        }
        var flows = await _operationsStore.GetProjectedCashFlowsAsync(latestProjection.ProjectionRunId, ct).ConfigureAwait(false);
        var cash = await _operationsStore.GetCashTransactionsAsync(loanId, ct).ConfigureAwait(false);
        var allocations = await _operationsStore.GetPaymentAllocationsAsync(loanId, ct).ConfigureAwait(false);
        var history = await _queryService.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var results = LoanCashReconciliation.Match(runId, loanId, asOf, observedAt, flows, cash, allocations, request,
            history, state.Contract.CurrentTerms.BaseCurrency).ToList();
        results.AddRange(await LoanLedgerReconciliation.ReadAsync(runId, loanId, state, _reconciliationJournalStore,
            _options, _reconciliationAccountResolver, _reconciliationTenancy, asOf, observedAt, request, ct).ConfigureAwait(false));
        var current = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (current?.AggregateVersion != state.AggregateVersion)
            return DirectLendingCommandResult<ReconciliationRunDto>.Failure(DirectLendingErrorCode.ConcurrencyConflict,
                "Loan state changed while capturing reconciliation evidence; retry with a new command identity.");
        var run = new ReconciliationRunDto(runId, loanId, latestProjection.ProjectionRunId, observedAt, DateTimeOffset.UtcNow, "Completed")
        {
            RequestHash = LoanCashReconciliation.RequestHash(request),
            AsOfDate = asOf,
            AmountTolerance = request.AmountTolerance,
            DateToleranceDays = request.DateToleranceDays
        };
        return DirectLendingCommandResult<ReconciliationRunDto>.Success(await _operationsStore.SaveReconciliationRunAsync(run, results,
            LoanCashReconciliation.Exceptions(results, observedAt), ct).ConfigureAwait(false));
    }

    public async Task<DirectLendingCommandResult<ServicerReportBatchDto>> CreateServicerReportBatchAsync(CreateServicerReportBatchRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TransactionLines is { Count: > 0 })
            return DirectLendingCommandResult<ServicerReportBatchDto>.Failure(DirectLendingErrorCode.Validation,
                "Import transactions through the servicer statement workflow.");

        var batchId = Guid.NewGuid();
        var positionLines = (request.PositionLines ?? [])
            .Select(line => new ServicerPositionReportLineDto(
                Guid.NewGuid(),
                batchId,
                line.LoanId,
                request.ReportAsOfDate,
                line.PrincipalOutstanding,
                line.InterestAccruedUnpaid,
                line.FeesAccruedUnpaid,
                line.PenaltyAccruedUnpaid,
                line.CommitmentAvailable,
                line.NextDueDate,
                line.NextDueAmount,
                line.DelinquencyStatus,
                line.RawPayloadJson))
            .ToArray();
        var batch = new ServicerReportBatchDto(
            batchId,
            request.ServicerName,
            request.ReportType,
            request.SourceFormat,
            request.ReportAsOfDate,
            DateTimeOffset.UtcNow,
            request.FileName,
            request.FileHash,
            positionLines.Length,
            "Validated",
            null,
            request.Notes);

        await _operationsStore.SaveServicerBatchAsync(batch, positionLines, [], ct).ConfigureAwait(false);

        if (positionLines.Length > 0)
        {
            foreach (var line in positionLines)
            {
                var stored = await _queryService.LoadAggregateAsync(line.LoanId, ct).ConfigureAwait(false);
                if (stored is null)
                {
                    continue;
                }

                var nextRevision = stored.Servicing.ServicingRevision + 1;
                var balances = stored.Servicing.Balances with
                {
                    PrincipalOutstanding = line.PrincipalOutstanding ?? stored.Servicing.Balances.PrincipalOutstanding,
                    InterestAccruedUnpaid = line.InterestAccruedUnpaid ?? stored.Servicing.Balances.InterestAccruedUnpaid,
                    FeesAccruedUnpaid = line.FeesAccruedUnpaid ?? stored.Servicing.Balances.FeesAccruedUnpaid,
                    PenaltyAccruedUnpaid = line.PenaltyAccruedUnpaid ?? stored.Servicing.Balances.PenaltyAccruedUnpaid
                };
                var servicing = stored.Servicing with
                {
                    AvailableToDraw = line.CommitmentAvailable ?? stored.Servicing.AvailableToDraw,
                    Balances = balances,
                    ServicingRevision = nextRevision,
                    RevisionHistory = DirectLendingServiceSupport.PrependRevision(
                        stored.Servicing.RevisionHistory,
                        nextRevision,
                        "ServicerReport",
                        request.ReportAsOfDate,
                        $"Servicer position revision applied from batch {batchId:D}.")
                };

                using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
                {
                    batchId,
                    line.ServicerReportLineId,
                    line.ReportAsOfDate,
                    line.PrincipalOutstanding,
                    line.InterestAccruedUnpaid,
                    line.FeesAccruedUnpaid,
                    line.PenaltyAccruedUnpaid,
                    line.CommitmentAvailable,
                    ServicingRevision = servicing.RevisionHistory[0]
                });

                await SaveAsync(
                    line.LoanId,
                    stored.AggregateVersion,
                    stored.AggregateVersion + 1,
                    stored.Contract,
                    servicing,
                    eventType: "loan.servicer-position-imported",
                    effectiveDate: line.ReportAsOfDate,
                    payload,
                    metadata,
                    ct).ConfigureAwait(false);
            }
        }

        return DirectLendingCommandResult<ServicerReportBatchDto>.Success(batch);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> ApplyUnappliedCashAsync(Guid loanId, ApplyUnappliedCashRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.unapplied-cash-applied", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var activeError = DirectLendingServiceSupport.EnsureActive(stored.Contract);
        if (activeError is not null)
        {
            return new DirectLendingCommandResult<LoanServicingStateDto>(null, activeError);
        }

        var amountError = DirectLendingServiceSupport.ValidateUnappliedCashAmount(request.Amount, stored.Servicing.Balances.UnappliedCash, "apply")
            ?? DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Amount to apply");
        if (amountError is not null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, amountError);
        }

        var decision = DirectLendingAggregateInterop.ApplyUnappliedCash(stored.Servicing, stored.Contract.CurrentTerms, request);
        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.Amount,
            AppliedAmount = decision.Breakdown.TotalAllocated,
            request.EffectiveDate,
            request.ExternalRef,
            RequestedBreakdown = request.Breakdown,
            decision.Breakdown,
            decision.ResolutionBasis
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            decision.Servicing,
            eventType: "loan.unapplied-cash-applied",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> RefundUnappliedCashAsync(Guid loanId, RefundUnappliedCashRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.unapplied-cash-refunded", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var activeError = DirectLendingServiceSupport.EnsureActive(stored.Contract);
        if (activeError is not null)
        {
            return new DirectLendingCommandResult<LoanServicingStateDto>(null, activeError);
        }

        var amountError = DirectLendingServiceSupport.ValidateUnappliedCashAmount(request.Amount, stored.Servicing.Balances.UnappliedCash, "refund")
            ?? DirectLendingAmountPrecision.Validate(request.Amount, stored.Contract.CurrentTerms.BaseCurrency, "Amount to refund")
            ?? (string.IsNullOrWhiteSpace(request.ExternalRef) ? "A refund needs an external reference for the outgoing payment." : null);
        if (amountError is not null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, amountError);
        }

        // A retry after a lost response must not refund twice. The aggregate's expected-version check
        // on save rejects a concurrent duplicate; this rejects a sequential one.
        var duplicate = DirectLendingServiceSupport.FindDuplicateRefund(
            await _operationsStore.GetCashTransactionsAsync(loanId, ct).ConfigureAwait(false), request.ExternalRef);
        if (duplicate is not null)
        {
            var concurrentReplay = await TryReplayCommittedLifecycleCommandAsync(
                loanId, "loan.unapplied-cash-refunded", request, metadata, ct).ConfigureAwait(false);
            if (concurrentReplay is not null)
                return concurrentReplay;
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Conflict, duplicate);
        }

        var decision = DirectLendingAggregateInterop.RefundUnappliedCash(stored.Servicing, request);
        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.Amount,
            request.EffectiveDate,
            request.ExternalRef
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            decision.Servicing,
            eventType: "loan.unapplied-cash-refunded",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct: ct,
            persistenceBatch: new DirectLendingPersistenceBatch(
                [
                    new DirectLendingCashTransactionWrite(
                        Guid.NewGuid(),
                        DirectLendingServiceSupport.UnappliedCashRefundTransactionType,
                        request.EffectiveDate,
                        request.EffectiveDate,
                        request.EffectiveDate,
                        request.Amount,
                        stored.Contract.CurrentTerms.BaseCurrency.ToString(),
                        Counterparty: null,
                        ExternalRef: request.ExternalRef)
                ],
                [],
                [],
                [])).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> ChargePrepaymentPenaltyAsync(Guid loanId, ChargePrepaymentPenaltyRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ValidateRemittanceRequest(loanId, request, metadata) is { } conflict)
            return conflict;

        if (request.OutstandingPrincipal <= 0m)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Outstanding principal must be positive.");
        }

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.prepayment-penalty-charged", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        var activeError = DirectLendingServiceSupport.EnsureActive(stored.Contract);
        if (activeError is not null)
        {
            return new DirectLendingCommandResult<LoanServicingStateDto>(null, activeError);
        }

        if (!stored.Contract.CurrentTerms.PrepaymentAllowed)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, "Prepayment is not permitted under the current loan terms.");
        }

        var authoritativePrincipal = stored.Servicing.Balances.PrincipalOutstanding;
        if (request.OutstandingPrincipal != authoritativePrincipal)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(
                DirectLendingErrorCode.ConcurrencyConflict,
                $"Prepayment penalty principal basis conflict for loan '{loanId}': supplied basis does not match the authoritative current principal balance.");
        }

        var authoritativeRequest = request with { OutstandingPrincipal = authoritativePrincipal };
        var decision = DirectLendingAggregateInterop.ChargePrepaymentPenalty(stored.Servicing, stored.Contract.CurrentTerms, authoritativeRequest);
        var servicing = decision.Servicing;

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            OutstandingPrincipal = authoritativePrincipal,
            PenaltyAmount = decision.PenaltyAmount,
            request.EffectiveDate,
            request.ExternalRef
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.prepayment-penalty-charged",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct).ConfigureAwait(false);
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> AddCollateralAsync(Guid loanId, AddCollateralRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.collateral-added", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        if (DirectLendingServiceSupport.ValidateCollateral(request.Description, request.EstimatedValue) is { } collateralError)
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, collateralError);

        var collateral = new CollateralDto(
            Guid.NewGuid(),
            request.CollateralType,
            request.Description,
            request.EstimatedValue,
            request.Currency,
            request.AppraisalDate);

        var servicing = AddRevision(
            stored.Servicing with
            {
                Collateral = [.. (stored.Servicing.Collateral ?? []), collateral]
            },
            "CollateralAdded",
            request.AppraisalDate,
            $"Added collateral {collateral.CollateralId}");

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            Collateral = collateral,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.collateral-added",
            effectiveDate: request.AppraisalDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> RemoveCollateralAsync(Guid loanId, RemoveCollateralRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.collateral-removed", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var existing = stored.Servicing.Collateral ?? [];
        if (existing.Count == 0 || existing.All(c => c.CollateralId != request.CollateralId))
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Success(stored.Servicing);
        }

        var effectiveDate = DateOnly.FromDateTime(DateTime.UtcNow);
        var servicing = AddRevision(
            stored.Servicing with
            {
                Collateral = existing.Where(c => c.CollateralId != request.CollateralId).ToArray()
            },
            "CollateralRemoved",
            effectiveDate,
            request.Reason);

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.CollateralId,
            request.Reason,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.collateral-removed",
            effectiveDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> UpdateCollateralValueAsync(Guid loanId, UpdateCollateralValueRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.collateral-value-updated", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        if (DirectLendingServiceSupport.ValidateCollateralValue(request.NewEstimatedValue) is { } collateralError)
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.Validation, collateralError);

        var existing = stored.Servicing.Collateral ?? [];
        if (existing.Count == 0 || existing.All(c => c.CollateralId != request.CollateralId))
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Success(stored.Servicing);
        }

        var servicing = AddRevision(
            stored.Servicing with
            {
                Collateral = existing
                    .Select(c => c.CollateralId == request.CollateralId
                        ? c with { EstimatedValue = request.NewEstimatedValue, AppraisalDate = request.NewAppraisalDate }
                        : c)
                    .ToArray()
            },
            "CollateralValueUpdated",
            request.NewAppraisalDate,
            $"Revalued collateral {request.CollateralId}");

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.CollateralId,
            request.NewEstimatedValue,
            request.NewAppraisalDate,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.collateral-value-updated",
            effectiveDate: request.NewAppraisalDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> TransitionLoanStatusAsync(Guid loanId, TransitionLoanStatusRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.status-transitioned", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        if (DirectLendingServiceSupport.ValidateStatusTransition(stored.Contract.Status, stored.Servicing, request) is { } transitionError)
            return new DirectLendingCommandResult<LoanServicingStateDto>(null, transitionError);

        var contract = stored.Contract with { Status = request.NewStatus };
        var servicing = AddRevision(
            stored.Servicing with { Status = request.NewStatus },
            "StatusTransition",
            request.EffectiveDate,
            request.Reason);

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.NewStatus,
            request.Reason,
            request.EffectiveDate,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            contract,
            servicing,
            eventType: "loan.status-transitioned",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> TogglePikAsync(Guid loanId, TogglePikRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.pik-toggled", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var servicing = AddRevision(
            stored.Servicing with { IsPikToggled = request.EnablePik },
            "PikToggle",
            request.EffectiveDate,
            request.Reason ?? (request.EnablePik ? "PIK enabled" : "PIK disabled"));

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.EnablePik,
            request.EffectiveDate,
            request.Reason,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.pik-toggled",
            effectiveDate: request.EffectiveDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<LoanContractDetailDto>> RestructureLoanAsync(Guid loanId, RestructureLoanRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        if (DirectLendingAmountPrecision.Validate(request.HaircutAmount ?? 0m, stored.Contract.CurrentTerms.BaseCurrency, "Haircut amount") is { } scaleError)
        {
            return DirectLendingCommandResult<LoanContractDetailDto>.Failure(DirectLendingErrorCode.Validation, scaleError);
        }

        var replay = await TryReplayCommittedRestructuringAsync(loanId, request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var validationError = DirectLendingServiceSupport.ValidateRestructuringRequest(
            request, stored.Servicing.Balances.PrincipalOutstanding, stored.Contract.CurrentTermsVersion);
        if (validationError is not null)
        {
            return new DirectLendingCommandResult<LoanContractDetailDto>(null, validationError);
        }

        var appliedHaircut = request.HaircutAmount ?? 0m;
        var recordedAt = DateTimeOffset.UtcNow;
        var termsVersions = stored.Contract.TermsVersions.ToList();
        var currentTerms = stored.Contract.CurrentTerms;
        var currentTermsVersion = stored.Contract.CurrentTermsVersion;
        LoanTermsVersionDto? newTermsVersion = null;
        if (request.NewTerms is not null)
        {
            if (_options.RequireSecurityMasterReferenceForDurableWrites)
            {
                validationError = DirectLendingServiceSupport.ValidateSecurityMasterReferenceRequired(request.NewTerms);
                if (validationError is not null)
                {
                    return new DirectLendingCommandResult<LoanContractDetailDto>(null, validationError);
                }
            }

            currentTermsVersion = termsVersions.Count == 0
                ? 1
                : termsVersions.Max(static version => version.VersionNumber) + 1;
            currentTerms = request.NewTerms;
            newTermsVersion = DirectLendingServiceSupport.CreateTermsVersion(
                currentTermsVersion,
                request.NewTerms,
                "loan.restructured",
                request.Reason,
                recordedAt);
            termsVersions.Add(newTermsVersion);
        }

        var contract = stored.Contract with
        {
            Status = LoanStatus.Workout,
            CurrentTermsVersion = currentTermsVersion,
            CurrentTerms = currentTerms,
            TermsVersions = termsVersions
                .OrderBy(static item => item.VersionNumber)
                .ToArray()
        };
        var servicingRevision = new ServicingRevisionDto(
            stored.Servicing.ServicingRevision + 1,
            "Restructuring",
            request.EffectiveDate,
            recordedAt,
            request.Reason);
        var servicing = DirectLendingServiceSupport.ApplyRestructuringHaircut(stored.Servicing, appliedHaircut) with
        {
            Status = LoanStatus.Workout,
            ServicingRevision = servicingRevision.RevisionNumber,
            RevisionHistory = new[] { servicingRevision }.Concat(stored.Servicing.RevisionHistory).ToArray()
        };

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.RestructuringType,
            request.Reason,
            request.EffectiveDate,
            request.NewTerms,
            HaircutAmount = appliedHaircut,
            PrincipalHaircut = appliedHaircut,
            AppliedPrincipalHaircut = appliedHaircut,
            NewTermsVersion = newTermsVersion,
            ServicingRevision = servicingRevision
        });

        try
        {
            await SaveAsync(
                loanId,
                stored.AggregateVersion,
                stored.AggregateVersion + 1,
                contract,
                servicing,
                eventType: "loan.restructured",
                effectiveDate: request.EffectiveDate,
                payload,
                metadata,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRetainedCommandPersistenceRace(ex))
        {
            // A concurrent retry can have captured different projection timestamps before the first
            // request committed. Only the same retained command request may resolve that conflict.
            replay = await TryReplayCommittedRestructuringAsync(loanId, request, metadata, ct).ConfigureAwait(false);
            if (replay is not null)
            {
                return replay;
            }

            throw;
        }

        return DirectLendingCommandResult<LoanContractDetailDto>.Success(contract);
    }

    private async Task<DirectLendingCommandResult<LoanContractDetailDto>?> TryReplayCommittedRestructuringAsync(
        Guid loanId,
        RestructureLoanRequest request,
        DirectLendingCommandMetadataDto? metadata,
        CancellationToken ct)
    {
        if (metadata?.CommandId is not Guid commandId || commandId == Guid.Empty)
        {
            return null;
        }

        var history = await _queryService.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var match = DirectLendingServiceSupport.FindCommittedRestructuringCommand(history, commandId, request);
        if (match == CommittedCommandMatch.Conflict)
        {
            return DirectLendingCommandResult<LoanContractDetailDto>.Failure(
                DirectLendingErrorCode.Conflict,
                $"Direct lending command id {commandId} was already used for a different mutation on loan {loanId}.");
        }

        if (match != CommittedCommandMatch.Replay)
        {
            return null;
        }

        var committed = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return committed is not null
            ? DirectLendingCommandResult<LoanContractDetailDto>.Success(committed.Contract)
            : DirectLendingCommandResult<LoanContractDetailDto>.Failure(
                DirectLendingErrorCode.Conflict, "The committed restructuring state is unavailable; retry after recovery.");
    }

    public async Task<DirectLendingCommandResult<LoanServicingStateDto>> AmortizeDiscountPremiumAsync(Guid loanId, AmortizeDiscountPremiumRequest request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        var replay = await TryReplayCommittedLifecycleCommandAsync(loanId, "loan.discount-premium-amortized", request, metadata, ct).ConfigureAwait(false);
        if (replay is not null)
            return replay;

        if (stored is null)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        }

        var remainingDays = stored.Contract.CurrentTerms.MaturityDate.DayNumber - request.AccrualDate.DayNumber;
        if (remainingDays <= 0)
        {
            return DirectLendingCommandResult<LoanServicingStateDto>.Success(stored.Servicing);
        }

        var discountAmortization = DirectLendingInterop.CalculateStraightLineAmortization(
            stored.Servicing.UnamortizedDiscount,
            remainingDays);
        var premiumAmortization = DirectLendingInterop.CalculateStraightLineAmortization(
            stored.Servicing.UnamortizedPremium,
            remainingDays);

        var servicing = AddRevision(
            stored.Servicing with
            {
                UnamortizedDiscount = Math.Max(0m, stored.Servicing.UnamortizedDiscount - discountAmortization),
                UnamortizedPremium = Math.Max(0m, stored.Servicing.UnamortizedPremium - premiumAmortization)
            },
            "DiscountPremiumAmortization",
            request.AccrualDate,
            $"Amortized discount={discountAmortization:F4} premium={premiumAmortization:F4}");

        using var payload = DirectLendingServiceSupport.CreatePayloadDocument(new
        {
            loanId,
            request.AccrualDate,
            DiscountAmortization = discountAmortization,
            PremiumAmortization = premiumAmortization,
            discountAmort = discountAmortization,
            premiumAmort = premiumAmortization,
            UnamortizedDiscountBefore = stored.Servicing.UnamortizedDiscount,
            UnamortizedDiscountAfter = servicing.UnamortizedDiscount,
            UnamortizedPremiumBefore = stored.Servicing.UnamortizedPremium,
            UnamortizedPremiumAfter = servicing.UnamortizedPremium,
            ServicingRevision = servicing.RevisionHistory[0]
        });

        return await SaveLifecycleCommandAsync(
            loanId,
            stored,
            stored.Contract,
            servicing,
            eventType: "loan.discount-premium-amortized",
            effectiveDate: request.AccrualDate,
            payload,
            request,
            metadata,
            ct: ct).ConfigureAwait(false);

    }

    public async Task<DirectLendingCommandResult<IReadOnlyList<LoanAggregateSnapshotDto>>> RebuildAllAsync(CancellationToken ct = default)
    {
        var loanIds = await _operationsStore.GetLoanIdsAsync(ct).ConfigureAwait(false);
        var rebuilt = new List<LoanAggregateSnapshotDto>(loanIds.Count);
        foreach (var loanId in loanIds)
        {
            var snapshot = await _queryService.RebuildStateFromHistoryAsync(loanId, ct).ConfigureAwait(false);
            if (snapshot is not null)
            {
                rebuilt.Add(snapshot);
            }
        }

        var latestPosition = await _operationsStore.GetLatestEventPositionAsync(ct).ConfigureAwait(false);
        await _operationsStore.UpsertCheckpointAsync(
            new RebuildCheckpointDto(
                "direct_lending_full_rebuild",
                latestPosition,
                null,
                DateTimeOffset.UtcNow,
                "Completed",
                $"Rebuilt {rebuilt.Count} loan aggregates."),
            ct).ConfigureAwait(false);

        return DirectLendingCommandResult<IReadOnlyList<LoanAggregateSnapshotDto>>.Success(rebuilt);
    }

    private static LoanServicingStateDto AddRevision(
        LoanServicingStateDto servicing,
        string sourceType,
        DateOnly effectiveDate,
        string notes)
    {
        var revisionNumber = servicing.ServicingRevision + 1;
        return servicing with
        {
            ServicingRevision = revisionNumber,
            RevisionHistory = DirectLendingServiceSupport.PrependRevision(
                servicing.RevisionHistory,
                revisionNumber,
                sourceType,
                effectiveDate,
                notes)
        };
    }

    private static IReadOnlyList<DirectLendingPaymentAllocationWrite> BuildPaymentAllocations(Guid loanId, Guid cashTransactionId, MixedPaymentResolutionDto resolution)
    {
        var results = new List<DirectLendingPaymentAllocationWrite>();
        var seq = 1;
        Add("Interest", resolution.Breakdown.ToInterest);
        Add("CommitmentFee", resolution.Breakdown.ToCommitmentFee);
        Add("Fees", resolution.Breakdown.ToFees);
        Add("Penalty", resolution.Breakdown.ToPenalty);
        Add("Principal", resolution.Breakdown.ToPrincipal);
        return results;

        void Add(string targetType, decimal amount)
        {
            if (amount <= 0m)
            {
                return;
            }

            results.Add(new DirectLendingPaymentAllocationWrite(
                cashTransactionId,
                seq++,
                targetType,
                Guid.NewGuid(),
                amount,
                resolution.ResolutionBasis));
        }
    }

    private IReadOnlyList<ProjectedCashFlowDto> BuildProjectedFlows(LoanContractDetailDto contract, LoanServicingStateDto servicing, Guid projectionRunId, DateOnly asOf)
    {
        var results = new List<ProjectedCashFlowDto>();
        var annualRate = contract.CurrentTerms.FixedAnnualRate
            ?? servicing.CurrentRateReset?.AllInRate
            ?? 0m;
        var seq = 1;
        var intervalMonths = contract.CurrentTerms.PaymentFrequency switch
        {
            PaymentFrequency.Monthly => 1,
            PaymentFrequency.Quarterly => 3,
            PaymentFrequency.SemiAnnual => 6,
            PaymentFrequency.Annual => 12,
            _ => 12
        };

        foreach (var (dueDate, nextDue) in DirectLendingSchedulePeriods.LegacyCompounded(
            asOf, contract.CurrentTerms.MaturityDate, intervalMonths))
        {
            var days = nextDue.DayNumber - dueDate.DayNumber;
            var denominator = contract.CurrentTerms.DayCountBasis == DayCountBasis.Act365F ? 365m : 360m;
            var interestAmount = Meridian.Contracts.Ledger.LedgerCurrencyRounding.RoundCurrency(
                servicing.Balances.PrincipalOutstanding * annualRate * days / denominator, contract.CurrentTerms.BaseCurrency.ToString());
            results.Add(new ProjectedCashFlowDto(
                Guid.NewGuid(),
                projectionRunId,
                contract.LoanId,
                seq++,
                "Interest",
                nextDue,
                dueDate,
                nextDue,
                interestAmount,
                contract.CurrentTerms.BaseCurrency,
                servicing.Balances.PrincipalOutstanding,
                annualRate,
                $"{{\"days\":{days},\"annualRate\":{annualRate}}}",
                DateTimeOffset.UtcNow));

        }

        if (servicing.Balances.PrincipalOutstanding > 0m)
        {
            results.Add(new ProjectedCashFlowDto(
                Guid.NewGuid(),
                projectionRunId,
                contract.LoanId,
                seq,
                "Principal",
                contract.CurrentTerms.MaturityDate,
                null,
                null,
                servicing.Balances.PrincipalOutstanding,
                contract.CurrentTerms.BaseCurrency,
                servicing.Balances.PrincipalOutstanding,
                annualRate,
                "{\"type\":\"bullet-principal\"}",
                DateTimeOffset.UtcNow));
        }

        return results;
    }

    private async Task SaveAsync(
        Guid loanId,
        long expectedVersion,
        long nextVersion,
        LoanContractDetailDto contract,
        LoanServicingStateDto servicing,
        string eventType,
        DateOnly? effectiveDate,
        JsonDocument payload,
        DirectLendingCommandMetadataDto? metadata,
        CancellationToken ct = default,
        DirectLendingPersistenceBatch? persistenceBatch = null)
    {
        var eventMetadata = DirectLendingServiceSupport.CreateEventMetadata(metadata, "meridian.direct-lending");
        var eventId = Guid.NewGuid();
        var ledgerJournalEntries = await _loanAccountingProjector.ProjectAsync(
            loanId,
            contract,
            eventType,
            effectiveDate,
            payload,
            eventId,
            eventMetadata,
            ct).ConfigureAwait(false);

        try
        {
            await _stateStore.SaveAsync(
                loanId,
                expectedVersion,
                nextVersion,
                contract,
                servicing,
                eventType,
                _options.CurrentEventSchemaVersion,
                effectiveDate,
                payload,
                eventMetadata,
                DirectLendingServiceSupport.WithOutbox(
                    loanId,
                    eventId,
                    eventType,
                    effectiveDate,
                    servicing.ServicingRevision,
                    eventMetadata,
                    persistenceBatch),
                ledgerJournalEntries,
                eventId,
                ct).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            // PostgreSQL rolled the transaction back because another caller changed the loan first.
            // Nothing was saved, so this is the same refusal as a failed version check.
            throw new DirectLendingCommandException(new DirectLendingCommandError(
                DirectLendingErrorCode.ConcurrencyConflict,
                $"Loan '{loanId}' was changed by another request. Reload it and try again."));
        }

        // The authoritative state/event/ledger/outbox transaction above is the command commit
        // boundary. Asset-operations projection is deliberately dispatched by the durable
        // direct-lending.projection.requested outbox message; performing it here would allow a
        // post-commit transport failure to report the command as failed even though it committed.
    }

    public async Task<DirectLendingCommandResult<bool>> PublishAssetOperationsAsync(Guid loanId,
        DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        var stored = await _queryService.LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        if (stored is null)
            return DirectLendingCommandResult<bool>.Failure(DirectLendingErrorCode.NotFound, $"Loan '{loanId}' was not found.");
        if (stored.Contract.CurrentTerms.SecurityMasterReference is not null && _assetOperationsCommandService is null)
            return DirectLendingCommandResult<bool>.Failure(DirectLendingErrorCode.Validation, "Asset Operations publication service is unavailable.");
        await PublishAssetOperationsAsync(stored.Contract, metadata, ct).ConfigureAwait(false);
        return DirectLendingCommandResult<bool>.Success(true);
    }

    private async Task PublishAssetOperationsAsync(
        LoanContractDetailDto contract,
        DirectLendingCommandMetadataDto? metadata,
        CancellationToken ct,
        ProjectionRunDto? projectionRun = null,
        IReadOnlyList<ProjectedCashFlowDto>? projectedFlows = null,
        ReconciliationRunDto? reconciliationRun = null,
        IReadOnlyList<ReconciliationResultDto>? reconciliationResults = null)
    {
        if (_assetOperationsCommandService is null ||
            contract.CurrentTerms.SecurityMasterReference is null)
        {
            return;
        }

        // The publication upserts the Security Master Asset Operations projection, which carries terms
        // history and schedule-derived flows: the terms capability floor is verified first, so a refused
        // node leaves the durable outbox delivery to retry (ADR-025).
        if (_termsCapabilityVerifier is not null)
            await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);

        var projections = await _operationsStore.GetProjectionRunsAsync(contract.LoanId, ct).ConfigureAwait(false);
        if (projectionRun is not null &&
            projections.All(run => run.ProjectionRunId != projectionRun.ProjectionRunId))
        {
            projections = [.. projections, projectionRun];
        }

        var flowMap = new Dictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>>();
        foreach (var run in projections)
        {
            if (projectionRun is not null &&
                projectedFlows is not null &&
                run.ProjectionRunId == projectionRun.ProjectionRunId)
            {
                flowMap[run.ProjectionRunId] = projectedFlows;
                continue;
            }

            flowMap[run.ProjectionRunId] = await _operationsStore
                .GetProjectedCashFlowsAsync(run.ProjectionRunId, ct)
                .ConfigureAwait(false);
        }

        var cashTransactions = await _operationsStore.GetCashTransactionsAsync(contract.LoanId, ct).ConfigureAwait(false);
        var reconciliationRuns = await _operationsStore.GetReconciliationRunsAsync(contract.LoanId, ct).ConfigureAwait(false);
        if (reconciliationRun is not null &&
            reconciliationRuns.All(run => run.ReconciliationRunId != reconciliationRun.ReconciliationRunId))
        {
            reconciliationRuns = [.. reconciliationRuns, reconciliationRun];
        }

        var reconciliationResultMap = new Dictionary<Guid, IReadOnlyList<ReconciliationResultDto>>();
        foreach (var run in reconciliationRuns)
        {
            if (reconciliationRun is not null &&
                reconciliationResults is not null &&
                run.ReconciliationRunId == reconciliationRun.ReconciliationRunId)
            {
                reconciliationResultMap[run.ReconciliationRunId] = reconciliationResults;
                continue;
            }

            reconciliationResultMap[run.ReconciliationRunId] = await _operationsStore
                .GetReconciliationResultsAsync(run.ReconciliationRunId, ct)
                .ConfigureAwait(false);
        }

        var projection = AssetOperationsProjectionBuilder.FromDirectLending(
            contract,
            projections,
            flowMap,
            cashTransactions,
            reconciliationRuns,
            reconciliationResultMap);

        await _assetOperationsCommandService
            .UpsertProjectionAsync(projection, BuildAssetOperationsApproval(metadata), ct)
            .ConfigureAwait(false);
    }

    private static AssetOperationsWriteApprovalDto BuildAssetOperationsApproval(DirectLendingCommandMetadataDto? metadata)
        => new(
            metadata?.SourceSystem ?? "meridian.direct-lending",
            metadata?.CommandId?.ToString("D") ?? "direct-lending-command",
            "Publish Direct Lending state into the shared Security Master Asset Operations projection.",
            DateTimeOffset.UtcNow);
}
