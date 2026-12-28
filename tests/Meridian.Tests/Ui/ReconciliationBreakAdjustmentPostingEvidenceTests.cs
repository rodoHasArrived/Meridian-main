using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Scenario tests for the posted-journal proof added in #4234: a break resolved or signed off as
/// "LedgerAdjusted" must be backed by the one adjusting journal that actually posted, in the case's
/// period, date and currency, and for the case's difference. Each case starts from a July bank-fee
/// break in a synthetic fund and edits the retained journal the way a preparer could before posting.
/// </summary>
public sealed class ReconciliationBreakAdjustmentPostingEvidenceTests : IDisposable
{
    private const string Fund = "fund-alpha";
    private const string July = "2026-07";
    private static readonly DateOnly StatementDate = new(2026, 7, 15);
    private static readonly Guid BookId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly ReconciliationBreakQueueScope Scope = new("tenant-1", "company-1");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-break-posting-{Guid.NewGuid():N}");
    private readonly Dictionary<Guid, ManualJournalEntryDraftDto> _drafts = [];
    private readonly FileReconciliationBreakQueueRepository _queue;
    private readonly ReconciliationBreakAdjustmentService _service;

    public ReconciliationBreakAdjustmentPostingEvidenceTests()
    {
        _queue = new FileReconciliationBreakQueueRepository(
            Path.Combine(_root, "queue"), NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        var store = Substitute.For<IManualJournalEntryDraftStore>();
        store.GetAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(call => _drafts.GetValueOrDefault(call.ArgAt<Guid>(1)));
        var workbench = Substitute.For<IManualJournalEntryWorkbenchService>();
        workbench.SaveDraftAsync(Arg.Any<SaveManualJournalEntryDraftRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var draft = call.Arg<SaveManualJournalEntryDraftRequest>().Draft with { Version = 1 };
                _drafts[draft.JournalEntryId] = draft;
                return draft;
            });
        _service = new ReconciliationBreakAdjustmentService(_queue, store, workbench.SaveDraftAsync);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // A controller rejects the bank-fee journal (or it is reversed or rebooked after posting). The
    // ordinary hold is released, because nothing is in flight, but the journal can no longer be the
    // proof behind a "LedgerAdjusted" resolution.
    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Rejected)]
    [InlineData(ManualJournalEntryStatusDto.Reversed)]
    [InlineData(ManualJournalEntryStatusDto.Rebooked)]
    public async Task LedgerAdjustedClaim_RefusesJournalWithNoCurrentPosting(ManualJournalEntryStatusDto status)
    {
        var (item, draft) = await PrepareCashBreakAsync("brk-withdrawn", statementMinusLedger: -125.50m);
        _drafts[draft.JournalEntryId] = draft with { Status = status };

        (await _service.GetResolutionBlockerAsync(item)).Should().BeNull(
            "a withdrawn journal no longer holds other resolutions of the break");
        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.BlockedReason.Should().Contain("no current posting");
        claim.Status.Should().Be(status.ToString());
        claim.ProjectedCashResidual.Should().BeNull("a withdrawn journal has no cash effect to project");
    }

    [Fact]
    public async Task LedgerAdjustedClaim_AcceptsPostedJournalThatWasLaterCloseLocked()
    {
        var (item, draft) = await PrepareCashBreakAsync("brk-locked", statementMinusLedger: -125.50m);
        _drafts[draft.JournalEntryId] = draft with { Status = ManualJournalEntryStatusDto.CloseLocked };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.BlockedReason.Should().BeNull("July closed after the fee posted; the posting still stands");
        claim.ProjectedCashResidual.Should().Be("0.00");
    }

    // The bank charged 125.50 USD. The preparer re-keyed the draft to EUR before posting.
    [Fact]
    public async Task LedgerAdjustedClaim_RefusesPostingInAnotherCurrency()
    {
        var (item, draft) = await PrepareCashBreakAsync("brk-eur", statementMinusLedger: -125.50m);
        _drafts[draft.JournalEntryId] = draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            Currency = "EUR",
            Lines = draft.Lines.Select(line => line with { Currency = "EUR" }).ToArray()
        };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.BlockedReason.Should().Contain("currency");
        claim.ProjectedCashResidual.Should().BeNull("an EUR posting cannot settle a USD cash difference");
    }

    [Fact]
    public async Task LedgerAdjustedClaim_RefusesPostingWhoseLinesMixCurrencies()
    {
        var (item, draft) = await PrepareCashBreakAsync("brk-mixed", statementMinusLedger: -125.50m);
        _drafts[draft.JournalEntryId] = draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            Lines = [draft.Lines[0], draft.Lines[1] with { Currency = "CAD" }]
        };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.BlockedReason.Should().Contain("currency");
        claim.ProjectedCashResidual.Should().BeNull();
    }

    // The fee is on the 15 July statement. A journal dated the 16th is a different cash day even
    // though it sits in the same period.
    [Fact]
    public async Task LedgerAdjustedClaim_RefusesPostingOnAnotherAccountingDate()
    {
        var (item, draft) = await PrepareCashBreakAsync("brk-date", statementMinusLedger: -125.50m);
        _drafts[draft.JournalEntryId] = draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            AccountingDate = StatementDate.AddDays(1)
        };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.BlockedReason.Should().Contain("date");
        claim.ProjectedCashResidual.Should().BeNull();
    }

    // The statement shows 500 USD more cash than the ledger, so the correction must debit cash.
    // A journal with the right amount but the sides swapped doubles the difference instead.
    [Fact]
    public async Task LedgerAdjustedClaim_RefusesRightAmountPostedInTheWrongDirection()
    {
        var (item, draft) = await PrepareCashBreakAsync(
            "brk-direction", statementMinusLedger: 500m, debit: "Liabilities:Suspense", credit: "Assets:Cash");
        _drafts[draft.JournalEntryId] = draft with { Status = ManualJournalEntryStatusDto.Posted };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.ProjectedCashResidual.Should().Be("1000");
        claim.BlockedReason.Should().Contain("cash difference");
    }

    [Fact]
    public async Task CashMismatch_NonCashJournal_CannotProveLedgerAdjustment()
    {
        var (item, draft) = await PrepareCashBreakAsync(
            "brk-noncash", 500m, "Assets:Receivables", "Liabilities:Suspense");
        _drafts[draft.JournalEntryId] = draft with { Status = ManualJournalEntryStatusDto.Posted };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.ProjectedCashResidual.Should().BeNull();
        claim.BlockedReason.Should().Contain("cash effect");
    }

    [Fact]
    public async Task RetainedCashComparison_RequiresCashProofEvenOnAmountMismatch()
    {
        var (item, draft) = await PrepareCashBreakAsync(
            "brk-retained", 500m, "Assets:Receivables", "Liabilities:Suspense");
        _drafts[draft.JournalEntryId] = draft with { Status = ManualJournalEntryStatusDto.Posted };
        var retained = item with
        {
            Category = ReconciliationBreakCategory.AmountMismatch,
            StatementEvidence = new(item.RunId, "synthetic", new("exact", 1, StatementDate, "policy"),
                new("exact", "Statement minus ledger", null, "Cash balance", [], [], [],
                    [new("Cash balance", "USD", "120500", "120000", "500", "0")]))
        };

        var claim = await _service.ReviewAsync(retained, requirePosting: true);

        claim!.BlockedReason.Should().Contain("cash effect");
    }

    [Theory]
    [InlineData("Assets:Cash")]
    [InlineData("assets:cash")]
    public async Task CashMismatch_OffsettingCashLegs_CannotProveCorrection(string creditPath)
    {
        var (item, draft) = await PrepareCashBreakAsync(
            "brk-offset", 500m, "Assets:Cash", "Liabilities:Suspense");
        _drafts[draft.JournalEntryId] = draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            Lines = [draft.Lines[0], draft.Lines[1] with { AccountPath = creditPath }]
        };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.ProjectedCashResidual.Should().BeNull();
        claim.BlockedReason.Should().Contain("cash effect");
    }

    [Fact]
    public async Task CashMismatch_UnidentifiableCashLeg_RequiresEvidence()
    {
        var (item, draft) = await PrepareCashBreakAsync(
            "brk-unidentified", 500m, "Assets:Cash", "Liabilities:Suspense");
        _drafts[draft.JournalEntryId] = draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            Lines = [draft.Lines[0] with { LedgerAccountFinancialAccountId = "other-account" }, draft.Lines[1]]
        };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.ProjectedCashResidual.Should().BeNull();
        claim.BlockedReason.Should().Contain("cash effect");
    }

    [Fact]
    public async Task CashMismatch_CorrectSignedCashMovement_ProvesCorrection()
    {
        var (item, draft) = await PrepareCashBreakAsync(
            "brk-correct", 500m, "Assets:Cash", "Liabilities:Suspense");
        _drafts[draft.JournalEntryId] = draft with { Status = ManualJournalEntryStatusDto.Posted };

        var claim = await _service.ReviewAsync(item, requirePosting: true);

        claim!.ProjectedCashResidual.Should().Be("0");
        claim.BlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task AmountOnlyBreak_ExactBalancedJournal_RemainsSupported()
    {
        var item = await SeedBreakAsync("brk-amount-only", variance: -500m);
        var prepared = await _service.PrepareAsync(Scope, Request(item) with
        {
            DebitAccountPath = "Assets:Receivables",
            CreditAccountPath = "Liabilities:Suspense"
        }, "controller-1");
        _drafts[prepared.Draft.JournalEntryId] = prepared.Draft with { Status = ManualJournalEntryStatusDto.Posted };

        var claim = await _service.ReviewAsync(prepared.Break, requirePosting: true);

        claim!.ProjectedCashResidual.Should().BeNull();
        claim.BlockedReason.Should().BeNull();
    }

    // A break with only a headline difference (no typed cash comparison) has nothing to project,
    // so both sides of the posted journal must equal the difference exactly.
    [Theory]
    [InlineData(new[] { 125.50 }, new[] { 125.50 }, true)]
    [InlineData(new[] { 100.00, 25.50 }, new[] { 125.50 }, true)]
    [InlineData(new[] { 125.50 }, new[] { 125.00 }, false)]
    [InlineData(new[] { 125.49 }, new[] { 125.49 }, false)]
    [InlineData(new[] { 125.50, 125.50 }, new[] { 251.00 }, false)]
    public async Task LedgerAdjustedClaim_AmountOnlyBreakNeedsBothSidesToEqualTheDifference(
        double[] debits, double[] credits, bool accepted)
    {
        var item = await SeedBreakAsync("brk-amount", variance: 125.50m);
        var prepared = await _service.PrepareAsync(Scope, Request(item), "controller-1");
        var lines = debits.Select((amount, i) => prepared.Draft.Lines[0] with { LineId = $"debit-{i}", Amount = (decimal)amount })
            .Concat(credits.Select((amount, i) => prepared.Draft.Lines[1] with { LineId = $"credit-{i}", Amount = (decimal)amount }))
            .ToArray();
        _drafts[prepared.Draft.JournalEntryId] = prepared.Draft with { Status = ManualJournalEntryStatusDto.Posted, Lines = lines };

        var claim = await _service.ReviewAsync(prepared.Break, requirePosting: true);

        claim!.ProjectedCashResidual.Should().BeNull();
        if (accepted)
            claim.BlockedReason.Should().BeNull();
        else
            claim.BlockedReason.Should().Contain("does not agree with the case difference");
    }

    [Fact]
    public async Task Prepare_RefusesJournalOutsideTheCaseDateOrPeriodAndCreatesNothing()
    {
        var item = await SeedBreakAsync("brk-period", variance: 125.50m, period: July, asOfDate: StatementDate);

        var wrongPeriod = () => _service.PrepareAsync(Scope, Request(item) with { PeriodId = "2026-08" }, "controller-1");
        await wrongPeriod.Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*accounting date and period*");
        var wrongDate = () => _service.PrepareAsync(Scope, Request(item) with { AccountingDate = new DateOnly(2026, 7, 31) }, "controller-1");
        await wrongDate.Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*accounting date and period*");
        _drafts.Should().BeEmpty();
        (await _queue.GetByIdAsync(Scope, item.BreakId))!.EvidenceLinks.Should().BeNullOrEmpty();

        var prepared = await _service.PrepareAsync(Scope, Request(item) with { PeriodId = " 2026-07 " }, "controller-1");
        prepared.Draft.PeriodId.Should().Be(July);
        prepared.Draft.AccountingDate.Should().Be(StatementDate);
    }

    [Fact]
    public void AdjustmentUnavailable_RequiresOneCurrencyComparisonThatAgreesWithTheHeadline()
    {
        var baseline = Break("brk-static", variance: 500m) with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 1000m, 1500m, 500m, 0m, "USD")]
        };
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(baseline).Should().BeNull();
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(baseline with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 1500m, 1000m, -500m, 0m, "USD")]
        }).Should().BeNull("the journal amount is the absolute difference in either direction");

        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(baseline with
        {
            Measures =
            [
                new(ReconciliationBreakMeasureKindDto.Value, 1000m, 1500m, 500m, 0m, "USD"),
                new(ReconciliationBreakMeasureKindDto.Value, 1000m, 1500m, 500m, 0m, "CAD")
            ]
        }).Should().Contain("one currency");
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(baseline with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 1000m, 1400m, 400m, 0m, "USD")]
        }).Should().Contain("agree with the journal amount");
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(baseline with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 1000m, 1500m, 500m, 0m, "usd")]
        }).Should().Contain("one currency", "the unit must be an ISO currency code, not free text");
    }

    [Fact]
    public void AdjustmentUnavailable_AnUncomputedValueComparisonCannotSupplyAnAmount()
    {
        var item = Break("brk-uncomputed", variance: 500m) with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 1000m, null, null, 0m, "USD", "Statement balance missing")]
        };

        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item).Should().Contain("monetary comparison is required");
    }

    [Theory]
    [InlineData(ReconciliationBreakCategory.AmountMismatch, 125.50, null)]
    [InlineData(ReconciliationBreakCategory.CashMismatch, 125.50, null)]
    [InlineData(ReconciliationBreakCategory.CashMismatch, 0, "no nonzero adjustment amount")]
    [InlineData(ReconciliationBreakCategory.TimingMismatch, 125.50, "monetary comparison is required")]
    [InlineData(ReconciliationBreakCategory.MissingLedgerCoverage, 125.50, "monetary comparison is required")]
    public void AdjustmentUnavailable_HeadlineOnlyBreaks(ReconciliationBreakCategory category, double variance, string? reason)
    {
        var item = Break("brk-headline", (decimal)variance) with { Category = category };

        var unavailable = ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item);

        if (reason is null)
            unavailable.Should().BeNull();
        else
            unavailable.Should().Contain(reason);
    }

    [Fact]
    public void AdjustmentUnavailable_RequiresARetainedFundProfileAndLedgerBook()
    {
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(Break("brk-nofund", 5m) with { FundProfileId = " " })
            .Should().Contain("fund profile and ledger book");
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(Break("brk-nobook", 5m) with { LedgerBookId = null })
            .Should().Contain("fund profile and ledger book");
    }

    private async Task<(ReconciliationBreakQueueItem Item, ManualJournalEntryDraftDto Draft)> PrepareCashBreakAsync(
        string breakId,
        decimal statementMinusLedger,
        string debit = "Expenses:Bank Fees",
        string credit = "Assets:Cash")
    {
        const decimal ledgerCash = 120_000m;
        var item = await SeedBreakAsync(breakId, Math.Abs(statementMinusLedger), period: July, asOfDate: StatementDate,
            category: ReconciliationBreakCategory.CashMismatch,
            measures: [new(ReconciliationBreakMeasureKindDto.Value, ledgerCash, ledgerCash + statementMinusLedger, statementMinusLedger, 0m, "USD")]);
        var prepared = await _service.PrepareAsync(Scope, Request(item) with
        {
            DebitAccountPath = debit,
            CreditAccountPath = credit
        }, "controller-1");
        prepared.Draft.Lines.Should().OnlyContain(line => line.Amount == Math.Abs(statementMinusLedger) && line.Currency == "USD");
        return (prepared.Break, prepared.Draft);
    }

    private static PrepareReconciliationBreakAdjustmentRequest Request(ReconciliationBreakQueueItem item)
        => new(item.BreakId, item.Version, StatementDate, July, "usd",
            "Expenses/Bank Fees", "Assets/Cash", "Unbooked bank fee found on the July statement.");

    private static ReconciliationBreakQueueItem Break(string breakId, decimal variance)
    {
        var now = DateTimeOffset.UtcNow;
        return new ReconciliationBreakQueueItem(
            breakId, "run-1", "Synthetic strategy", ReconciliationBreakCategory.AmountMismatch, ReconciliationBreakQueueStatus.Open,
            variance, "Cash differs from the bank statement.", AssignedTo: null, DetectedAt: now, LastUpdatedAt: now,
            LedgerBookId: BookId)
        {
            TenantId = Scope.TenantId,
            CompanyId = Scope.CompanyId,
            FundProfileId = Fund
        };
    }

    private async Task<ReconciliationBreakQueueItem> SeedBreakAsync(
        string breakId,
        decimal variance,
        string? period = null,
        DateOnly? asOfDate = null,
        ReconciliationBreakCategory category = ReconciliationBreakCategory.AmountMismatch,
        IReadOnlyList<ReconciliationBreakMeasureDto>? measures = null)
    {
        var item = Break(breakId, variance) with
        {
            Category = category,
            SourceType = "statement",
            AccountingPeriodId = period,
            AsOfDate = asOfDate,
            Measures = measures
        };
        (await _queue.CreateIfMissingAsync(Scope, item)).Should().BeTrue();
        var retained = (await _queue.GetByIdAsync(Scope, breakId))!;
        retained.AccountingPeriodId.Should().Be(period);
        retained.AsOfDate.Should().Be(asOfDate);
        return retained;
    }
}
