using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels.Settings;

/// <summary>
/// Desktop parity for the browser's connection accounts panel: the accounts one login reaches. Turning an
/// account off stops its sync only. Each save sends the list it replaces, so a list changed elsewhere
/// refuses it.
/// </summary>
public sealed class ConnectionAccountsEditorViewModel : BindableBase
{
    private readonly IWorkstationProviderOwnershipApiClient _client;
    private readonly Func<CancellationToken, Task>? _savedChanged;
    // The connection picker keeps the rows it loaded, so a saved list is remembered until it loads again.
    private readonly Dictionary<string, ProviderConnectionAccountDto[]> _saved = new(StringComparer.OrdinalIgnoreCase);
    private ProviderConnectionDto? _connection;
    private ProviderConnectionAccountDto[] _baseline = [];
    private CancellationTokenSource? _operation;
    private string _newAccountId = string.Empty;
    private string _status = "Select an owned connection.";
    private bool _busy;

    /// <param name="client">The shared provider ownership client.</param>
    /// <param name="savedChanged">Called after a list is saved, for whatever on the page depends on it.</param>
    public ConnectionAccountsEditorViewModel(IWorkstationProviderOwnershipApiClient client, Func<CancellationToken, Task>? savedChanged = null)
    {
        _savedChanged = savedChanged;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        AddCommand = new RelayCommand(Add, () => !IsBusy && _connection is not null && !string.IsNullOrWhiteSpace(NewAccountId));
        RemoveCommand = new RelayCommand<ConnectionAccountRow>(Remove, row => !IsBusy && row is { IsOwn: false });
        SaveCommand = new AsyncRelayCommand(SaveAsync, () => !IsBusy && _connection is not null && Accounts.Any(row => row.Enabled) && !Draft().SequenceEqual(_baseline));
    }

    public ObservableCollection<ConnectionAccountRow> Accounts { get; } = new();
    public IRelayCommand AddCommand { get; }
    public IRelayCommand<ConnectionAccountRow> RemoveCommand { get; }
    public IAsyncRelayCommand SaveCommand { get; }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public bool HasConnection => _connection is not null;

    public string NewAccountId
    {
        get => _newAccountId;
        set { if (SetProperty(ref _newAccountId, value)) AddCommand.NotifyCanExecuteChanged(); }
    }

    public bool IsBusy
    {
        get => _busy;
        private set { if (SetProperty(ref _busy, value)) NotifyCommands(); }
    }

    /// <summary>Shows another connection's accounts. Unsaved edits belong to the previous one and are dropped.</summary>
    public void Show(ProviderConnectionDto? connection)
    {
        _operation?.Cancel();
        _operation = null;
        _connection = connection;
        NewAccountId = string.Empty;
        IsBusy = false;
        Load(connection is null ? [] : _saved.TryGetValue(connection.ConnectionId, out var saved) ? saved
            : connection.Accounts is { } listed ? [.. listed]
            : string.IsNullOrWhiteSpace(connection.ExternalAccountId) ? [] : [new(connection.ExternalAccountId)]);
        RaisePropertyChanged(nameof(HasConnection));
        StatusText = connection is null ? "Select an owned connection." : "Turning an account off stops its sync only; it does not stop orders.";
    }

    /// <summary>Forgets saved lists once the connections have been read again.</summary>
    public void Forget() => _saved.Clear();

    private void Load(ProviderConnectionAccountDto[] accounts)
    {
        _baseline = accounts;
        Accounts.Clear();
        foreach (var account in accounts)
            Accounts.Add(Row(account));
        NotifyCommands();
    }

    private ConnectionAccountRow Row(ProviderConnectionAccountDto account)
        => new(account, string.Equals(account.ExternalAccountId, _connection?.ExternalAccountId, StringComparison.Ordinal), SaveCommand.NotifyCanExecuteChanged);

    private ProviderConnectionAccountDto[] Draft() => Accounts.Select(row => row.ToDto()).ToArray();

    private void Add()
    {
        var id = NewAccountId.Trim();
        if (Accounts.Any(row => string.Equals(row.ExternalAccountId, id, StringComparison.Ordinal)))
        { StatusText = $"Account {id} is already listed."; return; }
        Accounts.Add(Row(new ProviderConnectionAccountDto(id)));
        NewAccountId = string.Empty;
        StatusText = "Save to keep the change.";
        NotifyCommands();
    }

    private void Remove(ConnectionAccountRow? row)
    {
        if (row is not { IsOwn: false } || !Accounts.Remove(row))
            return;
        StatusText = "Save to keep the change.";
        NotifyCommands();
    }

    private async Task SaveAsync()
    {
        if (_connection is not { } connection)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsBusy = true;
        StatusText = "Saving accounts…";
        try
        {
            var response = await _client.SetAccountsAsync(connection.ConnectionId,
                new SetProviderConnectionAccountsRequest(Draft(), _baseline), operation.Token).ConfigureAwait(true);
            if (response.Success && response.Data?.Accounts is { } answered
                && string.Equals(response.Data.ConnectionId, connection.ConnectionId, StringComparison.OrdinalIgnoreCase))
            {
                ProviderConnectionAccountDto[] retained = [.. answered];
                _saved[connection.ConnectionId] = retained;
                if (_operation != operation)
                    return;
                Load(retained);
                StatusText = $"Saved. {retained.Count(account => account.Enabled)} of {retained.Length} account(s) can sync. Bindings and order routing did not change.";
                if (_savedChanged is not null)
                    await _savedChanged(operation.Token).ConfigureAwait(true);
            }
            else if (_operation == operation)
            {
                StatusText = response.StatusCode switch
                {
                    403 => "The accounts were not saved: this needs credential, provider and configuration permissions and a tenant-scoped session.",
                    409 => "The accounts were not saved: the retained list changed or cannot be edited. Load owned connections again.",
                    _ => $"The accounts were not saved: {response.ErrorMessage ?? "no response"}."
                };
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (_operation == operation) StatusText = $"The accounts were not saved: {ex.Message}"; }
        finally
        {
            if (_operation == operation)
            {
                _operation = null;
                IsBusy = false;
            }
        }
    }

    private void NotifyCommands()
    {
        AddCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>One editable account. The connection's own account holds its credentials and cannot be removed.</summary>
public sealed class ConnectionAccountRow(ProviderConnectionAccountDto account, bool isOwn, Action changed) : BindableBase
{
    private string _displayName = account.DisplayName ?? string.Empty;
    private bool _enabled = account.Enabled;

    public string ExternalAccountId { get; } = account.ExternalAccountId;
    public bool IsOwn { get; } = isOwn;
    public string AccountLabel => IsOwn ? $"{ExternalAccountId} (connection's own account)" : ExternalAccountId;
    public string DisplayName { get => _displayName; set { if (SetProperty(ref _displayName, value)) changed(); } }
    public bool Enabled { get => _enabled; set { if (SetProperty(ref _enabled, value)) changed(); } }

    public ProviderConnectionAccountDto ToDto()
        => new(ExternalAccountId, string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(), Enabled);
}
