using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Everything read from one definition's retained sweeps.</summary>
/// <param name="Experiments">Retained sweeps, newest first.</param>
/// <param name="Unreadable">Files that could not be read or failed their integrity check.</param>
public sealed record StrategyBuilderSweepExperimentRecords(
    IReadOnlyList<StrategyBuilderSweepExperiment> Experiments,
    int Unreadable)
{
    /// <summary>True when nothing at all is kept for the definition.</summary>
    public bool IsEmpty => Experiments.Count == 0 && Unreadable == 0;
}

/// <summary>
/// Keeps each parameter sweep run against a saved definition as one JSON file, partitioned by
/// tenant and company the way saved definitions and research evidence are.
/// </summary>
/// <remarks>
/// <para>
/// Files are written once, atomically, under a name that is never reused, and nothing here edits
/// or deletes them. Deleting or overwriting a saved definition leaves its sweeps in place.
/// </para>
/// <para>
/// Each file is an envelope, <c>{"schemaVersion":1,"contentHash":"…","experiment":{…}}</c>, whose
/// hash is the SHA-256 of the <c>experiment</c> value exactly as its bytes were written. Reading
/// checks those bytes before deserializing them, so a file stays readable when the contracts it
/// nests later gain, lose or rename a property: members this build does not know are skipped, and
/// members it expects but the file lacks take their defaults. A file whose bytes no longer match
/// the hash, whose schema version this build does not know, or that names another definition is
/// counted as unreadable instead of being shown.
/// </para>
/// </remarks>
public sealed class StrategyBuilderSweepExperimentStore
{
    /// <summary>Most sweeps kept for one definition. Later sweeps still run; they are not kept.</summary>
    public const int MaxExperimentsPerDefinition = 500;

    /// <summary>Version of the file envelope this build writes and the only one it reads.</summary>
    public const int SchemaVersion = 1;

    private const string Prefix = "sweep-";
    private const string SchemaVersionProperty = "schemaVersion";
    private const string ContentHashProperty = "contentHash";
    private const string ExperimentProperty = "experiment";

    // Kept files are read with the builder's own wire format, except that members this build does
    // not know are skipped: their bytes are already vouched for by the envelope's hash, and a
    // contract that dropped a property must not make every earlier sweep unreadable.
    private static readonly StrategyBuilderJsonContext ReadContext = new(
        new JsonSerializerOptions(StrategyBuilderJsonContext.Default.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip });

