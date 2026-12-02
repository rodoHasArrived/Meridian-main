using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.FinancialOperations.Intercompany;

/// <summary>
/// A lender lends to a borrower under an agreement approved from 1 January 2026 at 5%. Legal approves an amendment to
/// 5.5% from 1 July. The loan profile still pins version 1, so from July accruals would refuse (ADR-036). The amendment
/// workflow shows that gap before close and drafts the re-pinned profile revision; it never approves anything.
/// Synthetic only.
/// </summary>
public sealed class IntercompanyAmendmentServiceTests
{
    private const string Tenant = "tenant-a";
    private static readonly IntercompanyAgreementCallContext Context = new(Tenant, "group-controller");
    private static readonly Guid Agreement = Guid.Parse("cc111111-1111-1111-1111-111111111111");
    private static readonly Guid Lender = Guid.Parse("a1111111-1111-1111-1111-111111111111");
    private static readonly Guid Borrower = Guid.Parse("b1111111-1111-1111-1111-111111111111");
    private static readonly Guid LenderBook = Guid.Parse("a2222222-2222-2222-2222-222222222222");
    private static readonly Guid Profile = Guid.Parse("c1111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset January = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnApprovedAmendment_ShowsTheDaysTheOldProfileNoLongerCovers()
    {
        var harness = await Harness.CreateAsync();

        var coverage = await harness.Service.GetAsync(Context, LenderBook, new(2026, 6, 1), new(2026, 7, 31));

        var gap = Assert.Single(coverage.Gaps);
        Assert.Equal(("repin-required", 1, 2), (gap.Reason, gap.PinnedAgreementVersion, gap.LegalAgreementVersion));
        Assert.Equal((new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31)), (gap.From, gap.Through));
        Assert.Equal((Profile, "LOAN-PRINCIPAL", Agreement), (gap.ArrangementId, gap.ArrangementReference, gap.AgreementId));
        Assert.Contains(coverage.SourceVersions, item => item.SourceKind == "accounting-profile" && item.SourceId == Profile.ToString("D"));
    }

