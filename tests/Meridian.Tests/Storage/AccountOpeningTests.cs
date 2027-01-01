using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting.AccountOpening;
using Meridian.Application.Services;
using Meridian.Application.Subscriptions;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Application.Subscriptions.Services;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Core.Config;
using Meridian.Execution.Events;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Meridian.Tests.Application.Subscriptions;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using ConfigStore = Meridian.Application.UI.ConfigStore;

namespace Meridian.Tests.Storage;

/// <summary>
/// Opening one account's books from its closing statement and lot file. Every figure is synthetic.
/// </summary>
public sealed class AccountOpeningTests : IDisposable
{
    private const string Tenant = "tenant-alpha";
    private const string Company = "company-alpha";
    private const string Preparer = "preparer";
    private const string LotHeader = "schema_version,account_id,as_of_date,instrument_id_type,instrument_id,lot_id,acquisition_date,holding_period_start,quantity,cost_per_unit,cost_total,currency";
    private static readonly DateOnly StatementDate = new(2025, 12, 31);
    private static readonly Guid Abc = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid Xyz = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "account-opening", Guid.NewGuid().ToString("N"));
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _entity = Guid.NewGuid();
    private readonly Guid _book = Guid.NewGuid();
    private readonly Dictionary<Guid, SecurityDetailDto> _securities = new()
    {
        [Abc] = Security(Abc, "ABC"),
        [Xyz] = Security(Xyz, "XYZ")
    };
    private decimal _cash = 250.25m;
    private string _statementBy = Preparer;
    private List<CustodianPositionLineDto> _lines = [];

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("100", "2500", 1)]
    [InlineData("3", "100", 2)]
    [InlineData("0.3", "0.1", 2)]
    [InlineData("10.123456789", "1896.66", 2)]
    [InlineData("150000", "1234567.89", 1)]
    [InlineData("13.5", "100.01", 3)]
    [InlineData("7", "0.0000000001", 0)]
    [InlineData("0.0000000000001", "1", 0)]
    public void Split_KeepsTheExactQuantityAndCost(string quantityText, string costText, int expectedParts)
    {
        var quantity = decimal.Parse(quantityText, System.Globalization.CultureInfo.InvariantCulture);
        var cost = decimal.Parse(costText, System.Globalization.CultureInfo.InvariantCulture);

        var parts = AccountOpeningLotCost.Split(quantity, cost);

        if (expectedParts == 0)
        {
            parts.Should().BeNull();
            return;
        }

        parts.Should().HaveCount(expectedParts).And.OnlyContain(part => part.Quantity > 0m && part.Cost > 0m && part.Quantity * part.UnitCost == part.Cost);
        parts!.Sum(part => part.Quantity).Should().Be(quantity);
        parts!.Sum(part => part.Cost).Should().Be(cost);
        // Every part costs nearly the same per share, so a partial sale is off by less than two cents.
        parts.Should().OnlyContain(part => Math.Abs(part.Cost - part.Quantity * cost / quantity) < 0.02m);
    }

    [Fact]
    public async Task Review_NamesEveryDifferenceAndGivesNothingToPost()
    {
        _lines = [Line("ABC", 100m), Line("XYZ", 5m), Line("OPT", 1m) with { ContractMultiplier = 100m }];
        var lots = LotFiles();
        var file = await StageAsync(lots, "ABC,1,2024-03-01,,90,,900", "XYZ,2,,,5,,50", "GONE,3,2024-03-01,,1,,10");
        var service = Service(lots, Journals(), Substitute.For<IInstrumentPositionProjectionStore>());

        var review = (await ReviewAsync(service, file)).Review!;

        review.Status.Should().Be(LedgerAccountOpeningStatus.Blocked);
        review.ReviewToken.Should().BeNull();
        review.Blockers.Should().Contain(text => text.StartsWith("ABC: the statement shows 100 and the lots add up to 90"))
            .And.Contain(text => text.Contains("(XYZ) has no purchase date"))
            .And.Contain(text => text.StartsWith("OPT is not a share or fund"))
            .And.Contain(text => text.Contains("(GONE) is not matched to exactly one security"));
        review.Positions.Single(row => row.Symbol == "ABC").Matches.Should().BeFalse();
        var post = () => service.PostAsync(_book, new(_account, StatementDate, file, "anything"), Tenant, Company, Preparer);
        await post.Should().ThrowAsync<AccountOpeningReviewException>();
    }

    [Fact]
    public async Task Review_StopsForUnsupportedBalancesClosedPeriodsAndEarlierActivity()
    {
        _cash = -1m;
        _lines = [Line("ABC", 100m)];
        _securities[Abc] = Security(Abc, "ABC") with { EffectiveFrom = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero) };
        var journals = Journals("HardClosed");
        journals.QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.EffectiveTo == StatementDate), Arg.Any<CancellationToken>())
            .Returns([new LedgerJournalEntryRecord(Activity(StatementDate).Entry,
                Guid.NewGuid(), Guid.NewGuid(), null, null, 1, DateTimeOffset.UnixEpoch)]);
        var service = Service(LotFiles(), journals, Substitute.For<IInstrumentPositionProjectionStore>());

        var blockers = (await ReviewAsync(service, null)).Review!.Blockers;

        blockers.Should().Contain(text => text.Contains("margin loan"))
            .And.Contain(text => text.Contains("starts on 2026-02-01"))
            .And.Contain(text => text.Contains("needs an open period"))
            .And.Contain(text => text.Contains("already has 1 journal"));
        // An account owned by someone else is not described at all.
        (await service.ReviewAsync(_book, Guid.NewGuid(), null, null, Tenant, Company, Preparer)).Should().BeNull();
    }

    [Fact]
    public async Task Review_SaysWhetherOnePersonDidBothSteps()
    {
        var service = Service(LotFiles(), Journals(), Substitute.For<IInstrumentPositionProjectionStore>());

        (await ReviewAsync(service, null)).Review.Should().BeEquivalentTo(new { Status = LedgerAccountOpeningStatus.Ready, SelfAttested = true });
        var other = (await service.ReviewAsync(_book, _account, null, null, Tenant, Company, "second-person"))!.Review!;
        other.SelfAttested.Should().BeFalse();
        other.Attestation.Should().Contain("different user");
        other.Attestation.Should().StartWith("If you post").And.NotContain("Posted by");
    }

    [Fact]
    public async Task Review_DescribesOnlyWhatTheCurrentEvidenceEstablishes()
    {
        var service = Service(LotFiles(), Journals(), Substitute.For<IInstrumentPositionProjectionStore>());
        var pending = (await ReviewAsync(service, null)).Review!;
        pending.Attestation.Should().StartWith("If you post").And.Contain("self-attested");
        pending.Posted.Should().BeNull();
        var anonymous = (await service.ReviewAsync(_book, _account, null, null, Tenant, Company, ""))!.Review!;
        anonymous.Attestation.Should().Contain("cannot confirm").And.NotContain("different user");

        _lines = [Line("ABC", 100m)];
        var blocked = (await service.ReviewAsync(_book, _account, null, null, Tenant, Company, "second-person"))!.Review!;
        blocked.Status.Should().Be(LedgerAccountOpeningStatus.Blocked);
        blocked.Attestation.Should().Contain("blocked").And.NotContain("Posted by");
        blocked.Posted.Should().BeNull();
        blocked.ReviewToken.Should().BeNull();
    }

    [Fact]
    public async Task Review_A_MissingPreparerCannotBePostedAsDifferentUsers()
    {
        _statementBy = " ";
        var service = Service(LotFiles(), Journals(), Substitute.For<IInstrumentPositionProjectionStore>());
        var opening = (await ReviewAsync(service, null)).Review!;
        opening.Status.Should().Be(LedgerAccountOpeningStatus.Blocked);
        opening.ReviewToken.Should().BeNull();
        opening.Blockers.Should().Contain(line => line.Contains("preparer"));
        var post = () => service.PostAsync(_book, new(_account, StatementDate, null, "stale"), Tenant, Company, Preparer);
        await post.Should().ThrowAsync<AccountOpeningReviewException>().WithMessage("*preparer*");
    }

    [Fact]
    public async Task Review_AcknowledgesAnIncompleteListAndRestoresTheVerifiedSelectionBeyondIt()
    {
        _lines = [Line("ABC", 100m)];
        var lots = LotFiles();
        var service = Service(lots, Journals(), Substitute.For<IInstrumentPositionProjectionStore>());
        var selected = await StageAsync(lots, "ABC,1,2024-03-01,,100,,1200");
        var path = Directory.GetFiles(_root, selected + ".json", SearchOption.AllDirectories).Single();
        System.IO.File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch);
        for (var i = 0; i < 25; i++)
            await StageAsync(lots, $"ABC,other-{i},2024-03-01,,99,,1000");

        var initial = await ReviewAsync(service, null);
        initial.LotFileListIncomplete.Should().BeTrue();
        initial.LotFiles.Should().NotContain(file => file.LotFileId == selected);
        var restored = await ReviewAsync(service, selected);
        restored.LotFileId.Should().Be(selected);
        restored.LotFiles.Should().ContainSingle(file => file.LotFileId == selected)
            .Which.ExternalAccount.Should().Be("ACCT-001");
        restored.Review!.Status.Should().Be(LedgerAccountOpeningStatus.Ready);
        restored.Review.SecuritiesCost.Should().Be("1200");

        System.IO.File.Delete(path);
        var gone = () => ReviewAsync(service, selected);
        await gone.Should().ThrowAsync<AccountOpeningReviewException>().WithMessage("*no longer retained*");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Post_WritesCashAndEveryLotTogether_Once()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (service, lots, positions) = await OpenAsync(database);
        _lines = [Line("ABC", 100m), Line("XYZ", 3m)];
        var file = await StageAsync(lots, "ABC,1,2024-03-01,2023-12-15,60,,600", "ABC,2,2025-11-03,,40,12.5,", "XYZ,3,2025-02-03,,3,,100");
        var review = await ReviewAsync(service, file);
        review.Review!.Status.Should().Be(LedgerAccountOpeningStatus.Ready, string.Join(" ", review.Review.Blockers));
        review.Review.Should().BeEquivalentTo(new { Cash = "250.25", SecuritiesCost = "1200", Total = "1450.25", OpeningDate = new DateOnly(2026, 1, 1) });
        review.Review.Lots.Should().OnlyContain(lot => lot.JournalEntryId == null);
        var request = new PostLedgerAccountOpeningRequest(_account, StatementDate, file, review.Review.ReviewToken!);

        var alternative = await StageAsync(lots, "ABC,other,2024-03-01,,100,,800", "XYZ,second,2025-02-03,,3,,300");
        var second = (await service.ReviewAsync(_book, _account, StatementDate, alternative, Tenant, Company, "another-operator"))!.Review!;
        second.Status.Should().Be(LedgerAccountOpeningStatus.Ready);
        second.Total.Should().Be("1350.25");

        var stale = () => service.PostAsync(_book, request with { ReviewToken = "other" }, Tenant, Company, Preparer);
        await stale.Should().ThrowAsync<AccountOpeningReviewException>().WithMessage("*changed after this review*");
        var posted = (await service.PostAsync(_book, request, Tenant, Company, Preparer))!.Review!;

        // XYZ cost 100 for 3 shares, so the ledger keeps it as two lots.
        posted.Status.Should().Be(LedgerAccountOpeningStatus.Posted);
        posted.Should().BeEquivalentTo(new { Cash = "250.25", SecuritiesCost = "1200", SelfAttested = true });
        posted.Attestation.Should().Contain("Self-attested").And.NotContain("If you post");
        posted.Lots.Should().HaveCount(4);
        posted.Posted!.Journals.Should().Be(5);
        posted.Posted.PostedBy.Should().Be(Preparer);
        var journals = await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book));
        journals.Should().HaveCount(5);
        var first = journals.Single(record => record.Entry.JournalEntryId == posted.Posted.JournalEntryId);
        first.PeriodId.Should().Be(posted.Posted.PeriodId);
        first.Entry.Description.Should().StartWith("Opening cash");
        var reloaded = Service(lots, database.RestartJournalStore(), positions);
        var receipt = (await reloaded.ReviewAsync(_book, _account, null, null, Tenant, Company, "reader"))!.Review!;
        receipt.Posted.Should().BeEquivalentTo(posted.Posted);
        receipt.ReviewToken.Should().BeNull();
        receipt.Attestation.Should().Be(posted.Attestation);
        receipt.Lots.Should().BeEquivalentTo(posted.Lots);
        receipt.Positions.Should().OnlyContain(position => position.StatementQuantity == null);
        receipt.Lots.Select(lot => lot.JournalEntryId).Should().OnlyHaveUniqueItems();
        receipt.Lots.Should().OnlyContain(lot => lot.JournalEntryId != null);
        foreach (var lot in receipt.Lots)
        {
            var record = journals.Single(item => item.Entry.JournalEntryId == lot.JournalEntryId);
            record.PeriodId.Should().Be(posted.Posted.PeriodId);
            record.Entry.Metadata.Symbol.Should().Be(lot.Symbol);
            record.Entry.Metadata.Tags![LedgerAccountOpeningMetadata.LotIdTag].Should().Be(lot.LotId);
            record.Entry.Lines.Sum(line => line.Debit).Should().Be(decimal.Parse(lot.Cost, System.Globalization.CultureInfo.InvariantCulture));
        }
        journals.SelectMany(record => record.Entry.Lines).Where(line => line.Account == LedgerAccounts.CapitalAccountFor(_account.ToString("D")))
            .Sum(line => line.Credit).Should().Be(1450.25m);
        var carrying = LedgerAccounts.Securities(LedgerSecurityKey.Resolved(Abc, "ABC"), _account.ToString("D"));
        var abc = await database.JournalStore.ListOpenTaxLotsAsync(_book, carrying);
        abc.Select(lot => (lot.LotId, lot.OpenQuantity, lot.Acquisition!.FunctionalCostBasis, lot.Acquisition.HoldingPeriodStartDate)).Should().BeEquivalentTo(
            new[] { ("1", 60m, 600m, new DateOnly(2023, 12, 15)), ("2", 40m, 500m, new DateOnly(2025, 11, 3)) });
        (await positions.GetSecurityAsync(Abc)).BookPositions.Should().ContainSingle(position => position.PrimaryAccountId == _account.ToString("D"));

        // Posting again changes nothing and still answers with what is posted.
        (await service.PostAsync(_book, request, Tenant, Company, Preparer))!.Review!.Status.Should().Be(LedgerAccountOpeningStatus.Posted);
        var alreadyOpen = (await service.PostAsync(_book, new(_account, StatementDate, alternative, second.ReviewToken!),
            Tenant, Company, "another-operator"))!.Review!;
        alreadyOpen.Notes.Should().ContainSingle().Which.Should().Contain("already open");
        alreadyOpen.Posted.Should().BeEquivalentTo(posted.Posted);
        alreadyOpen.Total.Should().Be(posted.Total);
        (await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book))).Should().HaveCount(5);

        // A corrupt read must not combine acquisitions from another period with the opening's cash.
        var inconsistent = Substitute.For<ILedgerJournalStore>();
        IReadOnlyList<LedgerJournalEntryRecord> anchor = [first];
        IReadOnlyList<LedgerJournalEntryRecord> mixed = [.. journals.Select(row => row.Entry.Metadata.SecurityId is null
            ? row : row with { PeriodId = Guid.NewGuid() })];
        inconsistent.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(anchor, mixed);
        var read = () => new PostedAccountOpeningReader(inconsistent).ReadAsync(_book, _account);
        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*opening journals*");
    }

    [Theory]
    [InlineData(LedgerAccountOpeningMetadata.AttestationTag, null)]
    [InlineData(LedgerAccountOpeningMetadata.AttestationTag, "Unknown")]
    [InlineData(LedgerAccountOpeningMetadata.StatementDateTag, "2025-12-30")]
    [InlineData(LedgerAccountOpeningMetadata.QuantityTag, "1,2")]
    [InlineData(LedgerAccountOpeningMetadata.AcquiredDateTag, "2024-02-30")]
    public async Task PostedOpening_RefusesUnverifiableJournalEvidence(string tag, string? replacement)
    {
        var journalStore = Journals();
        var period = (await journalStore.ListPeriodsAsync(_book)).Single();
        var document = new AccountOpeningDocument("original", "evidence://opening", new string('a', 64), "Synthetic broker", "Original");
        var scope = new AccountOpeningScope(Book(), period, _account, _entity, StatementDate, Preparer, true,
            new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero), document, document);
        var position = AccountOpeningCommandBuilder.NewPosition(scope, Abc).Position;
        var opening = AccountOpeningCommandBuilder.Build(scope, 0m,
            [new(_securities[Abc], "ABC", "A", new(2024, 3, 1), new(2024, 3, 1), new(10m, 10m, 100m))],
            new[] { position }.ToDictionary(item => item.SecurityId));
        var original = opening.Lots.Single().Journal.Entry;
        var tags = new Dictionary<string, string>(original.Metadata.Tags!);
        if (replacement is null)
            tags.Remove(tag);
        else
            tags[tag] = replacement;
        var entry = new JournalEntry(original.JournalEntryId, original.Timestamp, original.Description, original.Lines,
            original.Metadata with { Tags = tags });
        IReadOnlyList<LedgerJournalEntryRecord> records =
            [new(entry, _book, period.PeriodId, null, null, 1, scope.PostedAt, RuleId: LedgerAccountOpeningMetadata.RuleId)];
        journalStore.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(records);

        var read = () => new PostedAccountOpeningReader(journalStore).ReadAsync(_book, _account);
        await read.Should().ThrowAsync<InvalidDataException>();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Post_WhenOneLotIsRefused_WritesNothing()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (service, lots, _) = await OpenAsync(database);
        // The ledger holds version 1, so the last lot is refused after the others were written.
        _securities[Xyz] = Security(Xyz, "XYZ") with { Version = 2 };
        _lines = [Line("ABC", 1m), Line("XYZ", 1m)];
        var file = await StageAsync(lots, "ABC,1,2024-03-01,,1,,10", "XYZ,2,2024-03-01,,1,,10");
        var review = (await ReviewAsync(service, file)).Review!;
        var audit = (await database.JournalStore.VerifyLedgerEventAuditAsync()).ChainedEvents;

        var post = () => service.PostAsync(_book, new(_account, StatementDate, file, review.ReviewToken!), Tenant, Company, Preparer);

        await post.Should().ThrowAsync<LedgerValidationException>().WithMessage("*Security Master reference authority*");
        (await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book))).Should().BeEmpty();
        (await database.JournalStore.VerifyLedgerEventAuditAsync()).ChainedEvents.Should().Be(audit);
        (await ReviewAsync(service, file)).Review!.Status.Should().Be(LedgerAccountOpeningStatus.Ready, "the account can still be opened");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task PostedOpening_WithoutCash_ClosesTheStatementPeriodAndSuppliesBrokerLots()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (service, lots, _) = await OpenAsync(database);
        _cash = 0m;
        _lines = [Line("ABC", 10m)];
        var file = await StageAsync(lots, "ABC,1,2024-03-01,,10,,100");
        var review = (await ReviewAsync(service, file)).Review!;
        await service.PostAsync(_book, new(_account, StatementDate, file, review.ReviewToken!), Tenant, Company, Preparer);

        var reloaded = (await ReviewAsync(service, null)).Review!;
        var receipt = reloaded.Posted!;
        var first = (await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(
            LedgerBookId: _book, JournalEntryId: receipt.JournalEntryId))).Single();
        first.PeriodId.Should().Be(receipt.PeriodId);
        first.Entry.Description.Should().StartWith("Opening lot of ABC");
        reloaded.Lots.Should().ContainSingle().Which.JournalEntryId.Should().Be(receipt.JournalEntryId);

        // The statement covers its own date only: the first day of the year is new activity.
        var backdated = () => database.JournalStore.AppendAsync(Activity(StatementDate));
        await backdated.Should().ThrowAsync<LedgerValidationException>().WithMessage("*retained opening cutoff*");
        await database.JournalStore.AppendAsync(Activity(StatementDate.AddDays(1)));

        var opening = (await new BrokerFillLedgerScopeReader(database.JournalStore, Accounts(), _book).ReadOpeningAsync(_account.ToString("D")))!;
        opening.AsOf.Should().Be(new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero).AddTicks(-1), "the session of 31 December ends at 20:00 Eastern");
        ExchangeTradeDate.For(opening.AsOf).Should().Be(StatementDate);
        opening.Lots.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Symbol = "ABC", SecurityId = (Guid?)Abc, Quantity = 10m, CostBasis = 100m });
        (await new BrokerFillLedgerScopeReader(database.JournalStore, Accounts(), _book).ReadOpeningAsync(Guid.NewGuid().ToString("D"))).Should().BeNull();
    }

    [Theory]
    [InlineData(UserPermission.AdminMaintenance, "tenant-alpha", HttpStatusCode.OK, HttpStatusCode.Conflict)]
    [InlineData(UserPermission.ViewLedgerReports, "tenant-alpha", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewReporting, "tenant-alpha", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.AdminMaintenance, "tenant-beta", HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    public async Task Endpoint_SeparatesReadingFromPostingAndKeepsToItsTenant(UserPermission permission, string tenant, HttpStatusCode read, HttpStatusCode post)
    {
        await using var app = EndpointHost(permission, tenant, LotFiles(), Journals(), Substitute.For<IInstrumentPositionProjectionStore>());
        await app.StartAsync();
        var route = $"/api/ledger/books/{_book:D}/account-opening";

        var reading = await app.GetTestClient().GetAsync($"{route}?accountId={_account:D}");
        reading.StatusCode.Should().Be(read);
        if (read == HttpStatusCode.OK)
        {
            var opening = (await reading.Content.ReadFromJsonAsync<LedgerAccountOpeningDto>())!;
            opening.CanPost.Should().Be(permission == UserPermission.AdminMaintenance);
            opening.Review!.Status.Should().Be(LedgerAccountOpeningStatus.Ready);
        }

        // The token is not the reviewed one, so an authorized post is refused as changed.
        (await app.GetTestClient().PostAsJsonAsync(route, new PostLedgerAccountOpeningRequest(_account, StatementDate, null, "other")))
            .StatusCode.Should().Be(post);
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Endpoint_InspectsTheSelectedFileAndResolvesEveryPostedJournalAfterRestart()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var (_, lots, positions) = await OpenAsync(database);
        _lines = [Line("ABC", 3m)];
        var file = await StageAsync(lots, "ABC,1,2024-03-01,,3,,100.00");
        var route = $"/api/ledger/books/{_book:D}/account-opening";
        var account = $"{route}?accountId={_account:D}";
        var download = $"/api/portfolio/lot-exchange/stages/{file}/lots.csv";
        LedgerAccountOpeningReviewDto posted;
        await using (var app = EndpointHost(UserPermission.AdminMaintenance, Tenant, lots, database.JournalStore, positions))
        {
            await app.StartAsync();
            using var client = app.GetTestClient();
            var initial = (await client.GetFromJsonAsync<LedgerAccountOpeningDto>(account))!;
            initial.Review!.Status.Should().Be(LedgerAccountOpeningStatus.Blocked);
            initial.LotFileListIncomplete.Should().BeFalse();
            initial.LotFiles.Should().ContainSingle().Which.LotFileId.Should().Be(file);
            var selected = (await client.GetFromJsonAsync<LedgerAccountOpeningDto>($"{account}&statementDate=2025-12-31&lotFileId={file}"))!;
            selected.LotFileId.Should().Be(file);
            selected.Review!.Status.Should().Be(LedgerAccountOpeningStatus.Ready);
            selected.Review.Lots.Should().HaveCount(2).And.OnlyContain(lot => lot.JournalEntryId == null);
            (await client.GetStringAsync(download)).Should().Contain(",ACCT-001,2025-12-31,TICKER,ABC,1,2024-03-01,");
            var request = new PostLedgerAccountOpeningRequest(_account, StatementDate, file, selected.Review.ReviewToken!);
            using var refused = await client.PostAsJsonAsync(route, request with { ReviewToken = "stale" });
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await database.JournalStore.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: _book))).Should().BeEmpty();
            using var submission = await client.PostAsJsonAsync(route, request);
            submission.StatusCode.Should().Be(HttpStatusCode.OK);
            posted = (await submission.Content.ReadFromJsonAsync<LedgerAccountOpeningDto>())!.Review!;
            posted.Status.Should().Be(LedgerAccountOpeningStatus.Posted);
            posted.Posted!.Journals.Should().Be(3);
            posted.Lots.Should().HaveCount(2);
            posted.Total.Should().Be("350.25");
        }

        await using var restarted = EndpointHost(UserPermission.ViewLedgerReports, Tenant, LotFiles(), database.RestartJournalStore(), positions);
        await restarted.StartAsync();
        using var reader = restarted.GetTestClient();
        var restored = (await reader.GetFromJsonAsync<LedgerAccountOpeningDto>(account))!;
        restored.CanPost.Should().BeFalse();
        restored.LotFileListIncomplete.Should().BeNull();
        restored.Review.Should().BeEquivalentTo(posted);
        using var denied = await reader.GetAsync(download);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden, "reading the book does not confer lot exchange access");
        var receipt = restored.Review!.Posted!;
        var entries = (await reader.GetFromJsonAsync<LedgerJournalEntryDto[]>($"/api/ledger/periods/{receipt.PeriodId:D}/journal-entries"))!;
        entries.Should().HaveCount(3).And.OnlyContain(entry => entry.LedgerBookId == _book && entry.PeriodId == receipt.PeriodId);
        entries.Single(entry => entry.JournalEntryId == receipt.JournalEntryId).TotalDebits.Should().Be(250.25m);
        foreach (var lot in restored.Review.Lots)
        {
            var acquisition = entries.Single(entry => entry.JournalEntryId == lot.JournalEntryId);
            acquisition.Description.Should().StartWith("Opening lot of ABC");
            acquisition.TotalDebits.Should().Be(decimal.Parse(lot.Cost, System.Globalization.CultureInfo.InvariantCulture));
        }
        entries.Sum(entry => entry.TotalCredits).Should().Be(350.25m);
    }

    private WebApplication EndpointHost(UserPermission permission, string tenant, LotExchangeService lots, ILedgerJournalStore journals,
        IInstrumentPositionProjectionStore positions)
    {
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync("synthetic-entity", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("synthetic-entity", Tenant, Company));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ILedgerBookService>(new PostgresLedgerBookService(journals)).AddSingleton(owners)
            .AddSingleton(journals).AddSingleton(lots).AddSingleton(Service(lots, journals, positions));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = Preparer;
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            await next();
        });
        app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        app.MapLotExchangeEndpoints();
        return app;
    }

    private readonly Dictionary<DateOnly, Guid> _periods = [];

    private LedgerJournalEntryWrite Activity(DateOnly date)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var account = _account.ToString("D");
        return new LedgerJournalEntryWrite(new JournalEntry(id, at, "Deposit",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashFor(account), 5m, 0m, "Deposit"),
            new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CapitalAccountFor(account), 0m, 5m, "Deposit")
        ], new JournalEntryMetadata(FinancialAccountId: account, EffectiveDate: date)), _book, _periods.GetValueOrDefault(new(date.Year, date.Month, 1)), LedgerBookId: _book);
    }

    private async Task<(AccountOpeningService Service, LotExchangeService Lots, IInstrumentPositionProjectionStore Positions)> OpenAsync(LedgerPostgresTestDatabase database)
    {
        var at = new DateTimeOffset(2025, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await database.JournalStore.SaveLedgerBookAsync(Book() with { CreatedAt = at, UpdatedAt = at });
        foreach (var month in new DateOnly[] { new(2025, 12, 1), new(2026, 1, 1) })
        {
            _periods[month] = Guid.NewGuid();
            await database.JournalStore.SavePeriodAsync(new LedgerAccountingPeriod(_periods[month], _book, month.Year, month.Month,
                $"{month:yyyy-MM}", month, month.AddMonths(1).AddDays(-1), "Open", at, null, 0), 0);
        }

        var authority = await database.SeedLotReferenceAuthorityAsync(_book, Abc, Guid.NewGuid());
        await database.SeedLotReferenceAuthorityAsync(_book, Xyz, Guid.NewGuid());
        var lots = LotFiles();
        return (Service(lots, database.JournalStore, authority.Positions), lots, authority.Positions);
    }

    private AccountOpeningService Service(LotExchangeService lots, ILedgerJournalStore journals, IInstrumentPositionProjectionStore positions)
    {
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => _securities.GetValueOrDefault(call.ArgAt<Guid>(0)));
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            _securities.Values.FirstOrDefault(security => security.DisplayName == call.ArgAt<ResolveSecurityRequest>(0).IdentifierValue) is { } found
                ? SecurityCanonicalResolution.Resolve(found.SecurityId) : SecurityCanonicalResolution.NotFound);
        return new(journals, journals as ILedgerAccountOpeningStore ?? Substitute.For<ILedgerAccountOpeningStore>(), Accounts(), lots, securities, resolver, positions);
    }

    private IAccountQueryService Accounts()
    {
        var batch = new CustodianStatementBatchDto(Guid.Parse("b0000000-0000-0000-0000-000000000001"), _account, StatementDate, "Synthetic custodian", "test", 1,
            DateTimeOffset.UnixEpoch, _statementBy, new(1, StatementBalanceSource.EvidenceFor("import-1"), new string('b', 64)));
        var accounts = Substitute.For<IAccountQueryService>();
        accounts.ListAccountsAsync(null, true, null, Arg.Any<CancellationToken>()).Returns([
            new AccountSummaryDto(_account, AccountTypeDto.Brokerage, _entity, null, null, null, "A-1", "Synthetic account", "USD", "Synthetic broker", true, DateTimeOffset.UnixEpoch, null, null, null, null, null),
            new AccountSummaryDto(Guid.NewGuid(), AccountTypeDto.Brokerage, Guid.NewGuid(), null, null, null, "A-2", "Someone else's", "USD", null, true, DateTimeOffset.UnixEpoch, null, null, null, null, null)]);
        accounts.GetBalanceTimelineAsync(_account, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>()).Returns(_ =>
            [new AccountBalanceSnapshotDto(Guid.Parse("c0000000-0000-0000-0000-000000000001"), _account, null, StatementDate, "USD", _cash, 0m, null, null,
                StatementBalanceSource.For("synthetic"), DateTimeOffset.UnixEpoch, "import-1")]);
        accounts.GetCustodianSnapshotAsync(_account, StatementDate, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new CustodianHoldingSnapshotDto(batch, _lines));
        return accounts;
    }

    private ILedgerJournalStore Journals(string periodStatus = "Open")
    {
        var journals = Substitute.For<ILedgerJournalStore>();
        journals.GetLedgerBookAsync(_book, Arg.Any<CancellationToken>()).Returns(Book());
        journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([]);
        journals.ListPeriodsAsync(_book, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns([
            new LedgerAccountingPeriod(Guid.Parse("d0000000-0000-0000-0000-000000000001"), _book, 2026, 1, "2026-01", new(2026, 1, 1), new(2026, 1, 31), periodStatus,
                DateTimeOffset.UnixEpoch, null, 1)]);
        return journals;
    }

    private LedgerBookRecord Book() => new(_book, "synthetic-entity", _entity, FundStructureNodeKindDto.Entity, "Entity book", "USD",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private LotExchangeService LotFiles()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "appsettings.json");
        System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new AppConfig(DataRoot: Path.Combine(_root, "data"))));
        var config = new ConfigStore(path);
        var watchlists = new WatchlistService(config);
        using var client = new HttpClient();
        var runs = new PortfolioImportRunService(config, new PortfolioImportService(config, watchlists, client), watchlists,
            new HoldingsMigrationTests.Queue { Id = Guid.NewGuid() });
        return new(config, new HoldingsMigrationService(config, runs, null), null);
    }

    /// <summary>Each row is instrument, lot id, acquisition date, holding start, quantity, cost per unit, total cost.</summary>
    private static async Task<string> StageAsync(LotExchangeService lots, params string[] rows)
    {
        var csv = string.Join('\n', rows.Select(row => $"1,ACCT-001,{StatementDate:yyyy-MM-dd},TICKER,{row},USD").Prepend(LotHeader)) + "\n";
        var stage = await lots.StageAsync(Tenant, Company, Preparer, LotExchangeSchema.CanonicalProfileId, "lots.csv", new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        stage.Status.Should().Be(HoldingsStageStatus.Ready);
        return stage.StageId;
    }

    private async Task<LedgerAccountOpeningDto> ReviewAsync(AccountOpeningService service, string? file)
        => (await service.ReviewAsync(_book, _account, StatementDate, file, Tenant, Company, Preparer))!;

    private CustodianPositionLineDto Line(string symbol, decimal quantity)
        => new(Guid.NewGuid(), Guid.Empty, _account, StatementDate, symbol, "Symbol", quantity, quantity, "USD", symbol, null, quantity < 0m);

    private static SecurityDetailDto Security(Guid id, string ticker)
    {
        var none = JsonSerializer.SerializeToElement(new { });
        var from = DateTimeOffset.Parse("2020-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        return new(id, "Equity", SecurityStatusDto.Active, ticker, "USD", none, none, [new(SecurityIdentifierKind.Ticker, ticker, true, from)], [], 1, from, null);
    }
}
