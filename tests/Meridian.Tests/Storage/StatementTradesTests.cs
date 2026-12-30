using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Accounting.StatementTrades;
using Meridian.Application.Reconciliation;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meridian.Tests.Storage;

/// <summary>
/// Purchases and sales of accepted statements on their way into the ledger and its tax lots. The account
/// opens on 1 January 2026 with 30 ABC bought in 2024 for 3,000. Every figure is synthetic.
/// </summary>
public sealed partial class StatementTradesTests : IClassificationPopulationSource
{
    private const string Tenant = "tenant-alpha";
    private const string Company = "company-alpha";
    private const string Poster = "poster";
    private static readonly DateOnly StatementDate = new(2025, 12, 31);
    private static readonly Guid Abc = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Xyz = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid January = Guid.Parse("d0000000-0000-0000-0000-000000000001");
    private static readonly Guid February = Guid.Parse("d0000000-0000-0000-0000-000000000002");
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _entity = Guid.NewGuid();
    private readonly Guid _book = Guid.NewGuid();
    private readonly Dictionary<Guid, SecurityDetailDto> _securities = new() { [Abc] = Security(Abc, "ABC"), [Xyz] = Security(Xyz, "XYZ") };
    private readonly List<CorporateActionDto> _actions = [];
    private readonly List<LedgerJournalEntryRecord> _journals = [];
    private readonly List<LedgerTaxLotRecord> _lots = [];
    private readonly List<string> _issues = [];
    private AcceptedFinancialTransaction[] _trades = [];
    private int _unenrolled;
    private string? _importedBy = "importer";

    private string Account => _account.ToString("D");

    [Theory]
    [InlineData("10", "10", "-100", null, "100", "0")]
    [InlineData("10", "10", "-101", "1", "101", "1")]
    [InlineData("10", "10", "-100", "1", "101", "1")]
    [InlineData("-10", "10", "99", "-1", "99", "1")]
    [InlineData("-10", "10", "100", "1", "99", "1")]
    [InlineData("300", "3.3333", "-1000", null, "1000", "0")]
    [InlineData("10", "10", "-150", "1", null, null)]
    [InlineData("10", "10", "100", null, null, null)]
    [InlineData("10", "0", "-100", null, null, null)]
    public void Cash_IsReadOnlyWhenQuantityPriceAndFeesExplainIt(string quantity, string price, string cash, string? fees, string? net, string? feesRead)
    {
        var read = StatementTradeCash.Read(Row(new(2026, 1, 5), N(quantity), N(price), N(cash), fees is null ? null : N(fees)));

        read.Should().Be(net is null ? null : new StatementTradeCash(N(net), N(feesRead!)));
    }

    [Fact]
    public async Task Review_SellsTheOldestLotsFirstAndIncludesFees()
    {
        Open();
        _trades =
        [
            Trade("s1", new(2026, 1, 20), -35m, 150m, 5248m, 2m),
            Trade("b1", new(2026, 1, 10), 10m, 120m, -1201m, 1m)
        ];

        var review = (await ReviewAsync()).Review!;

        review.Status.Should().Be(LedgerStatementTradesStatus.Ready, string.Join(" ", review.Blockers.Concat(review.Trades.Select(trade => trade.Reason))));
        review.Should().BeEquivalentTo(new { SaleMethod = OpenLotReliefMethod.Fifo, SaleMethodFixed = false, SelfAttested = false });
        review.Trades.Select(trade => trade.TradeId).Should().Equal("b1", "s1");
        review.Trades[0].Should().BeEquivalentTo(new { Status = LedgerStatementTradeStatus.Ready, Side = LedgerStatementTradeSide.Buy, NetCash = "1201", Cost = "1201", Gain = (string?)null });
        // 30 shares at 100 and 5 of the 10 bought for 1,201.
        review.Trades[1].Should().BeEquivalentTo(new { NetCash = "5248", Cost = "3600.5", Gain = "1647.5" });
        review.Trades[1].Lots.Select(lot => (lot.AcquiredDate, lot.Quantity)).Should().Equal((new(2024, 3, 1), "30"), (new(2026, 1, 10), "5"));
    }

