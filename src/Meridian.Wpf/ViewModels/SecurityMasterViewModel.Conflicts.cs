using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using ISmQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;
using ISmService = Meridian.Contracts.SecurityMaster.ISecurityMasterService;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

public sealed partial class SecurityMasterViewModel
{
    private void NotifyConflictWorkflowCommandsChanged()
    {
        RaiseConflictDerivedStateChanged();
        RaisePropertyChanged(nameof(SelectedConflictSummaryText));
        RaisePropertyChanged(nameof(CanResolveSelectedConflict));
        AcceptPrimaryConflictCommand.NotifyCanExecuteChanged();
        AcceptSecondaryConflictCommand.NotifyCanExecuteChanged();
        DismissConflictCommand.NotifyCanExecuteChanged();
        ApplyRecommendedConflictResolutionCommand.NotifyCanExecuteChanged();
        ApplyBulkRecommendedResolutionsCommand.NotifyCanExecuteChanged();
    }

    private void RaiseConflictDerivedStateChanged()
    {
        RaisePropertyChanged(nameof(ConflictSummaryText));
        RaisePropertyChanged(nameof(ConflictQueueSummaryText));
        RaisePropertyChanged(nameof(ConflictGroupCount));
        RaisePropertyChanged(nameof(HasConflictGroups));
        RaisePropertyChanged(nameof(HasSelectedConflictGroup));
        RaisePropertyChanged(nameof(HasSelectedConflictEntry));
        RaisePropertyChanged(nameof(SelectedConflictSummaryText));
        RaisePropertyChanged(nameof(SelectedConflictSeverityText));
        RaisePropertyChanged(nameof(SelectedConflictConfidenceText));
        RaisePropertyChanged(nameof(SelectedConflictImpactText));
        RaisePropertyChanged(nameof(SelectedConflictAutoResolveText));
        RaisePropertyChanged(nameof(SelectedConflictDetectedText));
        RaisePropertyChanged(nameof(ConflictFilterSummaryText));
        RaisePropertyChanged(nameof(SelectedConflictRecommendedActionText));
        RaisePropertyChanged(nameof(SelectedConflictWinnerText));
        RaisePropertyChanged(nameof(BulkPreviewSummaryText));
        RaisePropertyChanged(nameof(CanApplyRecommendedConflictResolution));
        RaisePropertyChanged(nameof(CanApplyBulkRecommendedResolutions));
        RaisePropertyChanged(nameof(AcceptPrimaryConflictLabel));
        RaisePropertyChanged(nameof(AcceptSecondaryConflictLabel));
        RaisePropertyChanged(nameof(SelectedSecurityConflictSummaryText));
        RaisePropertyChanged(nameof(SelectedTrustPostureText));
        RaisePropertyChanged(nameof(ActionInspectorLeadText));
        RaisePropertyChanged(nameof(ActionInspectorDetailText));
        RaisePropertyChanged(nameof(ActionInspectorNoActionText));
        RaisePropertyChanged(nameof(ShowFundReviewActions));
        RaisePropertyChanged(nameof(ShowReconciliationAction));
        RaisePropertyChanged(nameof(ShowCashFlowAction));
        RaisePropertyChanged(nameof(ShowReportPackAction));
        RaisePropertyChanged(nameof(ShowBackfillTradingParamsAction));
        RaisePropertyChanged(nameof(ShowAnyDownstreamAction));
        RaisePropertyChanged(nameof(HasPortfolioImpactLink));
        RaisePropertyChanged(nameof(HasLedgerImpactLink));
        RaisePropertyChanged(nameof(HasReconciliationImpactLink));
        RaisePropertyChanged(nameof(HasReportPackImpactLink));
    }

