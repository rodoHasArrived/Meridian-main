using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ui.Shared.Services;
using Meridian.Wpf.Features.Accounting;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Wpf.Tests.Features.Accounting;

/// <summary>
/// The desktop close lane composes the shared source-coverage stack, so a verified, declared statement
/// source lets close readiness report coverage as ready instead of always undeclared.
/// </summary>
public sealed class AccountingSourceCoverageCompositionTests
{
    [Fact]
    public void Register_ComposesStatementCoverageServiceAsTheSourceCoverageReader()
    {
        var services = new ServiceCollection();

        new AccountingFeatureModule().Register(services);

        services.Should().Contain(d => d.ServiceType == typeof(ISourceCoverageReader) && d.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(d => d.ServiceType == typeof(StatementCoverageService) && d.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(d => d.ServiceType == typeof(SourceCoverageStore) && d.Lifetime == ServiceLifetime.Singleton);
        services.Should().Contain(d => d.ServiceType == typeof(CoverageSourceScopeAuthorization));
        services.Should().Contain(d => d.ServiceType == typeof(IStatementReconciliationIntakeAuthority));
    }

    [Fact]
    public async Task CloseReadiness_ReportsVerifiedSourceCoverageAsReady()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var start = new DateOnly(2026, 6, 1);
            var end = new DateOnly(2026, 6, 30);
            var scope = new StatementAccountingScope("fund-alpha", Guid.NewGuid(), Guid.NewGuid(), end);
            var period = new CoveragePeriod("company-alpha", "company-alpha", scope, start);
            var source = new ExpectedSource(Guid.NewGuid(), "BANK", "external", "Activity", start, end,
                DateTimeOffset.UtcNow.AddDays(1));
            var closeScope = new CloseReadinessScopeDto(scope.FundProfileId, scope.LedgerBookId, source.AccountId,
                "entity-alpha", scope.AccountingPeriodId.ToString("D"));

            var books = Substitute.For<ILedgerBookService>();
            books.GetBookAsync(scope.LedgerBookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(
                scope.LedgerBookId, scope.FundProfileId, Guid.NewGuid(), default, "Book", "USD",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
            var intake = Substitute.For<IStatementReconciliationIntakeAuthority>();
            intake.ResolveAccountingScopeAsync(Arg.Any<StatementReconciliationIntakeScopeRequest>(), Arg.Any<CancellationToken>())
                .Returns(scope);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(books);
            services.AddSingleton(intake);
            // Close inputs evaluated after source coverage are outside this composition's concern.
            services.AddSingleton(Substitute.For<IOperationsContinuityWorkflowService>());
            services.AddSingleton(Substitute.For<IOperationsCloseCalendarService>());
            services.AddSingleton(Substitute.For<IPrivateCapitalCloseCockpitService>());
            services.AddSingleton(Substitute.For<IAccountingCloseManagementService>());
            services.AddSingleton(Substitute.For<ICloseReadinessSubjectSource>());
            // The module's own registration resolves the configured desktop data root; this composition
            // supplies an isolated root first, and the module's first-wins registrations keep it.
            services.AddDesktopSourceCoverage(_ => root.FullName);
            new AccountingFeatureModule().Register(services);
            using var provider = services.BuildServiceProvider();

            var reader = provider.GetRequiredService<ISourceCoverageReader>();
            reader.Should().BeSameAs(provider.GetRequiredService<StatementCoverageService>());
            var readService = provider.GetRequiredService<IFinancialOperationsCommandCenterReadService>();
            async Task<CloseReadinessContributionDto> CoverageAsync()
                => (await readService.GetCommandCenterAsync(closeScope.FundProfileId, closeScope.LedgerBookId,
                        closeScope.FundAccountId, closeScope.PeriodId, closeScope.EntityId, default,
                        period.TenantId, period.CompanyId))
                    .CloseReadiness!.Contributors.Single(c => c.ContributorId == "source-coverage");

            (await CoverageAsync()).Status.Should().Be("Incomplete", "no source has been declared for the account");

            var coverage = provider.GetRequiredService<StatementCoverageService>();
            await coverage.DeclareAsync(period, source, "controller", default);
            (await CoverageAsync()).Status.Should().Be("Incomplete", "the declared window has no verified delivery");

            var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\n" +
                      "external,AAPL,5,100,-500,trade,2026-06-20,,USD\n";
            await provider.GetRequiredService<StatementImportService>().CommitAsync(new(
                new("statement.csv", System.Text.Encoding.UTF8.GetBytes(csv)), null, "broker", source.Institution,
                source.AccountId.ToString("D"), source.ExternalAccountId, source.Start, source.End, null, "staff")
            { AccountingScope = scope });

            var ready = await CoverageAsync();
            ready.Status.Should().Be("Ready");
            ready.RecordIds.Should().Contain(id => id.StartsWith("coverage:", StringComparison.Ordinal));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
