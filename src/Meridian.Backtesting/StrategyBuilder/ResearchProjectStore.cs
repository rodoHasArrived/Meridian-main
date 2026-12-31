using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Local Builder persistence. Project changes are serialized per scope across processes. Each
/// revision and configuration has a fresh name. Only the existing study worker can change jobs.
/// </summary>
internal sealed partial class ResearchProjectStore
{
    private const int SchemaVersion = 1;
    private const int MaxRecordBytes = StrategyBuilderStudyRunStore.MaxRequestBytes;
    private static readonly StrategyBuilderJsonContext Wire = StrategyBuilderJsonContext.Default;
    private static readonly StrategyBuilderJsonContext Reader = new(new JsonSerializerOptions(Wire.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
    });

    private readonly RootedPathGuard _paths;
    private readonly string _root;

    internal ResearchProjectStore(string dataRoot)
    {
        _paths = new RootedPathGuard(dataRoot);
        // Validate paths on use. A damaged research directory must not disable the study host.
        _root = Path.Combine(_paths.RootPath, "strategies", "research-projects");
    }

    internal Task<FileStream> LockAsync(ResearchScope scope, CancellationToken ct) =>
        ExclusiveFileLock.AcquireAsync(PathFor(scope, ".projects.lock"), TimeSpan.FromSeconds(5), ct);

    internal Task AppendProjectAsync(ResearchProject project, CancellationToken ct) =>
        WriteAsync(PathFor(project.Scope, "projects", Id(project.ProjectId),
            project.Revision.ToString("D10", CultureInfo.InvariantCulture) + ".json"), project, Wire.ResearchProject, ct);

    internal async Task<ResearchProject> GetProjectAsync(ResearchScope scope, string projectId, CancellationToken ct, int? revision = null)
    {
        ct.ThrowIfCancellationRequested();
        if (revision is < 1)
            throw ResearchException.Invalid("Select a positive project revision.");
        var path = revision is { } version
            ? PathFor(scope, "projects", Id(projectId), version.ToString("D10", CultureInfo.InvariantCulture) + ".json")
            : Files(PathFor(scope, "projects", Id(projectId))).Max(StringComparer.Ordinal);
        if (path is null)
            throw ResearchException.Missing();
        var project = await ReadAsync(path, Reader.ResearchProject, ct).ConfigureAwait(false) ?? throw ResearchException.Missing();
        if (project.Scope != scope || project.ProjectId != projectId || project.Revision < 1
            || project.DefinitionIds is null || project.Tags is null
            || project.Revision.ToString("D10", CultureInfo.InvariantCulture) != Path.GetFileNameWithoutExtension(path))
            throw ResearchException.Damaged();
        return project;
    }

    internal Task<ResearchPage<ResearchProject>> ListProjectsAsync(
        ResearchScope scope, bool includeArchived, int offset, int limit, CancellationToken ct) =>
        PageAsync(Directories(PathFor(scope, "projects")), offset, limit, async path =>
        {
            if (!Files(path).Any())
                return null; // An interrupted first write can leave an empty directory.
            var project = await GetProjectAsync(scope, Path.GetFileName(path), ct).ConfigureAwait(false);
            return !includeArchived && project.Archived ? null : project;
        }, ct);

    internal Task AddExperimentAsync(ResearchExperiment experiment, CancellationToken ct) =>
        WriteAsync(ExperimentPath(experiment.Scope, experiment.ProjectId, experiment.ExperimentId),
            experiment, Wire.ResearchExperiment, ct);

    internal async Task<ResearchExperiment> GetExperimentAsync(
        ResearchScope scope, string projectId, string experimentId, CancellationToken ct) =>
        (await GetConfigurationAsync(scope, projectId, experimentId, ct).ConfigureAwait(false)).Experiment;

    internal async Task<(ResearchExperiment Experiment, string Hash)> GetConfigurationAsync(
        ResearchScope scope, string projectId, string experimentId, CancellationToken ct)
    {
        var (experiment, hash) = await ReadEnvelopeAsync(ExperimentPath(scope, projectId, experimentId),
            Reader.ResearchExperiment, ct).ConfigureAwait(false) ?? throw ResearchException.Missing();
        if (experiment.Scope != scope || experiment.ProjectId != projectId || experiment.ExperimentId != experimentId
            || !StrategyDefinitionStore.IsValidId(experiment.DefinitionId) || !Sha256Digest.IsCanonical(experiment.DefinitionRevision)
            || experiment.Assumptions is not { Definition: null } || experiment.Dataset is null
            || experiment.Parameters is null || experiment.Universe is null)
            throw ResearchException.Damaged();
        return (experiment, hash);
    }