    private void AlignConflictLaneToSelectedSecurity()
    {
        if (SelectedSecurity is null || ConflictGroups.Count == 0)
        {
            return;
        }

        var matchingGroup = ConflictGroups.FirstOrDefault(group => group.SecurityId == SelectedSecurity.SecurityId);
        if (matchingGroup is null)
        {
            return;
        }

        if (SelectedConflictEntry is not null && SelectedConflictEntry.Conflict.SecurityId == matchingGroup.SecurityId)
        {
            if (SelectedConflictGroup != matchingGroup)
            {
                _suppressConflictLaneSelectionSync = true;
                try
                {
                    SelectedConflictGroup = matchingGroup;
                }
                finally
                {
                    _suppressConflictLaneSelectionSync = false;
                }
            }

            return;
        }

        _suppressConflictLaneSelectionSync = true;
        try
        {
            SelectedConflictGroup = matchingGroup;
            SelectedConflictEntry = matchingGroup.Conflicts.FirstOrDefault();
        }
        finally
        {
            _suppressConflictLaneSelectionSync = false;
        }
    }

    private void RebuildFilteredConflicts()
        => RebuildFilteredConflicts(SelectedConflict?.ConflictId);

    private void RebuildFilteredConflicts(Guid? preferredConflictId)
    {
        var nextSelectedConflict = _conflictSection.Filter(
            SelectedSecurity?.SecurityId, preferredConflictId, ShowOnlySelectedSecurityConflicts,
            ShowHighImpactConflictsOnly, ShowBulkEligibleConflictsOnly);
        ConflictFilterSummaryText = _conflictSection.FilterSummary;
        PublishBulkPreview();
        SelectedConflict = nextSelectedConflict;

        if (nextSelectedConflict is null)
        {
            UpdateSelectedConflictAssessmentState();
        }
    }

    private void RebuildRecommendedActions()
    {
        RecommendedActions.Clear();
        if (SelectedTrustSnapshot is null)
        {
            return;
        }

        var selectedConflictAssessment = GetSelectedConflictAssessment();
        if (selectedConflictAssessment is not null)
        {
            RecommendedActions.Add(SecurityMasterPresentation.CreateSelectedConflictAction(selectedConflictAssessment));
        }

        foreach (var action in SelectedTrustSnapshot.RecommendedActions
                     .Where(action => action.Kind != SecurityMasterRecommendedActionKind.ResolveSelectedConflict)
                     .OrderBy(action => SecurityMasterPresentation.GetRecommendedActionOrder(action.Kind)))
        {
            RecommendedActions.Add(action);
        }

        if (selectedConflictAssessment is null)
        {
            var defaultResolveAction = SelectedTrustSnapshot.RecommendedActions
                .FirstOrDefault(action => action.Kind == SecurityMasterRecommendedActionKind.ResolveSelectedConflict);
            if (defaultResolveAction is not null)
            {
                RecommendedActions.Insert(0, defaultResolveAction);
            }
        }

        RaisePropertyChanged(nameof(ActionInspectorLeadText));
        RaisePropertyChanged(nameof(ActionInspectorDetailText));
        RaisePropertyChanged(nameof(ActionInspectorNoActionText));
    }

    private void SyncLegacySelectionStateFromSnapshot(SecurityMasterTrustSnapshotDto snapshot)
    {
        if (SelectedSecurity?.SecurityId != snapshot.Security.SecurityId)
        {
            _suppressSelectedSecurityLoadCancellation = true;
            try
            {
                SelectedSecurity = snapshot.Security;
            }
            finally
            {
                _suppressSelectedSecurityLoadCancellation = false;
            }
        }

        _selectedEconomicDefinition = null;
        _selectedTradingParameters = null;
        _latestHistoryEvent = snapshot.History
            .OrderByDescending(item => item.EventTimestamp)
            .FirstOrDefault();

        HistoryText = SecurityMasterPresentation.BuildHistoryText(snapshot.History);

        CorporateActions.Clear();
        foreach (var action in snapshot.CorporateActions.OrderByDescending(action => action.ExDate))
        {
            CorporateActions.Add(action);
        }

        _conflictSecurityContextCache[snapshot.Security.SecurityId] = SecurityMasterPresentation.ToSecurityContext(snapshot.Security);
    }

