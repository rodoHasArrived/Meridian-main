using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.CashFlows;
using Meridian.Ui.Services.Services.SecurityMaster;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels.SecurityMaster;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Desktop parity for the Security Master passport governed-write editor. Mirrors the browser editor's
/// lifecycle rules over the same command DTOs — there are no WPF-local governance rules; the server
/// re-validates every transition. The acting principal is server-derived, so the desktop posts the
/// business fields only and leaves identity to the session.
/// </summary>
public sealed partial class SecurityPassportEditorViewModel : BindableBase
{
    private readonly IWorkstationSecurityMasterApiClient _client;
    private int _passportGeneration;
    private readonly IWorkstationContractualCashFlowApiClient? _cashFlowClient;
    private CashFlows.ContractualCashFlowScenarioViewModel? _cashFlowScenarios;

    public SecurityPassportEditorViewModel(IWorkstationSecurityMasterApiClient client, IWorkstationContractualCashFlowApiClient? cashFlowClient = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _cashFlowClient = cashFlowClient;
    }

    /// <summary>
    /// Navigation hook. The shell sets this when the editor is opened contextually for a selected
    /// passport (e.g. from the Security Master page); a <see cref="SecurityPassportEditorParameter"/>
    /// hydrates the editor identity and optimistic-concurrency token. Opening the route without a
    /// parameter (command palette) leaves the editor unloaded and every governed write disabled.
    /// </summary>
    public object? Parameter
    {
        set
        {
            if (value is SecurityPassportEditorParameter context)
            {
                LoadPassportContext(context);
            }
        }
    }

    private void LoadPassportContext(SecurityPassportEditorParameter context)
    {
        _passportGeneration++;
        IsNewSecurity = context.IsNewSecurity;
        SecurityId = context.SecurityId;
        Version = context.Version;
        Symbol = context.Symbol ?? string.Empty;
        AssetClass = context.AssetClass;
        TrustPosture = context.TrustPosture;
        FundProfileId = context.FundProfileId;

        // A freshly-loaded passport has no working revision unless the launch names one (the review inbox
        // opens a colleague's pending revision so the reviewer can approve, publish or discard it).
        RevisionId = context.RevisionId is { } revisionId && revisionId != Guid.Empty ? revisionId : null;
        RevisionState = RevisionId is null ? null : context.RevisionState;
        BannerText = null;
        BannerIsError = false;

        // The editor instance is reused across contextual launches, so clear every write input — a
        // prior security's draft, conflict, or approval data must never post against this passport.
        ResetWriteInputs();
        WorkflowId = context.WorkflowId;

        var subject = string.IsNullOrWhiteSpace(Symbol) ? SecurityId.ToString("D") : Symbol;
        StatusText = SecurityId == Guid.Empty
            ? string.Empty
            : IsNewSecurity
                ? $"Reviewing the proposed security {subject}; it is {RevisionState?.ToString() ?? "pending"}."
            : RevisionId is { } opened
                ? $"Editing {subject} at v{Version}; revision {opened:D} is {RevisionState?.ToString() ?? "pending"}."
                : $"Editing {subject} at v{Version}.";

        // Bond and CD passports get the same calculated analytics and convention-migration review the
        // browser Evidence tab offers, over the shared contracts; other asset classes show nothing.
        var carriesBondCoupon = SecurityId != Guid.Empty
            && SecurityAssetClassCatalog.GetOrDefault(AssetClass).CarriesBondCouponStructure;
        BondAnalytics = carriesBondCoupon ? new BondAnalyticsViewModel(_client, SecurityId, Version) : null;
        BondMigration = carriesBondCoupon ? new BondMigrationPreviewViewModel(_client, SecurityId, Version) : null;
        BondPositionValuation?.Dispose();
        BondPositionValuation = carriesBondCoupon ? new BondPositionValuationViewModel(_client, SecurityId) : null;
        // Every security may be projected; the server resolves the contract or returns blockers.
        CashFlowScenarios = _cashFlowClient is not null && !IsNewSecurity && SecurityId != Guid.Empty
            ? new CashFlows.ContractualCashFlowScenarioViewModel(_cashFlowClient, ContractualCashFlowSubjectKinds.Security, SecurityId,
                string.IsNullOrWhiteSpace(Symbol) ? SecurityId.ToString("D") : Symbol)
            : null;
        _ = CashFlowScenarios?.RefreshRunsCommand.ExecuteAsync(null);

        _ = LoadSchemaAsync(AssetClass);
    }

