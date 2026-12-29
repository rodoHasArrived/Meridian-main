using System.Collections.Immutable;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Evaluates a proposed correction by replaying a new in-memory ledger with immutable inverses and
/// proposed replacement postings. The simulator has no journal, period, lot or governance write port.
/// </summary>
public static partial class FinancialCorrectionSimulator
{
    public const string MethodVersion = "financial-correction/v1";

    public static FinancialCorrectionProjectionDto Project(
        ReportingOutputManifest manifest, FinancialCorrectionRequestDto request,
        FinancialCorrectionAuthorityDto authority, CancellationToken ct = default)
        => Reproduce(manifest, request, authority, null, ct);

    internal static FinancialCorrectionProjectionDto Reproduce(
        ReportingOutputManifest manifest, FinancialCorrectionRequestDto request, FinancialCorrectionAuthorityDto authority,
        Action<ReportingLedgerPopulationSnapshot, ReportingLedgerPopulationSnapshot>? retainScenario, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(authority);
        ct.ThrowIfCancellationRequested();
        if (request.RunId != manifest.RunId || request.JournalEntryId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 1000)
            throw new ArgumentException("A retained run, journal and correction reason of up to 1,000 characters are required.");
        if (request.Operation is not ("Reverse" or "ReplaceAmount" or "SalePrice" or "ShortCoverCost" or "Amortization")
            || (request.Operation == "Reverse" ? request.ProposedAmount is not null : request.ProposedAmount is null or <= 0m))
            throw new ArgumentException("Choose a supported correction and supply a positive decimal for replacements only.");

        var population = ReportingLedgerPopulationSnapshot.ReadCertified(manifest);
        if (!ReportAmountBindingBuilder.TryReplayRetained(population, out var baseline)
            || baseline.StatementControl is null || baseline.Statements.PeriodIncome is null)
            throw new ReportingGovernanceException("The retained financial controls must reproduce before correction preview.");
        var selected = population.Journals.SingleOrDefault(item => item.Entry.JournalEntryId == request.JournalEntryId)
            ?? throw new KeyNotFoundException("The selected journal is outside the retained reporting scope.");
        if (selected.Entry.Lines.Any(line => !LedgerDimensionScope.Matches(line.Dimensions, population.Request.LineDimensions)))
            throw new UnauthorizedAccessException("The complete journal must be visible to preview a correction.");
        if (selected.PeriodId != population.Scope.PeriodId)
            throw new ArgumentException("Select the original accounting period to preview a correction to an opening journal.");
        var postings = ImmutableArray.CreateBuilder<FinancialCorrectionPostingDto>();
        var effects = ImmutableArray.CreateBuilder<FinancialCorrectionEffectDto>();
        var issues = ImmutableArray.CreateBuilder<FinancialCorrectionIssueDto>();
        var actions = ImmutableArray.CreateBuilder<string>();
        var period = authority.PeriodStatus;
        if (population.Request.LockedPeriod is not null || period is "SoftClosed" or "HardClosed")
            actions.Add("Closed period. Obtain governed adjustment or reopen authority and review any published reports for restatement.");
        else if (period == "Open")
            actions.Add("Submit the correction through the journal workbench with evidence and independent approval.");
        else
            actions.Add("Verify current period status and posting authority before submitting a correction.");
        if (population.Request.StatementControl?.FiscalYearCloseReceiptId is not null)
            issues.Add(new("Fiscal close", "Potential", "Closing transfers are held fixed. Recompute the fiscal close after correction."));
        AddLines("Original", selected.Entry);

        var replacements = new List<(LedgerJournalEntryRecord Prior, JournalEntry? Replacement)>();
        var disposals = population.TaxLotReliefProjections.ToBuilder();
        try
        {
            var replacement = Replacement(selected.Entry, request, population, disposals, effects, issues);
            replacements.Add((selected, replacement));
            if (request.Operation == "ReplaceAmount")
                TraceAcquisition(selected, request.ProposedAmount!.Value, population, replacements, disposals, effects, issues, ct);
            if (request.Operation == "Reverse" && selected.Entry.Lines.Any(line =>
                    line.Dimensions?.TaxLotId is not null || line.Account.SecurityId is not null))
                issues.Add(new("Lot", "Unmodeled", "The journal reversal is exact. Reversing dependent lot mutations requires a governed lot correction."));
        }
        catch (UnsupportedCorrection ex)
        {
            issues.Add(new("Proposal", "Unmodeled", ex.Message));
            return new(postings.ToImmutable(), [], issues.ToImmutable(), actions.ToImmutable());
        }

        var journals = population.Journals.ToBuilder();
        var sequence = population.Journals.Max(item => item.GlobalSequence);
        var control = population.Request.StatementControl;
        var revaluations = control?.CashFxRevaluationJournalIds.ToHashSet() ?? [];
        foreach (var (prior, replacement) in replacements)
        {
            ct.ThrowIfCancellationRequested();
            var inverse = LedgerJournalReversal.Reverse(prior.Entry, Guid.NewGuid(), prior.Entry.Timestamp, request.Reason);
            Add(inverse, "Reversal");
            if (replacement is not null)
                Add(replacement, "Replacement");

            void Add(JournalEntry entry, string role)
            {
                if (entry.Lines.Sum(line => line.Debit) != entry.Lines.Sum(line => line.Credit))
                    throw new LedgerValidationException("A simulated correction does not balance exactly.");
                if (revaluations.Contains(prior.Entry.JournalEntryId))
                    revaluations.Add(entry.JournalEntryId);
                journals.Add(prior with
                {
                    Entry = entry,
                    GlobalSequence = checked(++sequence),
                    PostingKind = LedgerPostingKindDto.Adjustment,
                    SourceJournalEntryId = prior.Entry.JournalEntryId,
                    CommandId = null,
                    CorrelationId = null
                });
                AddLines(prior == selected ? role : $"Subsequent disposal · {role}", entry);
            }
        }

        var scenario = population with
        {
            Journals = journals.ToImmutable(),
            TaxLotReliefProjections = disposals.ToImmutable(),
            ReportAmounts = [],
            DatasetRows = [],
            Request = population.Request with
            {
                StatementControl = control is null ? null : control with { CashFxRevaluationJournalIds = revaluations.ToArray() }
            }
        };
        var projected = scenario.Replay();
        Validate(projected.Statements);
        Compare(baseline.Statements, projected.Statements, effects);
        retainScenario?.Invoke(population, scenario);
        return new(postings.ToImmutable(), effects.ToImmutable(), issues.ToImmutable(), actions.ToImmutable());

        void AddLines(string role, JournalEntry entry)
        {
            foreach (var line in entry.Lines)
                postings.Add(new(role, line.Account.ToString(), line.Debit, line.Credit, line.Currency?.TransactionCurrency,
                    line.Currency?.TransactionDebit, line.Currency?.TransactionCredit, line.Currency?.FxRateToFunctional));
        }
    }

