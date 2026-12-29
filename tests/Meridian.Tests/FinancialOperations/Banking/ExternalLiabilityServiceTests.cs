using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Meridian.FinancialOperations.Banking;
using Meridian.Storage.FundAccounts;

namespace Meridian.Tests.FinancialOperations.Banking;

public sealed class ExternalLiabilityServiceTests : IDisposable
{
    private const string Fund = "own-fund";
    private static readonly PrivateCapitalScope Scope = new("tenant-a", "company-a");
    private static readonly DateOnly November = new(2026, 11, 30);
    private static readonly RecordExternalLiabilityRequest Line = new(
        "First Bank", ExternalFacilityKind.SecuritiesBackedLine, "usd", November, ExternalLiabilitySource.Manual);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "external-liability", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // A new instance per call, so every assertion reads what was retained rather than what is in memory.
    private ExternalLiabilityService Service() => new(new FilePrivateCapitalRecordStore(_root));

    [Fact]
    public async Task UnstatedFields_StayUnknown_AndAreCountedInTheTotal()
    {
        var known = await RecordAsync(Line with { PrincipalOutstanding = 250_000.10m, CommittedLimit = 1_000_000m, AccruedInterest = 12.5m });
        var unknown = await RecordAsync(Line with { LenderName = "Second Bank", FacilityKind = ExternalFacilityKind.TermLoan });
        await RecordAsync(Line with { LenderName = "Third Bank", Currency = "EUR" });
        await RecordAsync(Line with { LenderName = "Fourth Bank", Currency = "CHF", PrincipalOutstanding = 0m });

        (unknown.PrincipalOutstanding, unknown.CommittedLimit, unknown.AccruedInterest, unknown.RateBasis, unknown.MaturityDate, unknown.CollateralValue)
            .Should().Be((null, null, null, null, null, null));
        known.RecordedBy.Should().Be("owner");
        var facilities = (await Service().ListAsync(Scope, Fund)).Facilities;
        ExternalLiabilityService.TotalByCurrency(facilities).Should().Equal(
            new ExternalLiabilityCurrencyTotalDto("CHF", 1, 0m, 0, null, 1, November, November),
            new ExternalLiabilityCurrencyTotalDto("EUR", 1, null, 1, null, 1, November, November),
            new ExternalLiabilityCurrencyTotalDto("USD", 2, 250_000.10m, 1, 12.5m, 1, November, November));
    }

    [Fact]
    public async Task Current_IsTheLatestDate_AndAnUnknownPrincipalIsNotCarriedForward()
    {
        var first = await RecordAsync(Line with { PrincipalOutstanding = 100m });
        var later = await RecordAsync(Line with { FacilityId = first.FacilityId, AsOfDate = November.AddDays(10) });
        await RecordAsync(Line with { FacilityId = first.FacilityId, AsOfDate = November.AddDays(-30), PrincipalOutstanding = 70m });

        var facility = (await Service().ListAsync(Scope, Fund)).Facilities.Should().ContainSingle().Which;

        facility.Current.ObservationId.Should().Be(later.ObservationId);
        facility.Current.PrincipalOutstanding.Should().BeNull();
        facility.History.Select(item => item.PrincipalOutstanding).Should().Equal(null, 100m, 70m);
    }

    [Fact]
    public async Task Correction_SupersedesWithoutChangingTheOriginal()
    {
        var wrong = await RecordAsync(Line with { PrincipalOutstanding = 2_500m });
        var correction = Line with
        {
            FacilityId = wrong.FacilityId,
            SupersedesObservationId = wrong.ObservationId,
            PrincipalOutstanding = 250m
        };
        await Refused<BankingException>(correction, "*needs a note*");
        await Refused<BankingException>(correction with { Note = "typo", SupersedesObservationId = Guid.NewGuid() }, "*same facility*");

        var corrected = await RecordAsync(correction with { Note = "typo" });

        await Refused<BankingConflictException>(correction with { Note = "again" }, "*already been corrected*");
        var facility = (await Service().ListAsync(Scope, Fund)).Facilities.Single();
        facility.Current.ObservationId.Should().Be(corrected.ObservationId);
        facility.History.Should().ContainEquivalentOf(wrong with { SupersededByObservationId = corrected.ObservationId });
    }

    [Fact]
    public async Task RepeatedObservationId_IsAppliedOnce_AndDifferentContentIsRefused()
    {
        var request = Line with { ObservationId = Guid.NewGuid(), PrincipalOutstanding = 100m };

        var first = await RecordAsync(request);
        var replay = await RecordAsync(request);

        replay.Should().Be(first);
        await Refused<BankingConflictException>(request with { PrincipalOutstanding = 101m }, "*different content*");
        (await Service().ListAsync(Scope, Fund)).Facilities.Single().History.Should().ContainSingle();
    }

    [Fact]
    public async Task Facilities_AreInvisibleToOtherFundsAndCompanies()
    {
        var own = await RecordAsync(Line);

        (await Service().ListAsync(Scope, "other-fund")).Facilities.Should().BeEmpty();
        (await Service().ListAsync(Scope with { CompanyId = "company-b" }, Fund)).Facilities.Should().BeEmpty();
        var addFromOtherFund = () => Service().RecordAsync(Scope, "other-fund", Line with { FacilityId = own.FacilityId }, "owner");
        await addFromOtherFund.Should().ThrowAsync<BankingException>().WithMessage("*not found*");
        await Refused<BankingException>(Line with { FacilityId = own.FacilityId, Currency = "EUR" }, "*one currency*");
    }

    public static TheoryData<RecordExternalLiabilityRequest> Invalid => new()
    {
        Line with { LenderName = " " },
        Line with { FacilityKind = default },
        Line with { Source = default },
        Line with { Currency = "ZZZ" },
        Line with { AsOfDate = default },
        Line with { AsOfDate = new DateOnly(2999, 1, 1) },
        Line with { PrincipalOutstanding = -1m },
        Line with { CommittedLimit = -1m },
        Line with { AccruedInterest = -1m },
        Line with { CollateralValue = -1m },
        Line with { FixedRatePercent = 5m },
        Line with { RateBasis = ExternalRateBasis.Floating, FixedRatePercent = 5m },
        Line with { RateBasis = ExternalRateBasis.Fixed, FloatingIndex = "SOFR" },
        Line with { SpreadPercent = 1m },
        Line with { Source = ExternalLiabilitySource.Statement },
        Line with { FacilityId = Guid.NewGuid() },
        Line with { SupersedesObservationId = Guid.NewGuid(), Note = "no facility" }
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task IncompleteOrContradictoryObservations_AreRefusedAndNotRetained(RecordExternalLiabilityRequest request)
    {
        var act = () => RecordAsync(request);

        await act.Should().ThrowAsync<BankingException>();
        (await Service().ListAsync(Scope, Fund)).Facilities.Should().BeEmpty();
    }

    private Task<ExternalLiabilityObservationDto> RecordAsync(RecordExternalLiabilityRequest request)
        => Service().RecordAsync(Scope, Fund, request, " owner ");

    private async Task Refused<TException>(RecordExternalLiabilityRequest request, string message) where TException : Exception
    {
        var act = () => RecordAsync(request);
        await act.Should().ThrowExactlyAsync<TException>().WithMessage(message);
    }
}
