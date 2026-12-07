using System.Text.Json;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;

namespace Meridian.Application.SecurityMaster.CorporateActions;

/// <summary>
/// Proposes how the open canonical tax lots of a case's ledger book carry through an accepted
/// split, reverse split, stock merger or spin-off, and attaches the plan to the processing case as
/// <see cref="CorporateActionEvidenceKinds.LotPlanProposal"/> evidence. The plan is a starting point
/// for the reviewer who prepares the reviewed successor instruction; this service never drafts,
/// approves or posts, and changes no lot. Inputs it cannot decide (a spin-off's parent/child cost
/// allocation, fractional shares, missing successor securities) are left blank and called out.
/// </summary>
public sealed class CorporateActionLotPlanProposer(
    ICorporateActionOperationsService operations,
    ISecurityCorporateActionsQueryService corporateActions,
    IInstrumentPositionProjectionStore positions,
    ILedgerJournalStore lots,
    TimeProvider? timeProvider = null)
{
    /// <summary>Actor recorded on evidence attached by the scheduled sweep.</summary>
    public const string SystemActor = "system:corporate-action-lot-plans";

    /// <summary>Case states in which the terms are settled but no accounting has been approved yet.</summary>
    public static readonly IReadOnlySet<string> ProposableStates = new HashSet<string>(StringComparer.Ordinal)
    {
        CorporateActionCaseStates.TermsConfirmed,
        CorporateActionCaseStates.AllocationPending,
        CorporateActionCaseStates.AccountingReview,
    };

    private static readonly JsonSerializerOptions PlanJson = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Builds the plan for one case without attaching it.</summary>
    public async Task<(CorporateActionLotPlanProposalDto? Plan, string? Reason)> BuildAsync(
        CorporateActionProcessingCaseDto processingCase, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(processingCase);
        if (!ProposableStates.Contains(processingCase.State))
            return (null, $"Case state '{processingCase.State}' does not take a lot plan; terms must be confirmed and accounting not yet approved.");
        if (!Guid.TryParse(processingCase.Scope.LedgerBookId, out var ledgerBookId) || ledgerBookId == Guid.Empty)
            return (null, "The case is not scoped to a ledger book.");

        var actions = await corporateActions.GetCorporateActionsAsync(processingCase.SecurityId, ct).ConfigureAwait(false);
        var state = CorporateActionEffectiveStateProjector.Project(actions, _timeProvider.GetUtcNow())
            .FirstOrDefault(candidate => candidate.Effective.CorpActId == processingCase.CorporateActionId
                || candidate.Timeline.Any(version => version.CorpActId == processingCase.CorporateActionId));
        if (state is null || state.IsCancelled)
            return (null, "The case's corporate action is missing or cancelled in the Security Master.");
        var action = state.Effective;
        if (!TryGetTerms(action, out var actionType, out var ratio, out var successorSecurityId))
            return (null, $"Lot plans are proposed only for splits, reverse splits, stock mergers and spin-offs, not '{action.EventType}'.");

        var holdingsAsOf = action.ExDate.AddDays(-1);
        var snapshot = await positions.GetAsOfAsync(processingCase.SecurityId, ledgerBookId, holdingsAsOf, ct).ConfigureAwait(false);
        var lines = new List<CorporateActionLotPlanLineDto>();
        foreach (var position in snapshot.BookPositions
            .Where(static position => position.PositionSide is BookPositionSides.Long or BookPositionSides.Asset)
            .OrderBy(static position => position.PositionId))
        {
            var open = await lots.ListOpenTaxLotsByAssetScopeAsync(
                ledgerBookId, processingCase.SecurityId, position.PositionId, holdingsAsOf, ct).ConfigureAwait(false);
            lines.AddRange(open.Where(static lot => lot.OpenQuantity > 0m).OrderBy(static lot => lot.LotId, StringComparer.Ordinal)
                .Select(lot => BuildLine(lot, actionType, ratio, successorSecurityId, action.ExDate)));
        }

        var notes = new List<string>
        {
            "Generated proposal; it is not a reviewed instruction. A reviewer confirms terms, successor positions and basis before drafting.",
        };
        if (lines.Count == 0)
            notes.Add($"No open canonical tax lots of this security were held in the book on {holdingsAsOf:yyyy-MM-dd}.");
        if (actionType == CorporateActionEventTypes.SpinOff)
            notes.Add("Spin-off basis is allocated between parent and child by reviewed relative fair value; the allocation is left blank.");

        return (new CorporateActionLotPlanProposalDto(
            CorporateActionLotPlanProposalDto.CurrentSchemaVersion,
            processingCase.CaseId,
            action.CorpActId,
            processingCase.SecurityId,
            ledgerBookId,
            actionType,
            action.ExDate,
            holdingsAsOf,
            ratio,
            lines,
            notes), null);
    }

    /// <summary>
    /// Builds the plan for one case and attaches it as case evidence. The same plan is attached once:
    /// its idempotency key is derived from the plan's content hash.
    /// </summary>
    public async Task<CorporateActionLotPlanProposalResultDto> ProposeAsync(
        CorporateActionProcessingCaseDto processingCase, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(processingCase);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var (plan, reason) = await BuildAsync(processingCase, ct).ConfigureAwait(false);
        if (plan is null)
            return new(processingCase.CaseId, CorporateActionLotPlanProposalResultDto.NotApplicable, reason, null, null);

        var metadata = JsonSerializer.SerializeToElement(plan, PlanJson);
        var hash = Sha256Digest.ComputeUtf8(metadata.GetRawText());
        var request = new AddCorporateActionEvidenceRequestDto(
            processingCase.CaseId,
            processingCase.Version,
            $"lot-plan:{processingCase.CaseId:N}:{hash}",
            processingCase.Scope.TenantId,
            processingCase.Scope.CompanyId,
            CorporateActionEvidenceKinds.LotPlanProposal,
            $"urn:meridian:corporate-action-lot-plan:{processingCase.CaseId:N}:{hash}",
            actor.Trim(),
            EvidenceHash: hash,
            Description: Describe(plan),
            Metadata: metadata);
        try
        {
            var result = await operations.AddEvidenceAsync(request, ct).ConfigureAwait(false);
            return new(processingCase.CaseId,
                result.Replayed ? CorporateActionLotPlanProposalResultDto.AlreadyAttached : CorporateActionLotPlanProposalResultDto.Attached,
                null, plan, hash);
        }
        catch (CorporateActionIdempotencyConflictException)
        {
            // The key embeds the plan hash, so a collision means this exact plan is already on the case.
            return new(processingCase.CaseId, CorporateActionLotPlanProposalResultDto.AlreadyAttached, null, plan, hash);
        }
    }

    /// <summary>Proposes plans for every case in a scope that can take one.</summary>
    public async Task<IReadOnlyList<CorporateActionLotPlanProposalResultDto>> ProposeForScopeAsync(
        string tenantId, string companyId, string actor, int take = 200, CancellationToken ct = default)
    {
        var results = new List<CorporateActionLotPlanProposalResultDto>();
        foreach (var state in ProposableStates)
        {
            var cases = await operations.ListCasesAsync(tenantId, companyId, securityId: null, state, take, ct).ConfigureAwait(false);
            foreach (var processingCase in cases)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await ProposeAsync(processingCase, actor, ct).ConfigureAwait(false));
            }
        }

        return results;
    }

    private static bool TryGetTerms(CorporateActionDto action, out string actionType, out decimal? ratio, out Guid? successorSecurityId)
    {
        actionType = action.EventType;
        successorSecurityId = null;
        ratio = null;
        switch (action.EventType)
        {
            case CorporateActionEventTypes.StockSplit:
            case CorporateActionEventTypes.ReverseStockSplit:
                ratio = action.SplitRatio;
                successorSecurityId = action.SecurityId;
                return true;
            case CorporateActionEventTypes.MergerAbsorption:
                ratio = action.ExchangeRatio;
                successorSecurityId = action.AcquirerSecurityId;
                return true;
            case CorporateActionEventTypes.SpinOff:
                ratio = action.DistributionRatio;
                successorSecurityId = action.NewSecurityId;
                return true;
            default:
                return false;
        }
    }

    private static CorporateActionLotPlanLineDto BuildLine(
        LedgerTaxLotRecord record, string actionType, decimal? ratio, Guid? successorSecurityId, DateOnly exDate)
    {
        var issues = new List<string>();
        OpenLotDto? lot = null;
        try
        {
            lot = record.ToOpenLot();
        }
        catch (Exception ex) when (ex is Meridian.Ledger.LedgerValidationException or InvalidOperationException)
        {
            issues.Add($"The lot cannot be projected canonically: {ex.Message}");
        }

        var basis = lot?.OpenFunctionalCostBasis ?? record.OpenQuantity * record.UnitCost;
        var currency = lot?.Acquisition.FunctionalCurrency ?? record.Currency;
        if (lot is not null && lot.Acquisition.QuantityBasis != LotQuantityBasis.Units)
            issues.Add("Only unit-quantity lots carry through splits, mergers and spin-offs.");
        if (lot is not null && lot.Acquisition.Direction != OpenLotDirection.Long)
            issues.Add("Only long lots are supported by canonical successor posting.");
        if (ratio is not > 0m)
            issues.Add("The action has no positive ratio in the Security Master.");
        if (successorSecurityId is null || successorSecurityId == Guid.Empty)
            issues.Add("The action names no successor security in the Security Master.");

        var suffix = $"{Abbreviation(actionType)}{exDate:yyyyMMdd}";
        decimal? Scaled() => ratio is > 0m ? record.OpenQuantity * ratio.Value : null;
        var successors = new List<CorporateActionLotPlanSuccessorDto>();
        switch (actionType)
        {
            case CorporateActionEventTypes.StockSplit:
            case CorporateActionEventTypes.ReverseStockSplit:
            case CorporateActionEventTypes.MergerAbsorption:
                var quantity = Scaled();
                if (quantity is { } whole && decimal.Truncate(whole) != whole)
                    issues.Add($"The ratio yields {whole} units; cash in lieu of fractional units is not supported by successor posting.");
                if (actionType == CorporateActionEventTypes.StockSplit && ratio is <= 1m)
                    issues.Add("A forward split needs a ratio above 1.");
                if (actionType == CorporateActionEventTypes.ReverseStockSplit && ratio is >= 1m)
                    issues.Add("A reverse split needs a ratio below 1.");
                successors.Add(new(successorSecurityId ?? Guid.Empty,
                    actionType == CorporateActionEventTypes.MergerAbsorption ? "Acquirer" : "Successor",
                    $"{record.LotId.Trim()}-{suffix}", quantity, 100m, basis));
                break;
            case CorporateActionEventTypes.SpinOff:
                issues.Add("The parent/child basis allocation needs reviewer input.");
                successors.Add(new(record.SecurityId, "Successor", $"{record.LotId.Trim()}-{suffix}", record.OpenQuantity, null, null));
                successors.Add(new(successorSecurityId ?? Guid.Empty, "Child", $"{record.LotId.Trim()}-{suffix}C", Scaled(), null, null));
                break;
        }

        return new CorporateActionLotPlanLineDto(
            record.TaxLotRecordId,
            record.LotId,
            record.Version,
            record.BookPositionId,
            record.OpenQuantity,
            basis,
            currency,
            successors,
            issues);
    }

    private static string Abbreviation(string actionType) => actionType switch
    {
        CorporateActionEventTypes.StockSplit => "SPL",
        CorporateActionEventTypes.ReverseStockSplit => "RSPL",
        CorporateActionEventTypes.MergerAbsorption => "MRG",
        CorporateActionEventTypes.SpinOff => "SPO",
        _ => "CA",
    };

    private static string Describe(CorporateActionLotPlanProposalDto plan)
    {
        var open = plan.Lines.Count(static line => line.Issues.Count > 0);
        return plan.Lines.Count == 0
            ? $"Generated {plan.ActionType} lot plan: no open lots held on {plan.HoldingsAsOf:yyyy-MM-dd}."
            : $"Generated {plan.ActionType} lot plan for {plan.Lines.Count} open lot(s); {open} need reviewer input. Not reviewed; nothing is drafted or posted.";
    }
}
