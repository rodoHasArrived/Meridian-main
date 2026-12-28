using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.DirectLending;
using Meridian.Ui.Services;
using Meridian.Wpf.Models;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the Direct Lending workstation page.
/// Provides a loan portfolio browser with per-loan servicing details, accrual history,
/// and a manual accrual trigger for operators.
/// All HTTP communication goes through <see cref="ApiClientService"/> to keep the WPF
/// layer decoupled from the backend service layer.
/// </summary>
public sealed partial class DirectLendingViewModel : BindableBase
{
    private readonly ApiClientService _apiClient;
    private readonly Services.IWorkstationContractualCashFlowApiClient _cashFlowClient;
    private readonly List<LoanSummaryDto> _allLoans = new();
    private InspectorPanelModel _selectedLoanInspector = BuildEmptyLoanInspector();
    private InspectorPanelModel _loanActionInspector = BuildLoanActionInspector(null, isDetailLoading: false, isPostingAccrual: false, string.Empty);
    private bool _hasLoadedPortfolioSnapshot;
    private bool _isRefreshing;
    private bool _isPostingAccrual;

    // ── Collections ─────────────────────────────────────────────────────────

    public ObservableCollection<LoanSummaryDto> Loans { get; } = [];
    public ObservableCollection<DailyAccrualEntryDto> Accruals { get; } = [];
    public ObservableCollection<CashTransactionDto> CashTransactions { get; } = [];
    public ObservableCollection<DirectLendingOperationsCollateralCoverageDto> CollateralCoverage { get; } = [];
    public ObservableCollection<DirectLendingOperationsStatusPostureDto> StatusPostures { get; } = [];
    public ObservableCollection<DirectLendingOperationsReconciliationExceptionDto> ReconciliationExceptions { get; } = [];
    public ObservableCollection<DirectLendingOperationsEvidenceItemDto> EvidenceItems { get; } = [];
    public ObservableCollection<DirectLendingOperationsCloseBlockerDto> CloseBlockers { get; } = [];
    public ObservableCollection<DirectLendingOperationsServicerStatementDto> ServicerStatements { get; } = [];
    public WorkstationTableModel<LoanSummaryDto> LoansTable { get; }
    public WorkstationTableModel<DailyAccrualEntryDto> AccrualsTable { get; }
    public WorkstationTableModel<CashTransactionDto> CashTransactionsTable { get; }
    public WorkstationTableModel<DirectLendingOperationsCollateralCoverageDto> CollateralCoverageTable { get; }
    public WorkstationTableModel<DirectLendingOperationsStatusPostureDto> StatusPostureTable { get; }
    public WorkstationTableModel<DirectLendingOperationsReconciliationExceptionDto> ExceptionsTable { get; }
    public WorkstationTableModel<DirectLendingOperationsEvidenceItemDto> EvidenceTable { get; }
    public WorkstationTableModel<DirectLendingOperationsCloseBlockerDto> CloseBlockersTable { get; }
    public WorkstationTableModel<DirectLendingOperationsServicerStatementDto> ServicerStatementsTable { get; }

    // ── Selected loan state ──────────────────────────────────────────────────

    private LoanSummaryDto? _selectedLoan;
    public LoanSummaryDto? SelectedLoan
    {
        get => _selectedLoan;
        set
        {
            if (SetProperty(ref _selectedLoan, value))
            {
                LoanScenarios = value is null
                    ? null
                    : new CashFlows.ContractualCashFlowScenarioViewModel(_cashFlowClient, ContractualCashFlowSubjectKinds.Loan, value.LoanId, value.FacilityName);
                _ = LoanScenarios?.RefreshRunsCommand.ExecuteAsync(null);
                RaiseSelectedLoanStateChanged();
                _ = LoadLoanDetailAsync(value);
            }
        }
    }

    private CashFlows.ContractualCashFlowScenarioViewModel? _loanScenarios;

    /// <summary>Cash-flow scenario workbench for the selected facility (web-UI parity with the loan book).</summary>
    public CashFlows.ContractualCashFlowScenarioViewModel? LoanScenarios
    {
        get => _loanScenarios;
        private set { if (SetProperty(ref _loanScenarios, value)) RaisePropertyChanged(nameof(HasLoanScenarios)); }
    }

    public bool HasLoanScenarios => LoanScenarios is not null;

    private LoanContractDetailDto? _selectedContract;
    public LoanContractDetailDto? SelectedContract
    {
        get => _selectedContract;
        private set
        {
            if (SetProperty(ref _selectedContract, value))
            {
                UpdateLoanInspectors();
            }
        }
    }

    private LoanServicingStateDto? _selectedServicing;
    public LoanServicingStateDto? SelectedServicing
    {
        get => _selectedServicing;
        private set
        {
            if (SetProperty(ref _selectedServicing, value))
            {
                UpdateLoanInspectors();
                RaiseUnappliedCashStateChanged();
            }
        }
    }

    // ── Status & filter ──────────────────────────────────────────────────────

