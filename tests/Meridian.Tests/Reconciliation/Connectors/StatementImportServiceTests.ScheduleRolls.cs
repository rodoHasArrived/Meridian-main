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