    private BondAnalyticsViewModel? _bondAnalytics;
    private BondMigrationPreviewViewModel? _bondMigration;
    private BondPositionValuationViewModel? _bondPositionValuation;

    /// <summary>Shared retained-position valuation and accounting explanation, without local financial calculation.</summary>
    public BondPositionValuationViewModel? BondPositionValuation
    {
        get => _bondPositionValuation;
        private set => SetProperty(ref _bondPositionValuation, value);
    }

    /// <summary>Calculated bond analytics for Bond/CD passports; null for every other asset class.</summary>
    public BondAnalyticsViewModel? BondAnalytics
    {
        get => _bondAnalytics;
        private set { if (SetProperty(ref _bondAnalytics, value)) OnPropertyChanged(nameof(HasBondTools)); }
    }

    /// <summary>Hash-bound convention migration preview for Bond/CD passports; null otherwise.</summary>
    public BondMigrationPreviewViewModel? BondMigration
    {
        get => _bondMigration;
        private set { if (SetProperty(ref _bondMigration, value)) OnPropertyChanged(nameof(HasBondTools)); }
    }

    public bool HasBondTools => BondAnalytics is not null;

    /// <summary>Cash-flow scenario workbench (web-UI parity); null when the host registers no cash-flow client.</summary>
    public CashFlows.ContractualCashFlowScenarioViewModel? CashFlowScenarios
    {
        get => _cashFlowScenarios;
        private set { if (SetProperty(ref _cashFlowScenarios, value)) OnPropertyChanged(nameof(HasCashFlowScenarios)); }
    }

    public bool HasCashFlowScenarios => CashFlowScenarios is not null;

    private CancellationTokenSource? _schemaLoad;

    /// <summary>
    /// Loads the asset-class registry definition that the term picker is built from. A failed or
    /// missing schema leaves the free-text field path in place.
    /// </summary>
    public async Task LoadSchemaAsync(string? assetClass)
    {
        _schemaLoad?.Cancel();
        _schemaLoad = new CancellationTokenSource();
        var ct = _schemaLoad.Token;
        SchemaFields.Clear();
        SelectedSchemaField = null;
        if (string.IsNullOrWhiteSpace(assetClass))
        {
            return;
        }

        try
        {
            var definition = await _client.GetAssetClassDefinitionAsync(assetClass, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            foreach (var field in SecurityAssetTermFormModel.PickableFields(definition))
            {
                SchemaFields.Add(field);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            SchemaFields.Clear();
        }

        OnPropertyChanged(nameof(HasSchemaFields));
    }

    /// <summary>Clears every field-edit, historical-window, source-conflict, and approval write input to its default.</summary>
    private void ResetWriteInputs()
    {
        FieldPath = string.Empty;
        NewValue = null;
        EffectiveFrom = null;
        Justification = string.Empty;
        ConflictId = null;
        ChosenWinnerSource = string.Empty;
        ConflictReason = string.Empty;
        AcknowledgePolicyDeviation = false;
        WorkflowId = null;
        ExpectedWorkflowVersion = 0;
        Reviewer = string.Empty;
        ReportPackId = string.Empty;
        ResetWindowInputs();
    }

    // ── Header / identity ────────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadedPassport))]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResolveConflictCommand))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    [NotifyCanExecuteChangedFor(nameof(PublishCommand))]
    [NotifyCanExecuteChangedFor(nameof(DiscardRevisionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateImpactEvidenceCommand))]
    private Guid _securityId;

    [ObservableProperty] private string _symbol = string.Empty;
    [ObservableProperty] private string? _assetClass;
    [ObservableProperty] private string? _trustPosture;
    [ObservableProperty] private string? _fundProfileId;

    /// <summary>The loaded passport version, used as the optimistic-concurrency token.</summary>
    [ObservableProperty] private long _version;

    // ── Working revision ──────────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DiscardRevisionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateImpactEvidenceCommand))]
    private Guid? _revisionId;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    [NotifyCanExecuteChangedFor(nameof(PublishCommand))]
    [NotifyCanExecuteChangedFor(nameof(DiscardRevisionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateImpactEvidenceCommand))]
    private SecurityMasterRevisionStateDto? _revisionState;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResolveConflictCommand))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    [NotifyCanExecuteChangedFor(nameof(PublishCommand))]
    [NotifyCanExecuteChangedFor(nameof(DiscardRevisionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CreateImpactEvidenceCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBanner))]
    private string? _bannerText;

