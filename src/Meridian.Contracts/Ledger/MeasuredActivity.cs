namespace Meridian.Contracts.Ledger;

/// <summary>One source observation. Economic amounts are magnitudes. Source cash is inflow-positive.</summary>
public sealed record ActivityComponent(
    string ComponentId, decimal? Amount, string? Currency, string SourceField,
    string? SourceTransactionId, int SourceRevision);

/// <summary>Read-only proposal. Line ids reference the component id or the observed cash field.</summary>
public sealed record ActivityJournalPreview(
    string Classification, string RuleId, ActivityComponent Cash, IReadOnlyList<ActivityComponent> Components,
    decimal? RemainingCashDifference, string? ReviewReason, IReadOnlyList<GeneratedPostingLineDto> JournalLines);
