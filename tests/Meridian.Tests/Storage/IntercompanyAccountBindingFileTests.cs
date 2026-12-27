using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Storage;

public sealed class IntercompanyAccountBindingFileTests
{
    [Fact]
    public async Task LocalBindingSurvivesRestartAndExactRetryDoesNotDuplicateHistory()
    {
        using var fixture = new LocalFixture();
        var binding = fixture.Binding;
        await fixture.Store.AppendAsync(binding, null);
        var restarted = fixture.Restart();
        Assert.Equal(binding.RevisionId, (await restarted.AppendAsync(binding, null)).RevisionId);
        Assert.Single(await restarted.HistoryAsync(binding.LedgerBookId));
        Assert.Equal(binding.RevisionId, Assert.Single(await restarted.ListAsync(binding.LedgerBookId, binding.EffectiveFrom)).RevisionId);
        var next = IntercompanyAccountBindingRulesTests.Successor(binding);
        await restarted.AppendAsync(next, binding.RevisionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.AppendAsync(
            IntercompanyAccountBindingRulesTests.Successor(binding), binding.RevisionId));
        Assert.Equal(2, (await fixture.Restart().HistoryAsync(binding.LedgerBookId)).Count);
    }

    [Fact]
    public async Task ForeignTenantCannotReadOwnedBookBindingsOrBorrowRevisionIdentity()
    {
        using var fixture = new LocalFixture();
        await fixture.Store.AppendAsync(fixture.Binding, null);
        fixture.CallerTenant = "foreign-tenant";
        await Assert.ThrowsAsync<TenantScopeRejectedException>(() => fixture.Store.HistoryAsync(fixture.Binding.LedgerBookId));
        Assert.Null(await fixture.Store.GetRevisionAsync(fixture.Binding.RevisionId));
    }

    [Fact]
    public async Task LocalMappingCannotAssertDifferentRoleOrLedgerAccountFromScopedChart()
    {
        using var fixture = new LocalFixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.AppendAsync(
            fixture.Binding with { AccountName = "Unconfigured account" }, null));
        Assert.Empty(await fixture.Store.HistoryAsync(fixture.Binding.LedgerBookId));
    }

    private sealed class LocalFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-binding-" + Guid.NewGuid().ToString("N"));
        private readonly IFundScopeTenantAccessor _tenants = Substitute.For<IFundScopeTenantAccessor>();
        private readonly IAccountingConfigurationStore _configuration = Substitute.For<IAccountingConfigurationStore>();
        private readonly ILedgerJournalStore _journals = Substitute.For<ILedgerJournalStore>();
        private readonly IFundProfileTenancyRegistry _ownership = Substitute.For<IFundProfileTenancyRegistry>();
        public IntercompanyAccountBindingDto Binding { get; } = IntercompanyAccountBindingRulesTests.Binding();
        public string CallerTenant { get; set; }
        public FileIntercompanyAccountBindingStore Store { get; }
        public LocalFixture()
        {
            CallerTenant = Binding.TenantId;
            _tenants.ResolveCallerTenant().Returns(_ => CallerTenant);
            _journals.GetLedgerBookAsync(Binding.LedgerBookId, Arg.Any<CancellationToken>())
                .Returns(new LedgerBookRecord(Binding.LedgerBookId, "local-fund", Guid.NewGuid(),
                    FundStructureNodeKindDto.Entity, "Local book", "USD", Binding.RecordedAt, Binding.RecordedAt));
            _ownership.ResolveAsync("local-fund", Arg.Any<CancellationToken>())
                .Returns(new FundProfileOwnership("local-fund", Binding.TenantId, Binding.CompanyId));
            var chart = new ChartOfAccountsNodeDto(Binding.ChartAccountNodeId, Binding.AccountPath,
                Binding.AccountName, Binding.AccountType)
            { IntercompanyRole = Binding.Role };
            _configuration.GetAsync("local-fund", Binding.LedgerBookId, Arg.Any<CancellationToken>(),
                Binding.TenantId, Binding.CompanyId).Returns(new AccountingConfigurationWorkspaceDto(
                    "local-fund", Binding.LedgerBookId, AccountingConfigurationStatusDto.Draft, "v1", Binding.RecordedAt,
                    [], [chart], [], [], [], [], TenantId: Binding.TenantId, CompanyId: Binding.CompanyId));
            Store = Restart();
        }
        public FileIntercompanyAccountBindingStore Restart() => new(Path.Combine(_directory, "bindings.json"),
            _tenants, _configuration, _journals, _ownership);
        public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
    }
}
