using FluentAssertions;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Tests.Reconciliation;

public sealed class SourceCoverageTests
{
    private static readonly DateOnly Start = new(2026, 6, 1);
    private static readonly DateTimeOffset Now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly CoverageExpectation _expected = new(
        new("tenant", "company", new("fund", Guid.NewGuid(), Guid.NewGuid(), Start.AddDays(29))),
        new(Guid.NewGuid(), "bank", "external", "Activity", Start, Start.AddDays(29), Now, "mapping"), "actor", Now);

    private static CoverageDelivery Delivery(string id, int start, int end) =>
        new(id, Start.AddDays(start), Start.AddDays(end), Now, "mapping", "hash", true, "connector", [id], 1, id);

    [Fact]
    public void CoverageChecksAllAccountsAndNeverCallsAcceptedAbsenceComplete()
    {
        var missing = SourceCoverage.Evaluate(_expected, [], true, Now.AddHours(1), []);
        missing.Exceptions.Select(e => e.Kind).Should().BeEquivalentTo("MissingAccount", "Gap", "StaleSource");
        var other = _expected with { Source = _expected.Source with { AccountId = Guid.NewGuid() } };
        var covered = SourceCoverage.Evaluate(other, [Delivery("b", 0, 29)], true, Now, []);
        CoverageSnapshot Snapshot(params CoverageRow[] rows) => SourceCoverage.Snapshot(other.Period, other.Source.AccountId, rows);
        Snapshot(covered).Complete.Should().BeTrue();
        Snapshot(covered, missing).CanClose.Should().BeFalse();
        Snapshot(missing).AccountDeclared.Should().BeFalse();
        var dispositions = missing.Exceptions.Select(e => new CoverageDisposition(e.Id, "reviewer", "Alternate evidence", Now)).ToArray();
        var accepted = SourceCoverage.Evaluate(_expected, [], true, Now.AddHours(1), dispositions);
        Snapshot(covered, accepted).CanClose.Should().BeTrue();
        Snapshot(covered, accepted).Complete.Should().BeFalse();
        Snapshot(accepted, covered).Id.Should().Be(Snapshot(covered, accepted).Id);
        Snapshot(accepted, covered).References.Should().HaveCount(4);
        var changed = SourceCoverage.Evaluate(_expected, [Delivery("a", 1, 29)], true, Now.AddHours(1), dispositions);
        Snapshot(covered, changed).CanClose.Should().BeFalse();
    }

    [Fact]
    public void PartialPagesAndRemappingDoNotFillGaps()
    {
        var row = SourceCoverage.Evaluate(_expected, [Delivery("a", 0, 6), Delivery("b", 5, 9),
            Delivery("c", 10, 19) with { Complete = false }, Delivery("d", 20, 29) with { MappingFingerprint = "other" }],
            true, Now, []);
        row.Exceptions.Select(e => e.Kind).Should().BeEquivalentTo("Overlap", "IncompletePages", "ChangedMapping", "Gap");
        row.Exceptions.Single(e => e.Kind == "Gap").Start.Should().Be(Start.AddDays(10));
        SourceCoverage.Evaluate(_expected, [Delivery("a", 0, 14), Delivery("b", 15, 29)], true, Now, [])
            .Exceptions.Should().BeEmpty();
        SourceCoverage.Evaluate(_expected, [Delivery("a", 0, 29)], false, Now, [])
            .Exceptions.Should().ContainSingle(e => e.Kind == "ChangedMapping");
    }

    [Fact]
    public void BackfillRejectsRepeatedAndAmbiguousSourceIdentities()
    {
        var row = new StatementCanonicalRecord(StatementRecordKind.Transaction, "account", "ABC", 1, 2, 3, "trade", Start,
            ExternalTransactionId: "event");
        var retained = StatementImportService.ActivityIdentities([row]);
        retained.Overlaps(StatementImportService.ActivityIdentities([row with { Price = 7 }])).Should().BeTrue();
        Assert.Throws<InvalidDataException>(() => StatementImportService.ActivityIdentities([row, row]));
        Assert.Throws<InvalidDataException>(() => StatementImportService.ActivityIdentities([row with { ExternalTransactionId = null }]));
    }

