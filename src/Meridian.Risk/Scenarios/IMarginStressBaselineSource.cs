using Meridian.Contracts.Workstation;

namespace Meridian.Risk.Scenarios;

/// <summary>A retained brokerage account snapshot and every evidence owner it was read from.</summary>
public sealed record MarginStressSourceAccount(MarginControlAccountDto Account, IReadOnlyList<MarginStressRunOwner> Owners);

/// <summary>
/// Supplies the latest retained brokerage account snapshots a caller may see. The host adapts the
/// Margin Control Center read so stress runs and the margin screen use one baseline.
/// </summary>
public interface IMarginStressBaselineSource
{
    /// <param name="isVisible">Evidence-owner filter; null means every retained account (trusted callers only).</param>
    Task<IReadOnlyList<MarginStressSourceAccount>> ReadAccountsAsync(
        Func<MarginStressRunOwner, bool>? isVisible,
        CancellationToken ct = default);
}
