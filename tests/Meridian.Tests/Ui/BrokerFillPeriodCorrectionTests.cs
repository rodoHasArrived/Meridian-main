using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Reads the fund, entity and currency of a broker account, and follows a fill posted with them
/// through a period close, a correction and its independent approval in the database.
/// </summary>
public sealed class BrokerFillPeriodCorrectionTests
{
    private const string Fund = "synthetic-fund";
    private const string Tenant = "synthetic-tenant";
    private const string Company = "synthetic-company";
    private static readonly Guid SecurityId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AccountId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid EntityId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
    private static readonly BrokerFillLedgerScope Scope = new(Fund, EntityId.ToString("D"), "USD");

    [Theory]
    [InlineData(FundStructureNodeKindDto.Account)]
    [InlineData(FundStructureNodeKindDto.Entity)]
    [InlineData(FundStructureNodeKindDto.Fund)]
    [InlineData(FundStructureNodeKindDto.Sleeve)]
    [InlineData(FundStructureNodeKindDto.Vehicle)]
    public async Task Reader_TakesScopeFromTheFundAccountAndItsBook(FundStructureNodeKindDto owner)
    {
        var account = AccountSummary() with { SleeveId = Guid.NewGuid(), VehicleId = Guid.NewGuid() };
        var node = owner switch
        {
            FundStructureNodeKindDto.Account => AccountId,
            FundStructureNodeKindDto.Entity => EntityId,
            FundStructureNodeKindDto.Sleeve => account.SleeveId!.Value,
            FundStructureNodeKindDto.Vehicle => account.VehicleId!.Value,
            _ => account.FundId!.Value
        };

        (await Reader(account, Book(node, owner)).ReadAsync(AccountId.ToString("D"))).Should().Be(Scope);
    }

