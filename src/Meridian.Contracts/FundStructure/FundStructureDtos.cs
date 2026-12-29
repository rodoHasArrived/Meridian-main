using System.Text.Json.Serialization;

namespace Meridian.Contracts.FundStructure;

[JsonConverter(typeof(JsonStringEnumConverter<FundStructureNodeKindDto>))]
public enum FundStructureNodeKindDto
{
    Organization,
    Business,
    Client,
    Fund,
    Sleeve,
    Vehicle,
    InvestmentPortfolio,
    Entity,
    Account
}

[JsonConverter(typeof(JsonStringEnumConverter<BusinessKindDto>))]
public enum BusinessKindDto
{
    FinancialAdvisor,
    FundManager,
    Hybrid
}

[JsonConverter(typeof(JsonStringEnumConverter<ClientSegmentKind>))]
public enum ClientSegmentKind
{
    Unspecified,
    IndividualInvestor,
    FamilyOffice
}

[JsonConverter(typeof(JsonStringEnumConverter<LegalEntityTypeDto>))]
public enum LegalEntityTypeDto
{
    Fund,
    ManagementCompany,
    GeneralPartner,
    LimitedPartner,
    Vehicle,
    Custodian,
    Broker,
    Counterparty,
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter<LegalEntityFormDto>))]
public enum LegalEntityFormDto
{
    Unspecified,
    LimitedLiabilityCompany,
    SeriesLimitedLiabilityCompany,
    LimitedPartnership,
    GeneralPartnership,
    Corporation,
    StatutoryTrust,
    Trust,
    Foundation,
    SegregatedPortfolioCompany,
    ExemptedCompany,
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter<LegalEntityLifecycleStatusDto>))]
public enum LegalEntityLifecycleStatusDto
{
    Draft,
    Forming,
    Active,
    AmendmentPending,
    Restructuring,
    WindingDown,
    Dissolved,
    Merged
}

[JsonConverter(typeof(JsonStringEnumConverter<LegalEntityLifecycleEventKindDto>))]
public enum LegalEntityLifecycleEventKindDto
{
    Formation,
    LegalFormChange,
    NameChange,
    JurisdictionChange,
    Amendment,
    Restructure,
    SpvRollup,
    BeneficialOwnershipChange,
    Dissolution,
    Reactivation,
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountTypeDto>))]
public enum AccountTypeDto
{
    Brokerage,
    Custody,
    Bank,
    Margin,
    PrimeBroker,
    LedgerControl,
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountOperationalStatusDto>))]
public enum AccountOperationalStatusDto
{
    Active,
    Suspended,
    Closed
}

[JsonConverter(typeof(JsonStringEnumConverter<OwnershipRelationshipTypeDto>))]
public enum OwnershipRelationshipTypeDto
{
    Owns,
    Advises,
    Operates,
    ClearsFor,
    CustodiesFor,
    AllocatesTo
}

public sealed record FundStructureNodeDto(
    Guid NodeId,
    FundStructureNodeKindDto Kind,
    string Code,
    string Name,
    string? Description,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo);

public sealed record OrganizationSummaryDto(
    Guid OrganizationId,
    string Code,
    string Name,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    IReadOnlyList<Guid> BusinessIds,
    string? Description = null);

public sealed record BusinessSummaryDto(
    Guid BusinessId,
    Guid OrganizationId,
    BusinessKindDto BusinessKind,
    string Code,
    string Name,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    IReadOnlyList<Guid> ClientIds,
    IReadOnlyList<Guid> FundIds,
    IReadOnlyList<Guid> InvestmentPortfolioIds,
    string? Description = null);

public sealed record ClientSummaryDto(
    Guid ClientId,
    Guid BusinessId,
    string Code,
    string Name,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    IReadOnlyList<Guid> InvestmentPortfolioIds,
    string? Description = null,
    ClientSegmentKind ClientSegmentKind = ClientSegmentKind.Unspecified);

public sealed record FundSummaryDto(
    Guid FundId,
    Guid? BusinessId,
    string Code,
    string Name,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    IReadOnlyList<Guid> SleeveIds,
    IReadOnlyList<Guid> VehicleIds,
    IReadOnlyList<Guid> EntityIds,
    IReadOnlyList<Guid> InvestmentPortfolioIds,
    IReadOnlyList<Guid> AccountIds,
    string? Description = null);