    [Fact]
    public async Task Review_UsesTheChosenMethodUntilTheAccountHasOne()
    {
        Open();
        _trades = [Trade("b1", new(2026, 1, 10), 10m, 120m, -1200m), Trade("s1", new(2026, 1, 20), -5m, 150m, 750m)];

        (await ReviewAsync(method: OpenLotReliefMethod.Lifo)).Review!.Trades[1].Cost.Should().Be("600");
        (await ReviewAsync()).Review!.Trades[1].Cost.Should().Be("500");
        var service = Service(Journals(policy: LedgerTaxLotReliefMethod.Hifo));
        var review = (await service.ReviewAsync(_book, _account, January, OpenLotReliefMethod.Fifo, Tenant, Company, Poster))!.Review!;
        review.Should().BeEquivalentTo(new { SaleMethod = OpenLotReliefMethod.Hifo, SaleMethodFixed = true });
        review.Trades[1].Cost.Should().Be("600");
    }

    [Fact]
    public async Task Review_NamesEachTradeItCannotPostAndEverythingThatDependsOnIt()
    {
        Open();
        _trades =
        [
            Trade("a", new(2026, 1, 5), 1m, 0m, 0m),
            Trade("b", new(2026, 1, 6), 1m, 100m, -100m),
            Trade("c", new(2026, 1, 7), 1m, 50m, -50m, symbol: "GONE"),
            Trade("d", new(2026, 1, 8), -5m, 10m, 50m, symbol: "XYZ"),
            Trade("e", new(2026, 1, 9), 1m, 100m, -100m) with { Record = Row(new(2026, 1, 9), 1m, 100m, -100m) with { Currency = "EUR", Symbol = "OTHER" } }
        ];

        var review = (await ReviewAsync()).Review!;

        review.Status.Should().Be(LedgerStatementTradesStatus.Blocked);
        review.ReviewToken.Should().BeNull();
        review.Trades.Should().OnlyContain(trade => trade.Status == LedgerStatementTradeStatus.Blocked);
        Reason(review, "a").Should().Contain("no price or no cash");
        Reason(review, "b").Should().Contain("earlier trade of ABC");
        Reason(review, "c").Should().Contain("not matched to exactly one security");
        Reason(review, "d").Should().Contain("is for 5, and the books hold 0");
        Reason(review, "e").Should().Contain("is in EUR");
        var post = () => Service(Journals()).PostAsync(_book, new(_account, January, OpenLotReliefMethod.Fifo, "anything"), Tenant, Company, Poster);
        await post.Should().ThrowAsync<StatementTradeReviewException>();
    }

    [Fact]
    public async Task Review_MatchesOrderFillsOnceAndStopsForTradesTheyDoNotExplain()
    {
        Open();
        _journals.Add(Fill("activity-1", "Buy", 4m, 100m, new(2026, 1, 5, 15, 0, 0, TimeSpan.Zero), 1m));
        // 20:30 New York time on the 6th is already the 7th in UTC.
        _journals.Add(Fill(null, "Buy", 3m, 100m, new(2026, 1, 7, 1, 30, 0, TimeSpan.Zero)));
        _journals.Add(Fill(null, "Sell", 2m, 110m, new(2026, 1, 8, 15, 0, 0, TimeSpan.Zero)));
        _journals.Add(Fill(null, "Sell", 3m, 120m, new(2026, 1, 8, 16, 0, 0, TimeSpan.Zero)));
        _trades =
        [
            Trade("activity-1", new(2026, 1, 5), 4m, 100m, -402m, 2m),
            Trade("other-1", new(2026, 1, 6), 3m, 100m, -300m),
            Trade("whole", new(2026, 1, 8), -5m, 116m, 580m),
            Trade("extra", new(2026, 1, 9), 3m, 100m, -300m)
        ];

        var review = (await ReviewAsync()).Review!;

        review.Trades.Select(trade => trade.Status).Should().Equal(LedgerStatementTradeStatus.MatchedToOrder, LedgerStatementTradeStatus.MatchedToOrder,
            LedgerStatementTradeStatus.MatchedToOrder, LedgerStatementTradeStatus.Blocked);
        Reason(review, "activity-1").Should().Contain("fees of 2 and the order 1");
        Reason(review, "extra").Should().Contain("matches none of them");
    }

