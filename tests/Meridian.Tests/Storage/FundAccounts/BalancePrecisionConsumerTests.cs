using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Storage.FundAccounts;

[Collection("Sequential")]
[Trait("Category", "Integration")]
public sealed class BalancePrecisionConsumerTests(FundAccountDatabaseFixture fixture)
    : IClassFixture<FundAccountDatabaseFixture>
{
    [FundAccountDatabaseFact]
    public async Task NewObservations_SurviveServiceRestartAndReaderRollback_AndDriveCashContinuity()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        const string legacy = "Meridian.Storage.UseLegacyBalanceSnapshotReads";
        AppContext.TryGetSwitch(legacy, out var original);
        PostgresFundAccountService Open() => new(new PostgresFundAccountStore(fixture.Options));
        try
        {
            AppContext.SetSwitch(legacy, false);
            var day = new DateOnly(2026, 5, 25);
            var service = Open();
            var account = await service.CreateAccountAsync(new CreateAccountRequest(
                Guid.NewGuid(), AccountTypeDto.Custody, "ACCT-1", "Fixture", "USD",
                new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), "operator", FundId: Guid.NewGuid()), ct);
            var internalCash = new RecordAccountBalanceSnapshotRequest(
                account.AccountId, day, "USD", 1m, "run");
            await service.RecordBalanceSnapshotAsync(internalCash, ct);
            var external = await service.RecordBalanceSnapshotAsync(internalCash with
            {
                CashBalance = 1.0000000001m,
                PendingSettlement = -0.0000000001m,
                Source = "brokerage-sync:fixture"
            }, ct);

            var reopened = Open();
            var latest = await reopened.GetLatestBalanceSnapshotAsync(account.AccountId, ct);
            latest!.SnapshotId.Should().Be(external.SnapshotId);
            latest.CashBalance.Should().Be(1.0000000001m);
            TreasuryCashBasis.ReportedSettlement(latest).Should().Be(-0.0000000001m);

            var run = await reopened.ReconcileAccountAsync(new(account.AccountId, day, "operator"), ct);
            var results = await reopened.GetReconciliationResultsAsync(run.ReconciliationRunId, ct);
            results.Single(r => r.CheckLabel == "RunVsAccountSyncCashContinuity").IsMatch.Should().BeFalse();

            AppContext.SetSwitch(legacy, true);
            var mirror = await Open().GetLatestBalanceSnapshotAsync(account.AccountId, ct);
            mirror!.SnapshotId.Should().Be(external.SnapshotId);
            mirror.CashBalance.Should().Be(1m);
            mirror.PendingSettlement.Should().Be(0m);

            AppContext.SetSwitch(legacy, false);
            var restored = await Open().GetLatestBalanceSnapshotAsync(account.AccountId, ct);
            restored.Should().BeEquivalentTo(latest);
        }
        finally
        {
            AppContext.SetSwitch(legacy, original);
        }
    }
}
