using FluentAssertions;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingSystem;

namespace Meridian.Tests.Ui;

public sealed class ExternalGlReviewCloseTests
{
    private static Task<FinancialCloseCheckDto?> CheckAsync(ExternalGlReviewFixture f, string tenant = "tenant")
        => f.Restart().EvaluateAsync(new(f.Scope.FundProfileId, f.Scope.LedgerBookId, Guid.NewGuid(), "fund",
            f.Periods.Last().PeriodId.ToString("D")), tenant, f.Scope.CompanyId, default);

    [Fact]
    public async Task CloseResolvesTheProviderOnlyForAnApplicableCertifiedPolicy()
    {
        using var f = new ExternalGlReviewFixture();
        var calls = 0;
        var control = new ExternalGlReviewService.CloseControl(f.RetainedState(), () =>
        {
            calls++;
            return f.Restart();
        });
        var scope = new CloseReadinessScopeDto(f.Scope.FundProfileId, f.Scope.LedgerBookId, Guid.NewGuid(), "fund",
            f.Period(1).PeriodId.ToString("D"));
        (await control.EvaluateAsync(scope, "tenant", "company", default)).Should().BeNull();
        var request = await f.DraftRequestAsync();
        await f.CertifyAsync(request);
        (await control.EvaluateAsync(scope, "tenant", "other", default)).Should().BeNull();
        calls.Should().Be(0);

        (await control.EvaluateAsync(scope, "tenant", "company", default))!.Status.Should().Be("Incomplete");
        calls.Should().Be(1);
        f.Provider.Calls.Should().Be(1);
    }

    [Fact]
    public async Task RequiredCoverage_RejectsFileOnlyAndPartialPeriodsBeforeTheyCanBlockClose()
    {
        using var f = new ExternalGlReviewFixture();
        var request = await f.DraftRequestAsync();
        var file = f.Scope with { ProviderId = TrialBalanceFileSchema.ProviderId.ToUpperInvariant() };
        var fileDraft = () => f.Review.DraftAsync(file, request, "maker");
        await fileDraft.Should().ThrowAsync<ArgumentException>().WithMessage("*journal completeness*");

        var partial = request with { EffectiveFrom = request.EffectiveFrom.AddDays(1) };
        var draft = await f.Review.DraftAsync(f.Scope, partial, "maker");
        f.Period(1);
        var approve = () => f.Review.CertifyAsync(f.Scope, new(draft.PolicyId, "review"), "reviewer");
        await approve.Should().ThrowAsync<ArgumentException>().WithMessage("*in full*");
        var prepare = () => f.Review.DraftAsync(f.Scope, partial, "maker");
        await prepare.Should().ThrowAsync<ArgumentException>().WithMessage("*in full*");
        (await CheckAsync(f)).Should().BeNull();
    }

    [Fact]
    public async Task ChangesToProviderIdCapitalizationCannotEnableProviderReadsForAFile()
    {
        using var f = new ExternalGlReviewFixture();
        var file = f.Scope with { ProviderId = TrialBalanceFileSchema.ProviderId.ToUpperInvariant() };
        var period = f.Period(1);
        var read = () => f.Review.StartAsync(file, new("compare", [new(period.PeriodId, FetchProvider: true)]), "reviewer");
        await read.Should().ThrowAsync<ArgumentException>().WithMessage("*retained trial balance*");
        f.Review.ListRuns(file).Should().BeEmpty();
        f.Provider.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Close_OnlyAppliesAfterCertificationAndRejectsDriftWithoutAProviderPull()
    {
        using var f = new ExternalGlReviewFixture();
        var period = f.Period(1);
        var draft = await f.DraftRequestAsync();
        (await CheckAsync(f)).Should().BeNull();
        await f.CertifyAsync(draft);
        (await CheckAsync(f, "other")).Should().BeNull();
        (await CheckAsync(f))!.Status.Should().Be("Incomplete");
        await f.Review.StartAsync(f.Scope, new("compare", [new(period.PeriodId, draft.ChartRevisionId)]), "reviewer");
        var ready = await CheckAsync(f);
        ready!.Status.Should().Be("Ready");
        (await CheckAsync(f))!.RecordIds.Should().Equal(ready.RecordIds);
        f.Provider.ExternalCompany = "other";
        (await CheckAsync(f))!.Status.Should().Be("Stale");
        f.Provider.ExternalCompany = "external-a";
        f.Journals[period.PeriodId].Clear();
        (await CheckAsync(f))!.Status.Should().Be("Stale");
        f.Provider.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Close_RequiresComparisonAndExactTransferProofForTheLatestImport()
    {
        using var f = new ExternalGlReviewFixture();
        var package = await ExternalGlReviewTransferTests.ApproveAsync(f, await ExternalGlReviewTransferTests.PrepareAsync(f));
        (await CheckAsync(f))!.Status.Should().Be("Blocked");
        var repaired = await ExternalGlReviewTransferTests.ReimportAsync(f, package, "Verified");
        await f.Review.StartAsync(f.Scope, new("recheck", [new(package.PeriodId, repaired)]), "operator");
        (await CheckAsync(f))!.Status.Should().Be("Blocked");
        await f.Review.VerifyAsync(f.Scope, new(package.PackageId, repaired), "operator");
        (await CheckAsync(f))!.Status.Should().Be("Ready");
        await f.Integration.ImportAsync(f.Provider.Request(f.Scope));
        (await CheckAsync(f))!.Status.Should().Be("Stale");
    }
}
