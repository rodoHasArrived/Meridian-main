using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Integrity;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Previews and imports servicer statement batches and applies selected rows to loan servicing.
/// </summary>
public sealed class DirectLendingServicerStatementService : IDirectLendingServicerStatementService
{
    private const string ApplyOutcomeUnknownCode = "servicer-statement.apply-outcome-unknown";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IDirectLendingService _directLendingService;

    private readonly IServicerStatementBatchStore _store;

    // Lock-ordering invariant:
    //   * _mutationGate serialises every import, apply and loan-number removal for their whole
    //     duration, including the servicing commands and the store writes. It is what makes "check
    //     the row has not been imported or applied, then import or apply it" one step.
    //   * _gate guards the in-memory copy of the retained state below. Critical sections under
    //     _gate stay purely in-memory and synchronous: never await, and never call a collaborator
    //     while holding it.
    //   * Order is always _mutationGate, then _gate. Reads take _gate only.
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ServicerStatementBatchRecord> _batches = new();
    private readonly HashSet<string> _importedRowHashes = new(StringComparer.Ordinal);
    private readonly List<ServicerLoanNumberDto> _loanNumbers = [];
    private volatile bool _loaded;

    /// <param name="store">
    /// Where imported batches, apply attempts and servicer loan numbers are retained. Without one
    /// they are kept for the lifetime of the process only.
    /// </param>
    public DirectLendingServicerStatementService(IDirectLendingService directLendingService, IServicerStatementBatchStore? store = null)
    {
        _directLendingService = directLendingService;
        _store = store ?? new InMemoryServicerStatementBatchStore();
    }

    /// <summary>
    /// Reads the retained history once. A history that cannot be read is an error on every call:
    /// serving an empty one would re-open imported rows to a second import and application.
    /// </summary>
    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (_loaded)
        {
            return;
        }

        await _loadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            var state = await _store.LoadAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                foreach (var record in state.Batches)
                {
                    if (record.Batch.BatchId is not Guid batchId)
                    {
                        continue;
                    }

                    _batches[batchId] = record with { ApplyAttempts = record.ApplyAttempts ?? [] };
                    foreach (var row in record.Batch.Rows)
                    {
                        _importedRowHashes.Add(row.RowHash);
                    }
                }

