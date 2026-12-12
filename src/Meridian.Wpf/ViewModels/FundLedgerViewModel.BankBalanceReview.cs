using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Wpf.ViewModels;

public sealed partial class FundLedgerViewModel
{
    private BankAccountSnapshot? _selectedBankReviewAccount;
    private BankBalanceReviewDto? _balanceReview;
    private string _bankBalanceReviewStatus = string.Empty;
    private IAsyncRelayCommand? _reviewBankBalanceCommand;
    private readonly Meridian.Ui.Services.ApiClientService? _bankBalanceApiClient;

    public BankAccountSnapshot? SelectedBankReviewAccount
    {
        get => _selectedBankReviewAccount;
        set
        {
            if (!SetProperty(ref _selectedBankReviewAccount, value))
                return;

            _reviewBankBalanceCommand?.Cancel();
            _reviewBankBalanceCommand?.NotifyCanExecuteChanged();
            BalanceReview = null;
            BankBalanceReviewStatus = string.Empty;
        }
    }

    public BankBalanceReviewDto? BalanceReview
    {
        get => _balanceReview;
        private set => SetProperty(ref _balanceReview, value);
    }

    public string BankBalanceReviewStatus
    {
        get => _bankBalanceReviewStatus;
        private set => SetProperty(ref _bankBalanceReviewStatus, value);
    }

    public IAsyncRelayCommand ReviewBankBalanceCommand => _reviewBankBalanceCommand ??=
        new AsyncRelayCommand(ReviewBankBalanceAsync, () => SelectedBankReviewAccount is not null && _bankBalanceApiClient is not null);

    private async Task ReviewBankBalanceAsync(CancellationToken ct)
    {
        var selection = SelectedBankReviewAccount;
        if (selection is null || !BankSnapshots.Contains(selection) || _bankBalanceApiClient is null)
            return;

        BalanceReview = null;
        BankBalanceReviewStatus = "Loading bank balance evidence…";
        try
        {
            var route = UiApiRoutes.WithParam(UiApiRoutes.FundAccountBankBalanceReview, "accountId", selection.AccountId.ToString("D"));
            var response = await _bankBalanceApiClient.GetWithResponseAsync<BankBalanceReviewDto>(route, ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(selection, SelectedBankReviewAccount))
            {
                BalanceReview = response.Success ? response.Data : null;
                BankBalanceReviewStatus = !response.Success
                    ? "Bank balance evidence could not be loaded. Check account access and try again."
                    : BalanceReview is null ? "Choose a bank account to review balance evidence." : string.Empty;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(selection, SelectedBankReviewAccount))
                BankBalanceReviewStatus = "Bank balance evidence could not be loaded. Try the review again.";
        }
    }
}
