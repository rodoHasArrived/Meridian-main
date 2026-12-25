using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Ui.Services;
using WpfServices = Meridian.Wpf.Services;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for creating or editing a security in the Security Master.
/// Uses <see cref="ISecurityMasterService"/> directly for in-process amend operations. A create goes
/// through <see cref="Meridian.Application.SecurityMaster.ISecurityMasterCreationGate"/>, which stages it
/// for approval or refuses it under the Institutional governance profile.
/// </summary>
public sealed partial class SecurityMasterEditViewModel : BindableBase
{
    private readonly WpfServices.LoggingService _loggingService;
    private readonly WpfServices.NotificationService _notificationService;
    private readonly ISecurityMasterService _service;
    private readonly WpfServices.IDesktopAuthorizationSource? _operatorContext;
    private readonly WpfServices.IDesktopMutationAuthorization? _mutationAuthorization;
    private readonly Meridian.Application.SecurityMaster.IGovernedTermAmendmentPolicy? _governedTermAmendmentPolicy;
    private readonly Meridian.Application.SecurityMaster.ISecurityMasterCreationGate _creationGate;
    private JsonElement _assetSpecificTerms;

    private static readonly IReadOnlyList<string> AssetClassesList = SecurityAssetClassCatalog.AssetClasses;
    private static readonly IReadOnlyDictionary<SecurityIdentifierKind, string> IdentifierKindDisplayNames =
        new Dictionary<SecurityIdentifierKind, string>
        {
            [SecurityIdentifierKind.Ticker] = "Ticker",
            [SecurityIdentifierKind.Isin] = "ISIN",
            [SecurityIdentifierKind.Cusip] = "CUSIP",
            [SecurityIdentifierKind.Sedol] = "SEDOL",
            [SecurityIdentifierKind.Figi] = "FIGI",
            [SecurityIdentifierKind.OccOptionSymbol] = "OccOptionSymbol",
            [SecurityIdentifierKind.ProviderSymbol] = "ProviderSymbol",
            [SecurityIdentifierKind.InternalCode] = "InternalCode",
            [SecurityIdentifierKind.Lei] = "LEI",
            [SecurityIdentifierKind.PermId] = "PermId",
            [SecurityIdentifierKind.Bbgid] = "BBGID",
            [SecurityIdentifierKind.Wkn] = "WKN",
            [SecurityIdentifierKind.Valoren] = "Valoren",
            [SecurityIdentifierKind.PermTicker] = "PermTicker",
            [SecurityIdentifierKind.Ric] = "RIC",
            [SecurityIdentifierKind.Cik] = "CIK",
            [SecurityIdentifierKind.LoanX] = "LoanX ID",
            [SecurityIdentifierKind.Clip] = "CLIP",
            [SecurityIdentifierKind.ListingId] = "Listing (Ticker:MIC)",
            [SecurityIdentifierKind.Uti] = "UTI",
            [SecurityIdentifierKind.Upi] = "UPI",
            [SecurityIdentifierKind.MarkitRedEntity] = "Markit RED entity (RED6)",
            [SecurityIdentifierKind.MarkitRedPair] = "Markit RED pair (RED9)"
        };
    private static readonly IReadOnlyDictionary<string, SecurityIdentifierKind> IdentifierKindLookup =
        IdentifierKindDisplayNames.ToDictionary(static pair => pair.Value, static pair => pair.Key, StringComparer.OrdinalIgnoreCase);

    // ── Bindable properties ─────────────────────────────────────────────────
    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _assetClass = "Equity";
    [ObservableProperty] private string _currency = "USD";
    [ObservableProperty] private string _exchange = string.Empty;
    [ObservableProperty] private string _issuerName = string.Empty;
    [ObservableProperty] private string _primaryIdentifierKind = "Ticker";
    [ObservableProperty] private string _primaryIdentifierValue = string.Empty;
    [ObservableProperty] private bool _isEditMode;
    [ObservableProperty] private Guid? _editingSecurityId;
    [ObservableProperty] private long? _editingVersion;
    [ObservableProperty] private string _statusText = string.Empty;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private ObservableCollection<string> _validationErrors = [];

