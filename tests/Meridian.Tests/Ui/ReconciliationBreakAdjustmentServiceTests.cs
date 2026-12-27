using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Tests the two-way link between a reconciliation break and its adjusting journal, against
/// the real file-backed break queue so the audited evidence link is exercised.
/// </summary>
public sealed class ReconciliationBreakAdjustmentServiceTests : IDisposable
{
    private const string Fund = "fund-alpha";
    private static readonly Guid BookId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly ReconciliationBreakQueueScope Scope = new("tenant-1", "company-1");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-break-adjustment-{Guid.NewGuid():N}");
    private readonly Dictionary<Guid, ManualJournalEntryDraftDto> _drafts = [];
    private readonly FileReconciliationBreakQueueRepository _queue;
    private readonly ReconciliationBreakAdjustmentService _service;

    public ReconciliationBreakAdjustmentServiceTests()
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

    [Fact]
    public async Task Prepare_CreatesAdjustingDraftAndLinksBreakBothWays()
    {
        var item = await SeedBreakAsync("brk-1", variance: -125.50m);

        var result = await _service.PrepareAsync(Scope, Request(item), "controller-1");

        result.DraftAlreadyExisted.Should().BeFalse();
        var draft = result.Draft;
        draft.ReconciliationBreakId.Should().Be("brk-1");
        draft.IsAdjustingEntry.Should().BeTrue();
        draft.FundProfileId.Should().Be(Fund);
        draft.LedgerBookId.Should().Be(BookId);
        draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft);
        draft.EvidenceLinks.Should().Contain("reconciliation-break://brk-1");
        draft.TreasuryContext!.IdempotencyKey.Should().Be("recon-break-adjustment|brk-1");
        draft.Lines.Should().HaveCount(2).And.OnlyContain(line => line.Amount == 125.50m, "the amount defaults to the absolute variance");
        draft.Lines.Single(line => line.Side == AccountingTemplateLineSideDto.Debit).AccountPath.Should().Be("Expenses/Bank Fees");