                _loanNumbers.AddRange(state.LoanNumbers);
            }

            _loaded = true;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task<ServicerStatementPreviewDto> PreviewAsync(ServicerStatementImportRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);

        var rows = await NormalizeRowsAsync(request, ct).ConfigureAwait(false);
        var mappedRows = new List<ServicerStatementRowDto>(rows.Count);
        var issues = new List<ServicerStatementValidationIssueDto>();
        var portfolio = await _directLendingService.GetPortfolioSummaryAsync(ct).ConfigureAwait(false);
        var contractByLoan = new Dictionary<Guid, LoanContractDetailDto>();
        // Each reference keeps every loan that carries it. One borrower commonly has several
        // facilities, so a reference is only an identification when it names exactly one loan.
        var loansBySecurityId = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var loansBySymbol = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        var loansByBorrower = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        var loansByFacility = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);

        foreach (var loan in portfolio.Loans)
        {
            ct.ThrowIfCancellationRequested();
            var contract = await _directLendingService.GetLoanAsync(loan.LoanId, ct).ConfigureAwait(false);
            if (contract is null)
            {
                continue;
            }

            contractByLoan[loan.LoanId] = contract;
            if (contract.CurrentTerms.SecurityMasterReference is { } security && security.SecurityId != Guid.Empty)
            {
                IndexLoanReference(loansBySecurityId, security.SecurityId.ToString("D"), loan.LoanId);
            }
            IndexLoanReference(loansByBorrower, contract.Borrower.BorrowerName, loan.LoanId);
            IndexLoanReference(loansByFacility, contract.FacilityName, loan.LoanId);
            IndexLoanReference(loansBySymbol, contract.CurrentTerms.SecurityMasterReference?.Symbol, loan.LoanId);
        }

        // Numbers this servicer has already used for a loan. A number is one more reference: it
        // must agree with the row's other references like any of them.
        var loansByServicerNumber = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var known in _loanNumbers)
            {
                if (string.Equals(known.ServicerName.Trim(), request.ServicerName?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    contractByLoan.ContainsKey(known.LoanId))
                {
                    IndexLoanReference(loansByServicerNumber, known.ServicerLoanNumber, known.LoanId);
                }
            }
        }

        foreach (var row in rows)
        {
            var rowIssues = new List<ServicerStatementValidationIssueDto>(row.Issues ?? []);
            var resolution = ResolveLoan(row, contractByLoan, loansBySecurityId, loansBySymbol, loansByBorrower, loansByFacility, loansByServicerNumber);
            var loanId = rowIssues.Any(IsHardIssue) ? null : resolution.LoanId;
            var contract = loanId is Guid id && contractByLoan.TryGetValue(id, out var resolvedContract) ? resolvedContract : null;
            var status = row.Status;

            if (rowIssues.Any(IsHardIssue))
            {
                status = ServicerStatementRowStatus.Rejected;
            }
            else if (loanId is null)
            {
                status = ServicerStatementRowStatus.Unmapped;
                rowIssues.Add(resolution.Outcome switch
                {
                    LoanResolutionOutcome.UnknownSecurityId => Issue(
                        "servicer-statement.security-id-unknown", "Error",
                        "No Direct Lending contract carries the supplied security id.", row.RowId, "securityId"),
                    LoanResolutionOutcome.UnknownLoanId => Issue(
                        "servicer-statement.loan-id-unknown",
                        "Error",
                        "Row names a loan id that is not a Direct Lending loan. Its other references were not used in its place.",
                        row.RowId,
                        "loanId"),
                    LoanResolutionOutcome.Conflicting => Issue(
                        "servicer-statement.loan-reference-conflict",
                        "Error",
                        $"Row references disagree about the loan ({resolution.Detail}). Correct the row so every reference names the same loan.",
                        row.RowId,
                        "loanId"),
                    LoanResolutionOutcome.Ambiguous => Issue(
                        "servicer-statement.loan-ambiguous",
                        "Error",
                        $"Row references match {resolution.CandidateCount} loans ({resolution.Detail}). Add the loan id, security symbol or facility name that singles one out.",
                        row.RowId,
                        "loanId"),
                    _ => Issue("servicer-statement.loan-unmapped", "Error", "Row does not resolve to a Direct Lending loan.", row.RowId, "loanId")
                });
            }

            else if (!string.IsNullOrWhiteSpace(row.SecuritySymbol) && !loansBySymbol.ContainsKey(row.SecuritySymbol.Trim()))
            {
                // The row resolved on its other references, but it names a security no loan
                // carries. That is worth a reviewer's eye before the row is applied.
                rowIssues.Add(Issue(
                    "servicer-statement.security-symbol-unrecognised",
                    "Warning",
                    "Row names a security symbol no Direct Lending loan carries; it was matched on its other references.",
                    row.RowId,
                    "securitySymbol"));
            }

            if (row.StatementDate is DateOnly rowStatementDate && rowStatementDate != request.StatementDate)
            {
                rowIssues.Add(Issue("servicer-statement.statement-date-mismatch", "Warning", "Row statement date differs from the batch statement date.", row.RowId, "statementDate"));
            }

            if (row.Currency is { } currency && contract is not null && currency != contract.CurrentTerms.BaseCurrency)
            {
                status = ServicerStatementRowStatus.Rejected;
                rowIssues.Add(Issue("servicer-statement.currency-mismatch", "Error", "Row currency does not match the loan base currency.", row.RowId, "currency"));
            }

            if (request.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed && row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed)
            {
                if ((row.GrossAmount ?? 0m) <= 0m)
                {
                    status = ServicerStatementRowStatus.Rejected;
                    rowIssues.Add(Issue("servicer-statement.amount-missing", "Error", "Remittance rows require a positive gross amount.", row.RowId, "grossAmount"));
                }
                else if (status == ServicerStatementRowStatus.Mapped && rowIssues.All(static issue => !IsHardIssue(issue)))
                {
                    status = ServicerStatementRowStatus.ReadyToApply;
                }
            }

            if (string.IsNullOrWhiteSpace(row.FundAccountId ?? request.FundAccountId))
            {
                rowIssues.Add(Issue("servicer-statement.fund-account-unmapped", "Warning", "Row has no mapped fund account.", row.RowId, "fundAccountId"));
            }

            if ((row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed) &&
                string.IsNullOrWhiteSpace(row.CashAccountId ?? request.CashAccountId))
            {
                rowIssues.Add(Issue("servicer-statement.cash-account-unmapped", "Warning", "Remittance row has no mapped cash account.", row.RowId, "cashAccountId"));
            }

            lock (_gate)
            {
                if (_importedRowHashes.Contains(row.RowHash))
                {
                    status = ServicerStatementRowStatus.Duplicate;
                    rowIssues.Add(Issue("servicer-statement.duplicate-row", "Error", "The same servicer row hash has already been imported.", row.RowId, "rowHash"));
                }
            }

            var securityId = contract?.CurrentTerms.SecurityMasterReference?.SecurityId ?? row.SecurityId;
            var symbol = contract?.CurrentTerms.SecurityMasterReference?.Symbol ?? row.SecuritySymbol;
            var normalized = row with
            {
                Status = status,
                LoanId = loanId,
                SecurityId = securityId,
                SecuritySymbol = symbol,
                FundAccountId = row.FundAccountId ?? request.FundAccountId,
                CashAccountId = row.CashAccountId ?? request.CashAccountId,
                StatementDate = row.StatementDate ?? request.StatementDate,
                Issues = rowIssues,
                EvidenceRoute = row.EvidenceRoute
            };
            mappedRows.Add(normalized);
            issues.AddRange(rowIssues);
        }

        RefuseInconsistentServicerNumbers(mappedRows, issues, loansByServicerNumber);
        RefuseRepeatedRowIds(mappedRows, issues);

        return BuildPreview(null, request, ComputeHash(request.RawPayload ?? JsonSerializer.Serialize(request.Rows ?? [], JsonOptions)), mappedRows, issues);
    }

    /// <summary>
    /// A row is applied, and its outcome retained, by its row id. Two rows sharing an id could not
    /// be told apart: applying one would mark both applied. Every row carrying a repeated id is
    /// refused.
    /// </summary>
    private static void RefuseRepeatedRowIds(List<ServicerStatementRowDto> rows, List<ServicerStatementValidationIssueDto> issues)
    {
        var repeated = rows
            .GroupBy(static row => row.RowId, StringComparer.Ordinal)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!repeated.Contains(row.RowId))
            {
                continue;
            }

            var issue = Issue(
                "servicer-statement.row-id-repeated",
                "Error",
                $"Row id '{row.RowId}' appears on more than one row. Each row needs its own id.",
                row.RowId,
                "rowId");
            rows[index] = row with { Status = ServicerStatementRowStatus.Rejected, Issues = [.. row.Issues ?? [], issue] };
            issues.Add(issue);
        }
    }

    /// <summary>
    /// A servicer loan number seen for the first time must name one loan within the file. Rows that
    /// carry the same new number but identify different loans are refused, so the file cannot
    /// establish the number for either.
    /// </summary>
    private static void RefuseInconsistentServicerNumbers(
        List<ServicerStatementRowDto> rows,
        List<ServicerStatementValidationIssueDto> issues,
        IReadOnlyDictionary<string, HashSet<Guid>> knownNumbers)
    {
        var inconsistent = rows
            .Where(row => row.LoanId.HasValue && !string.IsNullOrWhiteSpace(row.ServicerLoanNumber) && !knownNumbers.ContainsKey(row.ServicerLoanNumber.Trim()))
            .GroupBy(static row => row.ServicerLoanNumber!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Select(static row => row.LoanId).Distinct().Count() > 1)
            .SelectMany(static group => group.Select(static row => row.RowId))
            .ToHashSet(StringComparer.Ordinal);
        if (inconsistent.Count == 0)
        {
            return;
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (!inconsistent.Contains(row.RowId))
            {
                continue;
            }

            var issue = Issue(
                "servicer-statement.servicer-loan-number-inconsistent",
                "Error",
                $"Servicer loan number '{row.ServicerLoanNumber!.Trim()}' appears on rows that identify different loans.",
                row.RowId,
                "servicerLoanNumber");
            rows[index] = row with { Status = ServicerStatementRowStatus.Rejected, Issues = [.. row.Issues ?? [], issue] };
            issues.Add(issue);
        }
    }

    public async Task<ServicerStatementImportResultDto> ImportAsync(ServicerStatementImportRequestDto request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);

        // The duplicate check in the preview and the recording of the batch are one step, so two
        // imports of the same file cannot both pass the check.
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var preview = await PreviewAsync(request, ct).ConfigureAwait(false);
            if (preview.Issues.Any(IsHardIssue))
            {
                return new ServicerStatementImportResultDto(Guid.Empty, "Rejected", string.Empty, preview);
            }

            var batch = await _directLendingService.CreateServicerReportBatchAsync(
                ToServicerReportBatchRequest(request, preview),
                metadata,
                ct).ConfigureAwait(false);

            var evidenceRoute = $"/api/loans/servicer-statements/{batch.ServicerReportBatchId:D}";
            var rows = preview.Rows
                .Select(row => row with { EvidenceRoute = $"{evidenceRoute}/rows#row-{Uri.EscapeDataString(row.RowId)}" })
                .ToArray();
            var imported = BuildPreview(batch.ServicerReportBatchId, request, preview.RawPayloadHash, rows, preview.Issues) with
            {
                Status = "Imported",
                EvidenceRoute = evidenceRoute
            };
            var record = new ServicerStatementBatchRecord(imported, []);

            // The first imported row to carry a servicer loan number establishes it for the loan
            // the row identified by its other references.
            ServicerLoanNumberDto[] established;
            lock (_gate)
            {
                established = rows
                    .Where(row => row.LoanId.HasValue && !string.IsNullOrWhiteSpace(row.ServicerLoanNumber) &&
                                  !_loanNumbers.Any(known => ServicerStatementStateChanges.SameNumber(known, request.ServicerName, row.ServicerLoanNumber)))
                    .GroupBy(static row => row.ServicerLoanNumber!.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Select(group => new ServicerLoanNumberDto(
                        (request.ServicerName ?? string.Empty).Trim(),
                        group.Key,
                        group.First().LoanId!.Value,
                        batch.ServicerReportBatchId,
                        group.First().RowId,
                        batch.ReceivedAt))
                    .ToArray();

                // Recorded in memory before the store write: if the write fails the import is
                // reported as failed, but these rows are still refused for the life of the process.
                _batches[batch.ServicerReportBatchId] = record;
                foreach (var row in rows)
                {
                    _importedRowHashes.Add(row.RowHash);
                }

                _loanNumbers.AddRange(established);
            }

            // The servicer report batch exists, so its history is retained even if the caller has
            // gone away: losing it would let the same file be imported again after a restart.
            await _store.SaveBatchAsync(record, established, CancellationToken.None).ConfigureAwait(false);
            return new ServicerStatementImportResultDto(batch.ServicerReportBatchId, "Imported", evidenceRoute, imported);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<ServicerStatementPreviewDto?> GetBatchAsync(Guid batchId, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            return _batches.TryGetValue(batchId, out var record) ? Present(record) : null;
        }
    }

    public async Task<IReadOnlyList<ServicerStatementRowDto>> GetRowsAsync(Guid batchId, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            return _batches.TryGetValue(batchId, out var record) ? Present(record).Rows : [];
        }
    }

    public async Task<IReadOnlyList<ServicerStatementPreviewDto>> ListBatchesAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            return _batches.Values
                .Select(Present)
                .OrderByDescending(static batch => batch.StatementDate)
                .ThenBy(static batch => batch.ServicerName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public async Task<IReadOnlyList<ServicerLoanNumberDto>> ListServicerLoanNumbersAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        lock (_gate)
        {
            return _loanNumbers
                .OrderBy(static known => known.ServicerName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static known => known.ServicerLoanNumber, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public async Task<bool> RemoveServicerLoanNumberAsync(string servicerName, string servicerLoanNumber, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(servicerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(servicerLoanNumber);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = await _store.RemoveLoanNumberAsync(servicerName, servicerLoanNumber, ct).ConfigureAwait(false);
            ServicerStatementBatchRecord[] affected;
            lock (_gate)
            {
                _loanNumbers.RemoveAll(known => ServicerStatementStateChanges.SameNumber(known, servicerName, servicerLoanNumber));

                // A number is removed because it named the wrong loan. Rows already imported under
                // it still point at that loan, so the ones not yet applied are held back.
                affected = !removed
                    ? []
                    : _batches.Values
                        .Where(record => string.Equals(record.Batch.ServicerName?.Trim(), servicerName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                                         record.Batch.Rows.Any(row => CarriesRemovedNumber(row, servicerLoanNumber)))
                        .ToArray();
            }

            foreach (var record in affected)
            {
                var added = new List<ServicerStatementValidationIssueDto>();
                var rows = record.Batch.Rows
                    .Select(row =>
                    {
                        if (!CarriesRemovedNumber(row, servicerLoanNumber))
                        {
                            return row;
                        }

                        var issue = Issue(
                            "servicer-statement.loan-number-removed",
                            "Error",
                            $"Servicer loan number '{row.ServicerLoanNumber!.Trim()}' was removed after this row was imported. The loan it was matched to may be wrong; import the row again to apply it.",
                            row.RowId,
                            "servicerLoanNumber");
                        added.Add(issue);
                        return row with { Status = ServicerStatementRowStatus.Rejected, Issues = [.. row.Issues ?? [], issue] };
                    })
                    .ToArray();
                await RetainAsync(
                    record with
                    {
                        Batch = record.Batch with
                        {
                            Rows = rows,
                            Issues = [.. record.Batch.Issues, .. added],
                            Status = "ReviewRequired",
                            ReadyToApplyRowCount = rows.Count(static row => row.Status == ServicerStatementRowStatus.ReadyToApply)
                        }
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }

            return removed;
        }
        finally
        {
            _mutationGate.Release();
        }

        static bool CarriesRemovedNumber(ServicerStatementRowDto row, string number)
            => row.Status is ServicerStatementRowStatus.ReadyToApply or ServicerStatementRowStatus.Mapped &&
               string.Equals(row.ServicerLoanNumber?.Trim(), number.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ServicerStatementPreviewDto?> ResolveApplyOutcomeAsync(
        Guid batchId,
        string rowId,
        bool wasApplied,
        string resolvedBy,
        string note,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedBy);
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ServicerStatementBatchRecord? record;
            lock (_gate)
            {
                _batches.TryGetValue(batchId, out record);
            }

            var open = record?.ApplyAttempts.Where(attempt => attempt.Applied is null && attempt.RowId == rowId).ToArray() ?? [];
            if (record is null || open.Length == 0)
            {
                return null;
            }

            // The operator has looked at the loan and states what happened. The statement, who made
            // it and when are retained on the attempt; nothing is sent to loan servicing.
            var resolvedAt = DateTimeOffset.UtcNow;
            var attempts = record.ApplyAttempts
                .Select(attempt => open.Contains(attempt)
                    ? attempt with
                    {
                        CompletedAtUtc = resolvedAt,
                        Applied = wasApplied,
                        ResolvedBy = resolvedBy.Trim(),
                        ResolutionNote = note.Trim()
                    }
                    : attempt)
                .ToArray();
            var rows = wasApplied
                ? record.Batch.Rows.Select(row => row.RowId == rowId ? row with { Status = ServicerStatementRowStatus.Applied } : row).ToArray()
                : record.Batch.Rows;
            record = new ServicerStatementBatchRecord(
                record.Batch with
                {
                    Rows = rows,
                    AppliedRowCount = rows.Count(static row => row.Status == ServicerStatementRowStatus.Applied),
                    ReadyToApplyRowCount = rows.Count(static row => row.Status == ServicerStatementRowStatus.ReadyToApply)
                },
                attempts);
            await RetainAsync(record, CancellationToken.None).ConfigureAwait(false);
            return Present(record);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    /// <summary>
    /// The batch as an operator should see it: a row whose application was started and never
    /// completed carries an error saying so, which also keeps it from being applied again.
    /// </summary>
    private static ServicerStatementPreviewDto Present(ServicerStatementBatchRecord record)
    {
        var unknown = record.ApplyAttempts
            .Where(static attempt => attempt.Applied is null)
            .Select(static attempt => attempt.RowId)
            .ToHashSet(StringComparer.Ordinal);
        if (unknown.Count == 0)
        {
            return record.Batch;
        }

        var added = new List<ServicerStatementValidationIssueDto>();
        var rows = record.Batch.Rows
            .Select(row =>
            {
                if (!unknown.Contains(row.RowId) || row.Status == ServicerStatementRowStatus.Applied)
                {
                    return row;
                }

                var issue = Issue(
                    ApplyOutcomeUnknownCode,
                    "Error",
                    "Applying this row was started and no outcome was recorded. Check the loan's servicing history, then record what it shows; until then the row will not be applied again.",
                    row.RowId);
                added.Add(issue);
                return row with { Issues = [.. row.Issues ?? [], issue] };
            })
            .ToArray();
        return added.Count == 0
            ? record.Batch
            : record.Batch with { Rows = rows, Issues = [.. record.Batch.Issues, .. added], Status = "ReviewRequired" };
    }

    public async Task<ServicerStatementApplyResultDto> ApplyAsync(Guid batchId, ServicerStatementApplyRequestDto request, DirectLendingCommandMetadataDto? metadata = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);

        // One apply at a time. A second request for the same row waits here and then finds the row
        // already applied, instead of sending the servicing command a second time.
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ServicerStatementBatchRecord? record;
            lock (_gate)
            {
                _batches.TryGetValue(batchId, out record);
            }

            if (record is null)
            {
                return new ServicerStatementApplyResultDto(batchId, request.RowIds.Count, 0, request.RowIds.Count, [], [Issue("servicer-statement.batch-not-found", "Error", "Servicer statement batch was not found.")], "NotFound");
            }

            var batch = Present(record);
            var selected = request.RowIds.Count == 0
                ? batch.Rows.Where(static row => row.Status == ServicerStatementRowStatus.ReadyToApply && row.Issues?.Any(IsHardIssue) != true).ToArray()
                : batch.Rows.Where(row => request.RowIds.Contains(row.RowId, StringComparer.Ordinal)).ToArray();
            var orderedSelected = selected
                .Select((row, index) => (
                    Row: row,
                    Index: index,
                    Mode: request.DefaultMode ?? row.SuggestedApplyMode ?? InferApplyMode(row)))
                .OrderBy(static item => item.Mode == ServicerStatementApplyMode.ChargePenalty ? 0 : 1)
                .ThenBy(static item => item.Index)
                .ToArray();
            var issues = new List<ServicerStatementValidationIssueDto>();
            var appliedNow = 0;

            foreach (var selectedRow in orderedSelected)
            {
                var row = selectedRow.Row;
                var mode = selectedRow.Mode;
                ct.ThrowIfCancellationRequested();
                if (row.Status == ServicerStatementRowStatus.Applied)
                {
                    issues.Add(Issue("servicer-statement.apply-already-applied", "Warning", "This row has already been applied and was not applied again.", row.RowId));
                    continue;
                }

                if (row.LoanId is not Guid loanId)
                {
                    issues.Add(Issue("servicer-statement.apply-unmapped", "Error", "Cannot apply an unmapped row.", row.RowId, "loanId"));
                    continue;
                }

                if (row.Issues?.Any(static issue => issue.IssueCode == ApplyOutcomeUnknownCode) == true)
                {
                    issues.Add(Issue(ApplyOutcomeUnknownCode, "Error", "An earlier attempt to apply this row has no recorded outcome. It was not applied again.", row.RowId));
                    continue;
                }

                if (row.Issues?.Any(IsHardIssue) == true || row.Status != ServicerStatementRowStatus.ReadyToApply)
                {
                    issues.Add(Issue("servicer-statement.apply-blocked", "Error", "Only a row that is ready to apply, with no validation errors, can be applied.", row.RowId));
                    continue;
                }

                if (mode is not (ServicerStatementApplyMode.ApplyPrincipalPayment or ServicerStatementApplyMode.ApplyMixedPayment
                    or ServicerStatementApplyMode.AssessFee or ServicerStatementApplyMode.ChargePenalty))
                {
                    issues.Add(Issue("servicer-statement.apply-mode-unsupported", "Warning", $"Apply mode '{mode}' is retained as evidence only in this slice.", row.RowId));
                    continue;
                }

                // The attempt is retained before the command is sent. If the process stops, or the
                // call ends without saying whether the loan changed, the attempt stays open and the
                // row is not applied again.
                var attempt = new ServicerStatementApplyAttempt(row.RowId, mode, DateTimeOffset.UtcNow);
                record = record with { ApplyAttempts = [.. record.ApplyAttempts, attempt] };
                await RetainAsync(record, ct).ConfigureAwait(false);

                bool applied;
                string? failure = null;
                try
                {
                    var result = mode switch
                    {
                        ServicerStatementApplyMode.ApplyPrincipalPayment => await _directLendingService.ApplyPrincipalPaymentAsync(
                            loanId,
                            new ApplyPrincipalPaymentRequest(row.PrincipalAmount ?? row.GrossAmount ?? 0m, row.EffectiveDate ?? row.StatementDate ?? batch.StatementDate, row.ExternalRef),
                            metadata,
                            ct).ConfigureAwait(false),
                        ServicerStatementApplyMode.ApplyMixedPayment => await _directLendingService.ApplyMixedPaymentAsync(
                            loanId,
                            new ApplyMixedPaymentRequest(
                                row.GrossAmount ?? 0m,
                                row.EffectiveDate ?? row.StatementDate ?? batch.StatementDate,
                                new PaymentBreakdownDto(row.InterestAmount ?? 0m, 0m, row.FeeAmount ?? 0m, row.PenaltyAmount ?? 0m, row.PrincipalAmount ?? 0m),
                                row.ExternalRef),
                            metadata,
                            ct).ConfigureAwait(false),
                        ServicerStatementApplyMode.AssessFee => await _directLendingService.AssessFeeAsync(
                            loanId,
                            new AssessFeeRequest("Servicer fee", row.FeeAmount ?? row.GrossAmount ?? 0m, row.EffectiveDate ?? row.StatementDate ?? batch.StatementDate, row.ExternalRef),
                            metadata,
                            ct).ConfigureAwait(false),
                        _ => await ChargeContractualPrepaymentPenaltyAsync(
                            loanId,
                            row.EffectiveDate ?? row.StatementDate ?? batch.StatementDate,
                            row.ExternalRef,
                            metadata,
                            ct).ConfigureAwait(false)
                    };

                    // A null result is the service saying the loan was not found: nothing changed.
                    applied = result is not null;
                    if (!applied)
                    {
                        failure = "The loan's servicing state was not found.";
                        issues.Add(Issue("servicer-statement.apply-command-failed", "Error", failure, row.RowId));
                    }
                }
                catch (DirectLendingCommandException ex)
                {
                    // The command was refused: a definite outcome, and the loan did not change.
                    applied = false;
                    failure = ex.Message;
                    issues.Add(Issue("servicer-statement.apply-command-failed", "Error", ex.Message, row.RowId));
                }

                var completed = attempt with { CompletedAtUtc = DateTimeOffset.UtcNow, Applied = applied, FailureMessage = failure };
                var rows = applied
                    ? record.Batch.Rows.Select(existing => existing.RowId == row.RowId ? existing with { Status = ServicerStatementRowStatus.Applied } : existing).ToArray()
                    : record.Batch.Rows;
                record = new ServicerStatementBatchRecord(
                    record.Batch with
                    {
                        Rows = rows,
                        AppliedRowCount = rows.Count(static existing => existing.Status == ServicerStatementRowStatus.Applied),
                        ReadyToApplyRowCount = rows.Count(static existing => existing.Status == ServicerStatementRowStatus.ReadyToApply)
                    },
                    [.. record.ApplyAttempts.Where(existing => !ReferenceEquals(existing, attempt)), completed]);

                // The outcome is known; it is retained even if the caller has since gone away.
                await RetainAsync(record, CancellationToken.None).ConfigureAwait(false);
                if (applied)
                {
                    appliedNow++;
                }
            }

            if (issues.Any(IsHardIssue) || appliedNow > 0)
            {
                record = record with { Batch = record.Batch with { Status = issues.Any(IsHardIssue) ? "ReviewRequired" : "Applied" } };
                await RetainAsync(record, CancellationToken.None).ConfigureAwait(false);
            }

            var presented = Present(record);
            return new ServicerStatementApplyResultDto(batchId, selected.Length, appliedNow, selected.Length - appliedNow, presented.Rows, issues, presented.Status);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    /// <summary>Retains the batch in the store first, then in memory, so memory never runs ahead of what is durable.</summary>
    private async Task RetainAsync(ServicerStatementBatchRecord record, CancellationToken ct)
    {
        await _store.SaveBatchAsync(record, [], ct).ConfigureAwait(false);
        lock (_gate)
        {
            _batches[record.Batch.BatchId!.Value] = record;
        }
    }

    private async Task<LoanServicingStateDto?> ChargeContractualPrepaymentPenaltyAsync(
        Guid loanId,
        DateOnly effectiveDate,
        string? externalRef,
        DirectLendingCommandMetadataDto? metadata,
        CancellationToken ct)
    {
        var servicing = await _directLendingService.GetServicingStateAsync(loanId, ct).ConfigureAwait(false);
        if (servicing is null)
        {
            return null;
        }

        return await _directLendingService.ChargePrepaymentPenaltyAsync(
            loanId,
            new ChargePrepaymentPenaltyRequest(
                servicing.Balances.PrincipalOutstanding,
                effectiveDate,
                externalRef),
            metadata,
            ct).ConfigureAwait(false);
    }

    private async Task<List<ServicerStatementRowDto>> NormalizeRowsAsync(ServicerStatementImportRequestDto request, CancellationToken ct)
    {
        if (request.Rows is { Count: > 0 })
        {
            return request.Rows.Select((row, index) => NormalizeRow(request, row, index + 1)).ToList();
        }

        if (string.IsNullOrWhiteSpace(request.RawPayload))
        {
            return [];
        }

        if (request.SourceFormat.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            return ParseJson(request, request.RawPayload);
        }

        await Task.Yield();
        return ParseCsv(request);
    }

    private static List<ServicerStatementRowDto> ParseJson(ServicerStatementImportRequestDto request, string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var parsed = document.RootElement.Deserialize<IReadOnlyList<ServicerStatementRowDto>>(JsonOptions) ?? [];
        var rows = new List<ServicerStatementRowDto>(parsed.Count);
        for (var index = 0; index < parsed.Count; index++)
        {
            var rawRow = document.RootElement[index];
            var row = NormalizeRow(request, parsed[index], index + 1);
            var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in rawRow.EnumerateObject())
            {
                var field = property.Name.Equals("loanId", StringComparison.OrdinalIgnoreCase) ? "loanId"
                    : property.Name.Equals("securityId", StringComparison.OrdinalIgnoreCase) ? "securityId"
                    : null;
                if (field is not null && !identifiers.Add(field))
                {
                    duplicates.Add(field);
                }
            }

            if (duplicates.Count > 0)
            {
                row = row with
                {
                    LoanId = duplicates.Contains("loanId") ? null : row.LoanId,
                    SecurityId = duplicates.Contains("securityId") ? null : row.SecurityId,
                    RawPayloadJson = rawRow.GetRawText(),
                    Issues = duplicates.Select(field => Issue(
                        "servicer-statement.identifier-property-repeated", "Error",
                        $"The JSON row repeats {field}. Supply one property per identifier.", row.RowId, field)).ToArray()
                };
            }

            rows.Add(row);
        }

        return rows;
    }

    private static List<ServicerStatementRowDto> ParseCsv(ServicerStatementImportRequestDto request)
    {
        var lines = (request.RawPayload ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
        {
            return [];
        }

        var headers = SplitCsvLine(lines[0].TrimStart('\uFEFF')).Select(static h => h.Trim()).ToArray();
        var duplicateIdentifiers = headers
            .Where(header => header.Equals("loanId", StringComparison.OrdinalIgnoreCase) ||
                header.Equals("securityId", StringComparison.OrdinalIgnoreCase))
            .GroupBy(header => header, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        var rows = new List<ServicerStatementRowDto>();
        for (var i = 1; i < lines.Length; i++)
        {
            var values = SplitCsvLine(lines[i]);
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var j = 0; j < headers.Length && j < values.Count; j++)
            {
                fields[headers[j]] = values[j].Trim();
            }

            var rowKind = ParseKind(Get(fields, "kind"), request.Kind);
            var rowHash = ComputeHash(lines[i]);
            var rawJson = JsonSerializer.Serialize(fields, JsonOptions);
            var rowId = Get(fields, "rowId") ?? i.ToString(CultureInfo.InvariantCulture);
            var identityIssues = duplicateIdentifiers.Select(field => Issue(
                "servicer-statement.identifier-column-repeated", "Error",
                $"The CSV header repeats {field}. Supply one column per identifier.", rowId, field)).ToList();

            Guid? ReadIdentifier(string field)
            {
                var value = Get(fields, field);
                if (value is null)
                    return null;
                if (Guid.TryParse(value, out var id))
                    return id;
                identityIssues.Add(Issue("servicer-statement.identifier-invalid", "Error",
                    $"The supplied {field} must be a GUID.", rowId, field));
                return null;
            }

            rows.Add(new ServicerStatementRowDto(
                RowId: rowId,
                Kind: rowKind,
                RowNumber: i,
                Status: ServicerStatementRowStatus.Mapped,
                LoanId: ReadIdentifier("loanId"),
                SecurityId: ReadIdentifier("securityId"),
                SecuritySymbol: Get(fields, "securitySymbol") ?? Get(fields, "symbol"),
                ExternalLoanReference: Get(fields, "externalLoanReference") ?? Get(fields, "externalRef"),
                ServicerLoanNumber: Get(fields, "servicerLoanNumber"),
                BorrowerReference: Get(fields, "borrowerReference") ?? Get(fields, "borrower"),
                FundAccountId: Get(fields, "fundAccountId"),
                CashAccountId: Get(fields, "cashAccountId"),
                StatementDate: ParseDate(Get(fields, "statementDate")) ?? request.StatementDate,
                EffectiveDate: ParseDate(Get(fields, "effectiveDate")),
                SettlementDate: ParseDate(Get(fields, "settlementDate")),
                PrincipalOutstanding: ParseDecimal(Get(fields, "principalOutstanding")),
                InterestAccruedUnpaid: ParseDecimal(Get(fields, "interestAccruedUnpaid")),
                FeesAccruedUnpaid: ParseDecimal(Get(fields, "feesAccruedUnpaid")),
                PenaltyAccruedUnpaid: ParseDecimal(Get(fields, "penaltyAccruedUnpaid")),
                CommitmentAvailable: ParseDecimal(Get(fields, "commitmentAvailable")),
                GrossAmount: ParseDecimal(Get(fields, "grossAmount")) ?? ParseDecimal(Get(fields, "amount")),
                PrincipalAmount: ParseDecimal(Get(fields, "principalAmount")),
                InterestAmount: ParseDecimal(Get(fields, "interestAmount")),
                FeeAmount: ParseDecimal(Get(fields, "feeAmount")),
                PenaltyAmount: ParseDecimal(Get(fields, "penaltyAmount")),
                Currency: ParseCurrency(Get(fields, "currency")),
                ExternalRef: Get(fields, "externalRef") ?? Get(fields, "paymentRef"),
                RowHash: rowHash,
                RawPayloadJson: rawJson,
                SuggestedApplyMode: ParseApplyMode(Get(fields, "applyMode")),
                Issues: identityIssues));
        }

        return rows;
    }

    private static ServicerStatementRowDto NormalizeRow(ServicerStatementImportRequestDto request, ServicerStatementRowDto row, int rowNumber)
    {
        var normalized = row with
        {
            Kind = request.Kind == ServicerStatementKind.Mixed ? row.Kind : request.Kind,
            RowNumber = row.RowNumber > 0 ? row.RowNumber : rowNumber,
            RowId = string.IsNullOrWhiteSpace(row.RowId) ? rowNumber.ToString(CultureInfo.InvariantCulture) : row.RowId,
            // A supplied row says what the servicer reported. Whether it was imported or applied
            // is this service's record alone, so a status sent with the row is not carried over.
            Status = ServicerStatementRowStatus.Mapped,
            StatementDate = row.StatementDate ?? request.StatementDate,
            FundAccountId = row.FundAccountId ?? request.FundAccountId,
            CashAccountId = row.CashAccountId ?? request.CashAccountId,
            Issues = []
        };

        // The hash is what stops a second import, so it is derived here from what the row says and
        // never taken from the request: the same remittance sent again with a different hash, row
        // number or presentation field is still the same remittance.
        var identity = normalized with
        {
            RowNumber = 0,
            RowHash = string.Empty,
            RawPayloadJson = string.Empty,
            LoanId = null,
            SecurityId = null,
            SuggestedApplyMode = null,
            EvidenceRoute = null
        };
        return normalized with
        {
            RowHash = ComputeHash(JsonSerializer.Serialize(identity, JsonOptions)),
            RawPayloadJson = string.IsNullOrWhiteSpace(row.RawPayloadJson) ? JsonSerializer.Serialize(row, JsonOptions) : row.RawPayloadJson
        };
    }

    private static ServicerStatementPreviewDto BuildPreview(Guid? batchId, ServicerStatementImportRequestDto request, string rawPayloadHash, IReadOnlyList<ServicerStatementRowDto> rows, IReadOnlyList<ServicerStatementValidationIssueDto> issues)
    {
        var mapped = rows.Count(static row => row.Status is ServicerStatementRowStatus.Mapped or ServicerStatementRowStatus.ReadyToApply or ServicerStatementRowStatus.Applied);
        var hardIssueCount = issues.Count(IsHardIssue);
        var status = hardIssueCount > 0
            ? "ReviewRequired"
            : rows.Count == 0
                ? "Empty"
                : "Ready";
        var suggestions = new List<string>();
        if (rows.Any(static row => row.Status == ServicerStatementRowStatus.Unmapped))
        {
            suggestions.Add("Map unmapped rows to Direct Lending loans or Security Master symbols before import.");
        }
        if (rows.Any(static row => row.Status == ServicerStatementRowStatus.ReadyToApply))
        {
            suggestions.Add("Review ready remittance rows and apply selected accepted rows.");
        }
        if (issues.Any(static issue => issue.IssueCode.Contains("fund-account", StringComparison.OrdinalIgnoreCase)))
        {
            suggestions.Add("Attach fund account evidence before close review.");
        }

        return new ServicerStatementPreviewDto(
            batchId,
            request.Kind,
            request.ServicerName,
            request.StatementDate,
            request.SourceFormat,
            request.SourceFileName,
            rawPayloadHash,
            rows.Count,
            mapped,
            rows.Count(static row => row.Status == ServicerStatementRowStatus.Unmapped),
            rows.Count(static row => row.Status == ServicerStatementRowStatus.Duplicate),
            rows.Count(static row => row.Status == ServicerStatementRowStatus.ReadyToApply),
            rows.Count(static row => row.Status == ServicerStatementRowStatus.Applied),
            status,
            rows,
            issues,
            suggestions,
            batchId is Guid id ? $"/api/loans/servicer-statements/{id:D}" : null,
            request.StatementRunId);
    }

    private static CreateServicerReportBatchRequest ToServicerReportBatchRequest(ServicerStatementImportRequestDto request, ServicerStatementPreviewDto preview)
    {
        var positionLines = preview.Rows
            .Where(static row => row.Kind is ServicerStatementKind.Position or ServicerStatementKind.Mixed)
            .Select(row => new ServicerPositionReportLineImportDto(
                row.LoanId!.Value,
                row.PrincipalOutstanding,
                row.InterestAccruedUnpaid,
                row.FeesAccruedUnpaid,
                row.PenaltyAccruedUnpaid,
                row.CommitmentAvailable,
                null,
                null,
                null,
                row.RawPayloadJson))
            .ToArray();
        var transactionLines = preview.Rows
            .Where(static row => row.Kind is ServicerStatementKind.Remittance or ServicerStatementKind.Mixed)
            .Select(row => new ServicerTransactionReportLineImportDto(
                row.LoanId!.Value,
                row.SuggestedApplyMode?.ToString() ?? "ServicerRemittance",
                row.EffectiveDate ?? row.StatementDate ?? request.StatementDate,
                row.EffectiveDate,
                row.SettlementDate,
                row.GrossAmount ?? 0m,
                row.PrincipalAmount,
                row.InterestAmount,
                row.FeeAmount,
                row.PenaltyAmount,
                row.Currency,
                row.ExternalRef,
                row.RawPayloadJson))
            .ToArray();

        return new CreateServicerReportBatchRequest(
            request.ServicerName,
            request.Kind.ToString(),
            request.SourceFormat,
            request.StatementDate,
            request.SourceFileName,
            preview.RawPayloadHash,
            request.Notes,
            positionLines,
            transactionLines);
    }

    private enum LoanResolutionOutcome
    {
        Resolved,
        Unmapped,
        UnknownLoanId,
        UnknownSecurityId,
        Conflicting,
        Ambiguous
    }

    private readonly record struct LoanResolution(LoanResolutionOutcome Outcome, Guid? LoanId, int CandidateCount, string? Detail);

    private static void IndexLoanReference(Dictionary<string, HashSet<Guid>> index, string? reference, Guid loanId)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return;
        }

        var key = reference.Trim();
        if (!index.TryGetValue(key, out var loans))
        {
            index[key] = loans = [];
        }

        loans.Add(loanId);
    }

    /// <summary>
    /// Identifies the loan a servicer row belongs to from every reference the row supplies.
    /// <para>
    /// A row resolves only when the references that match any loan agree on exactly one. A row
    /// whose references name different loans, or whose only matching reference is shared by
    /// several loans (a borrower with two facilities), is left unresolved so that no payment,
    /// fee or penalty can be applied to a loan the servicer did not single out. A reference that
    /// matches no loan says nothing either way, except an explicit loan or security id, which is never
    /// replaced by a weaker reference.
    /// </para>
    /// </summary>
    private static LoanResolution ResolveLoan(
        ServicerStatementRowDto row,
        IReadOnlyDictionary<Guid, LoanContractDetailDto> contractByLoan,
        IReadOnlyDictionary<string, HashSet<Guid>> loansBySecurityId,
        IReadOnlyDictionary<string, HashSet<Guid>> loansBySymbol,
        IReadOnlyDictionary<string, HashSet<Guid>> loansByBorrower,
        IReadOnlyDictionary<string, HashSet<Guid>> loansByFacility,
        IReadOnlyDictionary<string, HashSet<Guid>> loansByServicerNumber)
    {
        HashSet<Guid>? candidates = null;
        var matched = new List<string>(4);

        if (row.LoanId is Guid rowLoanId)
        {
            if (!contractByLoan.ContainsKey(rowLoanId))
            {
                return new LoanResolution(LoanResolutionOutcome.UnknownLoanId, null, 0, null);
            }

            candidates = [rowLoanId];
            matched.Add("loan id");
        }

        var securityId = row.SecurityId?.ToString("D");
        if (securityId is not null && !loansBySecurityId.ContainsKey(securityId))
        {
            return new LoanResolution(LoanResolutionOutcome.UnknownSecurityId, null, 0, null);
        }

        if (!Narrow(loansBySecurityId, securityId, "security id") ||
            !Narrow(loansBySymbol, row.SecuritySymbol, "security symbol") ||
            !Narrow(loansByBorrower, row.BorrowerReference, "borrower") ||
            !Narrow(loansByFacility, row.ExternalLoanReference, "facility") ||
            !Narrow(loansByServicerNumber, row.ServicerLoanNumber, "servicer loan number"))
        {
            return new LoanResolution(LoanResolutionOutcome.Conflicting, null, 0, string.Join(", ", matched));
        }

        if (candidates is null)
        {
            return new LoanResolution(LoanResolutionOutcome.Unmapped, null, 0, null);
        }

        return candidates.Count == 1
            ? new LoanResolution(LoanResolutionOutcome.Resolved, candidates.Single(), 1, null)
            : new LoanResolution(LoanResolutionOutcome.Ambiguous, null, candidates.Count, string.Join(", ", matched));

        bool Narrow(IReadOnlyDictionary<string, HashSet<Guid>> index, string? reference, string label)
        {
            if (string.IsNullOrWhiteSpace(reference) || !index.TryGetValue(reference.Trim(), out var loans))
            {
                return true;
            }

            matched.Add(label);
            if (candidates is null)
            {
                candidates = [.. loans];
                return true;
            }

            candidates.IntersectWith(loans);
            return candidates.Count > 0;
        }
    }

    private static ServicerStatementApplyMode InferApplyMode(ServicerStatementRowDto row)
        => (row.InterestAmount ?? 0m) > 0m || (row.FeeAmount ?? 0m) > 0m || (row.PenaltyAmount ?? 0m) > 0m
            ? ServicerStatementApplyMode.ApplyMixedPayment
            : ServicerStatementApplyMode.ApplyPrincipalPayment;

    private static ServicerStatementValidationIssueDto Issue(string code, string severity, string message, string? rowId = null, string? field = null)
        => new(code, severity, message, rowId, field);

    private static bool IsHardIssue(ServicerStatementValidationIssueDto issue)
        => issue.Severity.Equals("Error", StringComparison.OrdinalIgnoreCase) ||
           issue.Severity.Equals("Critical", StringComparison.OrdinalIgnoreCase);

    private static string ComputeHash(string value)
        => Sha256Digest.ComputeUtf8(value);

    private static List<string> SplitCsvLine(string line)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                quoted = !quoted;
                continue;
            }
            if (ch == ',' && !quoted)
            {
                values.Add(current.ToString());
                current.Clear();
                continue;
            }
            current.Append(ch);
        }
        values.Add(current.ToString());
        return values;
    }

    private static string? Get(IReadOnlyDictionary<string, string> values, string key)
        => values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static decimal? ParseDecimal(string? value)
        => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static DateOnly? ParseDate(string? value)
        => DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

    private static CurrencyCode? ParseCurrency(string? value)
        => Enum.TryParse<CurrencyCode>(value, ignoreCase: true, out var parsed) ? parsed : null;

    private static ServicerStatementKind ParseKind(string? value, ServicerStatementKind fallback)
        => Enum.TryParse<ServicerStatementKind>(value, ignoreCase: true, out var parsed) ? parsed : fallback;

    private static ServicerStatementApplyMode? ParseApplyMode(string? value)
        => Enum.TryParse<ServicerStatementApplyMode>(value, ignoreCase: true, out var parsed) ? parsed : null;
}
