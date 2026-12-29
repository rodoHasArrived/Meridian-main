using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Workstation;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// What a reviewer sees before deciding, in parity with the browser: retained impact evidence, whose
/// receipt goes with the approval, and how long the correction applies (ADR-034). The server decides
/// whether the evidence is current and refuses an end date that was not acknowledged.
/// </summary>
public sealed partial class SecurityPassportEditorViewModel
{
    private CancellationTokenSource? _windowLoad;

    /// <summary>The working revision proposes a security that has no record yet, so it has no terms to compare or edit.</summary>
    [ObservableProperty]
    private bool _isNewSecurity;

    /// <summary>The receipt created for the working revision; approval sends it.</summary>
    [ObservableProperty]
    private string? _impactReceiptId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImpactSummary))]
    private string? _impactSummary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CorrectionWindowText))]
    [NotifyPropertyChangedFor(nameof(HasCorrectionWindowText))]
    [NotifyPropertyChangedFor(nameof(HasCorrectionEnd))]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    [NotifyCanExecuteChangedFor(nameof(PublishCommand))]
    private SecurityCorrectionWindowDto? _correctionWindow;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApproveCommand))]
    [NotifyCanExecuteChangedFor(nameof(PublishCommand))]
    private bool _correctionEndSeen;

    public bool HasImpactSummary => !string.IsNullOrWhiteSpace(ImpactSummary);

    public bool HasCorrectionEnd => CorrectionWindow?.GovernsUntil is not null;

    public bool HasCorrectionWindowText => CorrectionWindowText is not null;

    /// <summary>When the correction stops applying and which other terms it restates; null when neither holds.</summary>
    public string? CorrectionWindowText
    {
        get
        {
            if (CorrectionWindow is not { } window)
            {
                return null;
            }

            var ends = window.GovernsUntil is { } until
                ? $"This correction applies from {Day(window.GovernsFrom)} until {Day(until)}, when version {window.EndedByVersion} takes over."
                : null;
            var restated = window.OtherTermsRestated.Count > 0
                ? $"Publishing also applies today's value of these terms from the effective date: {string.Join(", ", window.OtherTermsRestated)}."
                : null;
            return ends is null ? restated : restated is null ? ends : $"{ends} {restated}";
        }
    }

    private bool CorrectionEndIsUnseen => HasCorrectionEnd && !CorrectionEndSeen;

    private DateTimeOffset? AcknowledgedGovernsUntil => CorrectionEndSeen ? CorrectionWindow?.GovernsUntil : null;

    private void ResetReviewForRevision()
    {
        ImpactReceiptId = null;
        ImpactSummary = null;
        _ = LoadCorrectionWindowAsync();
    }

    private bool CanCreateImpactEvidence()
        => HasLoadedPassport && !IsNewSecurity && !IsBusy && RevisionId is not null
           && RevisionState is SecurityMasterRevisionStateDto.Draft or SecurityMasterRevisionStateDto.Submitted;

    [RelayCommand(CanExecute = nameof(CanCreateImpactEvidence))]
    private async Task CreateImpactEvidenceAsync(CancellationToken ct)
    {
        ImpactReceiptId = null;
        ImpactSummary = null;
        var asOf = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        await RunAsync("Creating impact evidence…",
            () => _client.CreateImpactPreviewAsync(SecurityId, RevisionId ?? Guid.Empty, new CreateSecurityMasterImpactPreviewRequest(asOf), ct),
            ApplyImpactReceipt, ct);
    }

    private void ApplyImpactReceipt(SecurityMasterImpactPreviewReceipt receipt)
    {
        if (receipt.SecurityId != SecurityId || receipt.RevisionId != RevisionId)
        {
            SetErrorBanner("The impact evidence does not match this revision.");
            StatusText = string.Empty;
            return;
        }

        ImpactReceiptId = receipt.ContentSha256;
        ImpactSummary =
            $"Books {receipt.Books.Completeness} ({receipt.Books.BookIds.Count}); {receipt.Periods.Count} retained period(s); "
            + $"released reports {receipt.Reports.Completeness}; {receipt.Issues.Count + receipt.Books.Issues.Count + receipt.Reports.Issues.Count} open issue(s). "
            + $"Receipt {receipt.ContentSha256}.";
        StatusText = "Impact evidence retained for this revision.";
    }

    /// <summary>
    /// Reads how long the submitted or approved revision would apply. It runs again when the state changes,
    /// because an end date is acknowledged for one decision: approval does not acknowledge it for publication. A failed read leaves nothing to
    /// acknowledge; the server then refuses a bounded correction and names its end date.
    /// </summary>
    internal async Task LoadCorrectionWindowAsync()
    {
        _windowLoad?.Cancel();
        _windowLoad = new CancellationTokenSource();
        var ct = _windowLoad.Token;
        CorrectionWindow = null;
        CorrectionEndSeen = false;
        if (!HasLoadedPassport || IsNewSecurity || RevisionId is not { } revisionId
            || RevisionState is not (SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved))
        {
            return;
        }

        try
        {
            var response = await _client.GetCorrectionWindowAsync(SecurityId, revisionId, ct);
            if (!ct.IsCancellationRequested && response is { Success: true, Data: { } window } && window.RevisionId == revisionId)
            {
                CorrectionWindow = window;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SetErrorBanner($"How long this correction applies could not be read: {ex.Message}");
        }
    }

    private static string Day(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
