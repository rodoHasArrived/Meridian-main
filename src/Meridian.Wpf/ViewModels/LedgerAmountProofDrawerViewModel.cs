using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Accounting;
using Meridian.Wpf.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>Desktop presentation of the same subject-addressed amount proof packet used by the browser.</summary>
public sealed class LedgerAmountProofDrawerViewModel : BindableBase
{
    private readonly ILedgerReportsApiClient? _client;
    private int _revision;
    private bool _isOpen;
    private bool _isLoading;
    private string _title = "Amount proof";
    private string _statusText = "Review required";
    private string _scopeText = string.Empty;
    private string _subjectId = string.Empty;
    private string _manifestText = string.Empty;
    private string _preparerAttestationSummaryText = "Preparer evidence classification was not returned.";
    private string _accountingAttestationSummaryText = "Accounting review classification was not returned.";
    private string _passportStatusText = PassportNotIssued;
    private string _passportChangeText = string.Empty;
    private const string PassportNotIssued = "No Number Passport reference was issued for this amount.";
    private LedgerAmountScopeDto? _scope;
    private readonly Dictionary<string, string> _artifactSubjects = new(StringComparer.Ordinal);

    public LedgerAmountProofDrawerViewModel(ILedgerReportsApiClient? client)
    {
        _client = client;
        CloseCommand = new RelayCommand(Close);
        OpenManifestCommand = new AsyncRelayCommand<LedgerAmountProofEvidenceDto>(OpenManifestAsync, CanOpenManifest);
    }

    public IRelayCommand CloseCommand { get; }
    public IAsyncRelayCommand<LedgerAmountProofEvidenceDto> OpenManifestCommand { get; }
    public ObservableCollection<LedgerAmountProofEvidenceDto> Evidence { get; } = [];
    public ObservableCollection<string> Warnings { get; } = [];
    public ObservableCollection<string> PreparerAttestationDisclosures { get; } = [];
    public ObservableCollection<string> AccountingAttestationDisclosures { get; } = [];
    /// <summary>Number Passport verdict for the same amount, read from the shared passport route.</summary>
    public string PassportStatusText { get => _passportStatusText; private set => SetProperty(ref _passportStatusText, value); }
    public ObservableCollection<string> PassportApprovals { get; } = [];

    /// <summary>Retained prior-period change for the amount; empty when the passport carries none.</summary>
    public string PassportChangeText { get => _passportChangeText; private set => SetProperty(ref _passportChangeText, value); }
    public ObservableCollection<string> PassportReconciliations { get; } = [];
    public ObservableCollection<string> PassportGaps { get; } = [];
    public string AccountingAttestationSummaryText { get => _accountingAttestationSummaryText; private set => SetProperty(ref _accountingAttestationSummaryText, value); }
    public string PreparerAttestationSummaryText { get => _preparerAttestationSummaryText; private set => SetProperty(ref _preparerAttestationSummaryText, value); }