    internal Task<ResearchPage<ResearchExperiment>> ListExperimentsAsync(
        ResearchScope scope, string projectId, int offset, int limit, CancellationToken ct) =>
        PageAsync<ResearchExperiment>(Files(PathFor(scope, "experiments", Id(projectId))), offset, limit,
            async path => await GetExperimentAsync(scope, projectId, Path.GetFileNameWithoutExtension(path), ct).ConfigureAwait(false), ct);

    private string ExperimentPath(ResearchScope scope, string projectId, string experimentId) =>
        PathFor(scope, "experiments", Id(projectId), Id(experimentId) + ".json");

    private string PathFor(ResearchScope scope, params string[] parts)
    {
        try
        {
            return _paths.ResolvePath(["strategies", "research-projects", scope.Key, .. parts]);
        }
        catch (InvalidOperationException)
        {
            throw ResearchException.Damaged();
        }
    }

    // The guard includes local paths in its diagnostic. Return a typed integrity refusal and
    // let the worker isolate that record if a directory changed since the initial lookup.
    private void EnsurePath(string path)
    {
        try
        {
            _paths.EnsurePath(path);
        }
        catch (InvalidOperationException)
        {
            throw ResearchException.Damaged();
        }
    }

    private static string Id(string? value) =>
        StrategyBuilderStudyRunStore.IsRunId(value) ? value! : throw ResearchException.Missing();

    private IEnumerable<string> Directories(string path)
    {
        EnsurePath(path);
        if (!Directory.Exists(path))
            yield break;
        foreach (var directory in Directory.EnumerateDirectories(path))
        {
            EnsurePath(directory);
            yield return directory;
        }
    }

    private IEnumerable<string> Files(string path)
    {
        EnsurePath(path);
        return Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.json") : [];
    }

    private static async Task<ResearchPage<T>> PageAsync<T>(IEnumerable<string> paths, int offset, int limit,
        Func<string, Task<T?>> read, CancellationToken ct) where T : class
    {
        ValidatePage(offset, limit);
        ct.ThrowIfCancellationRequested();
        var items = new List<T>(limit);
        var skipped = 0;
        // Sort only file names. No definitions, runs, or result payloads are loaded for later pages.
        foreach (var path in paths.OrderDescending(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (await read(path).ConfigureAwait(false) is not { } item || skipped++ < offset)
                continue;
            if (items.Count == limit)
                return new(items, offset, offset + limit);
            items.Add(item);
        }
        return new(items, offset, null);
    }

    private static void ValidatePage(int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 100)
            throw ResearchException.Invalid("Use a nonnegative offset and a limit from 1 through 100.");
    }

    // Hash the exact payload bytes. A new optional property must not invalidate an older file.
    private async Task WriteAsync<T>(string path, T value, JsonTypeInfo<T> type, CancellationToken ct,
        bool replace = false, int maximum = MaxRecordBytes)
    {
        ct.ThrowIfCancellationRequested();
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, type);
        if (payload.Length > maximum)
            throw ResearchException.Invalid($"The research record exceeds {maximum / 1024} KiB.");
        using var buffer = new MemoryStream(payload.Length + 160);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("contentHash", Sha256Digest.Compute(payload));
            writer.WritePropertyName("payload");
            writer.WriteRawValue(payload, skipInputValidation: true);
            writer.WriteEndObject();
        }

        // The project's cross-process lease or the sole worker's lock spans this check and write.
        EnsurePath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        EnsurePath(path);
        if (!replace && File.Exists(path))
            throw ResearchException.Damaged();
        await AtomicFileWriter.WriteAsync(path, buffer.ToArray(), UnixFileMode.UserRead | UnixFileMode.UserWrite, ct)
            .ConfigureAwait(false);
    }

    private async Task<T?> ReadAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct,
        int maximum = MaxRecordBytes) where T : class =>
        (await ReadEnvelopeAsync(path, type, ct, maximum).ConfigureAwait(false))?.Value;

    private async Task<(T Value, string Hash)?> ReadEnvelopeAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct,
        int maximum = MaxRecordBytes) where T : class
    {
        ct.ThrowIfCancellationRequested();
        EnsurePath(path);
        try
        {
            if (new FileInfo(path).Length > maximum + 160)
                throw ResearchException.Damaged();
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            using var envelope = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = envelope.RootElement;
            var payload = root.GetProperty("payload");
            var hash = Sha256Digest.Compute(JsonMarshal.GetRawUtf8Value(payload));
            if (root.GetPropertyCount() != 3 || root.GetProperty("schemaVersion").GetInt32() != SchemaVersion
                || !Sha256Digest.FixedEquals(root.GetProperty("contentHash").GetString(), hash))
                throw ResearchException.Damaged();
            return (payload.Deserialize(type) ?? throw ResearchException.Damaged(), hash);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            throw ResearchException.Damaged();
        }
    }
}
