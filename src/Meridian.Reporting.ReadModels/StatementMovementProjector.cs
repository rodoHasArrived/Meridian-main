using System.Collections.Immutable;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Explains only ledger control rows that can be replayed from the selected retained journals.
/// The original signed control total is independent of the sum of the projected contributions.
/// </summary>
public sealed class StatementMovementProjector
{
    private readonly ReportingOutputManifest _manifest;
    private readonly ReportingLedgerPopulationSnapshot _population;
    private readonly LedgerStatementControlPack _control;
    private readonly LedgerStatementControlRow[] _rows;

    public StatementMovementProjector(ReportingOutputManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!string.Equals(manifest.TemplateId, DefaultReportingTemplateCatalog.FinancialStatementControlTemplateId, StringComparison.OrdinalIgnoreCase))
            throw new ReportingGovernanceException("Select a retained financial statement control pack.");
        _manifest = manifest;
        _population = ReportingLedgerPopulationSnapshot.ReadCertified(manifest);
        if (!ReportAmountBindingBuilder.TryReplayRetained(_population, out var pack)
            || pack.StatementControl is not { } controls
            || controls.Currency != manifest.ResolvedParameters!.PresentationCurrency
            || controls.Definition.AccountingBasis.ToString() != manifest.AuthoritativeSource!.AccountingBasis)
            throw new ReportingGovernanceException("The retained financial statements, currency, basis, and line support must reproduce.");
        _control = controls;