    private void UpdateSelectedConflictAssessmentState()
    {
        var assessment = GetSelectedConflictAssessment();
        if (assessment is null)
        {
            SelectedConflictRecommendedActionText = "Select a conflict to see the recommended action.";
            SelectedConflictWinnerText = "Select a conflict to compare the current winner.";
            _selectedConflictImpactText = "Select a conflict to review downstream impact.";
            CanApplyRecommendedConflictResolution = false;
            RaisePropertyChanged(nameof(SelectedConflictImpactText));
            return;
        }

        SelectedConflictRecommendedActionText = assessment.Recommendation switch
        {
            SecurityMasterConflictRecommendationKind.DismissAsEquivalent =>
                "Dismiss as equivalent because the normalized values match.",
            SecurityMasterConflictRecommendationKind.Challenger =>
                $"Accept {assessment.ChallengerSource} because the current winning value is blank.",
            SecurityMasterConflictRecommendationKind.PreserveWinner =>
                $"Preserve {assessment.CurrentWinningSource} as the current winner.",
            _ =>
                "Manual review required before applying a resolution."
        };
        SelectedConflictWinnerText = assessment.RecommendedWinner;
        _selectedConflictImpactText = $"{assessment.ImpactSummary} {assessment.ImpactDetail}".Trim();
        CanApplyRecommendedConflictResolution = !string.IsNullOrWhiteSpace(assessment.RecommendedResolution);
        RaisePropertyChanged(nameof(SelectedConflictImpactText));
    }

    private SecurityMasterConflictAssessmentDto? GetSelectedConflictAssessment(Guid? conflictId = null)
        => _conflictSection.Assessment(conflictId ?? SelectedConflict?.ConflictId);

    private void ResetConflictFilters()
    {
        var changed = ShowOnlySelectedSecurityConflicts != true ||
                      ShowHighImpactConflictsOnly ||
                      ShowBulkEligibleConflictsOnly;

        ShowOnlySelectedSecurityConflicts = true;
        ShowHighImpactConflictsOnly = false;
        ShowBulkEligibleConflictsOnly = false;

        if (!changed)
        {
            RebuildFilteredConflicts();
        }
    }

    private void PreviewBulkRecommendedResolutions()
    {
        _conflictSection.RefreshPreview();
        PublishBulkPreview();
    }

    private void PublishBulkPreview()
    {
        BulkPreviewSummaryText = _conflictSection.Preview;
        RaisePropertyChanged(nameof(CanApplyBulkRecommendedResolutions));
        ApplyBulkRecommendedResolutionsCommand?.NotifyCanExecuteChanged();
    }

