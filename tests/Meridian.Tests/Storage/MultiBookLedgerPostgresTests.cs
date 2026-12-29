using FluentAssertions;
using Meridian.Application.FundStructure;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Entities.FundStructure;
using Meridian.Ledger;
using Meridian.Storage.FundStructure;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Storage;

/// <summary>
/// Two books of one synthetic entity — a Primary book and a GAAP book — consuming the same
/// economic events through the real PostgreSQL journal store. Amounts and policies are synthetic
/// test treatments, not statements of any framework's requirements.
/// </summary>
[Trait("Category", "Integration")]
public sealed class MultiBookLedgerPostgresTests
{
    // Fixture C — a replay in one book has no second effect, and does not suppress the other book.
    [LedgerDatabaseFact]
    public async Task SameSourceEvent_ReplayIsIdempotentPerBookAndDoesNotSuppressTheOtherBook()
    {
        await using var fixture = await Fixture.CreateAsync();
        var purchase = Guid.NewGuid();
        var primaryWrite = fixture.Write(fixture.Primary, fixture.PrimaryPeriod, purchase, 100m);
        await fixture.Store.AppendAsync(primaryWrite);
        await fixture.Store.AppendAsync(primaryWrite);

        var gaapWrite = fixture.Write(fixture.Gaap, fixture.GaapPeriod, purchase, 100m);
        await fixture.Store.AppendAsync(gaapWrite);

        (await fixture.Store.GetByPeriodAsync(fixture.PrimaryPeriod.PeriodId)).Should().ContainSingle();
        (await fixture.Store.GetByPeriodAsync(fixture.GaapPeriod.PeriodId)).Should().ContainSingle()
            .Which.SourceEventId.Should().Be(purchase);

        var differentEconomics = fixture.Write(fixture.Primary, fixture.PrimaryPeriod, purchase, 120m);
        var collide = () => fixture.Store.AppendAsync(differentEconomics);
        await collide.Should().ThrowAsync<LedgerValidationException>("a second, different effect for the same event in one book is refused");
    }