    [Fact]
    public async Task Review_WaitsForSplitsEarlierMonthsAndCompleteStatements()
    {
        Open();
        _actions.Add(new(Guid.NewGuid(), Abc, CorporateActionEventTypes.StockSplit, new(2026, 1, 15), null, null, null, 2m, null, null, null, null, null, null));
        _trades = [Trade("before", new(2026, 1, 12), -1m, 110m, 110m), Trade("after", new(2026, 1, 20), -1m, 60m, 60m)];
        _issues.Add("Incomplete retained import run-9.");
        _unenrolled = 1;

        var review = (await ReviewAsync()).Review!;
        Reason(review, "after").Should().Contain("on 2026-01-15 is not in the books yet");
        review.Trades[0].Status.Should().Be(LedgerStatementTradeStatus.Ready);
        review.Should().BeEquivalentTo(new { Status = LedgerStatementTradesStatus.Blocked, ReviewToken = (string?)null, Blockers = new[] { "Incomplete retained import run-9." } });
        review.Notes.Should().ContainSingle(note => note.Contains("1 accepted statement is not included"));

        _issues.Clear();
        (await ReviewAsync(February)).Review!.Blockers.Should().ContainSingle(text => text.StartsWith("2026-01 still has trades"));
    }

    [Fact]
    public async Task Review_NeedsAnOpeningAndKeepsToTheBooksOwnAccounts()
    {
        var view = await ReviewAsync();
        view.Review!.Blockers.Should().ContainSingle(text => text.Contains("no opening in the book"));
        view.Accounts.Should().ContainSingle();
        (await Service(Journals()).ReviewAsync(_book, Guid.NewGuid(), null, null, Tenant, Company, Poster)).Should().BeNull();
        Open();
        (await Service(Journals()).ReviewAsync(_book, _account, Guid.NewGuid(), null, Tenant, Company, Poster)).Should().BeNull();
        (await Service(Journals()).ReviewAsync(_book, _account, null, null, Tenant, Company, Poster))!.PeriodId.Should().Be(January, "it is the earliest open period");
    }

    [Theory]
    [InlineData("importer", false)]
    [InlineData("POSTER", true)]
    [InlineData("system", true)]
    [InlineData(null, true)]
    public async Task Review_CallsAnUnknownOrSameImporterSelfAttested(string? importedBy, bool selfAttested)
    {
        Open();
        _importedBy = importedBy;
        _trades = [Trade("b1", new(2026, 1, 10), 10m, 120m, -1200m)];
        (await ReviewAsync()).Review!.SelfAttested.Should().Be(selfAttested);
    }

