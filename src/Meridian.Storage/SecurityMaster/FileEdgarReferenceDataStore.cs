using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.Archival;

namespace Meridian.Storage.SecurityMaster;

/// <summary>
/// Local-first file store for EDGAR reference data under the configured storage root.
/// </summary>
public sealed class FileEdgarReferenceDataStore : IEdgarReferenceDataStore
{
    private readonly string _rootPath;
    private readonly SemaphoreSlim _manifestLock = new(1, 1);
    private int? _tickerAssociationCount;
    private int? _filerPartitionCount;
    private int? _factPartitionCount;
    private int? _securityDataPartitionCount;

    public FileEdgarReferenceDataStore(StorageOptions storageOptions)
    {
        _rootPath = Path.Combine(storageOptions.RootPath, "reference-data", "edgar");
    }

    public async Task SaveTickerAssociationsAsync(
        IReadOnlyList<EdgarTickerAssociation> associations,
        CancellationToken ct = default)
    {
        var ordered = associations
            .OrderBy(a => a.Cik, StringComparer.Ordinal)
            .ThenBy(a => a.Ticker, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.SeriesId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.ClassId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var json = JsonSerializer.Serialize(
            ordered,
            SecurityMasterJsonContext.Default.ListEdgarTickerAssociation);

        await AtomicFileWriter.WriteAsync(TickerAssociationsPath, json, ct).ConfigureAwait(false);
        _tickerAssociationCount = ordered.Count;
        await WriteManifestAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EdgarTickerAssociation>> LoadTickerAssociationsAsync(CancellationToken ct = default)
    {
        if (!File.Exists(TickerAssociationsPath))
            return Array.Empty<EdgarTickerAssociation>();

        await using var stream = new FileStream(
            TickerAssociationsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var associations = await JsonSerializer.DeserializeAsync(
                stream,
                SecurityMasterJsonContext.Default.ListEdgarTickerAssociation,
                ct)
            .ConfigureAwait(false);

        return associations is null ? Array.Empty<EdgarTickerAssociation>() : associations;
    }

    public async Task SaveFilerAsync(EdgarFilerRecord record, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(record.Cik);
        if (normalized.Length == 0 || record.RecentFilings.Any(f => NormalizeCik(f.Cik) != normalized))
            throw new ArgumentException("EDGAR filer partition contains an invalid or conflicting CIK.", nameof(record));

        var json = JsonSerializer.Serialize(
            record with { Cik = normalized },
            SecurityMasterJsonContext.Default.EdgarFilerRecord);

        var path = FilerPath(normalized);
        var existed = File.Exists(path);
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        _filerPartitionCount = CountAfterWrite(_filerPartitionCount, Path.Combine(_rootPath, "filers"), existed);
        await WriteManifestAsync(ct).ConfigureAwait(false);
    }

    public async Task<EdgarFilerRecord?> LoadFilerAsync(string cik, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(cik);
        if (normalized.Length == 0)
            return null;

        var path = FilerPath(normalized);
        if (!File.Exists(path))
            return null;

        await using var stream = OpenRead(path);
        return await JsonSerializer.DeserializeAsync(
                stream,
                SecurityMasterJsonContext.Default.EdgarFilerRecord,
                ct)
            .ConfigureAwait(false);
    }

    public async Task SaveFactsAsync(EdgarFactsRecord record, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(record.Cik);
        if (normalized.Length == 0 || record.Facts.Any(f => NormalizeCik(f.Cik) != normalized) ||
            (record.Snapshot is not null && NormalizeCik(record.Snapshot.Cik) != normalized))
            throw new ArgumentException("EDGAR facts partition contains an invalid or conflicting CIK.", nameof(record));

        var json = JsonSerializer.Serialize(
            record with { Cik = normalized },
            SecurityMasterJsonContext.Default.EdgarFactsRecord);

        var path = FactsPath(normalized);
        var existed = File.Exists(path);
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        _factPartitionCount = CountAfterWrite(_factPartitionCount, Path.Combine(_rootPath, "facts"), existed);
        await WriteManifestAsync(ct).ConfigureAwait(false);
    }

    public async Task<EdgarFactsRecord?> LoadFactsAsync(string cik, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(cik);
        if (normalized.Length == 0)
            return null;

        var path = FactsPath(normalized);
        if (!File.Exists(path))
            return null;

        await using var stream = OpenRead(path);
        return await JsonSerializer.DeserializeAsync(
                stream,
                SecurityMasterJsonContext.Default.EdgarFactsRecord,
                ct)
            .ConfigureAwait(false);
    }

    public async Task<string> SaveResearchDatasetAsync(
        EdgarFilerRecord filer, EdgarFactsRecord facts, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var cik = NormalizeCik(filer.Cik);
        if (cik.Length == 0 || filer.Cik != cik || NormalizeCik(facts.Cik) != cik ||
            !filer.HistoricalFilesComplete || !Sha256Digest.IsCanonical(filer.SourceSha256) ||
            filer.RecentFilings.Any(f => f.Cik != cik || !EdgarIdentity.IsAccession(f.AccessionNumber) ||
                !Sha256Digest.IsCanonical(f.SourceSha256) || string.IsNullOrWhiteSpace(f.SourceLocation)) ||
            facts.Facts.Any(f => f.Cik != cik || !Sha256Digest.IsCanonical(f.SourceSha256) ||
                string.IsNullOrWhiteSpace(f.SourceLocation)))
            throw new InvalidDataException("EDGAR research dataset lacks complete issuer and source evidence.");

        var record = new EdgarResearchDataset(string.Empty,
            filer with { RetrievedAtUtc = default }, facts.Facts.ToArray(), DateTimeOffset.UtcNow);
        var identity = ResearchIdentity(record);
        record = record with { DatasetId = identity };
        var path = ResearchPath(cik, identity);
        if (!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                await AtomicFileWriter.WriteAsync(temporary,
                    JsonSerializer.Serialize(record, SecurityMasterJsonContext.Default.EdgarResearchDataset), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                try
                {
                    File.Move(temporary, path, overwrite: false);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // A concurrent publisher won. The immutable winning record is checked below.
                }
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        if (await LoadResearchDatasetAsync(cik, identity, ct).ConfigureAwait(false) is null)
            throw new InvalidDataException("The published EDGAR research dataset is unavailable or unverifiable.");
        return identity;
    }

    public async Task<EdgarResearchDataset?> LoadResearchDatasetAsync(
        string cik, string datasetId, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(cik);
        if (normalized.Length == 0 || !Sha256Digest.IsCanonical(datasetId))
            return null;

        var path = ResearchPath(normalized, datasetId);
        if (!File.Exists(path))
            return null;

        await using var stream = OpenRead(path);
        var record = await JsonSerializer.DeserializeAsync(stream,
            SecurityMasterJsonContext.Default.EdgarResearchDataset, ct).ConfigureAwait(false);
        if (record is null || record.Filer.Cik != normalized || record.DatasetId != datasetId ||
            !Sha256Digest.FixedEquals(ResearchIdentity(record), datasetId))
            throw new InvalidDataException("Retained EDGAR research dataset failed its identity check.");
        return record;
    }

    private static string ResearchIdentity(EdgarResearchDataset record)
        => Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(
            record with { DatasetId = string.Empty, FirstRetainedUtc = default },
            SecurityMasterJsonContext.Default.EdgarResearchDataset));

    private string ResearchPath(string cik, string datasetId)
        => Path.Combine(_rootPath, "research", cik, datasetId + ".json");

    public async Task SaveSecurityDataAsync(EdgarSecurityDataRecord record, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(record.Cik);
        if (normalized.Length == 0)
            throw new ArgumentException("EDGAR security data record must include a CIK.", nameof(record));

        var json = JsonSerializer.Serialize(
            record with { Cik = normalized },
            SecurityMasterJsonContext.Default.EdgarSecurityDataRecord);

        var path = SecurityDataPath(normalized);
        var existed = File.Exists(path);
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
        _securityDataPartitionCount = CountAfterWrite(
            _securityDataPartitionCount,
            Path.Combine(_rootPath, "security-data"),
            existed);
        await WriteManifestAsync(ct).ConfigureAwait(false);
    }

    public async Task<EdgarSecurityDataRecord?> LoadSecurityDataAsync(string cik, CancellationToken ct = default)
    {
        var normalized = NormalizeCik(cik);
        if (normalized.Length == 0)
            return null;

        var path = SecurityDataPath(normalized);
        if (!File.Exists(path))
            return null;

        await using var stream = OpenRead(path);
        return await JsonSerializer.DeserializeAsync(
                stream,
                SecurityMasterJsonContext.Default.EdgarSecurityDataRecord,
                ct)
            .ConfigureAwait(false);
    }

    private string TickerAssociationsPath => Path.Combine(_rootPath, "ticker-associations.json");

    private string ManifestPath => Path.Combine(_rootPath, "manifest.json");

    private string FilerPath(string normalizedCik)
        => Path.Combine(_rootPath, "filers", $"{normalizedCik}.json");

    private string FactsPath(string normalizedCik)
        => Path.Combine(_rootPath, "facts", $"{normalizedCik}.json");

    private string SecurityDataPath(string normalizedCik)
        => Path.Combine(_rootPath, "security-data", $"{normalizedCik}.json");

    private async Task WriteManifestAsync(CancellationToken ct)
    {
        await _manifestLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var manifest = new EdgarReferenceDataManifest(
                UpdatedAtUtc: DateTimeOffset.UtcNow,
                TickerAssociationCount: _tickerAssociationCount ?? CountTickerAssociations(),
                FilerPartitionCount: _filerPartitionCount ?? CountJsonFiles(Path.Combine(_rootPath, "filers")),
                FactPartitionCount: _factPartitionCount ?? CountJsonFiles(Path.Combine(_rootPath, "facts")),
                SecurityDataPartitionCount: _securityDataPartitionCount ?? CountJsonFiles(Path.Combine(_rootPath, "security-data")));

            var json = JsonSerializer.Serialize(
                manifest,
                SecurityMasterJsonContext.Default.EdgarReferenceDataManifest);

            await AtomicFileWriter.WriteAsync(ManifestPath, json, ct).ConfigureAwait(false);
        }
        finally
        {
            _manifestLock.Release();
        }
    }

    private static FileStream OpenRead(string path)
        => new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static int CountJsonFiles(string directory)
        => Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly).Count()
            : 0;

    private int CountTickerAssociations()
    {
        if (!File.Exists(TickerAssociationsPath))
            return 0;

        try
        {
            using var stream = OpenRead(TickerAssociationsPath);
            var associations = JsonSerializer.Deserialize(
                stream,
                SecurityMasterJsonContext.Default.ListEdgarTickerAssociation);
            return associations?.Count ?? 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static int CountAfterWrite(int? cachedCount, string directory, bool existed)
    {
        if (cachedCount is int current)
            return existed ? current : current + 1;

        return CountJsonFiles(directory);
    }

    private static string NormalizeCik(string? cik)
        => EdgarIdentity.NormalizeCik(cik);
}