    [Fact]
    public async Task DraftingRePins_ProducesAReviewableDraft_ThatClosesTheGapOnlyOnceApproved()
    {
        var harness = await Harness.CreateAsync();

        var result = await harness.Service.DraftRepinsAsync(Context, Agreement, new(Guid.NewGuid(), 2, "July rate amendment"), Allow);

        var outcome = Assert.Single(result.Profiles);
        Assert.Equal(("Drafted", 1), (outcome.Outcome, outcome.PreviousAgreementVersion));
        Assert.Equal((new DateOnly(2026, 7, 1), (DateOnly?)null), (result.EffectiveFrom, result.EffectiveTo));
        var draft = (await harness.Store.GetAsync(Tenant, Profile))!.Current;
        Assert.Equal((IntercompanyAccountingArrangementStatusDto.Draft, 2, "hash-2"), (draft.Status, draft.CanonicalAgreementVersion, draft.CanonicalPayloadHash));
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero), draft.EffectiveFrom);
        // A draft grants nothing: the days stay uncovered until a reviewer approves it.
        Assert.Single((await harness.Service.GetAsync(Context, LenderBook, new(2026, 7, 1), new(2026, 7, 31))).Gaps);

        await harness.Store.AppendAsync(Tenant, draft.Version, new(Guid.NewGuid(), new string('d', 64), IntercompanyAccountingArrangementActionDto.Submit,
            "group-controller", draft.UpdatedAt, null, draft with { Version = draft.Version + 1, Status = IntercompanyAccountingArrangementStatusDto.Submitted }));
        await harness.Store.AppendAsync(Tenant, draft.Version + 1, new(Guid.NewGuid(), new string('e', 64), IntercompanyAccountingArrangementActionDto.Approve,
            "accounting-reviewer", draft.UpdatedAt, null, draft with
            {
                Version = draft.Version + 2,
                Status = IntercompanyAccountingArrangementStatusDto.Approved,
                ApprovedBy = "accounting-reviewer",
                ApprovedAt = draft.UpdatedAt
            }));

        Assert.Empty((await harness.Service.GetAsync(Context, LenderBook, new(2026, 6, 1), new(2026, 7, 31))).Gaps);
    }

    [Fact]
    public async Task ARetryReturnsTheSameDraft_AndAnOpenRevisionIsNeverOverwritten()
    {
        var harness = await Harness.CreateAsync();
        var request = new DraftIntercompanyProfileRepinsRequest(Guid.NewGuid(), 2, "July rate amendment");
        await harness.Service.DraftRepinsAsync(Context, Agreement, request, Allow);
        var drafted = (await harness.Store.GetAsync(Tenant, Profile))!.Current;

        var retry = await harness.Service.DraftRepinsAsync(Context, Agreement, request, Allow);

        Assert.Equal("AlreadyPinned", Assert.Single(retry.Profiles).Outcome);
        Assert.Equal(drafted.Version, (await harness.Store.GetAsync(Tenant, Profile))!.Current.Version);

        // A colleague's open draft pinned to the old version is left for them to finish.
        var other = await Harness.CreateAsync();
        var current = (await other.Store.GetAsync(Tenant, Profile))!.Current;
        await other.Store.AppendAsync(Tenant, current.Version, new(Guid.NewGuid(), new string('f', 64), IntercompanyAccountingArrangementActionDto.Revise,
            "colleague", current.UpdatedAt, "Mapping fix", current with
            {
                RevisionId = Guid.NewGuid(),
                RevisionNumber = 2,
                Version = current.Version + 1,
                Status = IntercompanyAccountingArrangementStatusDto.Draft,
                ApprovedAt = null,
                ApprovedBy = null
            }));
        var skipped = Assert.Single((await other.Service.DraftRepinsAsync(Context, Agreement, request, Allow)).Profiles);
        Assert.Equal("Skipped", skipped.Outcome);
        Assert.Contains("finish or replace it first", skipped.Detail);
    }

    [Fact]
    public async Task AnInaccessibleDependentProfile_RefusesTheWholeBatchBeforeAnythingIsDrafted()
    {
        var harness = await Harness.CreateAsync();
        var before = (await harness.Store.GetAsync(Tenant, Profile))!.Current.Version;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => harness.Service.DraftRepinsAsync(Context, Agreement,
            new(Guid.NewGuid(), 2, "July rate amendment"), (_, _, _) => Task.FromResult(false)));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.DraftRepinsAsync(Context, Agreement, new(Guid.NewGuid(), 2, " "), Allow));

        Assert.Equal(before, (await harness.Store.GetAsync(Tenant, Profile))!.Current.Version);
    }

    [Fact]
    public async Task AProfileWhoseApprovedWindowEnds_LeavesTheRemainingActiveDaysUncovered()
    {
        var harness = await Harness.CreateAsync(profileEnd: new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));

        var gap = Assert.Single((await harness.Service.GetAsync(Context, LenderBook, new(2026, 2, 20), new(2026, 3, 10))).Gaps);

        Assert.Equal(("no-approved-profile", new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 10)), (gap.Reason, gap.From, gap.Through));
    }

    [Fact]
    public async Task AProposal_ListsOnlyTheFieldsItChanges()
    {
        var harness = await Harness.CreateAsync();
        var proposal = new IntercompanyAgreementProposalDto(Guid.NewGuid(), IntercompanyAgreementActionDto.Amend, IntercompanyAgreementProposalStateDto.Draft,
            harness.Version2.Terms with { EffectiveTo = new DateOnly(2027, 6, 30), Terms = harness.Version2.Terms.Terms! with { FixedAnnualRate = 0.06m } },
            2, ["legal-preparer"], null, null, null, January, January, null);
        harness.Proposals.Add(proposal);

        var changes = await harness.Service.GetProposalChangesAsync(Context, Agreement, proposal.ProposalId);

        Assert.Equal(2, changes.BaseAgreementVersion);
        Assert.Equal([("effectiveTo", null, "2027-06-30"), ("terms.fixedAnnualRate", "0.055", "0.06")],
            changes.Changes.Select(item => (item.Field, item.Before, item.After)));
    }

    private static Task<bool> Allow(IntercompanyAccountingArrangementDto profile, IntercompanyAgreementRevisionDto legal, CancellationToken ct)
        => Task.FromResult(true);

    private sealed record Harness(IntercompanyAmendmentService Service, InMemoryIntercompanyAccountingArrangementStore Store,
        List<IntercompanyAgreementProposalDto> Proposals, IntercompanyAgreementRevisionDto Version2)
    {

        public static async Task<Harness> CreateAsync(DateTimeOffset? profileEnd = null)
        {
            var terms = new IntercompanyAgreementDraftDto("IC-LOAN", "Operating loan", Lender, "Lender", Borrower, "Borrower",
                IntercompanyAgreementTypeDto.Loan, "USD", new(2026, 1, 1), Terms: new(FixedAnnualRate: 0.05m, ScheduleDescription: "Monthly"));
            var version1 = new IntercompanyAgreementRevisionDto(Agreement, 1, null, null, IntercompanyAgreementActionDto.Activate, terms,
                Guid.NewGuid(), "hash-1", ["legal-preparer"], "legal-submitter", "legal-reviewer", January, "Approved");
            var version2 = new IntercompanyAgreementRevisionDto(Agreement, 2, 1, 1, IntercompanyAgreementActionDto.Amend,
                terms with { Action = IntercompanyAgreementActionDto.Amend, EffectiveFrom = new(2026, 7, 1), Terms = terms.Terms! with { FixedAnnualRate = 0.055m } },
                Guid.NewGuid(), "hash-2", ["legal-preparer"], "legal-submitter", "legal-reviewer", January.AddMonths(5), "Rate amendment approved");
            var store = new InMemoryIntercompanyAccountingArrangementStore();
            var proposals = new List<IntercompanyAgreementProposalDto>();
            var agreements = Substitute.For<IIntercompanyAgreementService>();
            agreements.GetAsync(Context, Agreement, Arg.Any<DateOnly?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var asOf = call.ArgAt<DateOnly?>(2) ?? new DateOnly(2026, 11, 30);
                var applicable = asOf >= version2.Terms.EffectiveFrom ? version2 : version1;
                return new IntercompanyAgreementDetailDto(Agreement, 7, "IC-LOAN", "Operating loan", Lender, "Lender", Borrower, "Borrower",
                    IntercompanyAgreementTypeDto.Loan, "USD", asOf, IntercompanyAgreementStatusDto.Active, 2, applicable, proposals,
                    [version1, version2], [], new(false, false, false, false, false, true, true));
            });
            var legal = Substitute.For<IIntercompanyAccountingArrangementLegalAuthority>();
            foreach (var revision in new[] { version1, version2 })
            {
                var reference = new IntercompanyCanonicalAgreementReferenceDto(Agreement, revision.AgreementVersion, revision.PayloadHash);
                legal.GetRevisionAsync(Arg.Any<string>(), reference, Arg.Any<CancellationToken>()).Returns(revision);
            }
            var lease = Substitute.For<IIntercompanyAccountingArrangementLegalLease>();
            lease.ResolveExact(Arg.Any<IntercompanyCanonicalAgreementReferenceDto>())
                .Returns(call => call.Arg<IntercompanyCanonicalAgreementReferenceDto>().AgreementVersion == 2 ? version2 : version1);
            legal.AcquireLeaseAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<IntercompanyCanonicalAgreementReferenceDto>>(),
                Arg.Any<LegalEntityReadAuthorityProof?>(), Arg.Any<CancellationToken>()).Returns(lease);
            var profiles = new IntercompanyAccountingArrangementService(store, Substitute.For<IIntercompanyAccountingArrangementScopeAuthority>(), legal);
            var approved = new IntercompanyAccountingArrangementDto(Profile, Guid.NewGuid(), "LOAN-PRINCIPAL", IntercompanyAccountingTemplateKindDto.Loan,
                Agreement, 1, "hash-1", January, profileEnd, Guid.NewGuid(), 1, 3, IntercompanyAccountingArrangementStatusDto.Approved,
                [new(Lender, LenderBook, "a-recv", "a-pay"), new(Borrower, Guid.NewGuid(), "b-recv", "b-pay")],
                "mapping-preparer", January, "mapping-reviewer", January, "mapping-reviewer", January);
            var draft = approved with { Version = 1, Status = IntercompanyAccountingArrangementStatusDto.Draft, ApprovedBy = null, ApprovedAt = null };
            await store.AppendAsync(Tenant, 0, new(Guid.NewGuid(), new string('a', 64), IntercompanyAccountingArrangementActionDto.Create, "mapping-preparer", January, null, draft));
            await store.AppendAsync(Tenant, 1, new(Guid.NewGuid(), new string('b', 64), IntercompanyAccountingArrangementActionDto.Submit, "mapping-preparer", January, null,
                draft with { Version = 2, Status = IntercompanyAccountingArrangementStatusDto.Submitted }));
            await store.AppendAsync(Tenant, 2, new(Guid.NewGuid(), new string('c', 64), IntercompanyAccountingArrangementActionDto.Approve, "mapping-reviewer", January, null, approved));
            return new(new IntercompanyAmendmentService(store, agreements, profiles), store, proposals, version2);
        }
    }
}

