namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// A generated, unreviewed plan for carrying the open canonical tax lots of one book through an
/// accepted split, reverse split, stock merger or spin-off. It is attached to the processing case
/// as <see cref="CorporateActionEvidenceKinds.LotPlanProposal"/> evidence for a reviewer to complete
/// into the reviewed successor instruction. It never drafts, approves or posts, and changes no lot.
/// </summary>
public sealed record CorporateActionLotPlanProposalDto(
    int SchemaVersion,
    Guid CaseId,
    Guid CorporateActionId,
    Guid SecurityId,
    Guid LedgerBookId,
    string ActionType,
    DateOnly ExDate,
    DateOnly HoldingsAsOf,
    decimal? Ratio,
    IReadOnlyList<CorporateActionLotPlanLineDto> Lines,
    IReadOnlyList<string> ReviewNotes)
{
    /// <summary>Current proposal schema version.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>Whether every line can be completed without further reviewer input.</summary>
    public bool IsComplete => Lines.Count > 0 && Lines.All(static line => line.Issues.Count == 0);
}

/// <summary>One open predecessor lot and its proposed successors.</summary>
public sealed record CorporateActionLotPlanLineDto(
    Guid PredecessorTaxLotRecordId,
    string PredecessorLotId,
    long PredecessorVersion,
    Guid BookPositionId,
    decimal OpenQuantity,
    decimal OpenFunctionalCostBasis,
    string FunctionalCurrency,
    IReadOnlyList<CorporateActionLotPlanSuccessorDto> Successors,
    IReadOnlyList<string> Issues);

/// <summary>
/// A proposed successor. Quantity or basis is null when it needs reviewer input, for example the
/// parent/child cost allocation of a spin-off.
/// </summary>
public sealed record CorporateActionLotPlanSuccessorDto(
    Guid SecurityId,
    string Role,
    string ProposedLotId,
    decimal? Quantity,
    decimal? BasisAllocationPercent,
    decimal? FunctionalCostBasis);

/// <summary>Outcome of proposing a lot plan for one case.</summary>
public sealed record CorporateActionLotPlanProposalResultDto(
    Guid CaseId,
    string Outcome,
    string? Reason,
    CorporateActionLotPlanProposalDto? Plan,
    string? PlanHashSha256)
{
    public const string Attached = "Attached";
    public const string AlreadyAttached = "AlreadyAttached";
    public const string NotApplicable = "NotApplicable";
}

/// <summary>Request to generate and attach a lot plan proposal to one processing case.</summary>
public sealed record ProposeCorporateActionLotPlanRequestDto(
    Guid CaseId,
    string TenantId,
    string CompanyId);