    public bool HasErrors => ValidationErrors.Count > 0;

    public IReadOnlyList<string> AssetClasses => AssetClassesList;
    public IReadOnlyList<string> IdentifierKinds => GetIdentifierKindsForAssetClass(AssetClass);
    public bool CanChangeAssetClass => !IsEditMode && !IsBusy;
    public bool CanEditPrimaryIdentifier => !IsEditMode && !IsBusy;
    public bool SupportsSelectedAssetClassCreateWorkflow => SecurityAssetClassCatalog.GetOrDefault(AssetClass).SupportsBasicCreateWorkflow;
    public string AssetClassEditabilityHint => IsEditMode
        ? "Asset class is fixed for existing records. Create a new security when the economic instrument class changes."
        : "Choose the canonical Security Master asset class.";
    public string PrimaryIdentifierEditabilityHint => IsEditMode
        ? "Primary identifiers for existing records stay read-only until a dedicated identifier-rotation workflow is added."
        : "Choose the canonical identifier Meridian should treat as primary at creation time.";

    // ── Commands ────────────────────────────────────────────────────────────
    // SaveCommand is generated by [RelayCommand] on SaveAsync (matches XAML binding).
    // CancelCommand is a simple lambda — kept as a manual IRelayCommand property
    // because [RelayCommand] cannot wrap a closure.
    public IRelayCommand CancelCommand { get; }

    // ── Events ──────────────────────────────────────────────────────────────
    public event Action? CancelRequested;
    public event Action<SecurityDetailDto>? SaveCompleted;

    // ── Constructor ─────────────────────────────────────────────────────────
    public SecurityMasterEditViewModel(
        WpfServices.LoggingService loggingService,
        WpfServices.NotificationService notificationService,
        ISecurityMasterService service,
        WpfServices.IDesktopAuthorizationSource? operatorContext = null,
        WpfServices.IDesktopMutationAuthorization? mutationAuthorization = null,
        Meridian.Application.SecurityMaster.IGovernedTermAmendmentPolicy? governedTermAmendmentPolicy = null,
        Meridian.Application.SecurityMaster.ISecurityMasterCreationGate? creationGate = null)
    {
        _loggingService = loggingService;
        _notificationService = notificationService;
        _service = service;
        _operatorContext = operatorContext;
        _mutationAuthorization = mutationAuthorization;
        _governedTermAmendmentPolicy = governedTermAmendmentPolicy;
        _creationGate = creationGate ?? Meridian.Application.SecurityMaster.SecurityMasterCreationGate.Direct;
        _assetSpecificTerms = CreateAssetSpecificTermsTemplate("Equity");

        CancelCommand = new RelayCommand(() => CancelRequested?.Invoke());
    }

    /// <summary>
    /// Resolves the operator to record as the author of this write. Fails closed: rather than
    /// stamping a placeholder into an audit field, a save with no authenticated desktop session is
    /// refused, so the golden record never carries a write it cannot attribute.
    /// </summary>
    private bool TryAuthorizeMutation(out string actor)
    {
        if (_operatorContext is not null &&
            _operatorContext.TryAuthorize(UserPermission.ModifySecurityMaster, out actor))
        {
            return true;
        }

        actor = string.Empty;
        return false;
    }

    /// <summary>
    /// Whether the host posture permits a Security Master write at all. Every HTTP route that
    /// mutates the golden record requires
    /// <see cref="Meridian.Identity.Auth.UserPermission.ModifySecurityMaster"/>; the save is held
    /// to the same grant. When the mutation seam is composed it decides (so a credential-free host
    /// whose MDC_ANONYMOUS_ROLE names a read-only role refuses); when only the operator seam is
    /// composed, <see cref="TryAuthorizeMutation"/> carries the whole decision; with neither seam
    /// nobody checked the write is allowed, so it refuses rather than defaulting open. Checked
    /// before the actor is resolved — attribution and authorization are separate properties, and
    /// recording a named operator on a write the operator had no right to make would be worse than
    /// refusing.
    /// </summary>
    private bool IsMutationPermitted()
    {
        if (_mutationAuthorization is not null)
        {
            return _mutationAuthorization.IsGranted(UserPermission.ModifySecurityMaster);
        }

        return _operatorContext is not null;
    }

