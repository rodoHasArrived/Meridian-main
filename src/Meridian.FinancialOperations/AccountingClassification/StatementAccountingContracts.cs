using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.FinancialOperations.AccountingClassification;

[JsonConverter(typeof(JsonStringEnumConverter<StatementAccountingAction>))]
public enum StatementAccountingAction
{
    EnrollFiles = 1, SaveRule, ApproveRule, RetireRule, Adjudicate, Reject, RequestExclusion, ApproveExclusion, Prepare, ConfirmSeparate
}

public sealed record StatementEventSelection(string EconomicId, string RevisionId, string Fingerprint)
{
    internal static StatementEventSelection Of(AcceptedFinancialTransaction source) =>
        new(source.EconomicId, source.RevisionId, Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.EconomicId,
            source.RevisionId,
            source.Institution,
            source.BatchId,
            source.RunId,
            source.Record.ProviderActivityCode,
            source.Record.Description,
            source.Record.ExternalTransactionId,
            source.Record.ObligationKey,
            source.Record.ReceiptAllocations,
            source.Record.ProjectedCashFlowId
        })));

    internal AcceptedFinancialTransaction Resolve(ClassificationPopulation population)
    {
        var retained = population.Current(EconomicId, RevisionId);
        if (Of(retained) != this)
            throw new InvalidOperationException("The source evidence changed. Refresh and review it.");
        return retained;
    }
}

