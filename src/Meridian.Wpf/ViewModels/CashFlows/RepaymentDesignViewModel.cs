using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows.Arrangements;

namespace Meridian.Wpf.ViewModels.CashFlows;

public interface IRepaymentDesignFiles
{
    Task<string?> OpenAsync(CancellationToken ct);
    Task<bool> SaveAsync(string filename, string content, CancellationToken ct);
}

/// <summary>Keep the exact typed text through every edit. The shared service owns dates, units and arithmetic.</summary>
public sealed partial class RepaymentCashEditor(RepaymentDesignCash cash) : BindableBase
{
    [ObservableProperty] private string _paymentDate = cash.PaymentDate;
    [ObservableProperty] private string _available = cash.Available;
    [ObservableProperty] private string _downsideAvailable = cash.DownsideAvailable;
}

public sealed partial class RepaymentDraftEditor : BindableBase
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _forecastSource = "";
    [ObservableProperty] private string _forecastRevision = "";
    [ObservableProperty] private string _forecastAsOf = "";
    [ObservableProperty] private string _currency = "";
    [ObservableProperty] private string _startDate = "";
    [ObservableProperty] private string _maturityDate = "";
    [ObservableProperty] private string _paymentMonths = "";
    [ObservableProperty] private string _principal = "";
    [ObservableProperty] private string _annualRatePercent = "";
    [ObservableProperty] private string _feePerPayment = "";
    [ObservableProperty] private string _targetCoverage = "";

    public ObservableCollection<RepaymentCashEditor> Forecast { get; } = [];

    public RepaymentDraftEditor(RepaymentDesignDraft? draft = null)
    {
        if (draft is null)
        {
            Add();
            Add();
            return;
        }

        Name = draft.Name;
        ForecastSource = draft.ForecastSource;
        ForecastRevision = draft.ForecastRevision;
        ForecastAsOf = draft.ForecastAsOf;
        Currency = draft.Currency;
        StartDate = draft.StartDate;
        MaturityDate = draft.MaturityDate;
        PaymentMonths = draft.PaymentMonths;
        Principal = draft.Principal;
        AnnualRatePercent = draft.AnnualRatePercent;
        FeePerPayment = draft.FeePerPayment;
        TargetCoverage = draft.TargetCoverage;
        foreach (var cash in draft.Forecast)
            Append(cash);
    }

    public RepaymentDesignDraft Snapshot() => new(Name, ForecastSource, ForecastRevision, ForecastAsOf, Currency,
        StartDate, MaturityDate, PaymentMonths, Principal, AnnualRatePercent, FeePerPayment, TargetCoverage,
        Forecast.Select(row => new RepaymentDesignCash(row.PaymentDate, row.Available, row.DownsideAvailable)).ToArray());

    private bool CanAdd() => Forecast.Count < 60;

    private bool CanRemove() => Forecast.Count > 2;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add()
    {
        if (CanAdd())
            Append(new("", "", ""));
    }

    private void Append(RepaymentDesignCash cash)
    {
        var editor = new RepaymentCashEditor(cash);
        editor.PropertyChanged += (_, _) => RaisePropertyChanged(nameof(Forecast));
        Forecast.Add(editor);
        RowsChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove(RepaymentCashEditor row)
    {
        if (CanRemove() && Forecast.Remove(row))
            RowsChanged();
    }

    private void RowsChanged()
    {
        AddCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        RaisePropertyChanged(nameof(Forecast));
    }
}

/// <summary>Standalone hypothetical analysis. The selected facility and servicing state never enter the request.</summary>
public sealed partial class RepaymentDesignViewModel : BindableBase
{
    private readonly Func<RepaymentDesignRequest, CancellationToken, Task<ApiResponse<RepaymentDesignResponse>>> _post;
    private readonly IRepaymentDesignFiles _files;
    private long _revision;
    private RepaymentDraftEditor _editor = new();
    private RepaymentDesignResponse? _result;
    [ObservableProperty] private string _status = "Enter a forecast or reopen a verified packet.";
    [ObservableProperty] private bool _isIdle = true;

    public RepaymentDesignViewModel(Func<RepaymentDesignRequest, CancellationToken, Task<ApiResponse<RepaymentDesignResponse>>> post,
        IRepaymentDesignFiles files)
    {
        _post = post;
        _files = files;
        Editor.PropertyChanged += Edited;
    }

    public RepaymentDraftEditor Editor => _editor;
    public RepaymentDesignResponse? Result
    {
        get => _result;
        private set
        {
            if (SetProperty(ref _result, value))
                SaveCommand.NotifyCanExecuteChanged();
        }
    }

    private void Edited(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        _revision++;
        Result = null;
        Status = "Inputs changed. Calculate again to see current payments.";
    }

    private bool HasResult() => Result is not null;

    [RelayCommand(CanExecute = nameof(HasResult))]
    private async Task SaveAsync(string kind, CancellationToken ct)
    {
        if (!IsIdle || Result is not { } result)
            return;
        var revision = _revision;
        IsIdle = false;
        try
        {
            var definition = kind == "definition";
            var saved = await _files.SaveAsync(definition ? "arrangement.json" : "repayment-packet.json",
                definition ? result.DefinitionJson! : result.Packet!, ct);
            if (saved && revision == _revision)
                Status = definition ? "Saved arrangement terms only." : "Saved the forecast and calculation packet.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (revision == _revision)
                Status = "Could not save. Choose a writable location and try again.";
        }
        finally { IsIdle = true; }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAsync(string kind, CancellationToken ct)
    {
        if (!IsIdle)
            return;
        var revision = _revision;
        IsIdle = false;
        try
        {
            var reopen = kind == "reopen";
            var packet = reopen ? await _files.OpenAsync(ct) : null;
            if (revision != _revision || (reopen && packet is null))
                return;
            Result = null;
            Status = reopen ? "Checking retained calculation…" : "Calculating obligations…";
            var request = reopen ? new RepaymentDesignRequest(Packet: packet) : new RepaymentDesignRequest(Editor.Snapshot());
            var response = await _post(request, ct);
            ct.ThrowIfCancellationRequested();
            if (revision != _revision)
                return;
            if (!response.Success || response.Data is not { } result)
            {
                Status = response.ErrorMessage ?? "The design service is unavailable. Try again.";
                return;
            }
            if (result is not
                {
                    Draft: { } draft, Packet.Length: > 0, DefinitionJson.Length: > 0,
                    Fingerprint.Length: > 0, Periods.Count: >= 2, Errors.Count: 0, TotalPayments: not null, InterestDelta: not null
                })
            {
                Status = result.Errors is { Count: > 0 } ? string.Join(Environment.NewLine, result.Errors) : "Incomplete service response.";
                return;
            }
            if (reopen)
            {
                Editor.PropertyChanged -= Edited;
                _editor = new(draft);
                Editor.PropertyChanged += Edited;
                RaisePropertyChanged(nameof(Editor));
            }
            Result = result;
            Status = reopen ? "Verified and reopened. Editing creates a new scenario." : "Calculated. Save a packet to retain this scenario.";
        }
        catch (OperationCanceledException)
        {
            if (revision == _revision)
                Status = "Request cancelled or timed out.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException
            or System.Text.DecoderFallbackException or System.Text.Json.JsonException)
        {
            if (revision == _revision)
                Status = "Could not read the packet or response. Check the UTF-8 file and service connection.";
        }
        finally { IsIdle = true; }
    }
}
