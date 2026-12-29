using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;

namespace Meridian.Ui.Services.Services.Accounting;

/// <summary>
/// Desktop parity for the amendment and renewal workflow (ADR-036): start an amendment from a finding, read a proposal's
/// changed fields, draft re-pinned accounting profile revisions and govern the tenant's default expiry horizon. Nothing
/// here approves legal terms or accounting configuration.
/// </summary>
public sealed partial class IntercompanyAgreementWorkspace
{
    private string _repinVersion = "", _repinReason = "", _repinStatus = "", _horizonStatus = "", _proposedHorizon = "", _horizonReason = "";
    private Guid _repinRequestId, _horizonRequestId;
    private string? _repinRequestKey, _horizonRequestKey;
    private IntercompanyObligationHorizonDto? _horizon;

    public ObservableCollection<IntercompanyAgreementFieldChangeDto> ProposalChanges { get; } = [];
    public ObservableCollection<IntercompanyProfileRepinOutcomeDto> RepinOutcomes { get; } = [];
    public string RepinAgreementVersion { get => _repinVersion; set { if (SetProperty(ref _repinVersion, value)) NotifyAmendmentCommands(); } }
    public string RepinReason { get => _repinReason; set { if (SetProperty(ref _repinReason, value)) NotifyAmendmentCommands(); } }
    public string RepinStatus { get => _repinStatus; private set => SetProperty(ref _repinStatus, value); }
    public string HorizonStatus { get => _horizonStatus; private set => SetProperty(ref _horizonStatus, value); }
    public string ProposedHorizonDays { get => _proposedHorizon; set { if (SetProperty(ref _proposedHorizon, value)) NotifyAmendmentCommands(); } }
    public string HorizonReason { get => _horizonReason; set { if (SetProperty(ref _horizonReason, value)) NotifyAmendmentCommands(); } }
    public IntercompanyObligationHorizonSettingDto? PendingHorizon => _horizon?.Settings.FirstOrDefault(item => item.Status == IntercompanyObligationHorizonStatusDto.Proposed);

    public IAsyncRelayCommand StartAmendmentFromFindingCommand { get; private set; } = null!;
    public IAsyncRelayCommand LoadProposalChangesCommand { get; private set; } = null!;
    public IAsyncRelayCommand DraftProfileRepinsCommand { get; private set; } = null!;
    public IAsyncRelayCommand LoadTenantHorizonCommand { get; private set; } = null!;
    public IAsyncRelayCommand ProposeHorizonCommand { get; private set; } = null!;
    public IAsyncRelayCommand ApproveHorizonCommand { get; private set; } = null!;
    public IAsyncRelayCommand RejectHorizonCommand { get; private set; } = null!;

    private void InitializeAmendmentCommands()
    {
        StartAmendmentFromFindingCommand = new AsyncRelayCommand(StartAmendmentFromFindingAsync,
            () => !IsBusy && !IsDirty && SelectedObligationFinding?.AgreementId is not null && SelectedObligationFinding.Code
                is "intercompany.agreement.expiring" or "intercompany.agreement.expired-exposure");
        LoadProposalChangesCommand = new AsyncRelayCommand(LoadProposalChangesAsync, () => !IsBusy && PendingProposal is not null);
        DraftProfileRepinsCommand = new AsyncRelayCommand(DraftProfileRepinsAsync,
            () => !IsBusy && !IsDirty && Detail?.LatestApprovedVersion is not null && int.TryParse(RepinAgreementVersion, out _) && !string.IsNullOrWhiteSpace(RepinReason));
        LoadTenantHorizonCommand = new AsyncRelayCommand(LoadTenantHorizonAsync, () => !IsBusy);
        ProposeHorizonCommand = new AsyncRelayCommand(ProposeHorizonAsync,
            () => !IsBusy && PendingHorizon is null && int.TryParse(ProposedHorizonDays, out var days) && days is >= 0 and <= 3660 && !string.IsNullOrWhiteSpace(HorizonReason));
        ApproveHorizonCommand = new AsyncRelayCommand(() => DecideHorizonAsync(IntercompanyObligationHorizonActionDto.Approve), () => !IsBusy && PendingHorizon is not null);
        RejectHorizonCommand = new AsyncRelayCommand(() => DecideHorizonAsync(IntercompanyObligationHorizonActionDto.Reject),
            () => !IsBusy && PendingHorizon is not null && !string.IsNullOrWhiteSpace(HorizonReason));
    }

    private IntercompanyAgreementProposalDto? PendingProposal => Detail?.Proposals.FirstOrDefault(item =>
        item.State is IntercompanyAgreementProposalStateDto.Draft or IntercompanyAgreementProposalStateDto.Submitted);

    /// <summary>Opens the finding's agreement and, where amending is allowed and nothing is pending, a pre-filled amendment draft.</summary>
    private Task StartAmendmentFromFindingAsync() => RunAsync(async token =>
    {
        if (SelectedObligationFinding?.AgreementId is not { } agreementId)
            return;
        var detail = Require(await _client.GetAsync(agreementId, Date(AsOf, "As-of date"), token));
        token.ThrowIfCancellationRequested();
        Apply(detail);
        if (PendingProposal is not null)
            StatusText = "This agreement already has a pending proposal; review it instead of starting another.";
        else if (!detail.Capabilities.CanAmend)
            StatusText = detail.Capabilities.BlockingReason ?? "You cannot draft an amendment for this agreement.";
        else
            BeginProposal(IntercompanyAgreementActionDto.Amend);
    });