    [ObservableProperty] private bool _bannerIsError;

    public bool HasBanner => !string.IsNullOrWhiteSpace(BannerText);

    // ── Field-edit inputs ─────────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    private string _fieldPath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SchemaValueError))]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    private string? _newValue;

    // ── Schema-driven term picker ─────────────────────────────────────────────
    /// <summary>The scalar-editable terms of the passport's asset class, from the registry.</summary>
    public ObservableCollection<SecurityAssetTermFieldDefinitionDto> SchemaFields { get; } = new();

    public bool HasSchemaFields => SchemaFields.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SchemaValueChoices))]
    [NotifyPropertyChangedFor(nameof(HasSchemaValueChoices))]
    [NotifyPropertyChangedFor(nameof(SchemaValueError))]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    private SecurityAssetTermFieldDefinitionDto? _selectedSchemaField;

    /// <summary>Typing a different field path detaches the picked term so its rules stop applying.</summary>
    partial void OnFieldPathChanged(string value)
    {
        if (SelectedSchemaField is not null
            && !string.Equals(SelectedSchemaField.FieldPath, value?.Trim(), StringComparison.Ordinal))
        {
            SelectedSchemaField = null;
        }
    }

    /// <summary>Picking a term fills the governed field path and clears a value typed for another term.</summary>
    partial void OnSelectedSchemaFieldChanged(SecurityAssetTermFieldDefinitionDto? value)
    {
        if (value is not null)
        {
            FieldPath = value.FieldPath;
            NewValue = null;
        }
    }

    public IReadOnlyList<string> SchemaValueChoices => SecurityAssetTermFormModel.ValueChoices(SelectedSchemaField);

    public bool HasSchemaValueChoices => SchemaValueChoices.Count > 0;

    /// <summary>Client-side pre-check of the value against the selected term; the server stays authoritative.</summary>
    public string? SchemaValueError => SecurityAssetTermFormModel.Validate(SelectedSchemaField, NewValue);
    [ObservableProperty] private DateTime? _effectiveFrom;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveDraftCommand))]
    private string _justification = string.Empty;

    // ── Approval inputs ───────────────────────────────────────────────────────
    [ObservableProperty] private Guid? _workflowId;
    [ObservableProperty] private long _expectedWorkflowVersion;
    [ObservableProperty] private string _reviewer = string.Empty;
    [ObservableProperty] private string _reportPackId = string.Empty;

    // ── Source-conflict resolution inputs ─────────────────────────────────────
    // Governed Accept/Override over the same passport stream: the operator picks a winning source for
    // an open conflict. Choosing a winner other than the policy default requires acknowledging the
    // deviation, which is retained as the audited artifact (the server re-validates this).
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResolveConflictCommand))]
    private Guid? _conflictId;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResolveConflictCommand))]
    private string _chosenWinnerSource = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResolveConflictCommand))]
    private string _conflictReason = string.Empty;

    [ObservableProperty] private bool _acknowledgePolicyDeviation;

    // ── Command guards ────────────────────────────────────────────────────────
    // A passport must be loaded (non-empty security identity) before any governed write is allowed.
    // The editor can be opened from shell navigation without a passport context; in that state every
    // write stays disabled so an all-zero security id is never posted.
    public bool HasLoadedPassport => SecurityId != Guid.Empty;

    /// <summary>A working revision that is still editable (not a terminal published/rejected session).</summary>
    private bool HasActiveRevision =>
        RevisionId is not null
        && RevisionState is SecurityMasterRevisionStateDto.Draft
            or SecurityMasterRevisionStateDto.Submitted
            or SecurityMasterRevisionStateDto.Approved;

    /// <summary>
    /// True when the editor holds a still-editable revision or any unsaved operator input. A host reusing
    /// this editor across contextual launches must not silently discard such work by re-hydrating; a
    /// terminal published/rejected session is not preserve-worthy.
    /// </summary>
    public bool HasUnsavedWork =>
        HasActiveRevision
        || !string.IsNullOrWhiteSpace(FieldPath)
        || !string.IsNullOrWhiteSpace(NewValue)
        || EffectiveFrom is not null
        || !string.IsNullOrWhiteSpace(Justification)
        || ConflictId is not null
        || !string.IsNullOrWhiteSpace(ChosenWinnerSource)
        || !string.IsNullOrWhiteSpace(ConflictReason)
        || AcknowledgePolicyDeviation
        || WorkflowId is not null
        || !string.IsNullOrWhiteSpace(Reviewer)
        || !string.IsNullOrWhiteSpace(ReportPackId)
        || HasUnsavedWindowInput;

    private bool CanSaveDraft()
        => HasLoadedPassport
           && !IsNewSecurity
           && !IsBusy
           && !string.IsNullOrWhiteSpace(FieldPath)
           && !string.IsNullOrWhiteSpace(Justification)
           && SchemaValueError is null;

    private bool CanResolveConflict()
        => HasLoadedPassport
           && !IsBusy
           && ConflictId is { } id && id != Guid.Empty
           && !string.IsNullOrWhiteSpace(ChosenWinnerSource)
           && !string.IsNullOrWhiteSpace(ConflictReason);

    private bool CanSubmit() => HasLoadedPassport && !IsBusy && RevisionState == SecurityMasterRevisionStateDto.Draft;

    private bool CanApprove() => HasLoadedPassport && !IsBusy && RevisionState == SecurityMasterRevisionStateDto.Submitted && !CorrectionEndIsUnseen;

    private bool CanPublish() => HasLoadedPassport && !IsBusy && RevisionState == SecurityMasterRevisionStateDto.Approved && !CorrectionEndIsUnseen;

    /// <summary>Same eligibility as the browser inbox: an abandoned Draft or a gate-rejected Submitted revision.</summary>
    private bool CanDiscardRevision()
        => HasLoadedPassport
           && !IsBusy
           && RevisionId is { } id && id != Guid.Empty
           && RevisionState is { } state && SecurityMasterReviewQueuePresentation.CanDiscard(state);

    // ── Commands ──────────────────────────────────────────────────────────────
    [RelayCommand(CanExecute = nameof(CanSaveDraft))]
    private async Task SaveDraftAsync(CancellationToken ct)
    {
        await RunAsync("Saving draft…", () =>
        {
            var request = new UpdateSecurityFieldRequest(
                SecurityId: SecurityId,
                ExpectedVersion: Version,
                FieldPath: FieldPath.Trim(),
                NewValue: NewValue,
                EffectiveFrom: EffectiveFrom.HasValue
                    ? new DateTimeOffset(DateTime.SpecifyKind(EffectiveFrom.Value, DateTimeKind.Utc))
                    : DateTimeOffset.UtcNow,
                Actor: string.Empty,
                Justification: Justification.Trim(),
                FundProfileId: FundProfileId);
            return _client.UpdateFieldAsync(SecurityId, request, ct);
        }, ApplyEditResult, ct);
    }

    [RelayCommand(CanExecute = nameof(CanResolveConflict))]
    private async Task ResolveConflictAsync(CancellationToken ct)
    {
        await RunAsync("Resolving source conflict…", () =>
        {
            var request = new ResolveSourceConflictRequest(
                SecurityId: SecurityId,
                ConflictId: ConflictId ?? Guid.Empty,
                ExpectedVersion: Version,
                ChosenWinnerSource: ChosenWinnerSource.Trim(),
                Actor: string.Empty,
                Reason: ConflictReason.Trim(),
                AcknowledgePolicyDeviation: AcknowledgePolicyDeviation);
            return _client.ResolveConflictAsync(SecurityId, request, ct);
        }, ApplyConflictResolutionResult, ct);
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync(CancellationToken ct)
    {
        await RunAsync("Submitting for approval…", () =>
        {
            var request = new SubmitSecurityMasterRevisionRequest(
                SecurityId: SecurityId,
                RevisionId: RevisionId ?? Guid.Empty,
                Actor: string.Empty,
                Note: null,
                FundProfileId: FundProfileId,
                WorkflowId: WorkflowId,
                ExpectedWorkflowVersion: ExpectedWorkflowVersion,
                Reviewer: string.IsNullOrWhiteSpace(Reviewer) ? null : Reviewer.Trim(),
                ReportPackId: string.IsNullOrWhiteSpace(ReportPackId) ? null : ReportPackId.Trim());
            return _client.SubmitRevisionAsync(SecurityId, request, ct);
        }, ApplyLifecycleResult, ct);
    }

    [RelayCommand(CanExecute = nameof(CanApprove))]
    private async Task ApproveAsync(CancellationToken ct)
    {
        await RunAsync("Approving…", () =>
        {
            var request = new ApproveSecurityMasterRevisionRequest(
                SecurityId: SecurityId,
                RevisionId: RevisionId ?? Guid.Empty,
                WorkflowId: WorkflowId ?? Guid.Empty,
                ExpectedWorkflowVersion: ExpectedWorkflowVersion,
                Actor: string.Empty,
                Reviewer: string.Empty,
                Rationale: string.IsNullOrWhiteSpace(Justification) ? "Approved via passport workbench." : Justification.Trim(),
                ReportPackId: string.IsNullOrWhiteSpace(ReportPackId) ? string.Empty : ReportPackId.Trim())
            {
                ImpactReceiptId = ImpactReceiptId,
                AcknowledgedGovernsUntil = AcknowledgedGovernsUntil
            };
            return _client.ApproveRevisionAsync(SecurityId, request, ct);
        }, ApplyLifecycleResult, ct);
    }

    [RelayCommand(CanExecute = nameof(CanPublish))]
    private async Task PublishAsync(CancellationToken ct)
    {
        await RunAsync("Publishing…", () =>
        {
            var request = new PublishSecurityMasterRevisionRequest(
                SecurityId: SecurityId,
                RevisionId: RevisionId ?? Guid.Empty,
                Actor: string.Empty,
                ApproverActor: string.Empty)
            {
                // The server reuses the receipt retained with the approval when none is named.
                ImpactReceiptId = ImpactReceiptId,
                AcknowledgedGovernsUntil = AcknowledgedGovernsUntil
            };
            return _client.PublishRevisionAsync(SecurityId, request, ct);
        }, ApplyPublishResult, ct, requireCompleteResponse: true);
    }

    [RelayCommand(CanExecute = nameof(CanDiscardRevision))]
    private async Task DiscardRevisionAsync(CancellationToken ct)
    {
        await RunAsync("Discarding revision…", () =>
        {
            var request = new DiscardSecurityMasterRevisionRequest(
                SecurityId: SecurityId,
                RevisionId: RevisionId ?? Guid.Empty,
                Actor: string.Empty,
                Reason: string.IsNullOrWhiteSpace(Justification) ? "Discarded from the passport editor." : Justification.Trim());
            return _client.DiscardRevisionAsync(SecurityId, request, ct);
        }, ApplyDiscardResult, ct);
    }

    // ── Result handling ───────────────────────────────────────────────────────
    // A field edit returns the passport stream version (the optimistic-concurrency token).
    private void ApplyEditResult(SecurityMasterEditResultDto result)
    {
        RevisionId = result.RevisionId;
        RevisionState = result.State;
        Version = result.NewVersion;
        StatusText = $"Revision {result.State} at v{result.NewVersion}.";
    }

    // A workflow-backed submit/approve returns the operations-approval *workflow* version, not the
    // passport version. Store it as the next ExpectedWorkflowVersion so the following gate command
    // matches, and leave the passport Version (the optimistic token) untouched.
    private void ApplyLifecycleResult(SecurityMasterEditResultDto result)
    {
        RevisionId = result.RevisionId;
        RevisionState = result.State;
        ExpectedWorkflowVersion = result.NewVersion;
        StatusText = $"Revision {result.State} (approval workflow v{result.NewVersion}).";
    }

    // Resolving a source conflict is a passport-level governed write (Accept/Override over the same
    // stream); it advances the passport version but does not touch the draft revision lifecycle.
    private void ApplyConflictResolutionResult(SecurityMasterConflictResolutionDto result)
    {
        Version = result.NewVersion;
        if (result.PendingRevisionId is { } pendingRevisionId && pendingRevisionId != Guid.Empty)
        {
            // Review D3 "Use B": the chosen source's value is not the current one, so the server staged a
            // governed draft carrying it instead of refusing. The conflict stays open and resolves to the
            // chosen source when that draft is approved and published, so adopt it as the working revision.
            RevisionId = pendingRevisionId;
            RevisionState = SecurityMasterRevisionStateDto.Draft;
            ConflictId = null;
            ChosenWinnerSource = string.Empty;
            ConflictReason = string.Empty;
            AcknowledgePolicyDeviation = false;
            StatusText = $"Staged draft {pendingRevisionId:D} adopting {result.ChosenWinnerSource}'s value. "
                + "The conflict resolves to that source when the draft is approved and published.";
            return;
        }

        // The conflict is resolved (a terminal passport-level write); clear its inputs so the completed
        // request is not treated as preserve-worthy work and cannot re-execute against the new version.
        ConflictId = null;
        ChosenWinnerSource = string.Empty;
        ConflictReason = string.Empty;
        AcknowledgePolicyDeviation = false;
        StatusText = result.IsPolicyDeviation
            ? $"Conflict resolved to {result.ChosenWinnerSource} (policy deviation from {result.PolicyWinnerSource}) at v{result.NewVersion}."
            : $"Conflict resolved to {result.ChosenWinnerSource} at v{result.NewVersion}.";
    }

    // Discard withdraws the working revision (it comes back Rejected). Field inputs stay, so the operator
    // can stage a corrected value once the field is free.
    private void ApplyDiscardResult(SecurityMasterEditResultDto result)
    {
        RevisionId = null;
        RevisionState = result.State;
        WorkflowId = null;
        ExpectedWorkflowVersion = 0;
        StatusText = $"Revision {result.RevisionId:D} discarded; the field is free to stage again.";
    }

    private void ApplyPublishResult(SecurityPublicationReceipt result)
    {
        if (result.SecurityId != SecurityId || result.RevisionId != RevisionId || result.NewVersion < 0)
        {
            StatusText = string.Empty;
            SetErrorBanner("Could not confirm publication of this revision. Check its history before retrying.");
            return;
        }

        Version = result.NewVersion;
        // Publishing completes the session: drop the working revision and clear every write input so the
        // editor reflects a clean, current passport. This keeps the just-published edit from being
        // re-staged, and lets a reused editor re-hydrate to the new version instead of preserving it.
        RevisionId = null;
        RevisionState = SecurityMasterRevisionStateDto.Published;
        ResetWriteInputs();
        var decision = result.RestatementRequired switch
        {
            true => "Restatement required." + (result.RestatementCandidates?.Count switch
            {
                1 => " 1 report pack proposed for review.",
                int count when count > 1 => $" {count} report packs proposed for review.",
                _ => string.Empty
            }) + " Review the affected period in Reporting.",
            false => "No restatement required.",
            null => "Restatement status unavailable. Review the affected period in Reporting."
        };
        StatusText = $"Published at v{result.NewVersion}. {decision}";
    }

    private async Task RunAsync<T>(string busyText, Func<Task<ApiResponse<T>>> action, Action<T> onSuccess,
        CancellationToken ct, bool requireCompleteResponse = false)
        where T : class
    {
        var generation = _passportGeneration;
        IsBusy = true;
        BannerText = null;
        BannerIsError = false;
        StatusText = busyText;
        try
        {
            var response = await action();
            if (generation != _passportGeneration)
                return;
            if (response.Success && response.Data is not null && (!requireCompleteResponse || response.StatusCode == 200))
            {
                onSuccess(response.Data);
            }
            else
            {
                SetErrorBanner(response.Success
                    ? "The server returned no complete result. Check the revision history before retrying."
                    : ClassifyWorkbenchError(response.StatusCode, response.ErrorMessage));
                StatusText = string.Empty;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Genuine command cancellation (the operator navigated away / the token was cancelled).
            if (generation == _passportGeneration)
                StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            if (generation != _passportGeneration)
                return;
            // Anything else — including an HttpClient transport timeout surfaced as a
            // (Task)OperationCanceledException whose token is NOT the command token — is a real failure.
            SetErrorBanner($"The request could not be completed: {ex.Message}");
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SetErrorBanner(string message)
    {
        BannerText = message;
        BannerIsError = true;
    }

    /// <summary>
    /// Maps a workbench write failure to an operator-facing message through the shared classifier, which
    /// mirrors the browser: 409 version-conflict (with current version), field-already-staged (naming the
    /// first stager) or revision-state conflict; 422 workflow-required vs unprocessable; and 401/403.
    /// </summary>
    internal static string ClassifyWorkbenchError(int statusCode, string? errorBody)
        => SecurityMasterWorkbenchFailure.Parse(statusCode, errorBody).DescribeWorkbenchWrite();
}

/// <summary>
/// Navigation context for opening the passport editor against a selected security. Supplied by the
/// shell when launching the editor contextually (e.g. from the Security Master page); the editor
/// hydrates its identity and optimistic-concurrency token from it.
/// </summary>
public sealed record SecurityPassportEditorParameter(
    Guid SecurityId,
    long Version,
    string? Symbol = null,
    string? AssetClass = null,
    string? TrustPosture = null,
    string? FundProfileId = null,
    Guid? RevisionId = null,
    SecurityMasterRevisionStateDto? RevisionState = null,
    bool IsNewSecurity = false,
    Guid? WorkflowId = null);
