using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// One effective-dated mapping from a Meridian canonical symbol to the identifier a provider
/// instance uses for it. Windows are inclusive session dates; an open bound is unbounded.
/// </summary>
/// <param name="CanonicalSymbol">Meridian symbol requested by downstream consumers.</param>
/// <param name="ProviderSymbol">Identifier presented to the provider for sessions in the window.</param>
/// <param name="EffectiveFrom">First session the mapping applies to; null for unbounded.</param>
/// <param name="EffectiveTo">Last session the mapping applies to; null for unbounded.</param>
/// <param name="Origin"><c>configuration</c> or <c>security-master</c>.</param>
public sealed record DeclarativeInstrumentWindow(
    string CanonicalSymbol,
    string ProviderSymbol,
    DateOnly? EffectiveFrom,
    DateOnly? EffectiveTo,
    string Origin = DeclarativeInstrumentMap.ConfigurationOrigin);

/// <summary>A part of a request that is served under one provider identifier.</summary>
/// <param name="ProviderSymbol">Identifier presented to the provider.</param>
/// <param name="From">First session of the part (null when the request is unbounded there).</param>
/// <param name="To">Last session of the part (null when the request is unbounded there).</param>
public sealed record DeclarativeInstrumentSegment(string ProviderSymbol, DateOnly? From, DateOnly? To);

/// <summary>An inclusive session range that has no provider identifier.</summary>
public sealed record DeclarativeUnresolvedRange(DateOnly? From, DateOnly? To);

/// <summary>How a canonical request maps onto a provider instance's identifiers.</summary>
/// <param name="CanonicalSymbol">Requested Meridian symbol.</param>
/// <param name="Status">
/// <c>mapped</c>: every requested session has a mapped identifier. <c>partially-mapped</c>: some
/// sessions have none. <c>unresolved</c>: no requested session has one. <c>pass-through</c>: the
/// symbol has no mapping and the instance's policy presents it unchanged.
/// </param>
/// <param name="Segments">Request parts in session order.</param>
/// <param name="Unresolved">Session ranges with no identifier; never requested from the provider.</param>
public sealed record DeclarativeInstrumentResolution(
    string CanonicalSymbol,
    string Status,
    IReadOnlyList<DeclarativeInstrumentSegment> Segments,
    IReadOnlyList<DeclarativeUnresolvedRange> Unresolved)
{
    /// <summary>Whether any part of the request can be served.</summary>
    public bool CanServe => Segments.Count > 0;
}

/// <summary>
/// Supplies effective-dated identifier windows for a canonical symbol at acquisition time, for
/// example from Security Master provider-symbol identifiers.
/// </summary>
public interface IDeclarativeInstrumentWindowSource
{
    /// <summary>Short name recorded in diagnostics, for example <c>security-master</c>.</summary>
    string Name { get; }

    /// <summary>
    /// Windows for <paramref name="canonicalSymbol"/> whose provider is one of
    /// <paramref name="providerKeys"/>; empty when the source knows none.
    /// </summary>
    Task<IReadOnlyList<DeclarativeInstrumentWindow>> GetWindowsAsync(
        string canonicalSymbol, IReadOnlyCollection<string> providerKeys, CancellationToken ct = default);
}

/// <summary>What an instance does with a canonical symbol that has no mapping at all.</summary>
public enum DeclarativeUnmappedInstrumentPolicy
{
    /// <summary>Present the canonical symbol unchanged (the batch 1 behavior).</summary>
    PassThrough,

    /// <summary>Refuse the request with an explicit <c>unresolved</c> outcome.</summary>
    Refuse
}

/// <summary>
/// Effective-dated instrument identity for one provider instance: which provider identifier to
/// present for which canonical symbol on which sessions. A symbol change (for example a ticker
/// renamed by a corporate action) is two windows, so one canonical request is split into the parts
/// each identifier covers, and sessions no window covers are reported, never guessed.
/// </summary>
/// <remarks>
/// A canonical symbol that has any window is authoritative for that symbol: sessions outside its
/// windows are unresolved even when the policy is <see cref="DeclarativeUnmappedInstrumentPolicy.PassThrough"/>,
/// because presenting the canonical symbol there could silently return another instrument.
/// Overlapping windows for one canonical symbol, or one provider identifier claimed by two
/// canonical symbols on the same session, are ambiguous and rejected when the map is built.
/// </remarks>
public sealed partial class DeclarativeInstrumentMap
{
    /// <summary>Origin of windows written in instance configuration.</summary>
    public const string ConfigurationOrigin = "configuration";

