using System.Buffers.Binary;
using System.Collections.Concurrent;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Parquet;
using Parquet.Schema;

namespace Meridian.Storage.Sinks;

public sealed partial class ParquetStorageSink
{
    private const string SchemaKey = "meridian.schema-fingerprint";
    private const string ContractKey = "meridian.schema-id";
    private const string VersionKey = "meridian.schema-version";
    private const string SemanticKey = "meridian.semantic-version";
    private const string WriterKey = "meridian.writer-version";
    private readonly ConcurrentDictionary<string, string> _blockedParts = new(StringComparer.Ordinal);
    private long _routed;
    private long _quarantined;

    public (long Redirects, long Quarantines, int UnresolvedParts) RecoveryStatus =>
        (Interlocked.Read(ref _routed), Interlocked.Read(ref _quarantined), _blockedParts.Count);

    private sealed record Contract(string Id, string Version, ParquetSchema Schema, string Fingerprint)
    {
        public string Alternate(string day) => Path.ChangeExtension(day, $"schema-{Fingerprint}.parquet");

        public bool Matches(ParquetReader reader)
        {
            if (!Schema.Equals(reader.Schema))
                return false;
            var metadata = reader.CustomMetadata;
            if (!metadata.ContainsKey(SchemaKey) && !metadata.ContainsKey(ContractKey) &&
                !metadata.ContainsKey(VersionKey) && !metadata.ContainsKey(SemanticKey))
                return true; // Legacy, identified by the typed filename and exact schema.
            return metadata.TryGetValue(SchemaKey, out var fingerprint) && fingerprint == Fingerprint &&
                metadata.TryGetValue(ContractKey, out var id) && id == Id &&
                metadata.TryGetValue(VersionKey, out var version) && version == Version &&
                metadata.TryGetValue(SemanticKey, out var semantic) && semantic == Version;
        }

        public void Stamp(Dictionary<string, string> metadata)
        {
            metadata[SchemaKey] = Fingerprint;
            metadata[ContractKey] = Id;
            metadata[VersionKey] = Version;
            metadata[SemanticKey] = Version;
            metadata[WriterKey] = typeof(ParquetStorageSink).Assembly.GetName().Version?.ToString() ?? "unknown";
        }
    }

    // These are the five flat writer layouts. Keep decimal and clock conventions
    // pinned to the writer revision, never infer semantics from a retained footer.
    private static readonly ConcurrentDictionary<string, Contract> Contracts = new(StringComparer.Ordinal);

    internal static string LogicalDay(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var revision = stem.LastIndexOf(".revision-", StringComparison.Ordinal);
        if (revision > 0 && int.TryParse(stem[(revision + 10)..], out var number) && number > 0)
            stem = stem[..revision];
        var marker = stem.LastIndexOf(".schema-", StringComparison.Ordinal);
        if (marker > 0 && Sha256Digest.IsCanonical(stem[(marker + 8)..]))
            stem = stem[..marker];
        return Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, stem + DayFileExtension);
    }

    private static Contract ContractFor(string day)
    {
        var name = Path.GetFileNameWithoutExtension(day);
        var date = name.LastIndexOf('_');
        if (date <= 0 || !DateOnly.TryParseExact(name[(date + 1)..], "yyyyMMdd",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            throw new InvalidDataException("Invalid Parquet partition date.");
        var stem = name[..date];
        var version = stem.EndsWith("_v2", StringComparison.Ordinal) ? "2" :
            stem.EndsWith("_v3", StringComparison.Ordinal) ? "3" : "1";
        if (version != "1")
            stem = stem[..^3];
        var type = stem[(stem.LastIndexOf('_') + 1)..];
        if (!Enum.TryParse<Meridian.Contracts.Domain.Enums.MarketEventType>(type, true, out var parsed) ||
            parsed.ToString().ToLowerInvariant() != type || !Enum.IsDefined(parsed))
            throw new InvalidDataException("Unknown Parquet partition type.");
        return Contracts.GetOrAdd(type + "/" + version, _ =>
        {
            var schema = (type, version) switch
            {
                ("trade", "1") => TradeSchema,
                ("bboquote", "3") => QuoteSchema,
                ("l2snapshot", "3") => L2Schema,
                ("historicalbar", "2") => BarSchema,
                ("trade", "2") or ("bboquote", "2") or ("historicalbar", "3") => GenericSchema,
                ("trade" or "bboquote" or "l2snapshot" or "historicalbar", _) =>
                    throw new InvalidDataException("Unsupported historical Parquet contract."),
                (_, "1") => GenericSchema,
                _ => throw new InvalidDataException("Unsupported envelope version.")
            };
            var id = type + (ReferenceEquals(schema, GenericSchema) ? "/envelope" : "/typed");
            var fields = string.Join("|", schema.GetDataFields().Select(f =>
                $"{f.Name}:{f.ClrType.FullName}:{f.IsNullable}:{f.IsArray}"));
            var digest = Sha256Digest.ComputeUtf8($"{id}|{version}|flat-utc-decimal-v1|{fields}");
            return new Contract(id, version, schema, digest);
        });
    }

    private static bool DamagedFrame(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length < 12)
            return true;
        Span<byte> tail = stackalloc byte[8];
        file.Seek(-8, SeekOrigin.End);
        file.ReadExactly(tail);
        if (tail[4..].SequenceEqual("PARE"u8))
            return false;
        return !tail[4..].SequenceEqual("PAR1"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(tail) > file.Length - 12;
    }

    // Do not interpret access failures as absence (File.Exists swallows these).
    private static bool Present(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    private async Task<bool> AcceptsAsync(string path, Contract contract, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Present(path))
            return true;
        if (DamagedFrame(path))
        {
            QuarantineExistingFile(path);
            return true;
        }
        return await ReadParquetFileAsync(path, (reader, _) =>
            Task.FromResult(contract.Matches(reader)), ct).ConfigureAwait(false);
    }

    // Both compaction and replay enumerate exactly the same pair of seal chains.
    private async Task<(string Primary, string Alternate)> CandidatesAsync(
        string day, Contract contract, List<string> history, CancellationToken ct)
    {
        var primary = await _seals.WritablePathAsync(day, ct, history).ConfigureAwait(false);
        var alternate = await _seals.WritablePathAsync(contract.Alternate(day), ct, history).ConfigureAwait(false);
        return (primary, alternate);
    }

    private async Task<string> ResolveDayAsync(
        string day, Contract contract, List<string> history, CancellationToken ct)
    {
        var (primary, alternate) = await CandidatesAsync(day, contract, history, ct).ConfigureAwait(false);
        if (await AcceptsAsync(primary, contract, ct).ConfigureAwait(false))
        {
            if (Present(alternate))
                history.Add(alternate);
            return primary;
        }
        history.Add(primary);
        if (!await AcceptsAsync(alternate, contract, ct).ConfigureAwait(false))
            throw new InvalidDataException($"Both Parquet destinations conflict for '{day}'.");
        Interlocked.Increment(ref _routed);
        _log.Warning("Preserving incompatible {Day}, routing to {Alternate}", primary, alternate);
        return alternate;
    }

    private async Task<string> StandalonePartAsync(string day, CancellationToken ct)
    {
        var part = GetPartPath(day);
        if (await AcceptsAsync(part, ContractFor(day), ct).ConfigureAwait(false))
            return part;
        _closedParts[part] = day;
        _openParts.Remove(day);
        Interlocked.Increment(ref _routed);
        var replacement = GetPartPath(day);
        if (Present(replacement))
            throw new IOException("Replacement Parquet part already exists.");
        return replacement;
    }
}
