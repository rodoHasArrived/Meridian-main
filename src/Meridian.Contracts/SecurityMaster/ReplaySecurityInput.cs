using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>Preflight evidence for native replay. A window check counts owners and does not prove gap-free coverage.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReplayIdentityLookup>))]
public enum ReplayIdentityLookup
{
    Unavailable,
    PointOnly,
    WindowChecked,
    PointFailed
}

/// <summary>How the grid used by the fill models was obtained. No grid means use the model's default.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReplayTickLookup>))]
public enum ReplayTickLookup
{
    Unavailable,
    History,
    PointOnly,
    Failed,
    IdentityMissing
}

/// <summary>Null tick ends the prior grid. Point adapters may supply a value observed earlier than its first usable fill.</summary>
public sealed record ReplayTickChange(DateTimeOffset EffectiveAt, decimal? TickSize, DateTimeOffset ObservedAsOf);

/// <summary>
/// Inputs actually resolved during preflight, using the current record of historical ownership.
/// These are not a claim that the information was known on the historical trading day.
/// </summary>
public sealed record ReplaySecurityInput(
    string Symbol, DateTimeOffset From, DateTimeOffset Through, DateTimeOffset IdentityAsOf,
    ReplayIdentityLookup IdentityLookup, Guid? WindowOwnerId, bool? WindowOwnerActive,
    Guid? SecurityId, long? StreamVersion, SecurityStatusDto? Status,
    SecurityLotUnitKind LotUnit, decimal Multiplier, ReplayTickLookup TickLookup,
    IReadOnlyList<ReplayTickChange> TickChanges)
{
    // Canonical actions select terms through the last UTC instant of the window.
    // This may differ from the point lookup at the start of the last day.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CanonicalSecurityId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? CanonicalStreamVersion { get; init; }

    /// <summary>
    /// Set only when nothing about the security had been recorded by <see cref="IdentityAsOf"/>, so the
    /// run used terms recorded later: those that applied then, or else the earliest recorded. Omitted
    /// otherwise, which keeps the serialized form and digest of every other run unchanged.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReplayTermsRecordedLater? TermsRecordedLater { get; init; }
}

/// <summary>Evidence for terms recorded after the replay date. A null recording time means the source could not supply one.</summary>
public sealed record ReplayTermsRecordedLater(
    SecurityAppliedTermsBasis Basis, DateTimeOffset AppliesFrom, DateTimeOffset? RecordedAt)
{
    /// <summary>
    /// Set when no recorded window says who held the ticker during the run: the security is the only one ever
    /// recorded with it, and this is the first day it is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TickerRecordedFrom { get; init; }
}

/// <summary>Retains the digest of the complete input when per-symbol detail exceeds the durable snapshot limit.</summary>
public sealed record OmittedReplaySecurityInputs(string ContentHash, int Instruments, long TickChanges);