public sealed record SleeveSummaryDto(
    Guid SleeveId,
    Guid FundId,
    string Code,
    string Name,
    string? Mandate,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    IReadOnlyList<Guid> StrategyIds,
    IReadOnlyList<Guid> InvestmentPortfolioIds,
    IReadOnlyList<Guid> AccountIds);

public sealed record VehicleSummaryDto(
    Guid VehicleId,
    Guid FundId,
    Guid LegalEntityId,
    string Code,
    string Name,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    IReadOnlyList<Guid> InvestmentPortfolioIds,
    IReadOnlyList<Guid> AccountIds,
    string? Description = null);

public sealed record LegalEntitySummaryDto(
    Guid EntityId,
    LegalEntityTypeDto EntityType,
    string Code,
    string Name,
    string Jurisdiction,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    string? Description = null,
    LegalEntityFormDto LegalForm = LegalEntityFormDto.Unspecified,
    LegalEntityLifecycleStatusDto LifecycleStatus = LegalEntityLifecycleStatusDto.Active,
    string? RegistrationNumber = null,
    IReadOnlyList<BeneficialOwnerSummaryDto>? BeneficialOwners = null,
    IReadOnlyList<LegalEntityLifecycleEventDto>? LifecycleEvents = null);

public sealed record BeneficialOwnerSummaryDto(
    string OwnerName,
    decimal? OwnershipPercent = null,
    string? OwnerIdentifier = null,
    bool IsControlPerson = false,
    DateTimeOffset? EffectiveFrom = null,
    DateTimeOffset? EffectiveTo = null,
    string? Notes = null);

public sealed record LegalEntityLifecycleEventDto(
    Guid EventId,
    LegalEntityLifecycleEventKindDto EventKind,
    DateTimeOffset OccurredAt,
    string RecordedBy,
    string Summary,
    string? EvidenceReference = null,
    DateTimeOffset? EffectiveFrom = null,
    DateTimeOffset? EffectiveTo = null);