    public bool IsOpen { get => _isOpen; private set => SetProperty(ref _isOpen, value); }
    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }
    public string Title { get => _title; private set => SetProperty(ref _title, value); }
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ScopeText { get => _scopeText; private set => SetProperty(ref _scopeText, value); }
    public string SubjectId { get => _subjectId; private set => SetProperty(ref _subjectId, value); }
    public string ManifestText { get => _manifestText; private set => SetProperty(ref _manifestText, value); }

    public void Close()
    {
        _revision++;
        IsOpen = false;
        IsLoading = false;
        Evidence.Clear();
        Warnings.Clear();
        PreparerAttestationDisclosures.Clear();
        AccountingAttestationDisclosures.Clear();
        PassportApprovals.Clear();
        PassportReconciliations.Clear();
        PassportGaps.Clear();
        PassportStatusText = PassportNotIssued;
        PassportChangeText = string.Empty;
        AccountingAttestationSummaryText = "Accounting review classification was not returned. No ordinary or independent approval is inferred.";
        PreparerAttestationSummaryText = "Preparer evidence classification was not returned. Evidence-task receipts are not financial approvals or Verified Coverage.";
        ScopeText = string.Empty;
        SubjectId = string.Empty;
        ManifestText = string.Empty;
        _scope = null;
        _artifactSubjects.Clear();
        OpenManifestCommand.NotifyCanExecuteChanged();
    }

    public void ShowBlocked(string reason)
    {
        Close();
        IsOpen = true;
        Title = "Amount proof";
        StatusText = "Blocked";
        Warnings.Add(reason);
    }

    public Task OpenAsync(PostedLedgerAmountSelection selection, CancellationToken ct = default)
        => OpenCoreAsync(new AmountProofSelection(selection.SubjectId, selection.LedgerBookId, selection.PeriodId,
            selection.FundProfileId, selection.Side, selection.Amount, selection.Currency, selection.AccountName,
            Passport: selection.Passport), ct);

    public Task OpenReportAsync(ReportLedgerAmountSelection selection, CancellationToken ct = default)
        => OpenCoreAsync(new AmountProofSelection(selection.SubjectId, selection.Scope.LedgerBookId, selection.Scope.PeriodId,
            selection.Scope.FundProfileId, "report balance", selection.Amount, selection.Currency, selection.Label,
            selection.Scope, selection.JournalEntryIds, selection.LedgerEntryIds, selection.Passport), ct);

    private async Task OpenCoreAsync(AmountProofSelection selection, CancellationToken ct)
    {
        Close();
        var revision = _revision;
        IsOpen = true;
        var amountLabel = selection.ReportScope is null
            ? PostedLedgerProjection.FormatAmount(selection.Amount, selection.Currency)
            : $"{selection.Amount.ToString("G29", CultureInfo.InvariantCulture)} {selection.Currency}";
        Title = $"{selection.AccountName} · {selection.Side} {amountLabel}";
        SubjectId = selection.SubjectId;
        StatusText = "Review required · loading retained evidence";
        if (_client is null || string.IsNullOrWhiteSpace(selection.FundProfileId) ||
            selection.LedgerBookId == Guid.Empty || selection.PeriodId == Guid.Empty)
        {
            StatusText = "Blocked";
            Warnings.Add("The selected amount has no authoritative fund, book, or period evidence scope.");
            return;
        }

        IsLoading = true;
        try
        {
            var response = await _client.GetAmountProofAsync(
                selection.SubjectId, selection.LedgerBookId, selection.PeriodId, selection.FundProfileId, ct).ConfigureAwait(true);
            if (revision != _revision || ct.IsCancellationRequested)
            {
                return;
            }

            var packet = response.Data;
            var proof = packet?.LedgerAmount;
            if (!response.Success || proof is null)
            {
                StatusText = "Blocked";
                Warnings.Add("Retained evidence for this amount is unavailable. Refresh after its evidence is retained and scoped.");
                return;
            }

            if (packet!.Subject.SubjectKind != "ledger-amount" || packet.Subject.SubjectId != selection.SubjectId ||
                proof.SubjectId != selection.SubjectId || proof.Scope.LedgerBookId != selection.LedgerBookId ||
                proof.Scope.PeriodId != selection.PeriodId || proof.Scope.FundProfileId != selection.FundProfileId ||
                string.IsNullOrWhiteSpace(proof.Scope.TenantId) || string.IsNullOrWhiteSpace(proof.Scope.CompanyId) ||
                proof.Amount != selection.Amount || proof.Currency != selection.Currency ||
                (selection.ReportScope is not null && (proof.Scope != selection.ReportScope || proof.Status != packet.Completeness.Status)))
            {
                StatusText = "Blocked";
                Warnings.Add("The evidence response does not match the selected amount and its exact scope.");
                return;
            }

            ScopeText = $"Tenant {proof.Scope.TenantId} · company {proof.Scope.CompanyId} · fund {proof.Scope.FundProfileId}"
                + $" · book {proof.Scope.LedgerBookId:D} · period {proof.Scope.PeriodId:D}";
            var reportContributorsMatch = selection.ReportScope is null || ReportContributorsMatch(selection, proof);
            var accountingDetails = AccountingPreparerAttestationPresentation.Describe(proof, out var accountingSummary,
                selection.ReportScope is not null && reportContributorsMatch ? selection.JournalEntryIds : null);
            AccountingAttestationSummaryText = accountingSummary;
            foreach (var detail in accountingDetails)
                AccountingAttestationDisclosures.Add(detail);
            var preparerProjection = packet.PreparerAttestations;
            if (preparerProjection is not null && !PreparerAttestationEvidencePresentation.MatchesScope(
                preparerProjection, proof.Scope.TenantId, proof.Scope.CompanyId, proof.Scope.LedgerBookId))
                preparerProjection = null;
            var preparerDetails = PreparerAttestationEvidencePresentation.Describe(preparerProjection, out var preparerSummary);
            PreparerAttestationSummaryText = preparerSummary;
            foreach (var detail in preparerDetails)
                PreparerAttestationDisclosures.Add(detail);
            foreach (var warning in proof.Warnings)
            {
                Warnings.Add(warning);
            }

            if (proof.Status == EvidenceStatusDto.Blocked || packet.Completeness.Status == EvidenceStatusDto.Blocked ||
                proof.Evidence.Any(item => item.Status == EvidenceStatusDto.Blocked))
            {
                StatusText = "Blocked";
                if (Warnings.Count == 0)
                {
                    Warnings.Add("The shared evidence service blocked this amount's supporting evidence.");
                }
                return;
            }

            var duplicateIds = proof.Evidence.GroupBy(item => item.EvidenceId, StringComparer.Ordinal)
                .Any(group => group.Count() > 1);
            if (duplicateIds)
            {
                StatusText = "Blocked";
                Warnings.Add("The evidence response contains ambiguous duplicate identifiers.");
                return;
            }

            if (!reportContributorsMatch)
            {
                ShowBlocked("Supporting journal identities do not match the retained report amount binding.");
                return;
            }

            foreach (var item in proof.Evidence)
            {
                if (item.Status == EvidenceStatusDto.Ready && item.RetainedAt is not null &&
                    item.RetainedAt <= DateTimeOffset.UtcNow &&
                    !string.IsNullOrWhiteSpace(item.EvidenceId))
                {
                    Evidence.Add(item);
                }
                else
                {
                    Warnings.Add(item.Reason ?? $"Evidence {item.EvidenceId} is missing, stale, or requires review.");
                }
            }

            StatusText = proof.Status == EvidenceStatusDto.Ready && packet.Completeness.Status == EvidenceStatusDto.Ready &&
                         Evidence.Any(item => item.Kind != "ledger-record") && Evidence.Count == proof.Evidence.Count
                ? "Ready"
                : "Review required";
            if (!Evidence.Any(item => item.Kind != "ledger-record"))
            {
                Warnings.Add("No retained supporting evidence is available for this amount.");
            }
            _scope = proof.Scope;
            foreach (var item in Evidence)
            {
                if (item.Kind == "ledger-record")
                {
                    continue;
                }
                var sourceScope = selection.ReportScope is null ? proof.Scope : item.SourceScope!;
                var sourceSubject = selection.ReportScope is null ? proof.SubjectId : item.SourceSubjectId!;
                var artifactSubject = $"{Uri.EscapeDataString(sourceScope.FundProfileId)}:{sourceScope.LedgerBookId:D}:{sourceScope.PeriodId:D}:{sourceSubject}";
                var nodes = packet.Nodes.Where(node => node?.EvidenceId == item.EvidenceId).ToArray();
                if (nodes.Length != 1 || nodes[0].Subject?.SubjectKind != "ledger-amount" ||
                    nodes[0].Subject?.SubjectId != sourceSubject || nodes[0].ArtifactRefs is null)
                {
                    ShowBlocked("Supporting evidence does not identify this exact retained amount and scope.");
                    return;
                }
                var artifacts = nodes[0].ArtifactRefs.Where(artifact => artifact?.ArtifactId == item.EvidenceId).ToArray();
                if (artifacts.Length != 1 || artifacts[0].Kind != item.Kind || !artifacts[0].Retained ||
                    artifacts[0].Route != item.Route || artifacts[0].CanonicalSubjectKind != "ledger-amount" ||
                    artifacts[0].CanonicalSubjectId != artifactSubject || artifacts[0].GeneratedAt != item.RetainedAt ||
                    !Sha256Digest.FixedEquals(artifacts[0].Hash, item.ContentHash) || !ManifestRouteMatchesScope(item))
                {
                    ShowBlocked("Supporting evidence does not identify this exact retained amount and scope.");
                    return;
                }
                _artifactSubjects[item.EvidenceId] = artifacts[0].CanonicalSubjectId!;
            }
            OpenManifestCommand.NotifyCanExecuteChanged();
            if (selection.Passport is { } passportReference)
            {
                await LoadPassportAsync(passportReference, selection, revision, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (revision == _revision)
            {
                Close();
            }
        }
        catch (Exception)
        {
            if (revision == _revision)
            {
                Evidence.Clear();
                StatusText = "Blocked";
                Warnings.Add("The amount evidence request failed. Refresh to retry the retained evidence read.");
            }
        }
        finally
        {
            if (revision == _revision)
            {
                IsLoading = false;
            }
        }
    }

    private sealed record AmountProofSelection(string SubjectId, Guid LedgerBookId, Guid PeriodId,
        string FundProfileId, string Side, decimal Amount, string Currency, string AccountName,
        LedgerAmountScopeDto? ReportScope = null, IReadOnlyList<Guid>? JournalEntryIds = null,
        IReadOnlyList<Guid>? LedgerEntryIds = null, AmountPassportReferenceDto? Passport = null);

    private async Task LoadPassportAsync(AmountPassportReferenceDto reference, AmountProofSelection selection, int revision,
        CancellationToken ct)
    {
        PassportStatusText = "Review required · loading Number Passport";
        ApiResponse<AmountPassportDto> response;
        try
        {
            response = await _client!.GetAmountPassportAsync(reference.Identity, ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A passport failure never discards the verified packet evidence already shown.
            if (revision == _revision)
                PassportStatusText = "Blocked · the Number Passport request failed. Refresh to retry.";
            return;
        }
        if (revision != _revision || ct.IsCancellationRequested)
        {
            return;
        }

        var passport = response.Data;
        if (!response.Success || passport is null)
        {
            PassportStatusText = "Blocked · the Number Passport is unavailable in the declared scope.";
            return;
        }

        if (passport.SchemaVersion != NumberPassportContract.CurrentVersion)
        {
            PassportStatusText = "Blocked · unsupported Number Passport version. The amount is not shown as proven.";
            return;
        }

        // The passport must address the exact selected amount and agree with its own lifecycle.
        if (passport.Reference.Identity != reference.Identity || passport.Reference.Identity.SubjectId != selection.SubjectId ||
            passport.ExactValue != selection.Amount.ToString("G29", CultureInfo.InvariantCulture) ||
            passport.EvidenceStatus != ExpectedVerdict(passport.Status))
        {
            PassportStatusText = "Blocked · the Number Passport does not match the selected amount and its exact scope.";
            return;
        }

        foreach (var approval in passport.Approvals)
            PassportApprovals.Add($"{approval.Label} ({approval.Kind})");
        foreach (var reconciliation in passport.Reconciliations)
            PassportReconciliations.Add($"{reconciliation.Label} · {reconciliation.Id}");
        foreach (var gap in passport.Gaps)
            PassportGaps.Add(gap);
        PassportChangeText = passport.Change is { } change
            && change.PriorPassport.Revision == passport.Reference.Identity.Revision
            && change.PriorPassport.Scope == passport.Reference.Identity.Scope
            ? $"Prior period {change.PriorStartDate} to {change.PriorEndDate}: {change.PriorExactValue}; change {change.ChangeExactValue} "
              + $"(retained comparative, close snapshot version {change.CloseSnapshotVersion} · {change.CloseSnapshotHashSha256})"
            : string.Empty;
        PassportStatusText = passport.EvidenceStatus switch
        {
            EvidenceStatusDto.Ready => "Ready",
            EvidenceStatusDto.Stale => "Stale",
            EvidenceStatusDto.Blocked => "Blocked",
            EvidenceStatusDto.Missing => "Missing",
            _ => "Review required"
        };

        static EvidenceStatusDto ExpectedVerdict(string status) => status switch
        {
            "complete" => EvidenceStatusDto.Ready,
            "review-required" or "superseded" => EvidenceStatusDto.ReviewRequired,
            "stale" => EvidenceStatusDto.Stale,
            "unavailable" => EvidenceStatusDto.Missing,
            "blocked" => EvidenceStatusDto.Blocked,
            _ => (EvidenceStatusDto)(-1)
        };
    }

    private static bool ReportContributorsMatch(AmountProofSelection selection, LedgerAmountProofDto proof)
    {
        if (!selection.SubjectId.StartsWith("report:", StringComparison.Ordinal) ||
            selection.JournalEntryIds is not { Count: > 0 } journals || selection.LedgerEntryIds is not { Count: > 0 } lines)
            return false;
        var observed = new HashSet<Guid>();
        var observedJournals = new HashSet<Guid>();
        foreach (var item in proof.Evidence)
        {
            if (item.Kind == "ledger-record")
                continue;
            var source = item.SourceScope;
            var parts = item.SourceSubjectId?.Split(':');
            if (source is null || source.TenantId != proof.Scope.TenantId || source.CompanyId != proof.Scope.CompanyId ||
                source.FundProfileId != proof.Scope.FundProfileId || source.LedgerBookId != proof.Scope.LedgerBookId ||
                source.PeriodId == Guid.Empty || parts is not { Length: 3 } ||
                !Guid.TryParseExact(parts[0], "D", out var journal) || !journals.Contains(journal) ||
                !Guid.TryParseExact(parts[1], "D", out var line) || !lines.Contains(line) ||
                parts[2] is not ("debit" or "credit"))
                return false;
            observed.Add(line);
            observedJournals.Add(journal);
        }
        return lines.All(observed.Contains) && journals.All(observedJournals.Contains);
    }

    private bool CanOpenManifest(LedgerAmountProofEvidenceDto? item)
        => IsOpen && _scope is not null && item is not null && Evidence.Contains(item) &&
           Sha256Digest.IsWellFormed(item.ContentHash) &&
           _artifactSubjects.ContainsKey(item.EvidenceId) && ManifestRouteMatchesScope(item);

    private bool ManifestRouteMatchesScope(LedgerAmountProofEvidenceDto item)
        => _scope is not null && LedgerReportsApiClient.TryGetRetainedManifestScope(item.Route, out var query) &&
           query["ledgerAmountSubjectId"] == SubjectId && query["ledgerBookId"] == _scope.LedgerBookId.ToString("D") &&
           query["periodId"] == _scope.PeriodId.ToString("D") && query["fundProfileId"] == _scope.FundProfileId &&
           Sha256Digest.FixedEquals(query["expectedContentHash"], item.ContentHash);

    private async Task OpenManifestAsync(LedgerAmountProofEvidenceDto? item)
    {
        if (!CanOpenManifest(item) || _client is null)
        {
            return;
        }

        var revision = _revision;
        var scope = _scope!;
        var retainedSubject = _artifactSubjects[item!.EvidenceId];
        ManifestText = string.Empty;
        try
        {
            var response = await _client.GetRetainedManifestAsync(item.Route!).ConfigureAwait(true);
            using var document = response.Data;
            if (revision != _revision)
            {
                return;
            }
            var manifest = document?.RootElement ?? default;
            if (!response.Success || manifest.ValueKind != JsonValueKind.Object ||
                Text(manifest, "tenantId") != scope.TenantId || Text(manifest, "scope") != scope.CompanyId ||
                !manifest.TryGetProperty("subject", out var subject) || Text(subject, "subjectKind") != "ledger-amount" ||
                Text(subject, "subjectId") != retainedSubject ||
                !manifest.TryGetProperty("vaultIdentity", out var identity) ||
                !Sha256Digest.FixedEquals(Text(identity, "contentHashSha256"), item.ContentHash))
            {
                ShowBlocked("The retained manifest is unavailable or does not match this amount's verified scope and digest.");
                return;
            }
            ManifestText = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception)
        {
            if (revision == _revision)
            {
                ShowBlocked("The retained manifest could not be read. Refresh the amount proof before retrying.");
            }
        }

        static string? Text(JsonElement element, string key)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }
}

/// <summary>An exact generated amount selected from the governed report's retained catalogue.</summary>
public sealed record ReportLedgerAmountSelection(string SubjectId, LedgerAmountScopeDto Scope,
    decimal Amount, string Currency, string Label, IReadOnlyList<Guid> JournalEntryIds,
    IReadOnlyList<Guid> LedgerEntryIds, AmountPassportReferenceDto? Passport = null);
