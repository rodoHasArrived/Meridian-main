using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Core.IO;
using Meridian.Storage.Archival;
using Meridian.Storage.Lifecycle;

namespace Meridian.Storage.Services;

/// <summary>
/// One defragmentation merge, recorded durably before the merged file becomes visible. While the
/// plan exists the merged file and its sources may both hold the same events, so the next
/// maintenance run can finish retiring the sources instead of leaving duplicates behind.
/// Paths are relative to the storage root and use forward slashes.
/// </summary>
internal sealed record DefragMergePlan(
    int Version,
    Guid PlanId,
    DateTimeOffset CreatedAtUtc,
    DefragMergeFile Merged,
    IReadOnlyList<DefragMergeFile> Sources);

internal sealed record DefragMergeFile(string Path, long Length, string Sha256);

/// <summary>Durable store of the merges that have not finished under one storage root.</summary>
internal static class DefragMergePlans
{
    internal const int CurrentVersion = 1;
    private const string DirectoryName = "merge-plans";

    internal static string PathFor(string root, Guid planId) =>
        Path.Combine(DirectoryFor(root), $"{planId:N}.json");

    internal static IReadOnlyList<string> List(string root)
    {
        var directory = DirectoryFor(root);
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    internal static async Task WriteAsync(string root, DefragMergePlan plan, CancellationToken ct)
    {
        var path = PathFor(root, plan.PlanId);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        await AtomicFileWriter.WriteAsync(
            path, JsonSerializer.Serialize(plan, DefragMergePlanJsonContext.Default.DefragMergePlan), ct).ConfigureAwait(false);
        // Strict, up to the root: a plan lost with its new directory would leave the merged file
        // and its sources unlinked.
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(directory, ct).ConfigureAwait(false);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(Path.GetDirectoryName(directory)!, ct).ConfigureAwait(false);
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(Path.GetFullPath(root), ct).ConfigureAwait(false);
    }

    /// <exception cref="InvalidDataException">The plan is damaged, or names a path outside the root.</exception>
    internal static DefragMergePlan? TryRead(string root, string planPath)
    {
        string json;
        try
        {
            json = File.ReadAllText(planPath);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null; // Another process finished it.
        }

        DefragMergePlan? plan;
        try
        {
            plan = JsonSerializer.Deserialize(json, DefragMergePlanJsonContext.Default.DefragMergePlan);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Merge plan '{planPath}' cannot be read.", exception);
        }

        if (plan is not { Version: CurrentVersion, Merged.Path.Length: > 0, Sources.Count: > 0 } ||
            plan.Sources.Any(static source => source is not { Path.Length: > 0 }))
            throw new InvalidDataException($"Merge plan '{planPath}' is incomplete or from an unknown version.");
        var guard = new RootedPathGuard(root);
        foreach (var file in plan.Sources.Append(plan.Merged))
        {
            try
            {
                guard.EnsurePath(FullPath(root, file));
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidDataException($"Merge plan '{planPath}' names a path outside the storage root.", exception);
            }
        }
        return plan;
    }

    internal static string FullPath(string root, DefragMergeFile file) =>
        Path.GetFullPath(Path.Combine(root, file.Path));

    internal static string RelativePath(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>
    /// Every file an unfinished merge names. Compressing, moving or merging one of them again would
    /// hide it from the run that has to finish the merge. A damaged plan is reported by
    /// defragmentation and protects nothing here, so it cannot stop other maintenance.
    /// </summary>
    internal static IReadOnlySet<string> OpenPaths(string root)
    {
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var planPath in List(root))
        {
            try
            {
                if (TryRead(root, planPath) is not { } plan)
                    continue;
                foreach (var file in plan.Sources.Append(plan.Merged))
                    paths.Add(FullPath(root, file));
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // Reported by the next defragmentation run.
            }
        }
        return paths;
    }

    private static string DirectoryFor(string root) =>
        Path.Combine(Path.GetFullPath(root), MarketDataLifecyclePaths.DirectoryName, DirectoryName);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(DefragMergePlan))]
internal sealed partial class DefragMergePlanJsonContext : JsonSerializerContext;
