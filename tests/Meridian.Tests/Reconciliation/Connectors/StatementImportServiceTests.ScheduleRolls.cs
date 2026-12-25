using FluentAssertions;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Xunit;

namespace Meridian.Tests.Reconciliation.Connectors;

/// <summary>
/// A rolling statement schedule while the ledger and the operator move around it: a period that closes
/// early, an edit or a delete during another fetch, and an outcome that arrives for the period just left.
/// </summary>
public sealed partial class StatementImportServiceTests
{
    private static readonly DateTimeOffset July6 = new(2026, 7, 6, 6, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ScheduleRunner_PeriodClosedBeforeItSettled_MovesOnAndKeepsSayingSo()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        // The last fetch that succeeded was on day 2, and June was closed the same day.
        await store.RecordRunAsync("rolling", june.AccountingScope, July6.AddDays(-4), "Imported");
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service) { NextPeriod = July(june), ClosedScope = june.AccountingScope };
        var runner = new StatementFetchScheduleRunner(store, _service, ingestion);

        (await runner.RunDueSchedulesAsync(July6)).Should().Be(1);

        var moved = (await store.ListAsync()).Single();
        moved.PeriodEnd.Should().Be(new DateOnly(2026, 7, 31));
        ingestion.LastCommand!.AccountingScope.Should().Be(July(june).Scope);
        moved.RollForwardNote.Should().Be("The period ending 2026-06-30 closed before a settled fetch; review its statement coverage.");