    // Fixture D — closing Book A's period rejects new activity there without touching Book B.
    [LedgerDatabaseFact]
    public async Task ClosingOneBooksPeriod_DoesNotLockOrMutateTheOtherBook()
    {
        await using var fixture = await Fixture.CreateAsync();
        var gaapBefore = await fixture.Store.GetPeriodAsync(fixture.GaapPeriod.PeriodId);
        var now = DateTimeOffset.UtcNow;
        await fixture.Store.SavePeriodAsync(fixture.PrimaryPeriod with { Status = "SoftClosed", ClosedAt = now },
            fixture.PrimaryPeriod.Version,
            new(Guid.NewGuid(), fixture.PrimaryPeriod.PeriodId, "Open", "SoftClosed", "synthetic-controller", "Synthetic close evidence", now));

        var economicEvent = Guid.NewGuid();
        var blocked = () => fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, economicEvent, 50m));
        await blocked.Should().ThrowAsync<LedgerValidationException>();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, economicEvent, 50m));

        var gaapAfter = await fixture.Store.GetPeriodAsync(fixture.GaapPeriod.PeriodId);
        gaapAfter!.Status.Should().Be("Open");
        gaapAfter.ClosedAt.Should().BeNull();
        gaapAfter.Version.Should().Be(gaapBefore!.Version, "appending a journal does not version the period, and the other book's close never touches it");
        (await fixture.Store.GetPeriodAsync(fixture.PrimaryPeriod.PeriodId))!.Status.Should().Be("SoftClosed");
        (await fixture.Store.GetByPeriodAsync(fixture.PrimaryPeriod.PeriodId)).Should().BeEmpty();
    }

    // Fixtures B, E and F end to end, read back after a store restart.
    [LedgerDatabaseFact]
    public async Task Reconciliation_AfterRestartAndPolicyRevision_ExplainsTheTenAndKeepsVersionOneAttribution()
    {
        await using var fixture = await Fixture.CreateAsync();
        var purchase = Guid.NewGuid();
        var remeasurement = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, purchase, 100m));
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, purchase, 100m));
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, remeasurement, 10m, Fixture.UnrealizedGain));

        // An authorized synthetic policy revision applies to later postings only.
        var revised = await fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1));
        // A June posting stays under version 1; stamping it with version 2 is refused.
        var misattributed = () => fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 1m, policyVersion: "synthetic-v2"));
        await misattributed.Should().ThrowAsync<LedgerValidationException>().WithMessage("*synthetic-v1*in force on 2026-06-15*");

        var restarted = new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant());
        var service = new LedgerBasisReconciliationService(restarted, fixture.Tenancy);
        var asOf = new DateTimeOffset(2026, 6, 30, 23, 59, 59, TimeSpan.Zero);
        var first = await service.GetAsync("tenant-a", "company-a", fixture.Primary.LedgerBookId, revised.LedgerBookId, asOf);
        var second = await service.GetAsync("tenant-a", "company-a", fixture.Primary.LedgerBookId, revised.LedgerBookId, asOf);

        first.Status.Should().Be(LedgerBasisReconciliationStatusDto.Explained);
        var investments = first.Lines.Single(line => line.AccountName == Fixture.Investments.Name);
        investments.PrimaryBalance.Should().Be(100m);
        investments.ComparisonBalance.Should().Be(110m);
        investments.Difference.Should().Be(10m);
        investments.Attributions.Should().ContainSingle().Which.EventKey.Should().Be(remeasurement.ToString("D"));
        first.Comparison.AccountingPolicyVersion.Should().Be("synthetic-v2");
        first.Comparison.PostedPolicies.Should().ContainSingle().Which.AccountingPolicyVersion.Should().Be("synthetic-v1");
        first.EconomicEvents.Single(e => e.EventKey == purchase.ToString("D")).Postings.Should().HaveCount(2);
        second.ContentHash.Should().Be(first.ContentHash, "the same retained population reproduces the same result");
    }

    // A posted book's basis, currency and scope are frozen; the other book is untouched.
    [LedgerDatabaseFact]
    public async Task PostedBook_BasisCurrencyAndScopeAreFrozen_AndTheOtherBookIsUnaffected()
    {
        await using var fixture = await Fixture.CreateAsync();
        var purchase = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, purchase, 100m));
        var primaryBefore = await fixture.Store.GetLedgerBookAsync(fixture.Primary.LedgerBookId);

        var relabel = () => fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { AccountingBasis = AccountingBasisKindDto.Statutory });
        var recurrency = () => fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { BaseCurrency = "EUR" });
        var rescope = () => fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { FundStructureNodeId = Guid.NewGuid() });

        await relabel.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookIdentityRules.FrozenCode}*accounting basis*");
        await recurrency.Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*functional currency*");
        await rescope.Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*fund-structure node*");

        var gaapAfter = await fixture.Store.GetLedgerBookAsync(fixture.Gaap.LedgerBookId);
        gaapAfter.Should().Be(fixture.Gaap, "a refused save leaves the retained book unchanged");
        (await fixture.Store.GetLedgerBookAsync(fixture.Primary.LedgerBookId)).Should().Be(primaryBefore);
        (await fixture.Store.GetByPeriodAsync(fixture.GaapPeriod.PeriodId)).Should().ContainSingle()
            .Which.AccountingBasis.Should().Be(AccountingBasisKindDto.Gaap);
        var history = await fixture.Store.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId);
        history.Should().ContainSingle().Which.ChangeKind.Should().Be(LedgerBookIdentityChangeKind.Created);

        // A rename is presentation only: it is saved and adds no identity revision.
        var renamed = await fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { DisplayName = "Synthetic GAAP book (renamed)" });
        renamed.DisplayName.Should().Be("Synthetic GAAP book (renamed)");
        (await fixture.Store.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId)).Should().ContainSingle();
    }

    // Before its first posting a book's identity may still be corrected, and the correction is retained.
    [LedgerDatabaseFact]
    public async Task UnpostedBook_CanBeCorrectedOnce_ThenFreezesAtItsFirstPosting()
    {
        await using var fixture = await Fixture.CreateAsync();
        var corrected = await fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { AccountingBasis = AccountingBasisKindDto.Tax });
        corrected.AccountingBasis.Should().Be(AccountingBasisKindDto.Tax);

        await fixture.Store.AppendAsync(fixture.Write(corrected, fixture.GaapPeriod, Guid.NewGuid(), 25m));
        var revert = () => fixture.Store.SaveLedgerBookAsync(corrected with { AccountingBasis = AccountingBasisKindDto.Gaap });
        await revert.Should().ThrowAsync<LedgerBookValidationException>();

        var history = await fixture.Store.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId);
        history.Select(revision => (revision.RevisionNo, revision.ChangeKind, revision.AccountingBasis, revision.RetainedJournalCount))
            .Should().Equal(
                (1, LedgerBookIdentityChangeKind.Created, AccountingBasisKindDto.Gaap, 0L),
                (2, LedgerBookIdentityChangeKind.IdentityRevised, AccountingBasisKindDto.Tax, 0L));
    }

    // Fixture E — a policy revision is retained append-only and earlier postings keep version 1.
    [LedgerDatabaseFact]
    public async Task PolicyRevision_IsRetainedAppendOnly_AndEarlierPostingsStayAttributedToVersionOne()
    {
        await using var fixture = await Fixture.CreateAsync();
        var purchase = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, purchase, 100m));

        await fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1));

        var restarted = new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant());
        var history = await restarted.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId);
        history.Should().HaveCount(2);
        history[0].Should().Match<LedgerBookIdentityRevisionRecord>(r =>
            r.ChangeKind == LedgerBookIdentityChangeKind.Created && r.AccountingPolicyVersion == "synthetic-v1"
            && r.PriorAccountingPolicyVersion == null && r.RetainedJournalCount == 0);
        history[1].Should().Match<LedgerBookIdentityRevisionRecord>(r =>
            r.ChangeKind == LedgerBookIdentityChangeKind.PolicyRevised && r.AccountingPolicyVersion == "synthetic-v2"
            && r.PriorAccountingPolicyId == "synthetic-fair-value" && r.PriorAccountingPolicyVersion == "synthetic-v1"
            && r.RetainedJournalCount == 1 && r.AccountingBasis == AccountingBasisKindDto.Gaap
            && r.EffectiveFrom == new DateOnly(2026, 7, 1) && r.RevisedBy == "synthetic-controller"
            && r.Reason == "Synthetic methodology change");
        (await restarted.GetByPeriodAsync(fixture.GaapPeriod.PeriodId)).Should().ContainSingle()
            .Which.AccountingPolicyVersion.Should().Be("synthetic-v1", "a policy revision never restamps a retained posting");
        (await restarted.ListLedgerBookIdentityRevisionsAsync(fixture.Primary.LedgerBookId)).Should().ContainSingle()
            .Which.AccountingPolicyVersion.Should().Be("synthetic-v1", "revising one book's policy does not revise the other book");

        await using var connection = new Npgsql.NpgsqlConnection(fixture.Database.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
        {
            $"update \"{fixture.Database.Options.SchemaName}\".ledger_book_identity_revisions set accounting_policy_version = 'rewritten'",
            $"delete from \"{fixture.Database.Options.SchemaName}\".ledger_book_identity_revisions",
            $"truncate table \"{fixture.Database.Options.SchemaName}\".ledger_book_identity_revisions",
        })
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            var mutate = () => command.ExecuteNonQueryAsync();
            await mutate.Should().ThrowAsync<Npgsql.PostgresException>().WithMessage("*immutable*");
        }
    }

    // Missing basis or policy is refused at the store, never defaulted.
    [LedgerDatabaseFact]
    public async Task BookWithoutASupportedBasisOrPolicy_IsRefused_AndNothingIsRetained()
    {
        await using var fixture = await Fixture.CreateAsync();
        var id = Guid.NewGuid();
        var unsupported = () => fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { LedgerBookId = id, AccountingBasis = (AccountingBasisKindDto)42 });
        var noPolicy = () => fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { LedgerBookId = id, AccountingPolicyId = "" });

        await unsupported.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookIdentityRules.IncompleteCode}*");
        await noPolicy.Should().ThrowAsync<LedgerBookValidationException>();
        (await fixture.Store.GetLedgerBookAsync(id)).Should().BeNull();
        (await fixture.Store.ListLedgerBookIdentityRevisionsAsync(id)).Should().BeEmpty();
    }

    [LedgerDatabaseFact]
    public async Task Reconciliation_ForAnotherTenant_IsRefused()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new LedgerBasisReconciliationService(fixture.Store, fixture.Tenancy);

        var act = () => service.GetAsync("tenant-b", "company-b", fixture.Primary.LedgerBookId, fixture.Gaap.LedgerBookId, DateTimeOffset.UtcNow);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [LedgerDatabaseFact]
    public async Task Reconciliation_WithAnUnknownBook_IsNotFound()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new LedgerBasisReconciliationService(fixture.Store, fixture.Tenancy);

        var act = () => service.GetAsync("tenant-a", "company-a", fixture.Primary.LedgerBookId, Guid.NewGuid(), DateTimeOffset.UtcNow);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    // Partial posting failure — the set commits in the Primary book, the GAAP posting is refused by
    // the GAAP book's closed period, and coverage keeps the gap visible after a store restart.
    [LedgerDatabaseFact]
    public async Task Coverage_PartiallyCommittedSet_IsIncompleteAfterRestart_AndKeepsVersionOneAttribution()
    {
        await using var fixture = await Fixture.CreateAsync();
        var both = Guid.NewGuid();
        var primaryOnly = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, both, 100m));
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, both, 100m));

        var now = DateTimeOffset.UtcNow;
        await fixture.Store.SavePeriodAsync(fixture.GaapPeriod with { Status = "SoftClosed", ClosedAt = now },
            fixture.GaapPeriod.Version,
            new(Guid.NewGuid(), fixture.GaapPeriod.PeriodId, "Open", "SoftClosed", "synthetic-controller", "Synthetic close evidence", now));
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, primaryOnly, 40m));
        var refused = () => fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, primaryOnly, 40m));
        await refused.Should().ThrowAsync<LedgerValidationException>();

        // A later, authorized synthetic policy revision does not re-attribute the retained Primary postings.
        await fixture.Revise(fixture.Primary, "synthetic-v2", new DateOnly(2026, 7, 1));

        var restarted = new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant());
        var service = new LedgerEconomicEventCoverageService(restarted, fixture.Tenancy);
        var asOf = new DateTimeOffset(2026, 6, 30, 23, 59, 59, TimeSpan.Zero);
        Guid[] required = [fixture.Primary.LedgerBookId, fixture.Gaap.LedgerBookId];
        var first = await service.GetAsync("tenant-a", "company-a", "multibook-fixture", fixture.EntityId, asOf, required);
        var second = await service.GetAsync("tenant-a", "company-a", "multibook-fixture", fixture.EntityId, asOf, required);

        first.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        first.Books.Should().HaveCount(2);
        var gap = first.Events.Single(e => e.EventKey == primaryOnly.ToString("D"));
        gap.MissingRequiredBookIds.Should().Equal(fixture.Gaap.LedgerBookId);
        gap.Postings.Should().ContainSingle().Which.AccountingPolicyVersion.Should().Be("synthetic-v1");
        first.Events.Single(e => e.EventKey == both.ToString("D")).Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        first.Books.Single(b => b.LedgerBookId == fixture.Primary.LedgerBookId).AccountingPolicyVersion.Should().Be("synthetic-v2");
        (await restarted.GetPeriodAsync(fixture.PrimaryPeriod.PeriodId))!.Status.Should().Be("Open", "closing the GAAP period left the Primary book open");
        second.ContentHash.Should().Be(first.ContentHash, "the same retained population reproduces the same result");
    }

    // Fixture E, effective-dated: after a v1 -> v2 revision effective 1 July, a late June posting stays
    // under v1 and a July posting is under v2, in this book only, and the rule survives a restart.
    [LedgerDatabaseFact]
    public async Task GovernedRevision_PostingsResolveToTheVersionInForceOnTheirDate_AfterRestart()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 100m));
        var july = await fixture.Store.SavePeriodAsync(new(Guid.NewGuid(), fixture.Gaap.LedgerBookId, 2026, 7, "July",
            new(2026, 7, 1), new(2026, 7, 31), "Open", DateTimeOffset.UtcNow, null, 0), 0);
        var revised = await fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1));
        revised.AccountingPolicyVersion.Should().Be("synthetic-v2");

        var store = fixture.Store;
        var restarted = new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant());
        var lateJune = new DateTimeOffset(2026, 6, 28, 0, 0, 0, TimeSpan.Zero);
        var midJuly = new DateTimeOffset(2026, 7, 15, 0, 0, 0, TimeSpan.Zero);
        await store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 5m, at: lateJune));
        await store.AppendAsync(fixture.Write(fixture.Gaap, july, Guid.NewGuid(), 7m, policyVersion: "synthetic-v2", at: midJuly));
        var juneUnderV2 = () => store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 1m, policyVersion: "synthetic-v2", at: lateJune));
        var julyUnderV1 = () => store.AppendAsync(fixture.Write(fixture.Gaap, july, Guid.NewGuid(), 1m, at: midJuly));
        await juneUnderV2.Should().ThrowAsync<LedgerValidationException>().WithMessage("*synthetic-v1*in force on 2026-06-28*");
        await julyUnderV1.Should().ThrowAsync<LedgerValidationException>().WithMessage("*synthetic-v2*in force on 2026-07-15*");

        var gaapJournals = (await restarted.GetByPeriodAsync(fixture.GaapPeriod.PeriodId))
            .Concat(await restarted.GetByPeriodAsync(july.PeriodId)).ToArray();
        (await restarted.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId)).Last()
            .EffectiveFrom.Should().Be(new DateOnly(2026, 7, 1));
        gaapJournals.Select(j => (DateOnly.FromDateTime(j.Entry.Timestamp.UtcDateTime), j.AccountingPolicyVersion))
            .Should().BeEquivalentTo(new[]
            {
                (new DateOnly(2026, 6, 15), "synthetic-v1"),
                (new DateOnly(2026, 6, 28), "synthetic-v1"),
                (new DateOnly(2026, 7, 15), "synthetic-v2")
            });
        // The Primary book has no governed revision and keeps accepting its current version.
        await store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, Guid.NewGuid(), 3m, at: lateJune));
    }

    // A plain save that changes the policy together with a frozen field must not bypass governed history.
    [LedgerDatabaseFact]
    public async Task PlainSave_ChangingPolicyAndCurrencyOnABookWithGovernedHistory_IsRefused()
    {
        await using var fixture = await Fixture.CreateAsync();
        var unposted = await fixture.Store.SaveLedgerBookAsync(fixture.Gaap with
        {
            LedgerBookId = Guid.NewGuid(),
            FundStructureNodeId = Guid.NewGuid(),
            DisplayName = "Synthetic unposted book"
        });
        await fixture.Revise(unposted, "synthetic-v2", new DateOnly(2026, 7, 1));
        var current = (await fixture.Store.GetLedgerBookAsync(unposted.LedgerBookId))!;

        var both = () => fixture.Store.SaveLedgerBookAsync(current with { AccountingPolicyVersion = "synthetic-v3", BaseCurrency = "EUR" });

        await both.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.GovernedCode}*");
        (await fixture.Store.GetLedgerBookAsync(unposted.LedgerBookId))!.AccountingPolicyVersion.Should().Be("synthetic-v2");
    }

    // Producers (posting candidates, asset spine) load the book as of the posting date, and periods report
    // the policy in force at their start, so a late June posting after a 1 July revision sees v1.
    [LedgerDatabaseFact]
    public async Task BookAsOfDate_AndPeriods_ReportThePolicyInForce_AfterARevision()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 100m));
        await fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1));
        var service = new PostgresLedgerBookService(new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant()));

        (await service.GetBookAsync(fixture.Gaap.LedgerBookId))!.AccountingPolicyVersion.Should().Be("synthetic-v2");
        (await service.GetBookAsOfAsync(fixture.Gaap.LedgerBookId, new DateOnly(2026, 6, 28)))!.AccountingPolicyVersion.Should().Be("synthetic-v1");
        (await service.GetBookAsOfAsync(fixture.Gaap.LedgerBookId, new DateOnly(2026, 7, 15)))!.AccountingPolicyVersion.Should().Be("synthetic-v2");
        var periods = await service.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: fixture.Gaap.LedgerBookId));
        periods.Single(p => p.PeriodNo == 6).AccountingPolicyVersion.Should().Be("synthetic-v1");
        periods.Single(p => p.PeriodNo == 7).AccountingPolicyVersion.Should().Be("synthetic-v2");
        // The Primary book has no governed revision and is unchanged on any date.
        (await service.GetBookAsOfAsync(fixture.Primary.LedgerBookId, new DateOnly(2020, 1, 1)))!.AccountingPolicyVersion.Should().Be("synthetic-v1");
    }

    // A period is governed by one policy version: a revision cannot land inside an overlapping longer
    // period, and a period cannot later be created across a revision date.
    [LedgerDatabaseFact]
    public async Task RevisionAndPeriods_CannotStraddleEachOther()
    {
        await using var fixture = await Fixture.CreateAsync();
        static LedgerAccountingPeriod Period(Guid book, int no, string label, DateOnly start, DateOnly end)
            => new(Guid.NewGuid(), book, 2026, no, label, start, end, "Open", DateTimeOffset.UtcNow, null, 0);
        await fixture.Store.SavePeriodAsync(Period(fixture.Gaap.LedgerBookId, 13, "Q3", new(2026, 7, 1), new(2026, 9, 30)), 0);
        await fixture.Store.SavePeriodAsync(Period(fixture.Gaap.LedgerBookId, 8, "August", new(2026, 8, 1), new(2026, 8, 31)), 0);

        var insideQ3 = () => fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 8, 1));
        await insideQ3.Should().ThrowAsync<LedgerBookValidationException>()
            .WithMessage($"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}*2026-07-01 to 2026-09-30*");

        await fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1));
        var acrossRevision = () => fixture.Store.SavePeriodAsync(
            Period(fixture.Gaap.LedgerBookId, 14, "June-July", new(2026, 6, 15), new(2026, 7, 15)), 0);
        await acrossRevision.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage($"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}*2026-07-01*");
        await fixture.Store.SavePeriodAsync(Period(fixture.Gaap.LedgerBookId, 15, "Q4", new(2026, 10, 1), new(2026, 12, 31)), 0);
    }

    [LedgerDatabaseFact]
    public async Task GovernedRevision_IsRefused_WhenBackdatedStaleIncompleteOrUngoverned_AndNothingIsRetained()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 100m));
        var before = await fixture.Store.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId);

        // 1 June starts the open June period, but the book already holds a posting dated 15 June.
        var onAPostedDate = () => fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 6, 1));
        var stale = () => fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1), expectedVersion: "synthetic-v0");
        var noReason = () => fixture.Store.ReviseLedgerBookPolicyAsync(new LedgerBookPolicyRevisionRequest(fixture.Gaap.LedgerBookId,
            fixture.Gaap.AccountingPolicyId, "synthetic-v1", fixture.Gaap.AccountingPolicyId, "synthetic-v2", new DateOnly(2026, 7, 1),
            "synthetic-controller", " "));
        var plainSave = () => fixture.Store.SaveLedgerBookAsync(fixture.Gaap with { AccountingPolicyVersion = "synthetic-v2", UpdatedAt = DateTimeOffset.UtcNow });
        var future = () => fixture.Revise(fixture.Gaap, "synthetic-v2", DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1));
        await onAPostedDate.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.BackdatedCode}*2026-06-15*");
        await stale.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.StaleCode}*");
        await noReason.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.RequestInvalidCode}*reason*");
        await plainSave.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.GovernedCode}*");
        await future.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.FutureDatedCode}*");

        var now = DateTimeOffset.UtcNow;
        await fixture.Store.SavePeriodAsync(fixture.GaapPeriod with { Status = "SoftClosed", ClosedAt = now }, fixture.GaapPeriod.Version,
            new(Guid.NewGuid(), fixture.GaapPeriod.PeriodId, "Open", "SoftClosed", "synthetic-controller", "Synthetic close evidence", now));
        // Once June is closed, 1 June is no longer the start of an open period, and mid-month never was.
        var insideClosed = () => fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 6, 1));
        var midPeriod = () => fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 15));
        await insideClosed.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}*");
        await midPeriod.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.NotPeriodStartCode}*");

        (await fixture.Store.GetLedgerBookAsync(fixture.Gaap.LedgerBookId))!.AccountingPolicyVersion.Should().Be("synthetic-v1");
        (await fixture.Store.ListLedgerBookIdentityRevisionsAsync(fixture.Gaap.LedgerBookId)).Should().HaveCount(before.Count);
        (await fixture.Revise(fixture.Gaap, "synthetic-v2", new DateOnly(2026, 7, 1))).AccountingPolicyVersion.Should().Be("synthetic-v2");
        var earlierThanLast = () => fixture.Revise(fixture.Gaap, "synthetic-v3", new DateOnly(2026, 7, 1), expectedVersion: "synthetic-v2");
        await earlierThanLast.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerBookPolicyRevisionRules.BackdatedCode}*");
    }

    // A book's own posting that it fully reversed, with no other book posting the event, is a
    // cancellation and must not block that book's close.
    [LedgerDatabaseFact]
    public async Task Close_IsNotBlockedByABooksOwnFullyReversedEvent()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Declare(fixture.Primary, "synthetic.purchase");
        await fixture.Declare(fixture.Gaap, "synthetic.purchase");
        var original = fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 50m, type: "synthetic.purchase");
        await fixture.Store.AppendAsync(original);
        var reversalEntry = LedgerJournalReversal.Reverse(original.Entry, Guid.NewGuid(),
            original.Entry.Timestamp.AddDays(1), "synthetic cancellation");
        await fixture.Store.AppendAsync(new LedgerJournalEntryWrite(reversalEntry, fixture.Gaap.LedgerBookId, fixture.GaapPeriod.PeriodId,
            AccountingBasis: fixture.Gaap.AccountingBasis, AccountingPolicyId: fixture.Gaap.AccountingPolicyId,
            AccountingPolicyVersion: "synthetic-v1", SourceEventId: Guid.NewGuid(),
            SourceJournalEntryId: original.Entry.JournalEntryId, PostingKind: LedgerPostingKindDto.Adjustment,
            LedgerBookId: fixture.Gaap.LedgerBookId));
        var service = new PostgresLedgerBookService(fixture.Store);

        var closed = await service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId,
            new CloseLedgerPeriodRequest(LedgerPeriodCloseKindDto.SoftClose, "synthetic-controller"));

        closed.Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed);
    }

    // Declared requirements gate close: the GAAP book cannot close June while missing a purchase its
    // own declaration requires and the Primary book posted; the Primary book closes independently.
    [LedgerDatabaseFact]
    public async Task Close_IsRefusedForTheBookMissingADeclaredEvent_AndAllowedOnceItPosts()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Declare(fixture.Primary, "synthetic.purchase");
        await fixture.Declare(fixture.Gaap, "synthetic.purchase");
        var purchase = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, purchase, 100m, type: "synthetic.purchase"));
        var service = new PostgresLedgerBookService(fixture.Store);
        var close = new CloseLedgerPeriodRequest(LedgerPeriodCloseKindDto.SoftClose, "synthetic-controller");

        var gaapClose = () => service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId, close);
        await gaapClose.Should().ThrowAsync<LedgerBookValidationException>()
            .WithMessage($"{LedgerPeriodRequiredEventGate.MissingCode}*synthetic.purchase*{purchase:D}*");
        (await fixture.Store.GetPeriodAsync(fixture.GaapPeriod.PeriodId))!.Status.Should().Be("Open");

        var coverage = await new LedgerEconomicEventCoverageService(fixture.Store, fixture.Tenancy).GetAsync("tenant-a", "company-a",
            "multibook-fixture", fixture.EntityId, new DateTimeOffset(2026, 6, 30, 23, 59, 59, TimeSpan.Zero),
            requirementSource: LedgerEconomicEventRequirementSourceDto.Policy);
        coverage.Events.Single().MissingRequiredBookIds.Should().Equal(fixture.Gaap.LedgerBookId);

        (await service.ClosePeriodAsync(fixture.PrimaryPeriod.PeriodId, close)).Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed,
            "the Primary book is not missing anything; the GAAP book's gap is the GAAP book's close question");

        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, purchase, 110m, type: "synthetic.purchase"));
        (await service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId, close)).Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed);
    }

    // The governed workbench retains a reversal as an adjustment with a predecessor link and inverse
    // lines, never a reversal tag. A book that reversed a required event that way must not close.
    [LedgerDatabaseFact]
    public async Task Close_IsRefusedWhenARequiredEventWasReversedByAGovernedCorrection_AndReconciliationNamesIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Declare(fixture.Primary, "synthetic.purchase");
        await fixture.Declare(fixture.Gaap, "synthetic.purchase");
        var purchase = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, purchase, 100m, type: "synthetic.purchase"));
        var original = fixture.Write(fixture.Gaap, fixture.GaapPeriod, purchase, 110m, type: "synthetic.purchase");
        await fixture.Store.AppendAsync(original);
        var tagged = LedgerJournalReversal.Reverse(original.Entry, Guid.NewGuid(), original.Entry.Timestamp.AddDays(1));
        var governed = new JournalEntry(tagged.JournalEntryId, tagged.Timestamp, "Synthetic governed correction", tagged.Lines.Select(line =>
                new LedgerEntry(line.EntryId, line.JournalEntryId, line.Timestamp, line.Account, line.Debit, line.Credit,
                    "Synthetic governed correction", line.Dimensions)).ToArray(),
            new JournalEntryMetadata { EffectiveDate = DateOnly.FromDateTime(tagged.Timestamp.UtcDateTime), IdempotencyKey = $"correction:{tagged.JournalEntryId:D}" });
        await fixture.Store.AppendAsync(new LedgerJournalEntryWrite(governed, fixture.Gaap.LedgerBookId, fixture.GaapPeriod.PeriodId,
            AccountingBasis: fixture.Gaap.AccountingBasis, AccountingPolicyId: fixture.Gaap.AccountingPolicyId,
            AccountingPolicyVersion: "synthetic-v1", SourceEventId: governed.JournalEntryId,
            SourceJournalEntryId: original.Entry.JournalEntryId, PostingKind: LedgerPostingKindDto.Adjustment,
            LedgerBookId: fixture.Gaap.LedgerBookId));

        var restarted = new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant());
        var reconciled = await new LedgerBasisReconciliationService(restarted, fixture.Tenancy).GetAsync("tenant-a", "company-a",
            fixture.Primary.LedgerBookId, fixture.Gaap.LedgerBookId, new DateTimeOffset(2026, 6, 30, 23, 59, 59, TimeSpan.Zero));
        var investments = reconciled.Lines.Single(line => line.AccountName == Fixture.Investments.Name);
        (investments.PrimaryBalance, investments.ComparisonBalance, investments.Difference).Should().Be((100m, 0m, -100m));
        investments.Attributions.Should().ContainSingle().Which.Kind.Should().Be(LedgerBasisDifferenceKindDto.AwaitingPosting);
        reconciled.EventsAwaitingPosting.Should().Be(1);

        var service = new PostgresLedgerBookService(fixture.Store);
        var close = new CloseLedgerPeriodRequest(LedgerPeriodCloseKindDto.SoftClose, "synthetic-controller");
        var gaapClose = () => service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId, close);
        await gaapClose.Should().ThrowAsync<LedgerBookValidationException>()
            .WithMessage($"{LedgerPeriodRequiredEventGate.MissingCode}*{purchase:D}*");
        (await service.ClosePeriodAsync(fixture.PrimaryPeriod.PeriodId, close)).Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed);
    }

    // One journal is taken back once at a time. A replay is harmless, a second reversal or a rebook is refused,
    // and reversing the reversal makes the original correctable again.
    [LedgerDatabaseFact]
    public async Task SecondReversalOfAJournal_IsRefused_UntilTheFirstIsItselfReversed()
    {
        await using var fixture = await Fixture.CreateAsync();
        var original = fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 100m);
        await fixture.Store.AppendAsync(original);
        var first = fixture.Correct(original.Entry);
        await fixture.Store.AppendAsync(first);
        await fixture.Store.AppendAsync(first);

        var again = () => fixture.Store.AppendAsync(fixture.Correct(original.Entry));
        await again.Should().ThrowAsync<LedgerValidationException>()
            .WithMessage($"ledger-journal.already-reversed*{original.Entry.JournalEntryId:D}*{first.Entry.JournalEntryId:D}*");
        var rebook = () => fixture.Store.AppendAsync(fixture.Correct(original.Entry, replacement: 105m));
        await rebook.Should().ThrowAsync<LedgerValidationException>().WithMessage("ledger-journal.already-reversed*");
        (await fixture.Store.GetByPeriodAsync(fixture.GaapPeriod.PeriodId)).Should().HaveCount(2, "a refused correction retains nothing");

        await fixture.Store.AppendAsync(fixture.Correct(first.Entry));
        await fixture.Store.AppendAsync(fixture.Correct(original.Entry));
    }

    // A rebook already contains the full inverse (100 back, 105 posted). Reversing the original as well would
    // leave 5 - 100 = -95 in the book; the rebook is what must be corrected.
    [LedgerDatabaseFact]
    public async Task ReversalOfARebookedJournal_IsRefused_AndTheRebookCanBeCorrected()
    {
        await using var fixture = await Fixture.CreateAsync();
        var original = fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 100m);
        await fixture.Store.AppendAsync(original);
        var rebook = fixture.Correct(original.Entry, replacement: 105m);
        await fixture.Store.AppendAsync(rebook);

        var reverseOriginal = () => fixture.Store.AppendAsync(fixture.Correct(original.Entry));
        await reverseOriginal.Should().ThrowAsync<LedgerValidationException>().WithMessage($"ledger-journal.already-reversed*{rebook.Entry.JournalEntryId:D}*");

        await fixture.Store.AppendAsync(fixture.Correct(rebook.Entry));
        await fixture.Store.AppendAsync(fixture.Correct(original.Entry));
        var net = (await fixture.Store.GetByPeriodAsync(fixture.GaapPeriod.PeriodId)).SelectMany(record => record.Entry.Lines)
            .Where(line => line.Account == Fixture.Investments).Sum(line => line.Debit - line.Credit);
        net.Should().Be(0m);
    }

    [LedgerDatabaseFact]
    public async Task ConcurrentReversalsOfAJournal_CommitExactlyOnce()
    {
        await using var fixture = await Fixture.CreateAsync();
        var original = fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 100m);
        await fixture.Store.AppendAsync(original);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            try
            { await fixture.Store.AppendAsync(fixture.Correct(original.Entry)); return true; }
            catch (LedgerValidationException) { return false; }
            // A loser that began before the winner committed fails serialization; its retry meets the refusal.
            catch (Npgsql.PostgresException exception) when (exception.SqlState == Npgsql.PostgresErrorCodes.SerializationFailure) { return false; }
        })));

        attempts.Count(static committed => committed).Should().Be(1);
        (await fixture.Store.GetByPeriodAsync(fixture.GaapPeriod.PeriodId)).Should().HaveCount(2);
    }

    // While a close holds the entity's postings, an append to any of its books is refused (not queued),
    // so nothing the required-event check read can change before the period transition commits.
    [LedgerDatabaseFact]
    public async Task EntityPostingHold_RefusesAppendsToTheEntitysBooks_UntilReleased()
    {
        await using var fixture = await Fixture.CreateAsync();
        var posting = fixture.Write(fixture.Gaap, fixture.GaapPeriod, Guid.NewGuid(), 25m, type: "synthetic.purchase");

        var hold = await fixture.Store.HoldEntityPostingsAsync(fixture.Gaap.FundProfileId, fixture.Gaap.FundStructureNodeId);
        var duringHold = () => fixture.Store.AppendAsync(posting);
        await duringHold.Should().ThrowAsync<LedgerValidationException>().WithMessage($"{LedgerEntityPostingHold.CloseInProgressCode}*");
        (await fixture.Store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: fixture.Gaap.LedgerBookId))).Should().BeEmpty();

        await hold.DisposeAsync();
        await fixture.Store.AppendAsync(posting);
        (await fixture.Store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: fixture.Gaap.LedgerBookId))).Should().ContainSingle();
    }

    // The hold must not take a slot from the journal pool the close's own reads and save use, so a close
    // of a declared book completes even with a single-connection pool.
    [LedgerDatabaseFact]
    public async Task Close_OfADeclaredBook_CompletesWithASingleConnectionPool()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Declare(fixture.Gaap, "synthetic.purchase");
        var singleSlot = new LedgerJournalStoreOptions
        {
            ConnectionString = new Npgsql.NpgsqlConnectionStringBuilder(fixture.Database.Options.ConnectionString)
            {
                MaxPoolSize = 1,
                ApplicationName = $"single-slot-{Guid.NewGuid():N}",
                Timeout = 5
            }.ConnectionString,
            SchemaName = fixture.Database.Options.SchemaName
        };
        var service = new PostgresLedgerBookService(new PostgresLedgerJournalStore(singleSlot, new FixtureTenant()));

        var closed = await service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId,
                new CloseLedgerPeriodRequest(LedgerPeriodCloseKindDto.SoftClose, "synthetic-controller"))
            .WaitAsync(TimeSpan.FromSeconds(60));

        closed.Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed);
    }

    // A close of a book with declared requirements waits for an append of the entity already in flight,
    // so its required-event check reads after that append commits instead of racing it.
    [LedgerDatabaseFact]
    public async Task Close_OfADeclaredBook_WaitsForAnInFlightAppendOfTheEntity()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Declare(fixture.Gaap, "synthetic.purchase");
        var service = new PostgresLedgerBookService(fixture.Store);
        await using var inFlight = new Npgsql.NpgsqlConnection(fixture.Database.Options.ConnectionString);
        await inFlight.OpenAsync();
        await using var transaction = await inFlight.BeginTransactionAsync();
        await using (var shared = new Npgsql.NpgsqlCommand("select pg_advisory_xact_lock_shared(hashtextextended(@key, 0))", inFlight, transaction))
        {
            shared.Parameters.AddWithValue("key", $"ledger-entity-posting:multibook-fixture:{fixture.EntityId:D}");
            await shared.ExecuteNonQueryAsync();
        }

        var close = service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId,
            new CloseLedgerPeriodRequest(LedgerPeriodCloseKindDto.SoftClose, "synthetic-controller"));
        var waited = await Task.WhenAny(close, Task.Delay(TimeSpan.FromMilliseconds(500))) != close;
        waited.Should().BeTrue("the close must not check postings while an append of the entity is in flight");
        (await fixture.Store.GetPeriodAsync(fixture.GaapPeriod.PeriodId))!.Status.Should().Be("Open");

        await transaction.CommitAsync();
        (await close.WaitAsync(TimeSpan.FromSeconds(30))).Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed);
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, Guid.NewGuid(), 5m, type: "synthetic.purchase"));
    }

    [LedgerDatabaseFact]
    public async Task Declarations_AreImmutablePerPolicyVersion_AndAnEntityWithoutThemClosesAsBefore()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new PostgresLedgerBookService(fixture.Store);
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, Guid.NewGuid(), 10m, type: "synthetic.purchase"));
        (await service.ClosePeriodAsync(fixture.GaapPeriod.PeriodId, new(LedgerPeriodCloseKindDto.SoftClose, "synthetic-controller")))
            .Period.Status.Should().Be(LedgerPeriodStatusDto.SoftClosed, "no book has declared anything, so nothing is required");

        var first = await fixture.Declare(fixture.Primary, "synthetic.purchase", "synthetic.fee");
        var replay = await fixture.Declare(fixture.Primary, "synthetic.fee", "synthetic.purchase");
        var different = () => fixture.Declare(fixture.Primary, "synthetic.purchase");
        var unknownPolicy = () => fixture.Store.DeclareEventRecognitionAsync(new LedgerBookEventRecognitionDeclarationRequest(
            fixture.Primary.LedgerBookId, "synthetic-cost", "synthetic-v9", ["synthetic.purchase"], "synthetic-controller", "Synthetic declaration"));

        replay.SourceEventTypes.Should().Equal(first.SourceEventTypes);
        await different.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{LedgerEventRecognitionRequirements.DeclarationConflictCode}*");
        await unknownPolicy.Should().ThrowAsync<LedgerBookValidationException>().WithMessage("*never been a policy*");
        var restarted = new PostgresLedgerJournalStore(fixture.Database.Options, new FixtureTenant());
        (await restarted.ListEventRecognitionDeclarationsAsync(fixture.Primary.LedgerBookId)).Should().ContainSingle()
            .Which.SourceEventTypes.Should().Equal("synthetic.fee", "synthetic.purchase");

        await using var connection = new Npgsql.NpgsqlConnection(fixture.Database.Options.ConnectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
        {
            $"update \"{fixture.Database.Options.SchemaName}\".ledger_book_event_recognition_declarations set reason = 'rewritten'",
            $"delete from \"{fixture.Database.Options.SchemaName}\".ledger_book_event_recognition_declarations",
            $"truncate table \"{fixture.Database.Options.SchemaName}\".ledger_book_event_recognition_declarations",
        })
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            var mutate = () => command.ExecuteNonQueryAsync();
            await mutate.Should().ThrowAsync<Npgsql.PostgresException>().WithMessage("*immutable*");
        }
    }

    // Read-only duplicate audit: one source event posted under two aggregates in one book is reported;
    // the same event posted once per book is not.
    [LedgerDatabaseFact]
    public async Task SourceEventDuplicateAudit_ReportsCrossAggregateDuplicatesInABook_NotOnePostingPerBook()
    {
        await using var fixture = await Fixture.CreateAsync();
        var shared = Guid.NewGuid();
        var duplicated = Guid.NewGuid();
        var loanAggregate = Guid.NewGuid();
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, shared, 100m));
        await fixture.Store.AppendAsync(fixture.Write(fixture.Gaap, fixture.GaapPeriod, shared, 100m));
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, duplicated, 10m));
        // A second posting of the same event under another aggregate, as a loan-scoped path would make.
        await fixture.Store.AppendAsync(fixture.Write(fixture.Primary, fixture.PrimaryPeriod, duplicated, 10m, idempotencySuffix: "loan")
            with
        { AggregateId = loanAggregate });

        var primary = await fixture.Store.ListBookSourceEventDuplicatesAsync(fixture.Primary.LedgerBookId);
        var gaap = await fixture.Store.ListBookSourceEventDuplicatesAsync(fixture.Gaap.LedgerBookId);

        var group = primary.Should().ContainSingle("the shared event appears once in each book").Subject;
        group.SourceEventId.Should().Be(duplicated);
        group.Kind.Should().Be(LedgerSourceEventDuplicateKind.MultipleOriginatingAcrossAggregates);
        group.AggregateIds.Should().BeEquivalentTo([fixture.Primary.LedgerBookId, loanAggregate]);
        group.JournalEntryIds.Should().HaveCount(2);
        gaap.Should().BeEmpty();
    }

    [LedgerDatabaseFact]
    public async Task Coverage_ForAnotherTenant_IsRefused_AndARequiredBookOfAnotherEntityIsRejected()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = new LedgerEconomicEventCoverageService(fixture.Store, fixture.Tenancy);
        var otherEntityBook = await fixture.Store.SaveLedgerBookAsync(new(Guid.NewGuid(), "multibook-fixture", Guid.NewGuid(),
            FundStructureNodeKindDto.Entity, "Synthetic other-entity book", "USD", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            AccountingBasis: AccountingBasisKindDto.Primary, AccountingPolicyId: "synthetic-cost", AccountingPolicyVersion: "synthetic-v1"));

        var otherTenant = () => service.GetAsync("tenant-b", "company-b", "multibook-fixture", fixture.EntityId, DateTimeOffset.UtcNow);
        var crossEntity = () => service.GetAsync("tenant-a", "company-a", "multibook-fixture", fixture.EntityId, DateTimeOffset.UtcNow,
            [fixture.Primary.LedgerBookId, otherEntityBook.LedgerBookId]);
        var noBooks = () => service.GetAsync("tenant-a", "company-a", "multibook-fixture", Guid.NewGuid(), DateTimeOffset.UtcNow);

        await otherTenant.Should().ThrowAsync<UnauthorizedAccessException>();
        await crossEntity.Should().ThrowAsync<ArgumentException>().WithMessage("*not books of this reporting entity*");
        await noBooks.Should().ThrowAsync<KeyNotFoundException>();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly DateTimeOffset Effective = new(2026, 6, 15, 0, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset Formed = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public static readonly LedgerAccount Investments = new("Assets:Investments", LedgerAccountType.Asset);
        public static readonly LedgerAccount Cash = new("Assets:Cash", LedgerAccountType.Asset);
        public static readonly LedgerAccount UnrealizedGain = new("Revenue:UnrealizedGain", LedgerAccountType.Revenue);

        public required LedgerPostgresTestDatabase Database { get; init; }
        public required PostgresLedgerJournalStore Store { get; init; }
        public required IFundProfileTenancyRegistry Tenancy { get; init; }
        public required LedgerBookRecord Primary { get; init; }
        public required LedgerBookRecord Gaap { get; init; }
        public required LedgerAccountingPeriod PrimaryPeriod { get; init; }
        public required LedgerAccountingPeriod GaapPeriod { get; init; }
        public required Guid EntityId { get; init; }

        public static async Task<Fixture> CreateAsync()
        {
            var database = await LedgerPostgresTestDatabase.CreateAsync();
            try
            {
                var entityId = Guid.NewGuid();
                var history = new InMemoryEntityLifecycleStore();
                var initial = EntityLifecyclePolicy.Seal(new EntityLifecycleRevisionDto("tenant-a", entityId, 1,
                    DateTimeOffset.UtcNow, "synthetic-owner", "Evidenced fixture formation", "fixture:formation", "", "",
                    [new(Guid.NewGuid(), Formed, null, LegalEntityLifecycleStatusDto.Active, LegalEntityLifecycleEventKindDto.Formation)]));
                await history.AppendAsync(initial, 0);
                var entity = new LegalEntitySummaryDto(entityId, LegalEntityTypeDto.Vehicle, "MULTIBOOK", "Synthetic multi-book entity",
                    "US", "USD", true, Formed, null);
                var graph = new OrganizationStructureGraphDto([], [], [], [], [], [], [entity], [], [], [], [], []);
                var structure = Substitute.For<IFundStructureService>();
                structure.GetOrganizationStructureAsync(Arg.Any<OrganizationStructureQuery>(), Arg.Any<CancellationToken>()).Returns(graph);
                var lifecycle = new LifecycleLedgerPostingAuthority(structure, history, () => null);
                var store = new PostgresLedgerJournalStore(database.Options, new FixtureTenant(),
                    postingAuthorities: () => [lifecycle, new OrdinaryFixtureIntercompanyAuthority()]);
                var owners = new PostgresFundProfileTenancyRegistry(database.Options);
                await owners.BindAsync("multibook-fixture", "tenant-a", "company-a");
                var primary = await store.SaveLedgerBookAsync(new(Guid.NewGuid(), "multibook-fixture", entityId,
                    FundStructureNodeKindDto.Entity, "Synthetic primary book", "USD", Formed, Formed,
                    AccountingBasis: AccountingBasisKindDto.Primary, AccountingPolicyId: "synthetic-cost", AccountingPolicyVersion: "synthetic-v1"));
                var gaap = await store.SaveLedgerBookAsync(new(Guid.NewGuid(), "multibook-fixture", entityId,
                    FundStructureNodeKindDto.Entity, "Synthetic GAAP book", "USD", Formed, Formed,
                    AccountingBasis: AccountingBasisKindDto.Gaap, AccountingPolicyId: "synthetic-fair-value", AccountingPolicyVersion: "synthetic-v1"));
                var primaryPeriod = await store.SavePeriodAsync(new(Guid.NewGuid(), primary.LedgerBookId, 2026, 6, "June",
                    new(2026, 6, 1), new(2026, 6, 30), "Open", Formed, null, 0), 0);
                var gaapPeriod = await store.SavePeriodAsync(new(Guid.NewGuid(), gaap.LedgerBookId, 2026, 6, "June",
                    new(2026, 6, 1), new(2026, 6, 30), "Open", Formed, null, 0), 0);
                return new()
                {
                    Database = database,
                    Store = store,
                    Tenancy = owners,
                    Primary = primary,
                    Gaap = gaap,
                    PrimaryPeriod = primaryPeriod,
                    GaapPeriod = gaapPeriod,
                    EntityId = entityId
                };
            }
            catch { await database.DisposeAsync(); throw; }
        }

        /// <summary>A book-specific posting: the book is its own aggregate, so idempotency is book-scoped.</summary>
        public LedgerJournalEntryWrite Write(LedgerBookRecord book, LedgerAccountingPeriod period, Guid sourceEvent,
            decimal amount, LedgerAccount? credit = null, string policyVersion = "synthetic-v1", DateTimeOffset? at = null,
            string? type = null, string? idempotencySuffix = null)
        {
            var effective = at ?? Effective;
            var id = Guid.NewGuid();
            var dimensions = new LedgerLineDimensionSet(EntityId: EntityId.ToString("D"), BookId: book.LedgerBookId.ToString("D"));
            const string description = "Synthetic multi-book posting";
            var journal = new JournalEntry(id, effective, description,
                [new(Guid.NewGuid(), id, effective, Investments, amount, 0m, description, dimensions),
                 new(Guid.NewGuid(), id, effective, credit ?? Cash, 0m, amount, description, dimensions)],
                new JournalEntryMetadata
                {
                    EffectiveDate = DateOnly.FromDateTime(effective.UtcDateTime),
                    IdempotencyKey = $"multibook:{book.LedgerBookId:D}:{sourceEvent:D}{idempotencySuffix}",
                    Tags = type is null ? null : new Dictionary<string, string> { [LedgerEconomicEventCoverage.SourceEventTypeTag] = type }
                });
            return new(journal, book.LedgerBookId, period.PeriodId, AccountingBasis: book.AccountingBasis,
                AccountingPolicyId: book.AccountingPolicyId, AccountingPolicyVersion: policyVersion,
                SourceEventId: sourceEvent, LedgerBookId: book.LedgerBookId);
        }

        /// <summary>
        /// A governed correction in the GAAP book: the inverse of <paramref name="corrects"/> and, for a rebook,
        /// a replacement of <paramref name="replacement"/> between the same accounts. It carries no reversal tag.
        /// </summary>
        public LedgerJournalEntryWrite Correct(JournalEntry corrects, decimal? replacement = null)
        {
            var id = Guid.NewGuid();
            var at = corrects.Timestamp.AddDays(1);
            const string description = "Synthetic governed correction";
            var lines = corrects.Lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, at, line.Account, line.Credit, line.Debit,
                description, line.Dimensions)).ToList();
            if (replacement is { } amount)
            {
                lines.AddRange(corrects.Lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, at, line.Account,
                    line.Debit > 0m ? amount : 0m, line.Credit > 0m ? amount : 0m, description, line.Dimensions)));
            }

            return new(new JournalEntry(id, at, description, lines, new JournalEntryMetadata
            { EffectiveDate = DateOnly.FromDateTime(at.UtcDateTime), IdempotencyKey = $"correction:{id:D}" }),
                Gaap.LedgerBookId, GaapPeriod.PeriodId, AccountingBasis: Gaap.AccountingBasis, AccountingPolicyId: Gaap.AccountingPolicyId,
                AccountingPolicyVersion: "synthetic-v1", SourceEventId: id, SourceJournalEntryId: corrects.JournalEntryId,
                PostingKind: LedgerPostingKindDto.Adjustment, LedgerBookId: Gaap.LedgerBookId);
        }

        /// <summary>An authorized synthetic, forward-only policy revision.</summary>
        /// <remarks>
        /// A revision takes effect at the start of an open period. When the effective date is a month start
        /// the book has no period for yet, the matching monthly period is opened first (mid-month dates are
        /// passed through unchanged, so refusals can be tested).
        /// </remarks>
        public async Task<LedgerBookRecord> Revise(LedgerBookRecord book, string version, DateOnly effectiveFrom, string? expectedVersion = null)
        {
            var periods = await Store.ListPeriodsAsync(ledgerBookId: book.LedgerBookId);
            if (effectiveFrom.Day == 1 && !periods.Any(p => p.StartDate <= effectiveFrom && effectiveFrom <= p.EndDate))
            {
                await Store.SavePeriodAsync(new(Guid.NewGuid(), book.LedgerBookId, effectiveFrom.Year, effectiveFrom.Month,
                    effectiveFrom.ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture), effectiveFrom,
                    effectiveFrom.AddMonths(1).AddDays(-1), "Open", DateTimeOffset.UtcNow, null, 0), 0);
            }

            return await Store.ReviseLedgerBookPolicyAsync(new LedgerBookPolicyRevisionRequest(book.LedgerBookId, book.AccountingPolicyId,
                expectedVersion ?? "synthetic-v1", book.AccountingPolicyId, version, effectiveFrom, "synthetic-controller",
                "Synthetic methodology change"));
        }

        /// <summary>A synthetic declaration of the event types a book recognizes under its current policy.</summary>
        public Task<LedgerBookEventRecognitionDeclarationRecord> Declare(LedgerBookRecord book, params string[] types)
            => Store.DeclareEventRecognitionAsync(new LedgerBookEventRecognitionDeclarationRequest(book.LedgerBookId,
                book.AccountingPolicyId, book.AccountingPolicyVersion, types, "synthetic-controller", "Synthetic declaration"));

        public ValueTask DisposeAsync() => Database.DisposeAsync();
    }

    private sealed class FixtureTenant : IFundScopeTenantAccessor { public string ResolveCallerTenant() => "tenant-a"; }

    private sealed class OrdinaryFixtureIntercompanyAuthority : ILedgerPostingAuthority
    {
        public string ControlName => "intercompany";

        public Task<IAsyncDisposable> AcquireAsync(IReadOnlyList<LedgerPostingAuthorityContext> contexts, CancellationToken ct = default)
        {
            foreach (var context in contexts)
                context.Decisions.Add(new(ControlName, "ordinary-synthetic-fixture", true,
                    "This multi-book fixture contains no intercompany accounts."));
            return Task.FromResult<IAsyncDisposable>(EmptyLedgerAuthorityLease.Instance);
        }
    }
}
