using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Services;
using Meridian.Instruments.FixedIncome;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Application.FixedIncome;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

[Trait("Category", "Unit")]
public sealed class LiabilityProfileCsvAndDuplicateTests
{
    private static readonly DateOnly Due = new(2027, 1, 31);
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static AlmLiabilityCsvImportResult Read(string csv, string? currency = null, params string[] assumptions)
        => LiabilityProfileCsvReader.Read(new(csv, "p", "Loans", "v1", "Synthetic bank", assumptions, currency));

    [Fact]
    public void ValidFile_KeepsExactAmountsQuotesAndBlankAmountsAsUnavailable()
    {
        var result = Read("\uFEFFFlow ID,Payment Date,Currency,Amount,Basis,Category,Note\r\n"
            + "a,2027-01-31,USD,\"1,250.50\",Contractual,Loan interest,\"Bank, \"\"A\"\"\"\r\n\r\n"
            + ",2027-02-28,EUR,,projected,,\r\n", null, "Synthetic projection");

        result.Errors.Should().BeEmpty();
        result.Rows.Should().Be(2);
        result.Profile!.Flows.Should().Equal(
            new AlmLiabilityCashFlowDto("a", Due, "USD", 1_250.50m, AlmLiabilityBasis.Contractual, "Loan interest", "Bank, \"A\""),
            new AlmLiabilityCashFlowDto("row-4", new(2027, 2, 28), "EUR", null, AlmLiabilityBasis.Projected, "Liability payment"));
        result.Warnings.Should().ContainSingle().Which.Row.Should().Be(4);
    }

    [Fact]
    public void ExactAmounts_AllowGroupingAndInsignificantZerosAtDecimalLimits()
    {
        var result = Read("paymentDate,amount,basis\n"
            + "2027-01-31,000.000000000000000000000000000100,Contractual\n"
            + "2027-02-28,\"79,228,162,514,264,337,593,543,950,335.00\",Contractual\n"
            + "2027-03-31,000.000,Contractual", "USD");

        result.Errors.Should().BeEmpty();
        result.Profile!.Flows.Select(f => f.Amount).Should().Equal(0.0000000000000000000000000001m, decimal.MaxValue, 0m);
    }

