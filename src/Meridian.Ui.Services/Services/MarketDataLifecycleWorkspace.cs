using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Storage.Lifecycle;

namespace Meridian.Ui.Services;

/// <summary>One file in the host's disposition preview.</summary>
public sealed record MarketDataDispositionRow(
    string RelativePath,
    string ScopeText,
    string DecisionLabel,
    bool IsEligible,
    string SizeText,
    string References,
    string Explanation);

/// <summary>One archived partition re-checked against its tier-transition receipt.</summary>
public sealed record ArchiveIntegrityRow(
    string LogicalPath,
    string ScopeText,
    string StatusLabel,
    bool IsProblem,
    bool CanOfferRetrieval,
    string Explanation);

/// <summary>One information class in the storage measurement.</summary>
public sealed record StorageUsageRow(string Label, string BytesText, string ShareText, string FilesText, string Contributors, string Description);

/// <summary>
/// Desktop presentation state for the host's market-data lifecycle: the read-only disposition
/// preview, the archive integrity check, verified archive retrieval and storage use by information
/// class. It mirrors the browser's Market-data retention safety panel over the same endpoints.
/// </summary>
/// <remarks>
/// Every answer comes from the host. Nothing here deletes or moves data. Retrieval is two steps: a
/// read-only preview of the selected archive, then a retrieval that names the receipt the preview
/// showed and needs a reason. Unknown host state (not offered, not permitted, unreadable) is shown
/// as such and never as an empty or verified result.
/// </remarks>
public sealed partial class MarketDataLifecycleWorkspace : ObservableObject
{
    private readonly IMarketDataLifecycleApi _api;
    private bool _busy;
    private string _whatIfDaysText = string.Empty;
    private string _dispositionHeadline = "Preview what retention would delete or keep.";
    private string _dispositionDetail = string.Empty;
    private string _archiveHeadline = "Check archived partitions against the hashes recorded when they were archived.";
    private string _archiveDetail = string.Empty;
    private string _usageHeadline = "Measure storage use by information class.";
    private string _usageDetail = string.Empty;
    private ArchiveIntegrityRow? _selectedArchive;
    private MarketDataArchiveRetrievalPreview? _retrievalPreview;
    private string _retrievalPreviewText = string.Empty;
    private string _retrievalRouteText = string.Empty;
    private string _retrievalReason = string.Empty;
    private string _retrievalOutcomeText = string.Empty;
    private bool _retrievalSucceeded;

