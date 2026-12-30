using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.PortfolioRecords.FundAccounts;

public abstract partial class FundAccountServiceContractTests
{
    protected async Task PhysicalProfile_ScheduledMarginCannotCreateOrClearACurrentCall_Core()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        var service = CreateService();
        var query = (IAccountQueryService)service;
        var fund = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var account = await service.CreateAccountAsync(MakeRequest(AccountTypeDto.Margin, fund, "Broker", "MARGIN"), ct);
        var id = account.AccountId;
        await service.RecordSyncHistoryAsync(new(id, "margin-sync", AccountSyncStatusDto.Succeeded,
            AccountProviderLinkStatusDto.Verified, ProviderId: "synthetic", AttemptedAt: now.AddMinutes(-1),
            FreshUntil: now.AddHours(1)), ct);
        Task<PhysicalAccountProfileDto> Read(bool trades = true) =>
            PhysicalAccountProfileQuery.ReadAsync(fund.ToString("D"), account, query, now, trades, null, null, ct);

        await service.RecordMarginSnapshotAsync(new(id, now.AddDays(1), "USD", MarginModelTypeDto.RegT,
            MarginCallStatusDto.Active, ExcessLiquidity: -50m), ct);
        var scheduled = await Read();
        scheduled.Margin.Should().BeNull();
        scheduled.Readiness!.IsReady.Should().BeFalse();
        scheduled.Readiness.Issues.Should().Contain(i => i.Code == "account.margin.snapshot.missing");
        scheduled.Readiness.Issues.Should().NotContain(i => i.Code == "account.margin.call.active" ||
            i.Code == "account.margin.excess_liquidity.negative");

        var clear = await service.RecordMarginSnapshotAsync(new(id, now.AddHours(-2), "USD", MarginModelTypeDto.RegT,
            MarginCallStatusDto.None, ExcessLiquidity: 50m), ct);
        var healthy = await Read();
        healthy.Margin!.MarginSnapshotId.Should().Be(clear.MarginSnapshotId);
        healthy.Readiness!.IsReady.Should().BeTrue();

        await service.RecordMarginSnapshotAsync(new(id, now.AddDays(2), "USD", MarginModelTypeDto.RegT,
            MarginCallStatusDto.None, ExcessLiquidity: 100m), ct);
        (await Read()).Margin!.MarginSnapshotId.Should().Be(clear.MarginSnapshotId);
        var current = await service.RecordMarginSnapshotAsync(new(id, now.AddHours(-1), "USD", MarginModelTypeDto.RegT,
            MarginCallStatusDto.Active, ExcessLiquidity: -10m), ct);
        var active = await Read();
        active.Margin!.MarginSnapshotId.Should().Be(current.MarginSnapshotId);
        active.Margin.ExcessLiquidity.Should().Be("-10");
        active.Readiness!.Issues.Should().Contain(i => i.Code == "account.margin.call.active");
        // Simulate a review that began before the current call took effect. A later
        // scheduled snapshot must not hide the change between the two evaluations.
        var crossed = await PhysicalAccountProfileQuery.ReadAsync(fund.ToString("D"), account, query,
            now.AddMinutes(-90), true, null, null, ct);
        crossed.Margin!.MarginSnapshotId.Should().Be(clear.MarginSnapshotId);
        crossed.Readiness.Should().BeNull();
        crossed.Notices.Should().Contain(note => note.Contains("changed during the review"));
        var restricted = await Read(false);
        restricted.Margin.Should().BeNull();
        restricted.Readiness!.IsReady.Should().BeFalse();
        restricted.Readiness.Issues.Should().NotContain(i => i.Code.StartsWith("account.margin.", StringComparison.Ordinal));
    }

    protected async Task PhysicalProfile_DeactivatedAccountPreservesDatedCashAndOpenBreaks_Core()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = cts.Token;
        var service = CreateService();
        var query = (IAccountQueryService)service;
        var fund = Guid.NewGuid();
        var account = await service.CreateAccountAsync(MakeBankRequest(fund), ct);
        var id = account.AccountId;
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var snapshot = await service.RecordBalanceSnapshotAsync(new(id, date, "USD", 100.123456m, "manual"), ct);
        var batch = Guid.NewGuid();
        await service.IngestBankStatementAsync(new(batch, id, date, "Synthetic", null,
            [new(Guid.NewGuid(), batch, id, date, date, 90m, "USD", "credit", "balance", null, 90m)], "ops"), ct);
        await service.ReconcileAccountAsync(new(id, date, "ops"), ct);
        (await query.ListOpenBreaksAsync(id, ct)).Should().ContainSingle();
        await service.DeactivateAccountAsync(id, "ops", ct);
        var inactive = await query.GetAccountAsync(id, ct);
        var profile = await PhysicalAccountProfileQuery.ReadAsync(fund.ToString("D"), inactive!, query,
            DateTimeOffset.UtcNow, false, null, null, ct);

        profile.IsActive.Should().BeFalse();
        profile.EffectiveTo.Should().NotBeNull();
        profile.OpenBreaks.Should().Be(1);
        profile.Readiness!.IsReady.Should().BeFalse();
        profile.Readiness.Issues.Should().Contain(issue => issue.Code == "account.reconciliation.breaks_open");
        profile.Balance!.Read.SnapshotId.Should().Be(snapshot.SnapshotId);
        profile.Balance.Read.Cash.Should().Be("100.123456");
        profile.Balance.Read.PendingSettlement.Should().BeNull();
        profile.Balance.Freshness.Should().Be("Stale");
        (await query.GetReconciliationRunsAsync(id, ct)).Should().ContainSingle();
    }
}
