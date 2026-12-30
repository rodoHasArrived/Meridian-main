using System.Collections.Concurrent;
using Meridian.Contracts.Treasury;
using Meridian.Storage.MoneyMarket;

namespace Meridian.Instruments.MoneyMarketFunds;

/// <summary>Current master terms, with a verified canonical rebuild for one fund.</summary>
public interface IMoneyMarketFundDirectory
{
    Task<IReadOnlyList<MmfDetailDto>> ReadMoneyMarketFundsAsync(Guid? securityId, CancellationToken ct);
    Task<long?> RebuildFundAsync(Guid securityId, CancellationToken ct);
}

/// <summary>
/// PostgreSQL-backed implementation of <see cref="IMoneyMarketFundService"/>
/// and <see cref="IMmfLiquidityService"/>.
/// Where Security Master is configured, it owns the fund directory. The Treasury store
/// supplies overrides and checkpoints and remains usable by standalone legacy hosts.
/// </summary>
public sealed class PostgresMoneyMarketFundService : IMoneyMarketFundService, IMmfLiquidityService
{
    private readonly IMoneyMarketFundAuxStore? _store;
    private readonly IMoneyMarketFundDirectory? _directory;
    private readonly ConcurrentDictionary<Guid, MmfRebuildCheckpointDto> _localCheckpoints = new();

    public PostgresMoneyMarketFundService(IMoneyMarketFundAuxStore? store, IMoneyMarketFundDirectory? directory = null)
    {
        _directory = directory;
        _store = store;
        if (_directory is null && _store is null)
            throw new ArgumentNullException(nameof(store));
    }

    public async Task<MmfDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
    {
        if (_directory is not null)
            return (await _directory.ReadMoneyMarketFundsAsync(securityId, ct).ConfigureAwait(false)).SingleOrDefault();
        var row = await _store!.GetFundAsync(securityId, ct).ConfigureAwait(false);
        return row is null ? null : ToDto(row.Value);
    }

    private async Task<IReadOnlyList<MmfDetailDto>> ListAsync(CancellationToken ct)
        => _directory is not null
            ? await _directory.ReadMoneyMarketFundsAsync(null, ct).ConfigureAwait(false)
            : (await _store!.GetAllFundsAsync(ct).ConfigureAwait(false)).Select(ToDto).ToArray();

    private async Task<IReadOnlyDictionary<Guid, MmfLiquidityState>> OverridesAsync(CancellationToken ct)
        => _store is null ? new Dictionary<Guid, MmfLiquidityState>()
            : await _store.GetAllLiquidityOverridesAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<MmfDetailDto>> SearchAsync(MmfSearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var allFunds = await ListAsync(ct).ConfigureAwait(false);
        var overrides = await OverridesAsync(ct).ConfigureAwait(false);

        var family = MmfSearchRules.NormalizeFamily(query.FundFamily);
        var results = allFunds.Where(f => MmfSearchRules.MatchesReference(
            query, family, f.FundFamily, f.Status == "Active", f.IsSweepEligible, f.HasLiquidityFee));

        results = results.Where(f => MmfLiquidity.Matches(
            query, f.SecurityId, f.Status == "Active", f.WeightedAverageMaturityDays, overrides));

        return MmfSearchRules.Order(results, static f => f.DisplayName, static f => f.SecurityId)
            .Skip(query.Skip)
            .Take(query.Take)
            .ToArray();
    }

    public async Task<MmfLiquidityDto?> GetLiquidityAsync(Guid securityId, CancellationToken ct = default)
    {
        var row = await GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (row is null)
            return null;

        var overrides = await OverridesAsync(ct).ConfigureAwait(false);
        return new MmfLiquidityDto(
            row.SecurityId,
            MmfLiquidity.Classify(row.SecurityId, row.Status == "Active", row.WeightedAverageMaturityDays, overrides),
            row.WeightedAverageMaturityDays,
            DateTimeOffset.UtcNow);
    }

    public async Task<MmfSweepProfileDto?> GetSweepProfileAsync(Guid securityId, CancellationToken ct = default)
    {
        var row = await GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (row is null)
            return null;

        return new MmfSweepProfileDto(
            row.SecurityId,
            row.Status == "Active" && row.IsSweepEligible,
            row.HasLiquidityFee,
            row.FundFamily,
            DateTimeOffset.UtcNow);
    }

