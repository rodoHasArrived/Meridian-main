using Meridian.Contracts.Api;

namespace Meridian.Ui.Services;

/// <summary>A host preservation hold as <c>/api/storage/lifecycle/holds</c> returns it.</summary>
public sealed class HostPreservationHold
{
    public string HoldId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public List<string> Symbols { get; set; } = new();
    public string? From { get; set; }
    public string? To { get; set; }
    public List<string> EventTypes { get; set; } = new();
    public string PlacedBy { get; set; } = string.Empty;
    public DateTimeOffset PlacedAtUtc { get; set; }
    public string? ReleasedBy { get; set; }
    public DateTimeOffset? ReleasedAtUtc { get; set; }
    public string? ReleaseReason { get; set; }

    /// <summary>Holds never expire; a hold is active until an operator releases it.</summary>
    public bool IsActive => ReleasedAtUtc is null;

    /// <summary>One line naming what the hold covers; empty lists and open dates cover everything on that axis.</summary>
    public string DescribeScope()
    {
        var symbols = Symbols.Count > 0 ? string.Join(", ", Symbols) : "every symbol";
        var eventTypes = EventTypes.Count > 0 ? string.Join(", ", EventTypes) : "every event type";
        var period = (From, To) switch
        {
            ({ } from, { } to) => $"{from} to {to}",
            ({ } from, null) => $"from {from} onward",
            (null, { } to) => $"up to {to}",
            _ => "all dates"
        };
        return $"{symbols} · {eventTypes} · {period}";
    }
}

/// <summary>The host's hold register as <c>GET /api/storage/lifecycle/holds</c> returns it.</summary>
public sealed class HostPreservationHoldRegister
{
    public long Revision { get; set; }
    public int ActiveCount { get; set; }
    public List<HostPreservationHold> Holds { get; set; } = new();
}

/// <summary>Whether the host's hold register could be read, and what that means for local cleanup.</summary>
public enum HostHoldRegisterState
{
    /// <summary>The register was read; its active holds apply.</summary>
    Available,

    /// <summary>The host does not offer market-data lifecycle services, or could not be reached.</summary>
    NotOffered,

    /// <summary>The host has a register it cannot read. No hold can be shown not to apply.</summary>
    Unreadable,

    /// <summary>The operator is not allowed to read the register. Its holds are unknown.</summary>
    NotPermitted
}

/// <summary>Result of reading the host's hold register.</summary>
public sealed record HostHoldRegisterRead(HostHoldRegisterState State, HostPreservationHoldRegister? Register, string? Problem)
{
    /// <summary>Active host holds; empty unless the register was read.</summary>
    public IReadOnlyList<HostPreservationHold> ActiveHolds =>
        Register?.Holds.Where(static hold => hold.IsActive).ToArray() ?? [];

    /// <summary>
    /// Symbols that local cleanup must leave alone. Symbol-level and therefore broader than the
    /// host's own date and event-type scoping, which only ever keeps more data, never less.
    /// </summary>
    public IReadOnlySet<string> HeldSymbols =>
        ActiveHolds.SelectMany(static hold => hold.Symbols)
            .Select(static symbol => symbol.ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When set, local cleanup must delete nothing: an active hold covers every symbol, or the
    /// host's holds exist but cannot be read or seen.
    /// </summary>
    public string? BlocksAllCleanup => State switch
    {
        HostHoldRegisterState.Unreadable =>
            $"The host's preservation-hold register cannot be read ({Problem}), so no file can be shown to be outside a hold.",
        HostHoldRegisterState.NotPermitted =>
            "You are not permitted to read the host's preservation holds, so no file can be shown to be outside a hold.",
        HostHoldRegisterState.Available when ActiveHolds.FirstOrDefault(static hold => hold.Symbols.Count == 0) is { } all =>
            $"Host hold '{all.Reason}' covers every symbol ({all.DescribeScope()}).",
        _ => null
    };
}

/// <summary>Result of placing or releasing a host hold.</summary>
public sealed record HostHoldChange(bool Success, HostPreservationHold? Hold, string? Error);

/// <summary>
/// Reads and changes the host's market-data preservation holds: the register the host retention
/// sweep honours. Holds kept only in a desktop's local settings are invisible to that sweep.
/// </summary>
public sealed class MarketDataPreservationHoldClient
{
    private readonly ApiClientService _api;

