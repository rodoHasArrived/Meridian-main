using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterQueryService : ISecurityUniverseReader
{
    private static readonly string[] UniverseLimitations =
    [
        "Only securities that were loaded into the Security Master appear. A delisted name that was never loaded is absent and is not counted, so survivorship bias is reduced, not removed.",
        "A bulk import or a provider feed dates a security from its load, not from its listing. Before that day it counts as NotYetActive, however old it is.",
        "A duplicate that was later merged into another security is listed as its own security for the time before the merge.",
        "Name, asset class and currency are the latest recorded by the known-on time. Identifiers are those valid on the active-on date.",
    ];

    /// <inheritdoc />
    public async Task<SecurityUniversePage> ReadUniverseAsync(SecurityUniverseRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Take is < 1 or > SecurityUniverseRequest.MaxTake)
            throw new ArgumentException($"Ask for 1 to {SecurityUniverseRequest.MaxTake} securities.");
        if (request.ActiveOn.Instant == default || request.KnownOn.Instant == default)
            throw new ArgumentException("An active-on date and a known-on time are required.");
        var assetClass = string.IsNullOrWhiteSpace(request.AssetClass) ? null : SecurityAssetClassCatalog.Canonicalize(request.AssetClass.Trim());
        if (assetClass is not null && !SecurityAssetClassCatalog.TryGet(assetClass, out _))
            throw new ArgumentException("The asset class is not registered.");
        if (_store is not IRecordedSecuritySnapshotSource source || !source.SupportsSnapshot(_eventStore))
            throw new NotSupportedException("A universe requires recorded states read from one snapshot.");

        var on = request.ActiveOn.Instant;
        var excluded = new int[Enum.GetValues<SecurityUniverseExclusionReason>().Length];
        // The smallest ids after the cursor; one more than asked for says whether a page follows.
        var page = new SortedSet<SecurityUniverseMember>(Comparer<SecurityUniverseMember>.Create(
            static (left, right) => left.SecurityId.CompareTo(right.SecurityId)));
        var total = 0;
        await foreach (var (envelope, _) in source.ReadRecordedStatesAsync(_eventStore, request.KnownOn.Instant, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var state = SecurityMasterMapping.FromEventEnvelope(envelope);
            if (Exclusion(state, on, assetClass) is { } reason)
            {
                excluded[(int)reason]++;
                continue;
            }

            total++;
            if (request.After is { } after && state.SecurityId.CompareTo(after) <= 0)
                continue;
            if (page.Count > request.Take && state.SecurityId.CompareTo(page.Max!.SecurityId) > 0)
                continue;
            page.Add(new(state.SecurityId, state.DisplayName, state.AssetClass, state.Currency, state.EffectiveFrom, state.EffectiveTo,
                [.. state.Identifiers.Where(id => id.ValidFrom <= on && (id.ValidTo is null || id.ValidTo > on))], envelope.StreamVersion));
            if (page.Count > request.Take + 1)
                page.Remove(page.Max!);
        }

        var members = page.Take(request.Take).ToArray();
        return new(on, request.KnownOn.Instant, assetClass, total, members,
            page.Count > request.Take ? members[^1].SecurityId : null,
            [.. Enum.GetValues<SecurityUniverseExclusionReason>().Where(reason => excluded[(int)reason] > 0)
                .Select(reason => new SecurityUniverseExclusion(reason, excluded[(int)reason]))],
            UniverseLimitations);
    }

    // The last state recorded by the known-on time carries both effective dates, so a security
    // delisted later is still a member for the dates before it ended.
    private static SecurityUniverseExclusionReason? Exclusion(
        SecurityEconomicDefinitionRecord state, DateTimeOffset on, string? assetClass)
        => state.EffectiveFrom > on ? SecurityUniverseExclusionReason.NotYetActive
            : state.EffectiveTo <= on ? SecurityUniverseExclusionReason.AlreadyEnded
            : state.EffectiveTo is null && state.Status != SecurityStatusDto.Active ? SecurityUniverseExclusionReason.EndDateUnknown
            : assetClass is not null && !string.Equals(state.AssetClass, assetClass, StringComparison.OrdinalIgnoreCase)
                ? SecurityUniverseExclusionReason.OtherAssetClass
            : null;
}
