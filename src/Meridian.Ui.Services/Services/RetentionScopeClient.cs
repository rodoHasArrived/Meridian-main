using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Policies;

namespace Meridian.Ui.Services;

/// <summary>
/// Obtains an exact, host-assessed preview for the files selected on this desktop. The token
/// stays in memory and is consumed at most once, including when the execution reply is lost.
/// </summary>
public sealed class RetentionScopeClient(ApiClientService api)
{
    private sealed record Candidate(RetentionScopeFile File, DateTime LastModified);
    private sealed record Plan(RetentionDryRunResult Preview, ApiEndpointConfiguration Endpoint, string Root,
        string Policy, Candidate[] Candidates, string Token);

    private Plan? _pending;

    /// <summary>Drop the previous decision before refreshing local policy, holds or candidates.</summary>
    public void Invalidate() => Interlocked.Exchange(ref _pending, null);

    public async Task PreviewAsync(RetentionDryRunResult preview, string dataRoot, CancellationToken ct = default)
    {
        Invalidate();
        preview.HasHostPreview = false;
        var endpoint = api.Configuration;
        // A matching path string on another machine does not establish a shared storage root.
        // Never send local file paths or digests to a remote workstation.
        if (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            uri.Scheme is not ("http" or "https"))
        {
            preview.CleanupBlockedReason = "Connect to the local Meridian host to verify this desktop's storage root.";
            return;
        }

        if (preview.Errors.Count > 0 || preview.FilesToDelete.Count is < 1 or > 2000)
            throw new InvalidOperationException("Select 1 to 2,000 files in a successful dry run.");

        var guard = new RootedPathGuard(dataRoot);
        var candidates = await CaptureAsync(guard, preview.FilesToDelete, ct).ConfigureAwait(false);
        // A mixed result has no token. Ask once more for just the eligible files, never
        // replacing an excluded file with another that the user did not propose.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var request = new RetentionScopeRequest(guard.RootPath, candidates.Select(c => c.File).ToArray());
            var response = await api.PostRetentionScopeAsync(endpoint,
                UiApiRoutes.StorageLifecycleScopePreview, request, ct).ConfigureAwait(false);
            if (!response.Success || response.Data is null)
            {
                preview.CleanupBlockedReason = DescribeFailure(response.StatusCode);
                return;
            }

            if (!string.IsNullOrWhiteSpace(response.Data.Warning))
            {
                preview.CleanupBlockedReason = response.Data.Warning;
                return;
            }
            var results = Match(request, response.Data);
            if (results.Any(r => r.Outcome is not ("Eligible" or "Skipped")))
                throw new InvalidDataException("The host returned an unknown disposition.");
            var blocked = results.FirstOrDefault(r => r.Outcome == "Skipped");
            if (blocked is null && !string.IsNullOrWhiteSpace(response.Data.PreviewToken))
            {
                var plan = new Plan(preview, endpoint, guard.RootPath, JsonSerializer.Serialize(preview.PolicyApplied),
                    candidates, response.Data.PreviewToken);
                Interlocked.Exchange(ref _pending, plan);
                preview.CleanupBlockedReason = null;
                preview.HasHostPreview = true;
                return;
            }

            if (attempt > 0 || blocked is null || results.All(r => r.Outcome == "Skipped"))
            {
                preview.CleanupBlockedReason = blocked is null
                    ? "The host could not verify this selection under its current retention policy."
                    : $"The host kept {blocked.RelativePath}. {blocked.Reason} Run a new preview before cleanup.";
                return;
            }

            for (var i = results.Length - 1; i >= 0; i--)
            {
                if (results[i].Outcome != "Skipped")
                    continue;
                var file = preview.FilesToDelete[i];
                preview.SkippedFiles.Add(new SkippedFileInfo
                {
                    Path = file.Path,
                    Symbol = file.Symbol,
                    Size = file.Size,
                    ProtectedByHost = true,
                    Reason = $"Host protection. {results[i].Reason}"
                });
                preview.FilesToDelete.RemoveAt(i);
            }
            candidates = candidates.Where((_, i) => results[i].Outcome == "Eligible").ToArray();
            preview.TotalBytesToDelete = candidates.Sum(c => c.File.SizeBytes);
            preview.GroupBySymbol();
        }
    }

    /// <summary>Send the exact reviewed set after a fresh local check. Only host outcomes count as deletions.</summary>
    public async Task ExecuteAsync(RetentionDryRunResult preview, RetentionAuditReport report,
        IReadOnlySet<string> heldSymbols, string? currentRoot, CancellationToken ct = default)
    {
        var plan = Interlocked.Exchange(ref _pending, null);
        if (plan is null || !ReferenceEquals(plan.Preview, preview) || !preview.HasHostPreview ||
            preview.Errors.Count != 0 || preview.CleanupBlockedReason is not null ||
            plan.Policy != JsonSerializer.Serialize(preview.PolicyApplied) ||
            (currentRoot is not null && plan.Root != Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentRoot))) ||
            plan.Candidates.Any(c => heldSymbols.Contains(c.File.Symbol)))
            throw new InvalidOperationException("A hold, root or policy changed, or this preview is unavailable. Run a new dry run.");

        preview.HasHostPreview = false;
        var guard = new RootedPathGuard(plan.Root);
        var current = await CaptureAsync(guard, preview.FilesToDelete, ct).ConfigureAwait(false);
        if (!plan.Candidates.SequenceEqual(current))
            throw new InvalidOperationException("The reviewed files changed. Run a new dry run.");

        report.ChecksumVerification = new ChecksumVerificationResult
        {
            VerifiedFiles = current.Select(c => new VerifiedFile
            {
                Path = c.File.RelativePath,
                Size = c.File.SizeBytes,
                Checksum = c.File.Sha256,
                IsVerified = true
            }).ToList()
        };
        var request = new RetentionScopeRequest(plan.Root, current.Select(c => c.File).ToArray(), plan.Token);
        ct.ThrowIfCancellationRequested();
        var response = await api.PostRetentionScopeAsync(plan.Endpoint,
            UiApiRoutes.StorageLifecycleScopeExecute, request, ct).ConfigureAwait(false);
        if (!response.Success || response.Data is null)
            throw new InvalidOperationException($"{DescribeFailure(response.StatusCode)} Check host receipts before a new dry run.");

        report.HostReceiptId = response.Data.ReceiptId;
        if (!string.IsNullOrWhiteSpace(report.HostReceiptId))
            report.Notes.Add($"Host disposition receipt {report.HostReceiptId}");
        if (!string.IsNullOrWhiteSpace(response.Data.Warning))
            report.Errors.Add(response.Data.Warning);

        var results = Match(request, response.Data);
        if (results.Any(r => r.Outcome is not ("Deleted" or "Skipped" or "Failed" or "NotAttempted")) ||
            (results.Any(r => r.Outcome == "Deleted") && string.IsNullOrWhiteSpace(response.Data.ReceiptId)))
            throw new InvalidDataException("Incomplete host execution evidence. Check the host's disposition receipts.");

        for (var i = 0; i < results.Length; i++)
        {
            var result = results[i];
            if (result.Outcome != "Deleted")
            {
                report.Errors.Add($"{result.RelativePath} — {result.Outcome}. {result.Reason}");
                continue;
            }

            var candidate = current[i];
            report.DeletedFiles.Add(new DeletedFileInfo
            {
                Path = Path.Combine(plan.Root, candidate.File.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                Symbol = candidate.File.Symbol,
                Size = candidate.File.SizeBytes,
                DeletedAt = DateTime.UtcNow
            });
            report.ActualBytesDeleted += candidate.File.SizeBytes;
        }
        report.Status = report.Errors.Count == 0 ? CleanupStatus.Success :
            report.DeletedFiles.Count == 0 ? CleanupStatus.Failed : CleanupStatus.PartialSuccess;
    }

    private static async Task<Candidate[]> CaptureAsync(RootedPathGuard guard, List<FileToDelete> files, CancellationToken ct)
    {
        var snapshot = new List<Candidate>(files.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            guard.EnsurePath(file.Path);
            var relative = Path.GetRelativePath(guard.RootPath, file.Path).Replace(Path.DirectorySeparatorChar, '/');
            var info = new FileInfo(guard.ResolvePath(relative.Split('/')));
            if (!MarketDataRetentionScope.IsEligible(guard.RootPath, info.FullName) ||
                !seen.Add(relative) || !info.Exists || info.Length != file.Size || info.LastWriteTimeUtc != file.LastModified)
                throw new InvalidOperationException("A file is protected, repeated, missing or changed. Run a fresh preview.");

            await using var stream = File.OpenRead(info.FullName);
            var digest = await Sha256Digest.ComputeAsync(stream, ct).ConfigureAwait(false);
            snapshot.Add(new Candidate(new RetentionScopeFile(relative, file.Size, digest, file.Symbol, file.DataType),
                file.LastModified));
        }
        return snapshot.ToArray();
    }

    private static RetentionScopeOutcome[] Match(RetentionScopeRequest request, RetentionScopeResponse response)
    {
        var files = new Dictionary<string, RetentionScopeOutcome>(StringComparer.Ordinal);
        if (response.Files is null || response.Files.Count != request.Files.Count ||
            response.Files.Any(f => f is null || string.IsNullOrWhiteSpace(f.RelativePath) || !files.TryAdd(f.RelativePath, f)) ||
            request.Files.Any(f => !files.ContainsKey(f.RelativePath)))
            throw new InvalidDataException("The host reply does not match the reviewed files. Check the host's disposition receipts.");
        return request.Files.Select(f => files[f.RelativePath]).ToArray();
    }

    private static string DescribeFailure(int status) => status switch
    {
        401 or 403 => "Sign in with Manage storage permission to request scoped cleanup.",
        400 => "The host could not match this root or selection to its storage configuration.",
        409 => "The host rejected a stale or protected selection. Run a fresh preview.",
        404 or 503 => "Scoped retention is unavailable on this host.",
        _ => "The host did not confirm the operation. Its outcome is unknown."
    };
}
