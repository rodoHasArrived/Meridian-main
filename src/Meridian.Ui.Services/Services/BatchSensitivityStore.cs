using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Meridian.Ui.Services.Services;

/// <summary>Allowlisted, non-credential inputs from the native batch panel.</summary>
public sealed record SensitivityBaseAssumptions(
    DateTime From, DateTime To, string Symbols, decimal InitialCash,
    double AnnualMarginRate, string DataRoot, string RealismJson, string RequestPolicyJson = "{}");

/// <summary>A personal draft, never an execution or promotion instruction.</summary>
public sealed record BatchSensitivitySetup(
    Guid Id, string Name, string StrategyIdentity, string ParameterKey, string ParameterContract,
    decimal Start, decimal Stop, decimal Increment, int MaxConcurrency,
    SensitivityBaseAssumptions Base, string DatasetFingerprint, int SchemaVersion = 1);

/// <summary>One completed or failed attempt, with actual request evidence when available.</summary>
public sealed record BatchSensitivityRunEvidence(
    Guid Id, Guid BatchId, DateTimeOffset RecordedAt, string SetupName, string StrategyIdentity,
    string ParameterKey, decimal RequestedValue, decimal? EffectiveValue,
    SensitivityBaseAssumptions Base, SensitivityBaseAssumptions? Effective,
    string DatasetFingerprint, string Status, string? Error, long DurationMs, int SchemaVersion = 1);

/// <summary>Shared personal persistence seam; contains no host configuration or credentials.</summary>
public interface IBatchSensitivityStore
{
    IReadOnlyList<BatchSensitivitySetup> LoadSetups();
    IReadOnlyList<BatchSensitivityRunEvidence> LoadRuns();
    void SaveSetup(BatchSensitivitySetup setup);
    void SaveRun(BatchSensitivityRunEvidence run);
    string FingerprintDataset(string dataRoot);
}

/// <summary>
/// Immutable files under the current user's local application data. Publish by same-directory
/// rename after flushing; a failed write never replaces an existing setup or run.
/// </summary>
public sealed class BatchSensitivityStore : IBatchSensitivityStore
{
    private readonly string _root;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public BatchSensitivityStore(string? root = null)
    {
        _root = Path.GetFullPath(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Meridian", "BatchSensitivity"));
    }

    public IReadOnlyList<BatchSensitivitySetup> LoadSetups()
        => Read<BatchSensitivitySetup>("setups").OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();

    public IReadOnlyList<BatchSensitivityRunEvidence> LoadRuns()
        => Read<BatchSensitivityRunEvidence>("runs").OrderByDescending(r => r.RecordedAt).ToArray();

    public void SaveSetup(BatchSensitivitySetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentException.ThrowIfNullOrWhiteSpace(setup.Name);
        if (setup.SchemaVersion != 1 || setup.Name.Length > 100)
            throw new InvalidDataException("Unsupported setup version or name longer than 100 characters.");
        Publish("setups", setup.Id, setup);
    }

    public void SaveRun(BatchSensitivityRunEvidence run)
    {
        ArgumentNullException.ThrowIfNull(run);
        Publish("runs", run.Id, run);
    }

    private IReadOnlyList<T> Read<T>(string folder)
    {
        var path = Path.Combine(_root, folder);
        if (!Directory.Exists(path))
            return [];

        // Read the entire set before returning, so malformed evidence cannot silently disappear.
        return Directory.EnumerateFiles(path, "*.json")
            .Select(file => JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json)
                ?? throw new InvalidDataException($"Empty sensitivity record: {Path.GetFileName(file)}"))
            .ToArray();
    }

    private void Publish<T>(string folder, Guid id, T value)
    {
        if (id == Guid.Empty)
            throw new InvalidDataException("A sensitivity record requires an identity.");
        var path = Path.Combine(_root, folder);
        Directory.CreateDirectory(path);
        var destination = Path.Combine(path, $"{id:N}.json");
        var temporary = Path.Combine(path, $"{id:N}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public string FingerprintDataset(string dataRoot)
    {
        // A path alone does not identify a dataset. Hash content as well as relative filenames.
        // Conservative scope: all files under the root, even outside the selected date window.
        var root = Path.GetFullPath(dataRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("Dataset is unavailable; select a local data root before review.");
        if (Path.GetRelativePath(root, _root) is var relativeStore &&
            relativeStore != ".." && !relativeStore.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
            !Path.IsPathRooted(relativeStore))
            throw new InvalidOperationException("Personal evidence must be stored outside the dataset root.");

        var files = EnumerateFiles(root).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(root);
        foreach (var file in files)
        {
            Append(Path.GetRelativePath(root, file).Replace('\\', '/'));
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = stream.Length;
            var modified = File.GetLastWriteTimeUtc(file);
            Append(Convert.ToHexString(SHA256.HashData(stream)));
            if (stream.Length != length || File.GetLastWriteTimeUtc(file) != modified)
                throw new IOException("Dataset changed during fingerprinting. Review again.");
        }
        if (!files.SequenceEqual(EnumerateFiles(root).OrderBy(p => p, StringComparer.Ordinal)))
            throw new IOException("Dataset files changed during fingerprinting. Review again.");
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
    }

    private static IEnumerable<string> EnumerateFiles(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Dataset links require a separate resolved local root.");
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Dataset links require a separate resolved local root.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var file in EnumerateFiles(entry))
                    yield return file;
            }
            else
                yield return entry;
        }
    }
}