public sealed record InvestmentPortfolioSummaryDto(
    Guid InvestmentPortfolioId,
    Guid BusinessId,
    string Code,
    string Name,
    string BaseCurrency,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    Guid? ClientId,
    Guid? FundId,
    Guid? SleeveId,
    Guid? VehicleId,
    Guid? EntityId,
    IReadOnlyList<Guid> AccountIds,
    string? Description = null,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

public sealed record AccountSummaryDto(
    Guid AccountId,
    AccountTypeDto AccountType,
    Guid? EntityId,
    Guid? FundId,
    Guid? SleeveId,
    Guid? VehicleId,
    string AccountCode,
    string DisplayName,
    string BaseCurrency,
    string? Institution,
    bool IsActive,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    string? PortfolioId,
    string? LedgerReference,
    string? StrategyId,
    string? RunId,
    AccountOperationalStatusDto OperationalStatus = AccountOperationalStatusDto.Active,
    CustodianAccountDetailsDto? CustodianDetails = null,
    BankAccountDetailsDto? BankDetails = null,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

public sealed record FundStructureSharedDataAccessDto(
    SecurityMasterAccessSummaryDto SecurityMaster,
    HistoricalPriceAccessSummaryDto HistoricalPrices,
    BackfillAccessSummaryDto Backfill);

public sealed record SecurityMasterAccessSummaryDto(
    bool IsAvailable,
    string AvailabilityDescription,
    bool InstrumentDefinitionsAccessible,
    bool EconomicDefinitionsAccessible,
    bool TradingParametersAccessible);

public sealed record HistoricalPriceAccessSummaryDto(
    bool IsAvailable,
    bool HasStoredData,
    int AvailableSymbolCount,
    IReadOnlyList<string> SampleSymbols,
    string AvailabilityDescription);

public sealed record BackfillAccessSummaryDto(
    bool IsAvailable,
    bool IsActive,
    int ProviderCount,
    string? LastProvider,
    DateOnly? LastFrom,
    DateOnly? LastTo,
    DateTimeOffset? LastCompletedUtc,
    bool? LastRunSucceeded,
    int SymbolCheckpointCount,
    int SymbolBarCountCount,
    string AvailabilityDescription);

public sealed record OwnershipLinkDto(
    Guid OwnershipLinkId,
    Guid ParentNodeId,
    Guid ChildNodeId,
    OwnershipRelationshipTypeDto RelationshipType,
    decimal? OwnershipPercent,
    bool IsPrimary,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    string? Notes);

public sealed record OwnershipGraphValidationIssueDto(
    string Code,
    string Message,
    Guid? OwnershipLinkId = null,
    Guid? NodeId = null);

public sealed record OwnershipGraphValidationResultDto(
    bool IsValid,
    DateTimeOffset AsOf,
    IReadOnlyList<OwnershipGraphValidationIssueDto> Issues);

public sealed record FundStructureAssignmentDto(
    Guid AssignmentId,
    Guid NodeId,
    string AssignmentType,
    string AssignmentReference,
    DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo,
    bool IsPrimary);

public sealed record OrganizationStructureGraphDto(
    IReadOnlyList<OrganizationSummaryDto> Organizations,
    IReadOnlyList<BusinessSummaryDto> Businesses,
    IReadOnlyList<ClientSummaryDto> Clients,
    IReadOnlyList<FundSummaryDto> Funds,
    IReadOnlyList<SleeveSummaryDto> Sleeves,
    IReadOnlyList<VehicleSummaryDto> Vehicles,
    IReadOnlyList<LegalEntitySummaryDto> Entities,
    IReadOnlyList<InvestmentPortfolioSummaryDto> InvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> Accounts,
    IReadOnlyList<FundStructureNodeDto> Nodes,
    IReadOnlyList<OwnershipLinkDto> OwnershipLinks,
    IReadOnlyList<FundStructureAssignmentDto> Assignments,
    FundStructureSharedDataAccessDto? SharedDataAccess = null)
{
    /// <summary>
    /// Accounts this read may see that belong to no organization, fund, entity or portfolio, and so
    /// appear nowhere in <see cref="Accounts"/>. Empty for a filtered read. Kept out of the payload:
    /// readers that need it state why each account is outside their view.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<AccountSummaryDto> UnlinkedAccounts { get; init; } = [];
}

public sealed record AdvisoryClientViewDto(
    ClientSummaryDto Client,
    IReadOnlyList<InvestmentPortfolioSummaryDto> InvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> Accounts);

public sealed record AdvisoryStructureViewDto(
    OrganizationSummaryDto Organization,
    BusinessSummaryDto Business,
    IReadOnlyList<AdvisoryClientViewDto> Clients,
    IReadOnlyList<InvestmentPortfolioSummaryDto> UnassignedInvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> UnassignedAccounts,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

public sealed record FundSleeveOperatingViewDto(
    SleeveSummaryDto Sleeve,
    IReadOnlyList<InvestmentPortfolioSummaryDto> InvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> Accounts);

public sealed record VehicleOperatingViewDto(
    VehicleSummaryDto Vehicle,
    LegalEntitySummaryDto? LegalEntity,
    IReadOnlyList<InvestmentPortfolioSummaryDto> InvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> Accounts);

public sealed record FundOperatingSliceDto(
    FundSummaryDto Fund,
    IReadOnlyList<InvestmentPortfolioSummaryDto> InvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> Accounts,
    IReadOnlyList<FundSleeveOperatingViewDto> Sleeves,
    IReadOnlyList<VehicleOperatingViewDto> Vehicles);

public sealed record FundOperatingViewDto(
    OrganizationSummaryDto Organization,
    BusinessSummaryDto Business,
    IReadOnlyList<FundOperatingSliceDto> Funds,
    IReadOnlyList<InvestmentPortfolioSummaryDto> UnassignedInvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> UnassignedAccounts,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

public sealed record LedgerGroupSummaryDto(
    LedgerGroupId LedgerGroupId,
    string DisplayName,
    IReadOnlyList<Guid> AccountIds,
    IReadOnlyList<Guid> InvestmentPortfolioIds,
    IReadOnlyList<Guid> ClientIds,
    IReadOnlyList<Guid> FundIds,
    IReadOnlyList<Guid> SleeveIds,
    IReadOnlyList<Guid> VehicleIds,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

[JsonConverter(typeof(JsonStringEnumConverter<LedgerMappingSourceDto>))]
public enum LedgerMappingSourceDto
{
    AccountAssignment,
    InvestmentPortfolioAssignment,
    SleeveAssignment,
    VehicleAssignment,
    FundAssignment,
    EntityAssignment,
    AccountLedgerReference,
    Unassigned
}

public sealed record LedgerMappingResolutionDto(
    LedgerGroupId LedgerGroupId,
    LedgerMappingSourceDto Source,
    Guid? SourceNodeId,
    FundStructureNodeKindDto? SourceNodeKind,
    string? SourceReference,
    bool RequiresUserMapping,
    IReadOnlyList<string> IssueCodes);

public sealed record LedgerMappingAccountDto(
    Guid AccountId,
    string AccountCode,
    string DisplayName,
    AccountTypeDto AccountType,
    AccountOperationalStatusDto OperationalStatus,
    string BaseCurrency,
    string? Institution,
    Guid? FundId,
    Guid? SleeveId,
    Guid? VehicleId,
    Guid? EntityId,
    string? PortfolioId,
    string? LedgerReference,
    LedgerMappingResolutionDto Mapping,
    string RecommendedAction);

public sealed record LedgerMappingWorkbenchDto(
    DateTimeOffset AsOf,
    OrganizationSummaryDto? Organization,
    BusinessSummaryDto? Business,
    int AccountCount,
    int MappedAccountCount,
    int UnmappedAccountCount,
    IReadOnlyList<LedgerGroupSummaryDto> LedgerGroups,
    IReadOnlyList<LedgerMappingAccountDto> Accounts,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

public sealed record LedgerMappingAssignmentRequestDto(
    Guid AccountId,
    string LedgerGroupId,
    string RequestedBy,
    string Rationale,
    DateTimeOffset? EffectiveFrom = null,
    string? CorrelationId = null,
    Guid? AssignmentId = null);

public sealed record LedgerMappingAssignmentAuditEventDto(
    Guid AuditId,
    string EventType,
    DateTimeOffset OccurredAtUtc,
    string Actor,
    string Rationale,
    string CorrelationId,
    Guid AccountId,
    string AccountCode,
    string? FromLedgerGroupId,
    string ToLedgerGroupId,
    Guid AssignmentId);

public sealed record LedgerMappingAssignmentResultDto(
    FundStructureAssignmentDto Assignment,
    LedgerMappingAccountDto Account,
    LedgerMappingAssignmentAuditEventDto AuditEvent,
    LedgerMappingWorkbenchDto Workbench);

public sealed record AccountingStructureViewDto(
    OrganizationSummaryDto? Organization,
    BusinessSummaryDto? Business,
    IReadOnlyList<InvestmentPortfolioSummaryDto> InvestmentPortfolios,
    IReadOnlyList<AccountSummaryDto> Accounts,
    IReadOnlyList<LedgerGroupSummaryDto> LedgerGroups,
    FundStructureSharedDataAccessDto? SharedDataAccess = null,
    IReadOnlyList<FundStructureAssignmentDto>? Assignments = null);

public sealed record FundStructureGraphDto(
    IReadOnlyList<FundStructureNodeDto> Nodes,
    IReadOnlyList<OwnershipLinkDto> OwnershipLinks,
    IReadOnlyList<FundStructureAssignmentDto> Assignments);

[JsonConverter(typeof(JsonStringEnumConverter<GovernanceCashFlowScopeKindDto>))]
public enum GovernanceCashFlowScopeKindDto
{
    Organization,
    Business,
    Client,
    Fund,
    Sleeve,
    Vehicle,
    InvestmentPortfolio,
    Account,
    LedgerGroup
}

public sealed record GovernanceCashFlowScopeDto(
    GovernanceCashFlowScopeKindDto ScopeKind,
    string DisplayName,
    Guid? OrganizationId,
    Guid? BusinessId,
    Guid? ClientId,
    Guid? FundId,
    Guid? SleeveId,
    Guid? VehicleId,
    Guid? InvestmentPortfolioId,
    Guid? AccountId,
    LedgerGroupId? LedgerGroupId,
    IReadOnlyList<Guid> AccountIds,
    IReadOnlyList<Guid> InvestmentPortfolioIds);

public sealed record GovernanceCashFlowAccountViewDto(
    Guid AccountId,
    string AccountCode,
    string DisplayName,
    string BaseCurrency,
    string? LedgerReference,
    decimal? CurrentCashBalance,
    decimal RealizedNetFlow,
    decimal ProjectedNetFlow,
    int RealizedEntryCount,
    int ProjectedEntryCount,
    DateOnly? LatestSnapshotDate,
    bool UsedTrendFallback,
    int SecurityProjectedEntryCount = 0,
    bool UsedSecurityMasterRules = false,
    FundStructureSharedDataAccessDto? SharedDataAccess = null);

public sealed record GovernanceCashFlowEntryDto(
    DateTimeOffset EventDate,
    decimal Amount,
    string Currency,
    string EventKind,
    string SourceKind,
    Guid AccountId,
    string AccountDisplayName,
    string? LedgerReference,
    string? Description,
    bool IsProjected,
    Guid? SecurityId = null,
    string? SecurityDisplayName = null,
    string? SecurityTypeName = null);

public sealed record GovernanceCashFlowBucketDto(
    int BucketIndex,
    DateTimeOffset BucketStart,
    DateTimeOffset BucketEnd,
    decimal ProjectedInflows,
    decimal ProjectedOutflows,
    decimal NetFlow,
    string Currency,
    int EventCount);

public sealed record GovernanceCashFlowLadderDto(
    DateTimeOffset AsOf,
    DateTimeOffset WindowEnd,
    string Currency,
    int BucketDays,
    decimal TotalProjectedInflows,
    decimal TotalProjectedOutflows,
    decimal NetPosition,
    IReadOnlyList<GovernanceCashFlowBucketDto> Buckets);

public sealed record GovernanceCashFlowVarianceBucketDto(
    int BucketIndex,
    DateTimeOffset RealizedBucketStart,
    DateTimeOffset RealizedBucketEnd,
    DateTimeOffset ProjectedBucketStart,
    DateTimeOffset ProjectedBucketEnd,
    decimal RealizedInflows,
    decimal RealizedOutflows,
    decimal RealizedNetFlow,
    decimal ProjectedInflows,
    decimal ProjectedOutflows,
    decimal ProjectedNetFlow,
    decimal VarianceAmount,
    int RealizedEventCount,
    int ProjectedEventCount,
    string Currency);

public sealed record GovernanceCashFlowVarianceSummaryDto(
    decimal RealizedInflows,
    decimal RealizedOutflows,
    decimal RealizedNetFlow,
    decimal ProjectedInflows,
    decimal ProjectedOutflows,
    decimal ProjectedNetFlow,
    decimal VarianceAmount,
    string ComparisonBasis);

public sealed record GovernanceCashFlowViewDto(
    GovernanceCashFlowScopeDto Scope,
    DateTimeOffset AsOf,
    DateTimeOffset HistoricalWindowStart,
    DateTimeOffset ProjectionWindowEnd,
    string Currency,
    int HistoricalDays,
    int ForecastDays,
    int BucketDays,
    int AccountCount,
    decimal? CurrentCashBalance,
    decimal? ProjectedClosingCashBalance,
    IReadOnlyList<GovernanceCashFlowAccountViewDto> Accounts,
    IReadOnlyList<GovernanceCashFlowEntryDto> RealizedEntries,
    IReadOnlyList<GovernanceCashFlowEntryDto> ProjectedEntries,
    GovernanceCashFlowLadderDto RealizedLadder,
    GovernanceCashFlowLadderDto ProjectedLadder,
    GovernanceCashFlowVarianceSummaryDto VarianceSummary,
    IReadOnlyList<GovernanceCashFlowVarianceBucketDto> VarianceBuckets,
    FundStructureSharedDataAccessDto? SharedDataAccess = null,
    int SecurityProjectedEntryCount = 0);

public sealed record PositionReconciliationBreakDto(
    Guid BreakId,
    Guid AccountId,
    DateOnly AsOfDate,
    string Symbol,
    decimal ExpectedQuantity,
    decimal ActualQuantity,
    decimal QuantityVariance,
    string Reason);

public sealed record CashReconciliationBreakDto(
    Guid BreakId,
    Guid AccountId,
    DateOnly AsOfDate,
    string Currency,
    decimal ExpectedBalance,
    decimal ActualBalance,
    decimal BalanceVariance,
    string Reason);

public sealed record AccountReconciliationBreakDto(
    PositionReconciliationBreakDto? PositionBreak = null,
    CashReconciliationBreakDto? CashBreak = null);
