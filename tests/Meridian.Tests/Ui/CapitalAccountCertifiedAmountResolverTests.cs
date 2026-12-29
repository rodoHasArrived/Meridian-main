using System.Collections.Immutable;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class CapitalAccountCertifiedAmountResolverTests
{
    private static readonly Guid Book = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly ReportAccessQueryContext Access = new("controller", CompanyId: "company", TenantId: "tenant", RequireBoundScope: true);
    private static readonly DateTimeOffset Cutoff = new(2026, 10, 31, 23, 59, 59, TimeSpan.Zero);

    [Fact]
    public async Task NewestReleasedRun_SuppliesCurrentPeriodCapitalAmountsByInvestor()
    {
        var resolver = Resolver([Manifest("older", Cutoff.AddMonths(-1)), Manifest("newest", Cutoff), Manifest("other-fund", Cutoff.AddDays(1), fund: "fund-b")],
            runId => runId == "newest"
                ? [Amount("a", "Partners' Capital", "LP-1"), Amount("b", "Partners' Capital", "lp-1"),
                   Amount("c", "Partners' Capital", "LP-2"), Amount("d", "Partners' Capital", "LP-1", comparison: true),
                   Amount("e", "Balance Sheet", null), Amount("f", "Partners' Capital", null)]
                : [Amount("z", "Partners' Capital", "LP-1")]);

        var result = await resolver.ResolveAsync("fund-a", Book, Access, (_, _) => Task.FromResult(true));

        result!.RunId.Should().Be("newest");
        result.CutoffUtc.Should().Be(Cutoff, "performance uses the certified cutoff as the residual value date");
        result.ByInvestor.Keys.Should().BeEquivalentTo(["LP-1", "LP-2"]);
        result.ByInvestor["lp-1"].Select(amount => amount.AmountId).Should().Equal("a", "b");
    }

    [Fact]
    public async Task UnreleasedRunsAreSkipped_AndTwoReleasedRunsAtTheNewestCutoffYieldNothing()
    {
        var manifests = new[] { Manifest("draft", Cutoff.AddDays(1)), Manifest("released-1", Cutoff), Manifest("released-2", Cutoff) };
        var resolver = Resolver(manifests, _ => [Amount("a", "Partners' Capital", "LP-1")]);

        (await resolver.ResolveAsync("fund-a", Book, Access, (manifest, _) => Task.FromResult(manifest.RunId != "draft")))
            .Should().BeNull("two released runs at the same cutoff are ambiguous");
        (await resolver.ResolveAsync("fund-a", Book, Access, (manifest, _) => Task.FromResult(manifest.RunId == "released-2")))!
            .RunId.Should().Be("released-2");
        (await resolver.ResolveAsync("fund-a", Book, Access, (_, _) => Task.FromResult(false))).Should().BeNull();
    }

    [Fact]
    public async Task FailedRunsOtherBooksAndRunsWithoutRetainedPopulationAreIgnored()
    {
        var resolver = Resolver([
            Manifest("failed", Cutoff, status: ReportingRunStatus.Failed),
            Manifest("other-book", Cutoff, book: Guid.NewGuid()),
            Manifest("no-population", Cutoff, population: false)], _ => [Amount("a", "Partners' Capital", "LP-1")]);

        (await resolver.ResolveAsync("fund-a", Book, Access, (_, _) => Task.FromResult(true))).Should().BeNull();
        (await new CapitalAccountCertifiedAmountResolver(null, (_, _) => []).ResolveAsync("fund-a", Book, Access,
            (_, _) => Task.FromResult(true))).Should().BeNull();
    }

    private static CapitalAccountCertifiedAmountResolver Resolver(IReadOnlyList<ReportingOutputManifest> manifests,
        Func<string, IReadOnlyList<ReportLedgerAmountBindingDto>> amounts)
    {
        var store = Substitute.For<IReportingRunStore>();
        store.ListRuns("tenant", "company", 0, CapitalAccountCertifiedAmountResolver.CandidateLimit)
            .Returns(manifests.Select(manifest => new ReportingRunSnapshot(manifest, [], Cutoff)).ToArray());
        return new CapitalAccountCertifiedAmountResolver(store, (runId, _) => amounts(runId));
    }

    private static ReportingOutputManifest Manifest(string runId, DateTimeOffset cutoff, string fund = "fund-a",
        Guid? book = null, ReportingRunStatus status = ReportingRunStatus.Released, bool population = true)
    {
        var source = new ReportingAuthoritativeSourceCheckpoint("ledger", runId, "tenant", "org", "company", fund,
            (book ?? Book).ToString("D"), Guid.NewGuid().ToString("D"), "Gaap", DateOnly.FromDateTime(cutoff.UtcDateTime), cutoff,
            1, 1, 2, "checkpoint-" + runId, "hash-" + runId, cutoff, [])
        {
            LedgerPopulation = population ? new ReportingRetainedLedgerPopulation("snapshot", "hash", "{}", 1, 1, 2) : null
        };
        return new ReportingOutputManifest(runId, "template", DateOnly.FromDateTime(cutoff.UtcDateTime), status, [], [], 1,
            ReportingRunTrigger.AdHoc, AuthoritativeSource: source);
    }

    private static ReportLedgerAmountBindingDto Amount(string id, string statement, string? investor, bool comparison = false)
        => new(id, id, 1m, "USD", new LedgerAmountScopeDto("tenant", "company", "fund-a", Book, Guid.NewGuid()), [], [])
        {
            StatementRow = new(statement, "row-" + id, "Closing", comparison ? Guid.NewGuid().ToString("D") : null, investor)
        };
}
