using System.Globalization;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Places each owning domain's dated expectations and deadlines on one agenda. Every mapping is a
/// pure relabelling of the owner's own figures and statuses: nothing here computes an expected
/// amount, attributes a receipt, or infers that something was paid because its date passed.
/// </summary>
public static class FinancialObligationAgendaComposer
{
    public const string Loans = "Loans";
    public const string BondIncome = "BondIncome";
    public const string Dividends = "Dividends";
    public const string Settlements = "Settlements";
    public const string Intercompany = "Intercompany";
    public const string CapitalCalls = "CapitalCalls";

    public static readonly IReadOnlyList<string> AllSources = [Loans, BondIncome, CapitalCalls, Dividends, Settlements, Intercompany];

    /// <summary>Past days of dividend calendar dates kept on the agenda so a recently elapsed pay date stays visible.</summary>
    public const int DividendLookbackDays = 30;

    /// <summary>The corporate-action calendar serves at most 367 days per read.</summary>
    public const int CalendarMaxRangeDays = 366;

    public static string Label(string source) => source switch
    {
        Loans => "Loan debt service",
        BondIncome => "Bond coupon and principal income",
        Dividends => "Cash dividends",
        Settlements => "Unsettled trades",
        Intercompany => "Intercompany deadlines",
        CapitalCalls => "Investor capital-call funding",
        _ => source
    };

    public static string Authority(string source) => source switch
    {
        Loans => "GET /api/loans/obligations/agenda (loan obligation fulfillment views)",
        BondIncome => "Retained book receipt queue runs (GET /api/workstation/accounting/receipt-queue/runs)",
        Dividends => "Corporate-action calendar (GET /api/security-master/corporate-actions/calendar)",
        Settlements => "None: Meridian holds no per-trade settlement record",
        Intercompany => "Intercompany obligation monitor (GET /api/ledger/intercompany/obligations)",
        CapitalCalls => "Private-capital calls and posting receipts (GET /api/ledger/private-capital/workbench)",
        _ => source
    };

    public static FinancialObligationAgendaSourceDto SourceStatus(string source, string status, string detail, int itemCount = 0, DateOnly? observedAsOf = null)
        => new(source, Label(source), status, detail, itemCount, observedAsOf, Authority(source));

    /// <summary>The settlements source is always reported, never silently absent, because no authority exists for it.</summary>
    public static FinancialObligationAgendaSourceDto SettlementsWithoutAuthority() => SourceStatus(Settlements, "NoAuthority",
        "Meridian keeps no per-trade record of expected settlement, confirmation or failure. Account-level pending-settlement balances cannot establish which trade is owed, so no settlement is placed on this agenda.");

    // ---- Loans --------------------------------------------------------------------------------

    public static (FinancialObligationAgendaSourceDto Source, IReadOnlyList<FinancialObligationAgendaItemDto> Items) FromLoans(LoanObligationAgendaDto agenda)
    {
        ArgumentNullException.ThrowIfNull(agenda);
        var items = agenda.Items.Select(item => new FinancialObligationAgendaItemDto(
            $"loan:{item.LoanId:D}:{item.ProjectedCashFlowId:D}", Loans, "DebtService", item.Component,
            item.FacilityName ?? item.LoanId.ToString("D"), item.LoanId.ToString("D"), item.DueDate, "DueDate", "Receivable",
            item.Currency, item.ExpectedAmount, item.AttributedAmount, item.OutstandingAmount,
            "Projected contractual amount; covered only by retained receipts.", item.FulfillmentStatus, item.Attention,
            LoanDetail(item), $"/portfolio/loan-book?loanFacility={item.LoanId:D}")).ToArray();
        var status = agenda.Status switch
        {
            "Current" => "Included",
            "Partial" => "Partial",
            _ => "Unavailable"
        };
        var detail = agenda.Warnings.Count == 0 ? agenda.StatusDetail : $"{agenda.StatusDetail} {string.Join(" ", agenda.Warnings)}";
        return (SourceStatus(Loans, status, detail, items.Length), items);
    }

