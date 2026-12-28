using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.FundStructure;
using Meridian.Ui.Shared.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Exposes bindable state and commands to create fund-structure entities, ownership links, and account handoff drafts.
/// </summary>
public sealed class FundStructureSetupViewModel : BindableBase
{
    private readonly FundStructureSetupWorkflowService _workflowService;
    private string _organizationCode = string.Empty;
    private string _organizationName = string.Empty;
    private string _businessCode = string.Empty;
    private string _businessName = string.Empty;
    private string _clientOrFundCode = string.Empty;
    private string _clientOrFundName = string.Empty;
    private BusinessKindDto? _businessKind;
    private AccountTypeDto? _accountType;
    private bool? _createClient;
    private bool? _isControlPerson;
    private LegalEntityTypeDto? _legalEntityType;
    private LegalEntityFormDto? _legalEntityForm;
    private LegalEntityLifecycleStatusDto? _legalEntityLifecycleStatus;
    private string _legalEntityCode = string.Empty;
    private string _legalEntityName = string.Empty;
    private string _jurisdiction = string.Empty;
    private string _registrationNumber = string.Empty;
    private string _beneficialOwnerName = string.Empty;
    private string _beneficialOwnerPercent = string.Empty;
    private LegalEntityLifecycleEventKindDto? _initialLifecycleEventKind;
    private string _initialLifecycleEventSummary = string.Empty;
    private string _vehicleCode = string.Empty;
    private string _vehicleName = string.Empty;
    private string _portfolioCode = string.Empty;
    private string _portfolioName = string.Empty;
    private string _accountCode = string.Empty;
    private string _accountDisplayName = string.Empty;
    private string _institution = string.Empty;
    private string _ledgerReference = string.Empty;
    private string _baseCurrency = string.Empty;
    private string _requestedBy = Environment.UserName;
    private string _statusText = string.Empty;
    private bool _isBusy;
    private FundStructureSetupDraftDto? _validatedDraft;
    private FundStructureSetupResultDto? _lastResult;

    public FundStructureSetupViewModel(FundStructureSetupWorkflowService workflowService)
    {
        _workflowService = workflowService ?? throw new ArgumentNullException(nameof(workflowService));
        ValidationIssues = new ObservableCollection<FundStructureSetupValidationIssueDto>();
        PreviewNodes = new ObservableCollection<FundStructureNodeDto>();
        PreviewLinks = new ObservableCollection<FundStructureSetupPreviewLinkDto>();
        ValidateDraftCommand = new RelayCommand(ValidateDraft, () => !IsBusy && !HasResult);
        CreateStructureCommand = new AsyncRelayCommand(CreateStructureAsync, CanCreateStructure);
        ValidateDraft();
    }

    public ObservableCollection<FundStructureSetupValidationIssueDto> ValidationIssues { get; }
    public ObservableCollection<FundStructureNodeDto> PreviewNodes { get; }
    public ObservableCollection<FundStructureSetupPreviewLinkDto> PreviewLinks { get; }
    public IRelayCommand ValidateDraftCommand { get; }
    public IAsyncRelayCommand CreateStructureCommand { get; }
    public IReadOnlyList<BusinessKindDto> BusinessKindOptions { get; } = Enum.GetValues<BusinessKindDto>();
    public IReadOnlyList<AccountTypeDto> AccountTypeOptions { get; } = Enum.GetValues<AccountTypeDto>();
    public IReadOnlyList<KeyValuePair<bool, string>> RecordOptions { get; } = [new(false, "Fund"), new(true, "Client")];
    public IReadOnlyList<KeyValuePair<bool?, string>> ControlPersonOptions { get; } = [new(null, "Not entered"), new(true, "Yes"), new(false, "No")];
    public IReadOnlyList<LegalEntityTypeDto> LegalEntityTypeOptions { get; } = Enum.GetValues<LegalEntityTypeDto>();
    public IReadOnlyList<LegalEntityFormDto> LegalEntityFormOptions { get; } = Enum.GetValues<LegalEntityFormDto>();
    public IReadOnlyList<LegalEntityLifecycleStatusDto> LegalEntityLifecycleStatusOptions { get; } = Enum.GetValues<LegalEntityLifecycleStatusDto>();
    public IReadOnlyList<LegalEntityLifecycleEventKindDto> InitialLifecycleEventKindOptions { get; } = Enum.GetValues<LegalEntityLifecycleEventKindDto>();

