using System.Globalization;
using System.Text.Json;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Builds direct-lending operational projections from loan accounting and reconciliation evidence.
/// </summary>
public sealed class DirectLendingOperationsReadService
{
    private readonly IDirectLendingService? _directLendingService;
    private readonly IDirectLendingServicerStatementService? _servicerStatementService;
    private readonly ILedgerJournalStore? _ledgerJournalStore;
    private readonly IServicerSourcePolicy? _sourcePolicy;

    public DirectLendingOperationsReadService(
        IDirectLendingService? directLendingService = null,
        IDirectLendingServicerStatementService? servicerStatementService = null,
        ILedgerJournalStore? ledgerJournalStore = null,
        IServicerSourcePolicy? sourcePolicy = null)
    {
        _directLendingService = directLendingService;
        _servicerStatementService = servicerStatementService;
        _ledgerJournalStore = ledgerJournalStore;
        _sourcePolicy = sourcePolicy;
    }

    public async Task<DirectLendingOperationsReadModelDto> GetOperationsAsync(
        Guid? ledgerBookId = null,
        CancellationToken ct = default)
    {
        if (_directLendingService is null)
        {
            return new DirectLendingOperationsReadModelDto(
                DateTimeOffset.UtcNow,
                "Unavailable",
                "Direct lending service is not registered.",
                [], [], [], [], [], [], [], [
                    new DirectLendingOperationsCloseBlockerDto(
                        Guid.Empty,
                        "Direct lending",
                        "ServiceRegistration",
                        "Critical",
                        "Direct lending service is not registered.",
                        "/api/loans/portfolio")
                ],
                [],
                ledgerBookId);
        }

        var portfolio = await _directLendingService.GetPortfolioSummaryAsync(ct).ConfigureAwait(false);
        var collateralRows = new List<DirectLendingOperationsCollateralCoverageDto>();
        var healthRows = new List<DirectLendingOperationsLoanHealthDto>();
        var postureRows = new List<DirectLendingOperationsStatusPostureDto>();
        var calendarRows = new List<DirectLendingOperationsCalendarItemDto>();
        var evidenceRows = new List<DirectLendingOperationsEvidenceItemDto>();
        var journalRows = new List<DirectLendingOperationsJournalPostureDto>();
        var exceptionRows = new List<DirectLendingOperationsReconciliationExceptionDto>();
        var closeBlockers = new List<DirectLendingOperationsCloseBlockerDto>();
        var resultLoanMap = new Dictionary<Guid, LoanSummaryDto>();

        var book = _directLendingService as IDirectLendingBookEvidenceReader;
        foreach (var group in portfolio.Loans.Chunk(IDirectLendingBookEvidenceReader.LoansPerRead))
        {
            var evidence = book is null
                ? null
                : await book.ReadOperationsEvidenceAsync(group.Select(static loan => loan.LoanId).ToArray(), ct).ConfigureAwait(false);
            foreach (var loan in group)
            {
                ct.ThrowIfCancellationRequested();
                var (servicing, contract, unscopedJournals, runs, results, projections) = evidence is null
                    ? await LoanOperationsEvidence.ReadAsync(_directLendingService, loan.LoanId, ct).ConfigureAwait(false)
                    : evidence[loan.LoanId];
                var journals = FilterJournalsByLedgerBook(unscopedJournals, ledgerBookId);

                healthRows.Add(BuildLoanHealth(loan, contract?.CurrentTerms.SecurityMasterReference?.SecurityId));
                collateralRows.Add(BuildCollateralCoverage(loan, servicing));
                postureRows.Add(BuildStatusPosture(loan, contract, servicing));
                calendarRows.AddRange(BuildServicingCalendar(loan, contract, servicing));
                evidenceRows.AddRange(BuildEvidenceRows(loan, contract, servicing, journals, runs, projections));
                journalRows.Add(BuildJournalPosture(loan, journals));

                foreach (var result in results)
                {
                    resultLoanMap[result.ReconciliationResultId] = loan;
                }

                closeBlockers.AddRange(BuildCloseBlockers(loan, contract, servicing, journals, runs, ledgerBookId, unscopedJournals));
                if (_ledgerJournalStore is not null && servicing is not null)
                {
                    // Subledger-to-GL tie-out: the loan's servicing balances against the control
                    // accounts the authoritative ledger holds for it.
                    var generalLedgerEntries = await _ledgerJournalStore
                        .QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: ledgerBookId, AggregateId: loan.LoanId), ct)
                        .ConfigureAwait(false);
                    closeBlockers.AddRange(BuildSubledgerTieOutBlockers(
                        loan.LoanId,
                        loan.FacilityName,
                        servicing,
                        generalLedgerEntries.SelectMany(static record => record.Entry.Lines).ToArray()));
                }
            }
        }

        var exceptions = await _directLendingService.GetReconciliationExceptionsAsync(ct).ConfigureAwait(false);
        foreach (var exception in exceptions.Where(static item => !IsResolved(item.Status)))
        {
            var loan = resultLoanMap.TryGetValue(exception.ReconciliationResultId, out var mapped)
                ? mapped
                : portfolio.Loans.FirstOrDefault();
            exceptionRows.Add(BuildExceptionRow(exception, loan));
        }

        closeBlockers.AddRange(exceptionRows.Select(static row => new DirectLendingOperationsCloseBlockerDto(
            row.LoanId,
            row.FacilityName,
            "ReconciliationException",
            row.Status,
            row.Detail,
            row.Route)));

        var servicerStatementRows = await BuildServicerStatementRowsAsync(ledgerBookId, closeBlockers, ct).ConfigureAwait(false);

        // Open reviews for new or already applied receipts have no ready row on which to show a hold.
        if (_servicerStatementService is not null)
        {
            var open = await _servicerStatementService.ListReviewsAsync(ct).ConfigureAwait(false);
            foreach (var review in open.Where(review =>
                (review.Prior is null || review.Prior.Status == ServicerStatementRowStatus.Applied) &&
                InSelectedBook(ledgerBookId, review.SourceBindingId, review.SourceAccountId)))
            {
                var id = review.Proposed.LoanId ?? Guid.Empty;
                closeBlockers.Add(new DirectLendingOperationsCloseBlockerDto(
                    id, portfolio.Loans.FirstOrDefault(loan => loan.LoanId == id)?.FacilityName ?? "Servicer statements",
                    "ServicerRemittanceReview", "Critical",
                    $"{review.Status}. {review.Proposed.Identity?.NextAction}",
                    $"/api/loans/servicer-statements/reviews/{review.ReviewId:D}"));
            }
        }

        var status = closeBlockers.Any(static blocker => IsCritical(blocker.Severity))
            ? "Blocked"
            : closeBlockers.Count > 0 || exceptionRows.Count > 0
                ? "ReviewRequired"
                : "Ready";

        var detail = status == "Ready"
            ? "Direct lending operations have no active close blockers."
            : $"{closeBlockers.Count.ToString(CultureInfo.InvariantCulture)} close blocker(s) require review across {portfolio.TotalLoans.ToString(CultureInfo.InvariantCulture)} loan(s).";

        return new DirectLendingOperationsReadModelDto(
            DateTimeOffset.UtcNow,
            status,
            detail,
            healthRows,
            collateralRows.OrderBy(static row => row.CoverageRatio).ThenBy(static row => row.FacilityName, StringComparer.OrdinalIgnoreCase).ToArray(),
            postureRows,
            calendarRows.OrderBy(static row => row.DueDate).ThenBy(static row => row.FacilityName, StringComparer.OrdinalIgnoreCase).ToArray(),
            evidenceRows,
            journalRows,
            exceptionRows,
            closeBlockers,
            servicerStatementRows,
            ledgerBookId);
    }

    private async Task<IReadOnlyList<DirectLendingOperationsServicerStatementDto>> BuildServicerStatementRowsAsync(
        Guid? ledgerBookId, ICollection<DirectLendingOperationsCloseBlockerDto> closeBlockers, CancellationToken ct)
    {
        if (_servicerStatementService is null)
        {
            return [];
        }

        var batches = await _servicerStatementService.ListBatchesAsync(ct).ConfigureAwait(false);
        var visible = batches.Where(batch =>
            (batch.Kind == ServicerStatementKind.Position && _sourcePolicy?.IsConfigured != true) ||
            InSelectedBook(ledgerBookId, batch.SourceBindingId, batch.SourceAccountId));
        var rows = new List<DirectLendingOperationsServicerStatementDto>();
        foreach (var batch in visible)
        {
            var hardIssues = batch.Issues.Where(static issue =>
                issue.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
                issue.Severity.Equals("Critical", StringComparison.OrdinalIgnoreCase)).ToArray();
            var exceptionCount = hardIssues.Length;
            var detail = exceptionCount > 0
                ? $"{exceptionCount.ToString(CultureInfo.InvariantCulture)} hard issue(s), {batch.UnmappedRowCount.ToString(CultureInfo.InvariantCulture)} unmapped row(s), {batch.ReadyToApplyRowCount.ToString(CultureInfo.InvariantCulture)} ready to apply."
                : $"{batch.RowCount.ToString(CultureInfo.InvariantCulture)} row(s), {batch.ReadyToApplyRowCount.ToString(CultureInfo.InvariantCulture)} ready to apply, {batch.AppliedRowCount.ToString(CultureInfo.InvariantCulture)} applied.";
            // The browser and desktop close blockers both present this shared detail.
            var reasons = hardIssues.Select(issue => $"{issue.IssueCode} {issue.Message}");
            var actions = batch.Rows.Select(candidate => candidate.Identity?.NextAction).OfType<string>()
                .Where(action => !string.IsNullOrWhiteSpace(action))
                .Except(hardIssues.Select(issue => issue.Message), StringComparer.Ordinal);
            detail = string.Join(" ", reasons.Concat(actions).Distinct(StringComparer.Ordinal).Prepend(detail));
            var row = new DirectLendingOperationsServicerStatementDto(
                batch.BatchId ?? Guid.Empty,
                batch.Kind,
                batch.ServicerName,
                batch.StatementDate,
                batch.Status,
                batch.RowCount,
                batch.UnmappedRowCount,
                exceptionCount,
                batch.ReadyToApplyRowCount,
                batch.AppliedRowCount,
                batch.EvidenceRoute ?? "/api/loans/servicer-statements",
                detail);
            rows.Add(row);

            // A superseded row remains rejected in the historical batch, but its approved
            // replacement resolved that issue. Other errors in the same batch still block.
            var superseded = batch.Rows.Where(candidate => candidate.Identity?.Disposition == "Superseded")
                .Select(candidate => candidate.RowId).ToHashSet(StringComparer.Ordinal);
            var unresolved = hardIssues.Any(issue => issue.IssueCode != "servicer-statement.superseded" &&
                !(issue.IssueCode == "servicer-statement.loan-number-removed" &&
                  issue.RowId is string rowId && superseded.Contains(rowId)));
            if (unresolved || row.UnmappedRowCount > 0)
                closeBlockers.Add(new DirectLendingOperationsCloseBlockerDto(
                    Guid.Empty, "Servicer statements", "ServicerStatement", unresolved ? "Critical" : "Warning",
                    row.Detail, row.EvidenceRoute));
        }

        return rows;
    }

    private bool InSelectedBook(Guid? bookId, string? bindingId, string? accountId)
        => !bookId.HasValue || _sourcePolicy?.Resolve(bindingId, accountId)?.LedgerBookId == bookId;

    private static DirectLendingOperationsLoanHealthDto BuildLoanHealth(LoanSummaryDto loan, Guid? securityId)
    {
        var isAtRisk = loan.Status is LoanStatus.Defaulted or LoanStatus.NonPerforming or LoanStatus.Workout;
        var hasStaleAccrual = loan.LastAccrualDate is null && loan.PrincipalOutstanding > 0m;
        var status = isAtRisk ? "Blocked" : hasStaleAccrual ? "ReviewRequired" : "Ready";
        var detail = isAtRisk
            ? $"Loan is {loan.Status}; review workout, covenant, and collateral posture."
            : hasStaleAccrual
                ? "No retained accrual date is available for an outstanding loan."
                : "Loan servicing posture has retained accrual and payment context.";
        return new DirectLendingOperationsLoanHealthDto(
            loan.LoanId,
            loan.FacilityName,
            loan.BorrowerName,
            loan.Status,
            loan.BaseCurrency,
            loan.CommitmentAmount,
            loan.PrincipalOutstanding,
            loan.InterestAccruedUnpaid,
            loan.PenaltyAccruedUnpaid,
            loan.MaturityDate,
            loan.LastAccrualDate,
            loan.LastPaymentDate,
            status,
            detail,
            LoanRoute(loan.LoanId),
            securityId);
    }

    private static DirectLendingOperationsCollateralCoverageDto BuildCollateralCoverage(
        LoanSummaryDto loan,
        LoanServicingStateDto? servicing)
    {
        var principal = loan.PrincipalOutstanding;
        var collateral = servicing?.Collateral ?? [];
        var otherCurrency = collateral.Where(item => item.Currency != loan.BaseCurrency).ToArray();
        // Collateral in another currency cannot be measured against this principal without an
        // exchange rate, so it neither adds to coverage nor is ignored: the row asks for review.
        var collateralValue = collateral.Where(item => item.Currency == loan.BaseCurrency).Sum(static item => item.EstimatedValue);
        var ratio = principal == 0m ? (collateralValue > 0m ? 999m : 0m) : collateralValue / principal;
        var status = principal == 0m
            ? "Ready"
            : collateralValue <= 0m
                ? otherCurrency.Length > 0 ? "ReviewRequired" : "Blocked"
                : ratio < 1m
                    ? "ReviewRequired"
                    : "Ready";
        var detail = collateralValue <= 0m
            ? "No retained collateral value covers the outstanding principal."
            : $"Collateral coverage is {ratio:P1} against outstanding principal.";
        if (otherCurrency.Length > 0)
        {
            var amounts = otherCurrency
                .GroupBy(static item => item.Currency)
                .OrderBy(static group => group.Key)
                .Select(static group => string.Create(CultureInfo.InvariantCulture, $"{group.Key} {group.Sum(static item => item.EstimatedValue):#,##0.00}"));
            detail = $"{(collateralValue <= 0m ? $"No retained collateral is valued in {loan.BaseCurrency}." : detail)} Collateral valued in other currencies ({string.Join(", ", amounts)}) is not converted and is not counted in coverage.";
        }

        return new DirectLendingOperationsCollateralCoverageDto(
            loan.LoanId,
            loan.FacilityName,
            principal,
            collateralValue,
            ratio,
            status,
            detail,
            $"{LoanRoute(loan.LoanId)}/collateral");
    }

    private static DirectLendingOperationsStatusPostureDto BuildStatusPosture(
        LoanSummaryDto loan,
        LoanContractDetailDto? contract,
        LoanServicingStateDto? servicing)
    {
        var covenants = contract?.CurrentTerms.CovenantsJson;
        var covenantStatus = string.IsNullOrWhiteSpace(covenants) ? "No retained covenants" : "Covenants retained";
        var restructurePosture = loan.Status is LoanStatus.Workout or LoanStatus.Defaulted or LoanStatus.NonPerforming
            ? "Workout review required"
            : "No restructure blocker";
        return new DirectLendingOperationsStatusPostureDto(
            loan.LoanId,
            loan.FacilityName,
            loan.Status,
            covenantStatus,
            servicing?.IsPikToggled ?? false,
            contract?.CurrentTerms.AmortizationType ?? AmortizationType.Bullet,
            restructurePosture,
            $"{loan.Status} loan with {covenantStatus.ToLowerInvariant()} and {restructurePosture.ToLowerInvariant()}.",
            LoanRoute(loan.LoanId),
            contract?.CurrentTerms.SecurityMasterReference?.SecurityId);
    }

    private static IEnumerable<DirectLendingOperationsCalendarItemDto> BuildServicingCalendar(
        LoanSummaryDto loan,
        LoanContractDetailDto? contract,
        LoanServicingStateDto? servicing)
    {
        yield return new DirectLendingOperationsCalendarItemDto(
            loan.LoanId,
            loan.FacilityName,
            "Maturity",
            loan.MaturityDate,
            loan.MaturityDate < DateOnly.FromDateTime(DateTime.UtcNow) ? "Blocked" : "Scheduled",
            "Contractual maturity date.",
            LoanRoute(loan.LoanId));

        if (servicing?.LastAccrualDate is DateOnly accrualDate)
        {
            yield return new DirectLendingOperationsCalendarItemDto(
                loan.LoanId,
                loan.FacilityName,
                "Last accrual",
                accrualDate,
                "Complete",
                "Most recent retained accrual date.",
                $"{LoanRoute(loan.LoanId)}/projections/accruals");
        }
        else if (loan.PrincipalOutstanding > 0m)
        {
            yield return new DirectLendingOperationsCalendarItemDto(
                loan.LoanId,
                loan.FacilityName,
                "Accrual",
                contract?.EffectiveDate ?? loan.OriginationDate,
                "ReviewRequired",
                "Outstanding loan has no retained accrual date.",
                $"{LoanRoute(loan.LoanId)}/projections/accruals");
        }
    }

    private static IEnumerable<DirectLendingOperationsEvidenceItemDto> BuildEvidenceRows(
        LoanSummaryDto loan,
        LoanContractDetailDto? contract,
        LoanServicingStateDto? servicing,
        IReadOnlyList<JournalEntryDto> journals,
        IReadOnlyList<ReconciliationRunDto> runs,
        IReadOnlyList<ProjectionRunDto> projections)
    {
        yield return new DirectLendingOperationsEvidenceItemDto(
            loan.LoanId,
            loan.FacilityName,
            "Contract",
            contract is null ? "Contract unavailable" : $"Terms v{contract.CurrentTermsVersion.ToString(CultureInfo.InvariantCulture)}",
            contract is null ? "Blocked" : "Ready",
            LoanRoute(loan.LoanId));
        yield return new DirectLendingOperationsEvidenceItemDto(
            loan.LoanId,
            loan.FacilityName,
            "Collateral",
            $"{(servicing?.Collateral?.Count ?? 0).ToString(CultureInfo.InvariantCulture)} collateral item(s)",
            servicing?.Collateral is { Count: > 0 } ? "Ready" : "ReviewRequired",
            $"{LoanRoute(loan.LoanId)}/collateral");
        yield return new DirectLendingOperationsEvidenceItemDto(
            loan.LoanId,
            loan.FacilityName,
            "Journals",
            $"{journals.Count.ToString(CultureInfo.InvariantCulture)} journal(s)",
            journals.Count > 0 ? "Ready" : "ReviewRequired",
            $"{LoanRoute(loan.LoanId)}/journals");
        yield return new DirectLendingOperationsEvidenceItemDto(
            loan.LoanId,
            loan.FacilityName,
            "Reconciliation",
            $"{runs.Count.ToString(CultureInfo.InvariantCulture)} run(s)",
            runs.Count > 0 ? "Ready" : "ReviewRequired",
            $"{LoanRoute(loan.LoanId)}/reconciliation-runs");
        yield return new DirectLendingOperationsEvidenceItemDto(
            loan.LoanId,
            loan.FacilityName,
            "Projection",
            $"{projections.Count.ToString(CultureInfo.InvariantCulture)} projection run(s)",
            projections.Count > 0 ? "Ready" : "ReviewRequired",
            $"{LoanRoute(loan.LoanId)}/projections");
    }

    private static DirectLendingOperationsJournalPostureDto BuildJournalPosture(
        LoanSummaryDto loan,
        IReadOnlyList<JournalEntryDto> journals)
    {
        var draftCount = journals.Count(static journal => journal.Status == JournalEntryStatus.Draft);
        var postedCount = journals.Count(static journal => journal.Status == JournalEntryStatus.Posted);
        var status = draftCount > 0 ? "ReviewRequired" : postedCount > 0 ? "Ready" : "ReviewRequired";
        var detail = journals.Count == 0
            ? "No retained direct-lending journals exist for this loan."
            : $"{draftCount.ToString(CultureInfo.InvariantCulture)} draft and {postedCount.ToString(CultureInfo.InvariantCulture)} posted journal(s).";
        return new DirectLendingOperationsJournalPostureDto(
            loan.LoanId,
            loan.FacilityName,
            draftCount,
            postedCount,
            status,
            detail,
            $"{LoanRoute(loan.LoanId)}/journals");
    }

    /// <summary>Largest difference treated as rounding between a servicing balance and its control account.</summary>
    public const decimal SubledgerTieOutTolerance = 0.01m;

    /// <summary>
    /// Compares a loan's servicing balances (the subledger) with the net debit balance of its
    /// general-ledger control accounts and reports each difference beyond rounding as a close
    /// blocker. A loan with no general-ledger lines is left to the journal-evidence blocker.
    /// Differences are warnings, not critical: receipts recorded before payments were split by
    /// allocation post to a clearing account and legitimately leave a difference to review.
    /// </summary>
    public static IReadOnlyList<DirectLendingOperationsCloseBlockerDto> BuildSubledgerTieOutBlockers(
        Guid loanId,
        string facilityName,
        LoanServicingStateDto servicing,
        IReadOnlyList<LedgerEntry> generalLedgerLines)
    {
        ArgumentNullException.ThrowIfNull(servicing);
        ArgumentNullException.ThrowIfNull(generalLedgerLines);
        if (generalLedgerLines.Count == 0)
        {
            return [];
        }

        var controls = new (string Account, string Label, decimal Subledger)[]
        {
            ("LoanPrincipal", "principal outstanding", servicing.Balances.PrincipalOutstanding),
            ("AccruedInterestReceivable", "accrued interest", servicing.Balances.InterestAccruedUnpaid),
            ("PikInterestReceivable", "accrued PIK interest", servicing.PikInterestAccruedUnpaid),
        };

        var blockers = new List<DirectLendingOperationsCloseBlockerDto>();
        foreach (var (account, label, subledger) in controls)
        {
            var generalLedger = generalLedgerLines
                .Where(line => string.Equals(line.Account.Name, account, StringComparison.OrdinalIgnoreCase))
                .Sum(static line => line.Debit - line.Credit);
            var difference = subledger - generalLedger;
            if (Math.Abs(difference) <= SubledgerTieOutTolerance)
            {
                continue;
            }

            blockers.Add(new DirectLendingOperationsCloseBlockerDto(
                loanId,
                facilityName,
                "SubledgerTieOut",
                "Warning",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Servicing {label} {subledger:0.00} does not tie to general-ledger {account} {generalLedger:0.00} (difference {difference:0.00})."),
                $"{LoanRoute(loanId)}/journals"));
        }

        return blockers;
    }

    private static IEnumerable<DirectLendingOperationsCloseBlockerDto> BuildCloseBlockers(
        LoanSummaryDto loan,
        LoanContractDetailDto? contract,
        LoanServicingStateDto? servicing,
        IReadOnlyList<JournalEntryDto> journals,
        IReadOnlyList<ReconciliationRunDto> runs,
        Guid? ledgerBookId,
        IReadOnlyList<JournalEntryDto> unscopedJournals)
    {
        if (contract is null)
        {
            yield return new(loan.LoanId, loan.FacilityName, "Contract", "Critical", "Loan contract detail is unavailable.", LoanRoute(loan.LoanId));
        }

        if (loan.PrincipalOutstanding > 0m && (servicing?.Collateral?.Count ?? 0) == 0)
        {
            yield return new(loan.LoanId, loan.FacilityName, "Collateral", "Warning", "Outstanding principal has no retained collateral evidence.", $"{LoanRoute(loan.LoanId)}/collateral");
        }

        if (journals.Count == 0)
        {
            yield return new(loan.LoanId, loan.FacilityName, "JournalEvidence", "Warning", "No retained direct-lending journal evidence is available.", $"{LoanRoute(loan.LoanId)}/journals");
        }

        if (ledgerBookId.HasValue &&
            unscopedJournals.Count > 0 &&
            journals.Count == 0)
        {
            yield return new(
                loan.LoanId,
                loan.FacilityName,
                "LedgerBookScope",
                "Critical",
                $"Retained direct-lending journals do not identify selected ledger book {ledgerBookId.Value:D}.",
                $"{LoanRoute(loan.LoanId)}/journals?ledgerBookId={ledgerBookId.Value:D}");
        }

        if (runs.Count == 0)
        {
            yield return new(loan.LoanId, loan.FacilityName, "Reconciliation", "Warning", "No retained direct-lending reconciliation run is available.", $"{LoanRoute(loan.LoanId)}/reconciliation-runs");
        }
    }

    private static IReadOnlyList<JournalEntryDto> FilterJournalsByLedgerBook(
        IReadOnlyList<JournalEntryDto> journals,
        Guid? ledgerBookId)
    {
        if (!ledgerBookId.HasValue)
        {
            return journals;
        }

        return journals
            .Where(journal => journal.Lines.Any(line => ReferencesLedgerBook(line.DimensionsJson, ledgerBookId.Value)))
            .ToArray();
    }

    private static bool ReferencesLedgerBook(string? dimensionsJson, Guid ledgerBookId)
    {
        if (string.IsNullOrWhiteSpace(dimensionsJson))
        {
            return false;
        }

        var expected = ledgerBookId.ToString("D");
        var compactExpected = ledgerBookId.ToString("N");

        try
        {
            using var document = JsonDocument.Parse(dimensionsJson);
            return ReferencesLedgerBook(document.RootElement, expected, compactExpected);
        }
        catch (JsonException)
        {
            return dimensionsJson.Contains(expected, StringComparison.OrdinalIgnoreCase) ||
                   dimensionsJson.Contains(compactExpected, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool ReferencesLedgerBook(JsonElement element, string expected, string compactExpected)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsLedgerBookProperty(property.Name) &&
                        property.Value.ValueKind == JsonValueKind.String &&
                        ReferencesExpectedBook(property.Value.GetString(), expected, compactExpected))
                    {
                        return true;
                    }

                    if (ReferencesLedgerBook(property.Value, expected, compactExpected))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                return element.EnumerateArray().Any(item => ReferencesLedgerBook(item, expected, compactExpected));
            case JsonValueKind.String:
                return ReferencesExpectedBook(element.GetString(), expected, compactExpected);
            default:
                return false;
        }
    }

    private static bool IsLedgerBookProperty(string propertyName)
        => propertyName.Equals("ledgerBookId", StringComparison.OrdinalIgnoreCase) ||
           propertyName.Equals("ledgerBook", StringComparison.OrdinalIgnoreCase) ||
           propertyName.Equals("bookId", StringComparison.OrdinalIgnoreCase);

    private static bool ReferencesExpectedBook(string? value, string expected, string compactExpected)
        => !string.IsNullOrWhiteSpace(value) &&
           (value.Contains(expected, StringComparison.OrdinalIgnoreCase) ||
            value.Contains(compactExpected, StringComparison.OrdinalIgnoreCase));

    private static DirectLendingOperationsReconciliationExceptionDto BuildExceptionRow(
        ReconciliationExceptionDto exception,
        LoanSummaryDto? loan)
    {
        var loanId = loan?.LoanId ?? Guid.Empty;
        var facility = loan?.FacilityName ?? "Unmapped loan";
        return new DirectLendingOperationsReconciliationExceptionDto(
            exception.ExceptionId,
            loanId,
            facility,
            exception.ExceptionType,
            0m,
            exception.Status,
            exception.AssignedTo ?? "Unassigned",
            $"{exception.Severity} reconciliation exception created {exception.CreatedAt:u}.",
            $"/api/reconciliation/exceptions/{exception.ExceptionId:D}");
    }

    private static bool IsResolved(string status)
        => status.Contains("resolved", StringComparison.OrdinalIgnoreCase) ||
           status.Contains("dismissed", StringComparison.OrdinalIgnoreCase);

    private static bool IsCritical(string severity)
        => severity.Contains("critical", StringComparison.OrdinalIgnoreCase) ||
           severity.Contains("block", StringComparison.OrdinalIgnoreCase);

    private static int RankLoanStatus(LoanStatus status) => status switch
    {
        LoanStatus.Defaulted => 5,
        LoanStatus.NonPerforming => 4,
        LoanStatus.Workout => 3,
        LoanStatus.Suspended => 2,
        LoanStatus.Active => 1,
        _ => 0
    };

    private static string LoanRoute(Guid loanId) => $"/api/loans/{loanId:D}";
}