    private async Task ApplyBulkRecommendedResolutionsAsync(CancellationToken ct = default)
    {
        if (_disposed || _conflictListUnavailable || IsTrustSnapshotLoading || ct.IsCancellationRequested)
            return;

        if (string.IsNullOrWhiteSpace(ConflictOperatorText))
        {
            _notificationService.ShowNotification("Security Master", "Resolved By is required for bulk resolution.", NotificationType.Warning);
            return;
        }

        var fund = GetCurrentFundProfileId();
        if (SelectedSecurity?.SecurityId is not { } id || !_conflictSection.CanApply(id, fund))
        {
            PreviewBulkRecommendedResolutions();
            return;
        }

        var selection = _selectedSecurityLoadRevision;
        bool Current() => !_disposed && !ct.IsCancellationRequested && SelectedSecurity?.SecurityId == id &&
            string.Equals(fund, GetCurrentFundProfileId(), StringComparison.OrdinalIgnoreCase);
        try
        {
            var response = await _conflictSection.ApplyAsync(
                _workstationSecurityMasterApiClient, id, fund, ConflictOperatorText, ConflictNoteText, ct).ConfigureAwait(true);
            if (response is null || !Current() || selection != _selectedSecurityLoadRevision)
                return;

            if (!response.Success || response.Data is null)
            {
                BulkPreviewSummaryText = response.StatusCode is 401 or 403
                    ? "Permission denied. No bulk resolution was applied."
                    : "Bulk conflict resolution failed. Refresh before retrying.";
                _notificationService.ShowNotification("Security Master", BulkPreviewSummaryText, NotificationType.Error);
                return;
            }

            var result = response.Data;
            var summary = SecurityMasterConflictSectionViewModel.Describe(result);
            await RefreshOperatorWorkflowAsync(ct).ConfigureAwait(true);
            if (!Current() || selection != _selectedSecurityLoadRevision)
                return;

            await LoadSelectedTrustSnapshotAsync(id, ct).ConfigureAwait(true);
            if (!Current() || _selectedSecurityLoadRevision != selection + 1)
                return;

            ConflictNoteText = string.Empty;
            BulkPreviewSummaryText = summary;
            _notificationService.ShowNotification(
                "Security Master", summary,
                result.Resolved > 0 && result.Skipped == 0 ? NotificationType.Success : NotificationType.Warning);
        }
        catch (OperationCanceledException)
        {
            _loggingService.LogDebug("Security Master operation cancelled.", ("view", GetType().Name));
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to apply bulk Security Master resolutions", ex);
            if (Current() && selection == _selectedSecurityLoadRevision)
                _notificationService.ShowNotification("Security Master", "Bulk conflict resolution failed.", NotificationType.Error);
        }
        finally
        {
            if (!_disposed)
                NotifyConflictWorkflowCommandsChanged();
        }
    }

    private async Task ApplyRecommendedConflictResolutionAsync(CancellationToken ct = default)
    {
        if (_conflictListUnavailable)
            return;

        var assessment = GetSelectedConflictAssessment();
        if (assessment is null)
        {
            var recommendedAction = RecommendedActions
                .FirstOrDefault(action => action.Kind == SecurityMasterRecommendedActionKind.ResolveSelectedConflict && action.ConflictId.HasValue);
            assessment = recommendedAction?.ConflictId is Guid recommendedConflictId
                ? GetSelectedConflictAssessment(recommendedConflictId)
                : SelectedTrustSnapshot?.ConflictAssessments.FirstOrDefault();
        }

        if (assessment is null)
        {
            _notificationService.ShowNotification("Security Master", "No recommended conflict resolution is available.", NotificationType.Info);
            return;
        }

        if (string.IsNullOrWhiteSpace(assessment.RecommendedResolution))
        {
            _notificationService.ShowNotification("Security Master", "This conflict requires manual review.", NotificationType.Warning);
            return;
        }

        SelectedConflict = FilteredConflicts.FirstOrDefault(conflict => conflict.ConflictId == assessment.Conflict.ConflictId)
            ?? assessment.Conflict;
        await ResolveSelectedConflictAsync(assessment.RecommendedResolution, ct).ConfigureAwait(false);
    }

