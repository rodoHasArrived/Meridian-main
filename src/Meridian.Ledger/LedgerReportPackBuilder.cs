using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using static Meridian.Contracts.Ledger.LedgerCurrencyRounding;
using Meridian.Contracts.Integrity;

namespace Meridian.Ledger;

/// <summary>
/// Builds signed, export-ready ledger report packs from point-in-time financial statements.
/// </summary>
public static class LedgerReportPackBuilder
{
    /// <param name="occurrenceTimes">
    /// When each journal really occurred, for those placed in the ledger on another accounting date (see
    /// <see cref="JournalAccountingDate.PlaceOnAccountingDate"/>). The ledger detail shows this time.
    /// </param>
    public static LedgerFinancialReportPack Build(
        IReadOnlyLedger ledger,
        LedgerReportPackRequest request,
        ChartOfAccounts? chart = null,
        string? financialAccountId = null,
        IReadOnlyList<LedgerTaxLotReliefProjection>? taxLotReliefProjections = null,
        IReadOnlyList<CanonicalCorporateActionLotReport>? corporateActionLotReports = null,
        LedgerStatementControlPack? priorStatementControl = null,
        IReadOnlyDictionary<Guid, DateTimeOffset>? occurrenceTimes = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(request);

        var (statements, periodEntries) = LedgerFinancialStatementBuilder.BuildPeriodStatements(
            ledger,
            request.PeriodStart,
            request.AsOf,
            chart,
            financialAccountId,
            request.LineDimensions,
            request.StatementControl);
        var asOfEntries = ledger.GetJournalEntries(to: request.AsOf);
        var statementControl = request.StatementControl is null ? null
            : LedgerStatementControlPackBuilder.Build(asOfEntries, request, statements, financialAccountId, priorStatementControl);
        var preparerAttestations = asOfEntries
            .Where(entry => entry.Lines.Any(line => (string.IsNullOrWhiteSpace(financialAccountId)
                || string.Equals(line.Account.FinancialAccountId, financialAccountId.Trim(), StringComparison.OrdinalIgnoreCase))
                && MatchesLineDimensions(line.Dimensions, request.LineDimensions)))
            .Select(entry => LedgerReportPreparerAttestation.Read(entry, request)).Where(item => item is not null)
            .Select(item => item!).OrderBy(item => item.JournalEntryId).ToArray();

        var artifacts = new List<LedgerReportPackArtifact>
        {
            CreateCsvArtifact("trial-balance.csv", statements.TrialBalanceRows),
            CreateCsvArtifact("income-statement.csv", statements.PeriodIncome?.Rows ?? statements.IncomeStatementRows),
            CreateCsvArtifact("balance-sheet.csv", statements.BalanceSheetRows),
            CreateCashFlowArtifact("cash-flow-statement.csv", statements.CashFlow),
            CreatePartnersCapitalArtifact("partners-capital-statement.csv", statements.PartnersCapital),
            CreateFinancialStatementsJsonArtifact(request, statements, preparerAttestations),
            CreateTaxLotRealizedGainsArtifact(taxLotReliefProjections ?? []),
        };
        var generalLedgerLines = SelectGeneralLedgerLines(periodEntries, request, financialAccountId);
        // Classify a transfer once per journal for both P&L attribution and income evidence.
        // Detail and the manifest still include every scoped posting, including the close.
        var transfers = periodEntries.Where(entry => LedgerFinancialStatementBuilder.IsClosingTransfer(
            entry, financialAccountId, request.LineDimensions)).ToHashSet<JournalEntry>(ReferenceEqualityComparer.Instance);
        var activityLines = transfers.Count == 0 ? generalLedgerLines
            : generalLedgerLines.Where(item => !transfers.Contains(item.Entry)).ToArray();
        var provenance = BuildLineProvenance(ledger, request, statements, financialAccountId, activityLines);
        artifacts.Add(CreateLineProvenanceArtifact(provenance));
        if (statementControl is not null)
        {
            var content = statementControl.Serialize();
            artifacts.Add(new(LedgerStatementControlPack.ArtifactName, "application/json", content, Sha256Digest.ComputeUtf8(content)));
        }

        if (preparerAttestations.Length > 0)
        {
            var content = JsonSerializer.Serialize(preparerAttestations, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            artifacts.Add(new("accounting-preparer-attestations.json", "application/json", content, Sha256Digest.ComputeUtf8(content)));
        }
        artifacts.Add(CreateGeneralLedgerDetailArtifact(generalLedgerLines, occurrenceTimes));
        artifacts.Add(CreateProfitAndLossAttributionArtifact(activityLines));

        var canonicalEvidence = (taxLotReliefProjections ?? [])
            .Where(static projection => projection.CanonicalOpenLots.Count > 0)
            .OrderBy(static projection => projection.Input.SaleDate)
            .ThenBy(static projection => projection.Input.Account.Name, StringComparer.Ordinal)
            .Select(static projection => new
            {
                projection.Input.SaleDate,
                projection.Input.ReliefMethod,
                Lots = projection.CanonicalOpenLots.OrderBy(static lot => lot.TaxLotRecordId).ToArray(),
                projection.Selections,
                projection.CostBasis,
                projection.RecognizedGainOrLoss
            }).ToArray();
        if (canonicalEvidence.Length > 0)
        {
            var content = JsonSerializer.Serialize(canonicalEvidence);
            artifacts.Add(new LedgerReportPackArtifact("canonical-open-lot-evidence.json", "application/json",
                content, Sha256Digest.ComputeUtf8(content)));
        }

        if (corporateActionLotReports is { Count: > 0 })
        {
            var content = JsonSerializer.Serialize(corporateActionLotReports
                .OrderBy(static report => report.JournalEntryId).ToArray());
            artifacts.Add(new LedgerReportPackArtifact("corporate-action-lot-evidence.json", "application/json",
                content, Sha256Digest.ComputeUtf8(content)));
        }

        artifacts.Add(CreateManifestArtifact(request, statements, artifacts, generalLedgerLines));

        var payload = string.Join(
            "\n",
            artifacts
                .OrderBy(static artifact => artifact.Name, StringComparer.Ordinal)
                .Select(static artifact => $"{artifact.Name}:{artifact.ChecksumSha256}"));

        var signature = new LedgerReportPackSignature(
            "SHA256",
            Sha256Digest.ComputeUtf8(payload),
            request.GeneratedBy,
            request.GeneratedAtUtc);

        return new LedgerFinancialReportPack(request, statements, artifacts, signature)
        {
            LineProvenance = provenance,
            StatementControl = statementControl,
            PreparerAttestations = preparerAttestations.Length == 0 ? null : preparerAttestations
        };
    }

    private static LedgerReportPackArtifact CreateTaxLotRealizedGainsArtifact(
        IReadOnlyList<LedgerTaxLotReliefProjection> projections)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "SaleDate,AccountName,Symbol,FinancialAccountId,ReliefMethod,LotId,AcquiredDate," +
            "HoldingPeriodStartDate,HoldingPeriodDays,TaxCharacter,HoldingPeriodExtendedByWashSale," +
            "QuantityRelieved,UnitCost,Proceeds,CostBasis," +
            "RealizedGainOrLoss,DisallowedWashSaleLoss,RecognizedGainOrLoss," +
            "ShortTermRecognizedGainOrLoss,LongTermRecognizedGainOrLoss");