    private static string LoanDetail(LoanObligationAgendaItemDto item)
    {
        var text = item.Attention == "PastDue"
            ? string.Create(CultureInfo.InvariantCulture, $"{item.DaysPastDue} day(s) past due")
            : item.FulfillmentStatus;
        return item.PriorExpectedAmount is { } prior
            ? string.Create(CultureInfo.InvariantCulture, $"{text}; was {prior:0.00} {item.Currency} under prior terms (terms v{item.LoanTermsVersion}).")
            : $"{text}.";
    }

    // ---- Bond income (retained book receipt runs) --------------------------------------------

    /// <summary>
    /// The latest retained receipt run on or before <paramref name="asOf"/>. Reading never creates a
    /// run, because creating one captures evidence and can open receipt exceptions.
    /// </summary>
    public static BookReceiptRunDto? LatestRun(IReadOnlyList<BookReceiptRunDto> runs, DateOnly asOf)
        => runs.Where(run => run.AsOfDate <= asOf)
            .OrderByDescending(static run => run.AsOfDate).ThenByDescending(static run => run.Sequence).FirstOrDefault();

    public static (FinancialObligationAgendaSourceDto Source, IReadOnlyList<FinancialObligationAgendaItemDto> Items) FromBookReceipts(
        BookReceiptRunDto? run, Guid ledgerBookId, DateOnly asOf, int horizonDays, int dueSoonDays)
    {
        if (run is null)
            return (SourceStatus(BondIncome, "NoRetainedObservation",
                "No receipt queue run is retained for this ledger book on or before the as-of date. Run the receipt queue in Accounting to capture one; this agenda never runs it."), []);

        var windowEnd = asOf.AddDays(horizonDays);
        var items = run.Items.Where(item => item.DueDate <= windowEnd).Select(item =>
        {
            var attention = item.Status switch
            {
                "Reconciled" => "Covered",
                "Disputed" or "ReceivedButUnposted" or "IncompleteEvidence" => "NeedsReview",
                _ => DateAttention(item.DueDate, asOf, dueSoonDays, item.RemainingAmount > 0m)
            };
            var detail = string.Create(CultureInfo.InvariantCulture,
                $"{item.Status} in run as of {run.AsOfDate:yyyy-MM-dd}; posted {item.PostedAmount:0.00} {item.Currency}.")
                + (item.ExceptionId is null ? string.Empty : $" Receipt exception {item.ExceptionId}.")
                + (item.EvidenceComplete ? string.Empty : " Evidence incomplete.");
            return new FinancialObligationAgendaItemDto($"receipt:{ledgerBookId:D}:{item.ObligationKey}", BondIncome, "Income",
                item.FlowType, item.DisplayName, item.SecurityId.ToString("D"), item.DueDate, "DueDate", "Receivable", item.Currency,
                item.ExpectedAmount, item.ReceivedAmount, item.RemainingAmount,
                "Holding-sized expectation from the retained receipt run; received amounts are allocated receipts.",
                item.Status, attention, detail, $"/accounting/reconciliation?ledgerBookId={ledgerBookId:D}&receiptRunId={Uri.EscapeDataString(run.RunId)}");
        }).ToArray();

        var gaps = run.Coverage.Where(static row => !row.IsComplete).Select(row => row.Reason ?? $"{row.Area} evidence is incomplete.").ToArray();
        var notes = new List<string> { string.Create(CultureInfo.InvariantCulture, $"Latest retained receipt run is as of {run.AsOfDate:yyyy-MM-dd}.") };
        if (run.AsOfDate < asOf)
            notes.Add("Receipts after that date are not reflected until the receipt queue is run again.");
        notes.AddRange(gaps);
        var status = run.AsOfDate < asOf || gaps.Length > 0 ? "Partial" : "Included";
        return (SourceStatus(BondIncome, status, string.Join(" ", notes), items.Length, run.AsOfDate), items);
    }