    public MarketDataLifecycleWorkspace(IMarketDataLifecycleApi api)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        PreviewDispositionCommand = new AsyncRelayCommand(PreviewDispositionAsync, () => !IsBusy);
        CheckArchivesCommand = new AsyncRelayCommand(CheckArchivesAsync, () => !IsBusy);
        MeasureUsageCommand = new AsyncRelayCommand(MeasureUsageAsync, () => !IsBusy);
        PreviewRetrievalCommand = new AsyncRelayCommand(PreviewRetrievalAsync, () => !IsBusy && SelectedArchive is { CanOfferRetrieval: true });
        RetrieveCommand = new AsyncRelayCommand(RetrieveAsync, CanRetrieve);
    }

    public ObservableCollection<MarketDataDispositionRow> DispositionRows { get; } = [];
    public ObservableCollection<string> DispositionLimitations { get; } = [];
    public ObservableCollection<ArchiveIntegrityRow> ArchiveRows { get; } = [];
    public ObservableCollection<string> FailedMigrations { get; } = [];
    public ObservableCollection<string> RetrievalLimitations { get; } = [];
    public ObservableCollection<StorageUsageRow> UsageRows { get; } = [];
    public ObservableCollection<string> MarketDataBreakdown { get; } = [];
    public ObservableCollection<string> UsageLimitations { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand PreviewDispositionCommand { get; }
    public IAsyncRelayCommand CheckArchivesCommand { get; }
    public IAsyncRelayCommand MeasureUsageCommand { get; }
    public IAsyncRelayCommand PreviewRetrievalCommand { get; }
    public IAsyncRelayCommand RetrieveCommand { get; }

    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) NotifyCommands(); } }

    /// <summary>A period typed for a what-if preview. Empty uses the host's own policy.</summary>
    public string WhatIfDaysText { get => _whatIfDaysText; set => SetProperty(ref _whatIfDaysText, value ?? string.Empty); }

    public string DispositionHeadline { get => _dispositionHeadline; private set => SetProperty(ref _dispositionHeadline, value); }
    public string DispositionDetail { get => _dispositionDetail; private set => SetProperty(ref _dispositionDetail, value); }
    public string ArchiveHeadline { get => _archiveHeadline; private set => SetProperty(ref _archiveHeadline, value); }
    public string ArchiveDetail { get => _archiveDetail; private set => SetProperty(ref _archiveDetail, value); }
    public string UsageHeadline { get => _usageHeadline; private set => SetProperty(ref _usageHeadline, value); }
    public string UsageDetail { get => _usageDetail; private set => SetProperty(ref _usageDetail, value); }

    /// <summary>The archive chosen for retrieval. Changing it discards any preview of another archive.</summary>
    public ArchiveIntegrityRow? SelectedArchive
    {
        get => _selectedArchive;
        set
        {
            if (!SetProperty(ref _selectedArchive, value))
                return;
            if (_retrievalPreview is not null && !string.Equals(_retrievalPreview.LogicalPath, value?.LogicalPath, StringComparison.Ordinal))
                ClearRetrievalPreview();
            OnPropertyChanged(nameof(RetrievalHint));
            NotifyCommands();
        }
    }

    public string RetrievalHint => SelectedArchive switch
    {
        null => "Select an archived partition to preview retrieving it.",
        { CanOfferRetrieval: false } => "Retrieval is offered only for a verified archive whose original is gone.",
        _ => "Preview first. Retrieval copies the archive back to its original location; it never overwrites a file or removes the archive."
    };

    public bool HasRetrievalPreview => _retrievalPreview is not null;
    public bool RetrievalPreviewAllowsRetrieval => _retrievalPreview?.CanRetrieve == true;
    public string RetrievalPreviewText { get => _retrievalPreviewText; private set => SetProperty(ref _retrievalPreviewText, value); }
    public string RetrievalRouteText { get => _retrievalRouteText; private set => SetProperty(ref _retrievalRouteText, value); }

    /// <summary>Required. Recorded with the retrieval receipt.</summary>
    public string RetrievalReason
    {
        get => _retrievalReason;
        set { if (SetProperty(ref _retrievalReason, value ?? string.Empty)) RetrieveCommand.NotifyCanExecuteChanged(); }
    }

    public string RetrievalOutcomeText { get => _retrievalOutcomeText; private set => SetProperty(ref _retrievalOutcomeText, value); }
    public bool RetrievalSucceeded { get => _retrievalSucceeded; private set => SetProperty(ref _retrievalSucceeded, value); }

    /// <summary>Loads the preview, the archive check and the storage measurement.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await RunAsync(async token =>
        {
            await LoadDispositionAsync(token).ConfigureAwait(true);
            await LoadArchivesAsync(token).ConfigureAwait(true);
            await LoadUsageAsync(token).ConfigureAwait(true);
        }, ct).ConfigureAwait(true);
    }

    private Task PreviewDispositionAsync(CancellationToken ct) => RunAsync(LoadDispositionAsync, ct);

    private Task CheckArchivesAsync(CancellationToken ct) => RunAsync(LoadArchivesAsync, ct);

    private Task MeasureUsageAsync(CancellationToken ct) => RunAsync(LoadUsageAsync, ct);

    private async Task LoadDispositionAsync(CancellationToken ct)
    {
        int? whatIf = null;
        if (!string.IsNullOrWhiteSpace(WhatIfDaysText))
        {
            if (!int.TryParse(WhatIfDaysText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days < 1)
            {
                DispositionHeadline = "Enter a whole number of days (at least 1), or leave it empty to use the host's policy.";
                DispositionDetail = string.Empty;
                return;
            }

            whatIf = days;
        }

        var read = await _api.GetDispositionPreviewAsync(whatIf, ct).ConfigureAwait(true);
        DispositionRows.Clear();
        DispositionLimitations.Clear();
        if (!read.IsAvailable)
        {
            DispositionHeadline = Unavailable("The disposition preview", read);
            DispositionDetail = string.Empty;
            return;
        }

        var preview = read.Value!;
        DispositionHeadline = preview.EligibleCount == 0
            ? $"Retention would delete nothing: {preview.BlockedCount} expired file(s) are kept ({FormatHelpers.FormatBytes(preview.BlockedBytes)})."
            : $"Retention would delete {preview.EligibleCount} file(s) ({FormatHelpers.FormatBytes(preview.EligibleBytes)}) and keep {preview.BlockedCount} ({FormatHelpers.FormatBytes(preview.BlockedBytes)}).";
        var coverage = preview.DependencyCoverageComplete
            ? "Dependency coverage is complete."
            : "Dependency coverage is incomplete, so every expired file is kept.";
        DispositionDetail = $"{preview.Policy.Explanation} {coverage} {preview.ActiveHoldCount} active hold(s). Preview only: nothing was deleted.";
        foreach (var item in preview.Items
            .OrderBy(static item => item.Decision == MarketDataDispositionDecision.Eligible ? 1 : 0)
            .ThenBy(static item => item.RelativePath, StringComparer.Ordinal))
        {
            DispositionRows.Add(new MarketDataDispositionRow(
                item.RelativePath,
                DescribeScope(item.Scope),
                DecisionLabel(item.Decision),
                item.Decision == MarketDataDispositionDecision.Eligible,
                FormatHelpers.FormatBytes(item.SizeBytes),
                string.Join(", ", item.BlockingReferences),
                item.Explanation));
        }

        foreach (var line in preview.Limitations)
            DispositionLimitations.Add(line);
    }

    private async Task LoadArchivesAsync(CancellationToken ct)
    {
        var read = await _api.GetArchiveIntegrityAsync(ct).ConfigureAwait(true);
        var selectedPath = SelectedArchive?.LogicalPath;
        ArchiveRows.Clear();
        FailedMigrations.Clear();
        if (!read.IsAvailable)
        {
            ArchiveHeadline = Unavailable("The archive check", read);
            ArchiveDetail = string.Empty;
            SelectedArchive = null;
            return;
        }

        var report = read.Value!;
        var problems = report.MissingCount + report.AlteredCount + report.UnreadableCount;
        ArchiveHeadline = report.ArchivedPartitionCount == 0 && report.FailedTransitions.Count == 0
            ? "No archived partitions are recorded."
            : problems > 0
                ? $"{problems} archived partition(s) no longer match what was archived."
                : $"{report.VerifiedCount} archived partition(s) match their archived hash.";
        ArchiveDetail = $"{report.CheckedCount} of {report.ArchivedPartitionCount} checked. " +
            (report.UnverifiableCount > 0 ? $"{report.UnverifiableCount} copied without verification. " : string.Empty) +
            "A match shows the archive holds what was archived, not that the original observations were correct.";

        // Problems first, then unverifiable, then verified; newest first within each.
        foreach (var item in report.Items
            .OrderBy(static item => item.Status switch
            {
                MarketDataArchiveIntegrityStatus.Verified => 2,
                MarketDataArchiveIntegrityStatus.Unverifiable => 1,
                _ => 0
            })
            .ThenByDescending(static item => item.ArchivedAtUtc))
        {
            ArchiveRows.Add(new ArchiveIntegrityRow(
                item.LogicalPath,
                $"{DescribeScope(item.Scope)} · {item.TargetTier} tier{(item.SourceStillPresent ? " · original still in place" : string.Empty)}",
                ArchiveStatusLabel(item.Status),
                item.Status is MarketDataArchiveIntegrityStatus.Missing or MarketDataArchiveIntegrityStatus.Altered or MarketDataArchiveIntegrityStatus.Unreadable,
                item.Status == MarketDataArchiveIntegrityStatus.Verified && !item.SourceStillPresent,
                item.Explanation));
        }

        foreach (var failed in report.FailedTransitions)
        {
            FailedMigrations.Add($"{failed.LogicalPath} to the {failed.TargetTier} tier did not complete · " +
                (failed.SourceRetained ? "original kept" : "original not found when the failure was recorded"));
        }

        SelectedArchive = ArchiveRows.FirstOrDefault(row => string.Equals(row.LogicalPath, selectedPath, StringComparison.Ordinal));
    }

    private async Task LoadUsageAsync(CancellationToken ct)
    {
        var read = await _api.GetStorageUsageAsync(ct).ConfigureAwait(true);
        UsageRows.Clear();
        MarketDataBreakdown.Clear();
        UsageLimitations.Clear();
        if (!read.IsAvailable)
        {
            UsageHeadline = Unavailable("The storage measurement", read);
            UsageDetail = string.Empty;
            return;
        }

        var report = read.Value!;
        UsageHeadline = $"{FormatHelpers.FormatBytes(report.TotalBytes)} in {report.TotalFiles.ToString("N0", CultureInfo.InvariantCulture)} files" +
            (report.Truncated ? " (measurement stopped early; totals are lower bounds)" : string.Empty);
        var market = report.MarketData;
        UsageDetail = $"{market.LogicalPartitions.ToString("N0", CultureInfo.InvariantCulture)} market-data partition(s)." +
            (market.MultiTierPartitions > 0
                ? $" {market.MultiTierPartitions} stored in more than one tier ({FormatHelpers.FormatBytes(market.AdditionalCopyBytes)} in additional copies)."
                : string.Empty);

        foreach (var usage in report.Classes.Where(static usage => usage.Files > 0))
        {
            var share = report.TotalBytes > 0 ? (double)usage.Bytes / report.TotalBytes : 0;
            UsageRows.Add(new StorageUsageRow(
                StorageClassLabel(usage.InformationClass),
                FormatHelpers.FormatBytes(usage.Bytes),
                share.ToString("P1", CultureInfo.InvariantCulture),
                $"{usage.Files.ToString("N0", CultureInfo.InvariantCulture)} file(s)",
                string.Join(" · ", usage.Contributors.Take(5).Select(static bucket => $"{bucket.Name} {FormatHelpers.FormatBytes(bucket.Bytes)}")),
                usage.Description));
        }

        foreach (var bucket in market.ByTier)
            MarketDataBreakdown.Add($"Tier {bucket.Name}: {FormatHelpers.FormatBytes(bucket.Bytes)}");
        foreach (var bucket in market.ByAge.Where(static bucket => bucket.Files > 0))
            MarketDataBreakdown.Add($"{bucket.Name}: {FormatHelpers.FormatBytes(bucket.Bytes)}");
        foreach (var line in report.Limitations)
            UsageLimitations.Add(line);
    }

    private Task PreviewRetrievalAsync(CancellationToken ct) => RunAsync(async token =>
    {
        var selected = SelectedArchive;
        if (selected is null)
            return;
        RetrievalOutcomeText = string.Empty;
        RetrievalSucceeded = false;
        var read = await _api.PreviewArchiveRetrievalAsync(selected.LogicalPath, token).ConfigureAwait(true);
        if (!read.IsAvailable)
        {
            ClearRetrievalPreview();
            RetrievalPreviewText = Unavailable("The retrieval preview", read);
            return;
        }

        ShowRetrievalPreview(read.Value!);
    }, ct);

    private bool CanRetrieve() => !IsBusy && RetrievalReady();

    /// <summary>A retrievable preview of the selected archive and a reason; checked again inside the command.</summary>
    private bool RetrievalReady() =>
        _retrievalPreview is { CanRetrieve: true, ReceiptId: not null } preview &&
        SelectedArchive is not null &&
        string.Equals(preview.LogicalPath, SelectedArchive.LogicalPath, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(RetrievalReason);

    private Task RetrieveAsync(CancellationToken ct) => RunAsync(async token =>
    {
        if (!RetrievalReady())
            return;
        var preview = _retrievalPreview!;
        var read = await _api.RetrieveArchiveAsync(
            new MarketDataArchiveRetrievalRequest(preview.LogicalPath, preview.ReceiptId!, RetrievalReason.Trim()), token).ConfigureAwait(true);
        if (!read.IsAvailable)
        {
            RetrievalSucceeded = false;
            RetrievalOutcomeText = Unavailable("Retrieval", read) + " Nothing was written.";
            return;
        }

        var result = read.Value!;
        RetrievalSucceeded = result.Status == MarketDataArchiveRetrievalStatus.Retrieved;
        RetrievalOutcomeText = result.Status switch
        {
            MarketDataArchiveRetrievalStatus.Retrieved =>
                $"Retrieved to {result.DestinationRelativePath}. {result.Explanation} Receipt {result.RetrievalId}.",
            MarketDataArchiveRetrievalStatus.StalePreview =>
                "The archive record changed since the preview; nothing was retrieved. Review the refreshed preview below.",
            MarketDataArchiveRetrievalStatus.Refused => $"Retrieval was refused; nothing was written. {result.Explanation}",
            _ => $"Retrieval did not complete. {result.Explanation}"
        };

        if (RetrievalSucceeded)
        {
            ClearRetrievalPreview();
            RetrievalReason = string.Empty;
            await LoadArchivesAsync(token).ConfigureAwait(true);
        }
        else
        {
            ShowRetrievalPreview(result.Assessment);
        }
    }, ct);

    private void ShowRetrievalPreview(MarketDataArchiveRetrievalPreview preview)
    {
        _retrievalPreview = preview;
        RetrievalPreviewText = $"{RetrievalReadinessLabel(preview.Readiness)}: {preview.Explanation}";
        RetrievalRouteText = preview.DestinationRelativePath is null
            ? string.Empty
            : $"From {preview.ArchiveRelativePath} to {preview.DestinationRelativePath}";
        RetrievalLimitations.Clear();
        foreach (var line in preview.Limitations)
            RetrievalLimitations.Add(line);
        OnPropertyChanged(nameof(HasRetrievalPreview));
        OnPropertyChanged(nameof(RetrievalPreviewAllowsRetrieval));
        NotifyCommands();
    }

    private void ClearRetrievalPreview()
    {
        _retrievalPreview = null;
        RetrievalPreviewText = string.Empty;
        RetrievalRouteText = string.Empty;
        RetrievalLimitations.Clear();
        OnPropertyChanged(nameof(HasRetrievalPreview));
        OnPropertyChanged(nameof(RetrievalPreviewAllowsRetrieval));
        NotifyCommands();
    }

    private async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try
        {
            await work(ct).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void NotifyCommands()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        PreviewDispositionCommand.NotifyCanExecuteChanged();
        CheckArchivesCommand.NotifyCanExecuteChanged();
        MeasureUsageCommand.NotifyCanExecuteChanged();
        PreviewRetrievalCommand.NotifyCanExecuteChanged();
        RetrieveCommand.NotifyCanExecuteChanged();
    }

    private static string Unavailable<T>(string subject, LifecycleRead<T> read) where T : class => read.State switch
    {
        LifecycleReadState.NotOffered => $"{subject} is not available on this host. {read.Problem}",
        LifecycleReadState.NotPermitted => $"{subject} is not permitted. {read.Problem}",
        LifecycleReadState.Unreadable => $"{subject} cannot be shown: {read.Problem}",
        _ => $"{subject} failed: {read.Problem}"
    };

    public static string DescribeScope(MarketDataPartitionScope scope)
    {
        var what = string.Join(' ', new[] { scope.Symbol ?? "Unidentified symbol", scope.EventType }.Where(static part => !string.IsNullOrEmpty(part)));
        var period = (scope.PeriodStart, scope.PeriodEnd) switch
        {
            ({ } start, { } end) when start == end => start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ({ } start, { } end) => $"{start:yyyy-MM-dd} to {end:yyyy-MM-dd}",
            _ => "period unknown"
        };
        return $"{what} · {period}";
    }

    public static string DecisionLabel(MarketDataDispositionDecision decision) => decision switch
    {
        MarketDataDispositionDecision.Eligible => "Would be deleted",
        MarketDataDispositionDecision.BlockedByPreservationHold => "Kept: preservation hold",
        MarketDataDispositionDecision.BlockedByRetainedDependency => "Kept: retained dependent",
        MarketDataDispositionDecision.BlockedByIncompleteCoverage => "Kept: dependency coverage incomplete",
        MarketDataDispositionDecision.BlockedByUnreadableHoldRegister => "Kept: hold register unreadable",
        MarketDataDispositionDecision.BlockedByUnidentifiedScope => "Kept: partition not identified",
        _ => decision.ToString()
    };

    public static string ArchiveStatusLabel(MarketDataArchiveIntegrityStatus status) => status switch
    {
        MarketDataArchiveIntegrityStatus.Verified => "Matches archived hash",
        MarketDataArchiveIntegrityStatus.Missing => "Archived copy missing",
        MarketDataArchiveIntegrityStatus.Altered => "Changed since archived",
        MarketDataArchiveIntegrityStatus.Unreadable => "Cannot be read",
        MarketDataArchiveIntegrityStatus.Unverifiable => "Copied without verification",
        _ => status.ToString()
    };

    public static string RetrievalReadinessLabel(MarketDataArchiveRetrievalReadiness readiness) => readiness switch
    {
        MarketDataArchiveRetrievalReadiness.Retrievable => "Can be retrieved",
        MarketDataArchiveRetrievalReadiness.AlreadyAvailable => "Already in place",
        MarketDataArchiveRetrievalReadiness.NoArchiveRecorded => "No archive recorded",
        MarketDataArchiveRetrievalReadiness.ArchiveMissing => "Archived copy missing",
        MarketDataArchiveRetrievalReadiness.ArchiveAltered => "Archive changed since archived",
        MarketDataArchiveRetrievalReadiness.ArchiveUnreadable => "Archive cannot be read",
        MarketDataArchiveRetrievalReadiness.ArchiveUnverifiable => "Archive was not verified",
        MarketDataArchiveRetrievalReadiness.DestinationNotPermitted => "Original location not permitted",
        MarketDataArchiveRetrievalReadiness.UnsupportedRepresentation => "Original format not supported",
        _ => readiness.ToString()
    };

    public static string StorageClassLabel(StoredInformationClass informationClass) => informationClass switch
    {
        StoredInformationClass.MarketData => "Market data",
        StoredInformationClass.FinancialAndOperationalRecords => "Financial and operational records",
        StoredInformationClass.LifecycleEvidence => "Lifecycle evidence",
        StoredInformationClass.WriteAheadLog => "Write-ahead logs",
        StoredInformationClass.SystemState => "System state",
        _ => "Other files in the market-data area"
    };
}