    private static void Validate(LedgerFinancialStatements statements)
    {
        if (statements.AccountingEquationVariance != 0m || statements.CashFlow?.ReconciliationVariance != 0m
            || statements.PartnersCapital?.ReconciliationVariance != 0m
            || statements.PartnersCapital.EndingCapital != statements.EndingEquity)
            throw new LedgerValidationException("Correction replay did not reproduce the financial control totals.");
    }

    internal static ImmutableArray<FinancialCorrectionEffectDto> ChangedMeasures(
        LedgerFinancialStatements before, LedgerFinancialStatements after)
    {
        Validate(before);
        Validate(after);
        var effects = ImmutableArray.CreateBuilder<FinancialCorrectionEffectDto>();
        Compare(before, after, effects);
        return effects.Where(e => e.Change != 0m).ToImmutableArray();
    }

    private static void Compare(LedgerFinancialStatements before, LedgerFinancialStatements after,
        ImmutableArray<FinancialCorrectionEffectDto>.Builder effects)
    {
        var a = before.TrialBalanceRows.ToDictionary(row => row.Path, row => row.AggregateBalance);
        var b = after.TrialBalanceRows.ToDictionary(row => row.Path, row => row.AggregateBalance);
        foreach (var key in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
            if (a.GetValueOrDefault(key) != b.GetValueOrDefault(key))
                Add("Trial Balance", key, a.GetValueOrDefault(key), b.GetValueOrDefault(key));
        Add("Income Statement", "Revenue", before.PeriodIncome!.TotalRevenue, after.PeriodIncome!.TotalRevenue);
        Add("Income Statement", "Expenses", before.PeriodIncome.TotalExpenses, after.PeriodIncome.TotalExpenses);
        Add("Income Statement", "Net income", before.PeriodIncome.NetIncome, after.PeriodIncome.NetIncome);
        Add("Balance Sheet", "Assets", before.TotalAssets, after.TotalAssets);
        Add("Balance Sheet", "Liabilities", before.TotalLiabilities, after.TotalLiabilities);
        Add("Balance Sheet", "Equity", before.EndingEquity, after.EndingEquity);
        Add("NAV", "Book net assets", before.NetAssets, after.NetAssets);
        Add("Cash Bridge", "Operating", before.CashFlow!.OperatingCashFlow, after.CashFlow!.OperatingCashFlow);
        Add("Cash Bridge", "Investing", before.CashFlow.InvestingCashFlow, after.CashFlow.InvestingCashFlow);
        Add("Cash Bridge", "Financing", before.CashFlow.FinancingCashFlow, after.CashFlow.FinancingCashFlow);
        Add("Cash Bridge", "Exchange-rate effects", before.CashFlow.ExchangeRateEffects, after.CashFlow.ExchangeRateEffects);
        Add("Cash Bridge", "Closing cash", before.CashFlow.EndingCash, after.CashFlow.EndingCash);
        Add("Partners' Capital", "Ending capital", before.PartnersCapital!.EndingCapital, after.PartnersCapital!.EndingCapital);
        var oldAccounts = before.PartnersCapital.Accounts.ToDictionary(row => (row.CapitalAccount, row.InvestorId));
        var newAccounts = after.PartnersCapital.Accounts.ToDictionary(row => (row.CapitalAccount, row.InvestorId));
        foreach (var key in oldAccounts.Keys.Union(newAccounts.Keys)
                     .OrderBy(item => item.CapitalAccount.ToString(), StringComparer.Ordinal)
                     .ThenBy(item => item.InvestorId, StringComparer.Ordinal))
        {
            var old = oldAccounts.GetValueOrDefault(key);
            var current = newAccounts.GetValueOrDefault(key);
            var label = key.InvestorId is null ? key.CapitalAccount.ToString() : $"{key.CapitalAccount} · {key.InvestorId}";
            Add("Capital allocations", label, old?.AllocatedResult ?? 0m, current?.AllocatedResult ?? 0m);
            Add("Partners' Capital", label, old?.EndingCapital ?? 0m, current?.EndingCapital ?? 0m);
        }

        void Add(string statement, string label, decimal prior, decimal current) =>
            effects.Add(new(statement, label, LedgerStatementControlDefinition.CurrentVersion, "Exact", prior, current));
    }

    private sealed class UnsupportedCorrection(string message) : Exception(message);
}
