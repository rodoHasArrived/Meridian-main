using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

public sealed class StatementReturnHistoryTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly End = new(2026, 1, 31);
    private static readonly Guid Account = Guid.NewGuid();
    private static readonly StatementReturnWindow Month = new(Start.AddDays(1), End, "run", "USD");

    private static AccountBalanceSnapshotDto Balance(DateOnly date, decimal cash) =>
        new(Guid.NewGuid(), Account, null, date, "USD", cash, 900m, null, null, "statement:csv", default, "run");

    private static ClassificationDecision Reviewed(string type, decimal amount, string id = "id", string revision = "v1")
    {
        var source = new AcceptedFinancialTransaction("event-" + id, revision, "run", "broker", Guid.Empty,
            new(StatementRecordKind.Transaction, "one", "", 0, 0, amount, type, Start.AddDays(10), Currency: "USD",
                ExternalTransactionId: id));
        var change = new ClassificationChange(Guid.NewGuid(), "digest", "approver", DateTimeOffset.UtcNow,
            "handled separately", "receipt", Review: new(Guid.NewGuid(), source, "policy",
                ClassificationReviewAction.ApproveExclusion, null));
        return new(source, ClassificationStatus.Excluded, "reviewed", Review: change);
    }

    private static ClassificationDecision Posted(string type, decimal amount, StatementTreatment treatment)
    {
        var source = Reviewed(type, amount, type).Source;
        return new(source, ClassificationStatus.Posted, "posted", treatment,
            Recognition: new(Guid.NewGuid(), source, treatment, null, null, "key", Guid.NewGuid(), [], [],
                "policy", "1", "1", "posted", Account, "fund", Guid.NewGuid(), Guid.NewGuid()));
    }

    private static BrokerageCashFlowEntryDto Broker(string category, decimal amount, string id = "id") =>
        new(id, category, category, amount, "USD", new DateTimeOffset(2026, 1, 11, 0, 0, 0, TimeSpan.Zero));

    private static AccountReturnHistory Project(decimal closing, ClassificationDecision[] rows,
        BrokerageCashFlowEntryDto[]? sync = null, StatementReturnWindow? window = null,
        BrokerageActivityIntervalDto[]? intervals = null) =>
        BrokeragePortfolioSyncService.ProjectHistory(Account, "USD", [Balance(Start, 100), Balance(End, closing)],
            sync ?? [], new("Gaps", null, null, intervals ?? [], []), new([window ?? Month], rows, []));

    private static Task<FamilyReturnScopeDto> Measure(AccountReturnHistory history)
    {
        var account = new HouseholdReturns.Account(Account, "One");
        return new HouseholdReturns(new Source(history), [account], "USD", Start, End)
            .MeasureAsync("Account", "one", "One", [account], CancellationToken.None);
    }

    [Theory]
    [InlineData("Contribution", "Deposit", 500)]
    [InlineData("Withdrawal", "Withdrawal", -50)]
    public async Task CapitalOnly_EquivalentToSync_WithAndWithoutOverlap(string type, string category, int amount)
    {
        var broker = Broker(category, amount);
        var decision = Reviewed(type, amount);
        var history = Project(100 + amount, [decision]);
        var mixed = Project(100 + amount, [decision], [broker, broker]);
        mixed.Blockers.Should().BeEmpty();
        mixed.Flows.Should().ContainSingle();
        mixed.Movements.Single().Should().Match<ReturnMovement>(m =>
            m.EconomicId == "event-id" && m.Revision == "v1" && m.Evidence == "receipt");
        var sync = new AccountReturnHistory(history.Valuations, [new(Account, "id", Start.AddDays(10), amount, false)], [], []);
        var expected = await Measure(sync);
        var result = await Measure(history);
        result.NetPaidIn.Should().Be(amount);
        result.Figures.Single(f => f.Convention == "LinkedModifiedDietz").Value.Should().Be(0);
        result.Figures.Should().BeEquivalentTo(expected.Figures);
        (await Measure(mixed)).Figures.Should().BeEquivalentTo(expected.Figures);
    }

    [Fact]
    public void EqualOffsetInBothBalances_DisagreesWithAbsoluteCashControls()
    {
        var result = Project(110, [Posted("Interest", 10, StatementTreatment.CashInterest)],
            window: Month with { OpeningCash = 1_000, ClosingCash = 1_010 });
        result.Blockers.Should().HaveCount(2).And.OnlyContain(issue => issue.Contains("Cash control"));
        result.Notes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("CSD", "CashDeposit", 50, true)]
    [InlineData("CSW", "CashWithdrawal", -50, true)]
    [InlineData("Deposit", null, 50, true)]
    [InlineData(null, "CashDeposit", 50, true)]
    [InlineData("CSD", "CashWithdrawal", 50, false)]
    [InlineData("CSW", "CashWithdrawal", 50, false)]
    [InlineData("CSD-Reversal", "CashDeposit", 50, false)]
    [InlineData(null, null, 50, false)]
    [InlineData("CSD", "SecurityTransfer", 50, false)]
    public void GenericConnectorActivity_NeedsConsistentExplicitCodes(string? provider, string? subtype, int amount, bool valid)
    {
        var decision = Reviewed("trade", amount);
        var row = decision.Source.Record with { ProviderActivityCode = provider, ActivitySubtype = subtype };
        var source = decision.Source with { Record = row };
        decision = decision with
        {
            Source = source,
            Review = decision.Review! with { Review = decision.Review!.Review! with { Source = source } }
        };
        var result = Project(100 + amount, [decision]);
        result.Blockers.Any().Should().Be(!valid);
        if (valid)
            result.Flows.Should().ContainSingle().Which.Amount.Should().Be(amount);
    }

    [Fact]
    public void IndependentEvidence_CannotSilentlyReplaceAMissingCapitalMovementOrDoubleCountIt()
    {
        var row = Reviewed("Deposit", 50);
        var coverage = new BrokerageActivityIntervalDto(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
            new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        Project(150, [row], intervals: [coverage]).Blockers.Should().Contain(message => message.Contains("omits"));
        Project(150, [], [Broker("Deposit", 50)], intervals: [coverage]).Blockers.Should().Contain(message => message.Contains("omits"));
        Project(150, [row], [Broker("Deposit", 50, "other")]).Blockers.Should().Contain(message => message.Contains("duplicates"));
        Project(150, [row], [Broker("Deposit", 50)], intervals: [coverage]).Blockers.Should().BeEmpty();
    }

    [Fact]
    public async Task SameCashProducesSamePositiveReturnWithEitherSourceAndKeepsPrivateEvidenceInternal()
    {
        var row = Reviewed("Deposit", 100);
        var reviewed = row with { Review = row.Review! with { EvidenceId = "private review text" } };
        var timeline = new[] { Balance(Start, 100), Balance(End, 200) with { SecuritiesMarketValue = 920m } };
        var coverage = new BrokerageActivityCoverageReportDto("Covered", null, null,
            [new(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero))], []);
        var statement = new StatementReturnEvidence([Month], [reviewed], []);
        var sync = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD", timeline,
            [Broker("Deposit", 100)], coverage, new([], [], []));
        var only = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD", timeline,
            [], coverage with { Status = "Incomplete" }, statement);
        var mixed = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD", timeline,
            [Broker("Deposit", 100)], coverage, statement);
        var expected = await Measure(sync);
        expected.Figures.Single(f => f.Convention == "LinkedModifiedDietz").Value.Should()
            .BeApproximately(20m / (1_000m + 100m * 20m / 30m), 0.00000001m);
        foreach (var history in new[] { only, mixed })
        {
            history.Blockers.Should().BeEmpty();
            history.Movements.Should().ContainSingle().Which.Evidence.Should().Be("private review text");
            var actual = await Measure(history);
            actual.Figures.Should().BeEquivalentTo(expected.Figures);
            actual.NetPaidIn.Should().Be(100);
            actual.Notes.Should().NotContain(message => message.Contains("private review text"));
        }
    }

    [Fact]
    public void StatementAccruedInterest_UsesTheSameValuationAsTheBrokerageReader()
    {
        var measured = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD",
            [Balance(Start, 100) with { AccruedInterest = 3m }, Balance(End, 100) with { AccruedInterest = 7m }], [],
            new("Incomplete", null, null, [], []), new([Month], [], []));
        measured.Valuations.Select(row => row.Value).Should().Equal(1003m, 1007m);
        measured.Notes.Should().Contain(note => note.Contains("change in securities and accruals 4"));
    }

    [Fact]
    public async Task InvestmentCash_ChangesReturnAndRetainsJournal()
    {
        var dividend = Posted("Dividend", 15, StatementTreatment.DividendReceipt);
        var history = Project(110, [dividend, Posted("Fee", -2, StatementTreatment.Commission),
            Posted("Tax", -3, StatementTreatment.WithholdingTax), Reviewed("Buy", -20, "buy"), Reviewed("Sell", 20, "sell")]);
        history.Blockers.Should().BeEmpty();
        history.Flows.Should().BeEmpty();
        history.Movements.Should().Contain(m => m.Journal == dividend.Recognition!.JournalEntryId);
        var result = await Measure(history);
        result.Figures.Single(f => f.Convention == "TimeWeighted").Value.Should().Be(0.01m);
        result.Notes.Should().Contain(n => n.Contains("investment cash 10"));
    }

    [Fact]
    public async Task EvenOffsettingBuysAndSalesNeedPostingOrIndependentExclusion()
    {
        var history = Project(100, [
            Reviewed("Buy", -20, "buy") with { Status = ClassificationStatus.ExclusionPending },
            Reviewed("Sell", 20, "sell") with { Status = ClassificationStatus.Unsupported }]);
        history.Blockers.Should().Contain(b => b.Contains("unresolved"));
        (await Measure(history)).Figures.Should().BeEmpty();
    }

    [Fact]
    public async Task PartialSync_RequiresEveryDayAndReconciledCash()
    {
        var first = Month with { End = Start.AddDays(14) };
        var row = Reviewed("Deposit", 100);
        var partial = Project(200, [row], window: first);
        (await Measure(partial)).MissingHistory.Should().ContainSingle().Which.Should().Contain("2026-01-16");
        var interval = new BrokerageActivityIntervalDto(new(2026, 1, 16, 0, 0, 0, TimeSpan.Zero),
            new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        Project(200, [row], window: first, intervals: [interval]).Blockers.Should().BeEmpty();
        Project(201, [row]).Blockers.Should().Contain(b => b.Contains("residual 1 USD"));
        Project(200, [row], window: first, intervals: [interval with { FromInclusive = interval.FromInclusive.AddMinutes(1) }])
            .Blockers.Should().Contain(b => b.Contains("2026-01-16"));
    }

    [Fact]
    public async Task CorrectionAndClassificationChanges_InvalidatePriorResult()
    {
        var row = Reviewed("Deposit", 100);
        var corrected = Reviewed("Deposit", 75, revision: "v2");
        (await Measure(Project(200, [row]))).NetPaidIn.Should().Be(100);
        (await Measure(Project(175, [corrected]))).NetPaidIn.Should().Be(75);
        foreach (var invalid in new[]
        {
            Project(175, [corrected], [Broker("Deposit", 100)]),
            Project(200, [row with { Status = ClassificationStatus.CorrectionRequired }]),
            Project(200, [row with { Status = ClassificationStatus.ExclusionPending }]),
            Project(200, [Reviewed("Unknown", 100)]),
            Project(200, [row with { Source = row.Source with { Record = row.Source.Record with { Currency = "EUR" } } }]),
            Project(200, [row with { Source = row.Source with { Record = row.Source.Record with { TradeDate = default } } }])
        })
        {
            var withheld = await Measure(invalid);
            withheld.Figures.Should().BeEmpty();
            withheld.MissingHistory.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void ApprovedCopy_RequiresTheExactSurvivingRevision()
    {
        var kept = Reviewed("Deposit", 50);
        var copy = Reviewed("Deposit", 50, "copy");
        copy = copy with
        {
            Review = copy.Review! with
            {
                Review = copy.Review!.Review! with { CounterpartyEconomicId = kept.Source.EconomicId, CounterpartyRevisionId = "v1" }
            }
        };
        var history = Project(150, [kept, copy]);
        history.Blockers.Should().BeEmpty();
        history.Flows.Should().ContainSingle();
        Project(150, [Reviewed("Deposit", 50, revision: "v2"), copy]).Blockers.Should().NotBeEmpty();

        // The provider can retain the independently excluded row's identifier.
        var confirmed = Project(150, [copy, kept], [Broker("Deposit", 50, "copy")]);
        confirmed.Blockers.Should().BeEmpty();
        confirmed.Flows.Should().ContainSingle().Which.TransactionId.Should().Be("id");
        confirmed.Movements.Single(m => m.TransactionId == "copy").Amount.Should().Be(0);
        var day = new BrokerageActivityIntervalDto(new(2026, 1, 11, 0, 0, 0, TimeSpan.Zero),
            new(2026, 1, 12, 0, 0, 0, TimeSpan.Zero));
        Project(150, [kept, copy], [Broker("Deposit", 50, "copy")], intervals: [day]).Blockers.Should().BeEmpty();
        Project(150, [copy, kept], [Broker("Deposit", 51, "copy")]).Blockers.Should().NotBeEmpty();
        Project(150, [copy, kept], [Broker("Fee", 50, "copy")]).Blockers.Should().NotBeEmpty();
        Project(200, [copy, kept, Reviewed("Deposit", 50, "copy")]).Blockers.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("Sale")]
    [InlineData("Dividend")]
    [InlineData("Other")]
    public void EqualCashAndApprovalCannotTurnADifferentActivityIntoADeposit(string activity)
    {
        var kept = Reviewed("Deposit", 50);
        var copy = Reviewed(activity, 50, "alternate");
        var otherRun = copy.Source with { RunId = "other" };
        copy = copy with
        {
            Source = otherRun,
            Review = copy.Review! with
            {
                Review = copy.Review!.Review! with
                {
                    Source = otherRun,
                    CounterpartyEconomicId = kept.Source.EconomicId,
                    CounterpartyRevisionId = kept.Source.RevisionId
                }
            }
        };
        Project(150, [kept, copy], [Broker("Deposit", 50, "alternate")]).Blockers.Should().NotBeEmpty();
        Project(150, [copy, kept]).Blockers.Should().NotBeEmpty();
    }

    [Fact]
    public void PartialBrokerDaysCannotIntroduceOffsettingInvestmentCashIntoAReviewedStatement()
    {
        var rows = new[] { Broker("Dividend", 50, "income"), Broker("Fee", -50, "charge") };
        var partial = Project(100, [], rows);
        partial.Movements.Should().BeEmpty();
        partial.Blockers.Should().HaveCount(2);
        var day = new BrokerageActivityIntervalDto(new(2026, 1, 11, 0, 0, 0, TimeSpan.Zero),
            new(2026, 1, 12, 0, 0, 0, TimeSpan.Zero));
        Project(100, [], rows, intervals: [day with { FromInclusive = day.FromInclusive.AddSeconds(1) }])
            .Blockers.Should().NotBeEmpty();
        var complete = Project(100, [], rows, intervals: [day]);
        complete.Blockers.Should().BeEmpty();
        complete.Movements.Should().HaveCount(2);
        complete.Flows.Should().BeEmpty();
    }

    [Theory]
    [InlineData("BorrowFee", "Fee")]
    [InlineData("MarginInterest", "Interest")]
    public void FinancingOverlap_RequiresAVerifiedDebitAndConsistentStatementSubtype(string subtype, string category)
    {
        var initial = Reviewed("trade", -5);
        var source = initial.Source with { Record = initial.Source.Record with { ProviderActivityCode = "INT", ActivitySubtype = subtype } };
        var decision = initial with { Source = source, Review = initial.Review! with { Review = initial.Review!.Review! with { Source = source } } };
        var broker = Broker(category, -5) with { IsFinancingCharge = true };
        var history = Project(95, [decision], [broker]);
        history.Blockers.Should().BeEmpty();
        history.Movements.Should().ContainSingle().Which.Category.Should().Be("Financing");
        history.Flows.Should().BeEmpty();
        Project(95, [decision], [broker with { IsFinancingCharge = false }]).Blockers.Should().NotBeEmpty();
        Project(95, [decision], [broker with { Amount = 5m }]).Blockers.Should().NotBeEmpty();
        Project(95, [decision], [broker with { Category = "Withdrawal" }]).Blockers.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("dividend-receipt", 20, "Dividend")]
    [InlineData("payment-in-lieu", -20, "Financing")]
    public void ReviewedIncomeAndFinancingKeepTheirEconomicSigns(string code, int amount, string category)
    {
        var result = Project(100 + amount, [Reviewed(code, amount)]);
        result.Blockers.Should().BeEmpty();
        result.Flows.Should().BeEmpty();
        result.Movements.Single().Category.Should().Be(category);
        Project(100 - amount, [Reviewed(code, -amount)]).Blockers.Should().NotBeEmpty();
    }

    [Fact]
    public void OffsettingResiduals_CannotHideMissingActivityBetweenValuations()
    {
        var result = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD",
            [Balance(Start, 100), Balance(Start.AddDays(10), 120), Balance(End, 100)], [],
            new("Gaps", null, null, [], []), new([Month], [], []));
        result.Blockers.Should().HaveCount(2);
    }

    [Fact]
    public void OnlyIndependentReviewOfCurrentRevision_ResolvesTheMovement()
    {
        var approved = Reviewed("Deposit", 50);
        var subject = new ClassificationSubject("tenant", "company", "fund", Guid.NewGuid(), Account, Guid.NewGuid());
        var book = new LedgerBookRecord(subject.LedgerBookId, "fund", subject.EntityId, FundStructureNodeKindDto.Entity,
            "book", "USD", default, default, AccountingPolicyId: "policy");
        var approval = approved.Review!;
        var period = new LedgerAccountingPeriod(approval.Review!.PeriodId, book.LedgerBookId,
            2026, 1, "January", Start, End, "Open", default, null, 0);
        var request = approval with
        {
            Actor = "preparer",
            CommandId = Guid.NewGuid(),
            Review = approval.Review with { Action = ClassificationReviewAction.RequestExclusion }
        };

        AccountReturnHistory Read(string actor, string revision)
        {
            var current = approved.Source with { RevisionId = revision };
            var population = new ClassificationPopulation(new(subject, [request, approval with { Actor = actor }]),
                book, period, [current], 0, true, []);
            var decision = new ClassificationDisposition(population, [], []).Evaluate(current);
            return Project(150, [decision]);
        }

        Read("preparer", "v1").Blockers.Should().NotBeEmpty();
        Read("controller", "v1").Blockers.Should().BeEmpty();
        Read("controller", "v2").Blockers.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData("deposit", 50, "Deposit")]
    [InlineData("withdrawal", -50, "Withdrawal")]
    [InlineData("buy", -50, "Purchase")]
    [InlineData("sell", 50, "Sale")]
    [InlineData("withholding-tax", -5, "Withholding Tax")]
    [InlineData("borrow-fee", -5, "Financing")]
    [InlineData("payment-in-lieu", -5, "Financing")]
    [InlineData("dividend-receipt", 10, "Dividend")]
    public async Task ClassifiedCsv_UsesRetainedTypeAndDirection(string code, int amount, string expected)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var connector = new CsvStatementConnector(new StatementMappingProfileCatalog(
                new FileStatementMappingProfileStore(directory.FullName)));
            var bytes = System.Text.Encoding.UTF8.GetBytes(
                "account,symbol,quantity,price,cashAmount,activityType,tradeDate,currency,externalTransactionId,description\n" +
                $"one,,0,0,{amount},{code},2026-01-11,USD,id,Activity");
            var parsed = await connector.ParseAsync(new("activity.csv", bytes, StatementBuiltInProfiles.ClassifiedCsvV1ProfileId));
            parsed.HasErrors.Should().BeFalse();
            var original = Reviewed(code, amount);
            var source = original.Source with { Record = parsed.Records.Single() };
            var row = original with
            {
                Source = source,
                Review = original.Review! with
                {
                    Review = original.Review!.Review! with { Source = source }
                }
            };
            var history = Project(100 + amount, [row]);
            history.Blockers.Should().BeEmpty();
            history.Movements.Single().Category.Should().Be(expected);
            if (expected is "Deposit" or "Withdrawal")
                (await Measure(history)).NetPaidIn.Should().Be(amount);
            else
                history.Flows.Should().BeEmpty();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void StatementAccrualIsValuedOnceAndDeclarationDoesNotMoveCash()
    {
        var declaration = Posted("Dividend", 5, StatementTreatment.DividendDeclaration);
        var history = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD",
            [Balance(Start, 100) with { AccruedInterest = 2 }, Balance(End, 100) with { AccruedInterest = 7 }],
            [], new("Incomplete", null, null, [], []), new([Month], [declaration], []));
        history.Blockers.Should().BeEmpty();
        history.Valuations.Select(v => v.Value).Should().Equal(1002m, 1007m);
        history.Movements.Single().Amount.Should().Be(0);
    }

    [Fact]
    public void UnconfirmedBrokerActivityCannotChangeCapitalEvenWhenCashBalances()
    {
        var unexplained = new[] { Broker("Deposit", 50, "cash"), Broker("Fee", -50, "fee") };
        var result = Project(100, [], unexplained);
        result.Blockers.Should().HaveCount(2);
        result.Flows.Should().BeEmpty();
        var interval = new BrokerageActivityIntervalDto(new(2026, 1, 11, 0, 0, 0, TimeSpan.Zero),
            new(2026, 1, 12, 0, 0, 0, TimeSpan.Zero));
        // The broker day is usable on its own. When a complete statement also
        // covers this day its omission of capital needs reconciliation.
        Project(100, [], unexplained, intervals: [interval]).Blockers.Should().Contain(b => b.Contains("omits"));
        var confirmed = BrokeragePortfolioSyncService.ProjectHistory(Account, "USD",
            [Balance(Start, 100), Balance(End, 100)], unexplained, new("Gaps", null, null, [interval], []),
            new([Month with { End = Start.AddDays(9) }, Month with { Start = Start.AddDays(11) }], [], []));
        confirmed.Blockers.Should().BeEmpty();
        confirmed.Flows.Should().ContainSingle();
    }

    [Fact]
    public void TypedBrokerActivity_RejectsContradictionsAndAmbiguousTrades()
    {
        var original = Reviewed("trade", 50);
        var typed = original.Source.Record with { ActivitySubtype = "CashDeposit", ProviderActivityCode = "CSD" };
        AccountReturnHistory Read(StatementCanonicalRecord row)
        {
            var source = original.Source with { Record = row };
            return Project(150, [original with { Source = source, Review = original.Review! with
            {
                Review = original.Review!.Review! with { Source = source }
            } }]);
        }
        Read(typed).Flows.Single().Amount.Should().Be(50m);
        Read(typed with { ActivitySubtype = "CashWithdrawal" }).Blockers.Should().NotBeEmpty();
        Read(original.Source.Record).Blockers.Should().NotBeEmpty();
        var sale = original.Source.Record with
        {
            Symbol = "XYZ",
            Quantity = -1m,
            Price = 50m,
            ActivitySubtype = "TradeFill",
            ProviderActivityCode = "FILL"
        };
        var history = Read(sale);
        history.Blockers.Should().BeEmpty();
        history.Movements.Single().Category.Should().Be("Sale");
        history.Flows.Should().BeEmpty();
        Read(sale with { Quantity = 1m }).Blockers.Should().NotBeEmpty();
        Read(sale with { Quantity = 0m }).Blockers.Should().NotBeEmpty();
    }

    private sealed class Source(AccountReturnHistory history) : IAccountReturnHistorySource
    {
        public Task<IReadOnlyList<DateOnly>> ReadValuationDatesAsync(Guid id, DateOnly? from, DateOnly? to, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DateOnly>>([Start, End]);
        public Task<AccountReturnHistory> ReadReturnHistoryAsync(Guid id, DateOnly from, DateOnly to, CancellationToken ct)
            => Task.FromResult(history);
        public Task<IReadOnlyList<AccountCapitalFlow>> ReadCapitalFlowsAsync(Guid id, DateOnly from, DateOnly to, CancellationToken ct)
            => Task.FromResult(history.Flows);
    }
}