/// <summary>The reviewed per-tenant default horizon: maker-checker, supersession and the explicit-request override.</summary>
public sealed class IntercompanyObligationHorizonServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "meridian-horizon-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task AChangeAppliesOnlyAfterAnotherOperatorApprovesIt_AndAnExplicitRequestStillWins()
    {
        var service = Service();
        Assert.Equal(30, await service.ResolveAsync("tenant-a", null));

        var proposed = await service.ProposeAsync("tenant-a", "company-a", "controller-a", new(Guid.NewGuid(), 60, "Quarterly renewal cycle"));
        Assert.Equal(30, await service.ResolveAsync("tenant-a", null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DecideAsync("tenant-a", "controller-a", proposed.SettingId,
            new(Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Approve, proposed.Version)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProposeAsync("tenant-a", "company-a", "controller-b", new(Guid.NewGuid(), 45, "Another")));

        var approved = await service.DecideAsync("tenant-a", "controller-b", proposed.SettingId,
            new(Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Approve, proposed.Version));

        Assert.Equal(IntercompanyObligationHorizonStatusDto.Active, approved.Status);
        Assert.Equal(60, await service.ResolveAsync("tenant-a", null));
        Assert.Equal(10, await service.ResolveAsync("tenant-a", 10));
        Assert.Equal(30, await service.ResolveAsync("tenant-b", null));
    }

    [Fact]
    public async Task ApprovingANewHorizon_SupersedesTheOldOne_AndARejectionNeedsAReason()
    {
        var service = Service();
        var first = await Approve(service, 60);
        var second = await service.ProposeAsync("tenant-a", "company-a", "controller-a", new(Guid.NewGuid(), 90, "Annual renewals"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.DecideAsync("tenant-a", "controller-b", second.SettingId,
            new(Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Reject, second.Version)));
        await service.DecideAsync("tenant-a", "controller-b", second.SettingId, new(Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Approve, second.Version));

        var view = await service.GetAsync("tenant-a");

        Assert.Equal((90, second.SettingId), (view.ExpiryHorizonDays, view.SettingId));
        Assert.Equal(IntercompanyObligationHorizonStatusDto.Superseded, view.Settings.Single(item => item.SettingId == first.SettingId).Status);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ProposeAsync("tenant-a", "company-a", "controller-a", new(Guid.NewGuid(), 3661, "Too long")));
    }

    [Fact]
    public async Task ARetriedProposal_ReturnsTheSettingItCreated()
    {
        var service = Service();
        var request = new ProposeIntercompanyObligationHorizonRequest(Guid.NewGuid(), 45, "Monthly close");

        var first = await service.ProposeAsync("tenant-a", "company-a", "controller-a", request);
        var retry = await service.ProposeAsync("tenant-a", "company-a", "controller-a", request);

        Assert.Equal((first.SettingId, first.Version), (retry.SettingId, retry.Version));
    }

    private async Task<IntercompanyObligationHorizonSettingDto> Approve(IntercompanyObligationHorizonService service, int days)
    {
        var proposed = await service.ProposeAsync("tenant-a", "company-a", "controller-a", new(Guid.NewGuid(), days, "Reviewed"));
        return await service.DecideAsync("tenant-a", "controller-b", proposed.SettingId, new(Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Approve, proposed.Version));
    }

    private IntercompanyObligationHorizonService Service()
        => new(new FileIntercompanyObligationHorizonStore(Path.Combine(_directory, "horizons.json"), new NoCallerTenant()));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private sealed class NoCallerTenant : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => null;
    }
}

