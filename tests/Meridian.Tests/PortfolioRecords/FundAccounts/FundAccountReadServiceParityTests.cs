using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Services;

namespace Meridian.Tests.PortfolioRecords.FundAccounts;

public sealed class FundAccountReadServiceParityTests
{
    [Fact]
    public void PhysicalProfile_FormatsFullDecimalRangeWithoutRoundingOrScalePadding()
    {
        PhysicalAccountProfileQuery.Amount(0.0000000000000000000000000001m).Should().Be("0.0000000000000000000000000001");
        PhysicalAccountProfileQuery.Amount(decimal.MinValue).Should().Be("-79228162514264337593543950335");
        PhysicalAccountProfileQuery.Amount(100.1234560000m).Should().Be("100.123456");
        PhysicalAccountProfileQuery.Amount(0.000m).Should().Be("0");
        PhysicalAccountProfileQuery.Amount(null).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PhysicalProfile_PreservesReportedCashButFlagsUnverifiedBankOrigin(bool mappingUnavailable)
    {
        const string profile = "profile-remap";
        var accounts = new InMemoryFundAccountService();
        var at = DateTimeOffset.UtcNow;
        var account = await accounts.CreateAccountAsync(new(Guid.NewGuid(), AccountTypeDto.Bank, "SYN", "Cash",
            "USD", at, "ops", FundId: FundProfileKeyTranslator.ToFundId(profile),
            BankDetails: new("12345678", "Bank", null, null, null, null, null, null, null, null, null)));
        var snapshot = await accounts.RecordBalanceSnapshotAsync(new(account.AccountId, DateOnly.FromDateTime(at.UtcDateTime),
            "USD", 251.25m, BankBalanceEvidence.ValidatedPlaidSource, PendingSettlement: 0m, ExternalReference: "previous",
            ProviderBalanceAt: at, FetchedAt: at));
        var summary = (await new FundAccountReadService(accounts).GetAccountsAsync(profile)).Single();
        var view = await PhysicalAccountProfileQuery.ReadAsync(profile, account, accounts, snapshot.RecordedAt,
            false, null, (selected, _) =>
            {
                selected!.SnapshotId.Should().Be(snapshot.SnapshotId);
                if (mappingUnavailable)
                    throw new IOException("PRIVATE provider detail");
                return Task.FromResult<ProfileBankLinkDto?>(new("Production", "Linked", at, false));
            }, default);

        view.AccountId.Should().Be(summary.AccountId);
        view.MaskedBankAccount.Should().Be(summary.AccountNumberMasked).And.Be("****5678");
        view.OpenBreaks.Should().Be(summary.OpenBreaks);
        view.Balance!.Read.Cash.Should().Be("251.25");
        view.Balance.Read.Currency.Should().Be(summary.BalanceCurrency);
        view.Balance.Read.PendingSettlement.Should().Be("0");
        view.Balance.Freshness.Should().Be("Link unverified");
        view.Notices.Should().Contain(note => note.Contains("cannot be attributed"));
        view.Notices.Should().NotContain(note => note.Contains("PRIVATE"));
        (view.BankLink is null).Should().Be(mappingUnavailable);
    }

    [Fact]
    public async Task DesktopAccountAdapter_CountsActiveResultsWhilePreservingHistoricalRunTotals()
    {
        var accounts = new InMemoryFundAccountService();
        const string profile = "adapter-reconciliation";
        var account = await accounts.CreateAccountAsync(new(Guid.NewGuid(), AccountTypeDto.Bank, "ADAPTER", "Adapter",
            "USD", DateTimeOffset.UtcNow, "ops", FundId: FundProfileKeyTranslator.ToFundId(profile)));
        var date = new DateOnly(2026, 10, 15);
        await accounts.RecordBalanceSnapshotAsync(new(account.AccountId, date, "USD", 100m, "internal"));
        var batch = Guid.NewGuid();
        await accounts.IngestBankStatementAsync(new(batch, account.AccountId, date, "Bank", null,
            [new(Guid.NewGuid(), batch, account.AccountId, date, date, 90m, "USD", "credit", "balance", null, 90m)], "ops"));
        var original = await accounts.ReconcileAccountAsync(new(account.AccountId, date, "ops"));
        var adapter = new FundAccountReadService(accounts);
        (await adapter.GetAccountsAsync(profile)).Single().OpenBreaks.Should().Be(1);

        await accounts.RecordBalanceSnapshotAsync(new(account.AccountId, date, "USD", 90m, "internal"));
        await accounts.ReconcileAccountAsync(new(account.AccountId, date, "ops"));
        var summary = (await adapter.GetAccountsAsync(profile)).Single();
        summary.OpenBreaks.Should().Be(0);
        summary.ReconciliationRuns.Should().Be(2);
        (await accounts.GetReconciliationRunsAsync(account.AccountId))
            .Single(run => run.ReconciliationRunId == original.ReconciliationRunId).TotalBreaks.Should().Be(1);
    }

    [Fact]
    public async Task DesktopBankAdapter_UsesRevisionAndSourceSequenceAndKeepsCompetingEvidenceUnavailable()
    {
        var accounts = new InMemoryFundAccountService();
        const string profile = "adapter-statement";
        var account = await accounts.CreateAccountAsync(new(Guid.NewGuid(), AccountTypeDto.Bank, "STATEMENT", "Statement",
            "USD", DateTimeOffset.UtcNow, "ops", FundId: FundProfileKeyTranslator.ToFundId(profile)));
        var date = new DateOnly(2026, 10, 15);
        async Task Ingest(int revision, decimal closing)
        {
            var batch = Guid.NewGuid();
            await accounts.IngestBankStatementAsync(new(batch, account.AccountId, date, "Bank", null,
                [new(Guid.NewGuid(), batch, account.AccountId, date, date, 100m, "USD", "credit", "first", null, 100m, LineSequence: 1),
                 new(Guid.NewGuid(), batch, account.AccountId, date.AddDays(-1), date.AddDays(-1), 5m, "USD", "credit", "last", null, closing, LineSequence: 2)],
                "ops", StatementRevision: revision));
        }
        await Ingest(2, 200m);
        await Ingest(1, 110m);
        var adapter = new FundAccountReadService(accounts);
        var authoritative = (await adapter.GetBankSnapshotsAsync(profile)).Single();
        authoritative.CurrentBalance.Should().Be(200m);
        authoritative.LastStatementDate.Should().Be(date);

        await Ingest(2, 300m);
        var ambiguous = (await adapter.GetBankSnapshotsAsync(profile)).Single();
        ambiguous.CurrentBalance.Should().BeNull();
        ambiguous.LastStatementDate.Should().Be(date);
    }
}