    private void ReportForbiddenMutation()
    {
        const string message = "This operator is not permitted to modify the Security Master.";
        StatusText = message;
        _notificationService.ShowNotification("Security Master", message, NotificationType.Error);
        _loggingService.LogWarning("Security Master save refused: this desktop session does not hold the ModifySecurityMaster permission.");
    }

    // ── Initialization ──────────────────────────────────────────────────────
    public static SecurityMasterEditViewModel CreateNew(
        WpfServices.LoggingService loggingService,
        WpfServices.NotificationService notificationService,
        ISecurityMasterService service,
        WpfServices.IDesktopAuthorizationSource? operatorContext = null,
        WpfServices.IDesktopMutationAuthorization? mutationAuthorization = null,
        Meridian.Application.SecurityMaster.IGovernedTermAmendmentPolicy? governedTermAmendmentPolicy = null,
        Meridian.Application.SecurityMaster.ISecurityMasterCreationGate? creationGate = null)
    {
        return new SecurityMasterEditViewModel(loggingService, notificationService, service, operatorContext, mutationAuthorization, governedTermAmendmentPolicy, creationGate)
        {
            IsEditMode = false,
            Currency = "USD",
            AssetClass = "Equity",
            PrimaryIdentifierKind = FormatIdentifierKind(SecurityIdentifierKind.Ticker),
            DisplayName = string.Empty,
            Exchange = string.Empty,
            IssuerName = string.Empty,
            PrimaryIdentifierValue = string.Empty
        };
    }

    public void LoadForEdit(SecurityDetailDto dto)
    {
        IsEditMode = true;
        EditingSecurityId = dto.SecurityId;
        EditingVersion = dto.Version;
        DisplayName = dto.DisplayName;
        AssetClass = dto.AssetClass;
        Currency = dto.Currency;
        Exchange = ReadJsonString(dto.CommonTerms, "exchange");
        IssuerName = ReadJsonString(dto.CommonTerms, "issuerName");
        PrimaryIdentifierValue = dto.Identifiers
            .FirstOrDefault(i => i.IsPrimary)?.Value ?? string.Empty;
        PrimaryIdentifierKind = dto.Identifiers
            .FirstOrDefault(i => i.IsPrimary) is { } primaryIdentifier
            ? FormatIdentifierKind(primaryIdentifier.Kind)
            : FormatIdentifierKind(SecurityIdentifierKind.Ticker);
        _assetSpecificTerms = dto.AssetSpecificTerms.Clone();
        StatusText = string.Empty;
        ClearValidationErrors();
    }