/// <summary>The same horizon workflow against ledger migration 088, including its append-only triggers.</summary>
[Trait("Category", "Integration")]
public sealed class PostgresIntercompanyObligationHorizonStoreTests : IAsyncLifetime
{
    private Meridian.Tests.Storage.LedgerPostgresTestDatabase? _database;

    public async Task InitializeAsync()
    {
        if (new Meridian.Tests.Storage.LedgerDatabaseFactAttribute().Skip is null)
            _database = await Meridian.Tests.Storage.LedgerPostgresTestDatabase.CreateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [Meridian.Tests.Storage.LedgerDatabaseFact]
    public async Task ReviewedHorizonsAreRetainedAppendOnly_AndScopedToTheirTenant()
    {
        var service = new IntercompanyObligationHorizonService(new PostgresIntercompanyObligationHorizonStore(_database!.Options, new Caller("tenant-a")));
        var proposed = await service.ProposeAsync("tenant-a", "company-a", "controller-a", new(Guid.NewGuid(), 45, "Monthly close"));
        await service.DecideAsync("tenant-a", "controller-b", proposed.SettingId, new(Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Approve, proposed.Version));

        Assert.Equal(45, await service.ResolveAsync("tenant-a", null));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            new PostgresIntercompanyObligationHorizonStore(_database.Options, new Caller("tenant-b")).GetAsync("tenant-a", proposed.SettingId));
        await using var connection = new Npgsql.NpgsqlConnection(_database.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[] { "update {0}.intercompany_obligation_horizon_settings set expiry_horizon_days=1",
                     "delete from {0}.intercompany_obligation_horizon_settings", "truncate {0}.intercompany_obligation_horizon_settings" })
        {
            await using var command = new Npgsql.NpgsqlCommand(string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, $"\"{_database.Options.SchemaName}\""), connection);
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => command.ExecuteNonQueryAsync());
        }
    }

    private sealed class Caller(string tenant) : IFundScopeTenantAccessor
    {
        public string? ResolveCallerTenant() => tenant;
    }
}
