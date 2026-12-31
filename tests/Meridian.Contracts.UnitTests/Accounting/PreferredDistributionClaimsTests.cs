using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Contracts.UnitTests.Accounting;

public sealed class PreferredDistributionClaimsTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateOnly ExDate = new(2026, 6, 12);
    private static readonly DateTimeOffset Known = new(2026, 6, 13, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid Security = Guid.Parse("5f45a6c9-6b5e-42eb-8ae1-b8392e11f6ce");
    private static readonly AccountCashForecastScopeDto Scope = new("tenant", "company", "account", "book", "USD");
    private static readonly PreferredEquityTermsDto Preferred = new(Security, "Preferred", 5m, "Cumulative", true,
        null, null, null, false, null, null, null, 3)
    { DividendCalculation = "Fixed" };

    [Fact]
    public void FixedCumulativeConvertibleFeaturesKeepIndependentDimensionsAndExactRevision()
    {
        var convertible = Preferred with { Classification = "ConvertiblePreferred" };
        var conversion = new ConvertibleEquityTermsDto(Security, convertible.Classification, Guid.NewGuid(), 2m, null,
            null, null, 3);
        var composed = EquityContractFeatureSet.Compose(convertible, conversion);
        Assert.Equal("Fixed", composed.Dividend.Calculation);
        Assert.Equal("Cumulative", composed.Dividend.Accumulation);
        Assert.Equal(2m, composed.Conversion!.ConversionRatio);
        Assert.Throws<ArgumentException>(() => EquityContractFeatureSet.Compose(convertible, conversion with { Version = 4 }));
        Assert.Throws<ArgumentException>(() => EquityContractFeatureSet.Compose(convertible));
        Assert.Throws<ArgumentException>(() => EquityContractFeatureSet.Compose(Preferred with { IsCumulative = false }));
    }

    [Fact]
    public void FourHundredGrossDistinguishesHundredIssuerAndThreeHundredSubstitute()
    {
        var lot = Lot(Guid.NewGuid());
        var projected = Project(lot);
        Assert.Equal(400m, projected.Gross);
        Assert.Equal(100m, projected.DirectGross);
        Assert.Equal(300m, projected.SubstituteGross);
        Assert.Equal("loan-allocation", projected.Claims.Single(c => c.Kind == PreferredDistributionClaimKind.SubstitutePayment).LoanId);
        Assert.Null(projected.Claims.Single(c => c.Kind == PreferredDistributionClaimKind.IssuerDividend).LoanId);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("lot-total")]
    [InlineData("terms")]
    [InlineData("late")]
    [InlineData("cancelled")]
    [InlineData("duplicate")]
    [InlineData("foreign-loan")]
    [InlineData("foreign-lot")]
    public void RejectsMissingOrConflictingLineage(string defect)
    {
        var lot = Lot(Guid.NewGuid());
        var action = Declaration();
        if (defect == "account")
            lot = lot with { Scope = Scope with { AccountId = "other" } };
        if (defect == "lot-total")
            lot = lot with { DirectQuantity = 60m };
        if (defect == "terms")
            lot = lot with { TermsVersion = 4 };
        if (defect == "late")
            lot = lot with { OwnershipEvidence = lot.OwnershipEvidence with { RetainedAtUtc = Known.AddDays(1) } };
        if (defect == "cancelled")
            action = action with { LifecycleState = CorporateActionLifecycleStates.Cancelled };
        if (defect == "foreign-loan")
            lot = lot with
            { Loaned = [lot.Loaned[0] with { LoanEvidence = lot.Loaned[0].LoanEvidence with { SubjectId = "other" } }] };
        if (defect == "foreign-lot")
            lot = lot with { Loaned = [lot.Loaned[0] with { LotId = Guid.NewGuid() }] };
        Assert.Throws<ArgumentException>(() => PreferredDistributionClaimProjector.Project(Scope,
            EquityContractFeatureSet.Compose(Preferred), action, Known, defect == "duplicate" ? [lot, lot] : [lot]));
    }

    [Fact]
    public void SameLoanAllocationCannotBeClaimedThroughTwoLots()
    {
        var first = Lot(Guid.NewGuid());
        var second = Lot(Guid.NewGuid());
        Assert.Throws<ArgumentException>(() => PreferredDistributionClaimProjector.Project(Scope,
            EquityContractFeatureSet.Compose(Preferred), Declaration(), Known, [first, second]));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(5000)]
    [InlineData(50000)]
    public void PopulationConservationAndDiagnosticLatency(int count)
    {
        var lots = Enumerable.Range(1, count).Select(i =>
        {
            var id = new Guid(i, 0, 0, new byte[8]);
            var lot = Lot(id);
            var allocation = $"loan-allocation-{i}";
            return lot with
            {
                Loaned = [lot.Loaned[0] with
                { LoanId = allocation, LoanEvidence = Evidence("PreferredDistributionLoan", allocation, 1) }]
            };
        }).ToArray();
        var terms = EquityContractFeatureSet.Compose(Preferred);
        var declaration = Declaration();
        PreferredDistributionClaimProjection Run() => PreferredDistributionClaimProjector.Project(Scope, terms, declaration, Known, lots);
        var warmup = Run();
        Assert.Equal(400m * count, warmup.Gross);
        Assert.Equal(100m * count, warmup.DirectGross);
        Assert.Equal(300m * count, warmup.SubstituteGross);
        Assert.Equal(2 * count, warmup.Claims.Count);
        var samples = new double[15];
        var allocated = new long[samples.Length];
        for (var i = 0; i < samples.Length; i++)
        {
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = Run();
            samples[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated[i] = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Assert.Equal(warmup.Gross, result.Gross);
            Assert.Equal(warmup.Claims.Count, result.Claims.Count);
        }
        Array.Sort(samples);
        Array.Sort(allocated);
        output.WriteLine($"lots={count}, observations={samples.Length}, median={samples[7]:F3}ms, p95={samples[14]:F3}ms, median allocated={allocated[7]} bytes");
    }

    private static PreferredDistributionClaimProjection Project(PreferredDistributionLot lot)
        => PreferredDistributionClaimProjector.Project(Scope, EquityContractFeatureSet.Compose(Preferred), Declaration(), Known, [lot]);

    private static CorporateActionDto Declaration()
        => new(Guid.NewGuid(), Security, CorporateActionEventTypes.Dividend, ExDate, ExDate.AddDays(15), 2m, "USD",
            null, null, null, null, null, null, null, LifecycleState: CorporateActionLifecycleStates.Confirmed)
        { RecordedAtUtc = Known.AddDays(-1) };

    private static PreferredDistributionLot Lot(Guid id) =>
        new(Scope, Security, 3, id, 2, ExDate, 200m, 50m,
            [new("loan-allocation", 1, id, 2, Scope, "synthetic-counterparty", 150m, Evidence("PreferredDistributionLoan", "loan-allocation", 1))],
            Evidence("PreferredDistributionLot", id.ToString("D"), 2));

    private static RetainedEvidenceIdentityDto Evidence(string type, string id, long version)
        => new(id, "urn:synthetic:" + id, new string('a', 64), "Synthetic", id, "Accepted", "reviewer", Known,
            ExDate, version, Known, "retainer", type, id);
}