    private string _statusText = "Loading portfolio…";
    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (SetProperty(ref _statusText, value))
            {
                OnPropertyChanged(nameof(LoanActionStateDetail));
                UpdateLoanInspectors();
            }
        }
    }

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ApplyFilter();
            }
        }
    }

    private string _selectedStatusFilter = "All";
    public string SelectedStatusFilter
    {
        get => _selectedStatusFilter;
        set
        {
            if (SetProperty(ref _selectedStatusFilter, value))
            {
                ApplyFilter();
            }
        }
    }

    private bool _isDetailLoading;
    public bool IsDetailLoading
    {
        get => _isDetailLoading;
        private set
        {
            if (SetProperty(ref _isDetailLoading, value))
            {
                RaiseSelectedLoanStateChanged();
            }
        }
    }

    private Visibility _accrualResultVisibility = Visibility.Collapsed;
    public Visibility AccrualResultVisibility
    {
        get => _accrualResultVisibility;
        private set => SetProperty(ref _accrualResultVisibility, value);
    }

    private string _accrualResultText = string.Empty;
    public string AccrualResultText
    {
        get => _accrualResultText;
        private set
        {
            if (SetProperty(ref _accrualResultText, value))
            {
                UpdateLoanInspectors();
            }
        }
    }

    // ── PRD-115: apply or refund unapplied cash (desktop-owned loan commands) ──

    private bool _isSubmittingUnappliedCash;
    public bool IsSubmittingUnappliedCash
    {
        get => _isSubmittingUnappliedCash;
        private set
        {
            if (SetProperty(ref _isSubmittingUnappliedCash, value))
            {
                RaiseUnappliedCashStateChanged();
            }
        }
    }

    private string _unappliedCashAmountText = string.Empty;
    public string UnappliedCashAmountText
    {
        get => _unappliedCashAmountText;
        set
        {
            if (SetProperty(ref _unappliedCashAmountText, value ?? string.Empty))
            {
                RaiseUnappliedCashStateChanged();
            }
        }
    }

    private string _unappliedCashExternalRef = string.Empty;
    public string UnappliedCashExternalRef
    {
        get => _unappliedCashExternalRef;
        set
        {
            if (SetProperty(ref _unappliedCashExternalRef, value ?? string.Empty))
            {
                RaiseUnappliedCashStateChanged();
            }
        }
    }

    private string _unappliedCashResultText = string.Empty;
    public string UnappliedCashResultText
    {
        get => _unappliedCashResultText;
        private set
        {
            if (SetProperty(ref _unappliedCashResultText, value))
            {
                OnPropertyChanged(nameof(UnappliedCashResultVisibility));
            }
        }
    }

    public Visibility UnappliedCashResultVisibility
        => string.IsNullOrWhiteSpace(UnappliedCashResultText) ? Visibility.Collapsed : Visibility.Visible;

    public string HeldUnappliedCashText => SelectedServicing is { } servicing
        ? FormatLoanMoney(servicing.Balances.UnappliedCash, SelectedLoan?.BaseCurrency)
        : "Select a loan";

    public bool CanApplyUnappliedCash => ValidateUnappliedCashAction(
        SelectedServicing, IsDetailLoading, IsSubmittingUnappliedCash, UnappliedCashAmountText, UnappliedCashExternalRef, isRefund: false, out _) is null;

    public bool CanRefundUnappliedCash => ValidateUnappliedCashAction(
        SelectedServicing, IsDetailLoading, IsSubmittingUnappliedCash, UnappliedCashAmountText, UnappliedCashExternalRef, isRefund: true, out _) is null;

    public string ApplyUnappliedCashTooltip => ValidateUnappliedCashAction(
            SelectedServicing, IsDetailLoading, IsSubmittingUnappliedCash, UnappliedCashAmountText, UnappliedCashExternalRef, isRefund: false, out _, SelectedLoan?.BaseCurrency)
        ?? "Apply this much of the held cash to amounts owed (interest, fees, penalty, then principal). Anything not owed stays held.";

    public string RefundUnappliedCashTooltip => ValidateUnappliedCashAction(
            SelectedServicing, IsDetailLoading, IsSubmittingUnappliedCash, UnappliedCashAmountText, UnappliedCashExternalRef, isRefund: true, out _, SelectedLoan?.BaseCurrency)
        ?? "Return this much of the held cash to the borrower under the external payment reference.";

    // ── Computed ─────────────────────────────────────────────────────────────

    public bool HasSelectedLoan => SelectedLoan is not null;

    public bool HasLoans => Loans.Count > 0;

    public bool IsLoanGridVisible => HasLoans;

    public bool IsLoanEmptyStateVisible => !HasLoans;

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                OnPropertyChanged(nameof(CanRefreshPortfolio));
                OnPropertyChanged(nameof(LoanActionStateDetail));
                UpdateLoanInspectors();
            }
        }
    }

    public bool IsPostingAccrual
    {
        get => _isPostingAccrual;
        private set
        {
            if (SetProperty(ref _isPostingAccrual, value))
            {
                RaiseSelectedLoanStateChanged();
            }
        }
    }

    public bool CanRefreshPortfolio => CanRefreshPortfolioForState(IsRefreshing);

    public bool CanPostAccrual => CanPostAccrualForState(SelectedLoan, IsDetailLoading, IsPostingAccrual);

    public string PostAccrualTooltip => BuildPostAccrualTooltip(SelectedLoan, IsDetailLoading, IsPostingAccrual);

    public string LoanActionStateTitle => HasSelectedLoan ? "Selected loan ready for review" : "Select a loan";

    public string LoanActionStateDetail => HasSelectedLoan
        ? PostAccrualTooltip
        : "Select a loan row before posting accruals or reviewing servicing evidence.";

    public InspectorPanelModel SelectedLoanInspector
    {
        get => _selectedLoanInspector;
        private set => SetProperty(ref _selectedLoanInspector, value);
    }

    public InspectorPanelModel LoanActionInspector
    {
        get => _loanActionInspector;
        private set => SetProperty(ref _loanActionInspector, value);
    }

    public IReadOnlyList<string> StatusFilters { get; } =
        ["All", "Draft", "Approved", "Active", "Suspended", "Matured", "Closed", "Defaulted"];

    // ── Commands ─────────────────────────────────────────────────────────────

    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand PostAccrualCommand { get; }
    public IAsyncRelayCommand ApplyUnappliedCashCommand { get; }
    public IAsyncRelayCommand RefundUnappliedCashCommand { get; }

    // ── Constructor ──────────────────────────────────────────────────────────

    public CashFlows.RepaymentDesignViewModel RepaymentDesign { get; }

    internal DirectLendingViewModel(ApiClientService apiClient)
    {
        _apiClient = apiClient;
        _cashFlowClient = new Services.WorkstationContractualCashFlowApiClient(_apiClient);
        RepaymentDesign = new((request, ct) => _apiClient.PostWithResponseAsync<RepaymentDesignResponse>(
            UiApiRoutes.FinancialArrangementRepaymentDesign, request, ct), new Services.RepaymentDesignFiles());

        LoansTable = new WorkstationTableModel<LoanSummaryDto>(
            Loans,
            [
                new("Facility", nameof(LoanSummaryDto.FacilityName), 190),
                new("Borrower", nameof(LoanSummaryDto.BorrowerName), 150),
                new("Status", nameof(LoanSummaryDto.Status), 95),
                new("Principal", nameof(LoanSummaryDto.PrincipalOutstanding), 110, "{0:C0}"),
                new("Available", nameof(LoanSummaryDto.AvailableToDraw), 105, "{0:C0}"),
                new("Maturity", nameof(LoanSummaryDto.MaturityDate), 95, "{0:d}")
            ],
            "Direct lending loans",
            "No loans available",
            "Refresh after the direct-lending API is reachable or clear filters that hide retained loans.");

        AccrualsTable = new WorkstationTableModel<DailyAccrualEntryDto>(
            Accruals,
            [
                new("Date", nameof(DailyAccrualEntryDto.AccrualDate), 95, "{0:d}"),
                new("Interest", nameof(DailyAccrualEntryDto.InterestAmount), 105, "{0:C2}"),
                new("Commit. Fee", nameof(DailyAccrualEntryDto.CommitmentFeeAmount), 105, "{0:C2}"),
                new("Penalty", nameof(DailyAccrualEntryDto.PenaltyAmount), 95, "{0:C2}"),
                new("Rate", nameof(DailyAccrualEntryDto.AnnualRateApplied), 80, "{0:P3}")
            ],
            "Loan accruals",
            "No accrual evidence",
            "Select a retained loan with accrual projections before reviewing daily accrual evidence.");

        CashTransactionsTable = new WorkstationTableModel<CashTransactionDto>(
            CashTransactions,
            [
                new("Effective", nameof(CashTransactionDto.EffectiveDate), 95, "{0:d}"),
                new("Type", nameof(CashTransactionDto.TransactionType), 120),
                new("Amount", nameof(CashTransactionDto.Amount), 110, "{0:C2}"),
                new("Currency", nameof(CashTransactionDto.Currency), 85),
                new("External Ref", nameof(CashTransactionDto.ExternalRef), 160)
            ],
            "Loan cash transactions",
            "No cash transactions",
            "Select a retained loan with cash activity before reviewing transaction evidence.");

        CollateralCoverageTable = new WorkstationTableModel<DirectLendingOperationsCollateralCoverageDto>(
            CollateralCoverage,
            [
                new("Facility", nameof(DirectLendingOperationsCollateralCoverageDto.FacilityName), 190),
                new("Principal", nameof(DirectLendingOperationsCollateralCoverageDto.PrincipalOutstanding), 110, "{0:C0}"),
                new("Collateral", nameof(DirectLendingOperationsCollateralCoverageDto.CollateralValue), 110, "{0:C0}"),
                new("Coverage", nameof(DirectLendingOperationsCollateralCoverageDto.CoverageRatio), 95, "{0:P1}"),
                new("Status", nameof(DirectLendingOperationsCollateralCoverageDto.Status), 110)
            ],
            "Collateral coverage",
            "No collateral coverage",
            "The shared direct-lending operations read model has no retained collateral coverage rows.");

        StatusPostureTable = new WorkstationTableModel<DirectLendingOperationsStatusPostureDto>(
            StatusPostures,
            [
                new("Facility", nameof(DirectLendingOperationsStatusPostureDto.FacilityName), 190),
                new("Loan Status", nameof(DirectLendingOperationsStatusPostureDto.LoanStatus), 110),
                new("Covenants", nameof(DirectLendingOperationsStatusPostureDto.CovenantStatus), 130),
                new("PIK", nameof(DirectLendingOperationsStatusPostureDto.PikEnabled), 70),
                new("Amortization", nameof(DirectLendingOperationsStatusPostureDto.AmortizationType), 130),
                new("Restructure", nameof(DirectLendingOperationsStatusPostureDto.RestructurePosture), 170)
            ],
            "Covenant and status posture",
            "No status posture",
            "The shared operations read model did not return covenant, PIK, restructure, or amortization posture.");

        ExceptionsTable = new WorkstationTableModel<DirectLendingOperationsReconciliationExceptionDto>(
            ReconciliationExceptions,
            [
                new("Facility", nameof(DirectLendingOperationsReconciliationExceptionDto.FacilityName), 190),
                new("Type", nameof(DirectLendingOperationsReconciliationExceptionDto.ExceptionType), 150),
                new("Status", nameof(DirectLendingOperationsReconciliationExceptionDto.Status), 110),
                new("Assigned", nameof(DirectLendingOperationsReconciliationExceptionDto.AssignedTo), 120),
                new("Detail", nameof(DirectLendingOperationsReconciliationExceptionDto.Detail), 260)
            ],
            "Reconciliation exceptions",
            "No open exceptions",
            "The shared operations read model has no open direct-lending reconciliation exceptions.");

        EvidenceTable = new WorkstationTableModel<DirectLendingOperationsEvidenceItemDto>(
            EvidenceItems,
            [
                new("Facility", nameof(DirectLendingOperationsEvidenceItemDto.FacilityName), 180),
                new("Type", nameof(DirectLendingOperationsEvidenceItemDto.EvidenceType), 120),
                new("Label", nameof(DirectLendingOperationsEvidenceItemDto.Label), 180),
                new("Status", nameof(DirectLendingOperationsEvidenceItemDto.Status), 110),
                new("Route", nameof(DirectLendingOperationsEvidenceItemDto.Route), 220)
            ],
            "Operations evidence",
            "No retained evidence",
            "The shared operations read model has no direct-lending evidence rows.");

        CloseBlockersTable = new WorkstationTableModel<DirectLendingOperationsCloseBlockerDto>(
            CloseBlockers,
            [
                new("Facility", nameof(DirectLendingOperationsCloseBlockerDto.FacilityName), 190),
                new("Type", nameof(DirectLendingOperationsCloseBlockerDto.BlockerType), 140),
                new("Severity", nameof(DirectLendingOperationsCloseBlockerDto.Severity), 100),
                new("Detail", nameof(DirectLendingOperationsCloseBlockerDto.Detail), 300)
            ],
            "Close blockers",
            "No close blockers",
            "Direct-lending operations have no close blockers in the shared read model.");

        ServicerStatementsTable = new WorkstationTableModel<DirectLendingOperationsServicerStatementDto>(
            ServicerStatements,
            [
                new("Servicer", nameof(DirectLendingOperationsServicerStatementDto.ServicerName), 150),
                new("Kind", nameof(DirectLendingOperationsServicerStatementDto.Kind), 95),
                new("Date", nameof(DirectLendingOperationsServicerStatementDto.StatementDate), 95, "{0:d}"),
                new("Status", nameof(DirectLendingOperationsServicerStatementDto.Status), 115),
                new("Rows", nameof(DirectLendingOperationsServicerStatementDto.RowCount), 70),
                new("Unmapped", nameof(DirectLendingOperationsServicerStatementDto.UnmappedRowCount), 90),
                new("Ready", nameof(DirectLendingOperationsServicerStatementDto.ReadyToApplyRowCount), 80),
                new("Applied", nameof(DirectLendingOperationsServicerStatementDto.AppliedRowCount), 85)
            ],
            "Servicer statement batches",
            "No imported servicer statements",
            "Import servicer position or remittance statements through the shared Direct Lending statement intake endpoints.");

        RefreshCommand = new AsyncRelayCommand(() => RefreshAsync(), () => CanRefreshPortfolio);
        PostAccrualCommand = new AsyncRelayCommand(() => PostAccrualAsync(), () => CanPostAccrual);
        ApplyUnappliedCashCommand = new AsyncRelayCommand(() => SubmitUnappliedCashAsync(isRefund: false), () => CanApplyUnappliedCash);
        RefundUnappliedCashCommand = new AsyncRelayCommand(() => SubmitUnappliedCashAsync(isRefund: true), () => CanRefundUnappliedCash);
    }

    // ── Initialisation ───────────────────────────────────────────────────────

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await RefreshAsync(ct);
    }

    // ── Data loading ─────────────────────────────────────────────────────────

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        IsRefreshing = true;
        StatusText = "Loading portfolio…";

        try
        {
            var portfolioTask = _apiClient.GetWithResponseAsync<LoanPortfolioSummaryDto>("/api/loans/portfolio", ct);
            var operationsTask = _apiClient.GetWithResponseAsync<DirectLendingOperationsReadModelDto>("/api/loans/operations", ct);

            // Resume on the caller's context: everything below mutates bound collections and raises
            // property notifications, which WPF requires on the UI thread.
            await Task.WhenAll(portfolioTask, operationsTask).ConfigureAwait(true);

            var portfolio = (await portfolioTask.ConfigureAwait(true)).DataOrLoggedNull("Load loan portfolio summary");
            var operations = (await operationsTask.ConfigureAwait(true)).DataOrLoggedNull("Load direct-lending operations read model");

            _allLoans.Clear();
            if (portfolio?.Loans is not null)
            {
                _allLoans.AddRange(portfolio.Loans);
            }

            ApplyOperationsReadModel(operations);

            _hasLoadedPortfolioSnapshot = portfolio is not null;
            ApplyFilter();

            StatusText = BuildPortfolioStatusText(portfolio);

            // The agenda reads every loan's obligation view on the server; load it after the loan
            // list so opening a row can select the loan.
            _ = LoadAgendaAsync(ct);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Refresh cancelled.";
        }
        catch (Exception)
        {
            _hasLoadedPortfolioSnapshot = false;
            _allLoans.Clear();
            ApplyOperationsReadModel(null);
            ApplyFilter();
            StatusText = "Failed to load portfolio — check service connection.";
        }
        finally
        {
            IsRefreshing = false;
            RaiseLoanCollectionStateChanged();
        }
    }

    public static string BuildPortfolioStatusText(LoanPortfolioSummaryDto? portfolio)
    {
        if (portfolio is null)
            return "Service unavailable — backend not reachable.";
        static bool KnownCurrency(CurrencyCode currency) =>
            currency is CurrencyCode.USD or CurrencyCode.EUR or CurrencyCode.GBP or CurrencyCode.JPY;
        var amounts = portfolio.CurrencyTotals?.Select(total =>
            KnownCurrency(total.Currency) && total.TotalPrincipalOutstanding is { } amount
                ? $"{total.Currency} {amount:N0}"
                : $"{total.Currency} unavailable").ToArray();
        var principal = amounts is { Length: > 0 }
            ? string.Join("; ", amounts)
            : portfolio.TotalCurrency is { } currency && KnownCurrency(currency)
              && portfolio.TotalPrincipalOutstanding is { } amount
                ? $"{currency} {amount:N0}"
                : "unavailable (currency not reported)";
        return $"{portfolio.TotalLoans} loan(s) — {portfolio.ActiveLoans} active, principal outstanding: {principal}";
    }

    private void ApplyOperationsReadModel(DirectLendingOperationsReadModelDto? operations)
    {
        CollateralCoverage.Clear();
        StatusPostures.Clear();
        ReconciliationExceptions.Clear();
        EvidenceItems.Clear();
        CloseBlockers.Clear();
        ServicerStatements.Clear();

        if (operations is null)
        {
            return;
        }

        foreach (var row in operations.CollateralCoverage)
        {
            CollateralCoverage.Add(row);
        }

        foreach (var row in operations.CovenantStatusPosture)
        {
            StatusPostures.Add(row);
        }

        foreach (var row in operations.ReconciliationExceptions)
        {
            ReconciliationExceptions.Add(row);
        }

        foreach (var row in operations.Evidence)
        {
            EvidenceItems.Add(row);
        }

        foreach (var row in operations.CloseBlockers)
        {
            CloseBlockers.Add(row);
        }

        if (operations.ServicerStatements is not null)
        {
            foreach (var row in operations.ServicerStatements)
            {
                ServicerStatements.Add(row);
            }
        }
    }

    private async Task LoadLoanDetailAsync(LoanSummaryDto? summary)
    {
        if (summary is null)
        {
            SelectedContract = null;
            SelectedServicing = null;
            Accruals.Clear();
            CashTransactions.Clear();
            ClearObligations();
            IsDetailLoading = false;
            UpdateLoanInspectors();
            return;
        }

        var requestedLoanId = summary.LoanId;
        IsDetailLoading = true;
        AccrualResultVisibility = Visibility.Collapsed;
        // Read-only and independent of the detail reads; it reports its own failure.
        _ = LoadObligationsAsync(requestedLoanId);

        try
        {
            var contractTask = _apiClient.GetWithResponseAsync<LoanContractDetailDto>(
                $"/api/loans/{summary.LoanId}");
            var servicingTask = _apiClient.GetWithResponseAsync<LoanServicingStateDto>(
                $"/api/loans/{summary.LoanId}/servicing-state");
            var accrualsTask = _apiClient.GetWithResponseAsync<List<DailyAccrualEntryDto>>(
                $"/api/loans/{summary.LoanId}/projections/accruals");
            var cashTask = _apiClient.GetWithResponseAsync<List<CashTransactionDto>>(
                $"/api/loans/{summary.LoanId}/cash-transactions");

            await Task.WhenAll(contractTask, servicingTask, accrualsTask, cashTask)
                .ConfigureAwait(false);

            if (SelectedLoan?.LoanId != requestedLoanId)
            {
                return;
            }

            var contract = (await contractTask.ConfigureAwait(false)).DataOrLoggedNull("Load loan contract detail");
            var servicing = (await servicingTask.ConfigureAwait(false)).DataOrLoggedNull("Load loan servicing state");
            var accruals = (await accrualsTask.ConfigureAwait(false)).DataOrLoggedNull("Load loan accrual projections");
            var cash = (await cashTask.ConfigureAwait(false)).DataOrLoggedNull("Load loan cash transactions");

            SelectedContract = contract;
            SelectedServicing = servicing;

            Accruals.Clear();
            if (accruals is { })
            {
                foreach (var a in accruals.OrderByDescending(a => a.AccrualDate))
                {
                    Accruals.Add(a);
                }
            }

            CashTransactions.Clear();
            if (cash is { })
            {
                foreach (var tx in cash.OrderByDescending(t => t.EffectiveDate))
                {
                    CashTransactions.Add(tx);
                }
            }
        }
        catch (Exception)
        {
            if (SelectedLoan?.LoanId == requestedLoanId)
            {
                SelectedContract = null;
                SelectedServicing = null;
                Accruals.Clear();
                CashTransactions.Clear();
                AccrualResultText = "Loan detail unavailable — check the direct-lending API before posting accruals.";
                AccrualResultVisibility = Visibility.Visible;
            }
        }
        finally
        {
            if (SelectedLoan?.LoanId == requestedLoanId)
            {
                IsDetailLoading = false;
                UpdateLoanInspectors();
            }
        }
    }

    private async Task PostAccrualAsync(CancellationToken ct = default)
    {
        if (!CanPostAccrual || SelectedLoan is null)
        {
            return;
        }

        IsPostingAccrual = true;
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var body = new { AccrualDate = today };

        try
        {
            var response = await _apiClient.PostWithResponseAsync<DailyAccrualEntryDto>(
                $"/api/loans/{SelectedLoan.LoanId}/accruals/daily", body, ct)
                .ConfigureAwait(false);

            if (response.Success)
            {
                // A success with no payload (empty body) is still a posted accrual; only a
                // failed response may show the failure text.
                AccrualResultText = response.Data is { } result
                    ? $"Accrual posted for {result.AccrualDate}: interest ${result.InterestAmount:N2}, " +
                      $"commitment fee ${result.CommitmentFeeAmount:N2}"
                    : "Accrual posted.";
            }
            else
            {
                AccrualResultText = string.IsNullOrWhiteSpace(response.ErrorMessage)
                    ? "Accrual failed — the workstation service rejected the request."
                    : $"Accrual failed: {response.ErrorMessage}";
            }

            AccrualResultVisibility = Visibility.Visible;

            await LoadLoanDetailAsync(SelectedLoan).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AccrualResultText = $"Accrual failed: {ex.Message}";
            AccrualResultVisibility = Visibility.Visible;
        }
        finally
        {
            IsPostingAccrual = false;
        }
    }

    private async Task SubmitUnappliedCashAsync(bool isRefund, CancellationToken ct = default)
    {
        var loan = SelectedLoan;
        var reason = ValidateUnappliedCashAction(
            SelectedServicing, IsDetailLoading, IsSubmittingUnappliedCash, UnappliedCashAmountText, UnappliedCashExternalRef, isRefund, out var amount);
        if (loan is null || reason is not null)
        {
            return;
        }

        IsSubmittingUnappliedCash = true;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var externalRef = string.IsNullOrWhiteSpace(UnappliedCashExternalRef) ? null : UnappliedCashExternalRef.Trim();
        var path = $"/api/loans/{loan.LoanId}/unapplied-cash/{(isRefund ? "refund" : "apply")}";

        // A retry of the same logical request (same loan, action, amount, reference and day) reuses
        // its command id, so the server recognises a request that committed but whose response was
        // lost instead of applying or refunding the cash a second time.
        var key = new UnappliedCashCommandKey(loan.LoanId, isRefund, amount, externalRef, today);
        _pendingUnappliedCashCommand = ResolveUnappliedCashCommand(_pendingUnappliedCashCommand, key, Guid.NewGuid);
        var metadata = new DirectLendingCommandMetadataDto(_pendingUnappliedCashCommand.Value.CommandId, null, null, "meridian.wpf", false);
        object body = isRefund
            ? new DirectLendingCommandEnvelope<RefundUnappliedCashRequest>(new RefundUnappliedCashRequest(amount, today, externalRef ?? string.Empty), metadata)
            : new DirectLendingCommandEnvelope<ApplyUnappliedCashRequest>(new ApplyUnappliedCashRequest(amount, today, null, externalRef), metadata);

        try
        {
            var response = await _apiClient.PostWithResponseAsync<LoanServicingStateDto>(path, body, ct).ConfigureAwait(false);
            if (response.Success)
            {
                _pendingUnappliedCashCommand = null;
            }

            if (!IsStillSelected(loan))
            {
                // The operator moved to another loan while this ran. Reloading the submitted loan now
                // would set IsDetailLoading for the new selection and never clear it.
                return;
            }

            UnappliedCashResultText = BuildUnappliedCashResultText(isRefund, amount, SelectedServicing, response.Success, response.Data, response.ErrorMessage, loan.BaseCurrency);
            if (response.Success)
            {
                UnappliedCashAmountText = string.Empty;
                await LoadLoanDetailAsync(loan).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            UnappliedCashResultText = $"{(isRefund ? "Refund" : "Apply")} failed: {ex.Message}";
        }
        finally
        {
            IsSubmittingUnappliedCash = false;
        }
    }

    private bool IsStillSelected(LoanSummaryDto submitted) => SelectedLoan?.LoanId == submitted.LoanId;

    private (UnappliedCashCommandKey Key, Guid CommandId)? _pendingUnappliedCashCommand;

    /// <summary>The inputs that make two unapplied-cash submissions the same logical request.</summary>
    internal readonly record struct UnappliedCashCommandKey(Guid LoanId, bool IsRefund, decimal Amount, string? ExternalRef, DateOnly EffectiveDate);

    /// <summary>
    /// PRD-115: reuse the pending command id when the operator retries the same request after a
    /// failure or lost response; any change to the request starts a new command.
    /// </summary>
    internal static (UnappliedCashCommandKey Key, Guid CommandId) ResolveUnappliedCashCommand(
        (UnappliedCashCommandKey Key, Guid CommandId)? pending,
        UnappliedCashCommandKey key,
        Func<Guid> newId)
        => pending is { } existing && existing.Key == key ? existing : (key, newId());

    /// <summary>
    /// PRD-115: why Apply or Refund unapplied cash cannot run yet, or null when it can. Mirrors the
    /// server's validation (positive, no more than held; a refund needs an external reference) so
    /// the buttons explain themselves instead of failing on submit.
    /// </summary>
    public static string? ValidateUnappliedCashAction(
        LoanServicingStateDto? servicing,
        bool isDetailLoading,
        bool isSubmitting,
        string amountText,
        string? externalRef,
        bool isRefund,
        out decimal amount,
        CurrencyCode? currency = null)
    {
        amount = 0m;
        if (servicing is null)
        {
            return "Select a loan and wait for its servicing detail to load.";
        }

        if (isDetailLoading)
        {
            return "Wait for the selected loan detail to finish loading.";
        }

        if (isSubmitting)
        {
            return "An unapplied cash request is already running.";
        }

        var held = servicing.Balances.UnappliedCash;
        if (held <= 0m)
        {
            return "This loan holds no unapplied cash.";
        }

        if (!decimal.TryParse(amountText, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.CurrentCulture, out var parsed) || parsed <= 0m)
        {
            return "Enter a positive amount.";
        }

        if (parsed > held)
        {
            return $"The amount exceeds the {FormatLoanMoney(held, currency)} held.";
        }

        if (isRefund && string.IsNullOrWhiteSpace(externalRef))
        {
            return "Enter the external reference of the outgoing payment before refunding.";
        }

        // The amount is only handed back when the action is allowed.
        amount = parsed;
        return null;
    }

    public static string BuildUnappliedCashResultText(
        bool isRefund,
        decimal requested,
        LoanServicingStateDto? before,
        bool success,
        LoanServicingStateDto? after,
        string? errorMessage,
        CurrencyCode? currency = null)
    {
        var action = isRefund ? "Refund" : "Apply";
        if (!success)
        {
            return string.IsNullOrWhiteSpace(errorMessage)
                ? $"{action} failed — the workstation service rejected the request."
                : $"{action} failed: {errorMessage}";
        }

        if (after is null || before is null)
        {
            return isRefund ? $"Refunded {FormatLoanMoney(requested, currency)}." : "Unapplied cash applied.";
        }

        var moved = before.Balances.UnappliedCash - after.Balances.UnappliedCash;
        return isRefund
            ? $"Refunded {FormatLoanMoney(moved, currency)}; {FormatLoanMoney(after.Balances.UnappliedCash, currency)} still held."
            : $"Applied {FormatLoanMoney(moved, currency)} to amounts owed; {FormatLoanMoney(after.Balances.UnappliedCash, currency)} still held.";
    }

    /// <summary>
    /// PRD-115: unapplied-cash amounts are in the loan's base currency, which can differ from the
    /// workstation's, so they carry the ISO code (e.g. "1,000.00 EUR") with culture number formatting.
    /// </summary>
    internal static string FormatLoanMoney(decimal amount, CurrencyCode? currency)
        => currency is { } code ? $"{amount:N2} {code}" : amount.ToString("C2");

    private void RaiseUnappliedCashStateChanged()
    {
        OnPropertyChanged(nameof(HeldUnappliedCashText));
        OnPropertyChanged(nameof(CanApplyUnappliedCash));
        OnPropertyChanged(nameof(CanRefundUnappliedCash));
        OnPropertyChanged(nameof(ApplyUnappliedCashTooltip));
        OnPropertyChanged(nameof(RefundUnappliedCashTooltip));
        ApplyUnappliedCashCommand?.NotifyCanExecuteChanged();
        RefundUnappliedCashCommand?.NotifyCanExecuteChanged();
    }

    // ── Filtering ────────────────────────────────────────────────────────────

    private void ApplyFilter()
    {
        var selectedLoanId = SelectedLoan?.LoanId;
        IEnumerable<LoanSummaryDto> filtered = _allLoans;

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            filtered = filtered.Where(l =>
                l.FacilityName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                l.BorrowerName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedStatusFilter, "All", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<LoanStatus>(SelectedStatusFilter, ignoreCase: true, out var status))
        {
            filtered = filtered.Where(l => l.Status == status);
        }

        Loans.Clear();
        foreach (var loan in filtered)
        {
            Loans.Add(loan);
        }

        var nextSelection = selectedLoanId is Guid loanId
            ? Loans.FirstOrDefault(l => l.LoanId == loanId)
            : null;
        nextSelection ??= Loans.FirstOrDefault();

        if (!Equals(SelectedLoan, nextSelection))
        {
            SelectedLoan = nextSelection;
        }
        else
        {
            UpdateLoanInspectors();
        }

        RaiseLoanCollectionStateChanged();
    }

    private void NotifyCommandsChanged()
    {
        RefreshCommand.NotifyCanExecuteChanged();
        PostAccrualCommand.NotifyCanExecuteChanged();
        RaiseUnappliedCashStateChanged();
    }

    private void RaiseSelectedLoanStateChanged()
    {
        RaisePropertyChanged(nameof(HasSelectedLoan));
        OnPropertyChanged(nameof(CanPostAccrual));
        OnPropertyChanged(nameof(PostAccrualTooltip));
        OnPropertyChanged(nameof(LoanActionStateTitle));
        OnPropertyChanged(nameof(LoanActionStateDetail));
        NotifyCommandsChanged();
        UpdateLoanInspectors();
    }

    private void RaiseLoanCollectionStateChanged()
    {
        OnPropertyChanged(nameof(HasLoans));
        OnPropertyChanged(nameof(IsLoanGridVisible));
        OnPropertyChanged(nameof(IsLoanEmptyStateVisible));
        OnPropertyChanged(nameof(LoanActionStateTitle));
        OnPropertyChanged(nameof(LoanActionStateDetail));
        UpdateLoanInspectors();
    }

    private void UpdateLoanInspectors()
    {
        SelectedLoanInspector = SelectedLoan is null
            ? BuildEmptyLoanInspector()
            : BuildLoanInspector(SelectedLoan, SelectedContract, SelectedServicing, IsDetailLoading);
        LoanActionInspector = BuildLoanActionInspector(SelectedLoan, IsDetailLoading, IsPostingAccrual, AccrualResultText);
    }

    public static bool CanRefreshPortfolioForState(bool isRefreshing) => !isRefreshing;

    public static bool CanPostAccrualForState(
        LoanSummaryDto? selectedLoan,
        bool isDetailLoading,
        bool isPostingAccrual)
        => selectedLoan is not null && !isDetailLoading && !isPostingAccrual;

    internal static string BuildPostAccrualTooltip(
        LoanSummaryDto? selectedLoan,
        bool isDetailLoading,
        bool isPostingAccrual)
    {
        if (selectedLoan is null)
        {
            return "Select a direct-lending loan before posting daily accruals.";
        }

        if (isPostingAccrual)
        {
            return "Daily accrual posting is already running for the selected loan.";
        }

        if (isDetailLoading)
        {
            return "Wait for the selected loan detail to load before posting accruals.";
        }

        return $"Post today's daily accrual for {selectedLoan.FacilityName}.";
    }

    internal static InspectorPanelModel BuildLoanInspector(
        LoanSummaryDto selected,
        LoanContractDetailDto? contract,
        LoanServicingStateDto? servicing,
        bool isDetailLoading)
    {
        var detail = isDetailLoading
            ? "Loan contract and servicing evidence are loading from the shared direct-lending API."
            : contract is null || servicing is null
                ? "Loan detail is unavailable; refresh or verify the direct-lending API before acting."
                : "Review retained contract, servicing balance, and activity evidence before posting accruals.";

        return new InspectorPanelModel
        {
            Title = selected.FacilityName,
            Subtitle = selected.BorrowerName,
            Detail = detail,
            Badge = new WorkstationBadgeModel("Status", selected.Status.ToString(), "\uE9D9", ToneForLoanStatus(selected.Status)),
            Facts =
            [
                new("Principal", selected.PrincipalOutstanding.ToString("C0")),
                new("Available", selected.AvailableToDraw.ToString("C0")),
                new("Accrued interest", selected.InterestAccruedUnpaid.ToString("C2")),
                new("Penalty", selected.PenaltyAccruedUnpaid.ToString("C2")),
                // PRD-115: owed to the borrower, so shown beside, not inside, the receivables.
                new("Prepaid interest", selected.PrepaidInterest.ToString("C2")),
                new("Unapplied cash", selected.UnappliedCash.ToString("C2")),
                new("Maturity", selected.MaturityDate.ToString("d")),
                new("Last accrual", selected.LastAccrualDate?.ToString("d") ?? "Not posted"),
                new("Commitment", (contract?.CurrentTerms.CommitmentAmount ?? selected.CommitmentAmount).ToString("C0")),
                new("Revision", servicing?.ServicingRevision.ToString("N0") ?? "Unavailable")
            ]
        };
    }

    private static InspectorPanelModel BuildEmptyLoanInspector()
        => new()
        {
            Title = "No loan selected",
            Subtitle = "Direct lending inspector",
            Detail = "Select a retained loan row to inspect contract terms, servicing balances, accrual evidence, and cash activity."
        };

    internal static InspectorPanelModel BuildLoanActionInspector(
        LoanSummaryDto? selected,
        bool isDetailLoading,
        bool isPostingAccrual,
        string accrualResultText)
        => new()
        {
            Title = selected is null ? "Loan actions unavailable" : "Selected loan actions",
            Subtitle = selected?.FacilityName ?? "No row selected",
            Detail = selected is null
                ? "Accrual posting stays disabled until an operator selects a retained loan."
                : BuildPostAccrualTooltip(selected, isDetailLoading, isPostingAccrual),
            Badge = new WorkstationBadgeModel(
                "Accrual",
                CanPostAccrualForState(selected, isDetailLoading, isPostingAccrual) ? "Ready" : "Blocked",
                "\uE8FD",
                CanPostAccrualForState(selected, isDetailLoading, isPostingAccrual) ? WorkspaceTone.Success : WorkspaceTone.Warning),
            Facts =
            [
                new("Post accrual", BuildPostAccrualReadiness(selected, isDetailLoading, isPostingAccrual)),
                new("Target", selected?.FacilityName ?? "Loan table"),
                new("Result", string.IsNullOrWhiteSpace(accrualResultText) ? "No accrual submitted this session" : accrualResultText)
            ]
        };

    private static string BuildPostAccrualReadiness(
        LoanSummaryDto? selected,
        bool isDetailLoading,
        bool isPostingAccrual)
    {
        if (selected is null)
        {
            return "Select loan";
        }

        if (isPostingAccrual)
        {
            return "Posting";
        }

        return isDetailLoading ? "Detail loading" : "Ready";
    }

    private static string ToneForLoanStatus(LoanStatus status)
        => status switch
        {
            LoanStatus.Active or LoanStatus.Approved => WorkspaceTone.Success,
            LoanStatus.Suspended or LoanStatus.Matured or LoanStatus.Workout => WorkspaceTone.Warning,
            LoanStatus.Defaulted or LoanStatus.NonPerforming => WorkspaceTone.Danger,
            LoanStatus.Closed => WorkspaceTone.Neutral,
            _ => WorkspaceTone.Info
        };
}
