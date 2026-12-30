using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.PortfolioRecords.Accounts;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Ui;

/// <summary>Real retained statement, promotion, account records and household adapter with a controlled accounting read.</summary>
public sealed class StatementReturnAdapterTests : StatementHoldingHarness
{
    [Fact]
    public async Task AcceptedStatementAndObservedOpening_RefreshOnEveryReadAndRejectAnUnconfirmedRevision()
    {
        var accounts = Accounts();
        var entity = Guid.NewGuid();
        await accounts.CreateAccountAsync(new CreateAccountRequest(_account, AccountTypeDto.Brokerage, External, "Synthetic brokerage",
            "USD", new(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), Importer, FundId: _fund, EntityId: entity, Institution: Provider));
        var first = Start.AddDays(-1);
        await accounts.RecordBalanceSnapshotAsync(new(_account, first, "USD", 990.50m, ObservedBalanceSource.For("read"),
            SecuritiesMarketValue: 250m));
        var run = await ImportAsync(Header + Cash + Xyz + External + ",,0,0,10,interest,2026-05-15,USD\n");
        var promotion = Service(accounts);
        var preview = await promotion.PreviewAsync(run, _account, Importer);
        await AcceptAsync(promotion, run, preview!.ReviewToken!);
        var retained = (await Reader().ReadAsync(run))!;
        var row = retained.Records.Single(r => r.Kind == StatementRecordKind.Transaction);
        var source = new AcceptedFinancialTransaction("interest", "v1", run, Provider, Guid.Empty, row);
        var proof = new Evidence(_account, entity, source);
        await using var services = new ServiceCollection()
            .AddSingleton<IAccountQueryService>(accounts).AddSingleton<IFundAccountService>(accounts)
            .AddSingleton(Clock()).AddSingleton<IWorkstationTenantContextAccessor>(new Context())
            .AddSingleton<IStatementReturnEvidenceReader>(proof).BuildServiceProvider();
        var reader = new BrokeragePortfolioSyncService(new(_root, TimeSpan.FromMinutes(5), Provider), [], [], [],
            services, NullLogger<BrokeragePortfolioSyncService>.Instance);
        var account = new HouseholdReturns.Account(_account, "Investments");
        var measured = await new HouseholdReturns(reader, [account], "USD", first, End)
            .MeasureAsync("Account", "one", "Investments", [account], default);

        measured.MissingHistory.Should().BeEmpty();
        measured.NetPaidIn.Should().Be(0m);
        measured.Figures.Single(f => f.Convention == "TimeWeighted").Value.Should()
            .BeApproximately(10m / 1_240.50m, 0.00000001m);
        proof.Reads.Should().Be(1);
        proof.Current = false;
        (await reader.ReadReturnHistoryAsync(_account, first, End, default)).Blockers.Should()
            .ContainSingle(issue => issue.Contains("unresolved"));
        proof.Reads.Should().Be(2);

        proof.Current = true;
        await accounts.RecordBalanceSnapshotAsync(new(_account, End, "USD", 2_000m, ObservedBalanceSource.For("second"),
            SecuritiesMarketValue: 250m));
        var conflict = await reader.ReadReturnHistoryAsync(_account, first, End, default);
        conflict.Blockers.Should().ContainSingle(message => message.Contains("Reconcile the accepted statement"));
        proof.Reads.Should().Be(2, "a conflicting balance fails before consulting transaction classifications");
    }

    private sealed class Context : IWorkstationTenantContextAccessor
    {
        public WorkstationTenantContext GetRequired() => new(Tenant, Company, Importer, null, Analyst);
        public bool TryGetCurrent(out WorkstationTenantContext context)
        {
            context = GetRequired();
            return true;
        }
    }

    private sealed class Evidence(Guid accountId, Guid entityId, AcceptedFinancialTransaction source) : IStatementReturnEvidenceReader
    {
        public int Reads { get; private set; }
        public bool Current { get; set; } = true;

        public Task<StatementReturnEvidence> ReadAsync(string tenant, string company, Guid account, Guid entity,
            DateOnly from, DateOnly to, IReadOnlySet<string> acceptedBalances, CancellationToken ct)
        {
            (tenant, company, account, entity).Should().Be((Tenant, Company, accountId, entityId));
            acceptedBalances.Should().ContainSingle().Which.Should().Be(source.RunId);
            Reads++;
            var decision = new ClassificationDecision(source, Current ? ClassificationStatus.Posted : ClassificationStatus.CorrectionRequired,
                "Credit interest", StatementTreatment.CashInterest,
                Recognition: new(Guid.NewGuid(), source, StatementTreatment.CashInterest, null, null, "key", Guid.NewGuid(), [], [],
                    "policy", "1", "1", "posted", accountId, "fund", Guid.NewGuid(), Guid.NewGuid()));
            return Task.FromResult(new StatementReturnEvidence([new(Start, End, source.RunId, "USD", 990.50m, 1000.50m)], [decision], []));
        }
    }
}
