using System.Text.Json;
using FluentAssertions;
using Meridian.Ui.Shared.Services.InvestmentReview;
using Xunit;

namespace Meridian.Tests.InvestmentReview;

public partial class ProjectionTests
{
    private static DatedFact<T> Dated<T>(string id, T value, DateOnly? date = null) =>
        new(id, 1, null, date ?? Date, Known, false, value);

    private static InvestorHistory CapitalEvidence(string investor)
    {
        var fund = Fund(Payment(70));
        return new([Dated("agreement", new InvestorTerms(investor, "contract", "1", 1000, 100, null), Date.AddYears(-1))],
            fund.Notices.Select(x => Dated(x.Id, x, x.Issued)).ToArray(),
            fund.Movements.Select(x => Dated(x.Id, x, x.Day)).ToArray());
    }

    private static Review Historical(object input, object history, string family, int hours = 0)
    {
        var snapshot = Snapshot(input, family) with { Known = Known.AddHours(hours) };
        var facts = new ReviewedHistory(snapshot, default).Resolve(JsonSerializer.SerializeToElement(history));
        return Review.Calculate(snapshot with { Facts = facts }, default);
    }

    [Fact]
    public void RecordOwnershipSurvivesSaleAndFixingCorrectionsRespectCutoff()
    {
        var start = Date.AddMonths(-3);
        var series = Series with { Start = start, Transition = start, Index = "index", Cap = .1m };
        var observation = Dated("obs", new RateObservation("index", start, .06m), start);
        var corrected = observation with { Revision = 2, Replaces = 1, Known = Known.AddHours(1), Value = observation.Value with { Rate = .08m } };
        var period = new DividendPeriod("q", Date.AddDays(-3), Date.AddDays(-4), null, 10000, true, .2m, .1m, "cash", Date, 100, null);
        var history = new PreferredHistory([
            Dated("buy", new ShareTrade(start, 10000), start),
            Dated("sale", new ShareTrade(Date.AddDays(-1), -10000), Date.AddDays(-2))],
            [corrected, observation, corrected], [Dated("q", period, start.AddMonths(3))], []);
        foreach (var hour in new[] { 0, 1, 0 })
            Check(Historical(series, history, "E", hour), ("Underlying", "0"), ("Bank cash", "900"),
                ("Holder unpaid", "1000"), ("Undeclared", hour == 0 ? "0.175" : "0.3"));
        var missing = history with { Observations = [] };
        Check(Historical(series, missing, "E"), ("Undeclared", "Missing evidence"), ("Gross", "1000"));
    }

    [Fact]
    public void ElectedSalesRoundInOrderAndFinalDisposalReceivesResidual()
    {
        var inception = Date.AddMonths(-5);
        var lot = Lot with
        {
            Units = 6,
            Redemption = 105,
            Coupon = 0,
            ApprovedCleanOpening = null,
            RecordedCost = null,
            RecordedFair = null,
            RemainingCleanMark = null
        };
        var election = Dated("book", new BookElection("effective", "overlay", 100, inception, "illustrative-v1", "lot1", 67, null), inception);
        var first = Dated("z", new LotSale("lot1", Date.AddDays(2), 1, 20, 1, 0, 1));
        var second = Dated("a", first.Value with { Sequence = 2 });
        var history = new BookHistory([election], [second, first, first], []);
        Check(Historical(lot, history, "F"), ("Closing cost", "66.66"), ("Disposed basis", "-33.34"), ("Sold accrued", "2"));
        var final = Dated("close", new LotSale("lot1", Date, 4, 80, 0, 0, 3));
        Check(Historical(lot, history with { Sales = [second, final, first] }, "F"), ("Closing cost", "0"), ("Disposed basis", "-100"));
        Action ambiguity = () => Historical(lot, history with { Sales = [first, second with { Value = first.Value }] }, "F");
        ambiguity.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void CorrectedReceiptCanMoveBeyondDateWithoutMovingEscrowExpense()
    {
        var payment = Dated("cash", new Receipt("cash", Date, 700, 0, 0, 500, 200, 0));
        var moved = payment with
        {
            Revision = 2,
            Replaces = 1,
            Known = Known.AddHours(1),
            Effective = Date.AddDays(1),
            Value = payment.Value with { Day = Date.AddDays(1) }
        };
        var history = new LoanHistory([moved, payment], [Dated("tax", new EscrowExpense("tax", 100))]);
        var loan = Loan with { OpeningEscrow = 500 };
        Check(Historical(loan, history, "G"), ("Principal", "1199500"), ("Escrow", "600"));
        Check(Historical(loan, history, "G", 1), ("Principal", "1200000"), ("Escrow", "400"));
        Check(Historical(loan, history, "G"), ("Principal", "1199500"), ("Escrow", "600"));
    }

    [Fact]
    public void CommitmentAmendmentAndTransferRespectInvestorWindow()
    {
        var fund = Fund() with { Investor = Scope.Entity, Notices = [], Movements = [] };
        var history = CapitalEvidence(Scope.Entity);
        var first = history.Agreements.Single();
        var change = first with
        {
            Revision = 2,
            Replaces = 1,
            Known = Known.AddHours(1),
            Effective = Date,
            Prospective = true,
            Value = first.Value with { Commitment = 1200 }
        };
        var amended = history with { Agreements = [change, first] };
        Check(Historical(fund, amended, "H"), ("Uncalled", "580"));
        Check(Historical(fund, amended, "H", 1), ("Uncalled", "780"));
        var expired = first with { Value = first.Value with { TransferredOut = Date } };
        Action read = () => Historical(fund, amended with { Agreements = [expired] }, "H");
        read.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void DeliveredSaleAndReversedClaimsAreNotDeductedAgain()
    {
        var pool = Pool() with { Settled = 8000, Deliverable = null };
        var delivered = Dated("sale", new DeliveryClaim(Pledge with { Kind = "sale", Transaction = "sale" }, Date));
        var claim = Dated("lien", new DeliveryClaim(Pledge, null));
        var reversal = claim with { Reversed = true, Revision = 2, Replaces = 1, Known = Known.AddHours(1) };
        var history = new CustodyHistory([delivered, reversal, claim, claim], [Dated("option", new CoverTerms(150, true))]);
        Check(Historical(pool, history, "K"), ("sale free", "6000"), ("Additional calls", "40"));
        Check(Historical(pool, history, "K", 1), ("sale free", "8000"), ("Additional calls", "53"));
        Action conflict = () => Historical(pool, history with { Claims = [claim, claim with { Value = delivered.Value }] }, "K");
        conflict.Should().Throw<InvalidDataException>();
        Action missing = () => Historical(pool, history with { Claims = [reversal] }, "K", 1);
        missing.Should().Throw<InvalidDataException>();
    }
}