    [Fact]
    public void Lot_SoldInThirdsKeepsAnExactCost()
    {
        // 20 of 30 shares is two thirds. Dividing first would leave digits that no journal can hold.
        Open();
        var lot = _lots.Single() with { OpenQuantity = 20m, Version = 2 };

        lot.ToOpenLot().OpenFunctionalCostBasis.Should().Be(2_000m);
        StatementTradePlanner.Relieve([lot], new(2026, 2, 1), 20m, LedgerTaxLotReliefMethod.Fifo)!.Single().Cost.Should().Be(2_000m);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Post_WritesTradesWithTheirLotsOnceAndLetsTheMonthClose()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var service = await OpenAsync(database);
        _trades =
        [
            Trade("s1", new(2026, 1, 12), -10m, 110m, 1100m),
            // 7 shares for 100.00 have no exact cost per share, so the ledger keeps two lots.
            Trade("b1", new(2026, 1, 13), 7m, 14.2857m, -100m, symbol: "XYZ"),
            Trade("s2", new(2026, 1, 20), -20m, 90m, 1798m, 2m),
            Trade("s3", new(2026, 1, 21), -7m, 15m, 105m, symbol: "XYZ")
        ];
        var before = (await service.ReviewAsync(_book, _account, January, null, Tenant, Company, Poster))!;
        before.Review!.Status.Should().Be(LedgerStatementTradesStatus.Ready, string.Join(" ", before.Review.Blockers.Concat(before.Review.Trades.Select(trade => trade.Reason))));
        before.Review.Trades.Select(trade => trade.Gain).Should().Equal("100", null, "-202", "5");
        before.Review.Notes.Should().ContainSingle(note => note.StartsWith("1 purchase has a cost"));
        var request = new PostLedgerStatementTradesRequest(_account, January, OpenLotReliefMethod.Fifo, before.Review.ReviewToken!);

        var stale = () => service.PostAsync(_book, request with { ReviewToken = "other" }, Tenant, Company, Poster);
        await stale.Should().ThrowAsync<StatementTradeReviewException>().WithMessage("*changed after this review*");
        var posted = (await service.PostAsync(_book, request, Tenant, Company, Poster))!.Review!;

        posted.Status.Should().Be(LedgerStatementTradesStatus.Complete);
        posted.Trades.Should().OnlyContain(trade => trade.Status == LedgerStatementTradeStatus.Posted);
        posted.Trades.Select(trade => (trade.Cost, trade.Gain)).Should().Equal(("1000", "100"), ("100", null), ("2000", "-202"), ("100", "5"));
        posted.Should().BeEquivalentTo(new { SaleMethod = OpenLotReliefMethod.Fifo, SaleMethodFixed = true });
        var retained = await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book));
        // The opening, three sales and a purchase in two lots.
        retained.Should().HaveCount(6);
        Balance(retained, LedgerAccounts.CashFor(Account)).Should().Be(1100m - 100m + 1798m + 105m);
        Balance(retained, LedgerAccounts.RealizedGainOrDefault(Account)).Should().Be(-105m);
        Balance(retained, LedgerAccounts.RealizedLossOrDefault(Account)).Should().Be(202m);
        foreach (var (security, symbol) in new[] { (Abc, "ABC"), (Xyz, "XYZ") })
            (await database.JournalStore.ListOpenTaxLotsAsync(_book, StatementTradePlanner.CarryingAccount(security, symbol, Account))).Should().BeEmpty();

        // The close check reads the same matching, so nothing is left unresolved.
        StatementTradeLedger.Read(await LoadAsync(Subject, January, default), retained).Should().OnlyContain(trade => trade.State == StatementTradeState.Posted);
        // The statement shows one purchase, so matching must not see two.
        var transactions = await new LedgerJournalInternalTransactionSource(database.JournalStore).GetTransactionsAsync(
            new InternalLedgerTransactionQuery("ACCT-1", [Account], new(2026, 1, 13), new(2026, 1, 13), "USD"));
        transactions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Quantity = 7m, NetAmount = -100m, TransactionType = "trade", ExternalTransactionId = "b1", Price = 14.2857m });
        var sales = await new LedgerJournalInternalTransactionSource(database.JournalStore).GetTransactionsAsync(
            new InternalLedgerTransactionQuery("ACCT-1", [Account], new(2026, 1, 20), new(2026, 1, 20), "USD"));
        sales.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Quantity = -20m, NetAmount = 1798m, TransactionType = "trade", ExternalTransactionId = "s2", Price = 90m });
        // A fill of the same security must wait, because its lots are in the ledger now.
        var guard = new BrokerFillLedgerScopeReader(database.JournalStore, Accounts(), _book);
        (await guard.HasStatementTradesAsync(Account, Abc)).Should().BeTrue();
        (await guard.HasStatementTradesAsync(Account, Guid.NewGuid())).Should().BeFalse();

        // Posting again changes nothing. A changed statement asks for a correction instead of a second entry.
        (await service.PostAsync(_book, request, Tenant, Company, Poster))!.Review!.Status.Should().Be(LedgerStatementTradesStatus.Complete);
        (await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book))).Should().HaveCount(6);
        _trades[0] = _trades[0] with { RevisionId = "v2" };
        Reason((await service.ReviewAsync(_book, _account, January, null, Tenant, Company, Poster))!.Review!, "s1").Should().Contain("different details");
        _trades = [Trade("late", new(2026, 1, 11), 1m, 100m, -100m), .. _trades[1..]];
        Reason((await service.ReviewAsync(_book, _account, January, null, Tenant, Company, Poster))!.Review!, "late").Should().Contain("sale of ABC on 2026-01-12 is already posted");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Post_StopsAtTheFirstRefusedTradeAndKeepsWholeTradesOnly()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var service = await OpenAsync(database);
        // The ledger holds version 1 of the security, so the second trade is refused.
        _securities[Xyz] = Security(Xyz, "XYZ") with { Version = 2 };
        _trades = [Trade("b1", new(2026, 1, 12), 1m, 100m, -100m), Trade("b2", new(2026, 1, 13), 7m, 14.2857m, -100m, symbol: "XYZ")];
        var review = (await service.ReviewAsync(_book, _account, January, null, Tenant, Company, Poster))!.Review!;

        var post = () => service.PostAsync(_book, new(_account, January, OpenLotReliefMethod.Fifo, review.ReviewToken!), Tenant, Company, Poster);

        await post.Should().ThrowAsync<StatementTradeReviewException>().WithMessage("1 of 2 trades posted*");
        var after = (await service.ReviewAsync(_book, _account, January, null, Tenant, Company, Poster))!.Review!;
        after.Trades.Select(trade => trade.Status).Should().Equal(LedgerStatementTradeStatus.Posted, LedgerStatementTradeStatus.Ready);
        (await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book))).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(UserPermission.AdminMaintenance, "tenant-alpha", HttpStatusCode.OK, HttpStatusCode.Conflict)]
    [InlineData(UserPermission.ViewLedgerReports, "tenant-alpha", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewReporting, "tenant-alpha", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.AdminMaintenance, "tenant-beta", HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    public async Task Endpoint_SeparatesReadingFromPostingAndKeepsToItsTenant(UserPermission permission, string tenant, HttpStatusCode read, HttpStatusCode post)
    {
        Open();
        _trades = [Trade("b1", new(2026, 1, 10), 10m, 120m, -1200m)];
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(_book, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(_book, "synthetic-entity", _entity,
            FundStructureNodeKindDto.Entity, "Entity book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync("synthetic-entity", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("synthetic-entity", Tenant, Company));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(books).AddSingleton(owners).AddSingleton(Service(Journals()));
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Poster;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            await next();
        });
        app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        var route = $"/api/ledger/books/{_book:D}/statement-trades";

        var reading = await app.GetTestClient().GetAsync($"{route}?accountId={_account:D}&saleMethod=Lifo");
        reading.StatusCode.Should().Be(read);
        if (read == HttpStatusCode.OK)
        {
            var trades = (await reading.Content.ReadFromJsonAsync<LedgerStatementTradesDto>())!;
            trades.CanPost.Should().Be(permission == UserPermission.AdminMaintenance);
            trades.Review.Should().BeEquivalentTo(new { Status = LedgerStatementTradesStatus.Ready, SaleMethod = OpenLotReliefMethod.Lifo });
        }

        // The token is not the reviewed one, so an authorized post is refused as changed.
        (await app.GetTestClient().PostAsJsonAsync(route, new PostLedgerStatementTradesRequest(_account, January, OpenLotReliefMethod.Fifo, "other")))
            .StatusCode.Should().Be(post);
    }

    private ClassificationSubject Subject => new(Tenant, Company, "synthetic-entity", _book, _account, _entity);

    public Task<ClassificationPopulation> LoadAsync(ClassificationSubject subject, Guid periodId, CancellationToken ct)
    {
        subject.Should().Be(Subject);
        var period = Periods().Single(candidate => candidate.PeriodId == periodId);
        return Task.FromResult(new ClassificationPopulation(new(subject, []), Book(), period,
            [.. _trades.Where(trade => trade.Record.TradeDate >= period.StartDate && trade.Record.TradeDate <= period.EndDate)], _unenrolled, true, _issues));
    }

    private async Task<LedgerStatementTradesDto> ReviewAsync(Guid? period = null, OpenLotReliefMethod? method = null)
        => (await Service(Journals()).ReviewAsync(_book, _account, period ?? January, method, Tenant, Company, Poster))!;

    private static string? Reason(LedgerStatementTradesReviewDto review, string id) => review.Trades.Single(trade => trade.TradeId == id).Reason;

    /// <summary>An opening as the ledger would return it, for tests that need no database.</summary>
    private void Open()
    {
        var command = Opening([AccountOpeningCommandBuilder.NewPosition(Scope(), Abc).Position]);
        _lots.AddRange(command.Lots.Select(lot => lot.AcquisitionLot!));
        _journals.AddRange(command.Lots.Select(lot => new LedgerJournalEntryRecord(lot.Journal.Entry, _book, January, null, null, 1, DateTimeOffset.UnixEpoch, RuleId: lot.Journal.RuleId)));
    }

    private async Task<StatementTradeService> OpenAsync(LedgerPostgresTestDatabase database, decimal? cashOnly = null)
    {
        await database.JournalStore.SaveLedgerBookAsync(Book());
        foreach (var period in Periods())
            await database.JournalStore.SavePeriodAsync(period, 0);
        var authority = await database.SeedLotReferenceAuthorityAsync(_book, Abc, Guid.NewGuid(), financialAccountId: Account);
        await database.SeedLotReferenceAuthorityAsync(_book, Xyz, Guid.NewGuid());
        await database.JournalStore.PostAccountOpeningAsync(cashOnly is { } cash
            ? AccountOpeningCommandBuilder.Build(Scope(), cash, [], new Dictionary<Guid, Meridian.Contracts.AssetOperations.BookPositionDto>())
            : Opening([authority.Position]));
        return Service(database.JournalStore, authority.Positions);
    }

    private AccountOpeningScope Scope()
    {
        var document = new AccountOpeningDocument("opening", "evidence://opening", new string('c', 64), "Synthetic broker", "Opening");
        return new(Book(), Periods()[0] with { Version = 1 }, _account, _entity, StatementDate, "opener", true, new(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), document, document);
    }

    private LedgerAccountOpeningCommand Opening(IReadOnlyList<Meridian.Contracts.AssetOperations.BookPositionDto> positions)
        => AccountOpeningCommandBuilder.Build(Scope(), 0m,
            [new(_securities[Abc], "ABC", "lot-1", new(2024, 3, 1), new(2024, 3, 1), new(30m, 100m, 3_000m))], positions.ToDictionary(position => position.SecurityId));

    private StatementTradeService Service(ILedgerJournalStore journals, IInstrumentPositionProjectionStore? positions = null)
    {
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => _securities.GetValueOrDefault(call.ArgAt<Guid>(0)));
        securities.GetCorporateActionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => _actions.Where(action => action.SecurityId == call.ArgAt<Guid>(0)).ToArray());
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            _securities.Values.FirstOrDefault(security => security.DisplayName == call.ArgAt<ResolveSecurityRequest>(0).IdentifierValue) is { } found
                ? SecurityCanonicalResolution.Resolve(found.SecurityId) : SecurityCanonicalResolution.NotFound);
        var imports = Substitute.For<ICanonicalStatementStore>();
        imports.GetImportAsync("run-1", Arg.Any<CancellationToken>()).Returns(_ => _importedBy is null ? null
            : new BrokerStatementImportResult(new CanonicalStatementImport("run-1", "Synthetic broker", new(2026, 1, 31), DateTimeOffset.UnixEpoch, "statement.csv", new string('d', 64), 1, 1)
            { ImportedBy = _importedBy }, []));
        return new(journals, journals as ILedgerPurchaseSetStore ?? Substitute.For<ILedgerPurchaseSetStore>(),
            journals as IAtomicTaxLotJournalStore ?? Substitute.For<IAtomicTaxLotJournalStore>(), this, imports, Accounts(), securities, resolver,
            positions ?? Substitute.For<IInstrumentPositionProjectionStore>());
    }

    private IAccountQueryService Accounts()
    {
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.ListAccountsAsync(null, true, null, Arg.Any<CancellationToken>()).Returns([
            new AccountSummaryDto(_account, AccountTypeDto.Brokerage, _entity, null, null, null, "A-1", "Synthetic account", "USD", "Synthetic broker", true, DateTimeOffset.UnixEpoch, null, null, null, null, null),
            new AccountSummaryDto(Guid.NewGuid(), AccountTypeDto.Brokerage, Guid.NewGuid(), null, null, null, "A-2", "Someone else's", "USD", null, true, DateTimeOffset.UnixEpoch, null, null, null, null, null)]);
        return accounts;
    }

    private ILedgerJournalStore Journals(LedgerTaxLotReliefMethod? policy = null)
    {
        var journals = Substitute.For<ILedgerJournalStore>();
        journals.GetLedgerBookAsync(_book, Arg.Any<CancellationToken>()).Returns(Book());
        journals.ListPeriodsAsync(_book, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns(Periods());
        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var query = call.ArgAt<LedgerJournalEntryQuery>(0);
            return _journals.Where(record => (query.JournalEntryId is null || record.Entry.JournalEntryId == query.JournalEntryId)
                && (query.RuleIds is not { Count: > 0 } rules || rules.Contains(record.RuleId!))).ToArray();
        });
        journals.ListOpenTaxLotsAsync(_book, Arg.Any<LedgerAccount>(), Arg.Any<CancellationToken>())
            .Returns(call => _lots.Where(lot => lot.Account == call.ArgAt<LedgerAccount>(1)).ToArray());
        journals.ListTaxLotPoliciesAsync(_book, Arg.Any<CancellationToken>()).Returns(policy is not { } method ? []
            : [new(Guid.NewGuid(), _book, StatementTradePlanner.CarryingAccount(Abc, "ABC", Account), method, "chosen", new(2026, 1, 1), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)]);
        return journals;
    }

    private LedgerJournalEntryRecord Fill(string? activityId, string side, decimal quantity, decimal price, DateTimeOffset at, decimal commission = 0m)
    {
        var id = Guid.NewGuid();
        var tags = new Dictionary<string, string>
        {
            ["tradeFill.side"] = side,
            ["quantity"] = quantity.ToString(CultureInfo.InvariantCulture),
            ["tradeFill.price"] = price.ToString(CultureInfo.InvariantCulture),
            ["tradeFill.commission"] = commission.ToString(CultureInfo.InvariantCulture)
        };
        if (activityId is not null)
            tags["brokerActivityId"] = activityId;
        return new(new JournalEntry(id, at, "Fill",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashFor(Account), 1m, 0m, "Fill"),
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CapitalAccountFor(Account), 0m, 1m, "Fill")
        ], new JournalEntryMetadata(ActivityType: "trade-fill", Symbol: "ABC", SecurityId: Abc, FinancialAccountId: Account,
            EffectiveDate: DateOnly.FromDateTime(at.UtcDateTime), Tags: tags)), _book, January, null, null, 1, at);
    }

    private static decimal Balance(IEnumerable<LedgerJournalEntryRecord> journals, LedgerAccount account)
        => journals.SelectMany(record => record.Entry.Lines).Where(line => line.Account == account).Sum(line => line.Debit - line.Credit);

    private AcceptedFinancialTransaction Trade(string id, DateOnly date, decimal quantity, decimal price, decimal cash, decimal? fees = null, string symbol = "ABC")
        => new(id, "v1", "run-1", "Synthetic broker", Guid.Empty, Row(date, quantity, price, cash, fees) with { Symbol = symbol, ExternalTransactionId = id });

    private static StatementCanonicalRecord Row(DateOnly date, decimal quantity, decimal price, decimal cash, decimal? fees = null)
        => new(StatementRecordKind.Transaction, "ACCT-1", "ABC", quantity, price, cash, "trade", date, date.AddDays(1), "USD", fees);

    private LedgerAccountingPeriod[] Periods() =>
    [
        new(January, _book, 2026, 1, "2026-01", new(2026, 1, 1), new(2026, 1, 31), "Open", DateTimeOffset.UnixEpoch, null, 0),
        new(February, _book, 2026, 2, "2026-02", new(2026, 2, 1), new(2026, 2, 28), "Open", DateTimeOffset.UnixEpoch, null, 0)
    ];

    private LedgerBookRecord Book() => new(_book, "synthetic-entity", _entity, FundStructureNodeKindDto.Entity, "Entity book", "USD",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static decimal N(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static SecurityDetailDto Security(Guid id, string ticker)
    {
        var none = JsonSerializer.SerializeToElement(new { });
        var from = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new(id, "Equity", SecurityStatusDto.Active, ticker, "USD", none, none, [new(SecurityIdentifierKind.Ticker, ticker, true, from)], [], 1, from, null);
    }
}
