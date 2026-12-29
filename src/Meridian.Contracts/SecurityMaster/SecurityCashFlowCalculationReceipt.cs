using Meridian.Contracts.FixedIncome;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// A portable calculation receipt. Callers retain this record alongside their governed evidence;
/// its digest detects accidental changes and is not an authentication or authorization signature.
/// Replay never reloads current security terms, source assignments or market curves.
/// </summary>
public sealed record SecurityCashFlowCalculationReceipt(
    string ModelVersion,
    SecurityDetailDto Security,
    SecurityCashFlowSourceDto Source,
    StructuredCashFlowScenario Scenario,
    BondCalculationContext Context,
    IReadOnlyList<SecurityForwardCurve> ForwardCurves,
    StructuredCashFlowProjectionDto Projection,
    string ContentSha256)
{
    /// <summary>
    /// Recorded factor observations the calculation applied over the terms' factor schedule, as known
    /// at the calculation's knowledge time (review Priority 5, B1). Replay applies these, never the live
    /// store. Omitted when none applied, so receipts without observations keep their bytes and digest.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StructuredFactorScheduleEntry>? FactorObservations { get; init; }
}

/// <summary>Immutable content-addressed retained calculation evidence.</summary>
public interface ISecurityCashFlowReceiptStore
{
    Task RetainAsync(SecurityCashFlowCalculationReceipt receipt, CancellationToken ct = default);
    Task<SecurityCashFlowCalculationReceipt?> GetAsync(string contentSha256, CancellationToken ct = default);

    /// <summary>
    /// Receipts calculated from one version of a security, among the newest <paramref name="maxScanned"/>
    /// retained. Null when this store cannot be searched.
    /// </summary>
    Task<SecurityCashFlowReceiptSearch?> FindBySecurityVersionAsync(
        Guid securityId, long version, int maxScanned, CancellationToken ct = default)
        => Task.FromResult<SecurityCashFlowReceiptSearch?>(null);
}

/// <summary>The matches of a bounded search over retained calculation receipts.</summary>
/// <param name="Complete">False when older receipts were not read, or a receipt could not be verified.</param>
public sealed record SecurityCashFlowReceiptSearch(IReadOnlyList<SecurityCashFlowReceiptMatch> Matches, bool Complete);

/// <summary>One retained calculation, identified by its content digest.</summary>
public sealed record SecurityCashFlowReceiptMatch(string ContentSha256, string ModelVersion, DateTimeOffset AsOf);