        (await runner.RunDueSchedulesAsync(July6.AddHours(25))).Should().Be(1);
        var later = (await store.ListAsync()).Single();
        later.LastAttemptAtUtc.Should().Be(July6.AddHours(25));
        later.VisibleStatus.Should().StartWith(later.LastRunStatus!).And.EndWith(moved.RollForwardNote!, "a later run does not settle the closed period");
    }

    [Theory]
    [InlineData(false, "The periods ending 2026-06-30, 2026-07-31 closed before a settled fetch; review their statement coverage.")]
    [InlineData(true, "The period ending 2026-07-31 closed before a settled fetch; review its statement coverage.")]
    public async Task ScheduleRunner_SeveralClosedPeriods_AreAllPassedAndNamed(bool juneSettled, string note)
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        if (juneSettled)
            await store.RecordRunAsync("rolling", june.AccountingScope, July6, "Imported");
        var august = new StatementAccountingPeriod(new DateOnly(2026, 8, 1), July(june).Scope with { AsOfDate = new DateOnly(2026, 8, 31) });
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service)
        {
            ClosedScope = june.AccountingScope,
            ClosedPeriodEnds = [new DateOnly(2026, 7, 31)],
            NextPeriod = august
        };

        (await new StatementFetchScheduleRunner(store, _service, ingestion).RunDueSchedulesAsync(July6.AddMonths(2))).Should().Be(1);

        var moved = (await store.ListAsync()).Single();
        moved.AccountingScope.Should().Be(august.Scope);
        moved.RollForwardNote.Should().Be(note);
        ingestion.LastCommand!.AccountingScope.Should().Be(august.Scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduleRunner_ClosedPeriodWithNoOpenOneAfterIt_WaitsVisibly(bool juneSettled)
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        if (juneSettled)
            await store.RecordRunAsync("rolling", june.AccountingScope, July6, "Imported");
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service)
        {
            ClosedScope = june.AccountingScope,
            ClosedPeriodEnds = [new DateOnly(2026, 7, 31)]
        };
        var runner = new StatementFetchScheduleRunner(store, _service, ingestion);
        var now = July6.AddMonths(1);

        (await runner.RunDueSchedulesAsync(now)).Should().Be(0, "nothing can be fetched into a closed period");

        var waiting = (await store.ListAsync()).Single();
        waiting.PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
        waiting.LastAttemptAtUtc.Should().Be(now, "it looks again at its next cadence, not every minute");
        waiting.VisibleStatus.Should().StartWith("Waiting: the period ending 2026-06-30 is closed and no open period follows it.")
            .And.Contain("2026-07-31 closed before a settled fetch");
        ingestion.LastAuthorizationCommand.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduleRunner_TwoPeriodsStartingTheSameDay_StopAndSaySo(bool juneClosed)
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        await store.RecordRunAsync("rolling", june.AccountingScope, July6, "Imported");
        var runner = new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service)
        {
            ClosedScope = juneClosed ? june.AccountingScope : null,
            AmbiguousStart = new DateOnly(2026, 7, 1)
        });

        (await runner.RunDueSchedulesAsync(July6.AddDays(2))).Should().Be(juneClosed ? 0 : 1, "an open period can still take late activity");

        var waiting = (await store.ListAsync()).Single();
        waiting.PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
        waiting.VisibleStatus.Should().EndWith(juneClosed
            ? "Waiting: the period ending 2026-06-30 is closed and more than one ledger period starts on 2026-07-01."
            : ". Waiting: more than one ledger period starts on 2026-07-01, so the schedule stays on the period ending 2026-06-30.");
        waiting.LastRunAtUtc.Should().Be(juneClosed ? July6 : July6.AddDays(2));
    }

    [Fact]
    public async Task ScheduleRunner_ALaterMove_KeepsNamingThePeriodThatWasNeverFetched()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        await new StatementFetchScheduleRunner(store, _service,
            new RecordingStatementFetchIngestionAuthority(_service) { NextPeriod = July(june), ClosedScope = june.AccountingScope }).RunDueSchedulesAsync(July6);
        await store.RecordRunAsync("rolling", July(june).Scope, July6.AddMonths(1), "Imported");
        var october = new StatementAccountingPeriod(new DateOnly(2026, 10, 1), July(june).Scope with { AsOfDate = new DateOnly(2026, 10, 31) });

        await new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service)
        {
            NextPeriod = october,
            ClosedPeriodEnds = [new DateOnly(2026, 9, 30)]
        }).RunDueSchedulesAsync(July6.AddMonths(4));

        var moved = (await new FileStatementFetchScheduleStore(_root).ListAsync()).Single();
        moved.PeriodEnd.Should().Be(new DateOnly(2026, 10, 31));
        const string both = "The periods ending 2026-06-30, 2026-09-30 closed before a settled fetch; review their statement coverage.";
        moved.VisibleStatus.Should().EndWith(both);

        await store.RecordRunAsync("rolling", june.AccountingScope, July6.AddDays(-4), "Imported");
        (await store.ListAsync()).Single().RollForwardNote.Should().Be(both, "a fetch two days after June ended is not a settled one");
        await store.RecordRunAsync("rolling", june.AccountingScope! with { LedgerBookId = Guid.NewGuid() }, July6.AddMonths(5), "Imported");
        (await store.ListAsync()).Single().RollForwardNote.Should().Be(both, "another book's fetch says nothing about this one");
    }

    [Fact]
    public async Task Backfill_OfAPeriodTheScheduleLeft_EndsItsWarning()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling") with { FundAccountId = Guid.NewGuid().ToString("D") });
        await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june), [june.PeriodEnd!.Value]);
        (await store.ListAsync()).Single().RollForwardNote.Should().NotBeNull();
        _fetchingConnector.EventId = "provider-late-june";

        (await new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service)).BackfillAsync(june, default))
            .Result.Should().NotBeNull();

        var july = (await store.ListAsync()).Single();
        july.RollForwardNote.Should().BeNull();
        july.LastRunAtUtc.Should().BeNull("the backfill is not a fetch of July");
        july.PeriodEnd.Should().Be(new DateOnly(2026, 7, 31));
    }

    [Fact]
    public async Task ScheduleStore_SavingTheSchedule_EndsTheWarning()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        var july = (await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june), [june.PeriodEnd!.Value]))!;
        july.RollForwardNote.Should().NotBeNull();

        (await store.UpsertAsync(july with { CadenceHours = 48 })).RollForwardNote.Should().BeNull();
    }

    [Fact]
    public async Task ScheduleStore_ManyUnfetchedPeriods_NamesTheLatestAndCountsTheRest()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var current = await store.UpsertAsync(RollingJune("rolling"));
        for (var month = 1; month <= 14; month++)
        {
            var start = new DateOnly(2026, 6, 1).AddMonths(month);
            var next = new StatementAccountingPeriod(start, current.AccountingScope! with { AsOfDate = start.AddMonths(1).AddDays(-1) });
            current = (await store.AdvancePeriodAsync("rolling", current.AccountingScope!, next, [current.PeriodEnd!.Value]))!;
        }

        var saved = (await new FileStatementFetchScheduleStore(_root).ListAsync()).Single();
        saved.UnfetchedPeriodEnds.Should().HaveCount(StatementFetchSchedule.NamedUnfetchedPeriods).And.StartWith(new DateOnly(2026, 8, 31));
        saved.EarlierUnfetchedPeriods.Should().Be(2);
        saved.RollForwardNote.Should().StartWith("The periods ending 2026-08-31, ").And.Contain("2027-07-31 and 2 earlier period(s) closed before a settled fetch");
    }

    [Fact]
    public async Task Backfill_OfAClosedPeriodTheScheduleLeft_SaysWhyItWasRefused()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june));
        var runner = new StatementFetchScheduleRunner(store, _service,
            new RecordingStatementFetchIngestionAuthority(_service) { ClosedScope = june.AccountingScope });

        var (result, refusal) = await runner.BackfillAsync(june, default);

        result.Should().BeNull();
        refusal.Should().Be("The period ending 2026-06-30 is closed and accepts no new statement. Reopen it through accounting close, then backfill it.");
        (await store.ListAsync()).Single().LastRunStatus.Should().BeNull("the refusal says nothing about July");
    }

    [Fact]
    public async Task ScheduleStore_EditAfterAMove_KeepsThePeriodsLeftOnlyForTheSameAccountAndBook()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        june.RolledFrom.Should().BeNull();
        var july = (await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june)))!;

        (await store.UpsertAsync(july with { RollForward = false, ToleranceProfileId = "other", RolledFrom = null })).RolledFrom
            .Should().Be(new DateOnly(2026, 6, 1));
        (await store.UpsertAsync(july with { ExternalAccountId = "EXT-002" })).RolledFrom.Should().BeNull();
    }

    [Fact]
    public async Task ScheduleRunner_OpenPeriodThatHasNotSettled_IsNotLeft()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        var runner = new StatementFetchScheduleRunner(store, _service,
            new RecordingStatementFetchIngestionAuthority(_service) { NextPeriod = July(june) });

        await runner.RunDueSchedulesAsync(July6);

        (await store.ListAsync()).Single().PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduleRunner_ScheduleDeletedOrDisabledDuringAnotherFetch_IsNotBroughtBack(bool delete)
    {
        var store = new FileStatementFetchScheduleStore(_root);
        await store.UpsertAsync(CreateScopedSchedule("a-slow", new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)));
        var rolling = await store.UpsertAsync(RollingJune("b-rolling"));
        await store.RecordRunAsync("b-rolling", rolling.AccountingScope, July6.AddDays(-2), "Imported");
        var runner = new StatementFetchScheduleRunner(store, _service, new RecordingStatementFetchIngestionAuthority(_service)
        {
            NextPeriod = July(rolling),
            DuringIngest = async () =>
            {
                if (delete)
                    await store.DeleteAsync("b-rolling");
                else
                    await store.UpsertAsync(rolling with { Enabled = false, CadenceHours = 48 });
            }
        });

        (await runner.RunDueSchedulesAsync(July6)).Should().Be(1, "only the first schedule still stands");

        var kept = (await store.ListAsync()).SingleOrDefault(schedule => schedule.ScheduleId == "b-rolling");
        if (delete)
        {
            kept.Should().BeNull();
            return;
        }

        kept!.Enabled.Should().BeFalse();
        kept.CadenceHours.Should().Be(48);
        kept.PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
    }

    [Fact]
    public async Task ScheduleStore_AdvancePeriod_ChangesOnlyThePeriodAndItsHistory()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        await store.RecordRunAsync("rolling", june.AccountingScope, July6, "Imported");
        await store.UpsertAsync(june with { CadenceHours = 48 });

        var advanced = await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june));

        advanced.Should().Be(june with
        {
            CadenceHours = 48,
            PeriodStart = new DateOnly(2026, 7, 1),
            PeriodEnd = new DateOnly(2026, 7, 31),
            AccountingScope = July(june).Scope,
            RolledFrom = new DateOnly(2026, 6, 1)
        });
        (await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june))).Should().BeNull("the row no longer holds June");
        await store.UpsertAsync(june with { RollForward = false });
        (await store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june))).Should().BeNull("the operator turned rolling off");
        (await store.ListAsync()).Single().PeriodEnd.Should().Be(new DateOnly(2026, 6, 30));
    }

    [Fact]
    public async Task ScheduleRunner_OutcomeForThePeriodJustLeft_DoesNotMarkTheNewOneAsFetched()
    {
        var store = new FileStatementFetchScheduleStore(_root);
        var june = await store.UpsertAsync(RollingJune("rolling"));
        var ingestion = new RecordingStatementFetchIngestionAuthority(_service)
        {
            DuringIngest = () => store.AdvancePeriodAsync("rolling", june.AccountingScope!, July(june))
        };
        var runner = new StatementFetchScheduleRunner(store, _service, ingestion);

        (await runner.RunScheduleAsync(june, July6)).Should().NotBeNull("the June fetch itself succeeds");
        await store.RecordFailureAsync("rolling", june.AccountingScope, July6, "Failed: late June outcome");

        var july = (await store.ListAsync()).Single();
        july.PeriodEnd.Should().Be(new DateOnly(2026, 7, 31));
        july.LastRunAtUtc.Should().BeNull();
        july.LastAttemptAtUtc.Should().BeNull();
        july.LastRunStatus.Should().BeNull();
    }

    private static StatementFetchSchedule RollingJune(string scheduleId)
        => CreateScopedSchedule(scheduleId, new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30)) with { RollForward = true };

    private static StatementAccountingPeriod July(StatementFetchSchedule june)
        => new(new DateOnly(2026, 7, 1), june.AccountingScope! with
        {
            AccountingPeriodId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            AsOfDate = new DateOnly(2026, 7, 31)
        });
}