    [Fact]
    public async Task OnlyVerifiedScopedImportsSatisfyTheDeclaredDataset()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddStatementReconciliationServices(root.FullName);
            var intake = Substitute.For<IStatementReconciliationIntakeAuthority>();
            intake.ResolveAccountingScopeAsync(Arg.Any<StatementReconciliationIntakeScopeRequest>(),
                Arg.Any<CancellationToken>()).Returns(_expected.Period.Scope);
            services.AddSingleton(StatementReconciliationIntakeAuthority.CoverageSourceAuthorization(intake));
            services.AddSingleton<StatementCoverageService>();
            using var provider = services.BuildServiceProvider();
            var service = provider.GetRequiredService<StatementCoverageService>();
            var source = _expected.Source with { DeadlineUtc = DateTimeOffset.UtcNow.AddDays(1), MappingFingerprint = null };
            var period = _expected.Period with { PeriodStart = Start };
            var scope = new Meridian.Contracts.Workstation.CloseReadinessScopeDto("fund", period.Scope.LedgerBookId,
                source.AccountId, "entity", period.Scope.AccountingPeriodId.ToString("D"));
            await service.DeclareAsync(period, source, "controller", default);
            var missing = await service.ReadAsync(scope, "tenant", "company", default);
            missing!.CanClose.Should().BeFalse();
            var csv = "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency\n" +
                      "external,AAPL,5,100,-500,trade,2026-06-20,,USD\n";
            var commit = await provider.GetRequiredService<StatementImportService>().CommitAsync(new(
                new("test.csv", System.Text.Encoding.UTF8.GetBytes(csv)), null, "broker", "BANK",
                source.AccountId.ToString("D"), source.ExternalAccountId, source.Start, source.End, null, "staff")
            { AccountingScope = period.Scope });
            var received = await service.ReadAsync(scope, "tenant", "company", default);
            received!.Rows.Single().Deliveries.Single().ImportId.Should().Be(commit.RunId);
            received.Complete.Should().BeTrue();
            (await service.ReadAsync(scope, "foreign", "company", default)).Should().BeNull();
            await service.DeclareAsync(period, source with { Dataset = "Positions" }, "controller", default);
            (await service.ReadAsync(scope, "tenant", "company", default))!.CanClose.Should().BeFalse();
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task ARolledScheduleStillCoversThePeriodItLeft_AndABackfillFetchesThatPeriod()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddStatementReconciliationServices(root.FullName);
            CoverageSourceScopeAuthorization authorized = (period, _, _, _) =>
                Task.FromResult<Meridian.Domain.Reconciliation.StatementAccountingScope?>(period.Scope);
            services.AddSingleton(authorized);
            services.AddSingleton<StatementCoverageService>();
            using var provider = services.BuildServiceProvider();
            var service = provider.GetRequiredService<StatementCoverageService>();
            var schedules = provider.GetRequiredService<IStatementFetchScheduleStore>();
            var june = _expected.Period with { PeriodStart = Start };
            var schedule = await schedules.UpsertAsync(new StatementFetchSchedule("daily", "fetching", "external",
                _expected.Source.AccountId.ToString("D"), "bank", null, "statement-default", 24, true,
                TenantId: "tenant", CompanyId: "company", PeriodStart: Start, PeriodEnd: june.Scope.AsOfDate,
                AccountingScope: june.Scope, RollForward: true));
            await service.DeclareAsync(june, _expected.Source with
            {
                DeadlineUtc = DateTimeOffset.UtcNow.AddDays(1),
                MappingFingerprint = null,
                ScheduleId = "daily"
            }, "controller", default);
            var scope = new Meridian.Contracts.Workstation.CloseReadinessScopeDto("fund", june.Scope.LedgerBookId,
                _expected.Source.AccountId, "entity", june.Scope.AccountingPeriodId.ToString("D"));
            var before = (await service.ReadAsync(scope, "tenant", "company", default))!;

            var july = june.Scope with { AccountingPeriodId = Guid.NewGuid(), AsOfDate = new DateOnly(2026, 7, 31) };
            var moved = await schedules.AdvancePeriodAsync("daily", june.Scope, new(new DateOnly(2026, 7, 1), july));
            moved.Should().NotBeNull();

            var after = (await service.ReadAsync(scope, "tenant", "company", default))!;
            after.Rows.Single().Exceptions.Should().NotContain(e => e.Kind == "ChangedMapping");
            after.Id.Should().Be(before.Id, "an exception accepted for June stays accepted");
            var target = await service.BackfillTargetAsync(after, after.Rows.Single().Exceptions.Single(e => e.Kind == "Gap").Id, default);
            target.AccountingScope.Should().Be(june.Scope);
            target.PeriodStart.Should().Be(Start);
            target.PeriodEnd.Should().Be(june.Scope.AsOfDate);

            await schedules.UpsertAsync(moved! with { RollForward = false });
            var stopped = (await service.ReadAsync(scope, "tenant", "company", default))!;
            stopped.Id.Should().Be(before.Id, "turning the automatic move off does not undo the moves already made");
            (await service.BackfillTargetAsync(stopped, stopped.Rows.Single().Exceptions.Single(e => e.Kind == "Gap").Id, default))
                .AccountingScope.Should().Be(june.Scope);

            // Anything other than the period still has to match.
            await schedules.UpsertAsync(schedule with
            {
                PeriodStart = new DateOnly(2026, 7, 1),
                PeriodEnd = july.AsOfDate,
                AccountingScope = july with { LedgerBookId = Guid.NewGuid() }
            });
            (await service.ReadAsync(scope, "tenant", "company", default))!.Rows.Single().Exceptions
                .Should().Contain(e => e.Kind == "ChangedMapping");
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void DeferredDataRootComposesTheCoverageStackWhenFirstResolved()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var resolutions = 0;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddStatementReconciliationServices(_ =>
            {
                resolutions++;
                return root.FullName;
            });
            services.AddSingleton(Substitute.For<IStatementReconciliationIntakeAuthority>());
            services.AddSingleton(sp => StatementReconciliationIntakeAuthority.CoverageSourceAuthorization(
                sp.GetRequiredService<IStatementReconciliationIntakeAuthority>()));
            services.AddSingleton<StatementCoverageService>();
            using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

            resolutions.Should().Be(0, "a host such as the desktop loads its data root after composition");
            provider.GetRequiredService<StatementCoverageService>().Should().NotBeNull();
            resolutions.Should().BePositive();
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task RetainedEvidenceAndDispositionSurviveRestart()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SourceCoverageStore(root.FullName);
            await store.DeclareAsync(_expected, default);
            var row = SourceCoverage.Evaluate(_expected, [], true, Now, []);
            var snapshot = SourceCoverage.Snapshot(_expected.Period, _expected.Source.AccountId, [row]);
            await store.RetainAsync(snapshot, default);
            await store.AcceptAsync(snapshot, row.Exceptions[0].Id, "controller", "manual confirmation", default);
            var state = await new SourceCoverageStore(root.FullName).LoadAsync(default);
            state.Snapshots.Single().Id.Should().Be(snapshot.Id);
            state.Dispositions.Single().Actor.Should().Be("controller");
            state.Expectations.Single().Should().Be(_expected);
        }
        finally
        {
            root.Delete(true);
        }
    }
}
