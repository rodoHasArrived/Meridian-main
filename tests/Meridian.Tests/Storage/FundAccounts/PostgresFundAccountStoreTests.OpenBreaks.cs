using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStoreTests
{
    [FundAccountDatabaseFact]
    public async Task OpenBreaks_RetainAccountRunAndOrderWithoutReturningClosedOrForeignChecks()
    {
        var owner = StrictBreakStore();
        var other = StrictBreakStore();
        var first = MakeAccount();
        var second = MakeAccount();
        var foreign = MakeAccount();
        await owner.UpsertAccountAsync(first);
        await owner.UpsertAccountAsync(second);
        await owner.UpsertAccountAsync(MakeAccount());
        await other.UpsertAccountAsync(foreign);

        var day = new DateOnly(2026, 10, 15);
        var prior = await AddBreakAsync(owner, first.AccountId, day.AddDays(-1), "Cash", 5m);
        var current = await AddBreakAsync(owner, first.AccountId, day, "Cash", 5m);
        var higher = await AddBreakAsync(owner, second.AccountId, day, "Funding", 11m);
        var tie = await AddBreakAsync(owner, second.AccountId, day, "accrual", 5m);
        var missing = await AddBreakAsync(owner, second.AccountId, day, "Missing", null);
        var negative = await AddBreakAsync(owner, first.AccountId, day, "Rate", -3m);
        await AddBreakAsync(owner, first.AccountId, day, "Fee", 500m, status: "Unverified");
        await AddBreakAsync(owner, first.AccountId, day, "Resolved", 400m);
        await AddBreakAsync(owner, first.AccountId, day, "Resolved", 0m, status: "Matched", minute: 1);
        await AddBreakAsync(other, foreign.AccountId, day, "Foreign", 900m);

        var service = new PostgresFundAccountService(owner);
        var views = await service.ListOpenBreaksAsync();
        var expected = new[] { higher, tie, current, prior, missing, negative };
        views.Select(v => v.ResultId).Should().Equal(expected.Select(r => r.ResultId));
        views.Select(v => v.ReconciliationRunId).Should().Equal(expected.Select(r => r.ReconciliationRunId));
        views.Select(v => v.AccountId).Should().Equal(second.AccountId, second.AccountId,
            first.AccountId, first.AccountId, second.AccountId, first.AccountId);
        views.Select(v => v.Variance).Should().Equal(expected.Select(r => r.Variance));
        (await service.ListOpenBreaksAsync(first.AccountId)).Should().Equal(views.Where(v => v.AccountId == first.AccountId));
        (await service.ListOpenBreaksAsync(foreign.AccountId)).Should().BeEmpty();
        (await service.ListOpenBreaksAsync(Guid.NewGuid())).Should().BeEmpty();
    }

    [FundAccountDatabaseFact]
    public async Task OpenBreaks_RejectMixedMissingAndCancelledBatchesBeforeReturningData()
    {
        var owner = StrictBreakStore();
        var other = StrictBreakStore();
        var account = MakeAccount();
        var foreign = MakeAccount();
        await owner.UpsertAccountAsync(account);
        await other.UpsertAccountAsync(foreign);
        var id = account.AccountId;
        var result = await AddBreakAsync(owner, id, new DateOnly(2026, 10, 15), "Cash", 5m);

        (await owner.ReadOpenBreaksAsync([id, id], default)).Should().ContainSingle()
            .Which.Should().Be((id, result));
        (await owner.ReadOpenBreaksAsync([], default)).Should().BeEmpty();
        foreach (var invalid in new[] { foreign.AccountId, Guid.NewGuid() })
        {
            await FluentActions.Awaiting(() => owner.ReadOpenBreaksAsync([id, invalid], default))
                .Should().ThrowAsync<UnauthorizedAccessException>();
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await FluentActions.Awaiting(() => owner.ReadOpenBreaksAsync([id], cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => new PostgresFundAccountService(owner).ListOpenBreaksAsync(ct: cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private PostgresFundAccountStore StrictBreakStore() =>
        new(_fixture.Options, new FixedTenantAccessor(Guid.NewGuid().ToString("N")), TenantScopeEnforcementOptions.FailClosed);

    private static async Task<AccountReconciliationResultDto> AddBreakAsync(
        PostgresFundAccountStore store, Guid accountId, DateOnly day, string label, decimal? variance,
        string status = "Break", int minute = 0)
    {
        var time = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddMinutes(minute);
        var matched = status == "Matched";
        var open = status == "Break";
        var run = new AccountReconciliationRunDto(Guid.NewGuid(), accountId, day, open ? "Breaks" : status,
            1, matched ? 1 : 0, open ? 1 : 0, open ? Math.Abs(variance ?? 0m) : 0m, time, time, "ops");
        var result = new AccountReconciliationResultDto(Guid.NewGuid(), run.ReconciliationRunId, label,
            matched, "Cash", status, 1m, 1m + variance, variance, "test");
        await store.InsertReconciliationRunAsync(run, [result]);
        return result;
    }
}
