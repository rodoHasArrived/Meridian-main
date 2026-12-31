using FluentAssertions;
using Meridian.Application.Tenancy;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Application.Composition;

public sealed class TenantGuardedLocalFundAccountServiceTests
{
    [Fact]
    public async Task PhysicalProfile_StrictHostRefusesLocalEvidenceEvenForAPreviouslyResolvedAccount()
    {
        var local = new InMemoryFundAccountService();
        var fund = Guid.NewGuid();
        var account = await local.CreateAccountAsync(new(Guid.NewGuid(), AccountTypeDto.Brokerage, "TEST", "Synthetic",
            "USD", DateTimeOffset.UtcNow, "test", FundId: fund));
        var guarded = new TenantGuardedLocalFundAccountService(local,
            new LocalTenantMigrationGate(TenantScopeEnforcementOptions.FailClosed));
        var read = () => PhysicalAccountProfileQuery.ReadAsync(fund.ToString("D"), account, guarded,
            DateTimeOffset.UtcNow, true, (_, _, _) => throw new InvalidOperationException("Broker read before tenant gate"),
            null, default);
        await read.Should().ThrowAsync<LocalTenantMigrationRequiredException>();
    }

    [Fact]
    public async Task BatchedReconciliationResults_MigrationHost_ForwardsToLocalStore()
    {
        var guarded = new TenantGuardedLocalFundAccountService(new InMemoryFundAccountService(),
            new LocalTenantMigrationGate(TenantScopeEnforcementOptions.DeploymentBoundary));

        // Both interfaces resolve to the guard; neither may fall through to the NotSupported default.
        var viaFundAccounts = await ((IFundAccountService)guarded)
            .GetReconciliationResultsForAccountsAsync([Guid.NewGuid()], openOnly: true);
        var viaAccountQuery = await ((IAccountQueryService)guarded)
            .GetReconciliationResultsForAccountsAsync([Guid.NewGuid()]);

        viaFundAccounts.Should().BeEmpty();
        viaAccountQuery.Should().BeEmpty();
    }

    [Fact]
    public async Task BatchedReconciliationResults_StrictHost_RefusesThroughGate()
    {
        var guarded = new TenantGuardedLocalFundAccountService(new InMemoryFundAccountService(),
            new LocalTenantMigrationGate(TenantScopeEnforcementOptions.FailClosed));

        var read = () => ((IFundAccountService)guarded).GetReconciliationResultsForAccountsAsync([Guid.NewGuid()]);

        await read.Should().ThrowAsync<LocalTenantMigrationRequiredException>();
    }
}
