using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Services.Services.Accounting;

/// <summary>
/// Settlement of a confirmed balance (ADR-039), over the browser's routes. A settlement pins the selected confirmed
/// balance and is approved by each side through its own book, never by its proposer. Approval prepares journal drafts in
/// ordinary review for the sides this host holds; nothing is posted here.
/// </summary>
public sealed partial class IntercompanyBalanceConfirmationWorkspace
{
    private string _settlementAmount = "", _settlementDate = "", _partyOneOffset = "", _partyTwoOffset = "", _settlementReason = "";
    private IntercompanySettlementRow? _selectedSettlement;
    private IAsyncRelayCommand? _loadSettlements, _proposeSettlement, _approveSettlement, _rejectSettlement, _cancelSettlement, _prepareSettlementDrafts;

    /// <summary>Settlement instructions of the selected confirmation's accounting profile.</summary>
    public ObservableCollection<IntercompanySettlementRow> Settlements { get; } = [];
    public IntercompanySettlementRow? SelectedSettlement
    {
        get => _selectedSettlement;
        set { if (SetProperty(ref _selectedSettlement, value)) NotifySettlementCommands(); }
    }
    /// <summary>Positive invariant decimal in the agreement currency, within the confirmed balance.</summary>
    public string SettlementAmount { get => _settlementAmount; set { if (SetProperty(ref _settlementAmount, value ?? "")) NotifySettlementCommands(); } }
    /// <summary>Settlement date (yyyy-MM-dd); empty uses the confirmation date.</summary>
    public string SettlementDate { get => _settlementDate; set => SetProperty(ref _settlementDate, value ?? ""); }
    public string SettlementPartyOneOffset { get => _partyOneOffset; set { if (SetProperty(ref _partyOneOffset, value ?? "")) NotifySettlementCommands(); } }
    public string SettlementPartyTwoOffset { get => _partyTwoOffset; set { if (SetProperty(ref _partyTwoOffset, value ?? "")) NotifySettlementCommands(); } }
    /// <summary>Optional for a proposal; required to reject or cancel.</summary>
    public string SettlementReason { get => _settlementReason; set { if (SetProperty(ref _settlementReason, value ?? "")) NotifySettlementCommands(); } }

    public IAsyncRelayCommand LoadSettlementsCommand => _loadSettlements ??= new AsyncRelayCommand(() => RunAsync(LoadSettlementsAsync),
        () => !IsBusy && SelectedConfirmation is not null);
    public IAsyncRelayCommand ProposeSettlementCommand => _proposeSettlement ??= new AsyncRelayCommand(ProposeSettlementAsync,
        () => Actionable && SelectedConfirmation!.Status == IntercompanyBalanceConfirmationStatusDto.Confirmed && TrySettlementAmount(out var amount) && amount > 0m
            && !(string.IsNullOrWhiteSpace(SettlementPartyOneOffset) && string.IsNullOrWhiteSpace(SettlementPartyTwoOffset)));
    public IAsyncRelayCommand ApproveSettlementCommand => _approveSettlement ??= new AsyncRelayCommand(() => ActOnSettlementAsync(IntercompanySettlementActionDto.Approve),
        () => !IsBusy && CanManageLedger && SelectedSettlement is { CanApproveThisSide: true });
    public IAsyncRelayCommand RejectSettlementCommand => _rejectSettlement ??= new AsyncRelayCommand(() => ActOnSettlementAsync(IntercompanySettlementActionDto.Reject),
        () => !IsBusy && CanManageLedger && SelectedSettlement is { IsOpen: true } && !string.IsNullOrWhiteSpace(SettlementReason));
    /// <summary>Cancels an approved settlement whose drafts were rejected in journal review; the server refuses it otherwise.</summary>
    public IAsyncRelayCommand CancelSettlementCommand => _cancelSettlement ??= new AsyncRelayCommand(() => ActOnSettlementAsync(IntercompanySettlementActionDto.Cancel),
        () => !IsBusy && CanManageLedger && SelectedSettlement is { Instruction.Status: IntercompanySettlementStatusDto.Approved }
            && !string.IsNullOrWhiteSpace(SettlementReason));
    public IAsyncRelayCommand PrepareSettlementDraftsCommand => _prepareSettlementDrafts ??= new AsyncRelayCommand(PrepareSettlementDraftsAsync,
        () => !IsBusy && CanManageLedger && SelectedSettlement is { Instruction.Status: IntercompanySettlementStatusDto.Approved });

    private async Task LoadSettlementsAsync(CancellationToken token)
    {
        var profile = SelectedConfirmation!.Confirmation.AccountingArrangementId;
        var rows = Require(await _client.GetSettlementsAsync(profile, token));
        Settlements.Clear();
        foreach (var item in rows)
            Settlements.Add(new IntercompanySettlementRow(item, _loadedBook));
        SelectedSettlement = null;
        StatusText = rows.Count == 0 ? "No settlement has been proposed for this accounting profile." : $"{rows.Count} settlement instruction(s) loaded.";
    }