    private readonly RootedPathGuard _paths;
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="dataRoot">Data root under which sweeps are kept.</param>
    public StrategyBuilderSweepExperimentStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _paths = new RootedPathGuard(dataRoot);
        _root = Path.Combine(_paths.RootPath, "strategies", "builder-sweeps");
    }

    /// <summary>The record with its content hash filled in.</summary>
    public static StrategyBuilderSweepExperiment Seal(StrategyBuilderSweepExperiment experiment)
    {
        ArgumentNullException.ThrowIfNull(experiment);
        return experiment with { ContentHash = ComputeHash(experiment) };
    }

    /// <summary>
    /// True when the record, serialized by this build, hashes to the hash it carries. This checks a
    /// record about to be written; a kept file is checked against the bytes it holds instead.
    /// </summary>
    public static bool IsSealed(StrategyBuilderSweepExperiment experiment) =>
        experiment is { ContentHash.Length: > 0 }
        && Sha256Digest.FixedEquals(experiment.ContentHash, ComputeHash(experiment));

    /// <summary>
    /// The bytes kept for a sealed experiment: the envelope with the schema version, the hash, and
    /// the experiment serialized with its hash field empty, whose bytes the hash covers.
    /// </summary>
    public static byte[] Encode(StrategyBuilderSweepExperiment experiment)
    {
        ArgumentNullException.ThrowIfNull(experiment);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            experiment with { ContentHash = "" }, StrategyBuilderJsonContext.Default.StrategyBuilderSweepExperiment);
        var hash = Sha256Digest.Compute(payload);
        if (experiment.ContentHash.Length > 0 && !Sha256Digest.FixedEquals(experiment.ContentHash, hash))
            throw new ArgumentException("The experiment's content hash does not match its content.", nameof(experiment));

        using var buffer = new MemoryStream(payload.Length + 160);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber(SchemaVersionProperty, SchemaVersion);
            writer.WriteString(ContentHashProperty, hash);
            writer.WritePropertyName(ExperimentProperty);
            writer.WriteRawValue(payload, skipInputValidation: true);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Reads kept bytes back into an experiment carrying the envelope's hash. Null when they are not
    /// an envelope of <see cref="SchemaVersion"/>, when the experiment's bytes do not hash to the
    /// envelope's hash, or when they do not deserialize.
    /// </summary>
    public static StrategyBuilderSweepExperiment? Decode(ReadOnlyMemory<byte> utf8)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            int? version = null;
            string? hash = null;
            JsonElement? payload = null;
            var members = 0;
            foreach (var member in document.RootElement.EnumerateObject())
            {
                members++;
                if (member.NameEquals(SchemaVersionProperty) && member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt32(out var number))
                    version = number;
                else if (member.NameEquals(ContentHashProperty) && member.Value.ValueKind == JsonValueKind.String)
                    hash = member.Value.GetString();
                else if (member.NameEquals(ExperimentProperty) && member.Value.ValueKind == JsonValueKind.Object)
                    payload = member.Value;
                else
                    return null;
            }

            // Exactly the three members, once each: a repeated member would let the hash vouch for
            // one value while another is read.
            if (members != 3 || version != SchemaVersion || hash is not { Length: Sha256Digest.HexLength } || payload is not { } value)
                return null;

            var bytes = JsonMarshal.GetRawUtf8Value(value);
            if (!Sha256Digest.FixedEquals(hash, Sha256Digest.Compute(bytes)))
                return null;

            return JsonSerializer.Deserialize(bytes, ReadContext.StrategyBuilderSweepExperiment) is { } experiment
                ? experiment with { ContentHash = hash }
                : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException or ArgumentException)
        {
            // Bytes this store cannot read are not a record it can vouch for.
            return null;
        }
    }

    /// <summary>
    /// Writes a sealed experiment. Returns false, writing nothing, when the definition already
    /// holds <see cref="MaxExperimentsPerDefinition"/> sweeps.
    /// </summary>
    public async Task<bool> AppendAsync(
        string tenantId, string companyId, StrategyBuilderSweepExperiment experiment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(experiment);
        if (!IsIntact(experiment, experiment.DefinitionId) || !IsSealed(experiment))
            throw new ArgumentException("Only a sealed sweep experiment with a usable identifier can be kept.", nameof(experiment));

        var directory = DefinitionDirectory(tenantId, companyId, experiment.DefinitionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _paths.EnsurePath(directory);
            Directory.CreateDirectory(directory);
            if (Directory.EnumerateFiles(directory, $"{Prefix}*.json").Take(MaxExperimentsPerDefinition).Count() >= MaxExperimentsPerDefinition)
                return false;

            var path = Path.Combine(directory, $"{Prefix}{experiment.ExperimentId}.json");
            _paths.EnsurePath(path);
            if (File.Exists(path))
                throw new IOException($"The sweep experiment '{Path.GetFileName(path)}' already exists and is never overwritten.");

            await AtomicFileWriter.WriteAsync(path, Encode(experiment), ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reads every sweep kept for a definition. An unknown or unusable identifier reads as empty.</summary>
    public async Task<StrategyBuilderSweepExperimentRecords> ReadAsync(
        string tenantId, string companyId, string definitionId, CancellationToken ct = default)
    {
        if (!StrategyDefinitionStore.IsValidId(definitionId))
            return new StrategyBuilderSweepExperimentRecords([], 0);
        var directory = DefinitionDirectory(tenantId, companyId, definitionId);
        if (!Directory.Exists(directory))
            return new StrategyBuilderSweepExperimentRecords([], 0);

        var experiments = new List<StrategyBuilderSweepExperiment>();
        var unreadable = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetFileName(file).StartsWith(Prefix, StringComparison.Ordinal)
                && await ReadFileAsync(file, ct).ConfigureAwait(false) is { } experiment
                && IsIntact(experiment, definitionId)
                && string.Equals(Path.GetFileNameWithoutExtension(file), $"{Prefix}{experiment.ExperimentId}", StringComparison.Ordinal))
                experiments.Add(experiment);
            else
                unreadable++;
        }

        return new StrategyBuilderSweepExperimentRecords(
            [.. experiments.OrderByDescending(experiment => experiment.CreatedAt).ThenByDescending(experiment => experiment.ExperimentId, StringComparer.Ordinal)],
            unreadable);
    }

    /// <summary>One kept sweep, or null when there is none by that identifier or it fails its integrity check.</summary>
    public async Task<StrategyBuilderSweepExperiment?> GetAsync(
        string tenantId, string companyId, string definitionId, string experimentId, CancellationToken ct = default)
    {
        if (!StrategyDefinitionStore.IsValidId(definitionId) || !StrategyBuilderEvidenceStore.IsValidRecordId(experimentId))
            return null;
        var path = Path.Combine(DefinitionDirectory(tenantId, companyId, definitionId), $"{Prefix}{experimentId}.json");
        _paths.EnsurePath(path);
        if (!File.Exists(path))
            return null;
        var experiment = await ReadFileAsync(path, ct).ConfigureAwait(false);
        return experiment is not null && IsIntact(experiment, definitionId)
            && string.Equals(experiment.ExperimentId, experimentId, StringComparison.Ordinal)
            ? experiment
            : null;
    }

    private static bool IsIntact(StrategyBuilderSweepExperiment experiment, string definitionId) =>
        experiment is { Runs: not null, Parameters: not null, DataSources: not null, Warnings: not null, Trials: not null, Assumptions.Definition: null }
        && experiment.Runs.All(static run => run is { Parameters: not null })
        && string.Equals(experiment.DefinitionId, definitionId, StringComparison.Ordinal)
        && StrategyDefinitionStore.IsValidId(experiment.DefinitionId)
        && StrategyBuilderEvidenceStore.IsValidRecordId(experiment.ExperimentId)
        && !string.IsNullOrWhiteSpace(experiment.DatasetIdentity);

    private static string ComputeHash(StrategyBuilderSweepExperiment experiment) =>
        Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(
            experiment with { ContentHash = "" }, StrategyBuilderJsonContext.Default.StrategyBuilderSweepExperiment));

    private static async Task<StrategyBuilderSweepExperiment?> ReadFileAsync(string path, CancellationToken ct)
    {
        try
        {
            return Decode(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file this store cannot read is not a record it can vouch for.
            return null;
        }
    }

    private string DefinitionDirectory(string tenantId, string companyId, string definitionId) =>
        StrategyDefinitionStore.IsValidId(definitionId)
            ? Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId), definitionId)
            : throw new ArgumentException("The definition identifier is not usable.", nameof(definitionId));
}