/// <summary>Decisions identify exact retained revisions. Clients cannot submit trusted amounts, lines, actors or approval state.</summary>
public sealed record StatementAccountingCommand(
    CloseReadinessScopeDto Scope, Guid CommandId, int ExpectedVersion, StatementAccountingAction Action,
    string Rationale, string EvidenceId, Guid? RuleId = null, int? RuleRevision = null,
    AccountingRuleDefinition? Definition = null, DateOnly? RetireFrom = null,
    IReadOnlyList<StatementEventSelection>? Events = null, StatementTreatment? Treatment = null,
    StatementCarryTerms? ShortCarry = null, Guid? CounterpartyAccountId = null, string? CounterpartyEconomicId = null,
    Guid? RelatedJournalEntryId = null, string? PositionRunId = null,
    // Omitted when absent, so a command first sent before this field existed keeps its retry digest.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DuplicateFingerprint = null);

/// <summary>Lender terms are exact decimal strings. Currency, lot direction and posting identity come from the selected source.</summary>
public sealed record StatementCarryTerms(Guid TaxLotRecordId, string LotId, DateOnly AccrualStart, DateOnly AccrualEnd,
    string Quantity, string? ReferencePrice = null, string? AnnualRate = null, int? DaysPerYear = null, string? AmountPerUnit = null)
{
    internal ShortCarryInstruction Instruction(StatementTreatment treatment, string currency, string evidence)
    {
        static decimal Read(string? value) => decimal.TryParse(value, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var result) && result > 0
            ? result : throw new ArgumentException("Enter positive decimal lot terms.");
        var borrow = treatment == StatementTreatment.BorrowFee;
        if (TaxLotRecordId == Guid.Empty || string.IsNullOrWhiteSpace(LotId) || LotId.Length > 256 ||
            AccrualStart == default || AccrualEnd <= AccrualStart || (borrow && DaysPerYear is not (360 or 365)))
            throw new ArgumentException("Verify the lot, accrual interval and day count.");
        return new(TaxLotRecordId, LotId.Trim(), OpenLotDirection.Short,
            borrow ? ShortCarryKind.BorrowFee : ShortCarryKind.PaymentInLieu, AccrualStart, AccrualEnd, Read(Quantity),
            borrow ? Read(ReferencePrice) : null, borrow ? Read(AnnualRate) : null, borrow ? DaysPerYear : null,
            borrow ? null : Read(AmountPerUnit), currency, currency, evidence);
    }
}

public sealed record StatementAccountingSimulationRequest(CloseReadinessScopeDto Scope,
    AccountingRuleDefinition? Definition = null, Guid? RuleId = null, IReadOnlyList<StatementEventSelection>? Events = null);

public sealed record StatementAccountingRow(
    StatementEventSelection Event, string Institution, string RunId, Guid? BatchId, string? ExternalTransactionId,
    DateOnly Date, string? Currency, string Amount, string TransactionType, string? Description,
    string Symbol, Guid? SecurityId, ClassificationStatus Status, string Explanation, StatementTreatment? Treatment,
    Guid? RuleId, int? RuleRevision, Guid? JournalEntryId, string? JournalStatus, string? Reviewer, string? EvidenceId)
{
    /// <summary>At most <see cref="MaxDuplicates"/> matches. The count and fingerprint cover all of them.</summary>
    public IReadOnlyList<StatementDuplicate> Duplicates { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StatementTradeReview? Trade { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsTrade { get; init; }
    public bool CanExclude { get; init; }
    public int DuplicateCount { get; init; }
    public string? DuplicateFingerprint { get; init; }
    internal const int MaxDuplicates = 10;
}

/// <summary>Monetary amounts and share quantities are decimal strings. A fill can have separate fee journals.</summary>
public sealed record StatementTradeReview(string Quantity, string UnitPrice, string? Fees, DateOnly? SettlementDate,
    bool Sale, bool FromOrder, bool SelfAttested, string NetCash, string? ReliefMethod, string? PolicyRevision, string Basis, string? NetGain, string? ReportedNetGain,
    IReadOnlyList<StatementLotReview> Lots, IReadOnlyList<Guid> JournalIds, IReadOnlyList<Guid> BatchIds);

public sealed record StatementLotReview(Guid RecordId, string LotId, DateOnly Acquired, string Quantity, string Basis);

/// <summary>Activity from another import with the same amount, currency and date.</summary>
public sealed record StatementDuplicate(string EconomicId, string Institution, string RunId, Guid? BatchId,
    string? ExternalTransactionId, DateOnly Date, string? Description, ClassificationStatus Status);

public sealed record StatementAccountingAudit(
    Guid CommandId, DateTimeOffset At, string Actor, string Rationale, string EvidenceId, string Action,
    string? EconomicId, string? RevisionId, Guid? RuleId, int? RuleRevision, Guid? JournalEntryId);

public sealed record StatementAccountingWorkspace(
    CloseReadinessScopeDto Scope, int Version, string Period, bool Open, string Currency, string PolicyId, string PolicyVersion,
    bool IncludesLegacy, int UnenrolledFiles, IReadOnlyList<string> CoverageIssues,
    IReadOnlyList<AccountingRuleRevision> Rules, IReadOnlyList<StatementAccountingRow> Rows,
    IReadOnlyList<StatementAccountingAudit> Audit)
{
    public string? Actor { get; init; }
    public bool CanManage { get; init; }
    public bool CanApprove { get; init; }
}

public sealed record StatementAccountingPreviewLine(string AccountPath, string? AccountId, string Debit, string Credit)
{
    internal static string Amount(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);
    internal static StatementAccountingPreviewLine From(RecognitionLine line) =>
        new(line.AccountPath, line.FinancialAccountId, Amount(line.Debit), Amount(line.Credit));
}

public sealed record StatementAccountingPreview(string EconomicId, ClassificationStatus PriorStatus, ClassificationStatus Status,
    StatementTreatment? Treatment, string Explanation, bool Changed, IReadOnlyList<StatementAccountingPreviewLine> Lines);

public sealed record StatementAccountingSimulation(int Version, int Scanned, int Matches, int Changed, int Conflicts,
    int Proposable, string Currency, string Debits, string Credits, StatementRulePromotionDecision? Promotion,
    IReadOnlyList<StatementAccountingPreview> Rows);

public sealed record StatementAccountingResult(Guid CommandId, int Version,
    IReadOnlyList<StatementAccountingOutcome> Outcomes, bool Replayed = false);

public sealed record StatementAccountingOutcome(
    string EconomicId, Guid? JournalEntryId, string Status, string Message);
