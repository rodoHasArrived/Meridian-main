namespace Meridian.Ledger;

/// <summary>
/// Optional audit metadata attached to a journal entry.
/// This makes ledger postings easier to correlate back to fills, orders, symbols,
/// strategy runs, replay activity, and financial accounts during portfolio analysis and backtesting.
/// </summary>
public sealed record JournalEntryMetadata(
    string? ActivityType = null,
    string? Symbol = null,
    Guid? SecurityId = null,
    Guid? OrderId = null,
    Guid? FillId = null,
    string? ProjectId = null,
    string? LedgerBook = null,
    LedgerViewKind? LedgerView = null,
    string? ScenarioId = null,
    string? StrategyId = null,
    string? FinancialAccountId = null,
    string? CounterpartyAccountId = null,
    string? Institution = null,
    DateOnly? EffectiveDate = null,
    string? IdempotencyKey = null,
    string? FundEventId = null,
    string? FundEventType = null,
    string? CapitalAccountId = null,
    string? InvestorId = null,
    string? PaymentIntentId = null,
    string? SettlementReference = null,
    IReadOnlyDictionary<string, string>? Tags = null,
    IReadOnlyList<JournalEvidenceReference>? EvidenceReferences = null)
{
    /// <summary>Immutable native preparer decision; never ordinary approval or independent review.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Meridian.Contracts.AssetOperations.AssetAccountingPreparerAttestationDto? PreparerAttestation { get; init; }

    /// <summary>
    /// Versioned per-line record of which measured economic component each line posts. Absent on
    /// journals that have no component lines and on every journal posted before the field existed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JournalEconomicComponentLineage? EconomicComponentLineage { get; init; }

    public IReadOnlyList<JournalEvidenceReference> EvidenceReferences { get; init; } =
        EvidenceReferences ?? [];

    /// <summary>
    /// Returns a normalized copy suitable for durable comparisons and filters.
    /// </summary>
    public JournalEntryMetadata Normalize()
    {
        IReadOnlyDictionary<string, string>? tags = null;
        if (Tags is not null && Tags.Count > 0)
        {
            tags = new Dictionary<string, string>(
                Tags.ToDictionary(
                    pair => pair.Key.Trim(),
                    pair => pair.Value.Trim(),
                    StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        }

        return this with
        {
            ActivityType = string.IsNullOrWhiteSpace(ActivityType) ? null : ActivityType.Trim(),
            Symbol = string.IsNullOrWhiteSpace(Symbol) ? null : Symbol.Trim().ToUpperInvariant(),
            ProjectId = string.IsNullOrWhiteSpace(ProjectId) ? null : ProjectId.Trim(),
            LedgerBook = string.IsNullOrWhiteSpace(LedgerBook) ? null : LedgerBook.Trim(),
            ScenarioId = string.IsNullOrWhiteSpace(ScenarioId) ? null : ScenarioId.Trim(),
            StrategyId = string.IsNullOrWhiteSpace(StrategyId) ? null : StrategyId.Trim(),
            FinancialAccountId = string.IsNullOrWhiteSpace(FinancialAccountId) ? null : FinancialAccountId.Trim(),
            CounterpartyAccountId = string.IsNullOrWhiteSpace(CounterpartyAccountId) ? null : CounterpartyAccountId.Trim(),
            Institution = string.IsNullOrWhiteSpace(Institution) ? null : Institution.Trim(),
            IdempotencyKey = string.IsNullOrWhiteSpace(IdempotencyKey) ? null : IdempotencyKey.Trim(),
            FundEventId = string.IsNullOrWhiteSpace(FundEventId) ? null : FundEventId.Trim(),
            FundEventType = string.IsNullOrWhiteSpace(FundEventType) ? null : FundEventType.Trim(),
            CapitalAccountId = string.IsNullOrWhiteSpace(CapitalAccountId) ? null : CapitalAccountId.Trim(),
            InvestorId = string.IsNullOrWhiteSpace(InvestorId) ? null : InvestorId.Trim(),
            PaymentIntentId = string.IsNullOrWhiteSpace(PaymentIntentId) ? null : PaymentIntentId.Trim(),
            SettlementReference = string.IsNullOrWhiteSpace(SettlementReference) ? null : SettlementReference.Trim(),
            Tags = tags is null
                ? null
                : ReadOnlyCollectionHelpers.FreezeDictionary(tags, StringComparer.OrdinalIgnoreCase),
            EvidenceReferences = ReadOnlyCollectionHelpers.FreezeList(
                EvidenceReferences.Select(static item => item.Normalize())),
        };
    }
}