    public async Task<MmfFundFamilyDto?> GetFundFamilyAsync(string normalizedFamilyName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedFamilyName);

        var family = MmfSearchRules.NormalizeFamily(normalizedFamilyName)!;
        var allFunds = await ListAsync(ct).ConfigureAwait(false);
        var members = MmfSearchRules.Order(
                allFunds.Where(f => f.Status == "Active" && string.Equals(f.FundFamily, family, StringComparison.Ordinal)),
                static f => f.DisplayName, static f => f.SecurityId)
            .Select(static f => f.SecurityId)
            .ToList();

        if (members.Count == 0)
            return null;

        return new MmfFundFamilyDto(family, members, members.Count, DateTimeOffset.UtcNow);
    }

    public Task<IReadOnlyList<MmfRebuildCheckpointDto>> GetRebuildCheckpointsAsync(CancellationToken ct = default)
        => _store?.GetRebuildCheckpointsAsync(ct)
            ?? Task.FromResult<IReadOnlyList<MmfRebuildCheckpointDto>>(_localCheckpoints.Values.OrderBy(row => row.SecurityId).ToArray());

    public async Task RebuildProjectionsAsync(Guid securityId, CancellationToken ct = default)
    {
        var version = _directory is null
            ? (await GetByIdAsync(securityId, ct).ConfigureAwait(false))?.Version
            : await _directory.RebuildFundAsync(securityId, ct).ConfigureAwait(false);
        if (version is null)
            throw new KeyNotFoundException($"Money market fund '{securityId:D}' could not be rebuilt.");

        var checkpoint = new MmfRebuildCheckpointDto(securityId, version.Value, DateTimeOffset.UtcNow,
            _directory is null ? "postgres" : "security-master");
        if (_store is null)
            _localCheckpoints[securityId] = checkpoint;
        else
            await _store.UpsertRebuildCheckpointAsync(checkpoint, ct).ConfigureAwait(false);
    }

    // ── IMmfLiquidityService ─────────────────────────────────────────────────

    public Task<MmfLiquidityDto?> GetLiquidityStateAsync(Guid securityId, CancellationToken ct = default)
        => GetLiquidityAsync(securityId, ct);

    public Task<MmfFundFamilyDto?> GetFamilyProjectionAsync(string normalizedFamilyName, CancellationToken ct = default)
        => GetFundFamilyAsync(normalizedFamilyName, ct);

    public async Task<IReadOnlyList<MmfDetailDto>> GetByFamilyAsync(string normalizedFamilyName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedFamilyName);

        var family = MmfSearchRules.NormalizeFamily(normalizedFamilyName)!;
        var allFunds = await ListAsync(ct).ConfigureAwait(false);
        return MmfSearchRules.Order(
                allFunds.Where(f => string.Equals(f.FundFamily, family, StringComparison.Ordinal)),
                static f => f.DisplayName, static f => f.SecurityId)
            .ToArray();
    }

    public async Task<IReadOnlyList<MmfLiquidityDto>> GetAllLiquidFundsAsync(CancellationToken ct = default)
    {
        var allFunds = await ListAsync(ct).ConfigureAwait(false);
        var overrides = await OverridesAsync(ct).ConfigureAwait(false);

        return MmfSearchRules.Order(
            allFunds.Where(f => MmfLiquidity.Classify(f.SecurityId, f.Status == "Active", f.WeightedAverageMaturityDays, overrides)
                == MmfLiquidityState.Liquid),
            static f => f.DisplayName, static f => f.SecurityId)
            .Select(f => new MmfLiquidityDto(
                f.SecurityId,
                MmfLiquidityState.Liquid,
                f.WeightedAverageMaturityDays,
                DateTimeOffset.UtcNow))
            .ToArray();
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private static MmfDetailDto ToDto(
        (Guid SecurityId, string DisplayName, string Currency, string? FundFamily,
         bool IsSweepEligible, int? WeightedAverageMaturityDays, bool HasLiquidityFee,
         bool IsActive, DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo, long Version) f)
        => new(f.SecurityId, f.DisplayName, f.Currency, f.FundFamily,
               f.IsSweepEligible, f.WeightedAverageMaturityDays, f.HasLiquidityFee,
               f.IsActive ? "Active" : "Inactive",
               f.Version, f.EffectiveFrom, f.EffectiveTo);
}