    public MarketDataPreservationHoldClient(ApiClientService? api = null)
    {
        _api = api ?? ApiClientService.Instance;
    }

    public async Task<HostHoldRegisterRead> ReadAsync(CancellationToken ct = default)
    {
        var response = await _api.GetWithResponseAsync<HostPreservationHoldRegister>(UiApiRoutes.StorageLifecycleHolds, ct).ConfigureAwait(false);
        return Classify(response);
    }

    /// <summary>Places a hold. The host records the signed-in operator as the one who placed it.</summary>
    public async Task<HostHoldChange> PlaceAsync(string reason, IEnumerable<string> symbols, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return new HostHoldChange(false, null, "A hold needs a reason; the host records it and it is required to release the hold.");

        var request = new
        {
            reason = reason.Trim(),
            symbols = symbols.Select(static symbol => symbol.Trim().ToUpperInvariant()).Where(static symbol => symbol.Length > 0).Distinct().ToArray()
        };
        var response = await _api.PostWithResponseAsync<HostPreservationHold>(UiApiRoutes.StorageLifecycleHolds, request, ct).ConfigureAwait(false);
        return ToChange(response, "place");
    }

    /// <summary>Releases a hold. The host keeps the released record with the reason.</summary>
    public async Task<HostHoldChange> ReleaseAsync(string holdId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return new HostHoldChange(false, null, "Releasing a hold needs a reason; the host keeps it with the released record.");

        var route = UiApiRoutes.StorageLifecycleHoldRelease.Replace("{holdId}", Uri.EscapeDataString(holdId), StringComparison.Ordinal);
        var response = await _api.PostWithResponseAsync<HostPreservationHold>(route, new { reason = reason.Trim() }, ct).ConfigureAwait(false);
        return ToChange(response, "release");
    }

    /// <summary>Maps a register read onto what it means for cleanup. Unknown is never read as "no holds".</summary>
    public static HostHoldRegisterRead Classify(ApiResponse<HostPreservationHoldRegister> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Success && response.Data is not null)
            return new HostHoldRegisterRead(HostHoldRegisterState.Available, response.Data, null);

        return response.StatusCode switch
        {
            401 or 403 => new HostHoldRegisterRead(HostHoldRegisterState.NotPermitted, null, response.ErrorMessage),
            409 => new HostHoldRegisterRead(HostHoldRegisterState.Unreadable, null, response.ErrorMessage ?? "the register failed its integrity check"),
            // 404/503: an older host without lifecycle services; 0: no host reachable (desktop-only use).
            404 or 503 or 0 => new HostHoldRegisterRead(HostHoldRegisterState.NotOffered, null, response.ErrorMessage),
            _ => new HostHoldRegisterRead(HostHoldRegisterState.Unreadable, null, response.ErrorMessage ?? $"HTTP {response.StatusCode}")
        };
    }

    private static HostHoldChange ToChange(ApiResponse<HostPreservationHold> response, string action)
    {
        if (response.Success && response.Data is not null)
            return new HostHoldChange(true, response.Data, null);

        var error = response.StatusCode switch
        {
            401 or 403 => $"You cannot {action} preservation holds: it needs the Manage storage permission and a signed-in operator.",
            404 => "The host has no hold with that id.",
            503 or 0 => "The host does not offer market-data preservation holds, or could not be reached. Nothing was changed.",
            _ => response.ErrorMessage ?? $"The host refused to {action} the hold (HTTP {response.StatusCode})."
        };
        return new HostHoldChange(false, null, error);
    }
}
