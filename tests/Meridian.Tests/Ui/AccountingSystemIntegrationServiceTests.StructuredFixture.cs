using Meridian.Contracts.Ledger;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class AccountingSystemIntegrationServiceTests
{
    /// <summary>Uses the same immutable ledger rows as reconciliation; zero IC exposure is established from its actual chart.</summary>
    private sealed class ActualLedgerFixtureSchedule : IIntercompanyBalanceScheduleSource
    {
        private readonly IntercompanyBalanceScheduleService _source;
        public ActualLedgerFixtureSchedule(ILedgerJournalStore ledger)
        {
            var bindings = Substitute.For<IIntercompanyAccountBindingStore>();
            bindings.AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>()).Returns(EmptyLedgerAuthorityLease.Instance);
            bindings.HistoryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
            var agreements = Substitute.For<IIntercompanyAccountingArrangementStore>();
            agreements.AcquireAuthorityLeaseAsync(Arg.Any<CancellationToken>()).Returns(EmptyLedgerAuthorityLease.Instance);
            var configuration = Substitute.For<IAccountingConfigurationStore>();
            configuration.GetAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(async callInfo =>
                {
                    var fund = callInfo.ArgAt<string>(0);
                    var book = callInfo.ArgAt<Guid?>(1);
                    var ct = callInfo.ArgAt<CancellationToken>(2);
                    var tenant = callInfo.ArgAt<string?>(3);
                    var company = callInfo.ArgAt<string?>(4);
                    var records = await ledger.QueryAsync(new(LedgerBookId: book), ct);
                    var chart = records.SelectMany(x => x.Entry.Lines).Select(x => x.Account).Distinct()
                        .Select(account => new ChartOfAccountsNodeDto(account.Name, account.Name, account.Name, account.AccountType.ToString())).ToArray();
                    return new AccountingConfigurationWorkspaceDto(fund, book, AccountingConfigurationStatusDto.Active, "synthetic-chart-v1",
                        DateTimeOffset.UnixEpoch, [], chart, [], [], [], [], TenantId: tenant, CompanyId: company);
                });
            var owner = Substitute.For<IFundProfileTenancyRegistry>();
            owner.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(callInfo => { var fund = callInfo.ArgAt<string>(0); return Task.FromResult<FundProfileOwnership?>(new(fund, "fixture-tenant", "fixture-company")); });
            var service = new IntercompanyAccountingArrangementService(agreements, Substitute.For<IIntercompanyAccountingArrangementScopeAuthority>(), Substitute.For<IIntercompanyAccountingArrangementLegalAuthority>());
            _source = new(ledger, service, bindings, configuration, owner, agreements);
        }
        public Task<IntercompanyBalanceScheduleDto> GetAsync(string? tenantId, string? companyId, string? fundProfileId,
            Guid? ledgerBookId, DateOnly asOf, CancellationToken ct = default)
            => _source.GetAsync(tenantId ?? "fixture-tenant", companyId ?? "fixture-company", fundProfileId, ledgerBookId, asOf, ct);
        public Task<IntercompanyBalanceScheduleDto> GetForCloseAsync(string? tenant, string? company, string? fund,
            Guid? book, string? periodId, CancellationToken ct = default)
            => _source.GetForCloseAsync(tenant ?? "fixture-tenant", company ?? "fixture-company", fund, book, periodId, ct);
    }
}
