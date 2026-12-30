using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Ledger;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.Storage;

public sealed partial class AutomatedPostingGrantTests
{
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public Task SyntheticFillWorkflow_PostsAtomicLotsFeesAndFIFOWithRestartAndRevocationRecovery()
        => RunSyntheticFillWorkflowAsync(Timestamp, new(2026, 5, 1));

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public Task SyntheticFillWorkflow_PostsAYearEndEveningFillInTheClosingMonth()
        => RunSyntheticFillWorkflowAsync(YearEndEveningFill, new(2026, 12, 1), verify: async (database, scope, period) =>
        {
            var store = database.JournalStore;
            var bookId = period.LedgerBookId!.Value;
            foreach (var fill in (await store.GetByPeriodAsync(period.PeriodId)).Where(record => record.Entry.Metadata.FillId is not null))
                JournalAccountingDate.For(fill.Entry).Should().Be(new DateOnly(2026, 12, 31), "the retained journal keeps what placed it");
            var soft = await store.SavePeriodAsync(period with { Status = "SoftClosed" }, period.Version);
            await store.AppendAsync(BuildSyntheticClosingEntry(scope, soft.Version, await store.GetByPeriodAsync(period.PeriodId)));
            var occurred = await store.ReadTrialBalanceAsOfAsync(bookId, YearEndEveningFill);
            await store.SaveHardClosedPeriodAsync(soft with { Status = "HardClosed", ClosedAt = YearEndEveningFill }, soft.Version,
                new PeriodCloseEventRecord(Guid.NewGuid(), period.PeriodId, "SoftClosed", "HardClosed", "controller", "Month closed", YearEndEveningFill));

            // The close holds the fills because they belong to December.
            var close = await store.GetCloseSnapshotAsync(period.PeriodId);
            close!.VerifyIntegrity().Entries.Count(record => record.Entry.Metadata.FillId is not null).Should().Be(5);

            // A balance is asked for at an instant: at midnight UTC the fills had not happened yet, and from
            // then on they count once, exactly as without the checkpoint the close wrote.
            var restarted = database.RestartJournalStore();
            CashBalance(await restarted.ReadTrialBalanceAsOfAsync(bookId, DecemberEnd)).Should().Be(100_000m);
            (await restarted.ReadTrialBalanceAsOfAsync(bookId, YearEndEveningFill)).Should().BeEquivalentTo(occurred);
            CashBalance(occurred).Should().Be(94_397.75m);
        });

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public Task SyntheticFillWorkflow_PostsAMonthEndWeekendFillInTheNextMonthAfterTheOldOneIsHardClosed()
        => RunSyntheticFillWorkflowAsync(MonthEndWeekendFill, new(2027, 2, 1), hardClosedOpeningMonth: new(2027, 1, 1),
            verify: async (database, _, period) =>
            {
                var store = database.RestartJournalStore();
                var periods = await store.ListPeriodsAsync(ledgerBookId: period.LedgerBookId);
                var january = periods.Single(item => item.EndDate == new DateOnly(2027, 1, 31));
                (await store.GetCloseSnapshotAsync(january.PeriodId))!.VerifyIntegrity().Entries.Should().ContainSingle(
                    "the fills belong to February");

                // The fills happened on 30 January, before January's checkpoint instant, though they were posted after it.
                CashBalance(await store.ReadTrialBalanceAsOfAsync(period.LedgerBookId!.Value, MonthEndWeekendFill.AddTicks(-10))).Should().Be(100_000m);
                CashBalance(await store.ReadTrialBalanceAsOfAsync(period.LedgerBookId!.Value, MonthEndWeekendFill.AddDays(2))).Should().Be(94_397.75m);
            });

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public Task AStatementCanConfirmAutomatedFillsOnlyWithAllTheirLotsAndCharges()
    {
        var account = Guid.NewGuid();
        return RunSyntheticFillWorkflowAsync(Timestamp, new(2026, 5, 1), linkedAccount: account, verify: async (database, scope, period) =>
        {
            var store = database.RestartJournalStore();
            var book = (await store.GetLedgerBookAsync(scope.LedgerBookId))!;
            var posted = (await store.GetByPeriodAsync(period.PeriodId)).ToArray();
            var subject = new ClassificationSubject(TenantId, "synthetic", book.FundProfileId, book.LedgerBookId,
                account, book.FundStructureNodeId);
            var date = DateOnly.FromDateTime(Timestamp.UtcDateTime);
            AcceptedFinancialTransaction Trade(string order, decimal units, decimal price, decimal amount, decimal fees, decimal? gain)
            {
                var fill = posted.Single(j => j.Entry.Metadata.ActivityType == "execution.trade-fill" &&
                    j.Entry.Metadata.Tags!["source.orderId"] == order).Entry.Metadata;
                return new(order, "v1", "run", "Synthetic", Guid.NewGuid(),
                    new(StatementRecordKind.Transaction, scope.FinancialAccountId, "AAPL", units, price, amount,
                        units > 0 ? "Buy" : "Sell", date, Currency: "USD", FeesCommission: fees,
                        ExternalTransactionId: fill.FillId!.Value.ToString("D"), OrderId: order)
                    { SecurityId = fill.SecurityId, ReportedRealizedGain = gain });
            }
            var buy = Trade("synthetic-buy", 100m, 100m, -10001.25m, 1.25m, null);
            var sell = Trade("synthetic-sell", -40m, 110m, 4399m, 1m, 399m);
            var population = new ClassificationPopulation(new(subject, []), book, period, [buy, sell], 0, false, []);
            async Task<ClassificationDecision> Read(AcceptedFinancialTransaction row, LedgerJournalEntryRecord[] journals)
            {
                var disposition = new ClassificationDisposition(population, [], journals);
                await disposition.Trades.VerifyAsync(population, journals, store, default);
                return disposition.Evaluate(row);
            }

            var purchased = await Read(buy, posted);
            purchased.Status.Should().Be(ClassificationStatus.Posted, purchased.Explanation);
            purchased.Trade.Should().BeEquivalentTo(new { FromOrder = true, Cash = -10001.25m, Basis = 10000m, Fees = 1.25m });
            purchased.Trade!.Journals.Should().HaveCount(3);
            var sale = await Read(sell, posted);
            sale.Status.Should().Be(ClassificationStatus.Posted, sale.Explanation);
            sale.Trade.Should().BeEquivalentTo(new { FromOrder = true, Cash = 4399m, Basis = 4000m, NetGain = 399m });
            sale.Trade!.Lots.Single().LotId.Should().Be(purchased.Trade.Lots.Single().LotId);
            sale.Trade.Lots.Single().Quantity.Should().Be(40m);
            foreach (var charge in purchased.Trade.Journals.Where(j => j.MutationBatchId is null))
                (await Read(buy, posted.Where(j => j.Entry.JournalEntryId != charge.JournalId).ToArray()))
                    .Status.Should().Be(ClassificationStatus.CorrectionRequired);
            (await store.GetByPeriodAsync(period.PeriodId)).Should().HaveCount(6);
        });
    }

