using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Maintenance;

/// <summary>
/// Issues one-use host previews for a bounded selection. A process restart or eviction requires
/// a new preview. Tokens never substitute for permission checks on both HTTP calls.
/// </summary>
public sealed class MarketDataScopedRetention
{
    private const int MaxPending = 64;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Selection> _pending = new(StringComparer.Ordinal);
    private readonly MarketDataDispositionAssessor _assessor;
    private readonly MarketDataRetentionSweep _sweep;
    private readonly RootedPathGuard _paths;
    private readonly TimeProvider _clock;

    internal sealed record Candidate(RetentionScopeFile File, string Stamp);
    internal sealed record Selection(string Actor, DateTimeOffset Expires, int Days, string Basis,
        IReadOnlyList<Candidate> Candidates)
    {
        public RetentionScopeResponse? Result { get; set; }
    }

    public MarketDataScopedRetention(MarketDataDispositionAssessor assessor,
        ILogger<MarketDataScopedRetention> logger, TimeProvider? clock = null)
    {
        _assessor = assessor;
        _paths = new RootedPathGuard(assessor.Options.RootPath);
        _clock = clock ?? TimeProvider.System;
        _sweep = new MarketDataRetentionSweep(assessor.Options, assessor, logger);
    }

    public async Task<RetentionScopeResponse> PreviewAsync(
        RetentionScopeRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        Validate(request);
        if (request.PreviewToken is not null)
            throw new ArgumentException("Preview cannot use an earlier token.");
        if (_assessor.Options.RetentionDays is not > 0)
            throw new InvalidOperationException("Host retention days are unavailable.");
        int days = _assessor.Options.RetentionDays.Value;
        var now = _clock.GetUtcNow();
        var cutoff = now.AddDays(-days);
        var basis = await _assessor.CaptureBasisAsync(ct).ConfigureAwait(false);
        var selected = new List<Candidate>();
        var outcomes = new List<RetentionScopeOutcome>();
        foreach (var requested in request.Files)
        {
            ct.ThrowIfCancellationRequested();
            var path = _paths.ResolvePath(requested.RelativePath.Split('/'));
            var file = new FileInfo(path);
            var item = _assessor.Assess(file, basis);
            string? reason = null;
            if (item.Decision != MarketDataDispositionDecision.Eligible)
                reason = item.Decision.ToString();
            else if (!MatchesScope(requested, item))
                reason = "The desktop and host disagree on the symbol or data type.";
            else if (item.LastWriteUtc >= cutoff || path.Contains("critical", StringComparison.OrdinalIgnoreCase))
                reason = "Protected by the host retention policy.";
            else if (!file.Exists || item.SizeBytes != requested.SizeBytes)
                reason = "The file is missing or changed.";
            else
            {
                await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                if (!Sha256Digest.FixedEquals(requested.Sha256, await Sha256Digest.ComputeAsync(input, ct).ConfigureAwait(false))
                    || item.FileFingerprint != MarketDataDispositionAssessor.FileFingerprint(file))
                    reason = "Content or metadata changed.";
            }
            if (reason is null)
                selected.Add(new Candidate(requested, item.FileFingerprint));
            outcomes.Add(new(requested.RelativePath, reason is null ? "Eligible" : "Skipped", reason));
        }

        if (selected.Count != request.Files.Count)
            return new(null, null, outcomes);

        var token = Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            if (_pending.Count >= MaxPending)
                _pending.Remove(_pending.MinBy(pair => pair.Value.Expires).Key);
            _pending.Add(token, new Selection(actor, now.AddMinutes(10), days, basis.Fingerprint, selected));
        }
        return new(token, null, outcomes);
    }

    /// <summary>Returns null when a reviewed scope is stale or cannot be validated.</summary>
    public async Task<RetentionScopeResponse?> ExecuteAsync(
        RetentionScopeRequest request, string actor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        Validate(request);
        if (string.IsNullOrWhiteSpace(request.PreviewToken))
            throw new ArgumentException("An exact, current preview is required.");

        Selection selected;
        lock (_gate)
        {
            if (!_pending.TryGetValue(request.PreviewToken, out var match) || match.Actor != actor
                || !match.Candidates.Select(item => item.File).SequenceEqual(request.Files))
                return null;
            _pending.Remove(request.PreviewToken);
            selected = match;
        }
        if (selected.Expires <= _clock.GetUtcNow() || selected.Days != _assessor.Options.RetentionDays)
            return null;

        await _sweep.RunScopeAsync(selected, _clock, ct).ConfigureAwait(false);
        return selected.Result;
    }

    internal static bool MatchesScope(RetentionScopeFile file, MarketDataDispositionItem item)
        => !string.IsNullOrWhiteSpace(file.DataType)
            && string.Equals(item.Scope.Symbol, file.Symbol, StringComparison.OrdinalIgnoreCase)
            && MarketDataRetentionScope.ClassifyMarketDataType(item.Scope.EventType) == file.DataType;

    private void Validate(RetentionScopeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Files is not { Count: > 0 and <= MarketDataDispositionAssessor.MaxPreviewItems }
            || string.IsNullOrWhiteSpace(request.RootPath) || !Path.IsPathFullyQualified(request.RootPath)
            || !string.Equals(Path.TrimEndingDirectorySeparator(request.RootPath), _paths.RootPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("The root or requested file count is invalid.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in request.Files)
        {
            if (file is null || file.SizeBytes < 0 || !Sha256Digest.IsWellFormed(file.Sha256)
                || string.IsNullOrWhiteSpace(file.RelativePath) || file.RelativePath.Length > 1024
                || !seen.Add(file.RelativePath) || !_assessor.IsMarketDataPath(_paths.ResolvePath(file.RelativePath.Split('/'))))
                throw new ArgumentException("The retention scope contains an invalid or duplicate partition.");
        }
    }
}

internal sealed partial class MarketDataRetentionSweep
{
    internal async Task RunScopeAsync(MarketDataScopedRetention.Selection scope, TimeProvider clock, CancellationToken ct)
    {
        using var sweep = await AcquireSweepAsync(ct).ConfigureAwait(false);
        var basis = await _assessor.CaptureBasisAsync(ct).ConfigureAwait(false);
        if (basis.Fingerprint != scope.Basis || scope.Expires <= clock.GetUtcNow())
            return;

        var eligible = new List<(FileInfo, MarketDataDispositionItem)>();
        foreach (var candidate in scope.Candidates)
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(_paths.ResolvePath(candidate.File.RelativePath.Split('/')));
            var item = _assessor.Assess(file, basis);
            if (item.Decision != MarketDataDispositionDecision.Eligible || item.FileFingerprint != candidate.Stamp
                || !MarketDataScopedRetention.MatchesScope(candidate.File, item)
                || item.LastWriteUtc >= clock.GetUtcNow().AddDays(-scope.Days) || !CanLock(file.FullName))
                return;
            eligible.Add((file, item));
        }

        var policy = new MarketDataRetentionPolicyBasis(scope.Days, MarketDataRetentionPolicyAuthority.HostConfiguration,
            $"Scoped application of the host's {scope.Days}-day policy requested by {scope.Actor}.");
        await ExecuteAsync(eligible, 0, basis, policy, new MaintenanceExecution { ManualTrigger = true }, ct, scope, clock)
            .ConfigureAwait(false);
    }
}
