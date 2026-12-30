using System.Text;
using FluentAssertions;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Archival;
using Meridian.Storage.Reconciliation;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.AccountingRuleBookTests;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;
using Fixture = Meridian.Tests.FinancialOperations.AccountingClassification.StatementAccountingWorkflowTests.Fixture;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

/// <summary>Exercises the real connector, canonical artifact verification and completed workflow checkpoints.</summary>
public sealed class ClassificationPopulationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"classification-{Guid.NewGuid():N}");
    private readonly Fixture _fixture = new();
    private readonly IAcceptedFinancialPopulationReader _batches = Substitute.For<IAcceptedFinancialPopulationReader>();
    private readonly ICloseReadinessSubjectSource _subjects = Substitute.For<ICloseReadinessSubjectSource>();
    private readonly IStatementReconciliationIntakeAuthority _authority = Substitute.For<IStatementReconciliationIntakeAuthority>();
    private readonly StatementAccountingScope _scope = new(Subject.FundProfileId, Subject.LedgerBookId, Period, Fixture.Open.EndDate);
    private readonly ClassificationPopulationSource _source;
    private readonly JsonCanonicalStatementStore _canonical;
    private readonly StatementImportService _imports;
    private readonly StatementReturnEvidenceReader _returns;

    public ClassificationPopulationTests()
    {
        var writer = new AtomicFileWriterAdapter();
        var catalog = new StatementMappingProfileCatalog(new FileStatementMappingProfileStore(_root));
        var registry = new StatementConnectorRegistry([new CsvStatementConnector(catalog)]);
        _canonical = new JsonCanonicalStatementStore(_root, writer);
        var recovery = new InMemoryStatementRunRecoveryRepository();
        var matches = new InMemoryStatementRunMatchArtifactStore();
        var workflow = new StatementRunWorkflowService(_canonical, new JsonReconciliationCaseStore(_root, writer),
            new JsonReconciliationBreakStore(_root, writer), new CsvBrokerStatementService(_canonical),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()),
            recoveryRepository: recovery, matchArtifactStore: matches, caseworkCommitStore: new FileStatementCaseworkCommitStore(_root, writer));
        _imports = new StatementImportService(registry, catalog, workflow, _root);
        var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
        tenancy.ResolveAsync(Subject.FundProfileId).Returns(new FundProfileOwnership(Subject.FundProfileId, "tenant", "company"));
        _subjects.GetSubjectAsync(Subject.ForPeriod(Period)).Returns(new CloseReadinessSubjectDto(
            Subject.ForPeriod(Period), "Ready", Now, "v1", ["valid"]));
        _authority.ResolveAccountingScopeAsync(Arg.Any<StatementReconciliationIntakeScopeRequest>()).Returns(_scope);
        _batches.ReadAcceptedAsync("tenant", "company", Subject.ForPeriod(Period), default)
            .Returns(Array.Empty<AcceptedFinancialTransaction>());
        _source = new(_fixture.Store, _subjects, tenancy, _fixture.Ledger, _authority,
            _canonical, matches, recovery, new StatementCanonicalEvidenceReader(_root), _batches);
        _returns = new(new FinancialImportReader(new FileFinancialImportStore(_root)), _canonical,
            new StatementHoldingEvidenceReader(_canonical, workflow, new StatementCanonicalEvidenceReader(_root), registry),
            _source, _fixture.Projector);
    }

    private async Task CommitAsync(string id, string amount = "15.00", string? profile = StatementBuiltInProfiles.ClassifiedCsvV1ProfileId)
    {
        var document = new StatementSourceDocument("review.csv", Encoding.UTF8.GetBytes(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency,externalTransactionId,description\n" +
            $"bank-account,,0,0,{amount},interest,2026-01-15,USD,{id},Credit interest account 1\n"), profile);
        await _imports.CommitAsync(new(document, CsvStatementConnector.ConnectorId, "broker", "Bank",
            Subject.FundAccountId.ToString("D"), "bank-account", Fixture.Open.StartDate, Fixture.Open.EndDate, null, "operator")
        { AccountingScope = _scope });
    }

    private Task<ClassificationPopulation> LoadAsync() => _source.LoadAsync(Subject, Period, default);

    [Fact]
    public async Task TradeIdentityFeesAndReportedGainSurviveTheRetainedClassifiedCsv()
    {
        var security = Guid.NewGuid();
        var document = new StatementSourceDocument("sales.csv", Encoding.UTF8.GetBytes(
            "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency,externalTransactionId,description,securityId,feesCommission,orderId,reportedRealizedGain\n" +
            $"bank-account,XYZ,-12,130,1557,sell,2026-01-15,USD,sale-1,Equity sale,{security:D},3,ord-1,315.00\n"),
            StatementBuiltInProfiles.ClassifiedCsvV1ProfileId);
        var request = new StatementImportCommitRequest(document, CsvStatementConnector.ConnectorId, "broker", "Bank",
            Subject.FundAccountId.ToString("D"), "bank-account", Fixture.Open.StartDate, Fixture.Open.EndDate, null, "operator")
        { AccountingScope = _scope, TenantId = "tenant", CompanyId = "company" };
        var preview = await _imports.PreviewReviewAsync(request);
        preview.ReviewId.Should().NotBeNull();
        var review = await _imports.GetReviewAsync(preview.ReviewId!, "tenant", "company");
        var reviewed = review!.Rows.Single().Record;
        reviewed.SecurityId.Should().Be(security);
        reviewed.ReportedRealizedGain.Should().Be(315m);
        reviewed.OrderId.Should().Be("ord-1");
        await _imports.CommitAsync(request with { ReviewId = preview.ReviewId });
        var current = await LoadAsync();
        current.CoverageIssues.Should().BeEmpty();
        var retained = current.Transactions.Single();
        retained.Record.ReportedRealizedGain.Should().Be(315m);
        retained.Record.FeesCommission.Should().Be(3m);
        retained.Record.OrderId.Should().Be("ord-1");
        retained.Record.SecurityId.Should().Be(security);
        StatementTradeLedger.IsTrade(retained).Should().BeTrue();
        current.Classifier.Evaluate(retained).Status.Should().Be(ClassificationStatus.Unsupported);
        var corrected = retained.Record with { ReportedRealizedGain = 317m };
        FinancialEventIdentity.Revision(corrected).Should().NotBe(retained.RevisionId);
        StatementEventSelection.Of(retained with { Record = corrected, RevisionId = FinancialEventIdentity.Revision(corrected) })
            .Fingerprint.Should().NotBe(StatementEventSelection.Of(retained).Fingerprint);
    }

    [Fact]
    public async Task StatementReturnEvidence_RequiresActiveAcceptanceAndReplaysReviewAndSourceEveryTime()
    {
        await CommitAsync("current");
        var row = (await LoadAsync()).Transactions.Single();
        Task<StatementReturnEvidence> Read(string run, string tenant = "tenant") =>
            _returns.ReadAsync(tenant, "company", Subject.FundAccountId, Subject.EntityId, Fixture.Open.StartDate.AddDays(-1),
                Fixture.Open.EndDate, new HashSet<string> { run }, default);

        (await Read("superseded")).Windows.Should().BeEmpty();
        var accounting = await Read(row.RunId);
        accounting.Issues.Should().BeEmpty();
        accounting.Windows.Should().ContainSingle().Which.RunId.Should().Be(row.RunId);
        accounting.Decisions.Should().ContainSingle().Which.Status.Should().NotBe(ClassificationStatus.Excluded);
        _fixture.Accept(row);
        await _fixture.ExecuteAsync(_fixture.Command(StatementAccountingAction.RequestExclusion, 0, row));
        (await Read(row.RunId)).Decisions.Single().Status.Should().Be(ClassificationStatus.ExclusionPending);
        await _fixture.ExecuteAsync(_fixture.Command(StatementAccountingAction.ApproveExclusion, 1, row), "controller");
        var approved = await Read(row.RunId);
        approved.Issues.Should().BeEmpty();
        approved.Decisions.Single().Status.Should().Be(ClassificationStatus.Excluded);
        Func<Task> foreign = () => Read(row.RunId, "different");
        await foreign.Should().ThrowAsync<UnauthorizedAccessException>();
        var artifact = Directory.GetFiles(_root, "canonical-evidence.json", SearchOption.AllDirectories).Single();
        File.Move(artifact, artifact + ".quarantined");
        var damaged = await Read(row.RunId);
        damaged.Issues.Should().NotBeEmpty();
        damaged.Windows.Should().BeEmpty();
    }

    [Fact]
    public async Task OnlyCompletedScopedActivityIsPresentAndLegacyCoverageRequiresEnrollment()
    {
        await CommitAsync("current");
        await CommitAsync("old", profile: null);
        var population = await LoadAsync();
        population.CoverageIssues.Should().BeEmpty();
        population.UnenrolledFiles.Should().Be(1);
        var activity = population.Transactions.Should().ContainSingle().Which;
        activity.Record.ProviderActivityCode.Should().Be("interest");
        activity.Record.ExternalTransactionId.Should().Be("current");
        activity.Record.Description.Should().Be("Credit interest account 1");
        activity.EconomicId.Should().Be(FinancialEventIdentity.ProviderKey("tenant", "company", Subject.FundAccountId,
            "Bank", activity.Record));
        await _fixture.Store.AppendAsync([new(Subject, 0, new(Guid.NewGuid(), "digest", "preparer", Now,
            "Include legacy", "mandate", EnrolledPeriod: Period), Period)], default);
        var all = await LoadAsync();
        all.Transactions.Should().HaveCount(2);
        all.IncludesLegacy.Should().BeTrue();
        all.UnenrolledFiles.Should().Be(0);
        var missing = Directory.GetFiles(_root, "canonical-evidence.json", SearchOption.AllDirectories).First();
        File.Move(missing, missing + ".quarantined");
        (await LoadAsync()).CoverageIssues.Should().ContainSingle(issue => issue.Contains("Incomplete retained import"));
    }

    [Fact]
    public async Task MissingAccountingSidecarCannotTurnRequiredImportIntoOptionalLegacyCoverage()
    {
        await CommitAsync("required");
        var retained = (await _canonical.ListImportsAsync()).Single();
        retained.ExecutedMappingFingerprint.Should().Be(StatementBuiltInProfiles.ClassifiedCsvV1Fingerprint);
        var path = Directory.GetFiles(_root, "canonical-evidence.json", SearchOption.AllDirectories).Single();
        File.Move(path, path + ".quarantined");
        var result = await LoadAsync();
        result.UnenrolledFiles.Should().Be(0);
        result.CoverageIssues.Should().ContainSingle(issue => issue.Contains("Incomplete retained import"));
    }

    [Fact]
    public async Task ConflictingProviderRowsNeedExplicitCorrectionAndOneAcceptedBatchWins()
    {
        await CommitAsync("123");
        await CommitAsync("123", "19.00");
        var conflict = await LoadAsync();
        conflict.CoverageIssues.Should().ContainSingle(issue => issue.Contains("Conflicting retained revisions"));
        var correction = conflict.Transactions.Single().Record with { CashAmount = 19.00m };
        var accepted = new AcceptedFinancialTransaction(conflict.Transactions.Single().EconomicId,
            FinancialEventIdentity.Revision(correction), "accepted", "Bank", Guid.NewGuid(), correction)
        { ReconciledImports = (await _canonical.ListImportsAsync()).Select(i => i.ImportId).ToArray() };
        _batches.ReadAcceptedAsync("tenant", "company", Subject.ForPeriod(Period), default).Returns(new[] { accepted });
        var resolved = await LoadAsync();
        resolved.CoverageIssues.Should().BeEmpty();
        resolved.Transactions.Should().Equal(accepted);

        // Coverage is limited to the files that participated in the original decision.
        await CommitAsync("123", "21.00");
        var later = await LoadAsync();
        later.CoverageIssues.Should().ContainSingle(issue => issue.Contains("Conflicting retained revisions"));
        later.Transactions.Should().Equal(accepted);
    }

    [Fact]
    public async Task OneCreditDeliveredByABatchAndAFileUnderDifferentIdsIsHeldForReview()
    {
        await CommitAsync("file-id");
        var record = (await LoadAsync()).Transactions.Single().Record with { ExternalTransactionId = "batch-id" };
        var accepted = new AcceptedFinancialTransaction("batch-event", FinancialEventIdentity.Revision(record),
            "accepted", "Bank", Guid.NewGuid(), record);
        _batches.ReadAcceptedAsync("tenant", "company", Subject.ForPeriod(Period), default).Returns(new[] { accepted });
        var population = await LoadAsync();
        population.CoverageIssues.Should().BeEmpty();
        population.Transactions.Should().HaveCount(2);
        var disposition = new ClassificationDisposition(population, [], []);
        population.Transactions.Select(t => disposition.Evaluate(t).Status).Should().AllBeEquivalentTo(ClassificationStatus.PossibleDuplicate);
    }

    [Fact]
    public async Task UnknownOrForeignScopeNeverFallsBackToAnotherFund()
    {
        var foreign = () => _source.LoadAsync(Subject with { TenantId = "foreign" }, Period, default);
        await foreign.Should().ThrowAsync<UnauthorizedAccessException>();
        _subjects.GetSubjectAsync(Subject.ForPeriod(Period)).Returns(new CloseReadinessSubjectDto(
            Subject.ForPeriod(Guid.NewGuid()), "Ready", Now, "stale", ["unknown"]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(LoadAsync);
        await _batches.DidNotReceiveWithAnyArgs().ReadAcceptedAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task UnconfiguredHostOnlyOmitsTheCheckOnPositiveProofOfNoApplicableActivity()
    {
        var noSource = new ClassificationCloseContributor(null, null, null, _canonical, _batches, false, TimeProvider.System);
        var configured = new ClassificationCloseContributor(null, null, null, _canonical, _batches, true, TimeProvider.System);
        var scope = Subject.ForPeriod(Period);
        (await noSource.EvaluateAsync(scope, "tenant", "company", default)).Should().BeNull();
        (await configured.EvaluateAsync(scope, "tenant", "company", default))!.Status.Should().Be("Unavailable");
        var missingBatchReader = new ClassificationCloseContributor(null, null, null, _canonical, null, false, TimeProvider.System);
        (await missingBatchReader.EvaluateAsync(scope, "tenant", "company", default))!.Status.Should().Be("Unavailable");
        await CommitAsync("legacy", profile: null);
        (await noSource.EvaluateAsync(scope, "tenant", "company", default))!.Status.Should().Be("Unavailable");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