    public string OrganizationCode { get => _organizationCode; set => SetDraftProperty(ref _organizationCode, value); }
    public string OrganizationName { get => _organizationName; set => SetDraftProperty(ref _organizationName, value); }
    public string BusinessCode { get => _businessCode; set => SetDraftProperty(ref _businessCode, value); }
    public string BusinessName { get => _businessName; set => SetDraftProperty(ref _businessName, value); }
    public string ClientOrFundCode { get => _clientOrFundCode; set => SetDraftProperty(ref _clientOrFundCode, value); }
    public string ClientOrFundName { get => _clientOrFundName; set => SetDraftProperty(ref _clientOrFundName, value); }
    public BusinessKindDto? BusinessKind { get => _businessKind; set => SetDraftProperty(ref _businessKind, value); }
    public AccountTypeDto? AccountType { get => _accountType; set => SetDraftProperty(ref _accountType, value); }
    public bool? IsControlPerson { get => _isControlPerson; set => SetDraftProperty(ref _isControlPerson, value); }
    public bool? CreateClient { get => _createClient; set => SetDraftProperty(ref _createClient, value); }
    public LegalEntityTypeDto? LegalEntityType { get => _legalEntityType; set => SetDraftProperty(ref _legalEntityType, value); }
    public LegalEntityFormDto? LegalEntityForm { get => _legalEntityForm; set => SetDraftProperty(ref _legalEntityForm, value); }
    public LegalEntityLifecycleStatusDto? LegalEntityLifecycleStatus { get => _legalEntityLifecycleStatus; set => SetDraftProperty(ref _legalEntityLifecycleStatus, value); }
    public string LegalEntityCode { get => _legalEntityCode; set => SetDraftProperty(ref _legalEntityCode, value); }
    public string LegalEntityName { get => _legalEntityName; set => SetDraftProperty(ref _legalEntityName, value); }
    public string Jurisdiction { get => _jurisdiction; set => SetDraftProperty(ref _jurisdiction, value); }
    public string RegistrationNumber { get => _registrationNumber; set => SetDraftProperty(ref _registrationNumber, value); }
    public string BeneficialOwnerName { get => _beneficialOwnerName; set => SetDraftProperty(ref _beneficialOwnerName, value); }
    public string BeneficialOwnerPercent { get => _beneficialOwnerPercent; set => SetDraftProperty(ref _beneficialOwnerPercent, value); }
    public LegalEntityLifecycleEventKindDto? InitialLifecycleEventKind { get => _initialLifecycleEventKind; set => SetDraftProperty(ref _initialLifecycleEventKind, value); }
    public string InitialLifecycleEventSummary { get => _initialLifecycleEventSummary; set => SetDraftProperty(ref _initialLifecycleEventSummary, value); }
    public string VehicleCode { get => _vehicleCode; set => SetDraftProperty(ref _vehicleCode, value); }
    public string VehicleName { get => _vehicleName; set => SetDraftProperty(ref _vehicleName, value); }
    public string PortfolioCode { get => _portfolioCode; set => SetDraftProperty(ref _portfolioCode, value); }
    public string PortfolioName { get => _portfolioName; set => SetDraftProperty(ref _portfolioName, value); }
    public string AccountCode { get => _accountCode; set => SetDraftProperty(ref _accountCode, value); }
    public string AccountDisplayName { get => _accountDisplayName; set => SetDraftProperty(ref _accountDisplayName, value); }
    public string Institution { get => _institution; set => SetDraftProperty(ref _institution, value); }
    public string LedgerReference { get => _ledgerReference; set => SetDraftProperty(ref _ledgerReference, value); }
    public string BaseCurrency { get => _baseCurrency; set => SetDraftProperty(ref _baseCurrency, value); }
    public string RequestedBy { get => _requestedBy; set => SetDraftProperty(ref _requestedBy, value); }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaisePropertyChanged(nameof(CanEdit));
                ValidateDraftCommand.NotifyCanExecuteChanged();
                CreateStructureCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanEdit => !IsBusy;
    public bool HasBlockingIssues => ValidationIssues.Any(static issue => issue.IsBlocking);
    public bool HasResult => _lastResult is not null;
    public string ResultSummary => _lastResult is null ? "No setup created yet." : $"Created {_lastResult.BusinessLane.Name} / {_lastResult.InvestmentPortfolio.Name} with {_lastResult.Graph.Nodes.Count} graph nodes.";
    public string LegalEntityProfileSummary => LegalEntityForm is null || LegalEntityLifecycleStatus is null
        ? "Choose the legal form and lifecycle status."
        : $"{LegalEntityForm} / {LegalEntityLifecycleStatus} / {(string.IsNullOrWhiteSpace(BeneficialOwnerName) ? "No owner entered" : "1 owner entered")}";

