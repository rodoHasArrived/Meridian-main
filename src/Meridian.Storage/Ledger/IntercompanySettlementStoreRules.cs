using System.Text.Json;
using Meridian.Contracts.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>Append-only checks shared by the file and PostgreSQL intercompany settlement stores (ADR-039).</summary>
public static class IntercompanySettlementStoreRules
{
    private const string Changed = "The settlement record changed since it was read. Reload it and act on the current version.";

    /// <summary>
    /// True for an identical replay of a retained version. Otherwise <paramref name="next"/> must append exactly one step to
    /// the current version, keep the instruction's pinned terms and history, and, for a new instruction, leave the
    /// profile's active instructions, other than those already reflected in its confirmation, within the confirmed amount.
    /// </summary>
    public static bool CheckInstruction(IReadOnlyList<IntercompanySettlementInstructionDto> versions,
        IReadOnlyList<IntercompanySettlementInstructionDto> profileLatest, IntercompanySettlementInstructionDto next, long expectedVersion,
        IReadOnlyCollection<Guid>? reflectedInstructionIds = null)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.Version != expectedVersion + 1)
            throw new InvalidOperationException("A settlement version must directly follow the expected version.");
        if (versions.FirstOrDefault(item => item.Version == next.Version) is { } retained)
            return Serialize(retained) == Serialize(next) ? true : throw new InvalidOperationException(Changed);
        var current = versions.MaxBy(item => item.Version);
        if ((current?.Version ?? 0) != expectedVersion)
            throw new InvalidOperationException(Changed);
        if (next.Events.Count != (current?.Events.Count ?? 0) + 1)
            throw new InvalidOperationException("A settlement version must append exactly one step.");
        if (current is not null)
        {
            var pinned = current with { Version = next.Version, Status = next.Status, Events = next.Events };
            if (Serialize(pinned) != Serialize(next) || !current.Events.SequenceEqual(next.Events.Take(current.Events.Count)))
                throw new InvalidOperationException("A settlement version keeps its pinned confirmation, amount, sides and history.");
            return false;
        }
        if (next.Amount <= 0m || next.Amount > next.ConfirmedAmount)
            throw new InvalidOperationException("A settlement amount must be positive and within the confirmed balance.");
        var committed = profileLatest.Where(item => item.AccountingArrangementId == next.AccountingArrangementId
                && item.InstructionId != next.InstructionId && item.IsActive && reflectedInstructionIds?.Contains(item.InstructionId) != true)
            .Sum(item => item.Amount);
        if (committed + next.Amount > next.ConfirmedAmount)
            throw new InvalidOperationException("This profile's outstanding settlements would exceed the confirmed balance.");
        return false;
    }

    /// <summary>
    /// True for an identical replay. Otherwise the permission must append exactly one step, and a new permission is
    /// refused while another for the same profile is proposed or active.
    /// </summary>
    public static bool CheckPermission(IReadOnlyList<IntercompanyNettingPermissionDto> versions,
        IReadOnlyList<IntercompanyNettingPermissionDto> profileLatest, IntercompanyNettingPermissionDto next, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.Version != expectedVersion + 1)
            throw new InvalidOperationException("A netting permission version must directly follow the expected version.");
        if (versions.FirstOrDefault(item => item.Version == next.Version) is { } retained)
            return Serialize(retained) == Serialize(next) ? true : throw new InvalidOperationException(Changed);
        var current = versions.MaxBy(item => item.Version);
        if ((current?.Version ?? 0) != expectedVersion || next.Events.Count != (current?.Events.Count ?? 0) + 1)
            throw new InvalidOperationException(Changed);
        if (current is not null && (current.AccountingArrangementId != next.AccountingArrangementId || current.CompanyId != next.CompanyId
            || !current.Events.SequenceEqual(next.Events.Take(current.Events.Count))))
            throw new InvalidOperationException("A netting permission version keeps its profile and history.");
        if (current is null && profileLatest.Any(item => item.PermissionId != next.PermissionId
            && item.Status is IntercompanyNettingPermissionStatusDto.Proposed or IntercompanyNettingPermissionStatusDto.Active))
            throw new InvalidOperationException("A netting permission for this profile is already proposed or active.");
        return false;
    }

    /// <summary>True when <paramref name="retained"/> is an identical replay of <paramref name="run"/>; a different run with its identity is refused.</summary>
    public static bool CheckRun(IntercompanyNettingRunDto? retained, IntercompanyNettingRunDto run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (retained is null)
            return false;
        // A retry recomputes the run at a later instant; the retained run stands when its pinned inputs and results match.
        return string.Equals(retained.RunDigest, run.RunDigest, StringComparison.Ordinal) && retained.RequestId == run.RequestId
            ? true : throw new InvalidOperationException("A different netting run is already retained under this identity.");
    }

    /// <summary>The latest version of each record, oldest record first.</summary>
    public static IReadOnlyList<T> Latest<T>(IEnumerable<T> versions, Func<T, Guid> id, Func<T, long> version, Func<T, DateTimeOffset> created)
        => versions.GroupBy(id).Select(group => group.MaxBy(version)!).OrderBy(created).ThenBy(id).ToArray();

    public static string Serialize(IntercompanySettlementInstructionDto value)
        => JsonSerializer.Serialize(value, IntercompanySettlementJsonContext.Default.IntercompanySettlementInstructionDto);

    public static string Serialize(IntercompanyNettingPermissionDto value)
        => JsonSerializer.Serialize(value, IntercompanySettlementJsonContext.Default.IntercompanyNettingPermissionDto);

    public static string Serialize(IntercompanyNettingRunDto value)
        => JsonSerializer.Serialize(value, IntercompanySettlementJsonContext.Default.IntercompanyNettingRunDto);
}