    private Task ProposeSettlementAsync() => RunAsync(async token =>
    {
        var row = SelectedConfirmation!;
        if (!TrySettlementAmount(out var amount))
            throw new InvalidOperationException("Enter the settlement amount as an invariant decimal.");
        var date = string.IsNullOrWhiteSpace(SettlementDate) ? row.Confirmation.AsOf : Date(SettlementDate);
        var currency = row.Confirmation.PartyOne.TransactionCurrency;
        var key = $"settle|{row.ConfirmationId:D}|{row.Version}|{amount.ToString(CultureInfo.InvariantCulture)}|{date:yyyy-MM-dd}|{SettlementPartyOneOffset.Trim()}|{SettlementPartyTwoOffset.Trim()}";
        var request = new ProposeIntercompanySettlementRequest(Identity(key), row.ConfirmationId, row.Version, row.BalanceDigest, amount, currency, date,
            NormalizeOptional(SettlementPartyOneOffset), NormalizeOptional(SettlementPartyTwoOffset), NormalizeOptional(SettlementReason));
        var proposed = Require(await _client.ProposeSettlementAsync(request, token));
        RetireIdentity();
        SettlementAmount = "";
        SettlementReason = "";
        await LoadSettlementsAsync(token);
        StatusText = $"Settlement of {IntercompanyExactAmount.Text(proposed.Amount, proposed.Currency)} proposed against the confirmed balance. Each side approves it; nothing was posted.";
    });

    private Task ActOnSettlementAsync(IntercompanySettlementActionDto action) => RunAsync(async token =>
    {
        var row = SelectedSettlement!;
        var party = action == IntercompanySettlementActionDto.Approve ? row.ThisBookParty : (IntercompanyBalanceConfirmationPartyDto?)null;
        var reason = action == IntercompanySettlementActionDto.Approve ? null : SettlementReason.Trim();
        var request = new IntercompanySettlementActionRequest(Identity($"settlement|{row.Instruction.InstructionId:D}|{row.Instruction.Version}|{action}|{party}|{reason}"),
            action, party, row.Instruction.Version, reason);
        var result = Require(await _client.ActOnSettlementAsync(row.Instruction.InstructionId, request, token));
        RetireIdentity();
        SettlementReason = "";
        await LoadSettlementsAsync(token);
        StatusText = action == IntercompanySettlementActionDto.Approve
            ? $"This book's approval is retained. {DraftText(result.Drafts)}"
            : $"Settlement {(action == IntercompanySettlementActionDto.Cancel ? "cancelled" : "rejected")} with its reason.";
    });

    private Task PrepareSettlementDraftsAsync() => RunAsync(async token =>
    {
        var row = SelectedSettlement!;
        var result = Require(await _client.PrepareSettlementDraftsAsync(row.Instruction.InstructionId, new(), token));
        StatusText = DraftText(result);
    });

    private static string DraftText(IntercompanySettlementDraftResultDto? result)
    {
        if (result is null)
            return "Drafts are prepared once both sides approve. Nothing was posted.";
        var drafted = result.Drafts.Select(item => $"{(item.Party == IntercompanyBalanceConfirmationPartyDto.PartyOne ? "party one" : "party two")} journal {item.JournalEntryId:D}{(item.AlreadyRetained ? " (already retained)" : "")}");
        return string.Join(" ", new[] { result.Drafts.Count == 0 ? "No draft was prepared." : $"Drafts in journal review: {string.Join("; ", drafted)}. Nothing was posted." }
            .Concat(result.Skipped));
    }


    private bool TrySettlementAmount(out decimal amount)
        => decimal.TryParse(SettlementAmount.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    private void NotifySettlementCommands()
    {
        _loadSettlements?.NotifyCanExecuteChanged();
        _proposeSettlement?.NotifyCanExecuteChanged();
        _approveSettlement?.NotifyCanExecuteChanged();
        _rejectSettlement?.NotifyCanExecuteChanged();
        _cancelSettlement?.NotifyCanExecuteChanged();
        _prepareSettlementDrafts?.NotifyCanExecuteChanged();
    }
}

/// <summary>One settlement instruction as seen from the loaded book; amounts are the server's exact decimals.</summary>
public sealed class IntercompanySettlementRow(IntercompanySettlementInstructionDto instruction, Guid book)
{
    public IntercompanySettlementInstructionDto Instruction { get; } = instruction;
    public IntercompanyBalanceConfirmationPartyDto ThisBookParty => Instruction.PartyOne.LedgerBookId == book
        ? IntercompanyBalanceConfirmationPartyDto.PartyOne : IntercompanyBalanceConfirmationPartyDto.PartyTwo;
    public string Amount => $"{IntercompanyExactAmount.Text(Instruction.Amount, Instruction.Currency)} of {IntercompanyExactAmount.Text(Instruction.ConfirmedAmount)}";
    public string SettlementDate => Instruction.SettlementDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public string StatusText => $"{Instruction.Status switch
    {
        IntercompanySettlementStatusDto.Proposed => "Awaiting approval",
        IntercompanySettlementStatusDto.ApprovedByPartyOne => "Party one approved",
        IntercompanySettlementStatusDto.ApprovedByPartyTwo => "Party two approved",
        IntercompanySettlementStatusDto.Approved => "Approved by both sides · drafts in journal review",
        IntercompanySettlementStatusDto.Rejected => "Rejected",
        _ => "Cancelled"
    }} · version {Instruction.Version}{(Instruction.NettingRunId is null ? "" : " · from a netting run")}";
    public string Offsets => $"{Instruction.PartyOne.OffsetAccountNodeId ?? "none"} / {Instruction.PartyTwo.OffsetAccountNodeId ?? "none"}";
    public bool IsOpen => Instruction.Status is IntercompanySettlementStatusDto.Proposed or IntercompanySettlementStatusDto.ApprovedByPartyOne
        or IntercompanySettlementStatusDto.ApprovedByPartyTwo;
    public bool CanApproveThisSide => Instruction.Status == IntercompanySettlementStatusDto.Proposed
        || (Instruction.Status == IntercompanySettlementStatusDto.ApprovedByPartyOne && ThisBookParty == IntercompanyBalanceConfirmationPartyDto.PartyTwo)
        || (Instruction.Status == IntercompanySettlementStatusDto.ApprovedByPartyTwo && ThisBookParty == IntercompanyBalanceConfirmationPartyDto.PartyOne);
}
