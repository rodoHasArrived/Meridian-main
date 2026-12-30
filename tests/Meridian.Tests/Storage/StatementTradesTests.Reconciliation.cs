using FluentAssertions;
using Meridian.Application.Accounting.StatementTrades;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed partial class StatementTradesTests
{
    [Fact]
    public async Task Review_HoldsAConflictingGainOrDirectionAndAcceptsAnExactLoss()
    {
        Open();
        var sale = Trade("sale", new(2026, 1, 6), -3m, 90m, 270m, 1m);
        _trades = [sale with { Record = sale.Record with { ReportedRealizedGain = -30m } }];
        var wrong = (await ReviewAsync()).Review!;
        wrong.Status.Should().Be(LedgerStatementTradesStatus.Blocked);
        Reason(wrong, "sale").Should().Contain("-30").And.Contain("-31");
        _trades = [sale with { Record = sale.Record with { ReportedRealizedGain = -31m } }];
        (await ReviewAsync()).Review!.Trades.Single().Gain.Should().Be("-31");

        foreach (var code in new[] { "BUY", "SELL_SHORT", "TRANSFER" })
        {
            _trades = [sale with { Record = sale.Record with { ProviderActivityCode = code } }];
            (await ReviewAsync()).Review!.Status.Should().Be(LedgerStatementTradesStatus.Blocked);
        }
    }

    [Fact]
    public async Task Review_DoesNotArbitrarilyConsumeAnOrderOrClearAChargeDifference()
    {
        Open();
        _journals.Add(Fill(null, "Buy", 4m, 100m, new(2026, 1, 5, 15, 0, 0, TimeSpan.Zero), 1m));
        var first = Trade("a", new(2026, 1, 5), 4m, 100m, -401m, 1m);
        var second = Trade("b", new(2026, 1, 5), 4m, 100m, -401m, 1m);
        foreach (var order in new[] { new[] { first, second }, new[] { second, first } })
        {
            _trades = order;
            var ambiguous = (await ReviewAsync()).Review!;
            ambiguous.Trades.Should().OnlyContain(t => t.Status == LedgerStatementTradeStatus.Blocked);
            ambiguous.ReviewToken.Should().BeNull();
        }
        _trades = [first with { RevisionId = string.Empty }];
        var missing = await LoadAsync(Subject, January, default);
        new ClassificationDisposition(missing, [], _journals).Evaluate(_trades.Single()).Status.Should().Be(ClassificationStatus.MissingEvidence);
        _trades = [Trade("a", new(2026, 1, 5), 4m, 100m, -402m, 2m)];
        var mismatch = (await ReviewAsync()).Review!;
        mismatch.Status.Should().Be(LedgerStatementTradesStatus.Blocked);
        mismatch.Blockers.Should().ContainSingle(reason => reason.Contains("fees of 2 and the order 1"));
        mismatch.Trades.Single().Status.Should().Be(LedgerStatementTradeStatus.MatchedToOrder);
        var population = await LoadAsync(Subject, January, default);
        new ClassificationDisposition(population, [], _journals).Evaluate(_trades.Single()).Status.Should().Be(ClassificationStatus.CorrectionRequired);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task StatementAndOrderWritersRecheckLotOwnershipInBothDirectionsAfterReview()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var store = database.JournalStore;
        await store.SaveLedgerBookAsync(Book());
        await store.SavePeriodAsync(Periods()[0], 0);
        var active = await database.SeedLotReferenceAuthorityAsync(_book, Abc, Guid.NewGuid(), financialAccountId: Account);
        var other = await database.SeedLotReferenceAuthorityAsync(_book, Xyz, Guid.NewGuid(), financialAccountId: Account);
        var date = new DateOnly(2026, 1, 12);
        var at = new DateTimeOffset(date, new TimeOnly(16, 0), TimeSpan.Zero);
        var scope = new StatementTradeScope(Book(), Scope().Period, _account, _entity, StatementDate, Poster, false, at, Scope().Statement);
        IReadOnlyList<AtomicTaxLotJournalCommand> Prepare(string symbol, Guid security, Meridian.Contracts.AssetOperations.BookPositionDto position, string? activity = null)
        {
            var trade = Trade(activity ?? "tx-" + symbol, date, 1m, 100m, -100m, symbol: symbol);
            var posting = new StatementTradePosting(scope, trade, _securities[security], symbol, new(100m, 0m), [new(1m, 100m, 100m)], [], null);
            return StatementTradeCommandBuilder.Purchase(posting, position);
        }

        LedgerJournalEntryWrite Order(string symbol, Guid security, string? activity = null)
        {
            var entry = Fill(activity ?? "tx-" + symbol, "Buy", 1m, 100m, at).Entry;
            var tags = new Dictionary<string, string>(entry.Metadata.Tags!)
            {
                ["securityMasterProvenance"] = $"security-master:{security:N};server-resolved:true;status:Active;version:1",
                ["securityMasterLineage"] = $"{symbol}:{security:N}:ledger-map:execution:{symbol}:{security:N}:sm-approval:security-master-active:{security:N}:security-status:Active"
            };
            return new(new JournalEntry(entry.JournalEntryId, at, entry.Description, entry.Lines, entry.Metadata with
            {
                Symbol = symbol,
                SecurityId = security,
                Tags = tags,
                LedgerBook = _book.ToString("D")
            }), _book, January, LedgerBookId: _book);
        }

        var abc = Prepare("ABC", Abc, active.Position);
        var xyz = Prepare("XYZ", Xyz, other.Position);
        var bare = () => store.AppendAsync(abc.Single().Journal);
        await bare.Should().ThrowAsync<LedgerValidationException>().WithMessage("*atomic journal and lot*");

        await store.PostPurchaseAsync(abc);
        var lateOrder = () => store.AppendAsync(Order("ABC", Abc));
        await lateOrder.Should().ThrowAsync<LedgerValidationException>().WithMessage("*separate lots*");
        var wrongSecurity = () => store.AppendAsync(Order("XYZ", Xyz, "TX-ABC"));
        await wrongSecurity.Should().ThrowAsync<LedgerValidationException>().WithMessage("*same broker transaction*");
        // This security is independent, and has no statement receipt when the order wins.
        await store.AppendAsync(Order("XYZ", Xyz));
        var latePurchase = () => store.PostPurchaseAsync(xyz);
        await latePurchase.Should().ThrowAsync<LedgerValidationException>().WithMessage("*separate lots*");
        var reidentified = Prepare("ABC", Abc, active.Position, "tx-XYZ");
        var wrongStatement = () => store.PostPurchaseAsync(reidentified);
        await wrongStatement.Should().ThrowAsync<LedgerValidationException>().WithMessage("*same broker transaction*");
        (await store.GetByPeriodAsync(January)).Should().HaveCount(2);
        (await store.GetAtomicTaxLotPostingAsync(xyz.Single().MutationBatchId)).Should().BeNull();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ExecutionChargesAndStatementCommissionsCannotBothPassThePostingLock()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var store = database.JournalStore;
        await store.SaveLedgerBookAsync(Book());
        await store.SavePeriodAsync(Periods()[0], 0);
        LedgerJournalEntryWrite Fee(string activity, int day)
        {
            var id = Guid.NewGuid();
            var at = new DateTimeOffset(2026, 1, day, 16, 0, 0, TimeSpan.Zero);
            var metadata = new JournalEntryMetadata(ActivityType: activity, FinancialAccountId: Account, LedgerBook: _book.ToString("D"),
                EffectiveDate: new(2026, 1, day), EvidenceReferences: activity == "commission"
                    ? [new JournalEvidenceReference("fee", "synthetic://fee", "Source", "Test", at, Poster, "fee-id", SubjectType: "FinancialTransaction")]
                    : []);
            return new(new JournalEntry(id, at, "Fee", [
                new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashFor(Account), 0m, 2m, "Fee"),
                new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CommissionExpenseFor(Account), 2m, 0m, "Fee")
            ], metadata), _book, January, LedgerBookId: _book);
        }

        var day = 11;
        foreach (var component in new[] { "trade-commission", "execution.trade-commission", "execution.trade-fee" })
        {
            await store.AppendAsync(Fee("commission", day));
            var orderSecond = () => store.AppendAsync(Fee(component, day));
            await orderSecond.Should().ThrowAsync<LedgerValidationException>().WithMessage("*separate commission*");
            day++;
            await store.AppendAsync(Fee(component, day));
            var standaloneSecond = () => store.AppendAsync(Fee("commission", day));
            await standaloneSecond.Should().ThrowAsync<LedgerValidationException>().WithMessage("*separate commission*");
            day++;
        }
        (await store.GetByPeriodAsync(January)).Should().HaveCount(6);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task TwoPurchasesPartialSaleAndLiquidationReconcileCashGainsTaxLotsAndHouseholdReturns()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var service = await OpenAsync(database, cashOnly: 5000m);
        var store = database.JournalStore;
        var partial = Trade("s1", new(2026, 1, 12), -12m, 130m, 1560m, 3m, "XYZ");
        var final = Trade("s2", new(2026, 1, 21), -2m, 110m, 219m, 1m, "XYZ");
        _trades =
        [
            Trade("b1", new(2026, 1, 5), 10m, 100m, -1000m, 2m, "XYZ"),
            Trade("b2", new(2026, 1, 6), 4m, 120m, -480m, symbol: "XYZ"),
            partial with { Record = partial.Record with { ReportedRealizedGain = 315m } },
            final with { Record = final.Record with { ReportedRealizedGain = -21m } }
        ];
        var review = (await service.ReviewAsync(_book, _account, January, null, Tenant, Company, Poster))!.Review!;
        review.Trades.Select(t => (t.Cost, t.Gain)).Should().Equal(("1002", null), ("480", null), ("1242", "315"), ("240", "-21"));
        var request = new PostLedgerStatementTradesRequest(_account, January, OpenLotReliefMethod.Fifo, review.ReviewToken!);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var posted = (await service.PostAsync(_book, request, Tenant, Company, Poster))!.Review!;
            posted.Status.Should().Be(LedgerStatementTradesStatus.Complete, string.Join(" ", posted.Trades.Select(t => t.Reason)));
        }

        var retained = await store.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book));
        retained.Should().HaveCount(5);
        retained.Should().OnlyContain(journal => journal.Entry.Lines.Sum(l => l.Debit - l.Credit) == 0m);
        Balance(retained, LedgerAccounts.CashFor(Account)).Should().Be(5294m);
        Balance(retained, LedgerAccounts.RealizedGainOrDefault(Account)).Should().Be(-315m);
        Balance(retained, LedgerAccounts.RealizedLossOrDefault(Account)).Should().Be(21m);
        Balance(retained, LedgerAccounts.CommissionExpenseFor(Account)).Should().Be(0m);
        var carrying = StatementTradePlanner.CarryingAccount(Xyz, "XYZ", Account);
        Balance(retained, carrying).Should().Be(0m);
        (await store.ListOpenTaxLotsAsync(_book, carrying)).Should().BeEmpty();

        var population = await LoadAsync(Subject, January, default);
        var status = new ClassificationDisposition(population, [], retained);
        await status.Trades.VerifyAsync(population, retained, store, default);
        var decisions = _trades.Select(status.Evaluate).ToArray();
        decisions.Should().OnlyContain(d => d.Status == ClassificationStatus.Posted && d.Trade != null && d.Recognition == null);
        var proof = decisions.Select(d => d.Trade!).ToArray();
        proof.SelectMany(t => t.Journals).Select(j => j.MutationBatchId).Should().HaveCount(4).And.NotContainNulls().And.OnlyHaveUniqueItems();
        proof[2].Lots.Select(l => l.Quantity).Should().Equal(10m, 2m);
        proof.SelectMany(t => t.Lots).Select(l => l.LotId).Distinct().Should().HaveCount(2);
        proof.Take(2).Sum(t => t.Basis).Should().Be(1482m);
        proof.Skip(2).Sum(t => t.Basis).Should().Be(1482m);
        proof.Sum(t => t.NetGain).Should().Be(294m);
        await CheckReturnAsync(decisions);

        var snapshot = await store.CaptureOpenPositionReportingSnapshotAsync(new(LedgerBookId: _book, PeriodId: January), January);
        snapshot.OpenPositions!.Blockers.Should().BeEmpty();
        snapshot.OpenPositions.CoverageBlockers.Should().BeEmpty();
        var now = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var report = LedgerYearTaxRecordBuilder.Build(new(_book, Subject.FundProfileId, _entity,
            FundStructureNodeKindDto.Entity, "Entity book", "USD", now, now), 2026, population.Period.EndDate, snapshot, [population.Period], now);
        report.TieOut.Differences.Should().BeEmpty();
        report.TieOut.Difference.Should().Be("0");
        report.TieOut.RecordRecognized.Should().Be("294");
        report.Gains.Should().Contain(new LedgerYearTaxGainDto("ShortTerm", "1776", "1482", "294", "0", "294"));
        report.OpenLots.Should().BeEmpty();
        report.Sales.Should().HaveCount(2).And.OnlyContain(s => s.InTotals && s.Posting.Documents.Count > 0);

        // A journal alone is insufficient when the retained mutation is absent or a different trade owns it.
        var missing = Substitute.For<ILedgerJournalStore, IAtomicTaxLotJournalStore>();
        var invalid = new ClassificationDisposition(population, [], retained);
        await invalid.Trades.VerifyAsync(population, retained, missing, default);
        _trades.Select(invalid.Evaluate).Should().OnlyContain(d => d.Status == ClassificationStatus.CorrectionRequired && d.Trade == null);
    }

    private async Task CheckReturnAsync(ClassificationDecision[] decisions)
    {
        var start = new DateOnly(2026, 1, 1);
        var end = new DateOnly(2026, 1, 31);
        AccountBalanceSnapshotDto Snapshot(DateOnly date, decimal cash) =>
            new(Guid.NewGuid(), _account, null, date, "USD", cash, 0m, null, null, "statement:csv", default, "statement");
        var history = BrokeragePortfolioSyncService.ProjectHistory(_account, "USD", [Snapshot(start, 5000m), Snapshot(end, 5294m)],
            [], new("Gaps", null, null, [], []), new([new(start.AddDays(1), end, "run-1", "USD", 5000m, 5294m)], decisions, []));
        history.Blockers.Should().BeEmpty();
        history.Flows.Should().BeEmpty();
        history.Movements.Select(m => m.Journal).Should().HaveCount(4).And.NotContainNulls().And.OnlyHaveUniqueItems();
        history.Movements.Sum(m => m.Amount).Should().Be(294m);
        history.Movements.Should().OnlyContain(m => m.Trade != null);

        // The same statement with complete broker coverage must still contribute
        // four net cash movements. The broker separates some commissions.
        BrokerageCashFlowEntryDto Movement(string id, string category, decimal amount, int day) =>
            new(id, category, category, amount, "USD", new(2026, 1, day, 16, 0, 0, TimeSpan.Zero), "XYZ");
        var execution = Movement("b1", "Trade", -1000m, 5);
        var charge = Movement("charge-1", "Fee", -2m, 5);
        BrokerageCashFlowEntryDto[] sync =
        [
            execution, charge, Movement("b2", "Trade", -480m, 6), Movement("s1", "Trade", 1560m, 12),
            Movement("charge-2", "Fee", -3m, 12), Movement("s2", "Trade", 219m, 21)
        ];
        AccountReturnHistory Combined(BrokerageCashFlowEntryDto[] rows) =>
            BrokeragePortfolioSyncService.ProjectHistory(_account, "USD", [Snapshot(start, 5000m), Snapshot(end, 5294m)],
                rows, new("Covered", null, null, [new(new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero),
                    new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero))], []),
                new([new(start.AddDays(1), end, "run-1", "USD", 5000m, 5294m)], decisions, []));
        foreach (var combined in new[] { Combined(sync), Combined([.. sync.Reverse()]) })
        {
            combined.Blockers.Should().BeEmpty();
            combined.Movements.Should().Equal(history.Movements);
            combined.Flows.Should().BeEmpty();
        }
        Combined([.. sync, charge with { TransactionId = "other-fee" }]).Blockers.Should().Contain(t => t.Contains("components"));
        Combined([execution, charge with { Symbol = "ABC" }]).Blockers.Should().Contain(t => t.Contains("components"));
        Combined([execution, charge with { Amount = -3m }]).Blockers.Should().Contain(t => t.Contains("components"));
        Combined([execution]).Blockers.Should().Contain(t => t.Contains("components"));
        var source = Substitute.For<IAccountReturnHistorySource>();
        source.ReadValuationDatesAsync(_account, start, end, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<DateOnly>>([start, end]));
        source.ReadReturnHistoryAsync(_account, start, end, Arg.Any<CancellationToken>()).Returns(history);
        var owner = new HouseholdReturns.Account(_account, "Synthetic brokerage");
        var result = await new HouseholdReturns(source, [owner], "USD", start, end)
            .MeasureAsync("Account", "synthetic", "Brokerage", [owner], default);
        result.NetPaidIn.Should().Be(0m);
        result.Figures.Single(figure => figure.Convention == "TimeWeighted").Value.Should().Be(0.0588m);
    }
}
