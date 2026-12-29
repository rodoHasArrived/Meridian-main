using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>
/// Optional projection-store capability: read a chosen part of the universe in a fixed number of
/// queries. Callers without it fall back to single reads or a full load.
/// </summary>
public interface ISecurityProjectionBatchReader
{
    /// <summary>
    /// Returns the current projections of <paramref name="securityIds"/>. Missing securities are
    /// omitted and a repeated id is returned once.
    /// </summary>
    Task<IReadOnlyList<SecurityProjectionRecord>> GetProjectionsAsync(
        IReadOnlyCollection<Guid> securityIds, CancellationToken ct = default);

    /// <summary>
    /// Returns every active security that may share an identifier, enabled alias or primary identifier
    /// with another active security at or after <paramref name="asOf"/>, in display-name order.
    /// The result can include securities that share nothing, and never omits one that does, so conflict
    /// detection over it equals detection over the whole universe. Kinds that never pair are ignored.
    /// </summary>
    Task<IReadOnlyList<SecurityProjectionRecord>> LoadPossibleIdentifierClaimantsAsync(
        DateTimeOffset asOf, CancellationToken ct = default);
}
