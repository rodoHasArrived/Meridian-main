using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Accounting.MonthClose;
using Meridian.Application.Accounting.StatementTrades;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Keys = Meridian.Contracts.Ledger.LedgerMonthCloseCheckKeys;
using State = Meridian.Contracts.Ledger.LedgerMonthCloseCheckStatus;

namespace Meridian.Tests.Storage;

/// <summary>What a month still needs, for the same synthetic account: 30 ABC from the opening and no cash.</summary>
public sealed partial class StatementTradesTests
{
    private static readonly DateOnly MonthEnd = new(2026, 1, 31);
    private readonly Dictionary<string, string> _controls = new() { ["classification"] = "Ready", ["statement-continuity"] = "Ready", ["import-completeness"] = "Ready" };
    private readonly List<CloseReadinessBlockerDto> _blockers = [];
    private readonly List<FinancialOperationsQueueRowDto> _tasks = [];
    private readonly List<ManualJournalEntryDraftDto> _drafts = [];
    private string[] _gaps = [];
    private bool _coverageFails;
    private bool _covered = true;
    private bool _started = true;
    private bool _bound = true;
    private LedgerPeriodStatusDto _status = LedgerPeriodStatusDto.SoftClosed;
    private decimal _credits = 100m;
    private (DateOnly Date, decimal Cash, string Import, CustodianPositionLineDto[] Lines)? _statement;

    [Theory]
    [InlineData("0", "30", State.Done, "agree with the cash and every quantity")]
    [InlineData("12.5", "30", State.Open, "Cash: the books hold 0 USD and the statement 12.5, a difference of -12.5.")]
    [InlineData("0", "29.5", State.Open, "ABC: the books hold 30 and the statement 29.5.")]
    [InlineData("0", "0", State.Open, "ABC: the books hold 30 and the statement 0.")]
    public async Task Agreement_ComparesCashAndQuantitiesExactly(string cash, string quantity, State status, string text)
    {
        Open();
        _statement = (MonthEnd, N(cash), "run-1", [Line("ABC", N(quantity))]);

        var check = await AgreementAsync();

        check.Status.Should().Be(status);
        string.Join(" ", check.Items.Prepend(check.Summary)).Should().Contain(text);
    }

    [Fact]
    public async Task Agreement_FindsASecurityTheBooksDoNotHoldAndReadsShortsAsNegative()
    {
        Open();
        _statement = (MonthEnd, 0m, "run-1", [Line("ABC", 30m), Line("XYZ", 4m), Line("ZZZ", 2m) with { IsShort = true }]);

        (await AgreementAsync()).Items.Should().BeEquivalentTo("XYZ: the books hold none and the statement 4.", "ZZZ: the books hold none and the statement -2.");
    }

    [Fact]
    public async Task Agreement_ExplainsCashOfTradesThatSettleLater()
    {
        Open();
        _statement = (MonthEnd, 0m, "run-1", [Line("ABC", 30m)]);
        _journals.Add(CashEntry(-100m));
        var trade = new LedgerStatementTradeDto("b1", new DateOnly(2026, 1, 30), new DateOnly(2026, 2, 2), LedgerStatementTradeStatus.Posted, LedgerStatementTradeSide.Buy, "ABC", "1", "100", "0", "100", "100", null, [], null);

        var settled = await AgreementAsync(trade);
        settled.Status.Should().Be(State.Done);
        settled.Summary.Should().Contain("leaves out 100 USD of trades that settle after 2026-01-31");
        (await AgreementAsync(trade with { SettlementDate = MonthEnd })).Status.Should().Be(State.Open, "a settled trade is in the statement's cash");
        (await AgreementAsync(trade with { NetCash = "99" })).Status.Should().Be(State.Open, "only an exact explanation counts");
    }

    [Theory]
    [InlineData(null, "run-1", State.Open, "No accepted statement")]
    [InlineData("2026-01-26", "run-1", State.Open, "No accepted statement")]
    [InlineData("2026-01-27", "run-1", State.Done, "2026-01-27")]
    [InlineData("2026-01-31", "run-2", State.NotChecked, "do not belong to the same statement")]
    public async Task Agreement_NeedsOneStatementCloseToTheMonthEnd(string? date, string positionsFrom, State status, string text)
    {
        Open();
        _statement = date is null ? null : (DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), 0m, positionsFrom, [Line("ABC", 30m)]);

