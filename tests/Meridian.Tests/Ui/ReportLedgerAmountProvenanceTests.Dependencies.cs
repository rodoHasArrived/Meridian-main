using System.Collections.Immutable;
using FluentAssertions;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed partial class ReportLedgerAmountProvenanceTests
{
    [Fact]
    public async Task FinancialDependencies_ExactClassificationLinksReachLinesAmountsPeriodsAndReleasedArtifacts()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var reference = new FinancialReferenceDto("FinancialTransaction", "statement-1/42");
        var decision = new FinancialReferenceDto("ClassificationDecision", Guid.NewGuid().ToString("D"));
        JournalEvidenceReference Subject(FinancialReferenceDto subject)
        {
            var uri = $"meridian://classification/{subject.Kind}/{Uri.EscapeDataString(subject.Id)}";
            return new(uri, uri, "Source", "Classification", DateTimeOffset.UtcNow, "actor",
                SubjectId: subject.Id, SubjectType: subject.Kind);
        }
        var journal = fixture.NewRecord(fixture.Scope.PeriodId, fixture.CurrentCash.Timestamp.AddDays(1), 3, 100m,
            [Subject(reference), Subject(decision)]) with
        { SourceEventId = null };
        var before = ControlManifest(fixture, "original", [fixture.Opening]);
        var current = ControlManifest(fixture, "restated", [fixture.Opening, journal]);
        var denied = ControlManifest(fixture, "private", [fixture.Opening, journal], restrictedRun: "private");
        var cache = new DependencyCache();
        var publication = Published(current);
        var reader = ImpactReader([before, current, denied], cache, [publication]);
        var query = new FinancialDependencyRequestDto(current.RunId, reference);
        var result = await reader.FindAsync(query, fixture.Access);
        var target = result.Runs.Should().ContainSingle().Subject;
        target.Report.PublicationLabel.Should().Be("Restated published");
        target.Confidence.Should().Be("Exact");
        target.Links.Select(link => link.To.Kind).Should().Contain(
            ["Classification", "EconomicEvent", "Journal", "Line", "Period", "Amount", "BookNAV", "Report", "Reconciliation", "Release", "Artifact"]);
        target.Links.Should().Contain(link => link.To.Kind == "Artifact" && link.To.Id == new string('e', 64));
        cache.Entries.Keys.Select(key => key.RunId).Should().BeEquivalentTo(["original", "restated"]);
        var forbidden = () => reader.FindAsync(query with { RunId = "private" }, fixture.Access);
        await forbidden.Should().ThrowAsync<UnauthorizedAccessException>();
        var foreign = () => reader.FindAsync(query, fixture.Access with { TenantId = "another-tenant" });
        await foreign.Should().ThrowAsync<UnauthorizedAccessException>();
        (await reader.FindAsync(query, fixture.Access)).Should().BeEquivalentTo(result);
        var economic = new FinancialReferenceDto("EconomicEvent", reference.Id);
        (await reader.FindAsync(query with { Source = decision }, fixture.Access)).Runs.Single().Links
            .Should().Contain(link => link.From.Kind == "Classification" && link.To == economic);
        (await reader.FindAsync(query with { Source = economic }, fixture.Access)).Runs.Single().Links
            .Should().Contain(link => link.From == economic && link.To.Id == journal.Entry.JournalEntryId.ToString("D"));
        cache.Stores.Should().Be(2);
    }

    [Fact]
    public async Task FinancialDependencies_RebuildMissingStaleAndUnavailableIndexesWithoutSilentMisses()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        var mutable = new List<ReportingOutputManifest> { fixture.Manifest };
        var query = new FinancialDependencyRequestDto(fixture.Manifest.RunId, new("Journal", fixture.Current.Entry.JournalEntryId.ToString("D")));
        var expected = await ImpactReader(mutable).FindAsync(query, fixture.Access);
        var cache = new DependencyCache();
        var reader = ImpactReader(mutable, cache);
        var first = await reader.FindAsync(query, fixture.Access);
        first.Should().BeEquivalentTo(expected);
        var key = cache.Entries.Keys.Single();
        cache.Entries[key] = cache.Entries[key] with { Key = key with { IndexVersion = "old" }, Links = [] };
        (await reader.FindAsync(query, fixture.Access)).Should().BeEquivalentTo(expected);
        (await reader.FindAsync(query, fixture.Access, rebuild: true)).Should().BeEquivalentTo(expected);
        cache.Stores.Should().Be(3);
        cache.Fail = true;
        var fallback = await reader.FindAsync(query, fixture.Access);
        fallback.PopulationHash.Should().Be(expected.PopulationHash);
        fallback.Runs.Should().BeEquivalentTo(expected.Runs);
        fallback.Gaps.Should().NotBeEmpty();
        var legacy = fixture.Manifest with { RunId = "legacy", AuthoritativeSource = null };
        mutable.Add(legacy);
        var uncertain = await reader.FindAsync(query, fixture.Access);
        uncertain.Runs.Should().Contain(row => row.Report.RunId == "legacy" && row.Confidence == "Unverified");
        uncertain.PopulationHash.Should().NotBe(expected.PopulationHash);
    }

    [Fact]
    public async Task FinancialDependencies_RetainedPagesUseOneBatchedLookupPerPageAndNoPerJournalQueries()
    {
        using var fixture = new Fixture();
        await fixture.CaptureAsync();
        const int count = IReportingGovernanceTransaction.MaximumRunReadBatchSize + 1;
        var runs = Enumerable.Range(0, count).Select(i => fixture.Manifest with { RunId = $"run-{i}" }).ToArray();
        var cache = new DependencyCache();
        var reader = ImpactReader(runs, cache);
        var query = new FinancialDependencyRequestDto(runs[0].RunId, new("Journal", fixture.Current.Entry.JournalEntryId.ToString("D")));
        var first = await reader.FindAsync(query, fixture.Access);
        var warm = await reader.FindAsync(query, fixture.Access);
        warm.Runs.Should().HaveCount(count);
        warm.PopulationHash.Should().Be(first.PopulationHash);
        cache.Stores.Should().Be(count);
        cache.Reads.Should().Be(4);
        var cancelled = () => reader.FindAsync(query, fixture.Access, ct: new CancellationToken(true));
        await cancelled.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void FinancialDependencies_TraceLotSuccessorsAndPotentialAmortizationOnceWithoutRuleFanOut()
    {
        var source = new FinancialReferenceDto("Journal", "purchase");
        var lot = new FinancialReferenceDto("Lot", "original-lot");
        var successor = new FinancialReferenceDto("Lot", "successor");
        var interest = new FinancialReferenceDto("Amortization", "accrual");
        var sale = new FinancialReferenceDto("Disposal", "sale");
        var rule = new FinancialReferenceDto("PostingRule", "shared-rule");
        var trace = FinancialDependencyProjection.Trace(source, [
            new(rule, source, "Rule"), new(rule, new("Journal", "unrelated"), "Rule"),
            new(source, lot, "Acquisition"), new(lot, source, "Posting", true),
            new(lot, successor, "Replacement"), new(successor, sale, "Relief"),
            new(successor, interest, "Potential accrual", true), new(interest, new("Journal", "later"), "Posting")]);
        trace.Should().HaveCount(6);
        trace.Should().NotContain(link => link.To.Id == "unrelated");
        trace.Single(link => link.To.Id == "later").Potential.Should().BeTrue();
        trace.Single(link => link.To == sale).Potential.Should().BeFalse();
    }

    private static GovernedReportingRun Published(ReportingOutputManifest manifest)
    {
        var scope = manifest.OperationalScope!;
        var actor = new ReportingAuthorityScope("approver", scope.TenantId, scope.OrganizationId, scope.CompanyId,
            [ReportingGovernancePermission.ReleaseRun], ReportingCommandOrigin.HumanOperator, "release");
        return new(manifest.RunId, "series", 2, manifest.TemplateId, "1", scope, manifest.ImmutableAccessScope!,
            manifest.CertifiedSnapshot!, actor, DateTimeOffset.UtcNow, "original", GovernedReportingExecutionState.Succeeded,
            GovernedReportingState.Released, 4, null, null,
            new ReportingReleaseReceipt(actor, DateTimeOffset.UtcNow, "manifest", new string('d', 64),
                [new("pdf", new string('e', 64), 64)], []), []);
    }

    private static ReportingFinancialImpactService ImpactReader(IReadOnlyList<ReportingOutputManifest> manifests,
        IFinancialDependencyIndex? index = null, IReadOnlyList<GovernedReportingRun>? governed = null,
        IFinancialCorrectionAuthority? authority = null)
    {
        var runs = Substitute.For<IReportingRunStore>();
        runs.GetManifest(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
            manifests.FirstOrDefault(manifest => manifest.RunId == call.ArgAt<string>(1)));
        runs.ListRuns(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>()).Returns(call =>
            manifests.Skip(call.ArgAt<int>(2)).Take(call.ArgAt<int>(3)).Select(manifest =>
                new ReportingRunSnapshot(manifest, [], DateTimeOffset.UtcNow)).ToArray());
        return new(ReportingIncomeComparisonServiceTests.CreateMovementReader(runs, governed), index, correctionAuthority: authority);
    }

    private sealed class DependencyCache : IFinancialDependencyIndex
    {
        public Dictionary<FinancialDependencyKey, FinancialDependencyMembership> Entries { get; } = [];
        public int Reads { get; private set; }
        public int Stores { get; private set; }
        public bool Fail { get; set; }

        public ValueTask<IReadOnlyDictionary<FinancialDependencyKey, FinancialDependencyMembership>> ReadAsync(
            IReadOnlyList<FinancialDependencyKey> keys, CancellationToken ct = default)
        {
            Reads++;
            if (Fail)
                throw new IOException();
            return ValueTask.FromResult<IReadOnlyDictionary<FinancialDependencyKey, FinancialDependencyMembership>>(
                keys.Where(Entries.ContainsKey).ToDictionary(key => key, key => Entries[key]));
        }

        public ValueTask StoreAsync(FinancialDependencyMembership membership, CancellationToken ct = default)
        {
            Stores++;
            if (Fail)
                throw new IOException();
            Entries[membership.Key] = membership;
            return ValueTask.CompletedTask;
        }
    }
}
