using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.FundAccounts;
using Meridian.Tests.FinancialOperations.PrivateCapital;
using static Meridian.Tests.FinancialOperations.PrivateCapital.FundUnitRegisterScenario;

namespace Meridian.Tests.Storage.FundAccounts;

/// <summary>The unit register over PostgreSQL, where the enclosing JSON is rewritten by jsonb.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresFundUnitRegisterTests(FundAccountDatabaseFixture fixture) : IClassFixture<FundAccountDatabaseFixture>
{
    [FundAccountDatabaseFact]
    public async Task Register_SurvivesReload_AndConcurrentProposalsKeepOne()
    {
        FundUnitRegisterScenario Connect(PrivateCapitalScopeDto scope) => new(new PostgresPrivateCapitalRecordStore(fixture.Options)) { Scope = scope };
        var template = new FundUnitRegisterScenario(new PostgresPrivateCapitalRecordStore(fixture.Options));
        var scope = template.Scope with { TenantId = "unit-register-" + Guid.NewGuid().ToString("N") };
        var built = await Connect(scope).BuildAsync();

        var reloaded = Connect(scope);
        var view = await reloaded.Service.GetAsync(scope, Class);
        Assert.Equal(built.Revision, view.Revision);
        Assert.Equal(110_000m, view.UnitsOutstanding);
        Assert.Equal(11m, view.LastStrikeNavPerUnit);

        async Task<bool> TryProposeAsync(string order)
        {
            try
            {
                await Connect(scope).Service.ProposeDealingAsync(scope, Class, new(Guid.NewGuid(), view.Revision,
                    Dealing(RecordDate, 1_210_000m, Subscribe(order, "investor-c", 11_000m)), "Dealing sheet"), Maker);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
        var accepted = await Task.WhenAll(TryProposeAsync("sub-c"), TryProposeAsync("sub-d"), TryProposeAsync("sub-e"));
        Assert.Single(accepted, static item => item);

        // 11,000 at 11.00 is 1,000 units.
        var approved = await reloaded.ApproveOpenAsync();
        Assert.Equal(111_000m, approved.UnitsOutstanding);
        Assert.Equal(FundUnitActivityStatus.Approved, approved.Activities[^1].Status);
    }
}
