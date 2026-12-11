using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Ui.Services;
using Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels.SecurityMaster;

/// <summary>Displays server-owned valuation and immutable evidence for one exact retained position.</summary>
public sealed class BondPositionValuationViewModel : BindableBase, IDisposable
{
    private const string FinancialAccountUnavailableMessage = "Financial account unavailable. Resolve one account from the book's Account owner or account dimension; missing or conflicting ownership cannot be valued.";
    private readonly IWorkstationSecurityMasterApiClient _client;
    private CancellationTokenSource? _operation;
    private long _generation;
    private bool _disposed;
    private bool _busy;
    private string _status = "Load retained book positions, choose one, and select a valuation settlement date.";
    private BondValuationPositionChoice? _selectedPosition;
    private BondValuationHistoryRow? _selectedRetained;
    private DateTime? _settlementDate;
    private AssetPositionMarketValuationDto? _result;
    private AssetPositionMarketValuationRequest? _calculationRequest;
    private RetainedAssetPositionValuationDto? _retained;

    public BondPositionValuationViewModel(IWorkstationSecurityMasterApiClient client, Guid securityId)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        SecurityId = securityId;
        RefreshPositionsCommand = new AsyncRelayCommand(RefreshPositionsAsync, () => !IsBusy && !_disposed);
        CalculateCommand = new AsyncRelayCommand(CalculateAsync, () => !IsBusy && BuildRequest(true) is not null);
        RetainCommand = new AsyncRelayCommand(RetainAsync, () => !IsBusy && _result?.CalculationId is { Length: 64 }
            && _result.Status != "Blocked" && _retained is null && _calculationRequest is not null);
        LoadHistoryCommand = new AsyncRelayCommand(LoadHistoryAsync, () => !IsBusy && BuildRequest(false) is not null);
        ReopenCommand = new AsyncRelayCommand(ReopenAsync, () => !IsBusy && SelectedRetained is not null && BuildRequest(false) is not null);
    }

    public Guid SecurityId { get; }
    public IAsyncRelayCommand RefreshPositionsCommand { get; }
    public IAsyncRelayCommand CalculateCommand { get; }
    public IAsyncRelayCommand RetainCommand { get; }
    public IAsyncRelayCommand LoadHistoryCommand { get; }
    public IAsyncRelayCommand ReopenCommand { get; }
    public ObservableCollection<BondValuationPositionChoice> Positions { get; } = [];
    public ObservableCollection<BondMetricRow> Metrics { get; } = [];
    public ObservableCollection<string> Evidence { get; } = [];
    public ObservableCollection<string> Blockers { get; } = [];
    public ObservableCollection<string> AccountingContributions { get; } = [];
    public ObservableCollection<BondValuationHistoryRow> History { get; } = [];
    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) RefreshCommands(); } }
    public string StatusText { get => _status; private set => SetProperty(ref _status, value); }
    public string BasisText => _result?.UnrealizedPnlBasis ?? string.Empty;
    public string CalculationIdentity => _result?.CalculationId ?? "No calculation loaded";
    public string InputEvidenceText => _result?.BondExplanation?.InputEvidence?.GetRawText() ?? "Exact retained input snapshot unavailable.";
    public string AccountingEvidenceText => _result?.BondExplanation?.AccountingEvidence?.GetRawText() ?? "Exact accounting scope evidence unavailable.";
    public string RetainedText => _retained is { } saved
        ? $"Original retained result · {saved.RetainedAt:O} · document {saved.DocumentId} · SHA-256 {saved.ContentHashSha256}"
        : "Current calculation preview; retain it to reopen the original evidence later.";
    public string ScopeText => SelectedPosition is { } choice
        ? $"{choice.Label} · security {SecurityId:D} · position {choice.Position.PositionId:D} · state {choice.Position.CurrentEconomicState?.EconomicStateId:D} v{choice.Position.CurrentEconomicState?.Version} · carrying GL mapping {choice.Position.PrimaryAccountId ?? "unavailable"}"
        : "Choose a retained book position. Positions and currencies are not combined.";

    public BondValuationPositionChoice? SelectedPosition
    {
        get => _selectedPosition;
        set
        {
            if (!SetProperty(ref _selectedPosition, value))
                return;
            Invalidate("Position changed. Choose a valuation settlement date and calculate.");
            _settlementDate = null;
            RaisePropertyChanged(nameof(SettlementDate));
            RaisePropertyChanged(nameof(ScopeText));
            History.Clear();
            SelectedRetained = null;
            RefreshCommands();
        }
    }

    public DateTime? SettlementDate
    {
        get => _settlementDate;
        set { if (SetProperty(ref _settlementDate, value)) Invalidate("Settlement changed. Calculate again; acquisition settlement is not substituted."); }
    }

    public BondValuationHistoryRow? SelectedRetained
    {
        get => _selectedRetained;
        set { if (SetProperty(ref _selectedRetained, value)) ReopenCommand.NotifyCanExecuteChanged(); }
    }

    private AssetPositionMarketValuationRequest? BuildRequest(bool requireSettlement)
    {
        if (_disposed || SelectedPosition?.Position is not { } position || position.CurrentEconomicState is not { } state
            || position.SecurityId != SecurityId || state.PositionId != position.PositionId
            || SelectedPosition.FinancialAccountId is not { } accountId || state.EconomicStateId == Guid.Empty || state.Version < 1
            || (requireSettlement && SettlementDate is null))
            return null;
        return new(SecurityId, position.PositionId, position.BookContext.LedgerBookId, accountId,
            state.AsOfDate, state.EconomicStateId, state.Version)
        { SettlementDate = SettlementDate is { } day ? DateOnly.FromDateTime(day) : null };
    }

    private async Task RefreshPositionsAsync()
    {
        Invalidate("Loading retained positions…");
        Positions.Clear();
        _selectedPosition = null;
        RaisePropertyChanged(nameof(SelectedPosition));
        RaisePropertyChanged(nameof(ScopeText));
        History.Clear();
        await ExecuteAsync(async (token, generation) =>
        {
            var response = await _client.GetAssetOperationsAsync(SecurityId, token);
            if (!Current(token, generation))
                return;
            var operations = Require(response);
            if (operations.Subject.SecurityId != SecurityId
                || operations.BookPositions.Any(position => position.SecurityId != SecurityId
                    || position.CurrentEconomicState is { } state && state.PositionId != position.PositionId)
                || operations.BookPositions.Select(position => position.PositionId).Distinct().Count() != operations.BookPositions.Count)
                throw new InvalidOperationException("Retained positions do not match this security. Reload its passport.");
            foreach (var position in operations.BookPositions)
                Positions.Add(new(position));
            StatusText = Positions.Count == 0 ? "No retained book positions are available for this security. Amounts are unavailable."
                : "Select one retained position and an explicit valuation settlement date. Separate currencies remain separate.";
        });
    }

    private async Task CalculateAsync()
    {
        var request = BuildRequest(true);
        if (request is null)
        { StatusText = "Select an exact retained position and valuation settlement date."; return; }
        ClearResult();
        await ExecuteAsync(async (token, generation) =>
        {
            var result = Require(await _client.GetAssetMarketValuationAsync(request, token));
            if (!Current(token, generation))
                return;
            Validate(result, request, exact: true);
            _calculationRequest = request with { SelectionReceiptId = result.SelectionReceiptId };
            Present(result, null);
            StatusText = result.Status == "Blocked" ? "Valuation unavailable. Review the listed blockers." : "Calculated from retained evidence. The comparison is unposted; no currency translation is applied.";
        });
    }

    private async Task RetainAsync()
    {
        if (_result?.CalculationId is not { } id || _calculationRequest is not { } request)
            return;
        await ExecuteAsync(async (token, generation) =>
        {
            var saved = Require(await _client.RetainAssetMarketValuationAsync(new(request, id), token));
            if (!Current(token, generation))
                return;
            ValidateRetained(saved, request, id);
            Present(saved.Result, saved);
            if (History.All(row => row.CalculationId != saved.CalculationId))
                History.Insert(0, new(saved));
            StatusText = "Calculation retained. Reopening preserves these original inputs, balances and amounts.";
        });
    }

    private async Task LoadHistoryAsync()
    {
        var request = BuildRequest(false);
        if (request is null)
            return;
        await ExecuteAsync(async (token, generation) =>
        {
            var rows = Require(await _client.ListRetainedAssetMarketValuationsAsync(request, token));
            if (!Current(token, generation))
                return;
            foreach (var row in rows)
                ValidateRetained(row, request, row.CalculationId);
            History.Clear();
            SelectedRetained = null;
            foreach (var row in rows)
                History.Add(new(row));
            StatusText = rows.Count == 0 ? "No retained valuations for this position, account and book." : $"Loaded {rows.Count} retained valuation(s). Select one to reopen its original evidence.";
        });
    }

    private async Task ReopenAsync()
    {
        var request = BuildRequest(false);
        var id = SelectedRetained?.CalculationId;
        if (request is null || id is null)
            return;
        ClearResult();
        await ExecuteAsync(async (token, generation) =>
        {
            var saved = Require(await _client.GetRetainedAssetMarketValuationAsync(request, id, token));
            if (!Current(token, generation))
                return;
            ValidateRetained(saved, request, id);
            Present(saved.Result, saved);
            StatusText = "Showing the original retained calculation. Current prices have not replaced its evidence.";
        });
    }

    private async Task ExecuteAsync(Func<CancellationToken, long, Task> work)
    {
        _operation?.Cancel();
        var generation = ++_generation;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        IsBusy = true;
        try
        { await work(operation.Token, generation); }
        catch (OperationCanceledException) { if (Current(operation.Token, generation)) StatusText = "Valuation request cancelled."; }
        catch (Exception exception) { if (Current(operation.Token, generation)) StatusText = $"Valuation evidence is unavailable: {exception.Message}"; }
        finally
        {
            if (generation == _generation)
            { _operation = null; IsBusy = false; }
        }
    }

    private void Present(AssetPositionMarketValuationDto result, RetainedAssetPositionValuationDto? retained)
    {
        ClearResult();
        _result = result;
        _retained = retained;
        Evidence.Add(result.CalculationBasis);
        if (result.BondExplanation is { } bond)
        {
            Add("Clean market value", bond.CleanMarketValue);
            Add("Settlement accrued interest", bond.SettlementAccruedInterest);
            Add("Dirty market value", bond.DirtyMarketValue);
            Add("Principal carrying amount", bond.PrincipalCarryingAmount);
            Add("Recorded accrued-interest carrying amount", bond.AccruedInterestCarryingAmount);
            Add("Comparable carrying value", bond.ComparableCarryingValue);
            Add("Market-over-book difference", bond.MarketOverBookDifference);
            Evidence.Add($"{bond.Completeness} · valuation {result.ValuationDate:yyyy-MM-dd} · settlement {bond.SettlementDate:yyyy-MM-dd} · carrying {bond.CarryingAsOfDate:yyyy-MM-dd}");
            Evidence.Add($"Accrual {bond.AccrualStart:yyyy-MM-dd} → {bond.AccrualEnd:yyyy-MM-dd} · next payment {bond.NextPaymentDate:yyyy-MM-dd} · {bond.DayCountConvention ?? "day count unavailable"}");
            Evidence.Add($"Annual coupon (fraction) {Number(bond.AnnualCouponRate)} · cash basis {bond.CouponCashBasis ?? "unavailable"} · accrued / 100 face {Number(bond.AccruedInterestPer100)}");
            Evidence.Add($"Original face {Number(bond.OriginalFace)} {result.Currency} · security terms v{bond.SecurityVersion} · SHA-256 {bond.SecurityTermsContentSha256 ?? "unavailable"}");
            Evidence.Add(bond.Rounding);
            Evidence.Add($"Quotation {bond.Quotation?.Basis} / {bond.Quotation?.Convention} · {bond.Quotation?.Status} · settlement basis {bond.Quotation?.SettlementBasis ?? "unavailable"}");
            Evidence.Add($"Observation revision {bond.ObservationRevision ?? "unavailable"} · hierarchy {bond.HierarchyAsOf:O} · selection SHA-256 {bond.PriceSelectionContentSha256 ?? "unavailable"}");
            foreach (var line in bond.AccountingContributions)
                AccountingContributions.Add($"{line.Component} · {line.LedgerAccountName} · {line.Currency} debit {Number(line.Debit)} / credit {Number(line.Credit)} · effective {line.EffectiveDate:yyyy-MM-dd} · recorded {line.RecordedAt:O} · journal {line.JournalEntryId:D} · line {line.EntryId:D} · period {line.PeriodId:D} · sequence {line.GlobalSequence} · policy {line.AccountingPolicyId} / {line.AccountingPolicyVersion} · source SHA-256 {line.SourceContentSha256 ?? "unavailable"}");
        }
        foreach (var blocker in result.Blockers)
            Blockers.Add($"{blocker.Metric} · {blocker.Code}: {blocker.Reason}");
        foreach (var diagnostic in result.Diagnostics)
            Evidence.Add(diagnostic);
        Evidence.Add($"Source {result.SelectedSource ?? "unavailable"} · observed {result.ObservedAsOf:O} · {result.FreshnessStatus} · selection receipt {result.SelectionReceiptId:D}");
        Evidence.Add($"Book {result.LedgerBookId:D} · account {result.AccountId} · position {result.PositionId:D} · state {result.EconomicStateId:D} v{result.EconomicStateVersion}");
        foreach (var input in result.Inputs)
            Evidence.Add($"{input.Kind}: {input.Reference} · {input.ContentSha256 ?? "no content digest"}");
        RaiseResultProperties();
        void Add(string label, decimal? value) => Metrics.Add(new($"{label} · {result.Currency}", Number(value)));
    }

    private void Validate(AssetPositionMarketValuationDto result, AssetPositionMarketValuationRequest request, bool exact)
    {
        if (result.SecurityId != SecurityId || result.PositionId != request.PositionId || result.LedgerBookId != request.LedgerBookId
            || result.AccountId != request.AccountId || (exact && (result.EconomicStateId != request.EconomicStateId
                || result.EconomicStateVersion != request.EconomicStateVersion || result.ValuationDate != request.ValuationDate
                || result.BondExplanation is { } bond && bond.SettlementDate != request.SettlementDate)))
            throw new InvalidOperationException("The valuation does not match the selected position, book, account, date and retained state.");
        if (result.BondExplanation is { } explanation && (explanation.DirtyMarketValue != result.MarketValue
            || explanation.MarketOverBookDifference != result.UnrealizedPnl))
            throw new InvalidOperationException("The valuation does not match its explained accounting basis.");
        if ((result.MarketValue is not null || result.UnrealizedPnl is not null) && (string.IsNullOrWhiteSpace(result.Currency)
            || result.Status == "Blocked" || result.IsStaleFallback == true || result.Blockers.Any(blocker => blocker.Metric == "All")
            || (exact && result.Currency != SelectedPosition?.Position.CurrentEconomicState?.Currency)))
            throw new InvalidOperationException("Blocked, stale or currency-incompatible valuation amounts were withheld.");
    }

    private void ValidateRetained(RetainedAssetPositionValuationDto saved, AssetPositionMarketValuationRequest request, string id)
    {
        if (saved.CalculationId != id || saved.Result.CalculationId != id || id.Length != 64 || !id.All(Uri.IsHexDigit)
            || saved.ContentHashSha256.Length != 64 || !saved.ContentHashSha256.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(saved.DocumentId) || saved.Result.BondExplanation is null)
            throw new InvalidOperationException("The retained calculation identity does not match its original result.");
        Validate(saved.Result, request, exact: false);
    }

    private static T Require<T>(ApiResponse<T> response) where T : class
        => response.Success && response.Data is { } value ? value : throw new InvalidOperationException(response.ErrorMessage ?? "The host returned no matching evidence.");
    private bool Current(CancellationToken token, long generation) => !_disposed && !token.IsCancellationRequested && generation == _generation;
    private static string Number(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "Unavailable";
    private void Invalidate(string message)
    {
        ++_generation;
        _operation?.Cancel();
        _operation = null;
        IsBusy = false;
        _calculationRequest = null;
        ClearResult();
        StatusText = SelectedPosition is not null && SelectedPosition.FinancialAccountId is null ? FinancialAccountUnavailableMessage : message;
        RefreshCommands();
    }
    private void ClearResult()
    {
        _result = null;
        _retained = null;
        Metrics.Clear();
        Evidence.Clear();
        Blockers.Clear();
        AccountingContributions.Clear();
        RaiseResultProperties();
    }
    private void RaiseResultProperties()
    {
        RaisePropertyChanged(nameof(BasisText));
        RaisePropertyChanged(nameof(CalculationIdentity));
        RaisePropertyChanged(nameof(RetainedText));
        RaisePropertyChanged(nameof(InputEvidenceText));
        RaisePropertyChanged(nameof(AccountingEvidenceText));
        RefreshCommands();
    }
    private void RefreshCommands()
    {
        RefreshPositionsCommand?.NotifyCanExecuteChanged();
        CalculateCommand?.NotifyCanExecuteChanged();
        RetainCommand?.NotifyCanExecuteChanged();
        LoadHistoryCommand?.NotifyCanExecuteChanged();
        ReopenCommand?.NotifyCanExecuteChanged();
    }
    public void Dispose()
    {
        _disposed = true;
        ++_generation;
        _operation?.Cancel();
        _operation = null;
        IsBusy = false;
        RefreshCommands();
    }
}

public sealed record BondValuationPositionChoice(BookPositionDto Position)
{
    public string? FinancialAccountId
    {
        get
        {
            try
            {
                return BondIncomeAcquisitionOwnership.ResolveAccount(Position.BookContext.FundStructureNodeId,
                Position.BookContext.FundStructureNodeKind, Position).ToString("D");
            }
            catch (ArgumentException) { return null; }
        }
    }
    public string Label => $"{Position.BookContext.DisplayName} · financial account {FinancialAccountId ?? "unavailable"} · {Position.CurrentEconomicState?.Currency ?? "currency unavailable"} · as of {Position.CurrentEconomicState?.AsOfDate:yyyy-MM-dd}";
}

public sealed record BondValuationHistoryRow(RetainedAssetPositionValuationDto Saved)
{
    public string CalculationId => Saved.CalculationId;
    public string Label => $"{Saved.Result.Currency} · valuation {Saved.Result.ValuationDate:yyyy-MM-dd} · settlement {Saved.Result.BondExplanation?.SettlementDate:yyyy-MM-dd} · {Saved.CalculationId[..Math.Min(12, Saved.CalculationId.Length)]}";
}
