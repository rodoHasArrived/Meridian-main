using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>Account-specific editor. All valuation, reconciliation and approval logic stays on the host.</summary>
public sealed partial class DecisionStudyPanelViewModel : BindableBase
{
    private readonly Guid _account;
    private readonly ApiClientService _client;
    private readonly ApiEndpointConfiguration _endpoint;
    private JsonObject? _review;
    private int _revision;

    public DecisionStudyPanelViewModel(Guid account, ApiClientService client)
    {
        _account = account;
        _client = client;
        _endpoint = client.Configuration;
    }

    public string[] StudyNames { get; } =
    [
        "Portfolio reconstruction", "Short financing", "Strategy withdrawal",
        "Data certainty", "Loan amendment", "Institutional dependency",
        "Capital competition", "Collateral sensitivity and dispute", "Cash and PIK alternatives",
        "Redemption costs", "Open economic receipt"
    ];

    // Nulls force the operator to supply assumptions rather than silently trading example values.
    private static readonly string[] Templates =
    [
        "{}",
        """{"short":{"symbol":"","target":null,"days":null,"basis":360,"dividendPerShare":null,"incrementalExitCost":null,"assumedAnnualRate":null}}""",
        """{"withdrawal":{"runId":"","priceChange":null,"marginFraction":null,"annualShortRate":null,"days":null,"exitCost":null}}""",
        """{"questions":[{"id":"","probabilityA":null,"actNetA":null,"holdNetA":null,"actNetB":null,"holdNetB":null,"resolutionCost":null,"delayCost":null}]}""",
        """{"amendment":{"id":"","cashFloor":null,"offeredUpfrontFee":null,"steps":[{"end":"YYYY-MM-DD","existingCash":null,"proposedCash":null,"otherNetCash":null,"discountFactor":null}]}}""",
        """{"dependency":{"annualBackupPrice":null,"costPerUnfundedUnit":null,"assumedSettledCash":null,"states":[{"id":"","probability":null,"due":null,"accessibleFraction":null,"backupFunds":null,"otherLoss":null,"otherLossWithBackup":null}]}}""",
        """{"economics":{"assumedSettledCash":null,"capital":{"incumbentCash":null,"incumbentMargin":null,"incumbentProfit":null,"incumbentCost":null,"candidateCash":null,"candidateMargin":null,"candidateProfit":null,"candidateCost":null,"borrowLimit":null,"annualRate":null,"marginBudget":null,"days":null}}}""",
        """{"economics":{"assumedSettledCash":null,"collateral":{"symbol":"","alternatePrice":null,"threshold":null,"minimumTransfer":null,"rounding":null,"posted":null,"reserve":null,"annualRate":null,"days":null,"borrowLimit":null,"undisputed":null,"handlingFee":null,"disputeAuthority":""}}}""",
        """{"economics":{"assumedSettledCash":null,"credit":{"principal":null,"quarterlyCoupon":null,"cashFraction":null,"cashFloor":null,"firstNetFlow":null,"secondNetFlow":null,"offeredFee":null}}}""",
        """{"economics":{"assumedSettledCash":null,"redemption":{"request":null,"saleCost":null,"financingCost":null,"borrowLimit":null,"departingShare":null,"firstCohortWeight":null,"saleAuthority":"","facilityAuthority":""}}}""",
        """{"receiptId":""}"""
    ];

    private static readonly JsonSerializerOptions Display = new() { WriteIndented = true };

    [ObservableProperty] private int _studyIndex;
    [ObservableProperty] private string _assumptions = "{}";
    [ObservableProperty] private string _summary = "Select a study and evaluate a linked brokerage account.";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private string _reviewText = "";
    [ObservableProperty] private bool _armed;
    [ObservableProperty] private bool _busy;

    public bool HasReview => _review is not null;
    public bool CanEdit => !Busy;

    partial void OnStudyIndexChanged(int value)
    {
        if (value >= 0 && value < Templates.Length)
            Assumptions = JsonNode.Parse(Templates[value])!.ToJsonString(Display);
    }

