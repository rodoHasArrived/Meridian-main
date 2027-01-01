namespace Meridian.ProviderSdk;

/// <summary>
/// Parses the ordered source allowlist once per resolution. Qualified names deliberately
/// cannot match a declarative instance on older hosts that only understand bare names.
/// </summary>
internal sealed class HistoricalSourcePins
{
    private readonly Dictionary<string, (int Rank, string? Revision)> _pins = new(StringComparer.OrdinalIgnoreCase);

    public int Rank(string sourceId) => _pins[sourceId].Rank;

    public HistoricalSourceFinding? Check(HistoricalSourceCandidate candidate)
    {
        if (!_pins.TryGetValue(candidate.SourceId, out var pin))
            return new("not-pinned", "The request is pinned to other sources for reproducibility.", true);
        if (pin.Revision is null)
            return null;
        if (candidate.InstanceRevision is null)
            return new("revision-unavailable", "The source cannot attest the required instance revision.", true);
        if (!string.Equals(pin.Revision, candidate.InstanceRevision, StringComparison.OrdinalIgnoreCase))
            return new("revision-mismatch", "The instance configuration changed. Resolve sources again before acquiring.", true);

        return new("revision-matched", "The instance matches the required configuration revision.", false);
    }

    public static HistoricalSourcePins? Parse(IReadOnlyList<string>? names, out string? error)
    {
        error = null;
        if (names is not { Count: > 0 })
            return null;
        if (names.Count > 32)
        {
            error = "At most 32 sources may be pinned.";
            return null;
        }

        var pins = new HistoricalSourcePins();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Pinned source names cannot be empty.";
                return null;
            }

            var value = name.Trim();
            var separator = value.IndexOf('@');
            var id = separator < 0 ? value : value[..separator];
            var revision = separator < 0 ? null : value[(separator + 1)..];
            if (revision is not null && (id.Length == 0 || id != id.Trim() ||
                !revision.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
                revision.Length != 71 || !revision[7..].All(char.IsAsciiHexDigit)))
            {
                error = "Use source@sha256: followed by the 64 hexadecimal digits of the instance revision.";
                return null;
            }

            if (!pins._pins.TryAdd(id, (pins._pins.Count, revision)) &&
                (revision is not null || pins._pins[id].Revision is not null))
            {
                error = "Specify a revision-pinned source only once, without a second name or revision.";
                return null;
            }
        }

        return pins;
    }
}
