using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class TreasuryOverviewTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Date = DateOnly.FromDateTime(Now.UtcDateTime);
    private static ExternalLiabilityObservationDto Observation(decimal? amount) => new(
        Guid.NewGuid(), Guid.NewGuid(), "fund", "Example", ExternalFacilityKind.CreditLine, "USD",
        Date, amount, 100_000m, ExternalRateBasis.Floating, null, "SOFR", 2m, Date.AddYears(1),
        null, null, null, ExternalLiabilitySource.Statement, "statement", null, "operator", Now, null,
        NextRateResetDate: Date.AddMonths(1));

    [Fact]
    public void ExactTotalsKeepTheReportedDecimalPlacesWhenRepresentable()
    {
        TreasuryAmount.SumExact([250000.10m])!.Value.Scale.Should().Be(2);
        TreasuryAmount.SumExact([12m, 0.100m, 0.9m])!.Value.Scale.Should().Be(3);
        TreasuryAmount.SumExact([0.90m, -0.9m])!.Value.Scale.Should().Be(2);
        TreasuryAmount.SumExact([decimal.MaxValue, 0.00m]).Should().Be(decimal.MaxValue);
        TreasuryAmount.SumExact([decimal.MaxValue, -0.01m]).Should().BeNull();
        TreasuryAmount.SumExact([]).Should().BeNull();
    }

    [Fact]
    public void ExtremeTotalsWithholdOnlyTheAffectedFiguresAndKeepTheUnderlyingEvidence()
    {
        var large = Observation(decimal.MaxValue) with { AccruedInterest = decimal.MaxValue };
        var small = Observation(0.01m) with { AccruedInterest = decimal.MaxValue };
        var entries = new ExternalLiabilityListDto("fund", Now,
            [new(large.FacilityId, large, [large]), new(small.FacilityId, small, [small])]);
        var bank = Guid.NewGuid();
        var confirmed = entries.Facilities.Select(f => new TreasuryEntry<ConfirmInstitutionRequest>("fund",
            new(Guid.NewGuid(), bank, "Bank A", null, f.FacilityId, TreasuryOverview.FacilityVersion(f.Current), "proof"),
            "actor", Now)).ToArray();
        var result = TreasuryOverview.Build(entries, new(confirmed, [], []), [], []);
        result.Liabilities.Facilities.Should().HaveCount(2);
        result.ByInstitution.Single().KnownAmount.Should().BeNull();
        result.OutsideTotals.Single().TotalUnavailable.Should().BeTrue();
        result.OutsideTotals.Single().AccruedInterest.Should().BeNull();
        result.OutsideTotals.Single().PrincipalOutstanding.Should().BeNull();
        result.Notes.Should().Contain(s => s.Contains("exact"));
        TreasuryAmount.SumExact([decimal.MaxValue, -0.25m, decimal.MinValue])
            .Should().Be(-0.25m);
    }

    [Fact]
    public void ConfirmedInstitutionShowsDistinctEvidenceAndNeverTreatsLimitsOrDatedEventsAsCash()
    {
        var account = Guid.NewGuid();
        var bank = Guid.NewGuid();
        var known = Observation(60m);
        var unknown = Observation(null);
        var list = new ExternalLiabilityListDto("fund", Now,
            [new(known.FacilityId, known, [known]), new(unknown.FacilityId, unknown, [unknown])]);
        var cash = new TreasuryCashRead(Guid.NewGuid(), "200.15", "30", "CAD", Date, Now, "bank", null, Now);
        var read = new TreasuryAccountReview(account, "Cash", "A", "Example", "account-version", "CAD", cash,
            null, "broker", "live", "10", "USD", Now, null, [], null);
        var confirmations = list.Facilities.Select(item => new TreasuryEntry<ConfirmInstitutionRequest>("fund",
            new(Guid.NewGuid(), bank, "Bank A", null, item.FacilityId, TreasuryOverview.FacilityVersion(item.Current), "proof"),
            "actor", Now)).ToList();
        confirmations.Add(new("fund", new(Guid.NewGuid(), bank, "Bank A", account, null, read.SubjectVersion, "proof"), "actor", Now));
        var flow = new RecordFundingDateRequest(Guid.NewGuid(), account, Date.AddDays(2), "CAD", "Draw", 25m, "agreement", read.SubjectVersion);
        var register = new TreasuryRegister(confirmations, [], [new("fund", flow, "actor", Now)]);
        var result = TreasuryOverview.Build(list, register, [read], []);
        result.ByInstitution.Should().HaveCount(3);
        var principal = result.ByInstitution.Single(r => r.Measure == "Outside principal");
        principal.KnownAmount.Should().Be("60");
        principal.Unknown.Should().Be(1);
        result.ByInstitution.Single(r => r.Currency == "CAD").KnownAmount.Should().Be("200.15");
        result.ByInstitution.Single(r => r.Measure == "Broker margin").KnownAmount.Should().Be("10");
        result.Calendar.Should().HaveCount(5);
        result.Calendar.Where(e => e.SignedAmount is not null).Should().ContainSingle().Which.SignedAmount.Should().Be("25");

        var changed = TreasuryOverview.Build(list, register, [read with { SubjectVersion = "different" }], []);
        changed.ByInstitution.Should().ContainSingle().Which.Measure.Should().Be("Outside principal");
        changed.Notes.Should().Contain(s => s.Contains("institution match"));
        var repointed = TreasuryOverview.Build(list, register with
        {
            Institutions = [new("fund", new(Guid.NewGuid(), Guid.NewGuid(), "Bank B", account, null, "different", "proof"), "actor", Now)]
        }, [read with { SubjectVersion = "different" }], []);
        repointed.Calendar.Single(e => e.SignedAmount != null).ConfirmedInstitution.Should().BeNull();
        repointed.Notes.Should().Contain(s => s.Contains("original funding date"));
        var closed = flow with { ObservationId = Guid.NewGuid(), Closed = true, Supersedes = flow.ObservationId };
        var refreshed = TreasuryOverview.Build(list,
            register with { Funding = [.. register.Funding, new("fund", closed, "actor", Now)] }, [read], []);
        refreshed.Calendar.Should().HaveCount(4);
        refreshed.Calendar.Should().OnlyContain(d => d.SignedAmount == null);
    }

    [Theory]
    [InlineData("GBp", "GBP")]
    [InlineData("GBX", "GBP")]
    [InlineData("ZAr", "ZAR")]
    public void UnverifiedCashUnitsNeverBecomeMajorCurrencyAmounts(string minor, string major)
    {
        var balance = new AccountBalanceSnapshotDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Date, minor, 300m, null, null, null, BankBalanceEvidence.ValidatedPlaidSource, Now, "same");
        var other = balance with { SnapshotId = Guid.NewGuid(), Currency = major, CashBalance = 1m };
        TreasuryOverview.Cash(balance).Currency.Should().BeNull();
        TreasuryOverview.CompareCash(balance, other).SelectedLessRead.Should().BeNull();
        TreasuryOverview.CompareCash(other, balance).SelectedLessRead.Should().BeNull();
    }

    [Theory]
    [InlineData("PlaidCurrentDepositV1", "same", true)]
    [InlineData("PlaidTestDepositV1", "same", false)]
    [InlineData("PlaidCachedBalance", "same", false)]
    [InlineData("PlaidCurrentDepositV1", "other", false)]
    [InlineData("PlaidCurrentDepositV1", " ", false)]
    [InlineData("PlaidCurrentDepositV1", null, false)]
    [InlineData("manual", "same", false)]
    public void BankComparisonAndConfirmationTrackTheValidatedAccount(string source, string? external, bool same)
    {
        var first = new AccountBalanceSnapshotDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Date, "USD", 3m, null, null, null, BankBalanceEvidence.ValidatedPlaidSource, Now, "same");
        var other = first with { SnapshotId = Guid.NewGuid(), CashBalance = 1m, Source = source, ExternalReference = external };
        TreasuryOverview.CompareCash(first, other).SelectedLessRead.Should().Be(same ? "2" : null);
        TreasuryOverview.CompareCash(other, first).SelectedLessRead.Should().Be(same ? "-2" : null);
        var version = TreasuryOverview.BankVersion(first);
        version.Should().NotBeNull().And.NotContain("same");
        (version == TreasuryOverview.BankVersion(other)).Should().Be(same);
        if (source == "PlaidCachedBalance" || string.IsNullOrWhiteSpace(external))
        {
            var repeat = other with { SnapshotId = Guid.NewGuid() };
            TreasuryOverview.CompareCash(other, repeat).SelectedLessRead.Should().BeNull();
            TreasuryOverview.BankVersion(other).Should().NotBe(TreasuryOverview.BankVersion(repeat));
        }
    }

    [Theory]
    [InlineData("live", true, true)]
    [InlineData("live", false, false)]
    [InlineData("paper", true, false)]
    [InlineData(null, true, false)]
    [InlineData("unknown", true, false)]
    public void InstitutionTotalsRequireVerifiedLiveBrokerCashEvenWhenNoRealBalanceExists(
        string? environment, bool verified, bool included)
    {
        var balance = new AccountBalanceSnapshotDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Date, "USD", 3m, null, null, null, "brokerage-sync:example", Now, "external");
        TreasuryOverview.Cash(balance).Cash.Should().Be("3");
        (TreasuryOverview.InstitutionCashExclusion(balance, environment, verified) is null).Should().Be(included);
    }

    [Fact]
    public void PledgedQuantitySumsAcrossFacilitiesAndCannotFollowARelinkOrPartialRead()
    {
        var account = Guid.NewGuid();
        var link = new WorkstationBrokerageAccountLinkDto(account, "sample", "external", "Broker", Now.AddDays(-1))
        { LinkId = Guid.NewGuid(), Environment = "live" };
        var status = new WorkstationBrokerageSyncStatusDto(account, link.ProviderId, link.ExternalAccountId,
            WorkstationBrokerageSyncHealth.Healthy, true, false, Now, Now, null, 1, 0, 0, 0, 0, [])
        { PortfolioComplete = true, PortfolioReceived = true, LinkId = link.LinkId, Environment = "live" };
        var state = new BrokerReportedAccountStateDto(account, link.ProviderId, link.ExternalAccountId, null, Now, Now,
            "active", "Cash", false, false, false, false, null, null, [], "USD", 0m, 10m, 0m,
            0m, null, null, true, [])
        { Environment = "live", LinkId = link.LinkId };
        var visible = new HashSet<Guid> { account };
        TreasuryOverview.UniqueVisibleLinks([state], visible).Should().ContainSingle().Which.Should().Be(account);
        var duplicate = state with { FundAccountId = Guid.NewGuid(), LinkId = Guid.NewGuid() };
        TreasuryOverview.UniqueVisibleLinks([state, duplicate], visible).Should().BeEmpty();
        TreasuryOverview.UniqueVisibleLinks([state, duplicate], new HashSet<Guid> { account, duplicate.FundAccountId })
            .Should().BeEmpty();
        TreasuryOverview.UniqueVisibleLinks([state, duplicate with { Environment = "paper" }], visible)
            .Should().ContainSingle().Which.Should().Be(account);
        var position = new FundAccountBrokeragePositionDto("ABC", 4.5m, 5m, 4m, 18m, 0m, "stock", null, Currency: "USD");
        var activity = new FundAccountBrokerageSyncActivityDto(account, link, status, null, [position],
            [], [], [], Now, "unused", "unused")
        { PortfolioRetrievedAt = Now };
        var holding = TreasuryOverview.Holdings(account, state, activity, []).Rows.Single();
        var first = new RecordHoldingPledgeRequest(Guid.NewGuid(), account, holding.LinkId, holding.HoldingId,
            holding.Symbol, Guid.NewGuid(), Date, 2.50m, "first");
        var second = first with { ObservationId = Guid.NewGuid(), FacilityId = Guid.NewGuid(), Quantity = 3m };
        var total = TreasuryOverview.Holdings(account, state, activity, [first, second]).Rows.Single();
        total.Warning.Should().Contain("exceeds");
        total.Unpledged.Should().BeNull();
        var release = first with { ObservationId = Guid.NewGuid(), Supersedes = first.ObservationId, Quantity = 0m };
        var current = TreasuryOverview.CurrentPledges(new([], [new("fund", first, "actor", Now),
            new("fund", second, "actor", Now), new("fund", release, "actor", Now)], []));
        var reduced = TreasuryOverview.Holdings(account, state, activity, current).Rows.Single();
        reduced.Unpledged.Should().Be("1.5");
        reduced.Warning.Should().BeNull();
        var resolved = position with { Security = new(Guid.NewGuid(), "Example", "stock", "USD", default, "ABC") };
        foreach (var changed in new[] { resolved, position with { PositionId = "provider-id" }, position with { Currency = "CAD" } })
        {
            var unverified = TreasuryOverview.Holdings(account, state, activity with { Positions = [changed] }, current).Rows.Single();
            unverified.Unpledged.Should().BeNull();
            unverified.Warning.Should().Contain("earlier pledge");
        }
        TreasuryOverview.Holdings(account, state with { LinkId = Guid.NewGuid() }, activity, current).Rows.Should().BeEmpty();
        TreasuryOverview.Holdings(account, state, activity with { Status = status with { PortfolioComplete = false } }, current)
            .Rows.Should().BeEmpty();
        TreasuryOverview.Holdings(account, state, activity with { Positions = [position, position] }, current)
            .Rows.Should().BeEmpty();
    }

    [Fact]
    public void LedgerDifferenceUsesOnlyTheDedicatedPrincipalAccountAndDateAndLeavesMissingFiguresUnknown()
    {
        var observed = Observation(99m);
        var book = Guid.NewGuid();
        var period = Guid.NewGuid();
        var id = Guid.NewGuid();
        var liability = new LedgerAccount("Loan principal", LedgerAccountType.Liability, FinancialAccountId: "facility-a");
        LedgerJournalEntryRecord Journal(Guid journalId, DateOnly effective, LedgerAccount account, string? node = null) =>
            new(new JournalEntry(journalId, Now, "Draw",
                [
                    new LedgerEntry(Guid.NewGuid(), journalId, Now, new LedgerAccount("Cash", LedgerAccountType.Asset), 100m, 0m, "Draw"),
                    new LedgerEntry(Guid.NewGuid(), journalId, Now, account, 0m, 100m, "Draw")
                    { ChartAccount = node is null ? null : new(node, "revision") }
                ], new JournalEntryMetadata(EffectiveDate: effective)), Guid.NewGuid(), period, null, null, 1, Now);
        var draw = Journal(id, Date, liability);
        var other = Journal(Guid.NewGuid(), Date, liability with { FinancialAccountId = "some-other-loan" });
        var future = Journal(Guid.NewGuid(), Date.AddDays(1), liability);
        var differentBasis = Journal(Guid.NewGuid(), Date, liability) with { AccountingBasis = (AccountingBasisKindDto)333 };
        LedgerEndpoints.ComparePrincipal(observed, book, AccountingBasisKindDto.Primary,
            "Loan principal", "facility-a", [draw, differentBasis]).Should().BeNull();
        LedgerEndpoints.ComparePrincipal(observed, book, AccountingBasisKindDto.Primary,
            "Loan principal", "facility-a", [Journal(id, Date, liability, "node1"),
                Journal(Guid.NewGuid(), Date, liability, "node2")]).Should().BeNull();
        var comparison = LedgerEndpoints.ComparePrincipal(observed, book, AccountingBasisKindDto.Primary, "Loan principal",
            "facility-a", [draw, other, future]);
        comparison!.PostedLiability.Should().Be("100");
        comparison.Difference.Should().Be("-1");
        comparison.Lines.Single().JournalId.Should().Be(id);
        LedgerEndpoints.ComparePrincipal(observed, book, AccountingBasisKindDto.Primary,
            "Loan principal", null, [draw])!.PostedLiability.Should().BeNull();
        LedgerEndpoints.ComparePrincipal(observed with { PrincipalOutstanding = null }, book, AccountingBasisKindDto.Primary,
            "Loan principal", "facility-a", [draw])!.Difference.Should().BeNull();
        LedgerEndpoints.ComparePrincipal(observed, book, AccountingBasisKindDto.Primary,
            "Loan principal", "facility-a", [draw, draw]).Should().BeNull();
        LedgerEndpoints.ComparePrincipal(observed, book, AccountingBasisKindDto.Primary,
            "Cash", null, [draw]).Should().BeNull();
    }
}
