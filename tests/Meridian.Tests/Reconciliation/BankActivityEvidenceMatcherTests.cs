using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Reconciliation;

public sealed class BankActivityEvidenceMatcherTests
{
    private static readonly DateOnly Date = new(2026, 5, 21);
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly string Source = Sha256Digest.ComputeUtf8("bank-test-statement");
    private static readonly CanonicalStatementImport Import = new("run", "bank", Date, DateTimeOffset.UnixEpoch,
        "example.csv", Source, 1, 1)
    {
        FundAccountId = Account.ToString("D"),
        ExternalAccountId = "account",
        StatementPeriodStart = Date.AddDays(-7),
        StatementPeriodEnd = Date.AddDays(7)
    };

    private static BankStatementMovement Movement(int ordinal, decimal amount, string? external = null, string? reference = null) =>
        new(ordinal, Guid.NewGuid(), Date, Date, amount, external, reference);

    private static BookedBankActivity Booked(string id, decimal amount) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, Date, amount, id);

    private static InternalLedgerTransaction Journal(string id, decimal amount, string? external = null) =>
        new(id, external, "account", null, "USD", Date, Date, "Deposit", 0m, amount, "internal:journal:" + id)
        { LedgerEntryIds = [Guid.NewGuid()] };

    private static StatementBankActivity Bank(BankStatementMovement[] movements, params BookedBankActivity[] feed) =>
        new(Account, "USD", Source, Guid.NewGuid(), Guid.NewGuid(), 2, Date, true, true, movements, feed);

    private static StatementRunMatchResult Match(StatementBankActivity bank, InternalLedgerTransaction[] ledger,
        StatementToleranceProfile? policy = null, CanonicalStatementImport? import = null,
        IReconciliationFxRateProvider? rates = null, string activity = "Deposit",
        StatementMatcherRevision revision = StatementMatcherRevision.Current)
    {
        var rows = bank.Movements.Select(m => new CanonicalStatementRow("run", m.Ordinal, "account", "", 0m, 0m, m.Amount,
            activity, m.Date, "raw")
        { SettlementDate = m.ValueDate, ExternalTransactionId = m.ExternalId }).ToArray();
        return StatementRunMatcher.Match(import ?? Import, rows,
            new InternalReconciliationPopulations([], [], ledger) { BankActivity = bank },
            policy ?? StatementToleranceProfile.Default, rates ?? IdentityReconciliationFxRateProvider.Instance, "USD", DateTimeOffset.UnixEpoch,
            revision);
    }

    [Theory]
    [InlineData("  bank_fee  ", "Monthly charge", -1, "Bank fee", "fee", false)]
    [InlineData("INT", "Interest credit", 1, "Interest income", "interest", false)]
    [InlineData("Interest", null, -1, "Interest expense", "interest", false)]
    [InlineData("fee", "Interest expense", -1, "Unclassified", "conflict", true)]
    [InlineData("fee", "fee reversal", -1, "Reversal", "reversal", true)]
    [InlineData("INT", "Reversal:\tprior credit", -1, "Reversal", "reversal", true)]
    [InlineData("fee", "(REFUND)", -1, "Reversal", "reversal", true)]
    [InlineData("fee", null, 1, "Unclassified", "direction", true)]
    [InlineData("INTEREST EXPENSE", null, 1, "Unclassified", "direction", true)]
    [InlineData("fee", "fee", 0, "Unclassified", "zero", true)]
    [InlineData("transaction", "Monthly maintenance fee", -1, "Bank fee", "description", true)]
    [InlineData("transaction", "coffee shop", -1, "Unclassified", "unknown", true)]
    [InlineData("XFER", "payroll", -1, "Transfer", "transfer", true)]
    [InlineData("deposit", "cash", 1, "Deposit", "settlement", true)]
    [InlineData("payment", "car", -1, "Payment", "settlement", true)]
    [InlineData("DIV", "cash", 1, "Dividend", "instrument", true)]
    public void ClassificationRequiresSpecificConsistentEvidence(string code, string? memo, int amount,
        string category, string rule, bool review)
    {
        var movement = Movement(1, amount) with { Description = memo, TransactionType = code };
        var row = new CanonicalStatementRow("run", 1, "account", "", 0, 0, amount, code, Date, "raw");
        var result = BankMovementClassifier.Classify(row, movement, "Confirmed");
        result.Category.Should().Be(category);
        result.ReviewRequired.Should().Be(review);
        result.Rule.Should().Be($"bank-class-{rule}-v1");
        result.Reason.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void AlternateMappingsAndInvestmentAmountsCannotSupplySimpleBankClassifications()
    {
        var movement = Movement(1, -20m) with { TransactionType = "payment" };
        var row = new CanonicalStatementRow("run", 1, "account", "", 0, 0, -20, "fee", Date, "raw");
        BankMovementClassifier.Classify(row, movement, "Confirmed").Rule.Should().Be("bank-class-source-v1");
        BankMovementClassifier.Classify(row, movement with { TransactionType = null }, "Confirmed").ReviewRequired.Should().BeTrue();
        foreach (var complex in new[] { row with { AccruedInterest = 5m }, row with { MarketValue = 5m } })
            BankMovementClassifier.Classify(complex, movement with { TransactionType = "fee" }, "Confirmed")
                .Rule.Should().Be("bank-class-components-v1");
    }

    [Fact]
    public void ClassificationsFollowEachSourceLineAcrossMatchesAndBreaksWithoutRetainingMemos()
    {
        var movement = Movement(1, -9007199254740992.123456m, "known") with { Description = "private text", TransactionType = "fee" };
        var other = Movement(2, -2m, "missing") with { TransactionType = "fee" };
        var bank = Bank([other, movement], Booked("known", movement.Amount), Booked("extra", 5m));
        var result = Match(bank, [Journal("posted", movement.Amount, "known") with { TransactionType = "fee" }], activity: "fee");
        var matched = result.GroupAllocations.Single().Value.BankActivity!;
        var item = matched.Classifications!.Single();
        item.LineId.Should().Be(movement.LineId);
        item.Amount.Should().Be("-9007199254740992.123456");
        item.ReviewRequired.Should().BeFalse();
        var breaks = result.Breaks.Select(b => b.EngineResult.BankActivity!).ToArray();
        var missing = breaks.Single(b => b.StatementLineIds.Contains(other.LineId)).Classifications!.Single();
        missing.ReviewRequired.Should().BeTrue();
        missing.Rule.Should().Be("bank-class-uncorroborated-v1");
        breaks.Single(b => b.Status == "FeedOnly").Classifications.Should().BeNull();
        JsonSerializer.Serialize(matched).Should().NotContain("private text");
        JsonSerializer.Serialize(bank).Should().NotContain("private text");
        var legacy = JsonSerializer.Serialize(matched with { Classifications = null });
        legacy.Should().NotContain("Classifications");
        JsonSerializer.Serialize(JsonSerializer.Deserialize<BankActivityMatchEvidence>(legacy)).Should().Be(legacy);
        (bank with { Movements = [other, movement with { Description = null, TransactionType = null }] })
            .Digest.Should().Be(bank.Digest);
    }

    [Fact]
    public void ProviderIdentityPrecedesAmountAndRetainsThreeIndependentSources()
    {
        var known = Movement(1, -100.000001m, "known");
        var second = Movement(2, -100.000001m, "second");
        var credited = Booked("known", known.Amount);
        var other = Booked("different", second.Amount);
        var bank = Bank([second, known], other, credited);
        var journal = Journal("a", known.Amount, "known");
        var books = new[] { journal, Journal("b", known.Amount, "second") };
        var result = Match(bank, books);
        result.Breaks.Should().BeEmpty();
        result.MatchCount.Should().Be(2);
        var allocations = result.GroupAllocations.Values.ToArray();
        var proof = allocations.Single(m => m.BankActivity!.StatementLineIds.Contains(known.LineId)).BankActivity!;
        proof.Rule.Should().Be("bank-transaction-id-v1");
        proof.StatementBatchId.Should().Be(bank.BatchId);
        proof.StatementReceiptId.Should().Be(bank.ReceiptId);
        proof.Feed.Single().ReceiptId.Should().Be(credited.ReceiptId);
        proof.Feed.Single().Amount.Should().Be("-100.000001");
        proof.LedgerEntryIds.Should().Equal(journal.LedgerEntryIds);
        allocations.SelectMany(m => m.LedgerAllocations).Should().HaveCount(2);
        allocations.SelectMany(m => m.BankActivity!.Feed).Select(row => row.LineId)
            .Should().BeEquivalentTo(new[] { other.LineId, credited.LineId });
        var shuffled = Match(bank with { Movements = [known, second], Booked = [credited, other] }, books.Reverse().ToArray());
        JsonSerializer.Serialize(shuffled.GroupAllocations).Should().Be(JsonSerializer.Serialize(result.GroupAllocations));
    }

    [Fact]
    public void AReferenceClaimCannotFallBackToUnrelatedCashAfterAStrongerClaimWins()
    {
        var strong = Movement(1, 20, "direct");
        var indirect = Movement(2, 20, "second", "DIRECT");
        var bank = Bank([strong, indirect], Booked("direct", 20), Booked("other", 20));
        var result = Match(bank, [Journal("a", 20, "direct"), Journal("b", 20, "second")]);
        result.MatchCount.Should().Be(1);
        result.GroupAllocations.Single().Value.BankActivity!.StatementLineIds.Should().Equal(strong.LineId);
        result.Breaks.Should().Contain(b => b.Record.BreakCode == "BANK_ACTIVITY_AMBIGUOUS" && b.StatementRow != null);
        result.Breaks.Should().Contain(b => b.Record.BreakCode == "BANK_ACTIVITY_FEED_ONLY");
    }

    [Fact]
    public void AHighVolumeDateIsNotTruncatedIntoASingleMatch()
    {
        var movements = Enumerable.Range(1, 5000).Select(i => Movement(i, 10)).ToArray();
        var booked = Enumerable.Range(1, 5000).Select(i => Booked(i.ToString(), 10)).ToArray();
        var claims = new BankActivityAssignment(Bank(movements, booked), StatementToleranceProfile.Default,
            Import.StatementPeriodStart, Import.StatementPeriodEnd, BusinessDayAccountingCalendar.Default);
        claims.For(movements[0]).Status.Should().Be("Ambiguous");
        claims.For(movements[^1]).Count.Should().Be(5000);
        claims.Unallocated().Should().HaveCount(5000);
        claims.Contested(booked[^1].LineId).Should().BeTrue();
    }

    [Fact]
    public void ForeignJournalCannotBecomeEligibleForManualAllocationAtAnEquivalentConvertedAmount()
    {
        var bank = Bank([Movement(1, 100)], Booked("payment", 100));
        var foreign = Journal("foreign", 80) with
        {
            Currency = "EUR",
            TradeDate = Date.AddDays(-6),
            SettlementDate = Date.AddDays(-6)
        };
        var rates = new TableReconciliationFxRateProvider([new("EUR", "USD", 1.25m, Date.AddDays(-7))]);
        var result = Match(bank, [foreign], rates: rates);
        result.MatchCount.Should().Be(0);
        var conflict = result.Breaks.Single(item => item.MatchEvidence.LedgerAllocations.Count != 0);
        conflict.Record.BreakCode.Should().Be("BANK_ACTIVITY_CURRENCY");
        var allocation = conflict.MatchEvidence.LedgerAllocations.Single();
        allocation.Amount.Should().Be("80");
        allocation.Currency.Should().Be("EUR");
        conflict.MatchEvidence.BankActivity!.Status.Should().Be("CurrencyConflict");
    }

    [Fact]
    public void EarlierBookingCannotConsumeAnInPeriodPaymentThroughItsValueDate()
    {
        var previous = Movement(1, 10, "payment") with { Date = Import.StatementPeriodStart.AddDays(-1) };
        var payment = Booked("payment", 10);
        var eligible = Movement(2, 10, "current");
        var bank = Bank([previous, eligible], payment);
        var result = Match(bank, [Journal("journal", 10, "current")]);
        var earlier = result.Breaks.Single(b => b.MatchEvidence.BankActivity!.StatementLineIds.Contains(previous.LineId));
        earlier.MatchEvidence.BankActivity!.Status.Should().Be("DateConflict");
        earlier.MatchEvidence.BankActivity.Feed.Should().BeEmpty();
        result.GroupAllocations.Values.Single().BankActivity!.Feed.Single().LineId.Should().Be(payment.LineId);
        Match(bank with { Movements = [previous] }, []).Breaks.Should()
            .Contain(b => b.MatchEvidence.BankActivity!.Status == "FeedOnly");
    }

    [Fact]
    public void SameIdentifierWithConflictingAmountDoesNotFallBackToAnotherPayment()
    {
        var bank = Bank([Movement(1, 50, "wire")], Booked("wire", 49.999999m), Booked("other", 50));
        var result = Match(bank, [Journal("a", 50, "wire")]);
        result.MatchCount.Should().Be(0);
        var conflict = result.Breaks.Single(b => b.Record.BreakCode == "BANK_ACTIVITY_AMOUNT");
        conflict.Record.Delta.Should().Be(0.000001m);
        conflict.Record.ToleranceBreached.Should().BeTrue();
        conflict.MatchEvidence.LedgerAllocations.Should().ContainSingle();
        conflict.MatchEvidence.BankActivity!.Residual.Should().Be("0.000001");
        var orphan = result.Breaks.Single(b => b.Record.BreakCode == "BANK_ACTIVITY_FEED_ONLY");
        orphan.MatchEvidence.BankActivity!.Feed.Single().LineId.Should().Be(bank.Booked[1].LineId);
        orphan.MatchEvidence.SourceAllocations.Should().BeEmpty();
        orphan.MatchEvidence.LedgerAllocations.Should().BeEmpty();
    }

    [Fact]
    public void ReferenceUsesBookingOrValueDateAndRequiresExplicitToleranceForOtherDates()
    {
        var source = Movement(1, 50, reference: "  wire ") with { ValueDate = Date.AddDays(2) };
        var feed = Booked("WIRE", 50) with { Date = source.ValueDate };
        var books = new[] { Journal("a", 50) with { SettlementDate = source.ValueDate } };
        var proof = Match(Bank([source], feed), books).GroupAllocations.Single().Value.BankActivity!;
        proof.Rule.Should().Be("bank-reference-v1");
        var shifted = Bank([source], feed with { Date = Date.AddDays(3) });
        Match(shifted, books).Breaks.Single().Record.BreakCode.Should().Be("BANK_ACTIVITY_DATE");
        var policy = StatementToleranceProfile.Default with
        {
            TransactionRules = [new("one-day", 0m, TimeSpan.FromDays(1), 0m)]
        };
        Match(shifted, books, policy).MatchCount.Should().Be(1);
    }

    [Theory]
    [InlineData(null)] // found by amount and date
    [InlineData("wire")] // found by reference, then checked against the window
    public void AFridayLineMatchesAMondayFeedMovementWithinOneBusinessDay(string? reference)
    {
        var friday = Date.AddDays(1);
        var source = Movement(1, 50, reference: reference) with { Date = friday, ValueDate = friday };
        var books = new[] { Journal("a", 50) with { TradeDate = friday, SettlementDate = friday } };
        var policy = StatementToleranceProfile.Default with
        {
            TransactionRules = [new("one-day", 0m, TimeSpan.FromDays(1), 0m)]
        };
        StatementBankActivity Paid(int days) => Bank([source], Booked("WIRE", 50) with { Date = friday.AddDays(days) });

        friday.DayOfWeek.Should().Be(DayOfWeek.Friday);
        Match(Paid(3), books, policy).MatchCount.Should().Be(1);
        Match(Paid(4), books, policy).MatchCount.Should().Be(0, "Tuesday is two business days later");
        Match(Paid(-2), books, policy).MatchCount.Should().Be(0, "Wednesday is two business days earlier");
        Match(Paid(3), books).MatchCount.Should().Be(0, "the default profile allows no other date");
        Match(Paid(3), books, policy, revision: StatementMatcherRevision.V6).MatchCount
            .Should().Be(0, "runs retained under v6 replay with calendar-day windows");
    }

    [Fact]
    public void DateIndexSelectsExactlyTheRowsInsideTheWindow()
    {
        var start = Import.StatementPeriodStart;
        var rows = Enumerable.Range(0, 15).Select(day => Booked($"d{day}", 10) with { Date = start.AddDays(day) }).ToArray();
        var index = new BankActivityDateIndex(rows);
        foreach (var calendar in new IAccountingCalendar?[] { null, BusinessDayAccountingCalendar.Default })
            foreach (var days in new[] { 0, 1, 2, 4 })
                foreach (var booked in rows)
                    foreach (var valued in rows)
                    {
                        var window = new BankActivityWindow(days, calendar);
                        var movement = Movement(1, 10) with { Date = booked.Date, ValueDate = valued.Date };
                        index.Candidates(movement, window, rows.Length, out var count).Should().Equal(rows.Where(row =>
                            window.Contains(movement.Date, row.Date) || window.Contains(movement.ValueDate, row.Date)));
                        count.Should().BePositive();
                    }
    }

    [Fact]
    public void IndependentUniqueSplitsRetainEveryLegOnce()
    {
        var bank = Bank([Movement(1, -1000)], Booked("a", -600), Booked("b", -400));
        var books = new[] { Journal("a", -700), Journal("b", -300) };
        var result = Match(bank, books);
        result.Breaks.Should().BeEmpty();
        var match = result.GroupAllocations.Single().Value;
        match.BankActivity!.Rule.Should().Be("bank-split-v1");
        match.BankActivity.Feed.Should().HaveCount(2);
        match.BankActivity.Residual.Should().Be("0");
        match.BankActivity.LedgerEntryIds.Should().BeEquivalentTo(books.SelectMany(b => b.LedgerEntryIds));
        match.LedgerAllocations.Should().HaveCount(2);
        match.Residuals.Single(r => r.Measure == "Net amount").LedgerTotal.Should().Be("-1000");
    }

    [Fact]
    public void CompetingSplitsAndSharedLegsRemainReviewableInEitherInputOrder()
    {
        var first = Movement(1, 100, "one");
        var second = Movement(2, 90, "two");
        var feed = new[] { Booked("a", 60), Booked("b", 40), Booked("c", 30) };
        var books = new[] { Journal("first", 100, "one"), Journal("second", 90, "two") };
        var bank = Bank([first, second], feed);
        foreach (var input in new[] { bank, bank with { Movements = [second, first], Booked = feed.Reverse().ToArray() } })
        {
            var result = Match(input, books);
            result.MatchCount.Should().Be(0);
            result.Breaks.Where(b => b.StatementRow is not null).Should().HaveCount(2)
                .And.OnlyContain(b => b.Record.BreakCode == "BANK_ACTIVITY_AMBIGUOUS");
            result.Breaks.SelectMany(b => b.MatchEvidence.BankActivity!.Feed).Select(row => row.LineId)
                .Should().BeEquivalentTo(feed.Select(r => r.LineId));
        }
    }

    [Fact]
    public void AmbiguousCashAndOffsettingLegsCannotCreateAnAutomaticMatch()
    {
        var statement = Movement(1, 100);
        var books = new[] { Journal("book", 100) };
        foreach (var bank in new[]
        {
            Bank([statement], Booked("a", 100), Booked("b", 100)),
            Bank([statement], Booked("a", 60), Booked("b", 40), Booked("c", 40)),
            Bank([statement], Booked("a", 110), Booked("b", -10)),
            Bank([statement], Enumerable.Range(1, 25).Select(i => Booked(i.ToString(), 50)).ToArray())
        })
            Match(bank, books).MatchCount.Should().Be(0);
    }

    [Fact]
    public void NoFeedIsDistinctFromAMissingPayment_AndNoBankRecordCanReplaceALedgerEntry()
    {
        var movement = Movement(1, 15);
        var bank = Bank([movement]);
        var journal = new[] { Journal("journal", 15) };
        Match(bank with { FeedConnected = false }, journal).GroupAllocations.Single().Value.BankActivity!
            .Status.Should().Be("StatementOnly");
        Match(bank, journal).Breaks.Single().Record.BreakCode.Should().Be("BANK_ACTIVITY_MISSING");
        var missing = Match(Bank([movement], Booked("p", 15)), []).Breaks.Single();
        missing.Record.Classification.Should().BeNull();
        missing.Record.BreakCode.Should().Be("BANK_LEDGER_MISSING");
        missing.MatchEvidence.BankActivity!.Status.Should().Be("Confirmed");
        missing.MatchEvidence.LedgerAllocations.Should().BeEmpty();
    }

    [Fact]
    public void DigestOnlyCrashRecoveryComparesLegacyEvidenceWithoutChangingPartialOrCurrentArtifacts()
    {
        var bank = Bank([Movement(1, 30), Movement(2, 40)], Booked("payment", 30), Booked("fee", 40));
        var result = Match(bank, [Journal("a", 30)]);
        var current = new StatementRunMatchArtifact("run", "run", [], [], result.MatchCount)
        {
            BankEvidenceDigest = bank.Digest,
            MatchGroupAllocations = result.GroupAllocations,
            CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence> { ["case"] = result.Breaks.Single().MatchEvidence }
        };
        var empty = new Dictionary<string, RetainedStatementMatchEvidence>();
        var expected = StatementRunComparisonEvidence.ForClassificationReplay(current, current with
        {
            MatchGroupAllocations = empty,
            CaseMatchEvidence = empty
        });
        expected.MatchGroupAllocations!.Single().Value.BankActivity!.Classifications.Should().BeNull();
        expected.CaseMatchEvidence!.Single().Value.BankActivity!.Classifications.Should().BeNull();
        expected.CaseMatchEvidence.Single().Value.BankActivity!.StatementTotal.Should().Be("40");
        StatementRunComparisonEvidence.ForClassificationReplay(current, expected with { CaseMatchEvidence = current.CaseMatchEvidence })
            .Should().BeSameAs(current);
        StatementRunComparisonEvidence.ForClassificationReplay(current, expected with { BankEvidenceDigest = "changed" })
            .Should().BeSameAs(current);
        current.MatchGroupAllocations!.Single().Value.BankActivity!.Classifications.Should().ContainSingle();
    }

    [Fact]
    public async Task APostingChangeInvalidatesTheComparisonWithoutOverwritingTheOriginalMatch()
    {
        var bank = Bank([Movement(1, 30)], Booked("payment", 30));
        var journal = Journal("journal", 30);
        var ledger = new[] { journal };
        var result = Match(bank, ledger);
        var populations = new InternalReconciliationPopulations([], [], ledger) { BankActivity = bank };
        var artifact = StatementRunComparisonEvidence.Retain(
            new StatementRunMatchArtifact(Import.ImportId, Import.ImportId, [], [], result.MatchCount)
            {
                MatchGroups = result.MatchGroups,
                MatchGroupAllocations = result.GroupAllocations,
                CaseMatchEvidence = new Dictionary<string, RetainedStatementMatchEvidence>()
            },
            [new("run", 1, "account", "", 0, 0, 30, "Deposit", Date, "raw")],
            populations, StatementToleranceProfile.Default, Source, Date);
        var original = JsonSerializer.Serialize(artifact);
        artifact.SourceComparisonComplete.Should().BeTrue();
        artifact.SourceComparisonPolicyFingerprint.Should().NotBe(
            StatementRunComparisonEvidence.PolicyFingerprint(StatementToleranceProfile.Default, Source));
        async Task<BankReconciliationReview> Check(InternalReconciliationPopulations input) =>
            (await StatementRunComparisonEvidence.ReviewBankActivityAsync(artifact, () => Task.FromResult(input)))!;
        var review = await Check(populations);
        review.Current.Should().BeTrue();
        review.MatchedMovements.Should().Be(1);
        review.CorroboratedMovements.Should().Be(1);
        foreach (var changed in new[]
        {
            populations with { BankActivity = bank with { Current = false } },
            populations with { BankActivity = bank with { ReceiptId = Guid.NewGuid() } },
            populations with { BankActivity = bank with { Booked = [] } },
            populations with { BankActivity = bank with { Booked = [bank.Booked[0] with { Revision = 2 }] } },
            populations with { BankActivity = null },
            populations with { LedgerTransactions = [] },
            populations with { LedgerTransactions = [journal with { NetAmount = 31m }] },
            populations with { LedgerTransactions = [journal with { LedgerEntryIds = [Guid.NewGuid()] }] }
        })
            (await Check(changed)).Current.Should().BeFalse();
        JsonSerializer.Serialize(artifact).Should().Be(original);
    }

    [Fact]
    public async Task LegacyArtifactsAndNonBankMatchesDoNotGainNewSerializedFieldsOrBankReads()
    {
        var artifact = new StatementRunMatchArtifact("existing", "existing", [], [], 0);
        var evidence = new RetainedStatementMatchEvidence("Exact", "Legacy", "1", "Net amount", [], [], [], []);
        JsonSerializer.Serialize(evidence).Should().NotContain("BankActivity");
        JsonSerializer.Serialize(artifact).Should().NotContain("BankEvidenceDigest").And.NotContain("BankStatementReceiptId");
        var review = await StatementRunComparisonEvidence.ReviewBankActivityAsync(artifact, () =>
            throw new InvalidOperationException("A legacy run must not read the current feed."));
        review.Should().BeNull();
    }

    [Fact]
    public void SupersededOrMisboundEvidenceCannotClearAnyMovement()
    {
        var bank = Bank([Movement(1, 12)], Booked("payment", 12));
        var ledger = new[] { Journal("a", 12) };
        Match(bank with { Current = false }, ledger).Breaks.Should().Contain(b => b.Record.BreakCode == "BANK_ACTIVITY_STALE");
        foreach (var invalid in new[]
        {
            bank with { AccountId = Guid.NewGuid() }, bank with { Currency = "EUR" },
            bank with { Booked = [bank.Booked[0], bank.Booked[0]] }, bank with { SourceDigest = Sha256Digest.ComputeUtf8("other") },
            bank with { Booked = [bank.Booked[0] with { Date = Import.StatementPeriodEnd.AddDays(1) }] }
        })
            Assert.Throws<InvalidDataException>(() => Match(invalid, ledger));
    }
}