    public FundStructureSetupDraftDto? BuildDraft() => BuildDraft(out _);

    // The workflow contract uses non-nullable enums. Do not coerce a missing selection
    // to the first enum member or pass a made-up value to its preview.
    private FundStructureSetupDraftDto? BuildDraft(out FundStructureSetupValidationIssueDto? issue)
    {
        if (BusinessKind is not { } business)
            return Incomplete("businessLane.businessKind", "Choose a business kind.", out issue);
        if (CreateClient is not { } createClient)
            return Incomplete("clientOrFund.createClient", "Choose whether to create a client or a fund.", out issue);
        if (LegalEntityType is not { } entityType)
            return Incomplete("legalEntity.entityType", "Choose an entity type.", out issue);
        if (LegalEntityForm is not { } form)
            return Incomplete("legalEntity.legalForm", "Choose a legal form.", out issue);
        if (LegalEntityLifecycleStatus is not { } status)
            return Incomplete("legalEntity.lifecycleStatus", "Choose the lifecycle status.", out issue);
        if (InitialLifecycleEventKind is not { } initialEvent)
            return Incomplete("legalEntity.initialLifecycleEventKind", "Choose the lifecycle event.", out issue);
        if (AccountType is not { } accountType)
            return Incomplete("accountHandoff.accountType", "Choose the account type.", out issue);
        if (BaseCurrency.Trim() is not { Length: 3 } currency || !currency.All(char.IsAsciiLetter))
            return Incomplete("organization.baseCurrency", "Enter a three-letter currency code.", out issue);

        var hasOwner = !string.IsNullOrWhiteSpace(BeneficialOwnerName);
        var hasPercent = !string.IsNullOrWhiteSpace(BeneficialOwnerPercent);
        if (!hasOwner && (hasPercent || IsControlPerson.HasValue))
            return Incomplete("legalEntity.beneficialOwners", "Enter the owner or clear the ownership details.", out issue);
        if (hasOwner && !IsControlPerson.HasValue)
            return Incomplete("legalEntity.beneficialOwners", "Choose whether the owner is a control person.", out issue);

        decimal? percent = null;
        if (hasPercent)
        {
            var text = BeneficialOwnerPercent.Trim();
            if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                || value is < 0 or > 100)
            {
                return Incomplete("legalEntity.beneficialOwners", "Enter an owner percent from 0 to 100 or leave it blank if unknown.", out issue);
            }
            // TryParse can succeed after rounding a value that exceeds decimal precision.
            if (NormalizePercent(text) != NormalizePercent(value.ToString(CultureInfo.InvariantCulture)))
                return Incomplete("legalEntity.beneficialOwners", "Owner percent cannot be saved at this precision.", out issue);
            percent = value;
        }

