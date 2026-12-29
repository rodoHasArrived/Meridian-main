using Meridian.Contracts.Treasury;

namespace Meridian.Instruments.MoneyMarketFunds;

/// <summary>
/// In-memory implementation of <see cref="IMoneyMarketFundService"/> and
/// <see cref="IMmfLiquidityService"/> for unit testing and development scenarios.
/// Fund records are registered directly via <see cref="RegisterAsync"/>.
/// Liquidity state is computed from WAM bands unless overridden per-fund.
/// </summary>
public sealed class InMemoryMoneyMarketFundService : IMoneyMarketFundService, IMmfLiquidityService
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, StoredMmf> _funds = new();
    private readonly Dictionary<Guid, MmfLiquidityState> _liquidityOverrides = new();
    private readonly List<MmfRebuildCheckpointDto> _checkpoints = new();

    /// <summary>
    /// Seeds the in-memory store with an MMF record.
    /// Calling this with the same <paramref name="securityId"/> twice overwrites the earlier entry.
    /// </summary>
    public Task RegisterAsync(
        Guid securityId,
        string displayName,
        string currency,
        string? fundFamily,
        bool isSweepEligible,
        int? weightedAverageMaturityDays,
        bool hasLiquidityFee,
        bool isActive = true,
        MmfLiquidityState? liquidityStateOverride = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);

        var record = new StoredMmf(
            securityId,
            displayName.Trim(),
            currency.Trim().ToUpperInvariant(),
            MmfSearchRules.NormalizeFamily(fundFamily),
            isSweepEligible,
            weightedAverageMaturityDays,
            hasLiquidityFee,
            isActive,
            EffectiveFrom: DateTimeOffset.UtcNow,
            EffectiveTo: null,
            Version: 1L);

        lock (_gate)
        {
            _funds[securityId] = record;

            if (liquidityStateOverride.HasValue)
                _liquidityOverrides[securityId] = liquidityStateOverride.Value;
        }

        return Task.CompletedTask;
    }

    // ── IMoneyMarketFundService ──────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<MmfDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult(
                _funds.TryGetValue(securityId, out var f) ? ToDto(f) : (MmfDetailDto?)null);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<MmfDetailDto>> SearchAsync(MmfSearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        lock (_gate)
        {
            var family = MmfSearchRules.NormalizeFamily(query.FundFamily);
            var results = _funds.Values.Where(f => MmfSearchRules.MatchesReference(
                query, family, f.FundFamily, f.IsActive, f.IsSweepEligible, f.HasLiquidityFee));

            results = results.Where(f => MmfLiquidity.Matches(
                query, f.SecurityId, f.IsActive, f.WeightedAverageMaturityDays, _liquidityOverrides));

            var list = MmfSearchRules.Order(results, static f => f.DisplayName, static f => f.SecurityId)
                .Skip(query.Skip)
                .Take(query.Take)
                .Select(ToDto)
                .ToList();

            return Task.FromResult<IReadOnlyList<MmfDetailDto>>(list);
        }
    }

    /// <inheritdoc/>
    public Task<MmfLiquidityDto?> GetLiquidityAsync(Guid securityId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_funds.TryGetValue(securityId, out var f))
                return Task.FromResult<MmfLiquidityDto?>(null);

            return Task.FromResult<MmfLiquidityDto?>(new MmfLiquidityDto(
                f.SecurityId,
                MmfLiquidity.Classify(f.SecurityId, f.IsActive, f.WeightedAverageMaturityDays, _liquidityOverrides),
                f.WeightedAverageMaturityDays,
                DateTimeOffset.UtcNow));
        }
    }

    /// <inheritdoc/>
    public Task<MmfSweepProfileDto?> GetSweepProfileAsync(Guid securityId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_funds.TryGetValue(securityId, out var f))
                return Task.FromResult<MmfSweepProfileDto?>(null);

            return Task.FromResult<MmfSweepProfileDto?>(new MmfSweepProfileDto(
                f.SecurityId,
                f.IsSweepEligible,
                f.HasLiquidityFee,
                f.FundFamily,
                DateTimeOffset.UtcNow));
        }
    }

    /// <inheritdoc/>
    public Task<MmfFundFamilyDto?> GetFundFamilyAsync(string normalizedFamilyName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedFamilyName);
        return Task.FromResult(BuildFamilyDto(MmfSearchRules.NormalizeFamily(normalizedFamilyName)!));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<MmfRebuildCheckpointDto>> GetRebuildCheckpointsAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<MmfRebuildCheckpointDto>>(_checkpoints.ToList());
        }
    }

    /// <inheritdoc/>
    public Task RebuildProjectionsAsync(Guid securityId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_funds.TryGetValue(securityId, out var f))
                return Task.CompletedTask;

            _checkpoints.RemoveAll(c => c.SecurityId == securityId);
            _checkpoints.Add(new MmfRebuildCheckpointDto(
                securityId,
                f.Version,
                DateTimeOffset.UtcNow,
                "in-memory"));
        }

        return Task.CompletedTask;
    }

    // ── IMmfLiquidityService ─────────────────────────────────────────────────

    /// <inheritdoc/>
    public Task<MmfLiquidityDto?> GetLiquidityStateAsync(Guid securityId, CancellationToken ct = default)
        => GetLiquidityAsync(securityId, ct);

    /// <inheritdoc/>
    public Task<MmfFundFamilyDto?> GetFamilyProjectionAsync(string normalizedFamilyName, CancellationToken ct = default)
        => GetFundFamilyAsync(normalizedFamilyName, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<MmfDetailDto>> GetByFamilyAsync(string normalizedFamilyName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedFamilyName);

        var family = MmfSearchRules.NormalizeFamily(normalizedFamilyName)!;
        lock (_gate)
        {
            var members = MmfSearchRules.Order(
                    _funds.Values.Where(f => string.Equals(f.FundFamily, family, StringComparison.Ordinal)),
                    static f => f.DisplayName, static f => f.SecurityId)
                .Select(ToDto)
                .ToList();

            return Task.FromResult<IReadOnlyList<MmfDetailDto>>(members);
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<MmfLiquidityDto>> GetAllLiquidFundsAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var liquid = MmfSearchRules.Order(
                _funds.Values.Where(f => MmfLiquidity.Classify(f.SecurityId, f.IsActive, f.WeightedAverageMaturityDays, _liquidityOverrides)
                    == MmfLiquidityState.Liquid),
                static f => f.DisplayName, static f => f.SecurityId)
                .Select(f => new MmfLiquidityDto(
                    f.SecurityId,
                    MmfLiquidityState.Liquid,
                    f.WeightedAverageMaturityDays,
                    DateTimeOffset.UtcNow))
                .ToList();

            return Task.FromResult<IReadOnlyList<MmfLiquidityDto>>(liquid);
        }
    }

    // ── Private helpers ──────────────────────────────────────────────────────

    private MmfFundFamilyDto? BuildFamilyDto(string normalizedFamily)
    {
        lock (_gate)
        {
            var members = MmfSearchRules.Order(
                    _funds.Values.Where(f => string.Equals(f.FundFamily, normalizedFamily, StringComparison.Ordinal)),
                    static f => f.DisplayName, static f => f.SecurityId)
                .Select(static f => f.SecurityId)
                .ToList();

            if (members.Count == 0)
                return null;

            return new MmfFundFamilyDto(
                normalizedFamily,
                members,
                members.Count,
                DateTimeOffset.UtcNow);
        }
    }

    private static MmfDetailDto ToDto(StoredMmf f) => new(
        f.SecurityId,
        f.DisplayName,
        f.Currency,
        f.FundFamily,
        f.IsSweepEligible,
        f.WeightedAverageMaturityDays,
        f.HasLiquidityFee,
        f.IsActive ? "Active" : "Inactive",
        f.Version,
        f.EffectiveFrom,
        f.EffectiveTo);

    // ── Internal record ──────────────────────────────────────────────────────

    private sealed record StoredMmf(
        Guid SecurityId,
        string DisplayName,
        string Currency,
        string? FundFamily,
        bool IsSweepEligible,
        int? WeightedAverageMaturityDays,
        bool HasLiquidityFee,
        bool IsActive,
        DateTimeOffset EffectiveFrom,
        DateTimeOffset? EffectiveTo,
        long Version);
}
