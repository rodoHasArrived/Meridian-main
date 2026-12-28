using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Meridian.FinancialOperations.Banking;
using Meridian.Storage.FundAccounts;

namespace Meridian.Tests.FinancialOperations.Banking;

public sealed class TreasuryRegisterTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("treasury-register-");
    private static readonly PrivateCapitalScope Scope = new("tenant", "company");
    private const string Fund = "fund";
    private const string LenderCsv = "f51a5747-5476-46c8-9b74-977908757557,,\"First, Ltd\",CreditLine,cad,2026-06-18," +
        "9007199254740993.01,,Floating,,CORRA,1.25,2026-09-01,2027-06-30,0.00,Bonds,120,statement-18";
    private ExternalLiabilityService Open() => new(new FilePrivateCapitalRecordStore(_root.FullName));
    private static readonly DateOnly Date = new(2026, 6, 18);
    public void Dispose() => _root.Delete(recursive: true);

    private Task<LenderStatementPreviewDto> Preview(string row) => Open().PreviewStatementAsync(Scope, Fund,
        ExternalLiabilityService.LenderStatementHeader + "\r\n" + row, "treasurer");

    [Fact]
    public async Task PreviewKeepsExactFiguresAndPreviouslyMissingDatesWithoutWritingUntilApproved()
    {
        var review = await Preview(LenderCsv);
        (await Open().ListAsync(Scope, Fund)).Facilities.Should().BeEmpty();
        review.AlreadyRecorded.Should().BeFalse();
        review.Observation.LenderName.Should().Be("First, Ltd");
        review.Observation.PrincipalOutstanding.Should().Be(9007199254740993.01m);
        review.Observation.RateBasis.Should().Be(ExternalRateBasis.Floating);
        review.Observation.CommittedLimit.Should().BeNull();
        review.Observation.AccruedInterest.Should().Be(0m);
        review.Observation.NextRateResetDate.Should().Be(new DateOnly(2026, 9, 1));
        var entry = await Open().RecordAsync(Scope, Fund, review.Observation, "treasurer");
        (await Preview(LenderCsv)).AlreadyRecorded.Should().BeTrue();
        (await Open().RecordAsync(Scope, Fund, review.Observation, "treasurer")).Should().Be(entry);
        await Assert.ThrowsAsync<BankingConflictException>(() => Preview(LenderCsv.Replace("1.25", "1.50")));
        await Open().RecordAsync(Scope, Fund, review.Observation with
        {
            FacilityId = entry.FacilityId,
            ObservationId = Guid.NewGuid(),
            SupersedesObservationId = entry.ObservationId,
            Note = "Reset was moved",
            NextRateResetDate = new DateOnly(2026, 10, 1)
        }, "second");
        var facility = (await Open().ListAsync(Scope, Fund)).Facilities.Single();
        facility.Current.NextRateResetDate.Should().Be(new DateOnly(2026, 10, 1));
        facility.History.Single(o => o.ObservationId == entry.ObservationId).SupersededByObservationId
            .Should().Be(facility.Current.ObservationId);
    }

    [Theory]
    [InlineData("First, Ltd", "Second Bank")]
    [InlineData("CreditLine", "TermLoan")]
    public async Task ExistingFacilityCannotChangeIdentityThroughAnOrdinaryStatement(string original, string changed)
    {
        var first = (await Preview(LenderCsv)).Observation;
        var retained = await Open().RecordAsync(Scope, Fund, first, "treasurer");
        var row = LenderCsv.Replace(original, changed)
            .Replace($"{first.ObservationId},,", $"{Guid.NewGuid()},{retained.FacilityId},");
        await Assert.ThrowsAsync<BankingException>(() => Preview(row));
        var next = (await Preview(row.Replace($",{retained.FacilityId},", ",,"))).Observation with { FacilityId = retained.FacilityId };
        await Assert.ThrowsAsync<BankingException>(() => Open().RecordAsync(Scope, Fund, next, "treasurer"));
        var corrected = await Open().RecordAsync(Scope, Fund,
            next with { SupersedesObservationId = retained.ObservationId, Note = "Incorrect original identity" }, "treasurer");
        (await Open().ListAsync(Scope, Fund)).Facilities.Single().Current.Should().Be(corrected);
    }

    [Theory]
    [InlineData("CreditLine", "1")]
    [InlineData("statement-18", "")]
    [InlineData("2026-09-01", "2028-01-01")]
    [InlineData("2026-09-01", "2026-01-01")]
    [InlineData("1.25", "0.123456789012345678901234567891")]
    [InlineData("1.25", "1e3")]
    [InlineData("1.25", "1.25%")]
    [InlineData("Floating", "Fixed")]
    [InlineData("cad", "GBp")]
    [InlineData("cad", "ZAr")]
    [InlineData("cad", "GBX")]
    [InlineData("cad", "whatever")]
    public async Task RefusesMalformedOrAmbiguousTerms(string from, string to)
    {
        await Assert.ThrowsAsync<BankingException>(() => Preview(LenderCsv.Replace(from, to)));
        (await Open().ListAsync(Scope, Fund)).Facilities.Should().BeEmpty();
    }

    [Fact]
    public async Task CannotSkipAPartialOrSecondObservation()
    {
        await Assert.ThrowsAsync<BankingException>(() => Preview(LenderCsv + "\n" + LenderCsv));
        await Assert.ThrowsAsync<BankingException>(() => Preview(LenderCsv + "\nincomplete"));
        await Assert.ThrowsAsync<BankingException>(() => Preview(LenderCsv.Replace(",,", ",extra,")));
    }

    [Fact]
    public async Task RoundedInputCannotEnterAnApprovedObservation()
    {
        var request = (await Preview(LenderCsv)).Observation;
        var json = System.Text.Json.JsonSerializer.SerializeToNode(request)!.AsObject();
        json["PrincipalOutstanding"] = "9007199254740993.011111111111111111111";
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<RecordExternalLiabilityRequest>(json.ToJsonString()));
        json["PrincipalOutstanding"] = null;
        System.Text.Json.JsonSerializer.Deserialize<RecordExternalLiabilityRequest>(json.ToJsonString())!
            .PrincipalOutstanding.Should().BeNull();
    }

    [Fact]
    public void OmittingQuantityCannotReleaseAnExistingPledge()
    {
        var previous = Guid.NewGuid();
        var row = new RecordHoldingPledgeRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "holding", "XYZ",
            Guid.NewGuid(), Date, 0m, "release document", previous);
        var json = System.Text.Json.JsonSerializer.SerializeToNode(row)!.AsObject();
        System.Text.Json.JsonSerializer.Deserialize<RecordHoldingPledgeRequest>(json.ToJsonString()).Should().Be(row);
        json.Remove("Quantity").Should().BeTrue();
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<RecordHoldingPledgeRequest>(json.ToJsonString()));
    }

    [Fact]
    public async Task ReplacementsCannotMovePledgesBetweenAccountsOrFacilitiesAndKeepTheirHistory()
    {
        var facility = await Open().RecordAsync(Scope, Fund, (await Preview(LenderCsv)).Observation, "operator");
        var first = new RecordHoldingPledgeRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            "retained-holding", "XYZ", facility.FacilityId, Date, 3.25m, "agreement");
        Task<TreasuryEntry<RecordHoldingPledgeRequest>> Save(RecordHoldingPledgeRequest request) =>
            Open().RecordPledgeAsync(Scope, Fund, request, "operator", default);
        var recorded = await Save(first);
        var second = await Open().RecordAsync(Scope, Fund, (await Preview(LenderCsv)).Observation with
        { ObservationId = Guid.NewGuid() }, "operator");
        await Assert.ThrowsAsync<BankingException>(() => Save(first with
        { ObservationId = Guid.NewGuid(), FacilityId = second.FacilityId, Quantity = decimal.MaxValue }));
        (await Save(first)).Should().Be(recorded);
        await Assert.ThrowsAsync<BankingConflictException>(() => Save(first with { ObservationId = Guid.NewGuid() }));
        var release = first with { ObservationId = Guid.NewGuid(), Supersedes = first.ObservationId, Quantity = 0m };
        await Assert.ThrowsAsync<BankingConflictException>(() => Save(release with { AccountId = Guid.NewGuid() }));
        await Assert.ThrowsAsync<BankingException>(() => Save(release with { FacilityId = Guid.NewGuid() }));
        await Save(release);
        await Assert.ThrowsAsync<BankingConflictException>(() => Save(release with { ObservationId = Guid.NewGuid() }));
        (await Open().ReadRegisterAsync(Scope, Fund, default)).Pledges.Should().HaveCount(2);
        (await Open().ReadRegisterAsync(Scope, "foreign", default)).Pledges.Should().BeEmpty();
        (await Open().ReadRegisterAsync(new("other", "company"), Fund, default)).Pledges.Should().BeEmpty();
    }

    [Fact]
    public async Task ConfirmationAndExpectedFlowRejectConflictingIdentityAndStaleEdits()
    {
        var account = Guid.NewGuid();
        var match = new ConfirmInstitutionRequest(Guid.NewGuid(), Guid.NewGuid(), "Bank A", account,
            null, "version", "legal name on statement");
        await Open().ConfirmInstitutionAsync(Scope, Fund, match, "operator", default);
        await Assert.ThrowsAsync<BankingConflictException>(() => Open().ConfirmInstitutionAsync(Scope, Fund,
            match with { ObservationId = Guid.NewGuid(), AccountId = Guid.NewGuid(), LegalName = "Bank B" }, "operator", default));
        var flow = new RecordFundingDateRequest(Guid.NewGuid(), account, Date, "CAD", "Interest", -17.50m, "schedule", "version");
        await Open().RecordFundingDateAsync(Scope, Fund, flow, "operator", default);
        var close = flow with { Closed = true, ObservationId = Guid.NewGuid(), Supersedes = flow.ObservationId };
        await Assert.ThrowsAsync<BankingConflictException>(() => Open().RecordFundingDateAsync(Scope, Fund,
            close with { AccountVersion = "other" }, "operator", default));
        await Open().RecordFundingDateAsync(Scope, Fund, close, "operator", default);
        await Assert.ThrowsAsync<BankingConflictException>(() => Open().RecordFundingDateAsync(Scope, Fund,
            close with { ObservationId = Guid.NewGuid() }, "operator", default));
        var register = await Open().ReadRegisterAsync(Scope, Fund, default);
        register.Funding.Should().HaveCount(2);
        register.Institutions.Should().ContainSingle();
    }
}
