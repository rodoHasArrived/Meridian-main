using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Services.Accounting;

namespace Meridian.Wpf.ViewModels;

public sealed partial class PostedLedgerViewModel
{
    private IReadOnlyList<LedgerJournalEntryDto> _journalEntries = [];
    private string _journalStatusText = "Select a ledger period to inspect posted amounts.";

    public LedgerAmountProofDrawerViewModel ProofDrawer { get; }

    public IAsyncRelayCommand<PostedLedgerAmountSelection> OpenAmountProofCommand { get; }

    public ObservableCollection<PostedLedgerJournalLineRow> JournalLines { get; } = [];

    public string JournalStatusText
    {
        get => _journalStatusText;
        private set => SetProperty(ref _journalStatusText, value);
    }

    private void ClearJournalProof()
    {
        ProofDrawer.Close();
        _journalEntries = [];
        JournalLines.Clear();
        JournalStatusText = "Select a posted debit or credit to review its retained support.";
    }

    private async Task LoadJournalAsync(Guid periodId, int revision, CancellationToken ct)
    {
        if (_client is null)
        {
            return;
        }

        JournalStatusText = "Loading posted journal amounts.";
        try
        {
            var response = await _client.GetJournalEntriesAsync(periodId, ct).ConfigureAwait(true);
            if (_isDisposed || revision != _periodRevision || ct.IsCancellationRequested)
            {
                return;
            }

            if (!response.Success || response.Data is null)
            {
                JournalStatusText = "Review required: " + (response.ErrorMessage ?? "Posted journal detail is unavailable.");
                return;
            }

            // A response from an older server may ignore scope. Never display its foreign lines
            // or manufacture a subject from an account name, symbol, or row position.
            var entries = response.Data
                .Where(entry => entry.LedgerBookId == SelectedBookId && entry.PeriodId == periodId)
                .ToArray();
            _journalEntries = entries.Length == response.Data.Count ? entries : [];
            ReconcileBasisProjection();
            if (entries.Length != response.Data.Count)
            {
                JournalStatusText = "Blocked: the journal response contained entries outside the selected book or period.";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Navigation invalidates and closes the drawer before cancellation completes.
        }
        catch (Exception)
        {
            if (revision == _periodRevision && !_isDisposed)
            {
                JournalStatusText = "Review required: posted journal detail could not be loaded.";
            }
        }
    }

    private void ProjectJournal()
    {
        // Every projection replaces the amount-selection instances. Invalidate their proof
        // first, including pending reads, before a late summary or basis change removes a row.
        ProofDrawer.Close();
        JournalLines.Clear();
        var fundId = SelectedBookRow?.FundProfileId ?? string.Empty;
        foreach (var journal in _journalEntries.Where(entry => entry.AccountingBasis == SelectedBasis))
        {
            foreach (var line in journal.Lines)
            {
                if (line.JournalEntryId != journal.JournalEntryId || line.EntryId == Guid.Empty)
                {
                    continue;
                }

                PostedLedgerAmountSelection? Selection(string side, decimal amount)
                    => amount == 0m || journal.LedgerBookId is not { } bookId ? null : new(
                        journal.JournalEntryId, line.EntryId, bookId, journal.PeriodId,
                        fundId, side, amount, BaseCurrency, line.AccountName,
                        // Only the server-issued reference for this exact side addresses the passport.
                        line.AmountPassport is { } reference &&
                        reference.Identity.SubjectId == $"{journal.JournalEntryId:D}:{line.EntryId:D}:{side}"
                            ? reference : null);

                JournalLines.Add(new(
                    journal.JournalEntryId,
                    line.EntryId,
                    line.ChartAccount?.AccountCode is { } code ? $"{code} · {line.AccountName}" : line.AccountName,
                    line.Symbol,
                    line.Memo ?? line.Description,
                    PostedLedgerProjection.FormatAmount(line.Debit, BaseCurrency),
                    PostedLedgerProjection.FormatAmount(line.Credit, BaseCurrency),
                    Selection("debit", line.Debit),
                    Selection("credit", line.Credit))
                {
                    RetainedLineEvidence = FormatLineEvidence(line)
                });
            }
        }

        JournalStatusText = JournalLines.Count == 0
            ? "No posted journal amounts are available for this book, period, and basis."
            : "Select a posted debit or credit to review its retained support.";
    }

    private static string FormatLineEvidence(LedgerJournalEntryLineDto line)
    {
        var evidence = new List<string>();
        if (line.ChartAccount is { } chart)
            evidence.Add($"Chart node {chart.NodeId} · revision {chart.Revision}");
        if (line.Currency is { } currency)
        {
            var debit = currency.TransactionDebit != 0m;
            var amount = debit ? currency.TransactionDebit : currency.TransactionCredit;
            var transaction = $"{(debit ? "Debit" : "Credit")} {amount} {currency.TransactionCurrency}";
            if (currency.TransactionCurrency != currency.FunctionalCurrency)
                transaction += $" · rate {currency.FxRateToFunctional} to {currency.FunctionalCurrency}";
            evidence.Add(transaction);
        }
        return string.Join(Environment.NewLine, evidence);
    }

    private Task OpenAmountProofAsync(PostedLedgerAmountSelection? selection)
    {
        if (_isDisposed || selection is null)
        {
            return Task.CompletedTask;
        }

        // A stale button or an old command parameter cannot open evidence after scope changes.
        if (selection.LedgerBookId != SelectedBookId || selection.PeriodId != SelectedPeriodId ||
            !string.Equals(selection.FundProfileId, SelectedBookRow?.FundProfileId, StringComparison.Ordinal) ||
            !JournalLines.Any(row => ReferenceEquals(row.DebitProof, selection) || ReferenceEquals(row.CreditProof, selection)))
        {
            ProofDrawer.ShowBlocked("The selected amount no longer belongs to the visible ledger scope.");
            return Task.CompletedTask;
        }

        return ProofDrawer.OpenAsync(selection, _cts.Token);
    }
}

public sealed record PostedLedgerAmountSelection(
    Guid JournalEntryId,
    Guid EntryId,
    Guid LedgerBookId,
    Guid PeriodId,
    string FundProfileId,
    string Side,
    decimal Amount,
    string Currency,
    string AccountName,
    AmountPassportReferenceDto? Passport = null)
{
    public string SubjectId => $"{JournalEntryId:D}:{EntryId:D}:{Side}";
}

public sealed record PostedLedgerJournalLineRow(
    Guid JournalEntryId,
    Guid EntryId,
    string AccountName,
    string? Symbol,
    string Description,
    string DebitLabel,
    string CreditLabel,
    PostedLedgerAmountSelection? DebitProof,
    PostedLedgerAmountSelection? CreditProof)
{
    public string RetainedLineEvidence { get; init; } = string.Empty;
    public bool HasDebit => DebitProof is not null;
    public bool HasCredit => CreditProof is not null;
}
