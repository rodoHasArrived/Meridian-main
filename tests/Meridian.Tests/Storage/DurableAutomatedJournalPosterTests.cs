using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Tests the ledger spine unification: approved automated journal drafts post durably
/// through ILedgerJournalStore first, with the in-memory projection kept in step.
/// </summary>
public sealed class DurableAutomatedJournalPosterTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 07, 05, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid PeriodId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
    private static readonly Guid LedgerBookId = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    private static AutomatedJournalApproval ApprovedFeeDraft()
    {
        var draft = AutomatedJournalDraftProjector.Project(new AutomatedJournalEvent(
            AutomatedJournalEventKind.ManagementFeeAccrued,
            "FUND-ALPHA",
            Amount: 1_200m,
            AsOf,
            IdempotencyKey: "mgmt-fee|fund-alpha|2026-Q2"));
        return AutomatedJournalApproval
            .Submit(draft, "automation", AsOf, "fee accrual")
            .Approve("controller", AsOf, "reviewed", ["/evidence/fees/2026-Q2"]);
    }

    [Fact]
    public async Task PostAsync_AppendsDurablyThenPostsProjectionAndTransitions()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.GetByAggregateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns([]);
        LedgerJournalEntryWrite? captured = null;
        store.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo => { var write = callInfo.ArgAt<LedgerJournalEntryWrite>(0); captured = write; });
        var poster = new DurableAutomatedJournalPoster(store);
        var projection = new Meridian.Ledger.Ledger();
        var approval = ApprovedFeeDraft();

        var posted = await poster.PostAsync(
            approval, PeriodId, "controller", AsOf, "posted", ["/evidence/fees/2026-Q2"], LedgerBookId, 1, projection);

        posted.Status.Should().Be(AutomatedJournalApprovalStatus.Posted);
        captured.Should().NotBeNull();
        captured!.PeriodId.Should().Be(PeriodId);
        captured.AggregateId.Should().Be(approval.ApprovalId);
        captured.Entry.JournalEntryId.Should().Be(approval.JournalEntryId);
        captured.Entry.Lines.Sum(line => line.Debit).Should().Be(captured.Entry.Lines.Sum(line => line.Credit));

        projection.Journal.Should().ContainSingle(
            "the in-memory projection must stay in step with the durable spine");
        projection.Journal[0].JournalEntryId.Should().Be(captured.Entry.JournalEntryId);
    }

    [Fact]
    public async Task PostAsync_AsPostingTarget_AppendsGovernedWriteFromSharedContext()
    {
        var aggregateId = Guid.Parse("af8bd6c2-b624-4ec4-b5be-577d09eeebf9");
        var store = Substitute.For<ILedgerJournalStore>();
        store.GetByAggregateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns([]);
        LedgerJournalEntryWrite? captured = null;
        store.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo => { var write = callInfo.ArgAt<LedgerJournalEntryWrite>(0); captured = write; });
        var projection = new Meridian.Ledger.Ledger();
        IAutomatedJournalPostingTarget target = new DurableAutomatedJournalPoster(store, projection);
        var approval = ApprovedFeeDraft();

        var posted = await target.PostAsync(
            approval,
            new AutomatedJournalPostingContext(
                PeriodId,
                "controller",
                AsOf,
                "posted",
                ["/evidence/fees/2026-Q2"],
                LedgerBookId,
                1,
                aggregateId));

        posted.Status.Should().Be(AutomatedJournalApprovalStatus.Posted);
        captured.Should().NotBeNull();
        captured!.AggregateId.Should().Be(aggregateId);
        captured.PeriodId.Should().Be(PeriodId);
        projection.Journal.Should().ContainSingle()
            .Which.JournalEntryId.Should().Be(approval.JournalEntryId);
    }

    [Fact]
    public async Task PostAsync_DurableFailure_LeavesApprovalUnposted()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.GetByAggregateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns([]);
        store.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("wal full"));
        var poster = new DurableAutomatedJournalPoster(store);
        var projection = new Meridian.Ledger.Ledger();
        var approval = ApprovedFeeDraft();

        var act = () => poster.PostAsync(
            approval, PeriodId, "controller", AsOf, "posted", ["/evidence/fees/2026-Q2"], LedgerBookId, 1, projection);

        await act.Should().ThrowAsync<IOException>();
        approval.Status.Should().Be(AutomatedJournalApprovalStatus.Approved,
            "a storage failure must not mark the approval posted");
        projection.Journal.Should().BeEmpty("the projection must not diverge from the durable spine");
    }

    [Fact]
    public async Task PostAsync_UnapprovedDraft_ThrowsBeforeAppending()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        var poster = new DurableAutomatedJournalPoster(store);
        var draft = AutomatedJournalDraftProjector.Project(new AutomatedJournalEvent(
            AutomatedJournalEventKind.ManagementFeeAccrued, "FUND-ALPHA", 100m, AsOf));
        var submittedOnly = AutomatedJournalApproval.Submit(draft, "automation", AsOf, "fee accrual");

        var act = () => poster.PostAsync(
            submittedOnly, PeriodId, "controller", AsOf, "posted", ["/evidence"], LedgerBookId, 1, projectionLedger: null);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _ = store.DidNotReceive().AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostAsync_AlreadyPostedApproval_IsIdempotentWithoutStoreAccess()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        var approval = ApprovedFeeDraft();
        var posted = approval.PostTo(
            new Meridian.Ledger.Ledger(),
            "controller",
            AsOf,
            "posted",
            ["/evidence/fees/2026-Q2"]);
        var poster = new DurableAutomatedJournalPoster(store);

        var replayed = await poster.PostAsync(
            posted, PeriodId, "controller", AsOf, "retry", ["/evidence/fees/2026-Q2"], LedgerBookId, 1);

        replayed.Should().BeSameAs(posted);
        _ = store.DidNotReceive().GetByAggregateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        _ = store.DidNotReceive().AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PostAsync_ApprovedApprovalAlreadyRetained_TransitionsWithoutSecondAppend()
    {
        var approval = ApprovedFeeDraft();
        LedgerJournalEntryRecord? retained = null;
        var store = Substitute.For<ILedgerJournalStore>();
        store.GetByAggregateAsync(approval.ApprovalId, Arg.Any<CancellationToken>())
            .Returns(_ => retained is null ? [] : [retained]);
        store.AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask).AndDoes(callInfo =>
            {
                var write = callInfo.ArgAt<LedgerJournalEntryWrite>(0);
                retained = new LedgerJournalEntryRecord(
                    write.Entry,
                    write.AggregateId,
                    write.PeriodId,
                    write.CommandId,
                    write.CorrelationId,
                    GlobalSequence: 41,
                    CreatedAt: AsOf,
                    write.AccountingBasis,
                    write.AccountingPolicyId,
                    write.AccountingPolicyVersion,
                    write.RuleId,
                    write.RuleVersion,
                    write.SourceEventId,
                    write.SourceJournalEntryId,
                    write.PostingKind,
                    write.AdjustmentApproval);
            });
        var poster = new DurableAutomatedJournalPoster(store);

        await poster.PostAsync(
            approval, PeriodId, "controller", AsOf, "retry after response loss", ["/evidence/fees/2026-Q2"], LedgerBookId, 1);
        var posted = await poster.PostAsync(
            approval, PeriodId, "controller", AsOf, "retry after response loss", ["/evidence/fees/2026-Q2"], LedgerBookId, 1);

        posted.Status.Should().Be(AutomatedJournalApprovalStatus.Posted);
        _ = store.Received(1).AppendAsync(Arg.Any<LedgerJournalEntryWrite>(), Arg.Any<CancellationToken>());
    }
}