    [Fact]
    public async Task Reader_RefusesAnythingItWouldHaveToGuess()
    {
        var account = AccountSummary();
        var book = Book(AccountId, FundStructureNodeKindDto.Account);

        await Refuses(Reader(null, book), "*not a known fund account*");
        await Refuses(Reader(account with { EntityId = null }, book), "*names no legal entity*");
        await Refuses(Reader(account, null), "*is unavailable*");
        await Refuses(Reader(account, book with { BaseCurrency = "EUR" }), "*kept in EUR*");
        await Refuses(Reader(account, book with { FundStructureNodeId = Guid.NewGuid() }), "*does not belong to the Account*");
        await Refuses(Reader(account with { FundId = null }, Book(Guid.NewGuid(), FundStructureNodeKindDto.Fund)), "*does not belong to the Fund*");
        await Refuses(Reader(account with { SleeveId = Guid.NewGuid() }, Book(Guid.NewGuid(), FundStructureNodeKindDto.Sleeve)), "*does not belong to the Sleeve*");
        await Refuses(Reader(account, Book(Guid.NewGuid(), FundStructureNodeKindDto.Vehicle)), "*does not belong to the Vehicle*");
        await Refuses(Reader(account, Book(Guid.NewGuid(), FundStructureNodeKindDto.InvestmentPortfolio)), "*owner of kind InvestmentPortfolio*");

        static async Task Refuses(BrokerFillLedgerScopeReader reader, string message)
            => await reader.Invoking(value => value.ReadAsync(AccountId.ToString("D")))
                .Should().ThrowAsync<InvalidDataException>().WithMessage(message);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task FillInAClosedPeriod_CanBeCorrectedAfterIndependentApproval()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var store = database.JournalStore;
        await new PostgresFundProfileTenancyRegistry(database.Options).BindAsync(Fund, Tenant, Company);
        // Posting uses the default tenant setting, which refuses a caller that names no tenant.
        var strict = new PostgresLedgerJournalStore(database.Options, new RetainedAuthorityFundScopeTenantAccessor(),
            TenantScopeEnforcementOptions.FailClosed, postingAuthorities: LedgerPostgresTestDatabase.SyntheticFinancialPostingAuthorities);
        var book = await store.SaveLedgerBookAsync(Book(AccountId, FundStructureNodeKindDto.Account));
        var period = await store.SavePeriodAsync(new(Guid.NewGuid(), book.LedgerBookId, 2026, 11, "November",
            new(2026, 11, 1), new(2026, 11, 30), "Open", Start, null, 0), 0);
        var next = await store.SavePeriodAsync(new(Guid.NewGuid(), book.LedgerBookId, 2026, 12, "December",
            new(2026, 12, 1), new(2026, 12, 31), "Open", Start, null, 0), 0);
        (await strict.ResolveOwnerTenantAsync(book.LedgerBookId)).Should().Be(Tenant);
        await strict.Invoking(value => value.ResolveOwnerTenantAsync(Guid.NewGuid())).Should().ThrowAsync<UnauthorizedAccessException>();
        using var governed = new DurableLedgerPostingTarget(store);
        using var strictGoverned = new DurableLedgerPostingTarget(strict);
        var context = new TradeFillLedgerPostingContext("broker-scope", book.LedgerBookId, period.PeriodId, book.LedgerBookId,
            ExpectedPeriodVersion: period.Version);
        var securities = Securities();
        var root = Path.Combine(Path.GetTempPath(), "meridian-tests", "broker-correction", Guid.NewGuid().ToString("N"));
        await using var lots = new BrokerFillLotBook(Path.Combine(root, "lots"), Declare(), securities)
        {
            LedgerBookId = book.LedgerBookId,
            LedgerScopeSource = new BrokerFillLedgerScopeReader(strict, Accounts(AccountSummary()), book.LedgerBookId).ReadAsync
        };
        var buy = Fill(OrderSide.Buy, 10m, 100m, 1);
        var sale = Fill(OrderSide.Sell, 4m, 110m, 2, commission: 1m);
        // The second handoff has lost its acknowledgements, so it must find the database's copy identical.
        foreach (var handoffName in new[] { "handoff", "replay" })
        {
            await using var handoff = new WalTradeFillPostingStore(
                new TradeFillPostingStoreOptions(Path.Combine(root, handoffName), context), NullLogger<WalTradeFillPostingStore>.Instance);
            await using (var consumer = LedgerPostingConsumer.CreateWithAccountingAdapter(
                new GovernedTradeFillLedgerPostingTarget(strictGoverned, strict), NullLogger<LedgerPostingConsumer>.Instance, handoff, context,
                automatedAccounting: null, requireCurrentAccountingEvidence: true, securityValidationGate: ValidationGate(),
                drainTimeout: TimeSpan.FromSeconds(30), lotEvidence: lots,
                ownerTenant: ct => strict.ResolveOwnerTenantAsync(book.LedgerBookId, ct)))
            {
                await consumer.PublishAsync(buy);
                await consumer.PublishAsync(sale);
            }

            (await handoff.LoadPendingAsync()).Should().BeEmpty();
        }

        var posted = await store.GetByPeriodAsync(period.PeriodId);
        posted.Should().HaveCount(3);
        AssertScoped(posted.SelectMany(static record => record.Entry.Lines), Scope);
        posted.SelectMany(static record => record.Entry.Lines).Should().OnlyContain(line =>
            line.Dimensions!.InstrumentId == (line.Account.Symbol == null ? null : SecurityId));
        // Closing entries are not under test, so the period is locked without posting them.
        await store.SavePeriodAsync(period with { Status = "HardClosed", ClosedAt = Start.AddDays(29) }, period.Version);

        var configurationStore = new InMemoryAccountingConfigurationStore();
        await configurationStore.SaveAsync(new(Fund, book.LedgerBookId, AccountingConfigurationStatusDto.Draft, "v1", Start, [],
            [new("cash", "Assets:Cash", "Cash", "Asset"), new("securities", "Assets:Securities", "Securities", "Asset"),
             new("gain", "Revenue:Realized Gain", LedgerAccounts.RealizedGain.Name, "Revenue"),
             new("commission", "Expenses:Commission", LedgerAccounts.CommissionExpense.Name, "Expense")],
            [], [], [], [], TenantId: Tenant, CompanyId: Company));
        var audit = new InMemoryAccountingActionAuditStore();
        var configuration = new AccountingConfigurationService(configurationStore, audit);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, audit, securities, store, postingTarget: governed);
        var preparation = new PeriodAdjustmentPreparationService(store, new AutomatedJournalDraftIntakeService(workbench, drafts, configuration));

        // The sale and its commission are separate journals; each is reversed by its own correction.
        foreach (var source in posted.Where(record => record.Entry.Metadata.FillId == sale.FillId))
        {
            var draft = (await preparation.PrepareAsync(new(book.LedgerBookId, source.Entry.JournalEntryId, next.PeriodId, next.StartDate,
                $"correct-{source.Entry.JournalEntryId:N}", "The broker cancelled this sale."), "preparer", Tenant, Company)).Created.Should().ContainSingle().Which;
            draft.EntityId.Should().Be(EntityId.ToString("D"));
            (await store.GetByPeriodAsync(next.PeriodId)).Should().NotContain(
                record => record.SourceJournalEntryId == source.Entry.JournalEntryId, "preparing a correction must not post it");
            var review = $"evidence://review/tenant/{Tenant}/company/{Company}/book/{book.LedgerBookId:D}/journal/{draft.JournalEntryId:D}/approval-posting";
            var submitted = await workbench.SubmitApprovalAsync(new(draft.JournalEntryId, Fund, "preparer", draft.Version,
                Notes: "Submit correction", EvidenceLinks: [review], LedgerBookId: book.LedgerBookId, TenantId: Tenant, CompanyId: Company));
            var approved = await workbench.ApplyLifecycleActionAsync(new(draft.JournalEntryId, Fund, JournalEntryLifecycleActionDto.Approve,
                "controller", submitted.Version, Notes: "Reviewed", EvidenceLinks: [review], LedgerBookId: book.LedgerBookId, TenantId: Tenant, CompanyId: Company));
            await workbench.ApplyLifecycleActionAsync(new(draft.JournalEntryId, Fund, JournalEntryLifecycleActionDto.Post,
                "controller", approved.JournalEntry.Version, Notes: "Post", EvidenceLinks: [review], LedgerBookId: book.LedgerBookId, TenantId: Tenant, CompanyId: Company));

            var correction = (await store.GetByPeriodAsync(next.PeriodId))
                .Should().ContainSingle(record => record.SourceJournalEntryId == source.Entry.JournalEntryId).Which;
            correction.Entry.Lines.Select(static line => (line.Account.Name, line.Debit, line.Credit))
                .Should().BeEquivalentTo(source.Entry.Lines.Select(static line => (line.Account.Name, line.Credit, line.Debit)));
        }