        var check = await AgreementAsync();

        check.Status.Should().Be(status);
        string.Join(" ", check.Items.Prepend(check.Summary)).Should().Contain(text);
    }

    [Fact]
    public async Task Agreement_CountsOrderFillsAndNeverGuessesAQuantity()
    {
        Open();
        _statement = (MonthEnd, 0m, "run-1", [Line("ABC", 34m)]);
        var fill = Carrying(Fill(null, "Buy", 4m, 100m, new(2026, 1, 5, 15, 0, 0, TimeSpan.Zero)));
        _journals.Add(fill);
        (await AgreementAsync()).Status.Should().Be(State.Done, "the opening's 30 and the 4 bought make 34");

        // Another kind of entry on the security means the fills alone no longer give the quantity.
        var other = Guid.NewGuid();
        _journals.Add(new(new JournalEntry(other, fill.Entry.Timestamp, "Fill", Moved(fill, other)), _book, January, null, null, 2, DateTimeOffset.UnixEpoch));
        var check = await AgreementAsync();
        check.Status.Should().Be(State.NotChecked);
        check.Items.Should().ContainSingle(item => item.Contains("could not be read"));
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Agreement_ReadsTheLedgerAsItStoodOnTheStatementDate()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var service = await OpenAsync(database);
        _trades = [Trade("s1", new(2026, 1, 12), -10m, 110m, 1100m), Trade("b1", new(2026, 1, 13), 7m, 14.2857m, -100m, symbol: "XYZ"), Trade("s2", new(2026, 2, 3), -20m, 90m, 1800m)];
        foreach (var period in new[] { January, February })
        {
            var review = (await service.ReviewAsync(_book, _account, period, null, Tenant, Company, Poster))!.Review!;
            await service.PostAsync(_book, new(_account, period, OpenLotReliefMethod.Fifo, review.ReviewToken!), Tenant, Company, Poster);
        }
        _statement = (MonthEnd, 1000m, "run-1", [Line("ABC", 20m), Line("XYZ", 7m)]);

        // February's sale must not change what January held.
        var agreed = await AgreementAsync(database.JournalStore);
        agreed.Status.Should().Be(State.Done, string.Join(" ", agreed.Items.Prepend(agreed.Summary)));
        _statement = (MonthEnd, 1000m, "run-1", [Line("ABC", 0m), Line("XYZ", 7m)]);
        (await AgreementAsync(database.JournalStore)).Items.Should().Equal("ABC: the books hold 20 and the statement 0.");
    }

    [Fact]
    public async Task Month_IsReadyOnlyWhenEveryCheckAndTheCloseDecisionAgree()
    {
        Settle();
        var month = await MonthAsync();

        month.Status.Should().Be(LedgerMonthCloseStatus.ReadyToLock, Describe(month));
        month.OpenChecks.Should().Be(0);
        month.TrialBalance.Should().Be(new LedgerMonthCloseTrialBalanceDto("100", "100", true));
        month.Accounts.Should().ContainSingle().Which.Checks.Should().OnlyContain(check => check.Status == State.Done);

        // A control this page does not know still stops the lock, in its own words.
        _blockers.Add(Blocker("new-control", "Something else must be reviewed."));
        month = await MonthAsync();
        month.Status.Should().Be(LedgerMonthCloseStatus.NeedsWork);
        Check(month, Keys.Controls).Items.Should().Equal("Something else must be reviewed.");
    }

    [Fact]
    public async Task Month_ShowsEveryOpenItemOnceAndHidesNoBlocker()
    {
        Settle();
        _gaps = ["Gap"];
        _controls["classification"] = "Blocked";
        _credits = 99m;
        _tasks.Add(new("task-1", "workflow", "Task", "Reconcile cash", "Open", "", "", "", "", "Finish the reconciliation", null, true, 1));
        _blockers.AddRange([Blocker("source-coverage", "Coverage."), Blocker("classification", "Classification."), Blocker("journal-population", "Totals."),
            Blocker("workflow", "Task detail.", "task-1"), Blocker("close-plan", "Raw plan text.")]);

        var month = await MonthAsync();

        month.Status.Should().Be(LedgerMonthCloseStatus.NeedsWork);
        Check(month, Keys.Statements).Items.Should().Equal("Activity: no statement covers 2026-01-10 to 2026-01-12.");
        Check(month, Keys.Entries).Summary.Should().Be("2 statement entries are not posted or excluded yet.");
        Check(month, Keys.TrialBalance).Status.Should().Be(State.Open);
        Check(month, Keys.SignOffs).Items.Should().HaveCount(2).And.Contain("Reconcile cash: Finish the reconciliation");
        month.BookChecks.Should().NotContain(check => check.Key == Keys.Controls, "each of those is already an open check above");
        month.OpenChecks.Should().Be(4);

        // The page agrees here but the close decision does not, so its reason must appear.
        (_gaps, _credits) = ([], 100m);
        _controls["classification"] = "Ready";
        Check(await MonthAsync(), Keys.Controls).Items.Should().Equal("Coverage.", "Classification.", "Totals.");
    }

    [Fact]
    public async Task Month_NeverCallsAnUnreadableSourceDone()
    {
        Settle();
        _coverageFails = true;
        _controls.Remove("statement-continuity");

        var month = await MonthAsync();

        Check(month, Keys.Statements).Status.Should().Be(State.NotChecked);
        Check(month, Keys.StatementBalances).Status.Should().Be(State.NotChecked);
        Check(month, Keys.Entries).Status.Should().Be(State.Done);
        month.Should().BeEquivalentTo(new { Status = LedgerMonthCloseStatus.NeedsWork, OpenChecks = 2 });
    }

    [Fact]
    public async Task Month_WithoutAnOpeningOrChecklistSaysWhatComesFirst()
    {
        (_covered, _started, _status) = (false, false, LedgerPeriodStatusDto.Open);
        _blockers.AddRange([Blocker("workflow", "No workflow."), Blocker("calendar", "No calendar.")]);

        var month = await MonthAsync();

        month.PeriodId.Should().Be(January, "it is the earliest month that is not locked");
        Check(month, Keys.Opening).Status.Should().Be(State.Open);
        Check(month, Keys.Statements).Summary.Should().StartWith("No statement is expected");
        Check(month, Keys.Trades).Status.Should().Be(State.NotChecked);
        Check(month, Keys.Agreement).Status.Should().Be(State.NotChecked);
        Check(month, Keys.SoftClose).Status.Should().Be(State.Open);
        Check(month, Keys.TrialBalance).Status.Should().Be(State.NotChecked);
        Check(month, Keys.SignOffs).Summary.Should().Contain("has not been started");
        month.BookChecks.Should().NotContain(check => check.Key == Keys.Controls);
        (await MonthAsync(February)).BookChecks[0].Should().BeEquivalentTo(new { Key = Keys.EarlierMonth, Items = new[] { "2026-01" } });
    }

    [Fact]
    public async Task Month_ThatIsLockedAsksForNothingMore()
    {
        Settle();
        _status = LedgerPeriodStatusDto.HardClosed;
        _started = false;

        var month = await MonthAsync(January);

        month.Should().BeEquivalentTo(new { Status = LedgerMonthCloseStatus.Locked, OpenChecks = 0 });
        month.Periods.Single(p => p.PeriodId == January).Version.Should().Be("1");
        (await MonthAsync()).PeriodId.Should().Be(February);
    }

    [Fact]
    public async Task ExpectedStatements_NameTheAccountAsItsImportsDoAndAreListedOnce()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            _status = LedgerPeriodStatusDto.Open;
            await using var provider = Coverage(root.FullName);
            var service = provider.GetRequiredService<ExpectedStatementService>();
            var request = new ExpectLedgerMonthStatementsRequest(_account, January, ["Activity", "Cash"]);

            (await service.ExpectAsync(BookDto(), request, Tenant, Company, Poster)).Should().BeTrue();
            (await service.ExpectAsync(BookDto(), request with { Datasets = ["Cash", "Positions"] }, Tenant, Company, Poster)).Should().BeTrue();

            var rows = (await provider.GetRequiredService<StatementCoverageService>().ReadAsync(
                new("synthetic-entity", _book, _account, _entity.ToString("D"), January.ToString("D")), Tenant, Company, default))!.Rows;
            rows.Select(row => row.Expectation.Source.Dataset).Should().BeEquivalentTo("Activity", "Cash", "Positions");
            rows.Should().OnlyContain(row => row.Expectation.Source.Institution == "Synthetic broker" && row.Expectation.Source.ExternalAccountId == "A-1"
                && row.Expectation.Source.Start == new DateOnly(2026, 1, 1) && row.Expectation.Source.End == MonthEnd && row.Expectation.Actor == Poster);

            (await service.ExpectAsync(BookDto(), request with { AccountId = Guid.NewGuid() }, Tenant, Company, Poster)).Should().BeFalse();
            (await service.ExpectAsync(BookDto(), request with { PeriodId = Guid.NewGuid() }, Tenant, Company, Poster)).Should().BeFalse();
            var unknown = () => service.ExpectAsync(BookDto(), request with { Datasets = ["Other"] }, Tenant, Company, Poster);
            await unknown.Should().ThrowAsync<ExpectedStatementException>();
            _bound = false;
            var unbound = () => service.ExpectAsync(BookDto(), request with { PeriodId = February }, Tenant, Company, Poster);
            await unbound.Should().ThrowAsync<ExpectedStatementException>().WithMessage("*not ready for statements*");
            _status = LedgerPeriodStatusDto.SoftClosed;
            var closed = () => service.ExpectAsync(BookDto(), request, Tenant, Company, Poster);
            await closed.Should().ThrowAsync<ExpectedStatementException>().WithMessage("*not open*");
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData(UserPermission.ViewLedgerReports | UserPermission.ManageLedgerReports, "tenant-alpha", HttpStatusCode.OK, HttpStatusCode.Conflict)]
    [InlineData(UserPermission.ViewLedgerReports, "tenant-alpha", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewReporting, "tenant-alpha", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewLedgerReports | UserPermission.ManageLedgerReports, "tenant-beta", HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    public async Task MonthEndpoint_SeparatesReadingFromListingAndKeepsToItsTenant(UserPermission permission, string tenant, HttpStatusCode read, HttpStatusCode post)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Settle();
            await using var provider = Coverage(root.FullName);
            var owners = Substitute.For<IFundProfileTenancyRegistry>();
            owners.ResolveAsync("synthetic-entity", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("synthetic-entity", Tenant, Company));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(Books()).AddSingleton(owners).AddSingleton(Months()).AddSingleton(provider.GetRequiredService<ExpectedStatementService>());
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
            var route = $"/api/ledger/books/{_book:D}/month-close";

            var reading = await app.GetTestClient().GetAsync($"{route}?periodId={January:D}");
            reading.StatusCode.Should().Be(read);
            if (read == HttpStatusCode.OK)
            {
                var month = (await reading.Content.ReadFromJsonAsync<LedgerMonthCloseDto>())!;
                month.Status.Should().Be(LedgerMonthCloseStatus.ReadyToLock, Describe(month));
                month.CanManage.Should().Be(post == HttpStatusCode.Conflict);
                (await app.GetTestClient().GetAsync($"{route}?periodId={Guid.NewGuid():D}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            }
            // The month is closed to posting, so an authorized request is refused with the reason.
            (await app.GetTestClient().PostAsJsonAsync($"{route}/expected-statements", new ExpectLedgerMonthStatementsRequest(_account, January, ["Cash"])))
                .StatusCode.Should().Be(post);
        }
        finally
        {
            root.Delete(true);
        }
    }

    private void Settle()
    {
        Open();
        _statement = (MonthEnd, 0m, "run-1", [Line("ABC", 30m)]);
    }

    private static LedgerMonthCloseCheckDto Check(LedgerMonthCloseDto month, string key)
        => month.Accounts.SelectMany(account => account.Checks).Concat(month.BookChecks).Single(check => check.Key == key);

    private static string Describe(LedgerMonthCloseDto month)
        => string.Join(" | ", month.Accounts.SelectMany(account => account.Checks).Concat(month.BookChecks).Select(check => $"{check.Key} {check.Status}: {check.Summary} {string.Join(" ", check.Items)}"));

    private async Task<LedgerMonthCloseDto> MonthAsync(Guid? period = null) => (await Months().ReadAsync(BookDto(), period, Tenant, Company, Poster))!;

    private Task<LedgerMonthCloseCheckDto> AgreementAsync(params LedgerStatementTradeDto[] trades) => AgreementAsync(Journals(), trades);

    private async Task<LedgerMonthCloseCheckDto> AgreementAsync(ILedgerJournalStore journals, params LedgerStatementTradeDto[] trades)
        => await Agreement(journals).CompareAsync(BookDto(), (await CloseAccounts().GetAccountAsync(_account))!, MonthEnd,
            await new PostedAccountOpeningReader(journals).ReadAsync(_book, _account), trades);

    private StatementAgreementService Agreement(ILedgerJournalStore journals)
    {
        if (journals is not PostgresLedgerJournalStore)
            journals.ListOpenTaxLotsByAssetScopeAsync(_book, Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                .Returns(call => _lots.Where(lot => lot.Account.SecurityId == call.ArgAt<Guid>(1)).ToArray());
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(SecurityCanonicalResolution.NotFound);
        return new(journals, CloseAccounts(), resolver);
    }

    private IAccountQueryService CloseAccounts()
    {
        var accounts = Accounts();
        var account = accounts.ListAccountsAsync(null, true, null).Result[0];
        accounts.ListAccountsAsync(null, null, null, Arg.Any<CancellationToken>()).Returns([account]);
        accounts.GetAccountAsync(_account, Arg.Any<CancellationToken>()).Returns(account);
        accounts.GetBalanceTimelineAsync(_account, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns(_ => _statement is not { } statement ? []
            : [new AccountBalanceSnapshotDto(Guid.NewGuid(), _account, null, statement.Date, "USD", statement.Cash, null, null, null, StatementBalanceSource.For("synthetic"), DateTimeOffset.UnixEpoch, "run-1")]);
        accounts.GetCustodianSnapshotAsync(_account, Arg.Any<DateOnly>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(_ => _statement is not { } statement ? null
            : new CustodianHoldingSnapshotDto(new(Guid.NewGuid(), _account, statement.Date, "Synthetic broker", "csv", statement.Lines.Length, DateTimeOffset.UnixEpoch, "importer",
                new(1, StatementBalanceSource.EvidenceFor(statement.Import), new string('e', 64))), statement.Lines));
        return accounts;
    }

    private CustodianPositionLineDto Line(string symbol, decimal quantity)
        => new(Guid.NewGuid(), Guid.NewGuid(), _account, MonthEnd, symbol, "Symbol", quantity, 0m, "USD", null, null, false);

    private LedgerJournalEntryRecord CashEntry(decimal amount)
    {
        var id = Guid.NewGuid();
        var at = DateTimeOffset.UnixEpoch;
        return new(new JournalEntry(id, at, "Cash",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashFor(Account), Math.Max(amount, 0m), Math.Max(-amount, 0m), "Cash"),
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CapitalAccountFor(Account), Math.Max(-amount, 0m), Math.Max(amount, 0m), "Cash")
        ]), _book, January, null, null, 1, at);
    }

    /// <summary>The same fill, without a cash effect, carried on the security's own account.</summary>
    private LedgerJournalEntryRecord Carrying(LedgerJournalEntryRecord fill)
        => fill with { Entry = new JournalEntry(fill.Entry.JournalEntryId, fill.Entry.Timestamp, "Fill", Moved(fill, fill.Entry.JournalEntryId), fill.Entry.Metadata) };

    private LedgerEntry[] Moved(LedgerJournalEntryRecord fill, Guid journal) =>
    [
        new(Guid.NewGuid(), journal, fill.Entry.Timestamp, StatementTradePlanner.CarryingAccount(Abc, "ABC", Account), 1m, 0m, "Fill"),
        new(Guid.NewGuid(), journal, fill.Entry.Timestamp, LedgerAccounts.CapitalAccountFor(Account), 0m, 1m, "Fill")
    ];

    private static CloseReadinessBlockerDto Blocker(string contributor, string message, string? code = null)
        => new(code ?? contributor, contributor, "Review", 1, "Blocked", "Accounting", message, []);

    private LedgerBookDto BookDto() => new(_book, "synthetic-entity", _entity, FundStructureNodeKindDto.Entity, "Entity book", "USD", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private ILedgerBookService Books()
    {
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(_book, Arg.Any<CancellationToken>()).Returns(BookDto());
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>()).Returns(_ => Periods().Select(row => new LedgerPeriodDto(row.PeriodId, _book, row.FiscalYear, row.PeriodNo,
            row.Label, row.StartDate, row.EndDate, row.PeriodId == January ? _status : LedgerPeriodStatusDto.Open, DateTimeOffset.UnixEpoch, null, 1)).ToArray());
        books.GetPeriodSummaryAsync(January, Arg.Any<CancellationToken>()).Returns(_ => new LedgerPeriodSummaryDto(January, _book, 2026, 1, "2026-01",
            [new("Cash", "Asset", null, Account, 100m, 100m, 0m, 2)], 100m, _credits, 0m, null, 0, LedgerPeriodSignoffStatusDto.Pending, DateTimeOffset.UnixEpoch));
        return books;
    }

    private MonthCloseReadService Months()
    {
        var journals = Journals();
        var drafts = Substitute.For<IManualJournalEntryDraftStore>();
        drafts.ListAsync(Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>()).Returns(_ => _drafts.ToArray());
        var workflows = Substitute.For<IOperationsContinuityWorkflowService>();
        workflows.ListAsync(null, null, null, Arg.Any<CancellationToken>(), _book).Returns(_ => !_started ? []
            : [new OperationsContinuityWorkflowSummaryDto(Guid.NewGuid(), _account, "2026-01", null, "synthetic", default, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [], [])]);
        var decision = Substitute.For<IFinancialOperationsCommandCenterReadService>();
        decision.GetCommandCenterAsync("synthetic-entity", _book, _account, Arg.Any<string?>(), _entity.ToString("D"), Arg.Any<CancellationToken>(), Tenant, Company)
            .Returns(call => new FinancialOperationsCommandCenterDto(DateTimeOffset.UnixEpoch, "synthetic-entity", _book, _account, call.ArgAt<string?>(3), "", false, "", 0, 0, 0, [], _tasks,
                CloseReadiness: new(new("synthetic-entity", _book, _account, _entity.ToString("D"), call.ArgAt<string?>(3)), DateTimeOffset.UnixEpoch, "", true, _blockers.Count == 0, [], _blockers)));
        var coverage = Substitute.For<ISourceCoverageReader>();
        var read = coverage.ReadAsync(Arg.Any<CloseReadinessScopeDto>(), Tenant, Company, Arg.Any<CancellationToken>());
        if (_coverageFails)
            read.ThrowsAsync(new IOException("synthetic"));
        else
            read.Returns(_ => !_covered ? null : SourceCoverage.Snapshot(Window(), _account, [new CoverageRow(
                new(Window(), new(_account, "Synthetic broker", "A-1", "Activity", new(2026, 1, 1), MonthEnd, DateTimeOffset.MaxValue), Poster, DateTimeOffset.UnixEpoch), [],
                [.. _gaps.Select(kind => new CoverageException(kind, kind, new(2026, 1, 10), new(2026, 1, 12), null))])]));
        return new(Books(), CloseAccounts(), drafts, workflows, decision, coverage, _controls.Select(control => new MonthControl(control.Key, control.Value)),
            new PostedAccountOpeningReader(journals), Service(journals), Agreement(journals), NullLogger<MonthCloseReadService>.Instance);
    }

    private CoveragePeriod Window() => new(Tenant, Company, new StatementAccountingScope("synthetic-entity", _book, January, MonthEnd), new(2026, 1, 1));

    private ServiceProvider Coverage(string root)
    {
        var services = new ServiceCollection();
        services.AddStatementReconciliationServices(root);
        services.AddSingleton<CoverageSourceScopeAuthorization>((period, _, _, _) => Task.FromResult(_bound ? period.Scope : null));
        services.AddSingleton<StatementCoverageService>().AddSingleton(CloseAccounts()).AddSingleton(Books()).AddSingleton<ExpectedStatementService>();
        return services.BuildServiceProvider();
    }

    private sealed class MonthControl(string id, string status) : IFinancialCloseContributor
    {
        public string ContributorId => id;
        public string Owner => "Accounting";

        public Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope, string? tenantId, string? companyId, CancellationToken ct)
            => Task.FromResult<FinancialCloseCheckDto?>(new(status, DateTimeOffset.UtcNow, status == "Blocked" ? ["event:1", "event:2"] : [$"{id}:current"]));
    }
}