        foreach (var projection in projections
            .OrderBy(static projection => projection.Input.SaleDate)
            .ThenBy(static projection => projection.Input.Account.Name, StringComparer.Ordinal)
            .ThenBy(static projection => projection.Input.Account.Symbol ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static projection => projection.Input.FinancialAccountId ?? string.Empty, StringComparer.Ordinal))
        {
            var orderedSelections = projection.Selections
                .OrderBy(static selection => selection.Lot.AcquiredDate)
                .ThenBy(static selection => selection.Lot.LotId, StringComparer.Ordinal)
                .ToList();

            // Attribute current deferrals to the loss lots that actually supplied them. Retained
            // legacy outcomes have no source allocations, so keep their original proportional
            // attribution rather than inventing a new matching result from later history.
            var disallowedBySourceLot = (projection.WashSale?.BasisIncreases ?? [])
                .SelectMany(static increase => increase.SourceAllocations)
                .GroupBy(static allocation => allocation.Source.Lot.LotId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key,
                    static group => group.Sum(static allocation => allocation.Amount),
                    StringComparer.OrdinalIgnoreCase);
            var disallowedTotal = projection.DisallowedWashSaleLoss;
            var totalQuantity = orderedSelections.Sum(static selection => selection.QuantityRelieved);
            var allocatedDisallowed = 0m;

            for (var index = 0; index < orderedSelections.Count; index++)
            {
                var selection = orderedSelections[index];

                decimal disallowed;
                if (disallowedBySourceLot.Count > 0)
                {
                    disallowed = disallowedBySourceLot.GetValueOrDefault(selection.Lot.LotId);
                }
                else if (disallowedTotal == 0m)
                {
                    disallowed = 0m;
                }
                else if (index == orderedSelections.Count - 1)
                {
                    disallowed = disallowedTotal - allocatedDisallowed;
                }
                else
                {
                    // Cap each row at the remaining unallocated amount so accumulated rounding on
                    // earlier rows can never push the final row's residual negative (matches the
                    // projector's DistributeBasisIncreases).
                    var remaining = disallowedTotal - allocatedDisallowed;
                    disallowed = totalQuantity == 0m
                        ? 0m
                        : Math.Min(remaining, RoundCurrency(disallowedTotal * (selection.QuantityRelieved / totalQuantity)));
                    allocatedDisallowed += disallowed;
                }

                // Disallowed loss is a positive amount that reduces the recognized loss (a realized
                // loss is negative, so adding the deferred portion moves it toward zero).
                var recognizedGainOrLoss = selection.RealizedGainOrLoss + disallowed;

                // The recognized amount lands in exactly one of the two character columns, so a
                // reader can total short- and long-term results by summing a column rather than
                // pivoting on the character label. The two columns sum back to RecognizedGainOrLoss.
                var isLongTerm = selection.TaxCharacter == TaxCharacter.LongTerm;

                builder.Append(projection.Input.SaleDate.ToString("O", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(EscapeCsv(projection.Input.Account.Name));
                builder.Append(',');
                builder.Append(EscapeCsv(projection.Input.Account.Symbol ?? string.Empty));
                builder.Append(',');
                builder.Append(EscapeCsv(projection.Input.FinancialAccountId ?? string.Empty));
                builder.Append(',');
                builder.Append(projection.Input.ReliefMethod);
                builder.Append(',');
                builder.Append(EscapeCsv(selection.Lot.LotId));
                builder.Append(',');
                builder.Append(selection.Lot.AcquiredDate.ToString("O", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(selection.Lot.HoldingPeriodStart.ToString("O", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(selection.HoldingPeriodDays.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(selection.TaxCharacter);
                builder.Append(',');
                builder.Append(selection.HoldingPeriodExtendedByWashSale ? "true" : "false");
                builder.Append(',');
                builder.Append(FormatDecimal(selection.QuantityRelieved));
                builder.Append(',');
                builder.Append(FormatDecimal(selection.UnitCost));
                builder.Append(',');
                builder.Append(FormatDecimal(selection.Proceeds));
                builder.Append(',');
                builder.Append(FormatDecimal(selection.CostBasis));
                builder.Append(',');
                builder.Append(FormatDecimal(selection.RealizedGainOrLoss));
                builder.Append(',');
                builder.Append(FormatDecimal(disallowed));
                builder.Append(',');
                builder.Append(FormatDecimal(recognizedGainOrLoss));
                builder.Append(',');
                builder.Append(FormatDecimal(isLongTerm ? 0m : recognizedGainOrLoss));
                builder.Append(',');
                builder.AppendLine(FormatDecimal(isLongTerm ? recognizedGainOrLoss : 0m));
            }
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact("tax-lot-realized-gains.csv", "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    private static LedgerReportPackArtifact CreateCsvArtifact(string name, IReadOnlyList<LedgerChartBalance> rows)
    {
        var content = BuildCsv(rows);
        return new LedgerReportPackArtifact(name, "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    private static LedgerReportPackArtifact CreateCashFlowArtifact(string name, LedgerCashFlowStatement? cashFlow)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Category,Description,CounterpartyType,Amount");
        if (cashFlow is not null)
        {
            foreach (var line in cashFlow.Lines
                .OrderBy(static line => line.Category)
                .ThenBy(static line => line.Description, StringComparer.Ordinal))
            {
                builder.Append(line.Category);
                builder.Append(',');
                builder.Append(EscapeCsv(line.Description));
                builder.Append(',');
                builder.Append(line.CounterpartyType);
                builder.Append(',');
                builder.AppendLine(FormatDecimal(line.Amount));
            }

            AppendCashFlowTotal(builder, "Operating cash flow", cashFlow.OperatingCashFlow);
            AppendCashFlowTotal(builder, "Investing cash flow", cashFlow.InvestingCashFlow);
            AppendCashFlowTotal(builder, "Financing cash flow", cashFlow.FinancingCashFlow);
            AppendCashFlowTotal(builder, "Net change in cash", cashFlow.NetCashFlow);
            AppendCashFlowTotal(builder, "Beginning cash", cashFlow.BeginningCash);
            if (cashFlow.ExchangeRateEffects != 0m)
                AppendCashFlowTotal(builder, "Exchange-rate effects", cashFlow.ExchangeRateEffects);
            AppendCashFlowTotal(builder, "Ending cash", cashFlow.EndingCash);
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact(name, "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    private static void AppendCashFlowTotal(StringBuilder builder, string label, decimal amount)
    {
        builder.Append("Total,");
        builder.Append(EscapeCsv(label));
        builder.Append(',');
        builder.Append(',');
        builder.AppendLine(FormatDecimal(amount));
    }

    private static LedgerReportPackArtifact CreatePartnersCapitalArtifact(string name, LedgerPartnersCapitalStatement? partnersCapital)
    {
        var builder = new StringBuilder();
        builder.AppendLine("AccountName,InvestorId,BeginningCapital,Contributions,Distributions,IncomeGainAllocations,ExpenseAllocations,FeeAllocations,AllocatedResult,OtherMovements,EndingCapital");
        if (partnersCapital is not null)
        {
            foreach (var account in partnersCapital.Accounts
                .OrderBy(static account => account.AccountName, StringComparer.Ordinal)
                .ThenBy(static account => account.InvestorId ?? string.Empty, StringComparer.Ordinal))
            {
                builder.Append(EscapeCsv(account.AccountName));
                builder.Append(',');
                builder.Append(EscapeCsv(account.InvestorId ?? string.Empty));
                builder.Append(',');
                builder.Append(FormatDecimal(account.BeginningCapital));
                builder.Append(',');
                builder.Append(FormatDecimal(account.Contributions));
                builder.Append(',');
                builder.Append(FormatDecimal(account.Distributions));
                builder.Append(',');
                builder.Append(FormatDecimal(account.IncomeGainAllocations));
                builder.Append(',');
                builder.Append(FormatDecimal(account.ExpenseAllocations));
                builder.Append(',');
                builder.Append(FormatDecimal(account.FeeAllocations));
                builder.Append(',');
                builder.Append(FormatDecimal(account.AllocatedResult));
                builder.Append(',');
                builder.Append(FormatDecimal(account.OtherMovements));
                builder.Append(',');
                builder.AppendLine(FormatDecimal(account.EndingCapital));
            }

            builder.Append("Total,,");
            builder.Append(FormatDecimal(partnersCapital.BeginningCapital));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.Contributions));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.Distributions));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.IncomeGainAllocations));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.ExpenseAllocations));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.FeeAllocations));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.AllocatedResult));
            builder.Append(',');
            builder.Append(FormatDecimal(partnersCapital.OtherMovements));
            builder.Append(',');
            builder.AppendLine(FormatDecimal(partnersCapital.EndingCapital));
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact(name, "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    private static LedgerReportPackArtifact CreateFinancialStatementsJsonArtifact(
        LedgerReportPackRequest request,
        LedgerFinancialStatements statements,
        IReadOnlyList<LedgerReportPreparerAttestation> preparerAttestations)
    {
        var builder = new StringBuilder();
        builder.AppendLine("{");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"schema\": \"ledger-financial-statements-v1\",");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"reportId\": {JsonString(request.ReportId)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"fundId\": {JsonString(request.FundId)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"periodId\": {JsonString(request.PeriodId)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"periodStart\": {JsonString(request.PeriodStart.ToString("O", CultureInfo.InvariantCulture))},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"periodEnd\": {JsonString(request.PeriodEnd.ToString("O", CultureInfo.InvariantCulture))},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"asOf\": {JsonString(request.AsOf.ToString("O", CultureInfo.InvariantCulture))},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"baseCurrency\": {JsonString(request.BaseCurrency)},");
        AppendDimensionScope(builder, request.LineDimensions);
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"lockedPeriod\": {(request.LockedPeriod is null ? "false" : "true")},");
        builder.AppendLine("  \"totals\": {");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"assets\": {FormatDecimal(statements.TotalAssets)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"liabilities\": {FormatDecimal(statements.TotalLiabilities)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"equity\": {FormatDecimal(statements.TotalEquity)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"revenue\": {FormatDecimal(statements.PeriodIncome?.TotalRevenue ?? statements.TotalRevenue)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"expenses\": {FormatDecimal(statements.PeriodIncome?.TotalExpenses ?? statements.TotalExpenses)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"netIncome\": {FormatDecimal(statements.PeriodIncome?.NetIncome ?? statements.NetIncome)},");
        if (statements.PeriodIncome is not null)
            builder.AppendLine(CultureInfo.InvariantCulture, $"    \"undistributedIncome\": {FormatDecimal(statements.NetIncome)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"endingEquity\": {FormatDecimal(statements.EndingEquity)},");
        builder.AppendLine(CultureInfo.InvariantCulture, $"    \"accountingEquationVariance\": {FormatDecimal(statements.AccountingEquationVariance)}");
        builder.AppendLine("  },");
        AppendRows(builder, "trialBalanceRows", statements.TrialBalanceRows, trailingComma: true);
        AppendRows(builder, "incomeStatementRows", statements.PeriodIncome?.Rows ?? statements.IncomeStatementRows, trailingComma: true);
        AppendRows(builder, "balanceSheetRows", statements.BalanceSheetRows, trailingComma: preparerAttestations.Count > 0);
        if (preparerAttestations.Count > 0)
            builder.AppendLine($"  \"preparerAttestations\": {JsonSerializer.Serialize(preparerAttestations, new JsonSerializerOptions(JsonSerializerDefaults.Web))}");
        builder.AppendLine("}");

        var content = builder.ToString();
        return new LedgerReportPackArtifact("financial-statements.json", "application/json", content, Sha256Digest.ComputeUtf8(content));
    }

    private static void AppendRows(
        StringBuilder builder,
        string propertyName,
        IReadOnlyList<LedgerChartBalance> rows,
        bool trailingComma)
    {
        builder.AppendLine(CultureInfo.InvariantCulture, $"  \"{propertyName}\": [");
        var orderedRows = rows.OrderBy(static row => row.Path, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < orderedRows.Length; i++)
        {
            var row = orderedRows[i];
            builder.AppendLine("    {");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"path\": {JsonString(row.Path)},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"parentPath\": {JsonString(row.ParentPath ?? string.Empty)},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"accountName\": {JsonString(row.Account.Name)},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"accountType\": {JsonString(row.Account.AccountType.ToString())},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"symbol\": {JsonString(row.Account.Symbol ?? string.Empty)},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"financialAccountId\": {JsonString(row.Account.FinancialAccountId ?? string.Empty)},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"directBalance\": {FormatDecimal(row.DirectBalance)},");
            builder.AppendLine(CultureInfo.InvariantCulture, $"      \"aggregateBalance\": {FormatDecimal(row.AggregateBalance)}");
            builder.Append("    }");
            builder.AppendLine(i == orderedRows.Length - 1 ? string.Empty : ",");
        }

        builder.Append("  ]");
        builder.AppendLine(trailingComma ? "," : string.Empty);
    }

    private static LedgerReportPackArtifact CreateManifestArtifact(
        LedgerReportPackRequest request,
        LedgerFinancialStatements statements,
        IReadOnlyList<LedgerReportPackArtifact> artifacts,
        IReadOnlyList<GeneralLedgerLine> generalLedgerLines)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ledger-report-pack-manifest-v1");
        builder.AppendLine(CultureInfo.InvariantCulture, $"report-id,{EscapeCsv(request.ReportId)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"fund-id,{EscapeCsv(request.FundId)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"period-id,{EscapeCsv(request.PeriodId)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"period-start,{request.PeriodStart:O}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"period-end,{request.PeriodEnd:O}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"as-of,{request.AsOf:O}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"base-currency,{EscapeCsv(request.BaseCurrency)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"generated-by,{EscapeCsv(request.GeneratedBy)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"generated-at-utc,{request.GeneratedAtUtc:O}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"locked-period,{(request.LockedPeriod is null ? "false" : "true")}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"dimension-scope,{EscapeCsv(FormatDimensionScope(request.LineDimensions))}");

        if (request.LockedPeriod is not null)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"locked-by,{EscapeCsv(request.LockedPeriod.LockedBy)}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"locked-at-utc,{request.LockedPeriod.LockedAtUtc:O}");
            builder.AppendLine(CultureInfo.InvariantCulture, $"locked-reason,{EscapeCsv(request.LockedPeriod.Reason)}");
        }

        builder.AppendLine(CultureInfo.InvariantCulture, $"source-run-id,{EscapeCsv(request.SourceRunId ?? string.Empty)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"source-session-id,{EscapeCsv(request.SourceSessionId ?? string.Empty)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"reconciliation-evidence-count,{request.ReconciliationEvidenceLinks.Count}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"approval-evidence-count,{request.ApprovalEvidenceLinks.Count}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"total-assets,{FormatDecimal(statements.TotalAssets)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"total-liabilities,{FormatDecimal(statements.TotalLiabilities)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"total-equity,{FormatDecimal(statements.TotalEquity)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"total-revenue,{FormatDecimal(statements.TotalRevenue)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"total-expenses,{FormatDecimal(statements.TotalExpenses)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"net-income,{FormatDecimal(statements.NetIncome)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"accounting-equation-variance,{FormatDecimal(statements.AccountingEquationVariance)}");
        // Control totals over gl-detail.csv: a reader can tie the detail back to the source journal
        // (entry and line counts) and confirm the period's activity is in balance.
        var controlDebits = generalLedgerLines.Sum(static line => line.Line.Debit);
        var controlCredits = generalLedgerLines.Sum(static line => line.Line.Credit);
        builder.AppendLine(CultureInfo.InvariantCulture, $"gl-detail-journal-entry-count,{generalLedgerLines.Select(static line => line.Entry.JournalEntryId).Distinct().Count()}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"gl-detail-line-count,{generalLedgerLines.Count}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"gl-detail-total-debits,{FormatDecimal(controlDebits)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"gl-detail-total-credits,{FormatDecimal(controlCredits)}");
        builder.AppendLine(CultureInfo.InvariantCulture, $"gl-detail-debit-credit-variance,{FormatDecimal(controlDebits - controlCredits)}");
        builder.AppendLine("artifact,content-type,sha256");

        foreach (var artifact in artifacts.OrderBy(static artifact => artifact.Name, StringComparer.Ordinal))
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"{EscapeCsv(artifact.Name)},{EscapeCsv(artifact.ContentType)},{artifact.ChecksumSha256}");
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact("manifest.csv", "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    private readonly record struct GeneralLedgerLine(JournalEntry Entry, LedgerEntry Line);

    /// <summary>
    /// The journal lines of the report period (after period start, through as-of) inside the pack's
    /// financial-account and dimension scope, in a deterministic order.
    /// </summary>
    private static IReadOnlyList<GeneralLedgerLine> SelectGeneralLedgerLines(
        JournalEntry[] periodEntries,
        LedgerReportPackRequest request,
        string? financialAccountId)
    {
        return periodEntries
            .SelectMany(static entry => entry.Lines.Select(line => new GeneralLedgerLine(entry, line)))
            .Where(item => string.IsNullOrWhiteSpace(financialAccountId)
                || string.Equals(item.Line.Account.FinancialAccountId, financialAccountId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(item => MatchesLineDimensions(item.Line.Dimensions, request.LineDimensions))
            .OrderBy(static item => item.Entry.Timestamp)
            .ThenBy(static item => item.Entry.JournalEntryId)
            .ThenBy(static item => item.Line.EntryId)
            .ToArray();
    }

    private static LedgerReportPackArtifact CreateGeneralLedgerDetailArtifact(IReadOnlyList<GeneralLedgerLine> lines,
        IReadOnlyDictionary<Guid, DateTimeOffset>? occurrenceTimes)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "Timestamp,JournalEntryId,LedgerEntryId,Description,ActivityType,StrategyId," +
            "AccountName,AccountType,Symbol,FinancialAccountId,Debit,Credit");
        foreach (var (entry, line) in lines)
        {
            var occurred = occurrenceTimes is not null && occurrenceTimes.TryGetValue(entry.JournalEntryId, out var at)
                ? at : entry.Timestamp;
            builder.Append(occurred.ToString("O", CultureInfo.InvariantCulture)).Append(',');
            builder.Append(entry.JournalEntryId.ToString("D")).Append(',');
            builder.Append(line.EntryId.ToString("D")).Append(',');
            builder.Append(EscapeCsv(entry.Description)).Append(',');
            builder.Append(EscapeCsv(entry.Metadata?.ActivityType ?? string.Empty)).Append(',');
            builder.Append(EscapeCsv(entry.Metadata?.StrategyId ?? string.Empty)).Append(',');
            builder.Append(EscapeCsv(line.Account.Name)).Append(',');
            builder.Append(line.Account.AccountType).Append(',');
            builder.Append(EscapeCsv(line.Account.Symbol ?? string.Empty)).Append(',');
            builder.Append(EscapeCsv(line.Account.FinancialAccountId ?? string.Empty)).Append(',');
            builder.Append(FormatDecimal(line.Debit)).Append(',');
            builder.AppendLine(FormatDecimal(line.Credit));
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact("gl-detail.csv", "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    /// <summary>
    /// Period revenue and expense attributed to the posting strategy and symbol. Lines posted
    /// without a strategy or symbol are reported under an empty key rather than dropped. Closing
    /// journals that only transfer revenue and expense to retained earnings are excluded (as the
    /// partners-capital statement does), so the rows sum to the period's result from activity
    /// rather than netting to zero once the period is closed; those journals stay in GL detail.
    /// </summary>
    private static LedgerReportPackArtifact CreateProfitAndLossAttributionArtifact(IReadOnlyList<GeneralLedgerLine> lines)
    {
        var rows = lines
            .Where(static item => item.Line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense)
            .GroupBy(static item => (
                StrategyId: item.Entry.Metadata?.StrategyId ?? string.Empty,
                Symbol: item.Line.Account.Symbol ?? item.Entry.Metadata?.Symbol ?? string.Empty))
            .Select(static group =>
            {
                var revenue = group
                    .Where(static item => item.Line.Account.AccountType == LedgerAccountType.Revenue)
                    .Sum(static item => item.Line.Credit - item.Line.Debit);
                var expenses = group
                    .Where(static item => item.Line.Account.AccountType == LedgerAccountType.Expense)
                    .Sum(static item => item.Line.Debit - item.Line.Credit);
                return (group.Key.StrategyId, group.Key.Symbol, Revenue: revenue, Expenses: expenses);
            })
            .OrderBy(static row => row.StrategyId, StringComparer.Ordinal)
            .ThenBy(static row => row.Symbol, StringComparer.Ordinal);

        var builder = new StringBuilder();
        builder.AppendLine("StrategyId,Symbol,Revenue,Expenses,NetIncome");
        foreach (var row in rows)
        {
            builder.Append(EscapeCsv(row.StrategyId)).Append(',');
            builder.Append(EscapeCsv(row.Symbol)).Append(',');
            builder.Append(FormatDecimal(row.Revenue)).Append(',');
            builder.Append(FormatDecimal(row.Expenses)).Append(',');
            builder.AppendLine(FormatDecimal(row.Revenue - row.Expenses));
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact("pnl-by-strategy-symbol.csv", "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    private static IReadOnlyList<LedgerReportLineProvenance> BuildLineProvenance(
        IReadOnlyLedger ledger,
        LedgerReportPackRequest request,
        LedgerFinancialStatements statements,
        string? financialAccountId,
        IReadOnlyList<GeneralLedgerLine> activityLines)
    {
        var incomeJournals = statements.PeriodIncome is null ? null
            : activityLines.Select(static item => item.Entry.JournalEntryId).ToHashSet();
        var support = new LineProvenanceSupport(ledger, request, statements, financialAccountId, incomeJournals);
        return BuildProvenanceForArtifact("trial-balance.csv", statements.TrialBalanceRows, income: false)
            .Concat(BuildProvenanceForArtifact("income-statement.csv", statements.PeriodIncome?.Rows ?? statements.IncomeStatementRows, income: true))
            .Concat(BuildProvenanceForArtifact("balance-sheet.csv", statements.BalanceSheetRows, income: false))
            .ToArray();

        IEnumerable<LedgerReportLineProvenance> BuildProvenanceForArtifact(
            string artifactName, IReadOnlyList<LedgerChartBalance> rows, bool income)
        {
            foreach (var row in rows.OrderBy(static item => item.Path, StringComparer.Ordinal))
            {
                var rowSupport = support.ForRow(row, income);
                yield return new LedgerReportLineProvenance(
                    artifactName,
                    row.Path,
                    "aggregate-balance",
                    row.AggregateBalance,
                    request.SourceRunId,
                    request.SourceSessionId,
                    rowSupport.JournalEntryIds,
                    rowSupport.LedgerEntryIds,
                    rowSupport.EvidenceLinks);
            }
        }
    }

    /// <summary>
    /// The ledger lines behind each statement row. A row's support is every line, up to the as-of
    /// date, posted to an account at or below its chart path that passes the pack's financial
    /// account and line-dimension scope, ordered by timestamp then line identifier. An ancestor row
    /// repeats its descendants' lines, and the trial balance and balance sheet share most rows, so
    /// each account's scoped lines are read once, each distinct row once, and each line's
    /// <c>ledger-entry:</c> link formatted once. Line identifiers are unique within a ledger (posting
    /// rejects a repeat), so lines gathered from different accounts never duplicate one another.
    /// </summary>
    private sealed class LineProvenanceSupport
    {
        private const string LedgerEntryLinkPrefix = "ledger-entry:";

        private static readonly Comparison<LedgerEntry> TimestampThenEntryId = static (left, right) =>
        {
            var byTimestamp = left.Timestamp.CompareTo(right.Timestamp);
            return byTimestamp != 0 ? byTimestamp : left.EntryId.CompareTo(right.EntryId);
        };

        private readonly IReadOnlyLedger _ledger;
        private readonly DateTimeOffset _asOf;
        private readonly string? _financialAccountId;
        private readonly LedgerLineDimensionSet? _lineDimensions;
        private readonly IReadOnlySet<Guid>? _incomeJournals;
        private readonly Dictionary<string, List<LedgerAccount>> _accountsByPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly string[] _requestLinks;
        private readonly HashSet<string> _requestLinkSet;
        private readonly Dictionary<LedgerAccount, LedgerEntry[]> _accountLines = [];
        private readonly Dictionary<LedgerAccount, LedgerEntry[]> _incomeAccountLines = [];
        private readonly Dictionary<(LedgerAccountType AccountType, string Path, bool Income), RowSupport> _rows = [];
        private readonly Dictionary<Guid, string> _entryLinks = [];

        public LineProvenanceSupport(
            IReadOnlyLedger ledger,
            LedgerReportPackRequest request,
            LedgerFinancialStatements statements,
            string? financialAccountId,
            IReadOnlySet<Guid>? incomeJournals)
        {
            _ledger = ledger;
            _asOf = request.AsOf;
            _financialAccountId = string.IsNullOrWhiteSpace(financialAccountId) ? null : financialAccountId.Trim();
            _lineDimensions = request.LineDimensions;
            _incomeJournals = incomeJournals;
            // Statement rows roll together accounts sharing a chart path, including different
            // investors and symbols. Their summary account is not an actual posting identity.
            foreach (var row in statements.TrialBalanceRows.Concat(statements.PeriodIncome?.Rows ?? []))
                _accountsByPath.TryAdd(row.Path, []);
            foreach (var account in ledger.Accounts)
            {
                var path = ChartOfAccounts.NormalizePostingPath(account.Name);
                if (_accountsByPath.TryGetValue(path, out var direct))
                    direct.Add(account);
                foreach (var parent in ChartOfAccounts.RegisteredAncestors(path, _accountsByPath))
                    _accountsByPath[parent].Add(account);
            }
            _requestLinks = request.ReconciliationEvidenceLinks
                .Concat(request.ApprovalEvidenceLinks)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            _requestLinkSet = new HashSet<string>(_requestLinks, StringComparer.OrdinalIgnoreCase);
        }

        public RowSupport ForRow(LedgerChartBalance row, bool income)
        {
            // Only the income statement is restricted to the period's non-closing journals.
            var restrictToIncome = income && _incomeJournals is not null;
            var key = (row.Account.AccountType, row.Path, restrictToIncome);
            if (!_rows.TryGetValue(key, out var support))
            {
                support = BuildRow(row, restrictToIncome);
                _rows.Add(key, support);
            }

            return support;
        }

        private RowSupport BuildRow(LedgerChartBalance row, bool restrictToIncome)
        {
            LedgerEntry[]? single = null;
            List<LedgerEntry>? merged = null;
            foreach (var account in _accountsByPath[row.Path])
            {
                if (account.AccountType != row.Account.AccountType)
                    continue;

                var lines = LinesFor(account, restrictToIncome);
                if (lines.Length == 0)
                    continue;

                if (single is null && merged is null)
                {
                    single = lines;
                    continue;
                }

                merged ??= [.. single!];
                merged.AddRange(lines);
            }

            LedgerEntry[] entries;
            if (merged is not null)
            {
                entries = merged.ToArray();
                Array.Sort(entries, TimestampThenEntryId);
            }
            else
            {
                entries = single ?? [];
            }

            var journalEntryIds = new List<Guid>();
            var seenJournals = new HashSet<Guid>();
            var ledgerEntryIds = new Guid[entries.Length];
            var evidenceLinks = new List<string>(_requestLinks.Length + entries.Length);
            evidenceLinks.AddRange(_requestLinks);
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                if (seenJournals.Add(entry.JournalEntryId))
                    journalEntryIds.Add(entry.JournalEntryId);
                ledgerEntryIds[index] = entry.EntryId;

                // Distinct line identifiers format to distinct lower-case links, so a link is only
                // dropped when the request already supplied it (case-insensitively), as before.
                var link = EntryLink(entry.EntryId);
                if (_requestLinkSet.Count == 0 || !_requestLinkSet.Contains(link))
                    evidenceLinks.Add(link);
            }

            return new RowSupport(journalEntryIds.ToArray(), ledgerEntryIds, evidenceLinks.ToArray());
        }

        private LedgerEntry[] LinesFor(LedgerAccount account, bool restrictToIncome)
        {
            var cache = restrictToIncome ? _incomeAccountLines : _accountLines;
            if (cache.TryGetValue(account, out var lines))
                return lines;

            if (restrictToIncome)
            {
                // A controlled income row is an ordered subset of the same scoped as-of lines.
                lines = LinesFor(account, restrictToIncome: false)
                    .Where(entry => _incomeJournals!.Contains(entry.JournalEntryId)).ToArray();
            }
            else
            {
                lines = _ledger.GetEntries(account, null, _asOf)
                    .Where(entry => _financialAccountId is null
                        || string.Equals(entry.Account.FinancialAccountId, _financialAccountId, StringComparison.OrdinalIgnoreCase))
                    .Where(entry => MatchesLineDimensions(entry.Dimensions, _lineDimensions))
                    .ToArray();
                Array.Sort(lines, TimestampThenEntryId);
            }
            cache.Add(account, lines);
            return lines;
        }

        private string EntryLink(Guid entryId)
        {
            if (!_entryLinks.TryGetValue(entryId, out var link))
            {
                link = string.Concat(LedgerEntryLinkPrefix, entryId.ToString("D"));
                _entryLinks.Add(entryId, link);
            }

            return link;
        }
    }

    private sealed record RowSupport(Guid[] JournalEntryIds, Guid[] LedgerEntryIds, string[] EvidenceLinks);

    private static LedgerReportPackArtifact CreateLineProvenanceArtifact(IReadOnlyList<LedgerReportLineProvenance> provenance)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ArtifactName,RowKey,ValueName,Value,SourceRunId,SourceSessionId,LedgerJournalEntryIds,LedgerEntryIds,EvidenceLinks");
        foreach (var row in provenance.OrderBy(static row => row.ArtifactName, StringComparer.Ordinal).ThenBy(static row => row.RowKey, StringComparer.Ordinal))
        {
            builder.Append(EscapeCsv(row.ArtifactName));
            builder.Append(',');
            builder.Append(EscapeCsv(row.RowKey));
            builder.Append(',');
            builder.Append(EscapeCsv(row.ValueName));
            builder.Append(',');
            builder.Append(FormatDecimal(row.Value));
            builder.Append(',');
            builder.Append(EscapeCsv(row.SourceRunId ?? string.Empty));
            builder.Append(',');
            builder.Append(EscapeCsv(row.SourceSessionId ?? string.Empty));
            builder.Append(',');
            AppendGuidListCell(builder, row.LedgerJournalEntryIds);
            builder.Append(',');
            AppendGuidListCell(builder, row.LedgerEntryIds);
            builder.Append(',');
            AppendJoinedCell(builder, row.EvidenceLinks);
            builder.AppendLine();
        }

        var content = builder.ToString();
        return new LedgerReportPackArtifact("line-provenance.csv", "text/csv", content, Sha256Digest.ComputeUtf8(content));
    }

    /// <summary>
    /// Appends <c>EscapeCsv(string.Join('|', ids))</c> without building the joined text. Identifiers
    /// in <c>D</c> form are lower-case hex digits and hyphens and never start with one, so the joined
    /// cell is never a formula lead and never quoted: escaping would return it unchanged.
    /// </summary>
    private static void AppendGuidListCell(StringBuilder builder, IReadOnlyList<Guid> ids)
    {
        Span<char> buffer = stackalloc char[36];
        for (var index = 0; index < ids.Count; index++)
        {
            if (index > 0)
                builder.Append('|');
            ids[index].TryFormat(buffer, out var written, "D");
            builder.Append(buffer[..written]);
        }
    }

    /// <summary>
    /// Appends <c>EscapeCsv(string.Join('|', values))</c>. When the joined cell could not be a
    /// formula lead (its first character is not a space, <c>=</c>, <c>+</c>, <c>@</c>, <c>-</c>, tab
    /// or line break) and no value holds a comma, quote or line break, escaping returns the joined
    /// text unchanged, so the values are appended directly. Anything else takes the escaping path.
    /// </summary>
    private static void AppendJoinedCell(StringBuilder builder, IReadOnlyList<string> values)
    {
        if (!CanAppendJoinedVerbatim(values))
        {
            builder.Append(EscapeCsv(string.Join('|', values)));
            return;
        }

        for (var index = 0; index < values.Count; index++)
        {
            if (index > 0)
                builder.Append('|');
            builder.Append(values[index]);
        }
    }

    private static bool CanAppendJoinedVerbatim(IReadOnlyList<string> values)
    {
        if (values.Count == 0)
            return true;

        var first = values[0];
        if (first.Length == 0 || first[0] is ' ' or '=' or '+' or '@' or '-' or '\t' or '\r' or '\n')
            return false;

        for (var index = 0; index < values.Count; index++)
        {
            if (values[index].AsSpan().IndexOfAny(CsvSpecialCharacters) >= 0)
                return false;
        }

        return true;
    }

    private static readonly System.Buffers.SearchValues<char> CsvSpecialCharacters =
        System.Buffers.SearchValues.Create(",\"\r\n");

    private static string BuildCsv(IReadOnlyList<LedgerChartBalance> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Path,AccountName,AccountType,Symbol,FinancialAccountId,DirectBalance,AggregateBalance");

        foreach (var row in rows.OrderBy(static row => row.Path, StringComparer.Ordinal))
        {
            builder.Append(EscapeCsv(row.Path));
            builder.Append(',');
            builder.Append(EscapeCsv(row.Account.Name));
            builder.Append(',');
            builder.Append(row.Account.AccountType);
            builder.Append(',');
            builder.Append(EscapeCsv(row.Account.Symbol ?? string.Empty));
            builder.Append(',');
            builder.Append(EscapeCsv(row.Account.FinancialAccountId ?? string.Empty));
            builder.Append(',');
            builder.Append(FormatDecimal(row.DirectBalance));
            builder.Append(',');
            builder.AppendLine(FormatDecimal(row.AggregateBalance));
        }

        return builder.ToString();
    }

    private static void AppendDimensionScope(StringBuilder builder, LedgerLineDimensionSet? dimensions)
    {
        dimensions = LedgerLineDimensionSetNormalizer.Canonicalize(dimensions);
        if (dimensions is null)
        {
            builder.AppendLine("  \"dimensionScope\": {},");
            return;
        }

        builder.AppendLine("  \"dimensionScope\": {");
        var fields = BuildDimensionFields(dimensions).ToArray();
        for (var i = 0; i < fields.Length; i++)
        {
            var (name, value) = fields[i];
            builder.Append(CultureInfo.InvariantCulture, $"    {JsonString(name)}: {JsonString(value)}");
            builder.AppendLine(i == fields.Length - 1 ? string.Empty : ",");
        }

        builder.AppendLine("  },");
    }

    private static string FormatDimensionScope(LedgerLineDimensionSet? dimensions)
    {
        dimensions = LedgerLineDimensionSetNormalizer.Canonicalize(dimensions);
        if (dimensions is null)
            return string.Empty;

        return string.Join(
            ';',
            BuildDimensionFields(dimensions)
                .OrderBy(static field => field.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static field => $"{field.Name}={field.Value}"));
    }

    private static IEnumerable<(string Name, string Value)> BuildDimensionFields(LedgerLineDimensionSet dimensions)
        => LedgerLineDimensionSetFields.Enumerate(dimensions)
            .Select(static field => (field.Name, field.Value));

    private static bool MatchesLineDimensions(LedgerLineDimensionSet? actual, LedgerLineDimensionSet? expected)
        => LedgerLineDimensionSetNormalizer.Matches(actual, expected);

    private static string FormatDecimal(decimal value)
        => value.ToString("0.############################", CultureInfo.InvariantCulture);

    private static string JsonString(string value)
        => JsonSerializer.Serialize(value);

    private static string EscapeCsv(string value)
        => LedgerCsvCell.Escape(value);
}