    private Task LoadProposalChangesAsync() => RunAsync(async token =>
    {
        if (Detail is not { } detail || PendingProposal is not { } proposal)
            return;
        var changes = Require(await _client.GetProposalChangesAsync(detail.AgreementId, proposal.ProposalId, token));
        token.ThrowIfCancellationRequested();
        ProposalChanges.Clear();
        foreach (var change in changes.Changes)
            ProposalChanges.Add(change);
        StatusText = changes.Changes.Count == 0 ? "The proposal repeats its base version's terms; nothing has changed yet."
            : $"{changes.Changes.Count} field(s) differ from version {changes.BaseAgreementVersion?.ToString(CultureInfo.InvariantCulture) ?? "none"}.";
    });

    /// <summary>Drafts successor profile revisions pinned to the chosen approved version. An unconfirmed attempt retries with the same identity.</summary>
    private Task DraftProfileRepinsAsync() => RunAsync(async token =>
    {
        if (Detail is not { } detail)
            return;
        var version = int.Parse(RepinAgreementVersion, CultureInfo.InvariantCulture);
        var key = $"{detail.AgreementId:D}|{version}|{RepinReason.Trim()}";
        if (_repinRequestKey != key)
            (_repinRequestKey, _repinRequestId) = (key, Guid.NewGuid());
        var result = Require(await _client.DraftProfileRepinsAsync(detail.AgreementId, new(_repinRequestId, version, RepinReason.Trim()), token));
        token.ThrowIfCancellationRequested();
        _repinRequestKey = null;
        RepinOutcomes.Clear();
        foreach (var outcome in result.Profiles)
            RepinOutcomes.Add(outcome);
        RepinStatus = result.Profiles.Count == 0 ? "No accounting profile depends on this agreement."
            : $"{result.Profiles.Count(item => item.Outcome == "Drafted")} draft(s) ready for accounting review; version {result.AgreementVersion} applies from {result.EffectiveFrom:yyyy-MM-dd}. Nothing was submitted or approved.";
    });

    private Task LoadTenantHorizonAsync() => RunAsync(async token =>
    {
        var horizon = Require(await _client.GetObligationHorizonAsync(token));
        token.ThrowIfCancellationRequested();
        ApplyHorizon(horizon);
        ExpiryHorizonDays = horizon.ExpiryHorizonDays;
    });

    private Task ProposeHorizonAsync() => RunAsync(async token =>
    {
        var days = int.Parse(ProposedHorizonDays, CultureInfo.InvariantCulture);
        var key = $"propose|{days}|{HorizonReason.Trim()}";
        if (_horizonRequestKey != key)
            (_horizonRequestKey, _horizonRequestId) = (key, Guid.NewGuid());
        Require(await _client.ProposeObligationHorizonAsync(new(_horizonRequestId, days, HorizonReason.Trim()), token));
        _horizonRequestKey = null;
        HorizonReason = "";
        ApplyHorizon(Require(await _client.GetObligationHorizonAsync(token)));
    });

    private Task DecideHorizonAsync(IntercompanyObligationHorizonActionDto action) => RunAsync(async token =>
    {
        if (PendingHorizon is not { } pending)
            return;
        var key = $"{action}|{pending.SettingId:D}|{pending.Version}|{HorizonReason.Trim()}";
        if (_horizonRequestKey != key)
            (_horizonRequestKey, _horizonRequestId) = (key, Guid.NewGuid());
        Require(await _client.DecideObligationHorizonAsync(pending.SettingId,
            new(_horizonRequestId, action, pending.Version, string.IsNullOrWhiteSpace(HorizonReason) ? null : HorizonReason.Trim()), token));
        _horizonRequestKey = null;
        HorizonReason = "";
        ApplyHorizon(Require(await _client.GetObligationHorizonAsync(token)));
    });

    private void ApplyHorizon(IntercompanyObligationHorizonDto horizon)
    {
        _horizon = horizon;
        OnPropertyChanged(nameof(PendingHorizon));
        HorizonStatus = $"Tenant default {horizon.ExpiryHorizonDays} days{(horizon.SettingId is null ? " (built-in)" : $" · setting v{horizon.Version}")}"
            + (PendingHorizon is { } pending ? $"\nAwaiting review: {pending.ExpiryHorizonDays} days proposed by {pending.Events[0].Actor}. Someone else must approve it." : "");
        NotifyAmendmentCommands();
    }

    private void ResetAmendments()
    {
        ProposalChanges.Clear();
        RepinOutcomes.Clear();
        RepinStatus = "";
        _repinRequestKey = null;
    }

    /// <summary>Called after an agreement loads: the newest approved non-termination version is the default re-pin target.</summary>
    private void DefaultRepinVersion(IntercompanyAgreementDetailDto? detail)
    {
        ResetAmendments();
        RepinAgreementVersion = detail?.Revisions.Where(item => item.Action != IntercompanyAgreementActionDto.Terminate)
            .Select(item => (int?)item.AgreementVersion).Max()?.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    private void NotifyAmendmentCommands()
    {
        StartAmendmentFromFindingCommand?.NotifyCanExecuteChanged();
        LoadProposalChangesCommand?.NotifyCanExecuteChanged();
        DraftProfileRepinsCommand?.NotifyCanExecuteChanged();
        LoadTenantHorizonCommand?.NotifyCanExecuteChanged();
        ProposeHorizonCommand?.NotifyCanExecuteChanged();
        ApproveHorizonCommand?.NotifyCanExecuteChanged();
        RejectHorizonCommand?.NotifyCanExecuteChanged();
    }
}