    private static readonly DateTimeOffset DecemberEnd = new(2026, 12, 31, 23, 59, 59, TimeSpan.Zero);

    private static decimal CashBalance(IReadOnlyDictionary<LedgerAccount, decimal> balances)
        => balances.Single(pair => pair.Key.Name == "Cash").Value;

    private static async Task RunSyntheticFillWorkflowAsync(DateTimeOffset at, DateOnly periodStart,
        DateOnly? hardClosedOpeningMonth = null,
        Func<LedgerPostgresTestDatabase, AutomatedPostingGrantReferenceDto, LedgerAccountingPeriod, Task>? verify = null,
        Guid? linkedAccount = null)
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var scope = await CreateScopeAsync(database, periodStart: periodStart);
        if (linkedAccount.HasValue)
            scope.Reference = scope.Reference with { FinancialAccountId = linkedAccount.Value.ToString("D") };
        var accountId = scope.Reference.FinancialAccountId;
        var securityId = Guid.NewGuid();
        var positionId = Guid.NewGuid();
        var authority = await database.SeedLotReferenceAuthorityAsync(scope.Reference.LedgerBookId, securityId, positionId,
            financialAccountId: accountId);
        var chart = new[]
        {
            new ChartOfAccountsNodeDto("cash", "Assets:Cash", "Cash", "Asset"),
            new ChartOfAccountsNodeDto("securities", "Assets:Securities", "Securities", "Asset"),
            new ChartOfAccountsNodeDto("gains", "Revenue:Gains", "Realized Gain", "Revenue"),
            new ChartOfAccountsNodeDto("losses", "Expenses:Losses", "Realized Loss", "Expense"),
            new ChartOfAccountsNodeDto("commissions", "Expenses:Commissions", "Commissions", "Expense"),
            new ChartOfAccountsNodeDto("fees", "Expenses:Fees", "Fees", "Expense")
        };
        var workspace = scope.Workspace with { ChartOfAccounts = chart };
        await database.AccountingConfigurationStore.SaveAsync(workspace);
        // Fills post to the SecurityId-keyed carrying account (Security Master review F2); the FIFO policy
        // and the lot reads use that same account, with the ticker kept as its display symbol.
        var carrying = new LedgerAccount("Securities", LedgerAccountType.Asset, "AAPL", accountId, securityId);
        await database.JournalStore.SaveTaxLotPolicyAsync(new LedgerAccountTaxLotPolicyRecord(Guid.NewGuid(),
            scope.Reference.LedgerBookId, carrying, LedgerTaxLotReliefMethod.Fifo, "fifo-v1", periodStart, Timestamp, Timestamp));
        var config = Substitute.For<IAccountingConfigurationService>();
        config.GetWorkspaceAsync(Arg.Any<string>(), scope.Reference.LedgerBookId, Arg.Any<CancellationToken>(), TenantId, null)
            .Returns(workspace);
        var policies = new AccountingPolicyService();
        var policySnapshot = await policies.CreatePolicyAsync(new CreateAccountingPolicyRequest(AccountingBasisKindDto.Primary,
            scope.Reference.PolicyId, scope.Reference.PolicyVersion, "Synthetic fill policy", periodStart,
            RulePack: new AccountingPolicyRulePackDto("synthetic", "v1",
            [
                new("execution.trade-fill", AccountingTreatmentKindDto.General, SourceEventType: "execution.trade-fill", RequiresApproval: false, AllowsAutoPosting: true),
                new("execution.trade-commission", AccountingTreatmentKindDto.Expense, SourceEventType: "execution.trade-commission", RequiresApproval: false, AllowsAutoPosting: true),
                new("execution.trade-fee", AccountingTreatmentKindDto.Expense, SourceEventType: "execution.trade-fee", RequiresApproval: false, AllowsAutoPosting: true)
            ])));
        if (hardClosedOpeningMonth is { } openingMonth)
        {
            var month = await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(Guid.NewGuid(),
                scope.Reference.LedgerBookId, openingMonth.Year, openingMonth.Month, "Synthetic prior month", openingMonth,
                openingMonth.AddMonths(1).AddDays(-1), "Open", Timestamp, null, 0), 0);
            await database.JournalStore.AppendAsync(BuildSyntheticFillOpening(
                scope.Reference with { PeriodId = month.PeriodId }, month.Version, openingMonth));
            month = await database.JournalStore.SavePeriodAsync(month with { Status = "SoftClosed" }, month.Version);
            await database.JournalStore.SaveHardClosedPeriodAsync(month with { Status = "HardClosed", ClosedAt = at }, month.Version,
                new PeriodCloseEventRecord(Guid.NewGuid(), month.PeriodId, "SoftClosed", "HardClosed", "controller", "Month closed", at));
        }
        else
        {
            await database.JournalStore.AppendAsync(BuildSyntheticFillOpening(scope.Reference, scope.Period.Version, periodStart));
        }
        var grant = await database.JournalStore.ActivateWithPolicyAsync(Activation(scope.Reference), policySnapshot,
            "synthetic-operator", TenantId);
        var securities = Substitute.For<ISecurityMasterQueryService>();
        var json = JsonSerializer.SerializeToElement(new { });
        securities.GetByIdAsync(securityId, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(securityId,
            "Equity", SecurityStatusDto.Active, "AAPL synthetic", "USD", json, json, [], [], authority.Security.Version,
            authority.Security.EffectiveFrom, null));
        var positions = Substitute.For<IAssetOperationsQueryService>();
        positions.GetOperationsAsync(securityId, Arg.Any<CancellationToken>()).Returns(new AssetOperationsDetailDto(
            new(securityId, "Equity", "AAPL synthetic", "AAPL", []), [], [], [], [], [], [], [], [],
            new(securityId, "Ready", [], [], [], [], Timestamp, "Synthetic", null), [])
        { BookPositions = [authority.Position] });
        var options = new AutomatedTradeFillAccountingOptions
        {
            Grant = grant.Reference,
            CashAccountPath = chart[0].Path,
            SecuritiesAccountPath = chart[1].Path,
            RealizedGainAccountPath = chart[2].Path,
            RealizedLossAccountPath = chart[3].Path,
            CommissionAccountPath = chart[4].Path,
            FeeAccountPath = chart[5].Path
        };
        var root = Path.Combine(Path.GetTempPath(), "meridian-synthetic-fill-pg", Guid.NewGuid().ToString("N"));
        var context = new TradeFillLedgerPostingContext("synthetic-pg/v2", grant.Reference.LedgerBookId,
            grant.Reference.PeriodId, grant.Reference.LedgerBookId, grant.Reference.PolicyId, grant.Reference.PolicyVersion,
            scope.Period.Version, 2);
        using var target = new DurableLedgerPostingTarget(database.JournalStore);
        AutomatedTradeFillAccountingService Create() => new(options, root, database.JournalStore, database.JournalStore,
            target, new ConfiguredLedgerAccountResolver(config), new AccountingAutomaticPostingPolicyValidator(new AccountingPolicyService()), securities, positions);
        var buy = new TradeExecutedEvent(Guid.NewGuid(), "synthetic-buy", "AAPL", OrderSide.Buy,
            100m, 100m, 1m, 0m, 0m, at, accountId)
        { SourceMode = "Synthetic", SettlementCurrency = "USD", Fees = [new("fee-1", "Exchange", 0.25m, "USD")] };
        try
        {
            var first = await Create().PostAsync(buy, context, securityId);
            first.Should().HaveCount(3);
            var lots = await database.JournalStore.ListOpenTaxLotsAsync(context.LedgerBookId, carrying);
            lots.Should().ContainSingle();
            lots[0].OpenQuantity.Should().Be(100m);
            lots[0].Acquisition!.FunctionalCostBasis.Should().Be(10_000m);
            var sale = buy with
            {
                FillId = Guid.NewGuid(),
                OrderId = "synthetic-sell",
                Side = OrderSide.Sell,
                FilledQuantity = 40m,
                FillPrice = 110m,
                RealizedPnl = 123456m,
                Fees = null
            };
            var sold = await Create().PostAsync(sale, context, securityId);
            sold[0].Lines.Single(line => line.Account.Name == "Realized Gain").Credit.Should().Be(400m);
            lots = await database.JournalStore.ListOpenTaxLotsAsync(context.LedgerBookId, carrying);
            lots.Single().OpenQuantity.Should().Be(60m);
            lots.Single().ToOpenLot().OpenFunctionalCostBasis.Should().Be(6000m);
            await database.JournalStore.RevokeAsync(grant.Reference.GrantId, grant.Reference.Version, "operator", TenantId);
            var replay = await Create().PostAsync(buy, context, securityId);
            replay.Select(journal => journal.JournalEntryId).Should().Equal(first.Select(journal => journal.JournalEntryId));
            var entries = await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: context.LedgerBookId));
            entries.Should().HaveCount(6);
            entries.Where(record => record.Entry.Metadata.FillId is not null).Should().HaveCount(5)
                .And.OnlyContain(record => record.PeriodId == context.PeriodId);
            entries.Sum(record => record.Entry.Lines.Where(line => line.Account.Name == "Cash").Sum(line => line.Debit - line.Credit))
                .Should().Be(94397.75m);
            entries.Should().OnlyContain(record => record.Entry.IsBalanced);
            var forbidden = () => Create().PostAsync(buy with { FillId = Guid.NewGuid() }, context, securityId);
            await forbidden.Should().ThrowAsync<InvalidOperationException>().WithMessage("*inactive, changed, or missing*");
            if (verify is not null)
                await verify(database, scope.Reference, (await database.JournalStore.GetPeriodAsync(context.PeriodId))!);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    /// <summary>Transfers the month's income to retained earnings so the month can be hard-closed.</summary>
    private static LedgerJournalEntryWrite BuildSyntheticClosingEntry(AutomatedPostingGrantReferenceDto scope, long periodVersion,
        IReadOnlyList<LedgerJournalEntryRecord> month)
    {
        var write = BuildSyntheticFillOpening(scope, periodVersion, new(2026, 12, 31));
        var id = write.Entry.JournalEntryId;
        var at = write.Entry.Timestamp;
        var description = write.Entry.Description;
        LedgerEntry Line(LedgerAccount account, decimal net, LedgerLineDimensionSet? dimensions) => new(Guid.NewGuid(), id, at, account,
            Math.Max(net, 0m), Math.Max(-net, 0m), description, dimensions,
            new LedgerEntryCurrency("USD", "USD", Math.Max(net, 0m), Math.Max(-net, 0m), 1m));
        var income = month.SelectMany(record => record.Entry.Lines)
            .Where(line => line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense)
            .Select(line => Line(line.Account, line.Credit - line.Debit, line.Dimensions)).ToList();
        income.Add(Line(new LedgerAccount("Capital", LedgerAccountType.Equity, FinancialAccountId: scope.FinancialAccountId),
            income.Sum(line => line.Credit - line.Debit), null));
        return write with
        {
            Entry = new JournalEntry(id, at, description, income, write.Entry.Metadata with { ActivityType = "closing" }),
            PostingKind = LedgerPostingKindDto.ClosingEntry
        };
    }

    private static LedgerJournalEntryWrite BuildSyntheticFillOpening(AutomatedPostingGrantReferenceDto scope, long periodVersion,
        DateOnly date)
    {
        var id = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        const string description = "Reviewed synthetic opening cash";
        var entry = new JournalEntry(id, at, description,
        [
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset,
                FinancialAccountId: scope.FinancialAccountId), 100000m, 0m, description,
                currency: new LedgerEntryCurrency("USD", "USD", 100000m, 0m, 1m)),
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Capital", LedgerAccountType.Equity,
                FinancialAccountId: scope.FinancialAccountId), 0m, 100000m, description,
                currency: new LedgerEntryCurrency("USD", "USD", 0m, 100000m, 1m))
        ], new JournalEntryMetadata(ActivityType: "opening-balance", FinancialAccountId: scope.FinancialAccountId,
            LedgerBook: scope.LedgerBookId.ToString("D"), EffectiveDate: DateOnly.FromDateTime(at.UtcDateTime), IdempotencyKey: "opening:" + id));
        var command = new AccountingPostingCommandDto(commandId, scope.LedgerBookId, scope.PeriodId,
            DateOnly.FromDateTime(at.UtcDateTime), at, entry.Metadata.IdempotencyKey!,
            SourceEventId: id, ExpectedVersion: periodVersion, SourceEventType: "synthetic.reviewed-opening",
            ApprovalState: AccountingPostingApprovalStateDto.Approved, ApprovalId: "opening-review",
            Evidence: [new AccountingPostingEvidenceReferenceDto("opening-review", "evidence://synthetic/opening",
                AccountingPostingEvidenceKindDto.Source, "Synthetic", at, "opening-preparer")], LedgerBookId: scope.LedgerBookId)
        { Actor = "opening-poster", Provenance = Meridian.Contracts.Operations.DataProvenance.Simulated };
        return new LedgerJournalEntryWrite(entry, scope.LedgerBookId, scope.PeriodId, commandId,
            AccountingPolicyId: scope.PolicyId, AccountingPolicyVersion: scope.PolicyVersion,
            SourceEventId: id, PostingCommand: command, LedgerBookId: scope.LedgerBookId);
    }

}
