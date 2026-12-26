using System.Collections.ObjectModel;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Projects the server's assessment onto one selection. A filter can remove
/// eligible rows from the request but cannot grant eligibility to another row.
/// </summary>
internal sealed class SecurityMasterConflictSectionViewModel
{
    public ObservableCollection<SecurityMasterConflict> OpenConflicts { get; } = new();
    public ObservableCollection<SecurityConflictLaneGroup> ConflictGroups { get; } = new();
    public ObservableCollection<SecurityMasterSourceCandidateDto> ProvenanceCandidates { get; } = new();
    public ObservableCollection<SecurityMasterConflict> FilteredConflicts { get; } = new();
    public ObservableCollection<SecurityMasterRecommendedActionDto> RecommendedActions { get; } = new();
    public ObservableCollection<SecurityMasterImpactLinkDto> DownstreamImpactLinks { get; } = new();

    private readonly Dictionary<Guid, SecurityMasterConflictAssessmentDto> _assessments = new();
    private SecurityMasterTrustSnapshotDto? _snapshot;
    private CancellationTokenSource? _pending;
    private long _revision;

    public string FilterSummary { get; private set; } = string.Empty;
    public string Preview { get; private set; } = string.Empty;

    public SecurityMasterConflictAssessmentDto? Assessment(Guid? id)
        => id is { } key ? _assessments.GetValueOrDefault(key) : null;

    public void CancelPending()
    {
        ++_revision;
        _pending?.Cancel();
    }

    public void SetSnapshot(SecurityMasterTrustSnapshotDto? snapshot)
    {
        CancelPending();
        _snapshot = snapshot;
        _assessments.Clear();
        if (snapshot is null)
            return;

        foreach (var assessment in snapshot.ConflictAssessments)
            _assessments.Add(assessment.Conflict.ConflictId, assessment);
    }

    public static bool MatchesSelection(SecurityMasterTrustSnapshotDto snapshot, Guid securityId, string? fund)
    {
        if (snapshot.SecurityId != securityId || snapshot.Security.SecurityId != securityId
            || snapshot.Identity.SecurityId != securityId || !MatchesImpact(snapshot.DownstreamImpact, fund)
            || (snapshot.InstrumentPassport is { } passport && !MatchesPassport(passport, securityId, fund)))
            return false;

        var ids = new HashSet<Guid>();
        return snapshot.ConflictAssessments.All(row =>
            row.Conflict.SecurityId == securityId && row.Conflict.ConflictId != Guid.Empty && ids.Add(row.Conflict.ConflictId));
    }

    public static bool MatchesPassport(InstrumentPassportDto passport, Guid securityId, string? fund)
    {
        if (passport.SecurityId != securityId || passport.Identity.SecurityId != securityId
            || !MatchesImpact(passport.Usage, fund))
            return false;

        return passport.OperatingModel is not { } model
            || (model.SecurityId == securityId && MatchesFund(model.FundProfileId, fund)
                && model.EntitlementApplicability.All(row =>
                    (row.SecurityId is null || row.SecurityId == securityId) && MatchesFund(row.FundProfileId, fund)));
    }

    private static bool MatchesImpact(SecurityMasterDownstreamImpactDto impact, string? fund) =>
        (!impact.IsScoped || !string.IsNullOrWhiteSpace(impact.FundProfileId))
        && MatchesFund(impact.FundProfileId, fund);

    private static bool MatchesFund(string? binding, string? fund) =>
        string.IsNullOrWhiteSpace(binding) || string.Equals(binding.Trim(), fund?.Trim(), StringComparison.OrdinalIgnoreCase);