    // ── Save logic ──────────────────────────────────────────────────────────
    private bool CanSave()
        => !IsBusy && IsMutationPermitted() && TryAuthorizeMutation(out _);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync(CancellationToken ct)
    {
        if (!IsMutationPermitted())
        {
            ReportForbiddenMutation();
            return;
        }

        if (!TryAuthorizeMutation(out _))
        {
            ReportUnauthorizedWrite();
            return;
        }

        ClearValidationErrors();
        IsBusy = true;
        StatusText = "Saving…";

        try
        {
            SecurityDetailDto? result;

            if (IsEditMode && EditingSecurityId.HasValue && EditingVersion.HasValue)
            {
                result = await AmendSecurityAsync(ct);
            }
            else
            {
                if (!SupportsSelectedAssetClassCreateWorkflow)
                {
                    AddValidationError($"The current basic editor can create '{AssetClass}' records only after a richer asset-specific workflow is added. Use import/API workflows for now.");
                    StatusText = "Create blocked. Select a supported asset class or use an import workflow.";
                    return;
                }

                result = await CreateSecurityAsync(ct);
            }

            if (result is not null)
            {
                StatusText = "Security saved successfully.";
                SaveCompleted?.Invoke(result);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Save cancelled.";
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Security Master save failed", ex);
            StatusText = "Save failed. Check the validation errors.";
            _notificationService.ShowNotification("Security Master", "Save failed.", NotificationType.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<SecurityDetailDto?> CreateSecurityAsync(CancellationToken ct)
    {
        if (!TryAuthorizeMutation(out var actor))
        {
            ReportUnauthorizedWrite();
            return null;
        }

        var identifiers = new List<SecurityIdentifierDto>
        {
            new(
                Kind: ParseIdentifierKind(PrimaryIdentifierKind),
                Value: PrimaryIdentifierValue,
                IsPrimary: true,
                ValidFrom: DateTimeOffset.UtcNow)
        };

        var request = new CreateSecurityRequest(
            SecurityId: Guid.NewGuid(),
            AssetClass: AssetClass,
            CommonTerms: BuildCommonTermsJson(),
            AssetSpecificTerms: CreateAssetSpecificTermsTemplate(AssetClass),
            Identifiers: identifiers,
            EffectiveFrom: DateTimeOffset.UtcNow,
            // SourceSystem identifies the originating SYSTEM for conflict precedence, so it stays a
            // constant for this lane; UpdatedBy is the audit actor and must be the real operator.
            SourceSystem: "WPF-UI",
            UpdatedBy: actor,
            SourceRecordId: null,
            Reason: "Created via WPF UI");

        var result = await _creationGate.BeginRun().SubmitAsync(
            _service, request, new(actor, "Created via WPF UI") { ProposeAgainAfterRejection = true }, ct).ConfigureAwait(false);
        if (result.Outcome != Meridian.Application.SecurityMaster.SecurityMasterCreationOutcome.Created)
            ReportNotCreated(result);

        // Null unless a security exists: a staged draft must never look like a saved security.
        return result.Created;
    }

    private void ReportNotCreated(Meridian.Application.SecurityMaster.SecurityMasterCreationResult result)
    {
        var waitsForApproval = result.Outcome is Meridian.Application.SecurityMaster.SecurityMasterCreationOutcome.DraftStaged
            or Meridian.Application.SecurityMaster.SecurityMasterCreationOutcome.DraftPending;
        var message = result.Message ?? "The security was not created.";
        StatusText = message;
        _notificationService.ShowNotification("Security Master", message, waitsForApproval ? NotificationType.Info : NotificationType.Error);
        if (!waitsForApproval)
            _loggingService.LogWarning("Security Master create refused: the security was neither created nor staged.");
    }

    private void ReportUnauthorizedWrite()
    {
        const string message = "Sign in with Security Master edit permission before saving.";
        StatusText = message;
        _notificationService.ShowNotification("Security Master", message, NotificationType.Error);
        _loggingService.LogWarning("Security Master save refused: the active desktop session does not grant ModifySecurityMaster or cannot name a valid actor.");
    }

    private async Task<SecurityDetailDto?> AmendSecurityAsync(CancellationToken ct)
    {
        // A direct amendment bypasses maker-checker. Honour the same deployment switch the web API
        // enforces: when it is on, the edit must be staged through the governed workbench instead.
        if (_governedTermAmendmentPolicy?.RefusalReason is { } governedRefusal)
        {
            StatusText = governedRefusal;
            _notificationService.ShowNotification("Security Master", governedRefusal, NotificationType.Error);
            _loggingService.LogWarning("Security Master direct amendment refused: governed term amendments are required.");
            return null;
        }

        if (!TryAuthorizeMutation(out var actor))
        {
            ReportUnauthorizedWrite();
            return null;
        }

        var request = new AmendSecurityTermsRequest(
            SecurityId: EditingSecurityId!.Value,
            ExpectedVersion: EditingVersion!.Value,
            CommonTerms: BuildCommonTermsJson(),
            AssetSpecificTermsPatch: _assetSpecificTerms,
            IdentifiersToAdd: [],
            IdentifiersToExpire: [],
            EffectiveFrom: DateTimeOffset.UtcNow,
            SourceSystem: "WPF-UI",
            UpdatedBy: actor,
            SourceRecordId: null,
            Reason: "Amended via WPF UI");

        try
        {
            return await _service.AmendTermsAsync(request, ct).ConfigureAwait(false);
        }
        catch (Meridian.Application.SecurityMaster.GovernedTermAmendmentRequiredException refusal)
        {
            // The service enforces the same setting itself, so a desktop composed without the policy
            // (or whose setting changed after the check above) still cannot write directly.
            StatusText = refusal.Message;
            _notificationService.ShowNotification("Security Master", refusal.Message, NotificationType.Error);
            _loggingService.LogWarning("Security Master direct amendment refused by the service: governed term amendments are required.");
            return null;
        }
    }

    partial void OnAssetClassChanged(string value)
    {
        if (!IsEditMode)
        {
            _assetSpecificTerms = CreateAssetSpecificTermsTemplate(value);
        }

        var identifierKinds = IdentifierKinds;
        if (!identifierKinds.Contains(PrimaryIdentifierKind, StringComparer.OrdinalIgnoreCase))
        {
            PrimaryIdentifierKind = identifierKinds.FirstOrDefault() ?? FormatIdentifierKind(SecurityIdentifierKind.Ticker);
        }

        RaisePropertyChanged(nameof(IdentifierKinds));
        RaisePropertyChanged(nameof(SupportsSelectedAssetClassCreateWorkflow));
    }

    partial void OnIsBusyChanged(bool value)
    {
        RaisePropertyChanged(nameof(CanChangeAssetClass));
        RaisePropertyChanged(nameof(CanEditPrimaryIdentifier));
        SaveCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsEditModeChanged(bool value)
    {
        RaisePropertyChanged(nameof(CanChangeAssetClass));
        RaisePropertyChanged(nameof(CanEditPrimaryIdentifier));
        RaisePropertyChanged(nameof(AssetClassEditabilityHint));
        RaisePropertyChanged(nameof(PrimaryIdentifierEditabilityHint));
    }

    private JsonElement BuildCommonTermsJson()
    {
        var payload = new Dictionary<string, object?>
        {
            ["displayName"] = DisplayName,
            ["currency"] = Currency,
            ["exchange"] = NormalizeOptional(Exchange),
            ["issuerName"] = NormalizeOptional(IssuerName)
        };

        return JsonSerializer.SerializeToElement(payload);
    }

    private static JsonElement CreateAssetSpecificTermsTemplate(string assetClass)
        => JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["schemaVersion"] = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
            [SecurityTermsEnvelope.FormatKey] = SecurityTermsFormats.Flat,
            [SecurityTermsEnvelope.AssetClassTermsVersionKey] = SecurityAssetClassCatalog.GetStampFloor(assetClass),
            ["classification"] = SecurityAssetClassCatalog.GetOrDefault(assetClass).SupportsEquityClassification ? "Common" : null
        });

    private static string ReadJsonString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;

    private static IReadOnlyList<string> GetIdentifierKindsForAssetClass(string assetClass)
        => SecurityAssetClassCatalog.GetPreferredIdentifierKinds(assetClass)
            .Select(FormatIdentifierKind)
            .ToArray();

    private static string FormatIdentifierKind(SecurityIdentifierKind kind)
        => IdentifierKindDisplayNames.TryGetValue(kind, out var displayName)
            ? displayName
            : kind.ToString();

    private static SecurityIdentifierKind ParseIdentifierKind(string displayName)
        => IdentifierKindLookup.TryGetValue(displayName, out var kind)
            ? kind
            : Enum.TryParse<SecurityIdentifierKind>(displayName, ignoreCase: true, out var parsedKind)
                ? parsedKind
                : SecurityIdentifierKind.Ticker;

    private void ClearValidationErrors()
    {
        ValidationErrors.Clear();
        RaisePropertyChanged(nameof(HasErrors));
    }

    private void AddValidationError(string message)
    {
        ValidationErrors.Add(message);
        RaisePropertyChanged(nameof(HasErrors));
    }
}
