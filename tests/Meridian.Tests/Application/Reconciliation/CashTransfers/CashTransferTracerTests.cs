using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;

namespace Meridian.Tests.Application.Reconciliation.CashTransfers;

/// <summary>
/// A fund moves cash between its own bank and brokers. Each institution reports only its own
/// side, on its own date. Expected values are written out by hand from the scenario.
/// </summary>
public sealed class CashTransferTracerTests
{
    private static readonly Guid Fund = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherFund = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Bank = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Broker = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid SecondBank = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly DateOnly QuarterEnd = new(2026, 6, 30);
    private static readonly DateTimeOffset Generated = new(2026, 7, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Trace_WireLeavesBankBeforeQuarterEndAndReachesBrokerAfter_IsInTransitAndRestoresConsolidatedCash()
    {
        // The fund holds 1,500,000 USD. On 29 June it wires 250,000 from the bank to the broker;
        // the broker credits it on 1 July. At 30 June the bank reports 750,000 and the broker
        // 500,000: the two balances add to 1,250,000 and 250,000 is in neither.
        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 29), -250_000m), BrokerEvent(Broker, new DateOnly(2026, 7, 1), 250_000m, "CSD-1")]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.InTransit);
        transfer.Amount.Should().Be(250_000m);
        transfer.Currency.Should().Be("USD");
        transfer.DaysBetweenLegs.Should().Be(2);
        transfer.Outflow!.FundAccountId.Should().Be(Bank);
        transfer.Outflow.Amount.Should().Be(-250_000m);
        transfer.Outflow.DeclaredTransfer.Should().BeFalse();
        transfer.Inflow!.FundAccountId.Should().Be(Broker);
        transfer.Inflow.DeclaredTransfer.Should().BeTrue();

        var position = result.Positions.Should().ContainSingle().Subject;
        position.InTransit.Should().Be(250_000m);
        position.InTransitCount.Should().Be(1);
        position.ReceivedAhead.Should().BeNull("nothing arrived ahead of its debit, which is not the same as zero");
        position.UnpairedOutflows.Should().BeNull();
        // 1,500,000 held less the 1,250,000 the two balances show is exactly the amount in transit.
        position.InTransit.Should().Be(1_500_000m - (750_000m + 500_000m));
    }

    [Fact]
    public void Trace_BothLegsBeforeTheAsOfDate_IsCompletedAndNothingIsInTransit()
    {
        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 24), -250_000m), BrokerEvent(Broker, new DateOnly(2026, 6, 26), 250_000m, "CSD-1")]);

        result.Transfers.Should().ContainSingle().Which.Status.Should().Be(CashTransferTraceStatus.Completed);
        var position = result.Positions.Should().ContainSingle().Subject;
        position.InTransit.Should().BeNull();
        position.CompletedCount.Should().Be(1);
    }

    [Fact]
    public void Trace_BrokerCreditsBeforeTheBankDebits_IsReceivedAheadNotInTransit()
    {
        // The broker shows the deposit on 30 June; the bank books the debit on 1 July. Adding the
        // two 30 June balances counts the 80,000 twice.
        var result = Trace(
            [BrokerEvent(Broker, new DateOnly(2026, 6, 30), 80_000m, "CSD-1"), BankLine(Bank, new DateOnly(2026, 7, 1), -80_000m)]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.ReceivedAhead);
        transfer.DaysBetweenLegs.Should().Be(-1);
        var position = result.Positions.Should().ContainSingle().Subject;
        position.ReceivedAhead.Should().Be(80_000m);
        position.InTransit.Should().BeNull();
    }

    [Fact]
    public void Trace_EqualAmountsInDifferentCurrencies_AreNotPaired()
    {
        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 24), -10_000m, currency: "EUR"), BrokerEvent(Broker, new DateOnly(2026, 6, 25), 10_000m, "CSD-1")]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.AwaitingEvidence, "the bank's lines stop the day before the deposit");
        transfer.Outflow.Should().BeNull("10,000 EUR leaving the bank is not 10,000 USD arriving at the broker");
        transfer.Currency.Should().Be("USD");
        result.Positions.Should().ContainSingle().Which.Currency.Should().Be("USD");
    }

    [Fact]
    public void Trace_AmountsThatDifferByAFee_AreNotPaired()
    {
        // The bank sent 250,000; the broker credited 249,975 after a wire fee. Not an exact match,
        // so the deposit is reported one-sided for a reviewer to pair by hand.
        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 24), -250_000m), BrokerEvent(Broker, new DateOnly(2026, 6, 25), 249_975m, "CSD-1")]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Outflow.Should().BeNull();
        transfer.Amount.Should().Be(249_975m);
        result.Positions.Should().ContainSingle().Which.UnpairedInflows.Should().Be(249_975m);
    }

    [Fact]
    public void Trace_AccountsOfDifferentFunds_AreNeverPaired()
    {
        var accounts = new[]
        {
            Account(Bank, "Operating bank", "Bank", Fund),
            Account(Broker, "Prime broker", "Brokerage", OtherFund)
        };

        var result = CashTransferTracer.Trace(
            accounts,
            [BankLine(Bank, new DateOnly(2026, 6, 24), -250_000m), BrokerEvent(Broker, new DateOnly(2026, 6, 25), 250_000m, "CSD-1")],
            new CashTransferTraceOptions(QuarterEnd),
            Generated);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.NoCounterpartObserved);
        transfer.FundId.Should().Be(OtherFund);
        transfer.Outflow.Should().BeNull();
    }

    [Fact]
    public void Trace_TwoUntypedBankLines_AreNotATransferOnAmountAlone()
    {
        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 24), -30_000m), BankLine(SecondBank, new DateOnly(2026, 6, 24), 30_000m)]);

        result.Transfers.Should().BeEmpty("neither bank typed its line as a transfer");
        result.Positions.Should().BeEmpty();
    }

    [Fact]
    public void Trace_SameTransferRepeatedBetweenTheSameAccounts_PairsInDateOrder()
    {
        // Weekly 5,000 sweeps, bank to broker, each credited the next day. With a 7-day window
        // every debit could pair with either credit; date order is the only reading.
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 8), -5_000m),
                BankLine(Bank, new DateOnly(2026, 6, 15), -5_000m),
                BrokerEvent(Broker, new DateOnly(2026, 6, 9), 5_000m, "CSD-1"),
                BrokerEvent(Broker, new DateOnly(2026, 6, 16), 5_000m, "CSD-2")
            ],
            windowDays: 7);

        result.Transfers.Should().HaveCount(2);
        result.Transfers.Should().OnlyContain(item => item.Status == CashTransferTraceStatus.Completed && item.DaysBetweenLegs == 1);
        result.Transfers.Select(item => (item.Outflow!.BookingDate, item.Inflow!.BookingDate)).Should().BeEquivalentTo(
            [(new DateOnly(2026, 6, 8), new DateOnly(2026, 6, 9)), (new DateOnly(2026, 6, 15), new DateOnly(2026, 6, 16))]);
        result.Transfers.Should().OnlyContain(item => item.Note.Contains("paired in date order"));
    }

    [Fact]
    public void Trace_TwoBanksCouldHaveFundedOneDeposit_PairsNothingAndReportsItAmbiguous()
    {
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 9), -20_000m),
                BankLine(SecondBank, new DateOnly(2026, 6, 9), -20_000m),
                BrokerEvent(Broker, new DateOnly(2026, 6, 10), 20_000m, "CSD-1")
            ]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.Ambiguous);
        transfer.CandidateCount.Should().Be(2);
        transfer.Outflow.Should().BeNull("neither bank debit was chosen");
        var position = result.Positions.Should().ContainSingle().Subject;
        position.AmbiguousCount.Should().Be(1);
        position.InTransit.Should().BeNull();
        position.UnpairedInflows.Should().BeNull("an ambiguous leg is not counted as unpaired cash");
    }

    [Fact]
    public void Trace_WithdrawalWhoseOtherSideCouldStillArrive_IsAwaitingEvidenceUntilTheBankIsObservedPastTheWindow()
    {
        // 40,000 leaves the broker on 28 June. The bank's lines stop at 27 June.
        var withdrawal = BrokerEvent(Broker, new DateOnly(2026, 6, 28), -40_000m, "CSW-1");
        var awaiting = Trace([withdrawal, BankLine(Bank, new DateOnly(2026, 6, 27), -12.50m)]);

        var open = awaiting.Transfers.Should().ContainSingle().Subject;
        open.Status.Should().Be(CashTransferTraceStatus.AwaitingEvidence);
        open.Inflow.Should().BeNull();
        open.Note.Should().Contain("2026-07-03").And.Contain("2026-06-27");
        var position = awaiting.Positions.Should().ContainSingle().Subject;
        position.UnpairedOutflows.Should().Be(40_000m);
        position.AwaitingEvidenceCount.Should().Be(1);
        position.InTransit.Should().BeNull("a one-sided observation is not confirmed cash in transit");

        // The bank is later observed through 6 July and never shows the credit.
        var settled = Trace([withdrawal, BankLine(Bank, new DateOnly(2026, 7, 6), -12.50m)]);

        settled.Transfers.Should().ContainSingle().Which.Status.Should().Be(CashTransferTraceStatus.NoCounterpartObserved);
        settled.Positions.Should().ContainSingle().Which.AwaitingEvidenceCount.Should().Be(0);
    }

    [Fact]
    public void Trace_AccountWithNoRetainedEvidence_IsNamedAsUncheckedRatherThanTreatedAsEmpty()
    {
        var result = Trace([BrokerEvent(Broker, new DateOnly(2026, 6, 20), 15_000m, "CSD-1")]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.NoCounterpartObserved);
        transfer.Note.Should().Contain("2 accounts of this fund have no recent cash evidence");
        result.Accounts.Single(account => account.FundAccountId == Bank).ObservedThrough.Should().BeNull();
        result.Accounts.Single(account => account.FundAccountId == Broker).ObservedThrough.Should().Be(new DateOnly(2026, 6, 20));
    }

    [Fact]
    public void Trace_MovementWithoutACurrency_IsCountedAndNeverAssumedToBeTheAccountCurrency()
    {
        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 24), -9_000m, currency: " "), BrokerEvent(Broker, new DateOnly(2026, 6, 25), 9_000m, "CSD-1")]);

        result.MovementsWithoutCurrency.Should().Be(1);
        result.Transfers.Should().ContainSingle().Which.Outflow.Should().BeNull();
    }

    [Fact]
    public void Trace_SameMovementInOverlappingDeliveries_IsOneTransfer()
    {
        // The deposit is in the June and the July activity statements; the debit is in two
        // overlapping bank batches, without a bank reference.
        var result = Trace(
            [
                BrokerEvent(Broker, new DateOnly(2026, 6, 25), 60_000m, "CSD-1", group: "imports/july/canonical-evidence.json"),
                BrokerEvent(Broker, new DateOnly(2026, 6, 25), 60_000m, "CSD-1", group: "imports/june/canonical-evidence.json"),
                BankLine(Bank, new DateOnly(2026, 6, 24), -60_000m, group: "batch-1"),
                BankLine(Bank, new DateOnly(2026, 6, 24), -60_000m, group: "batch-2")
            ]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.Completed);
        transfer.Inflow!.Evidence.Should().Be("imports/july/canonical-evidence.json", "the first delivery supplied is the one kept");
        result.Accounts.Single(account => account.FundAccountId == Bank).MovementCount.Should().Be(1);
    }

    [Fact]
    public void Trace_TwoEqualDebitsInsideOneBankBatch_AreTwoMovements()
    {
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 24), -7_500m, group: "batch-1"),
                BankLine(Bank, new DateOnly(2026, 6, 24), -7_500m, group: "batch-1"),
                BrokerEvent(Broker, new DateOnly(2026, 6, 25), 7_500m, "CSD-1"),
                BrokerEvent(Broker, new DateOnly(2026, 6, 25), 7_500m, "CSD-2")
            ]);

        result.Transfers.Should().HaveCount(2).And.OnlyContain(item => item.Status == CashTransferTraceStatus.Completed);
    }

    [Fact]
    public void Trace_BankAccountWithRetainedLines_DoesNotAlsoReadTheSameLinesFromStatementEvidence()
    {
        // The same 45,000 debit reached Meridian as a bank feed line and inside an imported
        // statement. Read twice it would be two candidates for one deposit.
        var fromEvidence = new CashMovementObservation(
            Bank, CashMovementSource.StatementEvidence, "imports/bank/canonical-evidence.json",
            new DateOnly(2026, 6, 24), null, -45_000m, "USD", DeclaredTransfer: false, ExternalId: "NTRY-77");

        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 24), -45_000m, reference: "plaid-tx-1"), fromEvidence, BrokerEvent(Broker, new DateOnly(2026, 6, 25), 45_000m, "CSD-1")]);

        result.Transfers.Should().ContainSingle().Which.Status.Should().Be(CashTransferTraceStatus.Completed);
        var bank = result.Accounts.Single(account => account.FundAccountId == Bank);
        bank.MovementCount.Should().Be(1);
        bank.MovementSource.Should().Be("Bank statement lines");
    }

    [Fact]
    public void Trace_ReferencesOnBothLegs_ReportWhetherTheyAgreeWithoutDecidingThePairing()
    {
        var deposit = BrokerEvent(Broker, new DateOnly(2026, 6, 25), 33_000m, "CSD-1") with { Reference = "WIRE-8841" };

        var agree = Trace([BankLine(Bank, new DateOnly(2026, 6, 24), -33_000m, reference: "wire-8841"), deposit]);
        var differ = Trace([BankLine(Bank, new DateOnly(2026, 6, 24), -33_000m, reference: "WIRE-0001"), deposit]);
        var absent = Trace([BankLine(Bank, new DateOnly(2026, 6, 24), -33_000m), deposit]);

        agree.Transfers.Should().ContainSingle().Which.ReferenceAgrees.Should().BeTrue();
        differ.Transfers.Should().ContainSingle().Which.ReferenceAgrees.Should().BeFalse();
        differ.Transfers.Single().Status.Should().Be(CashTransferTraceStatus.Completed);
        absent.Transfers.Should().ContainSingle().Which.ReferenceAgrees.Should().BeNull();
    }

    [Fact]
    public void Trace_TransfersWhollyAfterTheAsOfDateOrBeforeTheLookback_AreNotListed()
    {
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 7, 1), -1_000m),
                BrokerEvent(Broker, new DateOnly(2026, 7, 2), 1_000m, "CSD-AFTER"),
                BrokerEvent(Broker, new DateOnly(2026, 7, 3), -2_000m, "CSW-AFTER"),
                BankLine(Bank, new DateOnly(2026, 4, 1), -3_000m),
                BrokerEvent(Broker, new DateOnly(2026, 4, 2), 3_000m, "CSD-OLD")
            ]);

        result.FromDate.Should().Be(new DateOnly(2026, 5, 1), "60 days before 30 June");
        result.Transfers.Should().BeEmpty();
    }

    [Fact]
    public void Trace_DepositRetainedByAStatementImportAndByLiveSync_IsOneMovement()
    {
        // The statement connector and live sync each retained the 250,000 deposit, under
        // different ids. Counted twice it would be two credits against one bank debit.
        var fromSync = new CashMovementObservation(
            Broker, CashMovementSource.BrokerageSync, "brokerage-sync", new DateOnly(2026, 7, 1), null, 250_000m, "USD",
            DeclaredTransfer: true, ExternalId: "20260701::sync-id", TypeLabel: "CashDeposit");

        var result = Trace(
            [BrokerEvent(Broker, new DateOnly(2026, 7, 1), 250_000m, "statement-id"), fromSync, BankLine(Bank, new DateOnly(2026, 6, 29), -250_000m)]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.InTransit);
        transfer.Inflow!.Source.Should().Be("Statement import evidence");
        result.Accounts.Single(account => account.FundAccountId == Broker).DeclaredTransferCount.Should().Be(1);
    }

    [Fact]
    public void Trace_DepositRetainedOnlyByLiveSync_IsTracedWithoutAStatementImport()
    {
        var fromSync = new CashMovementObservation(
            Broker, CashMovementSource.BrokerageSync, "brokerage-sync", new DateOnly(2026, 7, 1), null, 250_000m, "USD",
            DeclaredTransfer: true, ExternalId: "20260701::sync-id", TypeLabel: "CashDeposit");

        var result = Trace([fromSync, BankLine(Bank, new DateOnly(2026, 6, 29), -250_000m)]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.InTransit);
        transfer.Inflow!.Source.Should().Be("Brokerage sync");
        transfer.Inflow.Evidence.Should().Be("Brokerage sync activity history");
    }

    [Fact]
    public void Trace_TransferKey_DoesNotChangeWhenTheSameMovementIsLaterReadFromAnotherSourceOrOtherMovementsArrive()
    {
        // A case can be raised against a transfer's key. First the deposit is known only from
        // live sync; later a statement reports it under another id, with the amount written to
        // two decimals, and an unrelated transfer has arrived.
        var fromSync = new CashMovementObservation(
            Broker, CashMovementSource.BrokerageSync, "brokerage-sync", new DateOnly(2026, 7, 1), null, 250_000m, "USD",
            DeclaredTransfer: true, ExternalId: "sync-id", TypeLabel: "CashDeposit");
        var debit = BankLine(Bank, new DateOnly(2026, 6, 29), -250_000m);

        var before = Trace([fromSync, debit]);
        var after = Trace(
            [
                BrokerEvent(Broker, new DateOnly(2026, 7, 1), 250_000.00m, "statement-id"),
                fromSync,
                debit,
                BankLine(Bank, new DateOnly(2026, 6, 2), -1_000m),
                BrokerEvent(Broker, new DateOnly(2026, 6, 3), 1_000m, "other")
            ]);

        var key = before.Transfers.Should().ContainSingle().Subject.TransferKey;
        after.Transfers.Single(transfer => transfer.Amount == 250_000m).TransferKey.Should().Be(key);
        after.Transfers.Select(transfer => transfer.TransferKey).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Trace_SpareDebitOfTheSameAmountInTheSendingAccount_IsNotGuessedAt()
    {
        // 27 June: a 5,000 vendor payment. 29 June: the 5,000 wire to the broker, credited 30 June.
        // The bank does not say which debit was the wire, so neither is chosen.
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 27), -5_000m),
                BankLine(Bank, new DateOnly(2026, 6, 29), -5_000m),
                BrokerEvent(Broker, new DateOnly(2026, 6, 30), 5_000m, "CSD-1")
            ]);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.Ambiguous);
        transfer.CandidateCount.Should().Be(2);
        transfer.Outflow.Should().BeNull();
    }

    [Fact]
    public void Trace_SpareDebitAroundPeriodEnd_DoesNotInventCashInTransit()
    {
        // The real wire left on 1 July, after the as-of date. Pairing the deposit with the earlier
        // 29 June payment would report 5,000 in transit at 30 June that was never in transit.
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 29), -5_000m),
                BankLine(Bank, new DateOnly(2026, 7, 1), -5_000m),
                BrokerEvent(Broker, new DateOnly(2026, 7, 2), 5_000m, "CSD-1")
            ]);

        result.Transfers.Should().NotContain(item => item.Status == CashTransferTraceStatus.InTransit);
        result.Positions.Should().NotContain(position => position.InTransit != null);
    }

    [Fact]
    public void Trace_BankLinesSharingAFreeTextReference_AreSeparateMovements()
    {
        // Both sweeps carry the bank's reference "SWEEP". They are two debits, a week apart.
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 22), -9_000m, reference: "SWEEP"),
                BankLine(Bank, new DateOnly(2026, 6, 29), -9_000m, reference: "SWEEP"),
                BrokerEvent(Broker, new DateOnly(2026, 6, 23), 9_000m, "CSD-1"),
                BrokerEvent(Broker, new DateOnly(2026, 7, 1), 9_000m, "CSD-2")
            ]);

        result.Transfers.Select(item => item.Status).Should().BeEquivalentTo(
            [CashTransferTraceStatus.Completed, CashTransferTraceStatus.InTransit]);
        result.Positions.Should().ContainSingle().Which.InTransit.Should().Be(9_000m);
    }

    [Theory]
    [InlineData(0, "USD", 25)]
    [InlineData(10_000, " ", 25)]
    [InlineData(10_000, "USD", 1)]
    public void Trace_EventRestatedInANewerDelivery_DoesNotLeaveItsOlderCopyToBePaired(int restatedAmount, string restatedCurrency, int restatedDay)
    {
        // The newest statement (supplied first) restates CSD-1: voided to zero, without a
        // currency, or moved to 1 June. The June copy of 10,000 on 25 June is superseded.
        var newest = BrokerEvent(Broker, new DateOnly(2026, 6, restatedDay), restatedAmount, "CSD-1", group: "imports/july/canonical-evidence.json")
            with
        { Currency = restatedCurrency };
        var older = BrokerEvent(Broker, new DateOnly(2026, 6, 25), 10_000m, "CSD-1", group: "imports/june/canonical-evidence.json");

        var result = Trace([newest, older, BankLine(Bank, new DateOnly(2026, 6, 24), -10_000m)]);

        result.Transfers.Should().NotContain(item => item.Status == CashTransferTraceStatus.Completed);
        result.Transfers.Should().NotContain(item => item.Inflow != null && item.Inflow.BookingDate == new DateOnly(2026, 6, 25));
    }

    [Fact]
    public void Trace_DebitHeldOnlyInAnImportedStatement_IsStillReadWhenTheAccountAlsoHasFeedLines()
    {
        // The feed delivered one small line on 10 June; the 250,000 wire is only in the imported
        // month-end statement.
        var fromStatement = new CashMovementObservation(
            Bank, CashMovementSource.StatementEvidence, "imports/bank/canonical-evidence.json",
            new DateOnly(2026, 6, 29), null, -250_000m, "USD", DeclaredTransfer: false, ExternalId: "NTRY-9");

        var result = Trace(
            [BankLine(Bank, new DateOnly(2026, 6, 10), -100m), fromStatement, BrokerEvent(Broker, new DateOnly(2026, 7, 1), 250_000m, "CSD-1")]);

        result.Transfers.Should().ContainSingle().Which.Status.Should().Be(CashTransferTraceStatus.InTransit);
        result.Positions.Should().ContainSingle().Which.InTransit.Should().Be(250_000m);
    }

    [Fact]
    public void Trace_AccountHoldingATypedEventAndAnUntypedLineForOneMovement_CountsItOnce()
    {
        // A journal of 30,000 between two brokers. Each broker reports a typed event, and each
        // also has the same movement as an untyped line. One transfer, 30,000, not two.
        var secondBroker = SecondBank;
        var result = Trace(
            [
                BrokerEvent(Broker, new DateOnly(2026, 6, 29), -30_000m, "JNL-OUT"),
                BankLine(Broker, new DateOnly(2026, 6, 29), -30_000m, reference: "line-out"),
                BrokerEvent(secondBroker, new DateOnly(2026, 7, 1), 30_000m, "JNL-IN"),
                BankLine(secondBroker, new DateOnly(2026, 7, 1), 30_000m, reference: "line-in")
            ]);

        result.Transfers.Should().ContainSingle().Which.Status.Should().Be(CashTransferTraceStatus.InTransit);
        result.Positions.Should().ContainSingle().Which.InTransit.Should().Be(30_000m);
    }

    [Theory]
    [InlineData(5, CashTransferTraceStatus.Completed)]
    [InlineData(6, CashTransferTraceStatus.NoCounterpartObserved)]
    public void Trace_LegsExactlyAtAndJustPastTheWindow(int daysApart, CashTransferTraceStatus expected)
    {
        var sent = new DateOnly(2026, 6, 10);
        var result = Trace(
            [
                BankLine(Bank, sent, -1_000m),
                BrokerEvent(Broker, sent.AddDays(daysApart), 1_000m, "CSD-1"),
                // Later bank activity, so the bank is observed well past the window.
                BankLine(Bank, new DateOnly(2026, 6, 28), -1m)
            ]);

        result.Transfers.Should().ContainSingle().Which.Status.Should().Be(expected);
    }

    [Fact]
    public void Trace_TransfersInTwoCurrencies_AreTwoPositionsNeverOneSum()
    {
        var result = Trace(
            [
                BankLine(Bank, new DateOnly(2026, 6, 29), -250_000m),
                BrokerEvent(Broker, new DateOnly(2026, 7, 1), 250_000m, "CSD-USD"),
                BankLine(Bank, new DateOnly(2026, 6, 30), -40_000m, currency: "eur"),
                BrokerEvent(Broker, new DateOnly(2026, 7, 2), 40_000m, "CSD-EUR") with { Currency = "EUR" }
            ]);

        result.Positions.Select(position => (position.Currency, position.InTransit)).Should().Equal(
            ("EUR", 40_000m), ("USD", 250_000m));
    }

    [Fact]
    public void Trace_AccountLastObservedLongAgo_DoesNotHoldEveryTransferOpen()
    {
        // The reserve account's last statement is from December 2025. A June deposit cannot wait
        // on it forever; it is named as unchecked instead.
        var accounts = new[]
        {
            Account(Broker, "Prime broker", "Brokerage", Fund),
            Account(SecondBank, "Reserve bank", "Bank", Fund) with { ObservedThrough = new DateOnly(2025, 12, 1) }
        };

        var result = CashTransferTracer.Trace(
            accounts, [BrokerEvent(Broker, new DateOnly(2026, 6, 20), 15_000m, "CSD-1")], new CashTransferTraceOptions(QuarterEnd), Generated);

        var transfer = result.Transfers.Should().ContainSingle().Subject;
        transfer.Status.Should().Be(CashTransferTraceStatus.NoCounterpartObserved);
        transfer.Note.Should().Contain("1 account of this fund has no recent cash evidence");
        result.Accounts.Single(account => account.FundAccountId == SecondBank).ObservedThrough.Should().Be(new DateOnly(2025, 12, 1));
    }

    [Theory]
    [InlineData(1, 1, 5)]
    [InlineData(9999, 12, 31)]
    public void Trace_AsOfDateOutsideTheSupportedRange_IsRefused(int year, int month, int day)
    {
        var act = () => CashTransferTracer.Trace([], [], new CashTransferTraceOptions(new DateOnly(year, month, day)), Generated);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(31, 60)]
    [InlineData(5, 0)]
    [InlineData(5, 367)]
    public void Trace_WindowOrLookbackOutOfRange_IsRefused(int windowDays, int lookbackDays)
    {
        var act = () => CashTransferTracer.Trace([], [], new CashTransferTraceOptions(QuarterEnd, windowDays, lookbackDays), Generated);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static CashTransferTraceDto Trace(IReadOnlyList<CashMovementObservation> movements, int windowDays = 5)
        => CashTransferTracer.Trace(
            [
                Account(Bank, "Operating bank", "Bank", Fund),
                Account(Broker, "Prime broker", "Brokerage", Fund),
                Account(SecondBank, "Reserve bank", "Bank", Fund)
            ],
            movements,
            new CashTransferTraceOptions(QuarterEnd, windowDays),
            Generated);

    private static CashTransferTraceAccount Account(Guid id, string name, string type, Guid fund)
        => new(id, fund, name, type, Institution: null);

    private static CashMovementObservation BankLine(
        Guid account, DateOnly date, decimal amount, string currency = "USD", string? reference = null, string group = "batch-1")
        => new(account, CashMovementSource.BankStatementLines, group, date, date, amount, currency,
            DeclaredTransfer: false, ExternalId: reference, Reference: reference);

    private static CashMovementObservation BrokerEvent(
        Guid account, DateOnly date, decimal amount, string eventId, string group = "imports/broker/canonical-evidence.json")
        => new(account, CashMovementSource.StatementEvidence, group, date, null, amount, "USD",
            DeclaredTransfer: true, ExternalId: eventId, TypeLabel: amount > 0m ? "CashDeposit" : "CashWithdrawal");
}