    private async Task<KeyValuePair<Guid, SecurityConflictSecurityContext>?[]> LoadMissingConflictContextsAsync(
        IReadOnlyList<SecurityMasterConflict> conflicts, CancellationToken ct)
    {
        // All dictionary accesses, including the SelectedSecurity setter, belong to the UI thread.
        var ids = await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => conflicts
            .Select(conflict => conflict.SecurityId)
            .Distinct()
            .Where(id => !_conflictSecurityContextCache.ContainsKey(id))
            .ToArray());
        return await Task.WhenAll(ids.Select(id => LoadConflictSecurityContextAsync(id, ct))).ConfigureAwait(false);
    }

    private async Task<KeyValuePair<Guid, SecurityConflictSecurityContext>?> LoadConflictSecurityContextAsync(
        Guid securityId,
        CancellationToken ct)
    {
        try
        {
            var detailTask = _queryService.GetByIdAsync(securityId, ct);
            if (detailTask is null)
            {
                return null;
            }

            var detail = await detailTask.ConfigureAwait(false);
            return detail is null
                ? null
                : new KeyValuePair<Guid, SecurityConflictSecurityContext>(securityId, SecurityMasterPresentation.ToSecurityContext(detail));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private void RebuildConflictLaneGroups()
    {
        var groups = OpenConflicts
            .GroupBy(conflict => conflict.SecurityId)
            .Select(group =>
            {
                var context = GetConflictSecurityContext(group.Key);
                var entries = group
                    .Select(conflict => BuildConflictLaneEntry(conflict, context))
                    .OrderByDescending(entry => entry.SeverityRank)
                    .ThenBy(entry => entry.Conflict.DetectedAt)
                    .ToArray();
                var highestSeverity = entries.FirstOrDefault();
                var groupSummary = SecurityMasterPresentation.BuildConflictGroupSummary(entries);

                return new SecurityConflictLaneGroup(
                    SecurityId: group.Key,
                    SecurityLabel: context.DisplayName,
                    SecurityIdentifier: context.PrimaryIdentifier,
                    GroupSummary: groupSummary,
                    HighestSeverityLabel: highestSeverity?.SeverityLabel ?? "Review",
                    HighestSeverityTone: highestSeverity?.SeverityTone ?? "Info",
                    SafeAutoResolveCount: entries.Count(entry => entry.IsAutoResolveSafe),
                    Conflicts: entries);
            })
            .OrderByDescending(group => group.Conflicts.FirstOrDefault()?.SeverityRank ?? 0)
            .ThenByDescending(group => group.ConflictCount)
            .ThenBy(group => group.SecurityLabel, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        ConflictGroups.Clear();
        foreach (var group in groups)
        {
            ConflictGroups.Add(group);
        }
    }

    private SecurityConflictLaneEntry BuildConflictLaneEntry(
        SecurityMasterConflict conflict,
        SecurityConflictSecurityContext context)
    {
        var assessment = SecurityMasterPresentation.AssessConflict(conflict);

        return new SecurityConflictLaneEntry(
            Conflict: conflict,
            SecurityLabel: context.DisplayName,
            SecurityIdentifier: context.PrimaryIdentifier,
            FieldLabel: SecurityMasterPresentation.FormatFieldLabel(conflict.FieldPath),
            SeverityLabel: assessment.SeverityLabel,
            SeverityTone: assessment.SeverityTone,
            SeverityRank: assessment.SeverityRank,
            ConfidenceLabel: assessment.ConfidenceLabel,
            AutoResolveHint: assessment.AutoResolveHint,
            ImpactSummary: assessment.ImpactSummary,
            ImpactDetail: assessment.ImpactDetail,
            NextStepSummary: assessment.NextStepSummary,
            RoutesToFundReview: assessment.RoutesToFundReview,
            RoutesToReconciliation: assessment.RoutesToReconciliation,
            RoutesToCashFlow: assessment.RoutesToCashFlow,
            RoutesToReportPack: assessment.RoutesToReportPack,
            RequiresTradingBackfill: assessment.RequiresTradingBackfill,
            IsAutoResolveSafe: assessment.IsAutoResolveSafe);
    }

    private SecurityConflictSecurityContext GetConflictSecurityContext(Guid securityId)
    {
        if (_conflictSecurityContextCache.TryGetValue(securityId, out var cachedContext))
        {
            return cachedContext;
        }

        if (SelectedSecurity?.SecurityId == securityId)
        {
            return SecurityMasterPresentation.ToSecurityContext(SelectedSecurity);
        }

        var shortId = securityId.ToString("N")[..8].ToUpperInvariant();
        return new SecurityConflictSecurityContext(
            DisplayName: $"Security {shortId}",
            PrimaryIdentifier: $"SecurityId {shortId}",
            AssetClass: "Unknown");
    }

    private SecurityConflictLaneEntry? GetActiveConflictContextEntry()
    {
        if (SelectedConflictEntry is not null)
        {
            return SelectedConflictEntry;
        }

        if (SelectedSecurity is not null)
        {
            return ConflictGroups
                .FirstOrDefault(group => group.SecurityId == SelectedSecurity.SecurityId)?
                .Conflicts
                .FirstOrDefault();
        }

        return SelectedConflictGroup?.Conflicts.FirstOrDefault();
    }

    private int GetSelectedSecurityConflictCount()
        => SelectedSecurity is null
            ? 0
            : OpenConflicts.Count(conflict => conflict.SecurityId == SelectedSecurity.SecurityId);

    private IReadOnlyList<string> GetMissingTradingParameterFields()
    {
        if (SelectedSecurity is null)
        {
            return [];
        }

        var missingFields = new List<string>();
        if (_selectedTradingParameters?.LotSize is null or <= 0)
        {
            missingFields.Add("lot size");
        }

        if (_selectedTradingParameters?.TickSize is null or <= 0)
        {
            missingFields.Add("tick size");
        }

        if (string.IsNullOrWhiteSpace(_selectedTradingParameters?.TradingHoursUtc))
        {
            missingFields.Add("trading hours");
        }

        if (InstrumentTypeDescriptorCatalog.RequiresContractMultiplier(SelectedAssetClass) &&
            _selectedTradingParameters?.ContractMultiplier is null or <= 0)
        {
            missingFields.Add("contract multiplier");
        }

        return missingFields;
    }

    private async Task ResolveSelectedConflictAsync(string resolution, CancellationToken ct = default)
    {
        if (!CanResolveSelectedConflict || SelectedConflict is null)
        {
            return;
        }

        var selectedSecurityId = SelectedSecurity?.SecurityId;
        var fund = GetCurrentFundProfileId();
        var revision = _selectedSecurityLoadRevision;
        var conflict = SelectedConflict;
        var note = ConflictNoteText;
        bool Current() => !_disposed && !ct.IsCancellationRequested && SelectedSecurity?.SecurityId == selectedSecurityId &&
            string.Equals(fund, GetCurrentFundProfileId(), StringComparison.OrdinalIgnoreCase);
        try
        {
            var updated = await _workflowClient
                .ResolveConflictAsync(
                    conflict.ConflictId,
                    resolution,
                    ConflictOperatorText.Trim(),
                    string.IsNullOrWhiteSpace(ConflictNoteText) ? null : ConflictNoteText.Trim(),
                    ct)
                .ConfigureAwait(true);

            if (!Current() || revision != _selectedSecurityLoadRevision)
                return;

            if (updated is null)
            {
                _notificationService.ShowNotification("Security Master", "Conflict no longer exists.", NotificationType.Warning);
                return;
            }

            if (updated.ConflictId != conflict.ConflictId || updated.SecurityId != conflict.SecurityId)
            {
                _notificationService.ShowNotification("Security Master", "The response did not match the reviewed conflict.", NotificationType.Warning);
                return;
            }

            if (SelectedConflict?.ConflictId == conflict.ConflictId && ConflictNoteText == note)
                ConflictNoteText = string.Empty;
            await RefreshOperatorWorkflowAsync(ct).ConfigureAwait(true);
            if (!Current() || revision != _selectedSecurityLoadRevision)
                return;
            if (selectedSecurityId.HasValue && updated.SecurityId == selectedSecurityId.Value)
            {
                await LoadSelectedTrustSnapshotAsync(selectedSecurityId.Value, ct).ConfigureAwait(true);
                if (!Current() || revision + 1 != _selectedSecurityLoadRevision)
                    return;
            }

            _notificationService.ShowNotification(
                "Security Master",
                resolution.Equals("Dismiss", StringComparison.OrdinalIgnoreCase)
                    ? "Conflict dismissed."
                    : "Conflict marked resolved.",
                NotificationType.Success);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to resolve Security Master conflict", ex);
            if (Current() && revision == _selectedSecurityLoadRevision)
                _notificationService.ShowNotification("Security Master", "Conflict resolution failed.", NotificationType.Error);
        }
    }
}