        issue = null;
        return new(
            new FundStructureSetupOrganizationDraftDto(null, OrganizationCode, OrganizationName, BaseCurrency),
            new FundStructureSetupBusinessDraftDto(null, business, BusinessCode, BusinessName, BaseCurrency),
            new FundStructureSetupClientOrFundDraftDto(null, null, createClient, ClientOrFundCode, ClientOrFundName, BaseCurrency),
            new FundStructureSetupLegalEntityDraftDto(
                null, entityType, LegalEntityCode, LegalEntityName, Jurisdiction, BaseCurrency,
                LegalForm: form,
                LifecycleStatus: status,
                RegistrationNumber: Optional(RegistrationNumber),
                BeneficialOwners: hasOwner && IsControlPerson is { } control
                    ? [new BeneficialOwnerSummaryDto(BeneficialOwnerName.Trim(), percent, IsControlPerson: control)]
                    : [],
                InitialLifecycleEventKind: initialEvent,
                InitialLifecycleEventSummary: Optional(InitialLifecycleEventSummary)),
            new FundStructureSetupVehicleDraftDto(null, VehicleCode, VehicleName, BaseCurrency),
            new FundStructureSetupInvestmentPortfolioDraftDto(null, PortfolioCode, PortfolioName, BaseCurrency),
            new FundStructureSetupAccountHandoffDraftDto(AccountCode, AccountDisplayName, accountType, BaseCurrency,
                Optional(Institution), Optional(LedgerReference)),
            InitialOwnershipLinks: [],
            RequestedBy: RequestedBy);
    }

    private static string NormalizePercent(string value) =>
        (value.Contains('.') ? value.TrimEnd('0').TrimEnd('.') : value).TrimStart('0');

    private static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static FundStructureSetupDraftDto? Incomplete(string field, string message, out FundStructureSetupValidationIssueDto? issue)
    {
        issue = new("setup.incomplete", message, field, true);
        return null;
    }

    private void ValidateDraft()
    {
        var draft = BuildDraft(out var missing);
        var preview = draft is null ? null : _workflowService.Preview(draft);
        _validatedDraft = preview?.ValidationSummary.IsValid == true ? draft : null;
        Replace(ValidationIssues, missing is null ? preview!.ValidationSummary.Issues : [missing]);
        Replace(PreviewNodes, preview?.Nodes ?? []);
        Replace(PreviewLinks, preview?.OwnershipLinks ?? []);
        StatusText = missing?.Message ?? (_validatedDraft is not null
            ? "Draft is valid. Review the graph preview, then create the structure."
            : $"Resolve {ValidationIssues.Count(static issue => issue.IsBlocking)} blocking setup issue(s).");
        RaisePropertyChanged(nameof(HasBlockingIssues));
        RaisePropertyChanged(nameof(LegalEntityProfileSummary));
        CreateStructureCommand.NotifyCanExecuteChanged();
    }

    private async Task CreateStructureAsync()
    {
        if (!CanCreateStructure() || _validatedDraft is not { } draft)
            return;

        IsBusy = true;
        try
        {
            _lastResult = await _workflowService.CreateAsync(draft).ConfigureAwait(true);
            StatusText = "Entity setup created on this workstation.";
            RaisePropertyChanged(nameof(HasResult));
            RaisePropertyChanged(nameof(ResultSummary));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanCreateStructure() => !IsBusy && !HasResult && _validatedDraft is not null && !HasBlockingIssues;

    private void SetDraftProperty<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (SetProperty(ref field, value, name))
        {
            if (HasResult)
            {
                _lastResult = null;
                RaisePropertyChanged(nameof(HasResult));
                RaisePropertyChanged(nameof(ResultSummary));
                ValidateDraftCommand.NotifyCanExecuteChanged();
            }
            ValidateDraft();
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values)
    {
        target.Clear();
        foreach (var value in values)
        {
            target.Add(value);
        }
    }
}