        var journalLink = ReconciliationBreakAdjustmentService.BuildJournalLink(Fund, draft.JournalEntryId);
        result.Break.EvidenceLinks.Should().Contain(journalLink);
        var retained = await _queue.GetByIdAsync(Scope, "brk-1");
        retained!.EvidenceLinks.Should().Contain(journalLink);
        retained.Status.Should().Be(ReconciliationBreakQueueStatus.Open, "preparing an adjustment never resolves the break");
        (await _queue.GetAuditHistoryAsync("brk-1")).Should().NotBeEmpty("the link is an audited casework command");
    }

    [Theory]
    [InlineData(500, "Assets:Cash", "Liabilities:Suspense")]
    [InlineData(-500, "Liabilities:Suspense", "Assets/Cash")]
    public async Task Review_UsesSignedCashEffectAndExactLines(int difference, string debit, string credit)
    {
        var item = await SeedBreakAsync("brk-cash", variance: Math.Abs(difference));
        var result = await _service.PrepareAsync(Scope, Request(item) with
        {
            DebitAccountPath = debit,
            CreditAccountPath = credit
        }, "controller-1");
        var comparison = result.Break with
        {
            Category = ReconciliationBreakCategory.CashMismatch,
            SourceType = "statement",
            AccountingPeriodId = result.Draft.PeriodId,
            AsOfDate = result.Draft.AccountingDate,
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 120000m, 120000m + difference, difference, 1m, "USD")]
        };

        var draftReview = await _service.ReviewAsync(comparison);
        draftReview!.BlockedReason.Should().Contain("post it or reject it");
        draftReview.ProjectedCashResidual.Should().Be("0");
        draftReview.Lines.Should().Equal(
            new ReconciliationAdjustmentLine("Debit", debit, "500", "USD"),
            new ReconciliationAdjustmentLine("Credit", credit, "500", "USD"));

        _drafts[result.Draft.JournalEntryId] = result.Draft with { Status = ManualJournalEntryStatusDto.Posted };
        (await _service.ReviewAsync(comparison))!.BlockedReason.Should().BeNull();
        (await _service.ReviewAsync(comparison with { AccountingPeriodId = "elsewhere" }))!.ProjectedCashResidual.Should().BeNull();
        (await _service.ReviewAsync(result.Break))!.ProjectedCashResidual.Should().BeNull();
        (await _service.ReviewAsync(comparison, requirePosting: true))!.BlockedReason.Should().BeNull();
        (await _service.ReviewAsync(comparison with { AccountingPeriodId = "elsewhere" }, requirePosting: true))!
            .BlockedReason.Should().Contain("period");
        _drafts[result.Draft.JournalEntryId] = result.Draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            Lines = result.Draft.Lines.Select(line => line with { Amount = 400m }).ToArray()
        };
        (await _service.ReviewAsync(comparison, requirePosting: true))!.BlockedReason.Should().Contain("cash difference");
        (await _service.ReviewAsync(result.Break, requirePosting: true))!.BlockedReason.Should().Contain("amount");
    }

    [Fact]
    public async Task Prepare_RefusesQuantityOnlyAndWrongComparisonCurrency()
    {
        var item = await SeedBreakAsync("brk-quantity", variance: 500m);
        ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(item with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Quantity, 0m, 500m, 500m, 0m, "units")]
        }).Should().Contain("monetary");
        var money = item with { BreakId = "brk-currency", Measures = [new(ReconciliationBreakMeasureKindDto.Value, 1000m, 1500m, 500m, 0m, "CAD")] };
        (await _queue.CreateIfMissingAsync(Scope, money)).Should().BeTrue();
        var retained = await _queue.GetByIdAsync(Scope, money.BreakId);
        var request = () => _service.PrepareAsync(Scope, Request(retained!), "controller-1");
        await request.Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*currency*");
        _drafts.Should().BeEmpty();
    }

    [Fact]
    public async Task MigratedBreak_ReusesOriginalDraftAndHonorsItsPostingStatus()
    {
        var original = await SeedBreakAsync("legacy", 25m, sourceBreakId: "source-1");
        var prepared = await _service.PrepareAsync(Scope, Request(original), "controller-1");
        await _queue.CreateOrMigrateAsync(original with { BreakId = "current" }, original.BreakId);
        var current = (await _queue.GetByIdAsync(Scope, "current"))!;
        var retry = await _service.PrepareAsync(Scope, Request(current), "controller-1");
        retry.Draft.JournalEntryId.Should().Be(prepared.Draft.JournalEntryId);
        _drafts.Should().ContainSingle();
        (await _service.GetResolutionBlockerAsync(current)).Should().Contain("Draft");
        _drafts[prepared.Draft.JournalEntryId] = prepared.Draft with { Status = ManualJournalEntryStatusDto.Posted };
        (await _service.ReviewAsync(current, requirePosting: true))!.BlockedReason.Should().BeNull();
        _drafts[prepared.Draft.JournalEntryId] = prepared.Draft with { Status = ManualJournalEntryStatusDto.Rejected };
        (await _service.GetResolutionBlockerAsync(current)).Should().BeNull();
    }

    [Fact]
    public async Task Review_RejectsForeignPostedJournalAndDoesNotExposeItsContents()
    {
        var item = await SeedBreakAsync("brk-link", variance: 500m);
        var result = await _service.PrepareAsync(Scope, Request(item), "controller-1");
        _drafts[result.Draft.JournalEntryId] = result.Draft with
        {
            Status = ManualJournalEntryStatusDto.Posted,
            ReconciliationBreakId = "other"
        };
        var review = await _service.ReviewAsync(result.Break);
        review!.BlockedReason.Should().Contain("does not belong");
        review.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task Prepare_IsIdempotentPerBreak()
    {
        var item = await SeedBreakAsync("brk-2", variance: 40m);
        var first = await _service.PrepareAsync(Scope, Request(item), "controller-1");

        var second = await _service.PrepareAsync(Scope, Request(item) with { Amount = 999m }, "controller-1");

        second.DraftAlreadyExisted.Should().BeTrue();
        second.Draft.JournalEntryId.Should().Be(first.Draft.JournalEntryId);
        second.Draft.Lines.Should().OnlyContain(line => line.Amount == 40m, "a repeat call never rewrites the prepared journal");
        _drafts.Should().ContainSingle();
    }

    [Fact]
    public async Task Prepare_RejectsStaleVersionResolvedBreakAndUnscopedBreak()
    {
        var item = await SeedBreakAsync("brk-3", variance: 10m);
        var stale = () => _service.PrepareAsync(Scope, Request(item) with { ExpectedVersion = item.Version + 7 }, "controller-1");
        await stale.Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*changed*");

        var resolved = await SeedBreakAsync("brk-4", variance: 10m, status: ReconciliationBreakQueueStatus.Resolved);
        var onResolved = () => _service.PrepareAsync(Scope, Request(resolved), "controller-1");
        await onResolved.Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*only an open or in-review*");

        var unbound = await SeedBreakAsync("brk-5", variance: 10m, withCloseScope: false);
        var onUnbound = () => _service.PrepareAsync(Scope, Request(unbound), "controller-1");
        await onUnbound.Should().ThrowAsync<ReconciliationBreakAdjustmentConflictException>().WithMessage("*fund profile and ledger book*");

        var otherTenant = () => _service.PrepareAsync(new ReconciliationBreakQueueScope("tenant-2", "company-1"), Request(item), "controller-1");
        await otherTenant.Should().ThrowAsync<KeyNotFoundException>();
        _drafts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Draft, true)]
    [InlineData(ManualJournalEntryStatusDto.NeedsFix, true)]
    [InlineData(ManualJournalEntryStatusDto.Submitted, true)]
    [InlineData(ManualJournalEntryStatusDto.Approved, true)]
    [InlineData(ManualJournalEntryStatusDto.Posted, false)]
    [InlineData(ManualJournalEntryStatusDto.Rejected, false)]
    [InlineData(ManualJournalEntryStatusDto.Reversed, false)]
    [InlineData(ManualJournalEntryStatusDto.Rebooked, false)]
    [InlineData(ManualJournalEntryStatusDto.CloseLocked, false)]
    public async Task ResolutionBlocker_HoldsBreakUntilAdjustmentPostsOrIsRejected(
        ManualJournalEntryStatusDto journalStatus, bool blocked)
    {
        var item = await SeedBreakAsync("brk-6", variance: 75m);
        var result = await _service.PrepareAsync(Scope, Request(item), "controller-1");
        _drafts[result.Draft.JournalEntryId] = result.Draft with { Status = journalStatus };

        var blocker = await _service.GetResolutionBlockerAsync(result.Break);

        if (blocked)
            blocker.Should().Contain(journalStatus.ToString()).And.Contain("post it or reject it");
        else
            blocker.Should().BeNull();
    }

    // test-gap-F002: a link the service cannot read, or a journal it cannot find, holds the break
    // rather than letting it resolve as if no adjustment existed.
    [Fact]
    public async Task ResolutionBlocker_HoldsBreakWhoseAdjustmentLinkIsUnreadable()
    {
        var item = await SeedBreakAsync("brk-8", variance: 5m);
        var withBadLink = item with { EvidenceLinks = [$"{ReconciliationBreakAdjustmentService.JournalLinkScheme}{Fund}/not-a-guid"] };

        (await _service.GetResolutionBlockerAsync(withBadLink)).Should().Contain("unreadable adjusting-journal link");
    }

    [Fact]
    public async Task ResolutionBlocker_HoldsBreakWhoseLinkedJournalIsMissing()
    {
        var item = await SeedBreakAsync("brk-9", variance: 5m);
        var missing = Guid.Parse("99999999-9999-9999-9999-999999999999");
        var withMissing = item with { EvidenceLinks = [ReconciliationBreakAdjustmentService.BuildJournalLink(Fund, missing)] };

        (await _service.GetResolutionBlockerAsync(withMissing)).Should().Contain("could not be found");
    }

    [Fact]
    public async Task ResolutionBlocker_IgnoresBreaksWithoutAnAdjustment()
    {
        var item = await SeedBreakAsync("brk-7", variance: 5m);

        (await _service.GetResolutionBlockerAsync(item)).Should().BeNull();
    }

    private static PrepareReconciliationBreakAdjustmentRequest Request(ReconciliationBreakQueueItem item)
        => new(item.BreakId, item.Version, new DateOnly(2026, 7, 15), "2026-07", "usd",
            "Expenses/Bank Fees", "Assets/Cash", "Unbooked bank fee found on the July statement.");

    private async Task<ReconciliationBreakQueueItem> SeedBreakAsync(
        string breakId,
        decimal variance,
        ReconciliationBreakQueueStatus status = ReconciliationBreakQueueStatus.Open,
        bool withCloseScope = true,
        string? sourceBreakId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var item = new ReconciliationBreakQueueItem(
            breakId, "run-1", "Synthetic strategy", ReconciliationBreakCategory.AmountMismatch, status,
            variance, "Cash differs from the bank statement.", AssignedTo: null, DetectedAt: now, LastUpdatedAt: now,
            LedgerBookId: withCloseScope ? BookId : null, SourceBreakId: sourceBreakId)
        {
            TenantId = Scope.TenantId,
            CompanyId = Scope.CompanyId,
            FundProfileId = withCloseScope ? Fund : null
        };
        (await _queue.CreateIfMissingAsync(Scope, item)).Should().BeTrue();
        return (await _queue.GetByIdAsync(Scope, breakId))!;
    }
}