    public SecurityMasterConflict? Filter(Guid? securityId, Guid? preferredId, bool selectedOnly, bool highOnly, bool bulkOnly)
    {
        IEnumerable<SecurityMasterConflict> source = _snapshot?.ConflictAssessments.Select(row => row.Conflict)
            ?? OpenConflicts;
        if (selectedOnly && securityId.HasValue)
            source = source.Where(row => row.SecurityId == securityId);

        var candidates = source.ToArray();
        var filtered = candidates
            .Where(row => !highOnly || Assessment(row.ConflictId)?.ImpactSeverity == SecurityMasterImpactSeverity.High)
            .Where(row => !bulkOnly || Assessment(row.ConflictId)?.IsBulkEligible == true)
            .OrderByDescending(row => SecurityMasterPresentation.GetImpactSeverityRank(
                Assessment(row.ConflictId)?.ImpactSeverity ?? SecurityMasterImpactSeverity.Unknown))
            .ThenByDescending(row => row.DetectedAt)
            .ToArray();
        FilteredConflicts.Clear();
        foreach (var row in filtered)
            FilteredConflicts.Add(row);

        FilterSummary = BuildConflictFilterSummary(candidates.Length, filtered.Length, selectedOnly, highOnly, bulkOnly);
        RefreshPreview();
        return filtered.FirstOrDefault(row => row.ConflictId == preferredId) ?? filtered.FirstOrDefault();
    }

    private SecurityMasterConflictAssessmentDto[] Visible()
    {
        if (_snapshot is null || FilteredConflicts.Count == 0)
            return [];
        var ids = FilteredConflicts.Select(row => row.ConflictId).ToHashSet();
        return _snapshot.ConflictAssessments.Where(row => ids.Contains(row.Conflict.ConflictId)).ToArray();
    }

    public void RefreshPreview()
    {
        if (_snapshot is null)
        {
            Preview = "Load a selected security to preview low-risk bulk resolutions.";
            return;
        }

        var rows = Visible();
        if (rows.Length == 0)
        {
            Preview = "No conflicts match the current filters.";
            return;
        }

        var eligible = rows.Count(row => row.IsBulkEligible);
        var reason = rows.Where(row => !row.IsBulkEligible)
            .Select(row => row.BulkIneligibilityReason).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        Preview = $"{eligible} of {rows.Length} filtered conflict(s) qualify for low-risk bulk assist.";
        if (!string.IsNullOrWhiteSpace(reason))
            Preview += $" {reason}";
    }

    public bool CanApply(Guid? securityId, string? fund)
        => _pending is null && _snapshot is { DownstreamImpact.IsScoped: true } snapshot &&
           securityId == snapshot.SecurityId && !string.IsNullOrWhiteSpace(fund) &&
           string.Equals(fund.Trim(), snapshot.DownstreamImpact.FundProfileId, StringComparison.OrdinalIgnoreCase) &&
           Visible().Any(row => row.IsBulkEligible);

    public async Task<ApiResponse<BulkResolveSecurityMasterConflictsResult>?> ApplyAsync(
        Meridian.Wpf.Services.IWorkstationSecurityMasterApiClient client, Guid? securityId, string? fund, string actor, string? note,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(actor) || !CanApply(securityId, fund))
            return null;

        var revision = _revision;
        var request = new BulkResolveSecurityMasterConflictsRequest(
            ConflictIds: Visible().Where(row => row.IsBulkEligible).Select(row => row.Conflict.ConflictId).ToArray(),
            ResolvedBy: actor.Trim(), Reason: string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            FundProfileId: fund!.Trim());
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pending = pending;
        try
        {
            var response = await client.BulkResolveConflictsAsync(request, pending.Token).ConfigureAwait(true);
            return revision == _revision && !pending.IsCancellationRequested ? response : null;
        }
        finally
        {
            _pending = null;
        }
    }

    public static string Describe(BulkResolveSecurityMasterConflictsResult result)
    {
        var summary = $"{result.Resolved} of {result.Requested} requested conflict(s) resolved.";
        if (result.Skipped == 0)
            return summary;
        var detail = string.Join(" · ", result.SkippedReasons.Values.Take(2));
        return $"{summary} {result.Skipped} skipped. {detail}".TrimEnd();
    }

    private static string BuildConflictFilterSummary(int baseCount, int filteredCount, bool selectedOnly, bool highOnly, bool bulkOnly)
    {
        var activeFilters = new List<string>();
        if (selectedOnly)
        {
            activeFilters.Add("selected security");
        }

        if (highOnly)
        {
            activeFilters.Add("high impact");
        }

        if (bulkOnly)
        {
            activeFilters.Add("bulk eligible");
        }

        var filterText = activeFilters.Count == 0
            ? "all open conflicts"
            : string.Join(", ", activeFilters);

        return filteredCount == 0
            ? $"No conflicts match the current filter set ({filterText})."
            : $"{filteredCount} of {baseCount} conflict(s) shown for {filterText}.";
    }
}