    [Theory]
    [InlineData("2027-01-31,0.00000000000000000000000000001,Contractual", "rounding")]
    [InlineData("2027-01-31,1234567890123456789012345678.91,Contractual", "rounding")]
    [InlineData("2027-01-31,0.99999999999999999999999999999,Contractual", "rounding")]
    [InlineData("31/01/2027,100,Contractual", "YYYY-MM-DD")]
    [InlineData("2027-01-31,\"35,00\",Contractual", "not a plain number")]
    [InlineData("2027-01-31,1e5,Contractual", "not a plain number")]
    [InlineData("2027-01-31,$100,Contractual", "not a plain number")]
    [InlineData("2027-01-31,-100,Contractual", "negative")]
    [InlineData("2027-01-31,99999999999999999999999999999999,Contractual", "not a plain number")]
    [InlineData("2027-01-31,100,", "Contractual or Projected")]
    [InlineData("2027-01-31,100,1", "Contractual or Projected")]
    [InlineData("2027-01-31,100", "2 fields")]
    [InlineData("2027-01-31,\"100,Contractual", "not terminated")]
    public void AmbiguousOrInvalidRow_RefusesTheWholeFileWithItsRow(string row, string reason)
    {
        var result = Read("paymentDate,amount,basis\n2027-01-30,5,Contractual\n" + row, "USD");

        result.Profile.Should().BeNull("a partial liability population must not look complete");
        result.Errors.Should().Contain(e => e.Row == 3 && e.Message.Contains(reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("paymentDate;amount;basis\n2027-01-31;1;Contractual", "semicolons")]
    [InlineData("paymentDate,amount\n2027-01-31,1", "basis is required")]
    [InlineData("paymentDate,amount,basis,ammount\n2027-01-31,1,Contractual,2", "not recognized")]
    [InlineData("paymentDate,date,amount,basis\n2027-01-31,2027-01-31,1,Contractual", "more than once")]
    [InlineData("paymentDate,amount,basis\n", "between 1 and")]
    [InlineData("paymentDate,amount,basis\n2027-01-31,1,Projected", "assumptions")]
    [InlineData("paymentDate,amount,basis,note\n2027-01-31,1,Contractual,\uFFFD", "UTF-8")]
    public void InvalidFile_IsRefused(string csv, string reason)
    {
        var result = Read(csv, "USD");
        result.Profile.Should().BeNull();
        result.Errors.Should().Contain(e => e.Message.Contains(reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingCurrency_DuplicateIds_AndRepeatedPayments_AreReported()
    {
        Read("paymentDate,amount,basis\n2027-01-31,1,Contractual").Errors.Single().Message.Should().Contain("currency column");
        Read("flowId,paymentDate,amount,basis\na,2027-01-31,1,Contractual\na,2027-02-28,1,Contractual", "USD")
            .Errors.Single().Message.Should().Contain("already used on row 2");
        Read("paymentDate,amount,basis\n2027-01-31,7,Contractual\n2027-01-31,7.00,Contractual", "USD")
            .Warnings.Single().Message.Should().Contain("Rows 2, 3");
    }

    private static AlmLiabilityProfileDto Profile(params AlmLiabilityCashFlowDto[] flows) => new("p", "Loans", "v1", "synthetic", [], flows);
    private static AlmLiabilityCashFlowDto Flow(string id, decimal? amount, DateOnly? date = null, string currency = "USD", string? note = null)
        => new(id, date ?? Due, currency, amount, AlmLiabilityBasis.Contractual, "Payment", note);
    private static RecordedFinancing Payment(decimal amount) => new(AlmFinancingRecordKind.AccountCashForecast, "f1", "LoanInterest", "USD", [Due], amount);

    [Fact]
    public void Detector_SeparatesLikelyFromPossibleAndIgnoresUnrelatedPayments()
    {
        var (matches, _) = LiabilityDuplicateDetector.Find(Profile(Flow("same", 100m), Flow("near", 100m, Due.AddDays(5)), Flow("far", 100m, Due.AddDays(6)),
            Flow("other-amount", 101m, Due.AddDays(1)), Flow("euro", 100m, currency: "EUR")), [Payment(100m)]);

        matches.Select(m => (m.FlowId, m.Strength)).Should().Equal(("same", AlmFinancingMatchStrength.Likely), ("near", AlmFinancingMatchStrength.Possible));
    }

    [Fact]
    public void Detector_MatchesSplitPrincipalAndInterestAndUnknownAmountsAsPossible()
    {
        LiabilityDuplicateDetector.Find(Profile(Flow("principal", 90m), Flow("interest", 10m)), [Payment(100m)]).Matches
            .Should().HaveCount(2).And.OnlyContain(m => m.Strength == AlmFinancingMatchStrength.Possible && m.Reason.Contains("add up"));
        LiabilityDuplicateDetector.Find(Profile(Flow("unknown", null)), [Payment(100m)]).Matches
            .Single().Reason.Should().Contain("no amount to compare");
    }

    [Fact]
    public void Detector_LoanWithoutAmount_MatchesOnlyItsDatesOrItsNamedCode()
    {
        var loan = new RecordedFinancing(AlmFinancingRecordKind.IntercompanyLoan, "a1", "ICL-7", "USD", [Due], null);
        var (matches, _) = LiabilityDuplicateDetector.Find(Profile(Flow("dated", 5m), Flow("named", 5m, Due.AddDays(40), note: "Under icl-7, tranche A"),
            Flow("longer-code", 5m, Due.AddDays(41), note: "ICL-70"), Flow("none", 5m, Due.AddDays(42))), [loan]);

        matches.Select(m => m.FlowId).Should().Equal("dated", "named");
        matches.Should().OnlyContain(m => m.Strength == AlmFinancingMatchStrength.Possible && m.RecordAmount == null);
    }

    [Fact]
    public void Detector_BoundsTheReportedMatchesAndCountsTheRest()
    {
        var flows = Enumerable.Range(0, LiabilityDuplicateDetector.MaxMatches + 3).Select(i => Flow("f" + i, 100m)).ToArray();
        var (matches, omitted) = LiabilityDuplicateDetector.Find(Profile(flows), [Payment(100m)]);
        matches.Should().HaveCount(LiabilityDuplicateDetector.MaxMatches);
        omitted.Should().Be(3);
    }

    private static readonly AccountCashForecastScopeDto Scope = new("tenant", "company", Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), "USD");

    private static AccountCashFlowDto Cash(string id, decimal amount, DateOnly date, AccountCashFlowStatus status = AccountCashFlowStatus.Expected)
        => new(id, id + ".v1", Scope.AccountId, Scope.BookId, status, "LoanPayment", amount, "USD", date, date, date, null!);

    private static AccountCashForecastSnapshotDto Snapshot(int day, AccountCashResidualDto[]? residuals, params AccountCashFlowDto[] flows)
        => new("s" + day, "h", "v", new("r", Scope, new(2026, 1, 1), new(2028, 1, 1), null, null, flows, [], Now.AddDays(-day)),
            null, null, null, null, null, false, null!, [])
        { Residuals = residuals };

    private static async Task<AlmFinancingCheckDto> CheckAsync(Action<IServiceCollection> configure, params AlmLiabilityCashFlowDto[] flows)
    {
        var services = new ServiceCollection();
        configure(services);
        await using var provider = services.BuildServiceProvider();
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        return await new LiabilityFinancingCheckService(provider, clock).CheckAsync(Scope, "reader", Profile(flows), null);
    }

    [Fact]
    public async Task Forecasts_CompareOnlyTheNewestOutstandingPayments()
    {
        var store = Substitute.For<IAccountCashForecastStore>();
        AccountCashForecastSnapshotDto[] history =
        [
            Snapshot(9, null, Cash("revised", -100m, Due), Cash("paid", -200m, Due)),
            Snapshot(5, null, Cash("revised", -150m, Due), Cash("paid", -200m, Due, AccountCashFlowStatus.Actual), Cash("receipt", 300m, Due)),
            Snapshot(1, [new("part", -80m, -30m, -50m, "USD", Due, Due.AddDays(20), true, "Partial"), new("done", -400m, -400m, 0m, "USD", Due, null, false, "Collected")],
                Cash("part", -80m, Due), Cash("done", -400m, Due))
        ];
        store.GetHistoryAsync(Scope, Arg.Any<CancellationToken>()).Returns(history);

        var check = await CheckAsync(s => s.AddSingleton(store), Flow("old", 100m), Flow("current", 150m), Flow("paid", 200m), Flow("receipt", 300m),
            Flow("part", 50m, Due.AddDays(20)), Flow("done", 400m));

        check.Sources.Single(s => s.Kind == AlmFinancingRecordKind.AccountCashForecast).RecordsCompared.Should().Be(2);
        check.Matches.Select(m => (m.FlowId, m.Strength)).Should().Equal(("current", AlmFinancingMatchStrength.Likely), ("part", AlmFinancingMatchStrength.Likely));
    }

    [Fact]
    public async Task FailedOrMissingSources_AreReportedAsNotChecked()
    {
        var store = Substitute.For<IAccountCashForecastStore>();
        store.GetHistoryAsync(Scope, Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<AccountCashForecastSnapshotDto>>(new InvalidDataException("C:/private/path")));

        var check = await CheckAsync(s => s.AddSingleton(store), Flow("a", 1m));

        check.Sources.Should().OnlyContain(s => !s.Checked && s.RecordsCompared == 0);
        check.Sources.Should().NotContain(s => s.Detail.Contains("private", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, IntercompanyAgreementStatusDto.Active, 1)]
    [InlineData(true, IntercompanyAgreementStatusDto.Terminated, 0)]
    [InlineData(false, IntercompanyAgreementStatusDto.Active, 0)]
    public async Task IntercompanyLoans_CountOnlyActiveBorrowingsOfTheAccountsEntity(bool borrower, IntercompanyAgreementStatusDto status, int expected)
    {
        var (entity, other) = (Guid.NewGuid(), Guid.NewGuid());
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(Guid.Parse(Scope.AccountId), Arg.Any<CancellationToken>()).Returns(new AccountSummaryDto(Guid.Parse(Scope.AccountId),
            AccountTypeDto.Custody, entity, null, null, null, "A", "Account", "USD", null, true, Now, null, null, null, null, null));
        var (lender, debtor) = borrower ? (other, entity) : (entity, other);
        var terms = new IntercompanyAgreementDraftDto("ICL-7", "Loan", lender, "Lender", debtor, "Borrower", IntercompanyAgreementTypeDto.Loan, "USD", new(2026, 1, 1), Due);
        var revision = new IntercompanyAgreementRevisionDto(Guid.NewGuid(), 1, null, null, IntercompanyAgreementActionDto.Activate, terms, Guid.NewGuid(), "hash", [], "a", "b", Now, "r");
        var detail = new IntercompanyAgreementDetailDto(revision.AgreementId, 1, "ICL-7", "Loan", lender, "Lender", debtor, "Borrower", IntercompanyAgreementTypeDto.Loan,
            "USD", new(2026, 6, 1), status, 1, revision, [], [revision], [], new(false, false, false, false, false, false, false));
        var agreements = Substitute.For<IIntercompanyAgreementService>();
        agreements.ListAsync(new("tenant", "reader"), Arg.Is<IntercompanyAgreementQueryDto>(q => q.EntityId == entity && q.Cursor == null), Arg.Any<CancellationToken>())
            .Returns(new IntercompanyAgreementListDto([], "next"));
        agreements.ListAsync(new("tenant", "reader"), Arg.Is<IntercompanyAgreementQueryDto>(q => q.EntityId == entity && q.Cursor == "next"), Arg.Any<CancellationToken>())
            .Returns(new IntercompanyAgreementListDto([detail], null));

        var check = await CheckAsync(s => s.AddSingleton(accounts).AddSingleton(agreements), Flow("maturity", 500m));

        check.Sources.Single(s => s.Kind == AlmFinancingRecordKind.IntercompanyLoan).Should().Match<AlmFinancingSourceDto>(s => s.Checked && s.RecordsCompared == expected);
        check.Matches.Should().HaveCount(expected);
    }
}
