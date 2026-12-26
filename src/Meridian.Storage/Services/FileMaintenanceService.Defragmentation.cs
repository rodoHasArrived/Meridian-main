using System.Security.Cryptography;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;

namespace Meridian.Storage.Services;

public sealed partial class FileMaintenanceService
{
    /// <summary>
    /// Test seam: called with <c>planned</c>, <c>published</c> and <c>retiring:{path}</c> so a test can
    /// stop a merge at an exact point. Null in production.
    /// </summary>
    internal Action<string>? DefragCheckpoint { get; set; }

    private sealed record RetireOutcome(int FilesDeleted, long SurvivingBytes);

    /// <summary>
    /// Finishes merges an earlier run left half done: once a merged file is proven to hold every
    /// source's events, the sources still on disk are duplicates and are removed.
    /// </summary>
    private async Task<int> FinishInterruptedMergesAsync(List<string> errors, CancellationToken ct)
    {
        var filesDeleted = 0;
        foreach (var planPath in DefragMergePlans.List(_paths.RootPath))
        {
            ct.ThrowIfCancellationRequested();
            var leases = new List<IDisposable>();
            try
            {
                if (DefragMergePlans.TryRead(_paths.RootPath, planPath) is not { } plan)
                    continue;

                var sources = plan.Sources.Select(source => DefragMergePlans.FullPath(_paths.RootPath, source)).ToList();
                foreach (var source in sources)
                    EnterMergeSource(source, leases);
                await using var evidence = await EnterUnsealedAsync(sources, ct).ConfigureAwait(false);
                // Another process may have finished it before these leases were granted.
                if (!File.Exists(planPath))
                    continue;

                var mergedPath = DefragMergePlans.FullPath(_paths.RootPath, plan.Merged);
                if (!File.Exists(mergedPath))
                {
                    // Never published, or removed since. Either way nothing duplicates the sources.
                    if (sources.Exists(static source => !File.Exists(source)))
                        errors.Add($"Merged file '{mergedPath}' of an interrupted merge is gone and so are some of its sources; the remaining sources were kept.");
                    DeleteMergePlan(planPath);
                    continue;
                }

                filesDeleted += (await RetireMergedSourcesAsync(plan, planPath, errors, ct).ConfigureAwait(false)).FilesDeleted;
                _log.Information("Finished interrupted merge {PlanId} into {MergedPath}", plan.PlanId, mergedPath);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"An interrupted merge could not be finished, so its events may appear twice ({planPath}): {ex.Message}");
                _log.Warning(ex, "Interrupted merge {PlanPath} could not be finished; it is retried on the next run", planPath);
            }
            finally
            {
                for (var i = leases.Count - 1; i >= 0; i--)
                    leases[i].Dispose();
            }
        }
        return filesDeleted;
    }

    private static void EnterMergeSource(string path, List<IDisposable> leases)
    {
        if (!JsonlWriteFence.TryEnterExclusive(path, out var fence))
            throw new IOException($"Refusing to merge a file that is open for writing: {path}");
        leases.Add(fence);
        if (!JsonlWriterLock.TryAcquireExclusive(path, out var writerLock))
            throw new IOException($"Refusing to merge a file another process has open for writing: {path}");
        leases.Add(writerLock!);
    }

    /// <summary>
    /// Records the merge, then publishes the merged file. Nothing is deleted here. The plan is durable
    /// first, so no crash can leave a merged file that nothing connects to its sources.
    /// </summary>
    private async Task<(DefragMergePlan Plan, string PlanPath)> PublishMergeAsync(List<FileInfo> files, CancellationToken ct)
    {
        // Defense in depth behind DefragmentAsync's candidate filter: joining bytes is only valid
        // for plain .jsonl files, and the originals are deleted after a merge.
        var nonJsonl = files.FirstOrDefault(f => !f.FullName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase));
        if (nonJsonl is not null)
        {
            throw new NotSupportedException(
                $"Refusing to merge '{nonJsonl.Name}': only plain .jsonl files can be text-merged without corruption.");
        }

        var plan = await PlanMergeAsync(files, ct).ConfigureAwait(false);
        var planPath = DefragMergePlans.PathFor(_paths.RootPath, plan.PlanId);
        await DefragMergePlans.WriteAsync(_paths.RootPath, plan, ct).ConfigureAwait(false);
        DefragCheckpoint?.Invoke("planned");

        await AtomicFileWriter.WriteStreamAsync(
            DefragMergePlans.FullPath(_paths.RootPath, plan.Merged),
            stream => CopyMergedAsync(files, bytes => stream.WriteAsync(bytes, ct), null, ct), ct).ConfigureAwait(false);
        DefragCheckpoint?.Invoke("published");
        return (plan, planPath);
    }

    private async Task<DefragMergePlan> PlanMergeAsync(List<FileInfo> files, CancellationToken ct)
    {
        // Retain the owning partition in the name; the policy parser recognizes this
        // reserved fragment suffix. A GUID also prevents two maintenance runs colliding.
        var planId = Guid.NewGuid();
        var stem = JsonlStoragePolicy.StripMergeSuffix(Path.GetFileNameWithoutExtension(files[0].Name));
        var mergedPath = Path.Combine(files[0].DirectoryName!, $"{stem}.merged-{planId:N}.jsonl");

        using var mergedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sources = new List<DefragMergeFile>(files.Count);
        var mergedLength = await CopyMergedAsync(files, bytes =>
        {
            mergedHash.AppendData(bytes.Span);
            return ValueTask.CompletedTask;
        }, sources, ct).ConfigureAwait(false);

        return new DefragMergePlan(
            DefragMergePlans.CurrentVersion,
            planId,
            DateTimeOffset.UtcNow,
            new DefragMergeFile(DefragMergePlans.RelativePath(_paths.RootPath, mergedPath), mergedLength, Convert.ToHexStringLower(mergedHash.GetHashAndReset())),
            sources);
    }

    // Joins the sources byte for byte. Only a leading byte-order mark is dropped, because in the
    // middle of a file it makes the first record of that source unreadable.
    private async Task<long> CopyMergedAsync(
        List<FileInfo> files, Func<ReadOnlyMemory<byte>, ValueTask> write, List<DefragMergeFile>? measured, CancellationToken ct)
    {
        long written = 0;
        foreach (var file in files)
        {
            var content = await File.ReadAllBytesAsync(file.FullName, ct).ConfigureAwait(false);
            measured?.Add(new DefragMergeFile(
                DefragMergePlans.RelativePath(_paths.RootPath, file.FullName), content.LongLength, Sha256Digest.Compute(content)));
            var body = content.AsMemory(content.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
            if (body.Length == 0)
                continue;
            await write(body).ConfigureAwait(false);
            written += body.Length;
            if (body.Span[^1] != (byte)'\n')
            {
                await write("\n"u8.ToArray()).ConfigureAwait(false);
                written++;
            }
        }
        return written;
    }

    /// <summary>
    /// Removes the sources of a published merge, then its plan. The caller holds every source's
    /// writer leases and the root's evidence lease. Any failure keeps the plan for the next run.
    /// </summary>
    private async Task<RetireOutcome> RetireMergedSourcesAsync(
        DefragMergePlan plan, string planPath, List<string> errors, CancellationToken ct)
    {
        var mergedPath = DefragMergePlans.FullPath(_paths.RootPath, plan.Merged);
        if (new FileInfo(mergedPath).Length != plan.Merged.Length ||
            !Sha256Digest.FixedEquals(await ComputeChecksumAsync(mergedPath, ct).ConfigureAwait(false), plan.Merged.Sha256))
            throw new IOException($"Merged file '{mergedPath}' does not hold the planned content; no source was deleted.");
        var directory = Path.GetDirectoryName(mergedPath)!;
        // Strict: the only other copy of these events is deleted next.
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(directory, ct).ConfigureAwait(false);

        var filesDeleted = 0;
        long survivingBytes = 0;
        var finished = true;
        foreach (var source in plan.Sources)
        {
            var path = DefragMergePlans.FullPath(_paths.RootPath, source);
            if (!File.Exists(path))
                continue;
            try
            {
                DefragCheckpoint?.Invoke($"retiring:{path}");
                switch (await CompareWithPlanAsync(path, source, ct).ConfigureAwait(false))
                {
                    case SourceState.Unchanged:
                        File.Delete(path);
                        File.Delete(path + ".sha256");
                        filesDeleted++;
                        break;
                    case SourceState.Extended:
                        // Records arrived after the interruption. Only they are not in the merged file.
                        await KeepOnlyAppendedAsync(path, source.Length, ct).ConfigureAwait(false);
                        survivingBytes += new FileInfo(path).Length;
                        break;
                    default:
                        // The original was deleted and the name reused, or someone edited it.
                        survivingBytes += new FileInfo(path).Length;
                        errors.Add($"'{path}' no longer starts with the content that was merged, so it was kept. Check it for events that '{mergedPath}' also holds.");
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A source survived the merge, so replay sees its events twice until it is gone.
                finished = false;
                errors.Add($"Failed to delete merged-source file '{path}'; the next run tries again: {ex.Message}");
                survivingBytes += File.Exists(path) ? new FileInfo(path).Length : 0;
                _log.Warning(ex,
                    "Failed to delete merged-source file {FilePath} after defragmentation; duplicate events may appear on replay until the next run",
                    path);
            }
        }

        // The plan goes last, and only once the deletes are durable.
        await AtomicFileWriter.SyncDirectoryOrThrowAsync(directory, CancellationToken.None).ConfigureAwait(false);
        if (finished)
            DeleteMergePlan(planPath);
        return new RetireOutcome(filesDeleted, survivingBytes);
    }

    private enum SourceState { Unchanged, Extended, Different }

    private static async Task<SourceState> CompareWithPlanAsync(string path, DefragMergeFile planned, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        if (stream.Length < planned.Length)
            return SourceState.Different;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        for (var remaining = planned.Length; remaining > 0;)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
            if (read == 0)
                return SourceState.Different;
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        if (!Sha256Digest.FixedEquals(Convert.ToHexStringLower(hash.GetHashAndReset()), planned.Sha256))
            return SourceState.Different;
        return stream.Length == planned.Length ? SourceState.Unchanged : SourceState.Extended;
    }

    private static async Task KeepOnlyAppendedAsync(string path, long mergedLength, CancellationToken ct)
    {
        await AtomicFileWriter.WriteStreamAsync(path, async destination =>
        {
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            source.Position = mergedLength;
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        File.Delete(path + ".sha256");
    }

    // Best effort: a plan that survives its finished merge finds no source to retire next time.
    private void DeleteMergePlan(string planPath)
    {
        try
        {
            File.Delete(planPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning(ex, "Finished merge plan {PlanPath} could not be removed; the next run removes it", planPath);
        }
    }
}
