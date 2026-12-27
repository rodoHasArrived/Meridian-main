using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>What the panel of kept studies tells its view model, whichever kind of study it lists.</summary>
public interface IKeptHoldingsStudies
{
    /// <summary>Lists what is kept, each time the panel comes on screen; others can keep and delete too.</summary>
    void OnShown();
}

/// <summary>A kept study on screen, as it was or against today.</summary>
public sealed record OpenedHoldingsStudy(string RecordId, string Title, string Detail, HoldingsStudyDisplay Result)
{
    public bool HasDetail => Detail.Length > 0;
}

/// <summary>
/// Keeps the result on screen and lists the ones kept for this account. Each can be opened as it was,
/// compared with today's holdings, asked again or deleted. One action runs at a time, so none can hide
/// how a keep or a delete ended.
/// </summary>
public sealed class KeptHoldingsStudiesViewModel<TRequest, TResult> : BindableBase, IKeptHoldingsStudies
    where TRequest : class where TResult : class
{
    private readonly ApiClientService _api;
    private readonly HoldingsStudyClient<TRequest, TResult> _client;
    private readonly string _idPrefix;
    private CancellationTokenSource _action = new();
    private string? _fundAccountId;
    private TRequest? _keepable;
    private IReadOnlyList<KeptHoldingsStudyRow<TRequest>> _rows = [];
    private object? _selected;
    private KeptHoldingsStudyRow<TRequest>? _doomed;
    private OpenedHoldingsStudy? _opened;
    private string _name = string.Empty;
    private string _note = string.Empty;
    private string _listNote = string.Empty;
    private string _listError = string.Empty;
    private string _error = string.Empty;
    private string _busyText = string.Empty;
    private bool _isListed;
    private bool _isShown;
    private bool _isRetired;

    public KeptHoldingsStudiesViewModel(ApiClientService api, HoldingsStudyClient<TRequest, TResult> client, Action<TRequest> reuse)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentNullException.ThrowIfNull(reuse);
        var noun = client.Noun;
        Title = $"Kept {noun}s";
        KeepText = $"Keep this {noun}";
        KeepHelp = $"Prices are read again when you keep it, so the kept figures can differ slightly from those above. {client.KeptWithIt} It cannot be changed later, only deleted.";
        _idPrefix = $"Kept{char.ToUpperInvariant(noun[0])}{noun[1..]}";
        LoadCommand = new AsyncRelayCommand(LoadAsync, () => !_isRetired);
        KeepCommand = new AsyncRelayCommand(KeepAsync, () => CanAct && Keepable is not null && !string.IsNullOrWhiteSpace(Name));
        OpenCommand = new AsyncRelayCommand(() => ShowAsync("Opening…", _client.OpenAsync), HasSelection);
        CompareCommand = new AsyncRelayCommand(() => ShowAsync("Comparing with today…", _client.CompareAsync), HasSelection);
        ReuseCommand = new RelayCommand(() => reuse(Row!.Request), HasSelection);
        AskDeleteCommand = new RelayCommand(() => Doomed = Row, HasSelection);
        CancelDeleteCommand = new RelayCommand(() => Doomed = null);
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => CanAct && Doomed is not null);
    }

    public string Title { get; }
    public string KeepText { get; }
    public string KeepHelp { get; }
    public string GridId => $"{_idPrefix}sGrid";
    public string EmptyId => $"{GridId}EmptyState";

    public IAsyncRelayCommand LoadCommand { get; }
    public IAsyncRelayCommand KeepCommand { get; }
    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand CompareCommand { get; }
    public ICommand ReuseCommand { get; }
    public ICommand AskDeleteCommand { get; }
    public ICommand CancelDeleteCommand { get; }
    public IAsyncRelayCommand DeleteCommand { get; }

    /// <summary>The account whose studies are listed, or null for the whole book.</summary>
    public string? FundAccountId
    {
        get => _fundAccountId;
        set
        {
            if (SetProperty(ref _fundAccountId, value))
                Reset();
        }
    }

    /// <summary>What produced the result on screen, or null when there is none to keep.</summary>
    public TRequest? Keepable
    {
        get => _keepable;
        set
        {
            if (!SetProperty(ref _keepable, value))
                return;
            RaisePropertyChanged(nameof(CanKeep));
            UpdateCommands();
        }
    }

    public bool CanKeep => Keepable is not null;

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
                UpdateCommands();
        }
    }

    public string Note { get => _note; set => SetProperty(ref _note, value ?? string.Empty); }

    /// <summary>The selected row; the grid sets it.</summary>
    public object? Selected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value))
                return;
            // A question about another row must not be answered for this one.
            Doomed = null;
            UpdateCommands();
        }
    }

    public WorkstationTableModel Table => new WorkstationTableModel<KeptHoldingsStudyRow<TRequest>>(
        _rows,
        [
            new("Name", nameof(KeptHoldingsStudyRow<TRequest>.Name), 200),
            new("Kept", nameof(KeptHoldingsStudyRow<TRequest>.Kept), 240),
            new("Assumptions", nameof(KeptHoldingsStudyRow<TRequest>.Assumptions), 330),
            new(_client.ChangeLabel, nameof(KeptHoldingsStudyRow<TRequest>.Change), 210),
            new("Why it was kept", nameof(KeptHoldingsStudyRow<TRequest>.Note), 240)
        ],
        Title, "None kept yet", _client.EmptyText);

    /// <summary>False until the list was read, so an unread list is never shown as an empty one.</summary>
    public bool IsListed { get => _isListed; private set => SetProperty(ref _isListed, value); }

    public string ListNote
    {
        get => _listNote;
        private set
        {
            if (SetProperty(ref _listNote, value))
                RaisePropertyChanged(nameof(HasListNote));
        }
    }

    public bool HasListNote => ListNote.Length > 0;

    public string ListError
    {
        get => _listError;
        private set
        {
            if (SetProperty(ref _listError, value))
                RaisePropertyChanged(nameof(HasListError));
        }
    }

    public bool HasListError => ListError.Length > 0;

    /// <summary>Why the last action did not work.</summary>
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

    /// <summary>What is running; empty when nothing is.</summary>
    public string BusyText
    {
        get => _busyText;
        private set
        {
            if (!SetProperty(ref _busyText, value))
                return;
            RaisePropertyChanged(nameof(IsBusy));
            UpdateCommands();
        }
    }

    public bool IsBusy => BusyText.Length > 0;

    public OpenedHoldingsStudy? Opened
    {
        get => _opened;
        private set
        {
            if (SetProperty(ref _opened, value))
                RaisePropertyChanged(nameof(HasOpened));
        }
    }

    public bool HasOpened => Opened is not null;

    public bool IsAskingToDelete => Doomed is not null;

    public string DeleteQuestion => Doomed is null ? string.Empty
        : $"Delete {Doomed.Name}? It is deleted for everyone who can view this portfolio, with everything kept in it. This cannot be undone. Your actual holdings are not affected.";

    private KeptHoldingsStudyRow<TRequest>? Doomed
    {
        get => _doomed;
        set
        {
            if (ReferenceEquals(_doomed, value))
                return;
            _doomed = value;
            RaisePropertyChanged(nameof(IsAskingToDelete));
            RaisePropertyChanged(nameof(DeleteQuestion));
            UpdateCommands();
        }
    }

    private KeptHoldingsStudyRow<TRequest>? Row => Selected as KeptHoldingsStudyRow<TRequest>;

    private bool CanAct => !_isRetired && !IsBusy;

    public void OnShown()
    {
        if (_isRetired)
            return;
        _isShown = true;
        LoadCommand.Execute(null);
    }

    /// <summary>Forgets everything on screen, and lists again when the panel is in use. Records of one account must not stay under another.</summary>
    public void Reset()
    {
        _action.Cancel();
        _action.Dispose();
        _action = new CancellationTokenSource();
        LoadCommand.Cancel();
        SetRows([]);
        IsListed = false;
        (Opened, Doomed) = (null, null);
        (ListNote, ListError, Error, BusyText) = (string.Empty, string.Empty, string.Empty, string.Empty);
        (Name, Note) = (string.Empty, string.Empty);
        if (_isShown && !_isRetired)
            LoadCommand.Execute(null);
    }

    /// <summary>Clears everything and refuses further actions, for sign-out.</summary>
    public void Retire()
    {
        _isRetired = true;
        Reset();
        Keepable = null;
        UpdateCommands();
    }

    private bool HasSelection() => CanAct && Row is not null;

    private void UpdateCommands()
    {
        foreach (var command in new IRelayCommand[] { LoadCommand, KeepCommand, OpenCommand, CompareCommand, (IRelayCommand)ReuseCommand, (IRelayCommand)AskDeleteCommand, DeleteCommand })
            command.NotifyCanExecuteChanged();
    }

    private void SetRows(IReadOnlyList<KeptHoldingsStudyRow<TRequest>> rows)
    {
        var selected = Row?.RecordId;
        _rows = rows;
        RaisePropertyChanged(nameof(Table));
        Selected = rows.FirstOrDefault(row => row.RecordId == selected);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var service = _api.Configuration.BaseUrl;
        ListError = string.Empty;
        try
        {
            var reply = await _client.ListAsync(FundAccountId, ct);
            if (ct.IsCancellationRequested || _isRetired || service != _api.Configuration.BaseUrl)
                return;
            ListError = reply.Error;
            if (reply.Value is not { } list)
                return;
            SetRows(list.Rows);
            ListNote = list.Note;
            IsListed = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private Task KeepAsync() => ActAsync("Keeping…", async ct =>
    {
        var note = string.IsNullOrWhiteSpace(Note) ? null : Note.Trim();
        var reply = await _client.KeepAsync(Keepable!, Name.Trim(), note, FundAccountId, ct);
        return () =>
        {
            Show(reply);
            if (reply.Value is not null)
                (Name, Note) = (string.Empty, string.Empty);
            // Also after a failure: an answer that was lost does not mean nothing was kept.
            LoadCommand.Execute(null);
        };
    });

    private Task ShowAsync(string busy, Func<string, string?, CancellationToken, Task<HoldingsStudyReply<KeptHoldingsStudyView>>> read) => Row is not { } row ? Task.CompletedTask
        : ActAsync(busy, async ct =>
        {
            var reply = await read(row.RecordId, FundAccountId, ct);
            return () => Show(reply);
        });

    private Task DeleteAsync() => Doomed is not { } doomed ? Task.CompletedTask : ActAsync("Deleting…", async ct =>
    {
        // Answered. Left up, its Cancel would look as if it could still stop this.
        Doomed = null;
        var error = await _client.DeleteAsync(doomed.RecordId, FundAccountId, ct);
        return () =>
        {
            Error = error;
            if (error.Length == 0 && Opened?.RecordId == doomed.RecordId)
                Opened = null;
            LoadCommand.Execute(null);
        };
    });

    private void Show(HoldingsStudyReply<KeptHoldingsStudyView> reply)
    {
        Opened = reply.Value is { } view ? new OpenedHoldingsStudy(view.RecordId, view.Title, view.Detail, new HoldingsStudyDisplay(view.Result, _idPrefix)) : null;
        Error = reply.Error;
    }

    /// <summary>Runs one action. What it returns is applied only when the account, service and operator are still the same.</summary>
    private async Task ActAsync(string busy, Func<CancellationToken, Task<Action>> act)
    {
        if (!CanAct)
            return;
        var (action, service) = (_action, _api.Configuration.BaseUrl);
        var ct = action.Token;
        (BusyText, Error) = (busy, string.Empty);
        try
        {
            var apply = await act(ct);
            if (!ReferenceEquals(action, _action) || service != _api.Configuration.BaseUrl)
                return;
            BusyText = string.Empty;
            apply();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(action, _action))
                BusyText = string.Empty;
        }
    }
}
