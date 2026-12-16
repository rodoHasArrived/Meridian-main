using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Ui.Services.Services.Margin;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Desktop Margin Control Center: provider-reported margin beside Meridian's diagnostic shadow
/// estimate, the server's alerts, and end-of-day certification of an exact account snapshot.
/// <para>
/// All interpretation lives in the shared <see cref="MarginControlWorkspace"/> so the desktop and
/// its Linux tests read the same presentation; this view model only binds it. Whether a snapshot
/// may be certified is the server's published readiness, and the server re-checks it on submit, so
/// the disabled button is a convenience, not the control.
/// </para>
/// </summary>
public sealed class MarginControlViewModel : BindableBase, IDisposable
{
    private readonly MarginControlWorkspace? _workspace;
    private CancellationTokenSource _cts = new();
    private bool _isDisposed;
    private bool _hasLoaded;
    private bool _isBusy;
    private int _loadRevision;
    private string _statusText;
    private string _authorityNote = string.Empty;
    private string _nextAction = string.Empty;
    private string _certificationNote = string.Empty;
    private string _certificationMessage = string.Empty;
    private MarginAccountRow? _selectedAccount;

    public MarginControlViewModel(IWorkstationMarginControlApiClient? client = null)
    {
        _workspace = client is null ? null : new MarginControlWorkspace(client);
        _statusText = _workspace is null
            ? "The margin workstation client is not registered in this session, so no margin evidence can be shown."
            : "Margin evidence has not been loaded.";
        RefreshCommand = new AsyncRelayCommand(() => LoadAsync(_cts.Token), () => !IsBusy && _workspace is not null);
        CertifyCommand = new AsyncRelayCommand(CertifyAsync, () => CanCertifySelected);
    }

    public ObservableCollection<MarginAccountRow> Accounts { get; } = [];

    public ObservableCollection<MarginPositionRow> SelectedPositions { get; } = [];

    public ObservableCollection<MarginPrimeRow> Primes { get; } = [];

    public ObservableCollection<MarginAlertRow> Alerts { get; } = [];

    public IAsyncRelayCommand RefreshCommand { get; }

    public IAsyncRelayCommand CertifyCommand { get; }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommand.NotifyCanExecuteChanged();
                NotifyCertificationChanged();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string AuthorityNote
    {
        get => _authorityNote;
        private set => SetProperty(ref _authorityNote, value);
    }

    public string NextAction
    {
        get => _nextAction;
        private set => SetProperty(ref _nextAction, value);
    }

    public bool HasAlerts => Alerts.Count > 0;

    public bool HasAccounts => Accounts.Count > 0;

    public MarginAccountRow? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (!SetProperty(ref _selectedAccount, value))
                return;

            SelectedPositions.Clear();
            foreach (var position in value?.Positions ?? [])
                SelectedPositions.Add(position);
            CertificationMessage = string.Empty;
            RaisePropertyChanged(nameof(HasSelection));
            NotifyCertificationChanged();
        }
    }

    public bool HasSelection => SelectedAccount is not null;

    public string CertificationNote
    {
        get => _certificationNote;
        set
        {
            if (SetProperty(ref _certificationNote, value))
                NotifyCertificationChanged();
        }
    }

    public string CertificationMessage
    {
        get => _certificationMessage;
        private set => SetProperty(ref _certificationMessage, value);
    }

    /// <summary>True when the server published the selected snapshot as certifiable.</summary>
    public bool SelectedCanCertify => SelectedAccount?.CanCertify == true;

    public bool CanCertifySelected => !IsBusy && SelectedCanCertify && !string.IsNullOrWhiteSpace(CertificationNote);

    /// <summary>Why the certify action is unavailable, in the server's words where it gave them.</summary>
    public string CertifyDisabledReason => SelectedAccount is null
        ? "Select an account to review its certification readiness."
        : !SelectedAccount.CanCertify
            ? SelectedAccount.ReadinessReason
            : string.IsNullOrWhiteSpace(CertificationNote)
                ? "Enter a certification note describing the evidence you reviewed."
                : string.Empty;

    public void Activate()
    {
        if (_isDisposed || _hasLoaded || _workspace is null)
            return;

        _hasLoaded = true;
        _ = LoadAsync(_cts.Token);
    }

    /// <summary>Cancels in-flight work and lets a later <see cref="Activate"/> reload (the frame may restore this instance).</summary>
    public void Deactivate()
    {
        if (_isDisposed)
            return;

        var previous = _cts;
        _cts = new CancellationTokenSource();
        _hasLoaded = false;
        _loadRevision++;
        previous.Cancel();
        previous.Dispose();
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_workspace is null || _isDisposed)
            return;

        var revision = ++_loadRevision;
        IsBusy = true;
        try
        {
            await _workspace.LoadAsync(ct).ConfigureAwait(true);
            if (revision == _loadRevision)
                ApplyWorkspace();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (revision == _loadRevision)
                IsBusy = false;
        }
    }

    private async Task CertifyAsync()
    {
        if (_workspace is null || SelectedAccount is not { } account)
            return;

        var ct = _cts.Token;
        IsBusy = true;
        try
        {
            var attempt = await _workspace.CertifyAsync(account.Key, CertificationNote, ct).ConfigureAwait(true);
            if (attempt.Outcome == MarginCertificationOutcome.Certified)
                CertificationNote = string.Empty;
            ApplyWorkspace(account.Key);
            // Set after re-selection, which clears the message for a newly chosen account.
            CertificationMessage = attempt.Message;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyWorkspace(string? keepSelectedKey = null)
    {
        var selectedKey = keepSelectedKey ?? SelectedAccount?.Key;
        Replace(Accounts, _workspace!.Accounts);
        Replace(Primes, _workspace.Primes);
        Replace(Alerts, _workspace.Alerts);
        StatusText = _workspace.StatusMessage;
        AuthorityNote = _workspace.AuthorityNote;
        NextAction = _workspace.NextAction;
        SelectedAccount = Accounts.FirstOrDefault(row => row.Key == selectedKey) ?? Accounts.FirstOrDefault();
        RaisePropertyChanged(nameof(HasAlerts));
        RaisePropertyChanged(nameof(HasAccounts));
    }

    private void NotifyCertificationChanged()
    {
        RaisePropertyChanged(nameof(SelectedCanCertify));
        RaisePropertyChanged(nameof(CanCertifySelected));
        RaisePropertyChanged(nameof(CertifyDisabledReason));
        CertifyCommand?.NotifyCanExecuteChanged();
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source)
            target.Add(item);
    }
}
