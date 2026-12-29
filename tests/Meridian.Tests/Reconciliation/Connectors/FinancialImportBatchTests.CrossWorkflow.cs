using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Features;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Archival;
using Meridian.Storage.Ledger;
using Meridian.Storage.Reconciliation;
using Meridian.Tests.Storage;
using Meridian.Tests.Ui;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using ClassificationFixture = Meridian.Tests.FinancialOperations.AccountingClassification.StatementAccountingWorkflowTests.Fixture;

namespace Meridian.Tests.Reconciliation.Connectors;

public sealed partial class FinancialImportBatchTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task WorkstationResolvesStatementJournalAndAllCloseContributorsTogether()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var path = Path.Combine(_root, "appsettings.json");
        await File.WriteAllTextAsync(path, "{}");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new Meridian.Application.UI.ConfigStore(path));
        services.AddSingleton(Substitute.For<Meridian.DataIntegration.Credentials.IProviderCredentialStore>());
        services.AddSingleton(new Meridian.Storage.StorageOptions { RootPath = _root });
        services.AddSingleton(db.Options);
        services.AddSingleton<ILedgerJournalStore>(db.JournalStore);
        var configuration = new ConfigurationBuilder().Build();
        new LedgerFeatureRegistration().Register(services, CompositionOptions.Minimal with
        {
            ConfigPath = path,
            Configuration = configuration,
            EnableProcessWideHostedServices = false
        });
        services.AddStatementReconciliationServices(_root);
        services.AddWorkstationSharedServices(configuration);
        await using var host = services.BuildServiceProvider();

        var contributors = host.GetServices<IFinancialCloseContributor>().Select(c => c.ContributorId).ToArray();
        contributors.Should().OnlyHaveUniqueItems();
        contributors.Should().Contain(["journal-population", "classification", "import-completeness", "external-gl", "statement-continuity"]);
        host.GetRequiredService<StatementAccountingService>().Should().NotBeNull();
        host.GetRequiredService<IFinancialOperationsCommandCenterReadService>().Should().NotBeNull();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task AcceptedInterestReachesOneJournalExternalCloseAndRetainedReportWithoutPreviewPosting()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var owner = _subject with { Start = new(2026, 10, 1), End = new(2026, 10, 31) };
        var scope = owner.Scope;
        var subject = ClassificationSubject.From(owner.TenantId, owner.CompanyId, scope);
        var periodId = Guid.Parse(scope.PeriodId!);
        var book = new LedgerBookRecord(subject.LedgerBookId, subject.FundProfileId, subject.EntityId,
            FundStructureNodeKindDto.Entity, "Operating", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var period = new LedgerAccountingPeriod(periodId, book.LedgerBookId, 2026, 10, "October",
            owner.Start, owner.End, "Open", DateTimeOffset.UtcNow, null, 0)
        { MutationActor = "controller" };
        await db.JournalStore.SaveLedgerBookAsync(book);
        await db.JournalStore.SavePeriodAsync(period, 0);

        var intake = OpenBatch();
        _authority.Ingestion = Commit;
        var created = await intake.CreateAsync(owner, Guid.NewGuid(), null, "operator");
        var segment = Csv("FUND-A,,0,0,15,interest,2026-10-15,USD,INT-01");
        var staged = await intake.StageAsync(owner, created.BatchId, created.Version, segment, null,
            owner.Start, owner.End, null, "operator");
        var checkedBatch = await Validate(intake, staged, [Cash(115m, 1)]);
        var batches = new FinancialImportReader(new FileFinancialImportStore(_root));
        async Task<string?> Status(IFinancialCloseContributor check) =>
            (await check.EvaluateAsync(scope, owner.TenantId, owner.CompanyId, default))?.Status;
        (await Status(batches)).Should().Be("Blocked");
        var published = await Publish(checkedBatch);
        (await Publish(checkedBatch)).Receipt.Should().Be(published.Receipt);
        (await Status(batches)).Should().Be("Ready");
        var item = (await batches.ReadAcceptedAsync(owner.TenantId, owner.CompanyId, scope)).Should().ContainSingle().Which;
        item.BatchId.Should().Be(created.BatchId);
        _attempts.Should().ContainSingle();

        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(book.FundProfileId).Returns(new FundProfileOwnership(book.FundProfileId, owner.TenantId, owner.CompanyId));
        var classificationStore = new PostgresClassificationStore(db.Options);
        var canonical = new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter());
        var structures = Substitute.For<Meridian.Contracts.Services.IFundStructureService>();
        var organizationId = Guid.NewGuid();
        var since = DateTimeOffset.UnixEpoch;
        var graph = new OrganizationStructureGraphDto(
            [new(organizationId, "ORG", "Reporting organization", "USD", true, since, null, [])],
            [], [], [], [], [], [], [], [],
            [new(organizationId, FundStructureNodeKindDto.Organization, "ORG", "Reporting organization", null, true, since, null),
             new(subject.EntityId, FundStructureNodeKindDto.Entity, "ENTITY", "Operating", null, true, since, null)],
            [new(Guid.NewGuid(), organizationId, subject.EntityId, OwnershipRelationshipTypeDto.Owns, 100m, true, since, null, null)], []);
        var endOfPeriod = new DateTimeOffset(owner.End.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc));
        structures.GetOrganizationStructureAsync(Arg.Is<OrganizationStructureQuery>(q => q.ActiveOnly && q.AsOf == endOfPeriod),
            Arg.Any<CancellationToken>()).Returns(graph);
        var source = new ClassificationPopulationSource(classificationStore, _authority, tenancy, db.JournalStore,
            Substitute.For<IStatementReconciliationIntakeAuthority>(), canonical, new InMemoryStatementRunMatchArtifactStore(),
            new InMemoryStatementRunRecoveryRepository(), new StatementCanonicalEvidenceReader(_root), batches, structures);
        var chart = Substitute.For<IAccountingConfigurationService>();
        chart.GetWorkspaceAsync(book.FundProfileId, book.LedgerBookId, Arg.Any<CancellationToken>(), owner.TenantId, owner.CompanyId)
            .Returns(new AccountingConfigurationWorkspaceDto(book.FundProfileId, book.LedgerBookId,
                AccountingConfigurationStatusDto.Active, "v1", DateTimeOffset.UtcNow, [], ClassificationFixture.Chart,
                [], [], [], [], TenantId: owner.TenantId, CompanyId: owner.CompanyId));
        var drafts = new PostgresManualJournalEntryDraftStore(db.Options);
        var projector = new ClassificationProjectionService(db.JournalStore, chart, drafts, source, new StatementJournalPreview());
        var guard = new ClassificationDraftGuard(source, projector, TimeProvider.System);
        var workbench = new ManualJournalEntryWorkbenchService(drafts, chart, new InMemoryAccountingActionAuditStore(),
            journalStore: db.JournalStore, classificationGuard: () => guard);
        var service = new StatementAccountingService(source, classificationStore, projector, guard,
            new StatementDraftIntake(new(workbench, drafts, chart)), TimeProvider.System);
        var coverage = new ClassificationCloseContributor(source, db.JournalStore, drafts, canonical, batches, true, TimeProvider.System);
        (await Status(coverage)).Should().Be("Blocked");
        var workspace = await service.GetAsync(scope, owner.TenantId, owner.CompanyId, default);
        var selected = workspace.Rows.Should().ContainSingle().Which.Event;
        selected.EconomicId.Should().Be(item.EconomicId);
        var classify = new StatementAccountingCommand(scope, Guid.NewGuid(), workspace.Version, StatementAccountingAction.Adjudicate,
            "Bank interest", "retained-interest-advice", Events: [selected], Treatment: StatementTreatment.CashInterest);
        Task<StatementAccountingResult> Execute(StatementAccountingCommand request) =>
            service.ExecuteAsync(request, owner.TenantId, owner.CompanyId, "preparer", default);
        var classified = await Execute(classify);
        var prepare = classify with
        {
            CommandId = Guid.NewGuid(),
            ExpectedVersion = classified.Version,
            Action = StatementAccountingAction.Prepare,
            Treatment = null
        };
        var prepared = await Execute(prepare);
        var outcome = prepared.Outcomes.Should().ContainSingle().Which;
        outcome.Status.Should().Be("Draft", outcome.Message);
        (await Execute(prepare)).Outcomes.Single().JournalEntryId.Should().Be(outcome.JournalEntryId);
        var draft = (await drafts.ListAsync(book.FundProfileId, book.LedgerBookId, default, owner.TenantId, owner.CompanyId)).Single();
        (await db.JournalStore.GetByPeriodAsync(periodId)).Should().BeEmpty();
        // An identical delivery after reservation must neither strand the draft nor rewrite its provenance.
        var duplicate = await intake.CreateAsync(owner, Guid.NewGuid(), published.BatchId, "operator");
        var restaged = await intake.StageAsync(owner, duplicate.BatchId, duplicate.Version, segment, null,
            owner.Start, owner.End, null, "operator");
        var repeated = await Publish(await Validate(intake, restaged, [Cash(115m, 1)]));
        repeated.Receipt.Should().Be(published.Receipt);
        _attempts.Should().ContainSingle();
        var submitted = await workbench.SubmitApprovalAsync(new(draft.JournalEntryId, book.FundProfileId, draft.PreparedBy,
            draft.Version, LedgerBookId: book.LedgerBookId, TenantId: owner.TenantId, CompanyId: owner.CompanyId));
        async Task<ManualJournalEntryDraftDto> Act(ManualJournalEntryDraftDto current, JournalEntryLifecycleActionDto action, string actor)
        {
            var proof = $"/api/workstation/evidence/subjects/accounting-record/review/{action}/tenant/{owner.TenantId}/company/{owner.CompanyId}/ledger-book/{book.LedgerBookId:D}/{periodId:D}";
            return (await workbench.ApplyLifecycleActionAsync(new(current.JournalEntryId, book.FundProfileId, action, actor,
                current.Version, "Independent review", EvidenceLinks: [proof], LedgerBookId: book.LedgerBookId,
                TenantId: owner.TenantId, CompanyId: owner.CompanyId))).JournalEntry;
        }
        var approved = await Act(submitted, JournalEntryLifecycleActionDto.Approve, "reviewer");
        (await Status(coverage)).Should().Be("Blocked");
        await Act(approved, JournalEntryLifecycleActionDto.Post, "controller");
        (await Status(coverage)).Should().Be("Ready");
        var journal = (await db.JournalStore.GetByPeriodAsync(periodId)).Should().ContainSingle().Which;
        journal.Entry.Lines.Sum(line => line.Debit).Should().Be(15m);
        journal.Entry.Lines.Sum(line => line.Credit).Should().Be(15m);

        journal.Entry.Lines.Should().OnlyContain(line => line.Dimensions != null &&
            line.Dimensions.OrganizationId == organizationId.ToString("D"));
        var external = await CompareInterestAsync(db.JournalStore, owner);
        (await Status(external)).Should().Be("Ready");
        await ReportLedgerAmountProvenanceTests.VerifyStatementReportAsync(new(owner.TenantId, owner.CompanyId,
            book.FundProfileId, book.LedgerBookId, periodId), journal, item.EconomicId, item.BatchId.ToString("D"));
        (await db.JournalStore.GetByPeriodAsync(periodId)).Should().ContainSingle()
            .Which.Entry.JournalEntryId.Should().Be(journal.Entry.JournalEntryId);
        (await Status(external)).Should().Be("Ready");
        var replacement = await intake.CreateAsync(owner, Guid.NewGuid(), repeated.BatchId, "operator");
        (await Status(batches)).Should().Be("Blocked");
        await intake.CancelAsync(owner, replacement.BatchId, replacement.Version, "operator");
        (await Status(batches)).Should().Be("Ready");
        (await Status(coverage)).Should().Be("Ready");
    }

    private async Task<ExternalGlReviewService> CompareInterestAsync(ILedgerJournalStore ledger,
        FinancialImportSubject owner)
    {
        var provider = new ReviewProvider
        {
            Transform = report => new(report.Summary,
                [new("100", "100", "Deposits", "Asset", "USD", true), new("200", "200", "Interest", "Revenue", "USD", true)],
                [new("interest-01", new(2026, 10, 15), "Interest", "USD", 15m, 15m,
                    [new("debit", "100", "100", "Deposits", 15m, 0m, "USD"), new("credit", "200", "200", "Interest", 0m, 15m, "USD")])],
                [new("100", "100", "Deposits", "Asset", 15m, 0m, "USD", owner.End),
                    new("200", "200", "Interest", "Revenue", 0m, 15m, "USD", owner.End)])
        };
        var state = new AccountingSystemIntegrationStateStore(_root);
        var review = new ExternalGlReviewService(new([provider], ledger, stateStore: state), state, ledger);
        var scope = new ExternalGlReviewScope(provider.ProviderId, owner.Scope.FundProfileId!,
            owner.Scope.LedgerBookId!.Value, owner.TenantId, owner.CompanyId);
        var period = Guid.Parse(owner.Scope.PeriodId!);
        var source = await review.CaptureAsync(scope, period, default);
        ExternalGlAccountRuleDto[] rules = [new("Cash", "100"), new("Cash Interest Income", "200")];
        var policy = await review.DraftAsync(scope, new("Interest mapping", source.RevisionId,
            owner.Start, owner.End, true, rules, []), "operator");
        await review.CertifyAsync(scope, new(policy.PolicyId, "approved-interest-mapping"), "reviewer");
        (await review.EvaluateAsync(owner.Scope, owner.TenantId, owner.CompanyId, default))!.Status.Should().Be("Incomplete");
        var run = await review.StartAsync(scope, new("compare-interest", [new(period, source.RevisionId)]), "controller");
        var row = run.Periods.Single();
        row.Status.Should().Be("Completed", row.Recovery);
        row.Comparison!.IsReconciled.Should().BeTrue();
        provider.Calls.Should().Be(1);
        return review;
    }
}