    // ---- Capital calls (private-capital call plans and posting receipts) ---------------------

    /// <summary>Past days of fully funded capital calls kept on the agenda so a recent completion stays visible.</summary>
    public const int CapitalCallFundedLookbackDays = 30;

    /// <summary>
    /// One row per investor line of each retained capital call. The investor owes nothing until the
    /// issuance journal posts, so an unissued line carries its planned allocation in the detail and no
    /// amount. Issued and funded figures are the posting receipts effective on or before
    /// <paramref name="asOf"/>: each funding receipt was posted against a bank line and can never exceed
    /// the open receivable, and a receipt is counted once because it is one retained posting.
    /// </summary>
    public static (FinancialObligationAgendaSourceDto Source, IReadOnlyList<FinancialObligationAgendaItemDto> Items) FromCapitalCalls(
        PrivateCapitalWorkbenchDto workbench, DateOnly asOf, int horizonDays, int dueSoonDays)
    {
        ArgumentNullException.ThrowIfNull(workbench);
        var bookId = workbench.Scope.LedgerBookId;
        var currency = workbench.Scope.Currency;
        var windowEnd = asOf.AddDays(horizonDays);
        var lookbackStart = asOf.AddDays(-CapitalCallFundedLookbackDays);
        var receipts = workbench.Receipts.Where(receipt => receipt.EffectiveDate <= asOf).ToArray();
        var later = workbench.Receipts.Count - receipts.Length;
        var items = new List<FinancialObligationAgendaItemDto>();
        foreach (var call in workbench.Calls.Where(call => call.DueDate <= windowEnd))
        {
            foreach (var line in call.Lines)
            {
                var postings = receipts.Where(receipt => receipt.CallId == call.CallId && receipt.CommitmentId == line.CommitmentId)
                    .GroupBy(static receipt => receipt.PostingId, StringComparer.Ordinal).Select(static group => group.First()).ToArray();
                var issuance = postings.Where(static receipt => receipt.Kind == "Issuance").ToArray();
                var funding = postings.Where(static receipt => receipt.Kind == "Funding").OrderBy(static receipt => receipt.EffectiveDate).ToArray();
                var issued = issuance.Sum(static receipt => receipt.Amount);
                var funded = funding.Sum(static receipt => receipt.Amount);
                var item = CapitalCallItem(call, line, bookId, currency, issued, funded, issuance.Length, funding, asOf, dueSoonDays);
                var open = item.Attention is not ("Covered" or "Elapsed");
                if (open || call.DueDate >= lookbackStart)
                    items.Add(item);
            }
        }

        var notes = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"{workbench.Calls.Count} retained call(s) in {currency}. Funded amounts are posted funding receipts, each tied to a bank line."),
            "A receipt larger than the open receivable is refused at posting, so excess cash stays with its bank observation and is not shown here."
        };
        if (later > 0)
            notes.Add(string.Create(CultureInfo.InvariantCulture, $"{later} posting(s) effective after the as-of date are not counted."));
        return (SourceStatus(CapitalCalls, "Included", string.Join(" ", notes), items.Count), items);
    }

    private static FinancialObligationAgendaItemDto CapitalCallItem(PrivateCapitalCallDto call, PrivateCapitalCallLineDto line, Guid bookId,
        string currency, decimal issued, decimal funded, int issuanceCount, IReadOnlyList<PrivateCapitalPostingReceiptDto> funding,
        DateOnly asOf, int dueSoonDays)
    {
        var id = $"capital-call:{bookId:D}:{call.CallId}:{line.InstallmentId}";
        var subject = $"Call {call.CallId} · investor {line.InvestorId}";
        var route = $"/accounting/capital-calls?ledgerBookId={bookId:D}";
        if (issued == 0m)
        {
            var planned = string.Create(CultureInfo.InvariantCulture,
                $"Planned allocation {line.Amount:0.00} {currency} (notice {call.NoticeDate:yyyy-MM-dd}); the issuance journal has not posted, so the investor owes nothing yet.");
            var attention = call.DueDate < asOf ? "NeedsReview" : DateAttention(call.DueDate, asOf, dueSoonDays, open: false);
            return new(id, CapitalCalls, "CapitalCall", "CapitalCallFunding", subject, line.CommitmentId, call.DueDate, "DueDate",
                "Receivable", currency, null, null, null,
                "Not established: no investor receivable exists until the issuance journal posts.", "NotIssued", attention,
                call.DueDate < asOf ? $"{planned} The due date has passed without an issued notice." : planned, route);
        }

        var outstanding = Math.Max(issued - funded, 0m);
        var excess = Math.Max(funded - issued, 0m);
        var status = funded == 0m ? "Issued" : funded < issued ? "PartiallyFunded" : excess > 0m ? "Overfunded" : "Funded";
        var inconsistent = issuanceCount != 1 || issued != line.Amount || excess > 0m;
        var lineAttention = inconsistent ? "NeedsReview"
            : outstanding == 0m ? "Covered"
            : DateAttention(call.DueDate, asOf, dueSoonDays, open: true);
        var detail = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture,
                $"Issued {issued:0.00} {currency} on notice {call.NoticeDate:yyyy-MM-dd}; {funding.Count} funding receipt(s) posted totalling {funded:0.00}.")
        };
        if (funding.Count > 0)
            detail.Add(string.Create(CultureInfo.InvariantCulture, $"Latest funding effective {funding[^1].EffectiveDate:yyyy-MM-dd}."));
        if (lineAttention == "PastDue")
            detail.Add(string.Create(CultureInfo.InvariantCulture, $"{asOf.DayNumber - call.DueDate.DayNumber} day(s) past due with {outstanding:0.00} unfunded."));
        if (issued != line.Amount)
            detail.Add(string.Create(CultureInfo.InvariantCulture, $"Posted issuance differs from the planned allocation of {line.Amount:0.00}."));
        if (issuanceCount != 1)
            detail.Add($"{issuanceCount} issuance postings exist for this line.");
        if (excess > 0m)
            detail.Add(string.Create(CultureInfo.InvariantCulture, $"Posted funding exceeds the issued receivable by {excess:0.00}."));
        return new(id, CapitalCalls, "CapitalCall", "CapitalCallFunding", subject, line.CommitmentId, call.DueDate, "DueDate",
            "Receivable", currency, issued, Math.Min(funded, issued), outstanding,
            "Issued call receivable; received amounts are posted funding receipts tied to bank lines.", status, lineAttention,
            string.Join(" ", detail), route);
    }

    // ---- Dividends (corporate-action calendar) ----------------------------------------------

    public static (DateOnly From, DateOnly To, bool Truncated) DividendRange(DateOnly asOf, int horizonDays)
    {
        var from = asOf.AddDays(-DividendLookbackDays);
        var to = asOf.AddDays(horizonDays);
        var maxTo = from.AddDays(CalendarMaxRangeDays);
        return to > maxTo ? (from, maxTo, true) : (from, to, false);
    }

    public static bool IsDividend(CorporateActionCalendarEventDto row)
        => CorporateActionEventTypes.Normalize(row.ActionType) is CorporateActionEventTypes.Dividend or CorporateActionEventTypes.SpecialDividend;

    public static (FinancialObligationAgendaSourceDto Source, IReadOnlyList<FinancialObligationAgendaItemDto> Items) FromDividendCalendar(
        IReadOnlyList<CorporateActionCalendarEventDto> rows, bool complete, bool truncated, DateOnly asOf, int dueSoonDays)
    {
        var items = rows.Where(IsDividend).Select(row =>
        {
            var cases = row.Cases.Count == 0
                ? "No processing case is open for it."
                : $"Processing case(s): {string.Join(", ", row.Cases.Select(item => item.State).Distinct(StringComparer.Ordinal))}.";
            var payable = string.Equals(row.DateKind, "PaymentDate", StringComparison.OrdinalIgnoreCase);
            return new FinancialObligationAgendaItemDto($"dividend:{row.EventId}", Dividends, "Income", $"Dividend {row.DateKind}",
                row.Ticker, row.SecurityId.ToString("D"), row.Date, row.DateKind, payable ? "Receivable" : "None", null, null, null, null,
                "Not established: the corporate-action calendar holds no holding-level entitlement amount or receipt status.",
                row.ProposalState, DateAttention(row.Date, asOf, dueSoonDays, open: false),
                $"Proposal {row.ProposalState}. {cases}", "/data");
        }).ToArray();
        var notes = new List<string> { "Dates come from retained corporate-action proposals and cases, not a complete market feed. Amounts and receipt status are not established here." };
        if (!complete)
            notes.Add("Not every calendar page could be read.");
        if (truncated)
            notes.Add($"The calendar is read for at most {CalendarMaxRangeDays + 1} days, so later dates in the horizon are not shown.");
        return (SourceStatus(Dividends, complete && !truncated ? "Included" : "Partial", string.Join(" ", notes), items.Length), items);
    }

    // ---- Intercompany (obligation monitor findings) -----------------------------------------

    public static (FinancialObligationAgendaSourceDto Source, IReadOnlyList<FinancialObligationAgendaItemDto> Items) FromIntercompany(
        IntercompanyObligationMonitorDto monitor, DateOnly asOf, int horizonDays, int dueSoonDays)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        var windowEnd = asOf.AddDays(horizonDays);
        var items = monitor.Findings.Select((finding, index) => (Finding: finding, Index: index))
            .Where(pair => pair.Finding.DueDate is { } due && due <= windowEnd).Select(pair =>
        {
            var (finding, index) = pair;
            var due = finding.DueDate!.Value;
            var subject = finding.AgreementId is { } agreement
                ? $"Agreement {agreement:D}" + (finding.AgreementVersion is { } version ? $" v{version}" : string.Empty)
                : finding.EntityId is { } entity ? $"Entity {entity:D}" : "Intercompany scope";
            // The monitor reports a finding only while it is unresolved, so a passed date is a missed deadline.
            return new FinancialObligationAgendaItemDto(
                $"intercompany:{finding.Code}:{finding.AgreementId?.ToString("D") ?? finding.EntityId?.ToString("D") ?? "scope"}:{due:yyyy-MM-dd}:{index}",
                Intercompany, "Intercompany", EventKindFromCode(finding.Code), subject,
                finding.AgreementId?.ToString("D") ?? finding.EntityId?.ToString("D"), due, "Deadline", "None", null, null, null, null,
                "Deadline without a cash amount; posted intercompany balances stay in the monitor.", finding.Severity,
                DateAttention(due, asOf, dueSoonDays, open: true), finding.Message, finding.DrillThrough ?? "/accounting/configure");
        }).ToArray();
        var notes = new List<string> { $"Monitor status {monitor.Status}." };
        if (!monitor.IsComplete)
            notes.Add("The monitor's observation is incomplete.");
        notes.Add("Only findings with a due date are placed on the agenda.");
        return (SourceStatus(Intercompany, monitor.Status == "Unavailable" ? "Unavailable" : monitor.IsComplete ? "Included" : "Partial", string.Join(" ", notes), items.Length, monitor.AsOf), items);
    }

    private static string EventKindFromCode(string code)
    {
        var tail = code.Split('.').Last();
        var words = tail.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(static word => char.ToUpperInvariant(word[0]) + word[1..]);
        var kind = string.Concat(words);
        return code.Contains(".agreement.", StringComparison.Ordinal) ? $"Agreement{kind}" : kind;
    }

    // ---- Composition --------------------------------------------------------------------------

    /// <summary>
    /// Attention from the date alone. <paramref name="open"/> says whether the source reports the row
    /// as still owed or unresolved; a passed date on a row whose outcome the source does not track is
    /// <c>Elapsed</c>, never covered and never past due.
    /// </summary>
    public static string DateAttention(DateOnly due, DateOnly asOf, int dueSoonDays, bool open)
    {
        if (due < asOf)
            return open ? "PastDue" : "Elapsed";
        if (due == asOf)
            return "DueToday";
        return due.DayNumber - asOf.DayNumber <= dueSoonDays ? "DueSoon" : "Scheduled";
    }

    public static FinancialObligationAgendaDto Compose(DateOnly asOf, int horizonDays, int dueSoonDays, Guid? ledgerBookId,
        DateTimeOffset generatedAt, IReadOnlyList<(FinancialObligationAgendaSourceDto Source, IReadOnlyList<FinancialObligationAgendaItemDto> Items)> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        var sources = parts.Select(static part => part.Source)
            .OrderBy(source => AllSources.ToList().IndexOf(source.Source)).ToArray();
        var items = parts.SelectMany(static part => part.Items)
            .OrderBy(static item => item.DueDate)
            .ThenBy(static item => AttentionRank(item.Attention))
            .ThenBy(static item => item.Category, StringComparer.Ordinal)
            .ThenBy(static item => item.Subject, StringComparer.Ordinal)
            .ThenBy(static item => item.ItemId, StringComparer.Ordinal)
            .ToArray();
        var totals = items.Where(static item => item.Currency is not null && item.ExpectedAmount is not null)
            .GroupBy(static item => (item.Category, Currency: item.Currency!))
            .OrderBy(static group => group.Key.Currency, StringComparer.Ordinal).ThenBy(static group => group.Key.Category, StringComparer.Ordinal)
            .Select(group => new FinancialObligationAgendaTotalDto(group.Key.Category, group.Key.Currency, group.Count(),
                group.Sum(static item => item.ExpectedAmount ?? 0m),
                group.Sum(static item => item.SettledAmount ?? 0m),
                group.Sum(static item => item.OutstandingAmount ?? 0m),
                group.Where(static item => item.Attention == "PastDue").Sum(static item => item.OutstandingAmount ?? 0m)))
            .ToArray();

        var included = sources.Count(static source => source.Status is "Included" or "Partial");
        var missing = sources.Where(static source => source.Status is not ("Included" or "Partial")).ToArray();
        var partial = sources.Where(static source => source.Status == "Partial").ToArray();
        var status = included == 0 ? "Unavailable" : missing.Length > 0 || partial.Length > 0 ? "Partial" : "Current";
        var warnings = new List<string>();
        if (missing.Length > 0)
            warnings.Add($"Not on this agenda: {string.Join("; ", missing.Select(static source => $"{source.Label} ({source.Status})"))}. Missing sources are not zero.");
        foreach (var source in partial)
            warnings.Add($"{source.Label}: {source.Detail}");
        var unquantified = items.Count(static item => item.ExpectedAmount is null);
        var pastDue = items.Count(static item => item.Attention == "PastDue");
        var detail = string.Create(CultureInfo.InvariantCulture,
            $"{items.Length} item(s) from {included} of {sources.Length} source(s); {pastDue} past due. {unquantified} item(s) carry a date without an established amount.");
        return new(asOf, horizonDays, dueSoonDays, ledgerBookId, status, detail, sources, items, totals, warnings, generatedAt);
    }

    private static int AttentionRank(string attention) => attention switch
    {
        "PastDue" => 0,
        "NeedsReview" => 1,
        "DueToday" => 2,
        "DueSoon" => 3,
        "Scheduled" => 4,
        "Elapsed" => 5,
        _ => 6
    };
}