        // Book NAV is derived from the independently replayed balance sheet. Its attribution
        // comes from capital and P&L, so it also checks the accounting equation.
        var nav = new LedgerStatementControlRow("NAV", "net-assets", "Book net assets", "Total",
            pack.Statements.TotalAssets - pack.Statements.TotalLiabilities);
        _rows = [nav, .. controls.Rows.Where(row => row.Statement is
            "Income Statement" or "Profit and Loss" or "Balance Sheet" or "Partners' Capital"
            || row.Statement == "Cash Bridge" && row.Measure == "Total")];
    }

    public IReadOnlyList<FinancialMovementMeasureDto> Measures => _rows.Select(Describe).ToArray();

    private static FinancialMovementMeasureDto Describe(LedgerStatementControlRow row)
        => new(row.Statement, row.RowKey, row.Measure, row.Symbol is null ? row.Label : $"{row.Label} · {row.Symbol}");

    public FinancialMovementInput Project(FinancialMovementRequestDto request,
        ReportingIncomeComparisonRunDto report, CancellationToken ct = default)
    {
        if (report.RunId != _manifest.RunId)
            throw new ArgumentException("The selected publication differs from the retained statement run.");
        var selected = _rows.SingleOrDefault(row => row.Statement == request.Statement
            && row.RowKey == request.RowKey && row.Measure == request.Measure)
            ?? throw new ArgumentException("The selected statement measure must be retained in both runs.");

        var parts = new List<FinancialMovementPart>();
        var mappings = _control.LineMappings.ToLookup(line => line.JournalEntryId);
        var fingerprints = new Dictionary<Guid, string>();
        var fx = _control.Definition.CashFxRevaluationJournalIds.ToHashSet();
        foreach (var record in _population.Journals)
        {
            ct.ThrowIfCancellationRequested();
            var entry = record.Entry;
            var id = entry.JournalEntryId;
            // Include posting metadata, the immutable full journal and its evidence. A revised
            // posting under the same identity cannot silently replace a historical amount.
            fingerprints.Add(id, Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(record)));
            var lines = mappings[id].ToArray();
            if (lines.Length == 0)
                continue;
            var perJournal = selected.Statement is "NAV" or "Partners' Capital"
                || selected.Statement == "Cash Bridge" && selected.RowKey is not ("opening-cash" or "ending-cash");
            if (perJournal)
            {
                ProjectJournal(selected, record, lines, fx.Contains(id), parts);
                continue;
            }
            var accounts = entry.Lines.ToDictionary(line => line.EntryId, line => line.Account);
            foreach (var line in lines)
            {
                var value = LineAmount(selected, line);
                if (value is null or 0m)
                    continue;
                var kind = Kind(record, line.IsClosingTransfer, fx.Contains(id));
                var account = accounts[line.LedgerEntryId];
                parts.Add(new(id, account.ToString(), value.Value, [line.LedgerEntryId], kind));
            }
        }

        var source = _manifest.AuthoritativeSource!;
        var retained = _population.Request;
        var methodology = $"{_control.Definition.Version} · {report.TemplateId} v{report.TemplateVersion}";
        var run = new FinancialMovementRunDto(report, source.LedgerBookId, retained.PeriodStart, retained.PeriodEnd,
            retained.AsOf, methodology, source.CheckpointId);
        return new(run, PopulationIdentity(), Describe(selected), selected.Amount, fingerprints, parts)
        {
            CashFxRevaluationJournalIds = fx.ToImmutableHashSet()
        };
    }

    private string PopulationIdentity()
    {
        var scope = _population.Scope;
        var parameters = _manifest.ResolvedParameters!;
        using var normalized = JsonDocument.Parse(ReportingCanonicalParameterSerializer.Serialize(parameters));
        var dimensions = _population.Request.LineDimensions;
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            scope.TenantId,
            scope.CompanyId,
            _manifest.AuthoritativeSource!.OrganizationId,
            parameters.ConsolidationLevel,
            Scope = normalized.RootElement.GetProperty("scope"),
            Dimensions = dimensions is null ? null : dimensions with
            {
                ExternalGlDimensions = dimensions.ExternalGlDimensions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            }
        }));
    }

    private static decimal? LineAmount(LedgerStatementControlRow row, LedgerStatementControlLineMapping line)
    {
        var signedResult = line.Credit - line.Debit;
        var normal = Meridian.Ledger.Ledger.CalculateNetBalance(line.AccountType, line.Debit, line.Credit);
        return row.Statement switch
        {
            "Income Statement" when line.ProfitAndLossRowKey is not null => row.RowKey switch
            {
                "net-income" => signedResult,
                "total-revenue" when line.AccountType == LedgerAccountType.Revenue => normal,
                "total-expenses" when line.AccountType == LedgerAccountType.Expense => normal,
                _ when row.RowKey == line.AccountRowKey => normal,
                _ => null
            },
            "Profit and Loss" when row.RowKey == line.ProfitAndLossRowKey => signedResult,
            "Balance Sheet" => row.RowKey switch
            {
                "assets" when line.AccountType == LedgerAccountType.Asset => normal,
                "liabilities" when line.AccountType == LedgerAccountType.Liability => normal,
                "undistributed-income" when line.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense => signedResult,
                "equity" when line.AccountType is LedgerAccountType.Equity or LedgerAccountType.Revenue or LedgerAccountType.Expense => signedResult,
                _ when row.RowKey == line.AccountRowKey => normal,
                _ => null
            },
            "Cash Bridge" when line.IsCash && (row.RowKey == "ending-cash" || line.IsOpening) => normal,
            _ => null
        };
    }

    private void ProjectJournal(LedgerStatementControlRow row, LedgerJournalEntryRecord record,
        LedgerStatementControlLineMapping[] lines, bool revaluation, List<FinancialMovementPart> parts)
    {
        if (lines[0].IsOpening && row.Statement != "NAV" && row.RowKey != "ending-capital" && row.Measure is not ("Opening" or "Closing"))
            return;
        if (!lines[0].IsOpening && row.Measure == "Opening")
            return;
        var journal = record.Entry;
        var activity = LedgerFinancialStatementBuilder.ProjectJournalActivity(journal, _population.Request.LineDimensions,
            revaluation ? _control.Definition with { CashFxRevaluationJournalIds = [journal.JournalEntryId] } : null);
        var kind = Kind(record, activity.IsClosingTransfer, revaluation);
        var ids = lines.Select(line => line.LedgerEntryId).Order().ToImmutableArray();
        if (row.Statement == "Cash Bridge")
        {
            var cash = activity.Cash;
            var change = row.RowKey switch
            {
                "operating-cash" => cash.OperatingCashFlow,
                "investing-cash" => cash.InvestingCashFlow,
                "financing-cash" => cash.FinancingCashFlow,
                "exchange-rate-effects" => cash.ExchangeRateEffects,
                _ => throw new InvalidDataException("Unsupported cash movement.")
            };
            Add(row.Label, change);
            return;
        }
        if (row.Statement == "NAV")
        {
            // Use individual P&L lines for income, expenses and FX. Capital transfers are
            // retained with their offsets so closing a temporary account does not invent gains.
            var accounts = journal.Lines.ToDictionary(line => line.EntryId, line => line.Account);
            foreach (var line in lines.Where(line => line.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense))
                parts.Add(new(journal.JournalEntryId, accounts[line.LedgerEntryId].ToString(), line.Credit - line.Debit,
                    [line.LedgerEntryId], kind));
            foreach (var account in activity.Capital.Accounts.Where(account => lines.Any(line =>
                         line.AccountType == LedgerAccountType.Equity && accounts[line.LedgerEntryId] == account.CapitalAccount)))
            {
                Add("Contributions", account.Contributions);
                Add("Distributions", -account.Distributions);
                Add("Capital allocations", account.AllocatedResult);
                Add("Other capital movements", account.OtherMovements);
            }
            return;
        }
        foreach (var account in activity.Capital.Accounts)
        {
            var key = LedgerStatementControlPack.PartnersCapitalRowKey(account.CapitalAccount, account.InvestorId);
            if (row.RowKey != "ending-capital" && row.RowKey != key)
                continue;
            Add("Contributions", account.Contributions);
            Add("Distributions", -account.Distributions);
            Add("Allocated income and gains", account.IncomeGainAllocations);
            Add("Allocated expenses", -account.ExpenseAllocations);
            Add("Allocated fees", -account.FeeAllocations);
            Add("Other movements", account.OtherMovements);
        }

        void Add(string category, decimal amount)
        {
            if (amount != 0m && (row.Measure is "Total" or "Opening" or "Closing" || row.Measure == category))
                parts.Add(new(journal.JournalEntryId, category, amount, ids, kind));
        }
    }

    private static string Kind(LedgerJournalEntryRecord record, bool transfer, bool revaluation) =>
        transfer || record.PostingKind == LedgerPostingKindDto.ClosingEntry ? "Reclassification"
        : revaluation ? "Exchange rate"
        : record.PostingKind == LedgerPostingKindDto.Adjustment ? "Adjustment" : "Journal";
}
