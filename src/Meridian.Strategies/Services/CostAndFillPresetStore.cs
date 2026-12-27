using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Strategies.Services;

/// <summary>A preset request the store refuses; <see cref="Code"/> is stable for clients.</summary>
public sealed class CostAndFillPresetException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Host-scoped, versioned cost and fill presets. Every change adds an immutable version (or moves the
/// default) with a required reason and an audit entry; earlier versions are never rewritten, so runs
/// that recorded a version keep meaning the same settings. Presets are governed host policy, never
/// per-user preferences.
/// </summary>
public sealed class CostAndFillPresetStore
{
    public const string BuiltInPresetId = "default-us-equities";
    public const string BuiltInPresetName = "Default US equities";
    private const int MaxNameLength = 80;
    private const int MaxReasonLength = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CostAndFillPresetStore(string dataRoot, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _path = new RootedPathGuard(dataRoot).ResolvePath("strategy-presets", "cost-and-fill.json");
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<CostAndFillPresetCatalogDto> GetCatalogAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return Project(await ReadAsync(ct).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Resolves the preset a run uses: <paramref name="presetId"/> when given, otherwise the host
    /// default, always at its current version.
    /// </summary>
    public async Task<(CostAndFillSettings Settings, CostAndFillPresetReferenceDto Reference)> ResolveAsync(
        string? presetId, CancellationToken ct = default)
    {
        var catalog = await GetCatalogAsync(ct).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(presetId) ? catalog.DefaultPresetId : presetId.Trim();
        var preset = catalog.Presets.FirstOrDefault(candidate =>
            string.Equals(candidate.PresetId, id, StringComparison.Ordinal))
            ?? throw new CostAndFillPresetException("unknown_preset", "Choose an existing cost and fill preset.");
        return (ToSettings(preset.Current.Settings),
            new CostAndFillPresetReferenceDto(preset.PresetId, preset.Name, preset.Current.Version));
    }

    public Task<CostAndFillPresetDto> CreateAsync(CreateCostAndFillPresetRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = RequireName(request.Name);
        var reason = RequireReason(request.Reason);
        var settings = Normalize(request.Settings);
        return MutateAsync(actor, state =>
        {
            if (state.Presets.Any(preset => string.Equals(preset.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new CostAndFillPresetException("duplicate_name", "A preset with this name already exists.");
            var id = UniqueId(state, name);
            var now = _clock();
            var preset = new StoredPreset(id, name, IsBuiltIn: false,
                [new CostAndFillPresetVersionDto(1, settings, actor, now, reason)]);
            return (state with
            {
                Presets = [.. state.Presets, preset],
                Audit = [.. state.Audit, new StoredAudit(now, actor, "Created", id, 1, reason)]
            }, id);
        }, ct);
    }

    public Task<CostAndFillPresetDto> UpdateAsync(
        string presetId, UpdateCostAndFillPresetRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(presetId);
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        var settings = Normalize(request.Settings);
        return MutateAsync(actor, state =>
        {
            var preset = Find(state, presetId);
            var current = preset.Versions[^1];
            if (request.ExpectedVersion != current.Version)
                throw new CostAndFillPresetException("stale_version",
                    $"This preset changed to version {current.Version}; reload before editing.");
            if (current.Settings == settings)
                throw new CostAndFillPresetException("no_change", "These settings match the current version.");
            var now = _clock();
            var version = new CostAndFillPresetVersionDto(current.Version + 1, settings, actor, now, reason);
            var updated = preset with { Versions = [.. preset.Versions, version] };
            return (state with
            {
                Presets = state.Presets.Select(item => item.PresetId == preset.PresetId ? updated : item).ToArray(),
                Audit = [.. state.Audit, new StoredAudit(now, actor, "Revised", preset.PresetId, version.Version, reason)]
            }, preset.PresetId);
        }, ct);
    }

    public Task<CostAndFillPresetDto> SetDefaultAsync(
        SetDefaultCostAndFillPresetRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = RequireReason(request.Reason);
        return MutateAsync(actor, state =>
        {
            var preset = Find(state, request.PresetId);
            if (state.DefaultPresetId == preset.PresetId)
                throw new CostAndFillPresetException("no_change", "This preset is already the default.");
            var now = _clock();
            return (state with
            {
                DefaultPresetId = preset.PresetId,
                Audit = [.. state.Audit, new StoredAudit(now, actor, "MadeDefault", preset.PresetId, preset.Versions[^1].Version, reason)]
            }, preset.PresetId);
        }, ct);
    }

    /// <summary>Audit entries, newest first, for review screens and tests.</summary>
    public async Task<IReadOnlyList<(DateTimeOffset AtUtc, string Actor, string Action, string PresetId, int Version, string Reason)>> GetAuditAsync(
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await ReadAsync(ct).ConfigureAwait(false);
            return state.Audit.Reverse()
                .Select(static entry => (entry.AtUtc, entry.Actor, entry.Action, entry.PresetId, entry.Version, entry.Reason))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public static CostAndFillSettings ToSettings(CostAndFillSettingsDto dto) => new(
        Enum.Parse<BacktestCommissionKind>(dto.CommissionKind),
        dto.CommissionRate,
        dto.CommissionMinimum,
        dto.CommissionMaximum,
        dto.SlippageBasisPoints,
        dto.MarketImpactCoefficient,
        dto.MaxParticipationRate,
        Enum.Parse<FillTiming>(dto.FillTiming),
        Enum.Parse<FillConservatism>(dto.FillConservatism),
        dto.CommissionScheduleId,
        dto.CommissionScheduleVersion);

    public static CostAndFillSettingsDto ToDto(CostAndFillSettings settings) => new(
        settings.CommissionKind.ToString(),
        settings.CommissionRate,
        settings.CommissionMinimum,
        settings.CommissionMaximum,
        settings.SlippageBasisPoints,
        settings.MarketImpactCoefficient,
        settings.MaxParticipationRate,
        settings.FillTiming.ToString(),
        settings.FillConservatism.ToString(),
        settings.CommissionScheduleId,
        settings.CommissionScheduleVersion);

    private async Task<CostAndFillPresetDto> MutateAsync(
        string actor, Func<StoredState, (StoredState State, string PresetId)> change, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(actor))
            throw new CostAndFillPresetException("actor_required", "An authenticated actor is required to change presets.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (next, presetId) = change(await ReadAsync(ct).ConfigureAwait(false));
            await AtomicFileWriter.WriteAsync(_path, JsonSerializer.Serialize(next, JsonOptions), ct).ConfigureAwait(false);
            return Project(next).Presets.Single(preset => preset.PresetId == presetId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<StoredState> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path))
            return Seed();
        await using var stream = File.OpenRead(_path);
        var state = await JsonSerializer.DeserializeAsync<StoredState>(stream, JsonOptions, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The cost and fill preset file is empty.");
        if (state.Presets.Count == 0 || !state.Presets.Any(preset => preset.PresetId == state.DefaultPresetId))
            throw new InvalidDataException("The cost and fill preset file has no usable default preset.");
        return state;
    }

    private static StoredState Seed() => new(
        BuiltInPresetId,
        [
            new StoredPreset(BuiltInPresetId, BuiltInPresetName, IsBuiltIn: true,
            [
                new CostAndFillPresetVersionDto(1, ToDto(CostAndFillSettings.RequestDefaults), "system",
                    DateTimeOffset.UnixEpoch, "Built-in default matching the backtest request defaults.")
            ])
        ],
        []);

    private static CostAndFillPresetCatalogDto Project(StoredState state) => new(
        state.DefaultPresetId,
        state.Presets
            .OrderByDescending(preset => preset.PresetId == state.DefaultPresetId)
            .ThenBy(static preset => preset.Name, StringComparer.OrdinalIgnoreCase)
            .Select(preset => new CostAndFillPresetDto(
                preset.PresetId,
                preset.Name,
                preset.PresetId == state.DefaultPresetId,
                preset.IsBuiltIn,
                preset.Versions[^1],
                preset.Versions.Reverse().ToArray()))
            .ToArray());

    private static StoredPreset Find(StoredState state, string presetId) =>
        state.Presets.FirstOrDefault(preset => string.Equals(preset.PresetId, presetId?.Trim(), StringComparison.Ordinal))
        ?? throw new CostAndFillPresetException("unknown_preset", "Choose an existing cost and fill preset.");

    private static string RequireName(string? name)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new CostAndFillPresetException("name_required", "Give the preset a name.");
        if (trimmed.Length > MaxNameLength)
            throw new CostAndFillPresetException("name_too_long", $"Keep the name to {MaxNameLength} characters.");
        return trimmed;
    }

    private static string RequireReason(string? reason)
    {
        var trimmed = reason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            throw new CostAndFillPresetException("reason_required", "Say why this change is being made.");
        if (trimmed.Length > MaxReasonLength)
            throw new CostAndFillPresetException("reason_too_long", $"Keep the reason to {MaxReasonLength} characters.");
        return trimmed;
    }

    /// <summary>Parses enum names, validates ranges, and returns canonical settings.</summary>
    private static CostAndFillSettingsDto Normalize(CostAndFillSettingsDto? dto)
    {
        if (dto is null)
            throw new CostAndFillPresetException("settings_required", "Provide the cost and fill settings.");
        if (!Enum.TryParse<BacktestCommissionKind>(dto.CommissionKind, ignoreCase: true, out var commissionKind)
            || !Enum.TryParse<FillTiming>(dto.FillTiming, ignoreCase: true, out var fillTiming)
            || !Enum.TryParse<FillConservatism>(dto.FillConservatism, ignoreCase: true, out var conservatism))
            throw new CostAndFillPresetException("invalid_settings", "Choose a known commission type, fill timing, and limit and stop fill rule.");

        var settings = new CostAndFillSettings(commissionKind, dto.CommissionRate, dto.CommissionMinimum, dto.CommissionMaximum,
            dto.SlippageBasisPoints, dto.MarketImpactCoefficient, dto.MaxParticipationRate, fillTiming, conservatism,
            dto.CommissionScheduleId, dto.CommissionScheduleVersion);
        var problems = settings.Validate();
        if (problems.Count > 0)
            throw new CostAndFillPresetException("invalid_settings", string.Join(" ", problems));
        return ToDto(settings);
    }

    private static string UniqueId(StoredState state, string name)
    {
        var slug = new StringBuilder();
        foreach (var character in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character))
                slug.Append(character);
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }

        var baseId = slug.ToString().Trim('-');
        if (baseId.Length == 0)
            baseId = "preset";
        var id = baseId;
        for (var suffix = 2; state.Presets.Any(preset => preset.PresetId == id); suffix++)
            id = baseId + "-" + suffix.ToString(CultureInfo.InvariantCulture);
        return id;
    }

    private sealed record StoredState(
        string DefaultPresetId,
        IReadOnlyList<StoredPreset> Presets,
        IReadOnlyList<StoredAudit> Audit);

    private sealed record StoredPreset(
        string PresetId,
        string Name,
        bool IsBuiltIn,
        IReadOnlyList<CostAndFillPresetVersionDto> Versions);

    private sealed record StoredAudit(
        DateTimeOffset AtUtc,
        string Actor,
        string Action,
        string PresetId,
        int Version,
        string Reason);
}
