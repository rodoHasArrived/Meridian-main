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
    public async Task InvestmentCash_ChangesReturnAndRetainsJournal()
    {
        var dividend = Posted("Dividend", 15, StatementTreatment.DividendReceipt);
        var history = Project(110, [dividend, Posted("Fee", -2, StatementTreatment.Commission),
            Posted("Tax", -3, StatementTreatment.WithholdingTax), Reviewed("Buy", -20, "buy"), Reviewed("Sell", 20, "sell")]);
        history.Flows.Should().BeEmpty();
        history.Movements.Should().Contain(m => m.Journal == dividend.Recognition!.JournalEntryId);
        var result = await Measure(history);
        result.Figures.Single(f => f.Convention == "TimeWeighted").Value.Should().Be(0.01m);
        result.Notes.Should().Contain(n => n.Contains("investment cash 10"));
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
        var history = Project(150, [kept, copy], [Broker("Deposit", 50, "copy")]);
        Project(150, [kept, copy], [Broker("Deposit", 51, "copy")]).Blockers.Should().NotBeEmpty();
        history.Blockers.Should().BeEmpty();
        history.Flows.Should().ContainSingle();
        Project(150, [Reviewed("Deposit", 50, revision: "v2"), copy]).Blockers.Should().NotBeEmpty();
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
        var confirmed = Project(100, [], unexplained, intervals: [interval]);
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