    /// <summary>Origin of windows taken from Security Master provider-symbol identifiers.</summary>
    public const string SecurityMasterOrigin = "security-master";

    /// <summary>Most windows one instance may declare.</summary>
    public const int MaxWindows = 10_000;

    private readonly Dictionary<string, DeclarativeInstrumentWindow[]> _byCanonical;

    private DeclarativeInstrumentMap(
        IReadOnlyList<DeclarativeInstrumentWindow> windows,
        DeclarativeUnmappedInstrumentPolicy policy)
    {
        Windows = windows;
        UnmappedPolicy = policy;
        _byCanonical = windows
            .GroupBy(static w => w.CanonicalSymbol, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.OrderBy(static w => w.EffectiveFrom ?? DateOnly.MinValue).ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A map with no windows that passes every symbol through (the default).</summary>
    public static DeclarativeInstrumentMap PassThrough { get; } = new([], DeclarativeUnmappedInstrumentPolicy.PassThrough);

    /// <summary>Validated windows, ordered by canonical symbol then start.</summary>
    public IReadOnlyList<DeclarativeInstrumentWindow> Windows { get; }

    /// <summary>Policy for canonical symbols with no window.</summary>
    public DeclarativeUnmappedInstrumentPolicy UnmappedPolicy { get; }

    /// <summary>
    /// Name of the external window source consulted at acquisition time (for example
    /// <c>security-master</c>), or null when only configured windows apply.
    /// </summary>
    public string? WindowSource { get; private init; }

    /// <summary>Whether this map is the default (no windows, pass-through), which leaves instance revisions unchanged.</summary>
    public bool IsDefault => Windows.Count == 0 && UnmappedPolicy == DeclarativeUnmappedInstrumentPolicy.PassThrough && WindowSource is null;

    /// <summary>A copy that also consults the named external window source at acquisition time.</summary>
    public DeclarativeInstrumentMap WithWindowSource(string? windowSource)
        => string.Equals(windowSource, WindowSource, StringComparison.Ordinal)
            ? this
            : new DeclarativeInstrumentMap(Windows, UnmappedPolicy) { WindowSource = windowSource };

    /// <summary>
    /// A map for one acquisition: this map's windows plus <paramref name="additional"/> windows
    /// (for example from Security Master). Returns null with diagnostics when the combination is
    /// ambiguous; configured and external windows are never silently reconciled.
    /// </summary>
    public DeclarativeInstrumentMap? Combine(
        IEnumerable<DeclarativeInstrumentWindow> additional, ICollection<DeclarativeConnectorDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(additional);
        var extra = additional.ToList();
        if (extra.Count == 0)
            return this;
        var combined = Create(Windows.Concat(extra), UnmappedPolicy, diagnostics, "instrumentMap+" + (WindowSource ?? "external"));
        return combined?.WithWindowSource(WindowSource);
    }

    /// <summary>
    /// Validates windows and builds a map. Returns null and adds diagnostics when any window is
    /// invalid or ambiguous; no partial map is produced.
    /// </summary>
    public static DeclarativeInstrumentMap? Create(
        IEnumerable<DeclarativeInstrumentWindow>? windows,
        DeclarativeUnmappedInstrumentPolicy policy,
        ICollection<DeclarativeConnectorDiagnostic> diagnostics,
        string path = "instrumentMap")
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var list = (windows ?? []).ToList();
        var before = diagnostics.Count;
        if (list.Count > MaxWindows)
        {
            diagnostics.Add(new(path, "too-many-windows", $"An instance may declare at most {MaxWindows} instrument windows."));
            return null;
        }

        var normalized = new List<DeclarativeInstrumentWindow>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var window = list[i];
            var at = $"{path}[{i}]";
            if (window is null)
            {
                diagnostics.Add(new(at, "required", "An instrument window cannot be empty."));
                continue;
            }

            var canonical = window.CanonicalSymbol?.Trim() ?? string.Empty;
            var provider = window.ProviderSymbol?.Trim() ?? string.Empty;
            if (!IsPresentable(canonical))
                diagnostics.Add(new($"{at}.canonicalSymbol", "invalid-symbol",
                    "canonicalSymbol must be 1-64 printable characters without '/', '\\', '?', '#' or whitespace."));
            if (!IsPresentable(provider))
                diagnostics.Add(new($"{at}.providerSymbol", "invalid-symbol",
                    "providerSymbol must be 1-64 printable characters without '/', '\\', '?', '#' or whitespace."));
            if (window.EffectiveFrom is { } from && window.EffectiveTo is { } to && from > to)
                diagnostics.Add(new($"{at}.effectiveTo", "invalid-window", $"effectiveTo {to:yyyy-MM-dd} is before effectiveFrom {from:yyyy-MM-dd}."));
            normalized.Add(window with { CanonicalSymbol = canonical, ProviderSymbol = provider });
        }

        if (diagnostics.Count > before)
            return null;

        foreach (var group in normalized.GroupBy(static w => w.CanonicalSymbol, StringComparer.OrdinalIgnoreCase))
            AddOverlaps(group.ToList(), path, "ambiguous-instrument-mapping",
                (a, _) => $"Canonical symbol '{a.CanonicalSymbol}' has overlapping windows; each session must map to exactly one provider identifier.",
                diagnostics);

        foreach (var group in normalized.GroupBy(static w => w.ProviderSymbol, StringComparer.OrdinalIgnoreCase))
            AddOverlaps(group.ToList(), path, "ambiguous-provider-identifier",
                (a, b) => string.Equals(a.CanonicalSymbol, b.CanonicalSymbol, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : $"Provider identifier '{a.ProviderSymbol}' is claimed by '{a.CanonicalSymbol}' and '{b.CanonicalSymbol}' on the same sessions; a row could not be attributed.",
                diagnostics);

        if (diagnostics.Count > before)
            return null;

        var ordered = normalized
            .OrderBy(static w => w.CanonicalSymbol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static w => w.EffectiveFrom ?? DateOnly.MinValue)
            .ToArray();
        return ordered.Length == 0 && policy == DeclarativeUnmappedInstrumentPolicy.PassThrough
            ? PassThrough
            : new DeclarativeInstrumentMap(ordered, policy);
    }

    /// <summary>
    /// Converts Security Master provider-symbol identifiers into windows for one provider instance.
    /// Only <see cref="SecurityIdentifierKind.ProviderSymbol"/> identifiers whose provider matches
    /// one of <paramref name="providerKeys"/> (instance ID or connector ID) are used; validity
    /// instants are converted to session dates in UTC, and an end instant is exclusive.
    /// </summary>
    public static IReadOnlyList<DeclarativeInstrumentWindow> FromSecurityMasterIdentifiers(
        string canonicalSymbol,
        IEnumerable<SecurityIdentifierDto> identifiers,
        IReadOnlyCollection<string> providerKeys)
    {
        ArgumentNullException.ThrowIfNull(identifiers);
        ArgumentNullException.ThrowIfNull(providerKeys);
        var windows = new List<DeclarativeInstrumentWindow>();
        foreach (var identifier in identifiers)
        {
            if (identifier.Kind != SecurityIdentifierKind.ProviderSymbol || string.IsNullOrWhiteSpace(identifier.Value))
                continue;
            var provider = identifier.NormalizedProvider ?? identifier.Provider;
            if (provider is null || !providerKeys.Any(k => string.Equals(k, provider.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;

            DateOnly? from = identifier.ValidFrom <= DateTimeOffset.MinValue.AddDays(1)
                ? null
                : DateOnly.FromDateTime(identifier.ValidFrom.UtcDateTime);
            DateOnly? to = identifier.ValidTo is { } end
                ? DateOnly.FromDateTime(end.UtcDateTime.AddTicks(-1))
                : null;
            if (from is { } f && to is { } t && t < f)
                continue; // Validity closed before it began a whole session: never in force.
            windows.Add(new(canonicalSymbol, identifier.Value.Trim(), from, to, SecurityMasterOrigin));
        }

        return windows;
    }

    /// <summary>Splits a canonical request into provider-identifier parts and unresolved ranges.</summary>
    public DeclarativeInstrumentResolution Resolve(string canonicalSymbol, DateOnly? from, DateOnly? to)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalSymbol);
        var symbol = canonicalSymbol.Trim();
        if (!_byCanonical.TryGetValue(symbol, out var windows))
        {
            return UnmappedPolicy == DeclarativeUnmappedInstrumentPolicy.PassThrough
                ? new(symbol, "pass-through", [new(symbol, from, to)], [])
                : new(symbol, "unresolved", [], [new(from, to)]);
        }

        var start = from ?? DateOnly.MinValue;
        var end = to ?? DateOnly.MaxValue;
        var segments = new List<DeclarativeInstrumentSegment>();
        var unresolved = new List<DeclarativeUnresolvedRange>();
        var cursor = start;
        var exhausted = false;
        foreach (var window in windows)
        {
            var windowStart = window.EffectiveFrom ?? DateOnly.MinValue;
            var windowEnd = window.EffectiveTo ?? DateOnly.MaxValue;
            if (windowEnd < cursor || windowStart > end)
                continue;
            if (windowStart > cursor)
                unresolved.Add(new(Bound(cursor, from, isStart: true), Bound(windowStart.AddDays(-1), to, isStart: false)));
            var segmentStart = windowStart > cursor ? windowStart : cursor;
            var segmentEnd = windowEnd < end ? windowEnd : end;
            segments.Add(new(window.ProviderSymbol, Bound(segmentStart, from, isStart: true), Bound(segmentEnd, to, isStart: false)));
            if (segmentEnd == DateOnly.MaxValue || segmentEnd >= end)
            {
                exhausted = true;
                break;
            }

            cursor = segmentEnd.AddDays(1);
        }

        if (!exhausted)
            unresolved.Add(new(Bound(cursor, from, isStart: true), to));

        var status = segments.Count == 0 ? "unresolved" : unresolved.Count == 0 ? "mapped" : "partially-mapped";
        return new(symbol, status, segments, unresolved);

        static DateOnly? Bound(DateOnly value, DateOnly? requested, bool isStart)
            => requested is null && value == (isStart ? DateOnly.MinValue : DateOnly.MaxValue) ? null : value;
    }

    /// <summary>
    /// Canonical, credential-free text of the map, folded into the instance revision so a mapping
    /// change is a configuration change that receipts and revision history attribute.
    /// </summary>
    public string ToCanonicalText()
    {
        var builder = new StringBuilder();
        builder.Append("unmapped=").Append(UnmappedPolicy == DeclarativeUnmappedInstrumentPolicy.Refuse ? "refuse" : "passThrough");
        if (WindowSource is not null)
            builder.Append("\nsource=").Append(WindowSource);
        foreach (var window in Windows)
        {
            builder.Append('\n')
                .Append(window.CanonicalSymbol.ToUpperInvariant()).Append('|')
                .Append(window.ProviderSymbol).Append('|')
                .Append(window.EffectiveFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "*").Append('|')
                .Append(window.EffectiveTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "*").Append('|')
                .Append(window.Origin);
        }

        return builder.ToString();
    }

    /// <summary>Parses <c>passThrough</c> (default) or <c>refuse</c>.</summary>
    public static DeclarativeUnmappedInstrumentPolicy? ParsePolicy(string? value)
        => string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "passThrough", StringComparison.OrdinalIgnoreCase)
            ? DeclarativeUnmappedInstrumentPolicy.PassThrough
            : string.Equals(value.Trim(), "refuse", StringComparison.OrdinalIgnoreCase)
                ? DeclarativeUnmappedInstrumentPolicy.Refuse
                : null;

    private static void AddOverlaps(
        List<DeclarativeInstrumentWindow> windows,
        string path,
        string code,
        Func<DeclarativeInstrumentWindow, DeclarativeInstrumentWindow, string?> describe,
        ICollection<DeclarativeConnectorDiagnostic> diagnostics)
    {
        for (var i = 0; i < windows.Count; i++)
        {
            for (var j = i + 1; j < windows.Count; j++)
            {
                if (!Overlaps(windows[i], windows[j]))
                    continue;
                var message = describe(windows[i], windows[j]);
                if (message is null)
                    continue;
                diagnostics.Add(new(path, code, message));
                return;
            }
        }
    }

    private static bool Overlaps(DeclarativeInstrumentWindow a, DeclarativeInstrumentWindow b)
        => (a.EffectiveFrom ?? DateOnly.MinValue) <= (b.EffectiveTo ?? DateOnly.MaxValue) &&
           (b.EffectiveFrom ?? DateOnly.MinValue) <= (a.EffectiveTo ?? DateOnly.MaxValue);

    private static bool IsPresentable(string symbol)
        => symbol.Length is > 0 and <= 64 && PresentableSymbol().IsMatch(symbol) && !symbol.All(static c => c == '.');

    [GeneratedRegex(@"^[^\s/\\?#\p{C}]+$")]
    private static partial Regex PresentableSymbol();
}