        (await store.GetByPeriodAsync(period.PeriodId)).Should().BeEquivalentTo(posted, "the closed period stays as it was");
        var balances = await store.ReadTrialBalanceAsOfAsync(book.LedgerBookId, Start.AddMonths(2));
        balances[LedgerAccounts.Securities(LedgerSecurityKey.Resolved(SecurityId, "AAPL"), AccountId.ToString("D"))].Should().Be(1_000m);
        balances[LedgerAccounts.CashAccount(AccountId.ToString("D"))].Should().Be(-1_000m, "only the purchase still counts");
        Directory.Delete(root, recursive: true);
    }

    private static void AssertScoped(IEnumerable<LedgerEntry> lines, BrokerFillLedgerScope scope)
        => lines.Should().NotBeEmpty().And.OnlyContain(line => line.Dimensions != null
            && line.Dimensions.FundId == scope.FundId && line.Dimensions.EntityId == scope.EntityId
            && line.Currency != null && line.Currency.IsFunctionalCurrency && line.Currency.FunctionalCurrency == scope.Currency);

    private static BrokerFillLedgerScopeReader Reader(AccountSummaryDto? account, LedgerBookRecord? book)
    {
        var ledger = Substitute.For<ILedgerJournalStore>();
        var bookId = book?.LedgerBookId ?? Guid.NewGuid();
        ledger.GetLedgerBookAsync(bookId, Arg.Any<CancellationToken>()).Returns(book);
        return new(ledger, Accounts(account), bookId);
    }

    private static IAccountQueryService Accounts(AccountSummaryDto? account)
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.GetAccountAsync(AccountId, Arg.Any<CancellationToken>()).Returns(account);
        return accounts;
    }

    private static LedgerBookRecord Book(Guid node, FundStructureNodeKindDto kind)
        => new(Guid.NewGuid(), Fund, node, kind, "Broker book", "USD", Start, Start,
            AccountingPolicyId: "execution-trade-fill", AccountingPolicyVersion: "1");

    private static AccountSummaryDto AccountSummary()
        => new(AccountId, AccountTypeDto.Brokerage, EntityId, Guid.Parse("66666666-6666-6666-6666-666666666666"), null, null,
            "synthetic-account", "Broker account", "USD", "alpaca", true, Start.AddYears(-1), null, null, null, null, null);

    private static ISecurityMasterQueryService Securities()
    {
        var empty = JsonSerializer.SerializeToElement(new { });
        var security = new SecurityDetailDto(SecurityId, "Equity", SecurityStatusDto.Active, "Apple", "USD", empty, empty,
            [new(SecurityIdentifierKind.Ticker, "AAPL", true, DateTimeOffset.MinValue, null, null)], [], 1, DateTimeOffset.MinValue, null);
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        securities.GetByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(security);
        securities.FindTickerOwnersAsync("AAPL", Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns([new SecurityIdentityClaim(SecurityId, true)]);
        securities.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns([]);
        return securities;
    }

    private static ISecurityValidationGateService ValidationGate()
    {
        var gate = Substitute.For<ISecurityValidationGateService>();
        gate.ValidateSymbolAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(call => new SecurityValidationGateResultDto(
            call.Arg<SecurityValidationWorkflowDto>(), call.ArgAt<string>(0), SecurityId, IsResolved: true, IsBlocked: false,
            new SecurityValidationReportDto(SecurityId, "Security", Start, false, 0, 0, []), Snapshot: null));
        return gate;
    }

    private static BrokerFillLotOptions Declare()
        => new() { Accounts = [new BrokerAccountOpeningLots { FinancialAccountId = AccountId.ToString("D"), AsOf = Start.AddDays(-1) }] };

    // A broker reports times finer than the microseconds that the database keeps.
    private static TradeExecutedEvent Fill(OrderSide side, decimal quantity, decimal price, int hours, decimal commission = 0m)
        => new(Guid.NewGuid(), $"order-{hours}", "AAPL", side, quantity, price, commission, 0m, 0m, Start.AddHours(hours).AddTicks(1_234_567), AccountId.ToString("D"))
        {
            AccountingEvidenceVersion = 1
        };
}
