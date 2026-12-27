using CommunityToolkit.Mvvm.Input;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Runs one kind of holdings study from inputs the operator types, and keeps results. The host
/// calculates; nothing is ordered, and a result is saved only when kept. Figures for one account,
/// service or operator are cleared before another's can be shown.
/// </summary>
public abstract class HoldingsStudyViewModel<TForm, TRequest, TResult> : BindableBase, IDisposable
    where TForm : class where TRequest : class where TResult : class
{
    private readonly ApiClientService _api;
    private readonly HoldingsStudyClient<TRequest, TResult> _client;
    private string? _fundAccountId;
    private TForm? _ranForm;
    private HoldingsStudyDisplay? _result;
    private IReadOnlyList<string> _problems = [];
    private string _error = string.Empty;
    private bool _isRetired;

    protected HoldingsStudyViewModel(ApiClientService api, HoldingsStudyClient<TRequest, TResult> client, TForm form, string? fundAccountId)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _client = client;
        _fundAccountId = fundAccountId;
        Form = form;
        Kept = new KeptHoldingsStudiesViewModel<TRequest, TResult>(api, client, Reuse) { FundAccountId = fundAccountId };
        RunCommand = new AsyncRelayCommand(RunAsync, () => !_isRetired);
        RunCommand.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                RaisePropertyChanged(nameof(RunButtonText));
        };
        _api.ServiceUrlChanged += OnServiceUrlChanged;
    }

    public IAsyncRelayCommand RunCommand { get; }

    /// <summary>Results kept earlier for this account.</summary>
    public KeptHoldingsStudiesViewModel<TRequest, TResult> Kept { get; }

    /// <summary>The account to study, or null for the whole book. Changing it cancels a read and clears the figures.</summary>
    public string? FundAccountId
    {
        get => _fundAccountId;
        set
        {
            if (!SetProperty(ref _fundAccountId, value))
                return;
            Clear();
            Kept.FundAccountId = value;
            RaisePropertyChanged(nameof(ScopeText));
        }
    }

    public string ScopeText => string.IsNullOrWhiteSpace(FundAccountId)
        ? "Uses every position you can read."
        : "Uses the account selected in the operating context.";

    public string RunButtonText => RunCommand.IsRunning ? RunningText : RunText;

    public IReadOnlyList<string> Problems
    {
        get => _problems;
        private set
        {
            if (SetProperty(ref _problems, value))
                RaisePropertyChanged(nameof(HasProblems));
        }
    }

    public bool HasProblems => Problems.Count > 0;

    /// <summary>Why the study did not run; never shown beside figures.</summary>
    public string Error
    {
        get => _error;
        private set
        {
            if (SetProperty(ref _error, value))
                RaisePropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => Error.Length > 0;

    public HoldingsStudyDisplay? Result
    {
        get => _result;
        private set
        {
            if (!SetProperty(ref _result, value))
                return;
            RaisePropertyChanged(nameof(HasResult));
            RaisePropertyChanged(nameof(IsEdited));
        }
    }

    public bool HasResult => Result is not null;

    /// <summary>True when the inputs changed after the figures on screen were calculated.</summary>
    public bool IsEdited => Result is not null && !Equals(_ranForm, Form);

    protected TForm Form { get; private set; }

    /// <summary>Inputs behind the figures on screen; null when there are none.</summary>
    protected TForm? RanForm => Result is null ? null : _ranForm;

    protected abstract string RunText { get; }
    protected abstract string RunningText { get; }
    protected abstract string IdPrefix { get; }
    protected abstract HoldingsStudyParse<TRequest> Parse(TForm form);
    protected abstract TForm FormFor(TRequest request);
    protected abstract HoldingsStudyView Build(TResult result);

    /// <summary>The request to send when this result is kept, or null when it has no figure to keep.</summary>
    protected abstract TRequest? Keepable(TResult result);

    /// <summary>Lets a study read more from a result, or forget it when <paramref name="result"/> is null.</summary>
    protected virtual void OnResult(TResult? result)
    {
    }

    /// <summary>Lets a study bring its choices in step with the inputs, before the bindings read them.</summary>
    protected virtual void OnEdited(TForm form)
    {
    }

    /// <summary>Clears the figures and refuses further studies, for sign-out.</summary>
    public void Retire()
    {
        _isRetired = true;
        Clear();
        Kept.Retire();
        RunCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _api.ServiceUrlChanged -= OnServiceUrlChanged;
        Retire();
        GC.SuppressFinalize(this);
    }

    protected void Edit(TForm next)
    {
        if (Equals(Form, next))
            return;
        Form = next;
        OnEdited(next);
        // One choice can change several inputs, so every binding reads again.
        RaisePropertyChanged(string.Empty);
    }

    protected Task RunWithAsync(TForm form)
    {
        if (_isRetired)
            return Task.CompletedTask;
        Edit(form);
        return RunCommand.ExecuteAsync(null);
    }

    private void Reuse(TRequest request) => _ = RunWithAsync(FormFor(request));

    private void OnServiceUrlChanged(object? sender, EventArgs e)
    {
        void Reset()
        {
            Clear();
            Kept.Reset();
        }

        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
            dispatcher.InvokeAsync(Reset);
        else
            Reset();
    }

    private void Clear()
    {
        RunCommand.Cancel();
        Show(null, null);
        Problems = [];
        Error = string.Empty;
    }

    private void Show(TResult? result, TForm? form)
    {
        _ranForm = form;
        OnResult(result);
        Kept.Keepable = result is null ? null : Keepable(result);
        Result = result is null ? null : new HoldingsStudyDisplay(Build(result), IdPrefix);
        RaisePropertyChanged(nameof(IsEdited));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var (form, account, service) = (Form, FundAccountId, _api.Configuration.BaseUrl);
        Error = string.Empty;
        var parsed = Parse(form);
        Problems = parsed.Problems;
        if (parsed.Request is not { } request)
        {
            Show(null, null);
            return;
        }

        try
        {
            var reply = await _client.RunAsync(request, account, ct);
            if (ct.IsCancellationRequested || _isRetired || account != FundAccountId || service != _api.Configuration.BaseUrl)
                return;
            Show(reply.Value, form);
            Error = reply.Error;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
