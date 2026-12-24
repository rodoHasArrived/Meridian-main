using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.EntityMaster;

/// <summary>
/// ADR-033 counterparty concentration: the fund's credit exposure to one counterparty group, the
/// ultimate parent of each linked counterparty as of the valuation date, in one currency.
/// </summary>
/// <param name="UltimateParentEntityId">The top of the counterparty hierarchy as of the date; the counterparty itself when it has no parent.</param>
/// <param name="LegalName">The ultimate parent's legal name.</param>
/// <param name="Currency">The exposure snapshots' currency; groups are never summed across currencies.</param>
/// <param name="CreditExposure">Sum of each netting set's exposure to the counterparty (<see cref="CounterpartyConcentrationRules.CreditExposure"/>).</param>
/// <param name="CounterpartyEntityIds">The linked counterparties in the group, in id order.</param>
/// <param name="MasterAgreementIds">The master agreements contributing, in id order.</param>
/// <param name="NettingSetIds">The netting sets contributing, in id order.</param>
public sealed record CounterpartyConcentrationGroupDto(
    Guid UltimateParentEntityId,
    string LegalName,
    string Currency,
    decimal CreditExposure,
    IReadOnlyList<Guid> CounterpartyEntityIds,
    IReadOnlyList<Guid> MasterAgreementIds,
    IReadOnlyList<Guid> NettingSetIds);

/// <summary>Exposure under master agreements with no counterparty entity link, in one currency. Reported, never dropped.</summary>
public sealed record CounterpartyUnlinkedExposureDto(
    string Currency,
    decimal CreditExposure,
    IReadOnlyList<Guid> MasterAgreementIds,
    IReadOnlyList<Guid> NettingSetIds);

/// <summary>
/// Counterparty concentration as of a date, read from the latest exposure snapshot of each netting set for
/// that date. A netting set with no snapshot for the date is listed as not valued, and one whose snapshot is
/// incomplete is listed and left out of every total, so no group overstates what was valued.
/// </summary>
public sealed record CounterpartyConcentrationReport(
    DateOnly AsOf,
    IReadOnlyList<CounterpartyConcentrationGroupDto> Groups,
    IReadOnlyList<CounterpartyUnlinkedExposureDto> Unlinked,
    IReadOnlyList<Guid> NotValuedNettingSetIds,
    IReadOnlyList<Guid> IncompleteNettingSetIds);

/// <summary>Pure rules for counterparty concentration.</summary>
public static class CounterpartyConcentrationRules
{
    /// <summary>
    /// The fund's credit exposure to the counterparty under one snapshot: the positive net mark when close-out
    /// netting applies, otherwise the gross positive marks. Never negative.
    /// </summary>
    public static decimal CreditExposure(OtcExposureSnapshotDto snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.NettingBasis == OtcNettingBasis.CloseOutNet
            ? Math.Max(snapshot.NetExposure, 0m)
            : Math.Max(snapshot.GrossPositive, 0m);
    }
}