    partial void OnAssumptionsChanged(string value) => Reset();
    partial void OnArmedChanged(bool value) => ConfirmCommand.NotifyCanExecuteChanged();
    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEdit));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    internal void Reset()
    {
        _revision++;
        _review = null;
        Armed = false;
        Details = ReviewText = Summary = "";
        OnPropertyChanged(nameof(HasReview));
        ConfirmCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private Task RefreshAsync() => PreviewAsync(true);

    [RelayCommand]
    private Task EvaluateAsync() => PreviewAsync(false);

    private async Task PreviewAsync(bool refresh)
    {
        if (Busy)
            return;
        Reset();
        var revision = _revision;
        Busy = true;
        try
        {
            if (_endpoint != _client.Configuration)
            {
                Summary = "The host changed. Select the account again.";
                return;
            }
            var assumptions = JsonSerializer.Deserialize<JsonElement>(Assumptions);
            if (assumptions.ValueKind == JsonValueKind.Object && assumptions.TryGetProperty("receiptId", out _))
                refresh = false;
            var response = await _client.PostWithResponseAsync<JsonObject>(UiApiRoutes.WorkstationDecisionStudy,
                new { fundAccountId = _account, assumptions, refresh });
            if (revision != _revision || _endpoint != _client.Configuration)
                return;
            if (!response.Success || response.Data?["portfolio"] is not JsonObject portfolio)
            {
                Summary = response.ErrorMessage ?? "Check the account link, reconciliation and study inputs.";
                return;
            }
            if (!Guid.TryParse(portfolio["scope"]?["scopeId"]?.ToString(), out var account) || account != _account)
            {
                Summary = "The returned account does not match this selection.";
                return;
            }

            var scope = portfolio["scope"]!;
            var source = portfolio["reconciled"]!.GetValue<bool>() ? "Reconciled" : "Read-only observation";
            Summary = $"{portfolio["provider"]} · {source} · {scope["currency"]}\n" +
                $"Cash {portfolio["cash"]} · Equity {portfolio["equity"]}\n" +
                $"Gross {portfolio["grossExposure"]} · Net {portfolio["netExposure"]}\nValid through {scope["validThrough"]}";
            if (portfolio["result"]?["short"] is JsonObject carry)
                Summary += $"\nRemaining net {carry["remainingNet"]} · {portfolio["rateSource"]} {portfolio["annualRate"]}";
            if (portfolio["usableCash"] is { } liquid)
                Summary += $"\nUsable cash {liquid} · {portfolio["liquiditySource"]}";
            Details = portfolio.ToJsonString(Display);
            if (portfolio["economics"] is JsonObject economics)
            {
                var label = response.Data["historical"]?.GetValue<bool>() == true ? "Historical" : "Saved";
                Summary += $"\n{label} receipt {response.Data["receiptId"]} · {economics["model"]}" +
                    "\nHypothetical USD results. Operator terms and permissions are unverified.";
                return;
            }
            if (response.Data["review"] is JsonObject review)
            {
                ReviewText = $"{review["environment"]} · Buy {review["quantity"]} {review["symbol"]} at market " +
                    $"to cover the full short in {_account}. Final price may differ. Order controls apply.";
                _review = review;
                OnPropertyChanged(nameof(HasReview));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            if (revision == _revision)
                Summary = "Check JSON assumptions and the authenticated broker connection.";
        }
        finally { Busy = false; }
    }

    private bool CanConfirm() => !Busy && Armed && HasReview;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        if (!CanConfirm() || _review is not { } review)
            return;
        Reset();
        var revision = _revision;
        if (_endpoint != _client.Configuration || !DateTimeOffset.TryParse(review["expires"]?.ToString(),
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) || expires <= DateTimeOffset.UtcNow)
        {
            Summary = "The review expired or the host changed. Refresh and review again.";
            return;
        }
        Busy = true;
        try
        {
            var response = await _client.PostWithResponseAsync<JsonObject>(UiApiRoutes.WorkstationDecisionStudyConfirm,
                new
                {
                    fundAccountId = _account,
                    reviewId = review["id"]!.ToString(),
                    evidenceVersion = review["evidenceVersion"]!.ToString(),
                    confirmMarketBuy = true
                });
            if (revision == _revision)
                Summary = response.Success && response.Data is { } result
                    ? $"{result["status"]} · {result["message"]}"
                    : "Submission unverified. Check orders and approvals before retrying.";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            if (revision == _revision)
                Summary = "Check orders and approvals before retrying.";
        }
        finally { Busy = false; }
    }
}
