using FluentAssertions;
using Meridian.FinancialOperations.FundAdministration;
using Xunit;

namespace Meridian.Tests.FinancialOperations;

public sealed partial class RecurringJournalStoreTests
{
    [Fact]
    public async Task Stop_KeepsDraftedRunsCurrent_AndRecordsLaterUndraftedRunsAsNotNeeded()
    {
        await SeedAsync();
        await using (var session = await Store().OpenSessionAsync())
        {
            var first = await session.ClaimAsync("schedule-a", Date, 1, 1, At);
            await session.SetOutcomeAsync(first.OccurrenceKey, RecurringOccurrenceState.Drafted, null, "october", null, null, At);
            var second = await session.ClaimAsync("schedule-a", Date.AddMonths(1), 1, 1, At);
            await session.SetOutcomeAsync(second.OccurrenceKey, RecurringOccurrenceState.Blocked, "Terms are wrong.", "november", "owner", "/reopen", At);
            Directory.EnumerateFiles(_directory, "*.json").Select(File.ReadAllText).Should().NotBeEmpty().And.NotContain(static text => text.Contains("stoppedAfter"),
                "state written before a schedule is ended must keep its content hash");

            await session.StopScheduleAsync("schedule-a", 1, Date, "controller", "Fee renegotiated", At.AddDays(40));
            await session.StopScheduleAsync("schedule-a", 1, Date, "controller", "Fee renegotiated", At.AddDays(41));
        }

        await using var reopened = await Store().OpenSessionAsync();
        reopened.GetStop("schedule-a").Should().BeEquivalentTo(new { StoppedAfter = Date, Actor = "controller", Reason = "Fee renegotiated" });
        reopened.LastRunLimit(reopened.GetCurrentSchedule("schedule-a")).Should().Be(Date);
        reopened.GetCurrentSchedule("schedule-a").Version.Should().Be(1, "ending a schedule is not a new definition");
        reopened.Occurrences.Select(static item => item.State).Should().Equal(RecurringOccurrenceState.Drafted, RecurringOccurrenceState.NoDraftRequired);
        reopened.Occurrences[1].Should().BeEquivalentTo(new { LockOwner = (string?)null, ReopenPath = (string?)null });
        reopened.Occurrences[1].History.Should().Contain(static step => step.Reason == "Terms are wrong.");
        await FluentActions.Awaiting(() => reopened.ClaimAsync("schedule-a", Date.AddMonths(2), 1, 1, At)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*ended*");

        await FluentActions.Awaiting(() => reopened.RegisterScheduleAsync(Schedule(50m), Scope, [Evidence()], "controller", 1, At))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*was ended*", "a new version would run past the schedule that continues it");
        await FluentActions.Awaiting(() => reopened.StopScheduleAsync("schedule-a", 1, Date.AddMonths(1), "controller", "Extend", At))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot be extended*");

        // Restoring definitions, which corrects an old journal, does not restart the schedule.
        await reopened.ActivateDefinitionsAsync("schedule-a", 1, 1, "controller", "Correct October", At.AddDays(50));
        reopened.GetStop("schedule-a").Should().BeEquivalentTo(new { Reason = "Fee renegotiated", ActivatedAtUtc = At.AddDays(40) }, "the restore did not end it");
        reopened.LastRunLimit(reopened.GetCurrentSchedule("schedule-a")).Should().Be(Date);
    }

    [Fact]
    public async Task Stop_SettlesALaterRunClaimedUnderAnOlderVersion_AndARestoreDoesNotReopenIt()
    {
        await SeedAsync();
        await using var session = await Store().OpenSessionAsync();
        await session.ClaimAsync("schedule-a", Date.AddMonths(1), 1, 1, At);
        await session.RegisterScheduleAsync(Schedule(50m), Scope, [Evidence()], "controller", 1, At);
        session.Occurrences.Single().State.Should().Be(RecurringOccurrenceState.DefinitionChanged);

        await session.StopScheduleAsync("schedule-a", 2, Date, "controller", "Fee ended", At);
        session.Occurrences.Single().State.Should().Be(RecurringOccurrenceState.NoDraftRequired);

        await session.ActivateDefinitionsAsync("schedule-a", 2, 1, "controller", "Correct October", At);
        session.Occurrences.Single().State.Should().Be(RecurringOccurrenceState.NoDraftRequired);
    }

    [Fact]
    public async Task Stop_RefusesToDropAJournal_AStaleVersion_AndADateThatIsNotARun()
    {
        await SeedAsync();
        await using var session = await Store().OpenSessionAsync();
        var first = await session.ClaimAsync("schedule-a", Date, 1, 1, At);
        await session.SetOutcomeAsync(first.OccurrenceKey, RecurringOccurrenceState.Drafted, null, "october", null, null, At);

        await FluentActions.Awaiting(() => session.StopScheduleAsync("schedule-a", 1, null, "controller", "Mistake", At))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*2026-10-01 run already has a journal*");
        await FluentActions.Awaiting(() => session.StopScheduleAsync("schedule-a", 2, Date, "controller", "Mistake", At))
            .Should().ThrowAsync<RecurringJournalDefinitionChangedException>();
        await FluentActions.Awaiting(() => session.StopScheduleAsync("schedule-a", 1, Date.AddDays(3), "controller", "Mistake", At))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not an occurrence*");
        session.GetStop("schedule-a").Should().BeNull();
    }
}
