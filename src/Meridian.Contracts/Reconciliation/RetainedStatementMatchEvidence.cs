namespace Meridian.Contracts.Reconciliation;

/// <summary>The exact tolerance policy used by the run, effective for the recorded statement date.</summary>
public sealed record ExecutedStatementTolerancePolicy(string ProfileId, int Version, DateOnly EffectiveDate, string ComparisonPolicyFingerprint)
{
    /// <summary>Absent on historical artifacts that predate explicit aggregate evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StatementVarianceDecision? Aggregate { get; init; }
}

public sealed record StatementVarianceScope(
    string ImportId, string FundAccountId, string ExternalAccountId, DateOnly PeriodEnd,
    string? FundProfileId = null, Guid? LedgerBookId = null, Guid? AccountingPeriodId = null, DateOnly? AccountingAsOf = null);

/// <summary>Differences outside the comparison currency are counted and never added to the amount.</summary>
public sealed record StatementVarianceInputs(
    string ProfileId, int ProfileVersion, decimal? Limit, string? Currency,
    int Count, decimal ComparableAmount, int NonComparableCount);

public enum StatementVarianceOutcome { Blocked, NoLimit, WithinLimit, RequiresReview }

public sealed record StatementVarianceDecision(
    string PolicyId, int Version, StatementVarianceScope? Scope, StatementVarianceInputs? Inputs,
    StatementVarianceOutcome Outcome, string Reason, string? BreakCode);

/// <summary>One source or ledger record's signed contribution in the units supplied to the matcher.</summary>
/// <param name="Instrument">The instrument identifier the record itself states.</param>
public sealed record StatementMatchAllocation(
    string RecordId,
    string EvidenceReference,
    string? Instrument,
    DateOnly? RecordDate,
    DateOnly? SettlementDate,
    string? Quantity,
    string? Amount,
    string? Currency,
    string? UnitPrice = null,
    string? TransactionType = null,
    string? ExternalTransactionId = null)
{
    /// <summary>Exact native cash operand supplied by the authorized ledger projection; absent on legacy artifacts.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StatementLedgerOperand? LedgerOperand { get; init; }

    /// <summary>How the amount was converted; null when the record was already in the comparison currency.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StatementFxConversion? FxConversion { get; init; }

    /// <summary>
    /// The shared label the instrument was compared under, when the Security Master resolved
    /// <see cref="Instrument"/> to a security the other side names differently. Null when it was
    /// compared as stated.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ComparedAs { get; init; }
}

/// <summary>Native ledger contribution before any comparison FX. This is group membership, not a per-fill allocation.</summary>
public sealed record StatementLedgerOperand(Guid BookId, Guid PeriodId, Guid AccountId, Guid JournalId,
    IReadOnlyList<Guid> CashLineIds, string NativeCurrency, string NativeAmount);

/// <summary>
/// The conversion behind an allocation amount: <paramref name="SourceAmount"/> times <paramref name="Rate"/>,
/// rounded half-to-even to six decimals. <paramref name="RateDate"/> is the date of the quote used, and
/// <paramref name="Source"/> names the rate table and its content revision. Date, method and source are null
/// when the rate provider cannot state them.
/// </summary>
public sealed record StatementFxConversion(
    string FromCurrency,
    string ToCurrency,
    string SourceAmount,
    string Rate,
    DateOnly? RateDate,
    string? Method,
    string? Source);

/// <summary>Exact comparison in one unit. Numeric values are invariant decimal text throughout the read contract.</summary>
public sealed record StatementMatchResidual(
    string Measure,
    string Unit,
    string SourceTotal,
    string LedgerTotal,
    string Residual,
    string? Tolerance);

/// <summary>A single result from the matcher, with its rule basis and the records it actually evaluated.</summary>
public sealed record RetainedStatementMatchEvidence(
    string Tier,
    string Explanation,
    string? Confidence,
    string? AmountMeasure,
    IReadOnlyList<string> RuleIds,
    IReadOnlyList<StatementMatchAllocation> SourceAllocations,
    IReadOnlyList<StatementMatchAllocation> LedgerAllocations,
    IReadOnlyList<StatementMatchResidual> Residuals)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BankActivityMatchEvidence? BankActivity { get; init; }

    /// <summary>
    /// Why the stated market value took no part in this comparison, so the result rests on quantity
    /// alone. Null when nothing was skipped, and on evidence retained before this was recorded.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MarketValueNotCompared { get; init; }
}

/// <summary>Case evidence from the immutable match artifact of the originating run.</summary>
public sealed record RetainedStatementCaseEvidence(
    string RunId,
    string MatchArtifactSha256,
    ExecutedStatementTolerancePolicy TolerancePolicy,
    RetainedStatementMatchEvidence Match);
