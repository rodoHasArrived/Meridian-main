using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Xunit;
using static Meridian.Tests.FinancialOperations.AccountingClassification.AccountingRuleBookTests;
using static Meridian.Tests.FinancialOperations.AccountingClassification.TransactionClassifierTests;
using Fixture = Meridian.Tests.FinancialOperations.AccountingClassification.StatementAccountingWorkflowTests.Fixture;

namespace Meridian.Tests.FinancialOperations.AccountingClassification;

/// <summary>One person may prepare and approve a book's work only when the book says so, and the label stays.</summary>
public sealed class SinglePersonBookTests
{
    private const string Owner = "preparer";

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task OnePersonTakesAStatementEntryFromDraftToPostedAndReversed_AndEveryStepKeepsItsLabel()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        var fixture = await Fixture.PostgresAsync(db);
        fixture.Accept(Credit);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Adjudicate, 0, Credit) with { Treatment = StatementTreatment.CashInterest });
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.Prepare, 1, Credit));
        var submitted = await fixture.SubmitAsync((await fixture.AllDrafts()).Single());

        var before = () => fixture.ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, Owner);
        await before.Should().ThrowAsync<InvalidOperationException>("a book keeps separate reviewers until someone changes it");

        await SetAsync(db, LedgerBookOperationMode.SinglePerson, 0);
        var approved = await fixture.ActAsync(submitted, JournalEntryLifecycleActionDto.Approve, Owner);
        approved.LifecycleTransitions[^1].SelfAttested.Should().BeTrue();
        var posted = await fixture.ActAsync(approved, JournalEntryLifecycleActionDto.Post, Owner);
        posted.LifecycleTransitions[^1].SelfAttested.Should().BeTrue();
        LedgerSelfAttestation.Applies((await Journals(db)).Single().Entry.Metadata).Should().BeTrue();

        // Going back to separate reviewers changes the next step, never the steps already taken.
        await SetAsync(db, LedgerBookOperationMode.SeparateReviewers, 1);
        var withdrawn = () => fixture.ActAsync(posted, JournalEntryLifecycleActionDto.Reverse, Owner);
        await withdrawn.Should().ThrowAsync<InvalidOperationException>();
        LedgerSelfAttestation.Applies((await Journals(db)).Single().Entry.Metadata).Should().BeTrue();

        // A reversal is an adjustment, which the ledger itself checks for a second person.
        await SetAsync(db, LedgerBookOperationMode.SinglePerson, 2);
        await fixture.ActAsync(posted, JournalEntryLifecycleActionDto.Reverse, Owner);
        var reversal = await fixture.SubmitAsync((await fixture.AllDrafts()).Single(draft => draft.ReversalOfJournalEntryId == posted.JournalEntryId));
        var reversalApproved = await fixture.ActAsync(reversal, JournalEntryLifecycleActionDto.Approve, Owner);
        await fixture.ActAsync(reversalApproved, JournalEntryLifecycleActionDto.Post, Owner);
        (await Journals(db)).Should().HaveCount(2).And.OnlyContain(record => LedgerSelfAttestation.Applies(record.Entry.Metadata));
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task TheSettingIsAppendOnlyAndRefusesAStaleOrEmptyChange()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        await Fixture.PostgresAsync(db);
        var book = Fixture.Book.LedgerBookId;
        (await db.JournalStore.GetBookOperationModeAsync(book)).Should().Be(LedgerBookOperationMode.SeparateReviewers);

        var noReason = () => db.JournalStore.ChangeBookOperationAsync(new(book, LedgerBookOperationMode.SinglePerson, 0, "owner", " "));
        await noReason.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{ILedgerBookOperationStore.ChangeInvalidCode}*");
        var first = await SetAsync(db, LedgerBookOperationMode.SinglePerson, 0);
        var stale = () => SetAsync(db, LedgerBookOperationMode.SeparateReviewers, 0);
        await stale.Should().ThrowAsync<LedgerBookValidationException>().WithMessage($"{ILedgerBookOperationStore.ChangeConflictCode}*");
        var unknown = () => db.JournalStore.ChangeBookOperationAsync(new(Guid.NewGuid(), LedgerBookOperationMode.SinglePerson, 0, "owner", "x"));
        await unknown.Should().ThrowAsync<KeyNotFoundException>();
        (await db.JournalStore.GetBookOperationModeAsync(book, first.RecordedAtUtc.AddSeconds(-1))).Should().Be(LedgerBookOperationMode.SeparateReviewers);
        (await db.JournalStore.GetBookOperationModeAsync(book)).Should().Be(LedgerBookOperationMode.SinglePerson);

        await using var connection = new Npgsql.NpgsqlConnection(db.Options.ConnectionString);
        await connection.OpenAsync();
        var table = $"\"{db.Options.SchemaName}\".ledger_book_operation_declarations";
        foreach (var sql in new[] { $"update {table} set reason = 'rewritten'", $"delete from {table}", $"truncate table {table}" })
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            var rewrite = () => command.ExecuteNonQueryAsync();
            await rewrite.Should().ThrowAsync<Npgsql.PostgresException>();
        }
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task TheLedgerAcceptsAnOwnApprovalOnlyWithBothTheSettingAndTheLabel()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        await Fixture.PostgresAsync(db);
        var refused = "*an independent approver is required*";
        async Task RefusedAsync(bool labeled)
        {
            var append = () => db.JournalStore.AppendAsync(OwnAdjustment(labeled));
            await append.Should().ThrowAsync<LedgerValidationException>().WithMessage(refused);
        }

        await RefusedAsync(labeled: false);
        await RefusedAsync(labeled: true);
        await SetAsync(db, LedgerBookOperationMode.SinglePerson, 0);
        await RefusedAsync(labeled: false);
        await db.JournalStore.AppendAsync(OwnAdjustment(labeled: true));
        (await Journals(db)).Should().ContainSingle();
    }

    private static LedgerJournalEntryWrite OwnAdjustment(bool labeled)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 1, 20, 0, 0, 0, TimeSpan.Zero);
        var tags = labeled ? new Dictionary<string, string> { [SelfAttestedStep.JournalTag] = SelfAttestedStep.JournalTagValue } : null;
        return new(new JournalEntry(id, at, "Correction",
            [
                new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CashFor("account"), 5m, 0m, "Correction"),
                new LedgerEntry(Guid.NewGuid(), id, at, LedgerAccounts.CapitalAccountFor("account"), 0m, 5m, "Correction")
            ], new JournalEntryMetadata(EffectiveDate: new(2026, 1, 20), IdempotencyKey: id.ToString("D"), Tags: tags)),
            Fixture.Book.LedgerBookId, Period, PostingKind: LedgerPostingKindDto.Adjustment, LedgerBookId: Fixture.Book.LedgerBookId,
            AdjustmentApproval: new("approval", LedgerAdjustmentApprovalStatusDto.Approved, "owner", DateTimeOffset.UtcNow, "correction", EvidenceLink: "evidence"),
            PostingCommand: new AccountingPostingCommandDto(id, Fixture.Book.LedgerBookId, Period, new(2026, 1, 20), at, id.ToString("D"),
                AccountingPostingIntentDto.Adjustment, ApprovalState: AccountingPostingApprovalStateDto.Approved, ApprovalId: "approval",
                OperatorRationale: "Corrects the posted entry.", LedgerBookId: Fixture.Book.LedgerBookId)
            { PreparedBy = "owner" });
    }

    [Fact]
    public async Task OnePersonApprovesTheirOwnExclusionAndTheCloseCountsItSeparately()
    {
        var fixture = new Fixture(SinglePersonLedger());
        fixture.Accept(Credit);
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.RequestExclusion, 0, Credit));
        await fixture.ExecuteAsync(fixture.Command(StatementAccountingAction.ApproveExclusion, 1, Credit));

        var close = await fixture.CloseAsync();
        close.Status.Should().Be("Ready", close.Message);
        close.Message.Should().Contain("0 independently excluded, 1 excluded and self-attested (not independently reviewed)");
        var workspace = await fixture.Service.GetAsync(Subject.ForPeriod(Period), "tenant", "company", default);
        workspace.SinglePerson.Should().BeTrue();
        workspace.Rows.Single().SelfAttested.Should().BeTrue();
        workspace.Audit.Count(row => row.SelfAttested).Should().Be(1, "only the approval is self-attested");
    }

    [Fact]
    public async Task AJournalSomeoneTypedStillNeedsASecondPerson()
    {
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var fixture = new Fixture(SinglePersonLedger(), drafts: drafts);
        ManualJournalEntryLineDto Line(string id, AccountingTemplateLineSideDto side, string account)
            => new(id, side, 5m, "USD", account, EvidenceLink: "evidence");
        var typed = new ManualJournalEntryDraftDto(Guid.NewGuid(), ManualJournalEntryStatusDto.Submitted, "fund", Fixture.Book.LedgerBookId,
            AccountingBasisKindDto.Primary, new(2026, 1, 20), Period.ToString("D"), Subject.EntityId.ToString("D"), null, "USD", "Typed entry",
            Owner, Now, Now, 1, [Line("1", AccountingTemplateLineSideDto.Debit, "Assets:Cash"), Line("2", AccountingTemplateLineSideDto.Credit, "Income:Interest")],
            ["evidence"], [], TenantId: "tenant", CompanyId: "company");
        await drafts.SaveAsync(typed);

        var approve = () => fixture.ActAsync(typed, JournalEntryLifecycleActionDto.Approve, Owner);

        await approve.Should().ThrowAsync<InvalidOperationException>().WithMessage("*independent*");
    }

    [Fact]
    public void AnAuthorApprovesTheirOwnRuleOnlyInASinglePersonBook()
    {
        var refused = () => AccountingRuleBook.Approve([Draft()], Rule, 1, "Writer", Now, Correct());
        refused.Should().Throw<UnauthorizedAccessException>();

        AccountingRuleBook.Approve([Draft()], Rule, 1, "Writer", Now, Correct(), singlePerson: true)
            .Single().Approval!.SelfAttested.Should().BeTrue();
        AccountingRuleBook.Approve([Draft()], Rule, 1, "reviewer", Now, Correct(), singlePerson: true)
            .Single().Approval!.SelfAttested.Should().BeFalse("a second person did review this one");
        JsonSerializer.Serialize(Approved().Approval).Should().NotContain("SelfAttested", "older records keep their exact form");
    }

    [Theory]
    [InlineData(UserPermission.AdminMaintenance, "tenant", HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData(UserPermission.ViewLedgerReports, "tenant", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.ViewReporting, "tenant", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(UserPermission.AdminMaintenance, "other", HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    public async Task OnlyAnAdministratorOfTheTenantChangesTheSetting(
        UserPermission permission, string tenant, HttpStatusCode read, HttpStatusCode change)
    {
        var book = Fixture.Book;
        var ledger = Substitute.For<ILedgerJournalStore, ILedgerBookOperationStore>();
        ledger.GetLedgerBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(book);
        var store = (ILedgerBookOperationStore)ledger;
        store.ListBookOperationChangesAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(
            [new LedgerBookOperationDeclarationDto(book.LedgerBookId, 1, LedgerBookOperationMode.SinglePerson, "owner", "I run this book alone.", Now)]);
        var owners = Substitute.For<IFundProfileTenancyRegistry>();
        owners.ResolveAsync(book.FundProfileId, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(book.FundProfileId, "tenant", "company"));
        var books = Substitute.For<ILedgerBookService>();
        books.GetBookAsync(book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(book.LedgerBookId, book.FundProfileId,
            book.FundStructureNodeId, FundStructureNodeKindDto.Entity, "Scoped", "USD", Now, Now));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(ledger).AddSingleton(owners).AddSingleton(books);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "owner";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permission;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = tenant;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = "company";
            await next();
        });
        app.MapLedgerEndpoints(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await app.StartAsync();
        var route = $"/api/ledger/books/{book.LedgerBookId:D}/operation";

        var reading = await app.GetTestClient().GetAsync(route);
        reading.StatusCode.Should().Be(read);
        if (read == HttpStatusCode.OK)
        {
            var setting = (await reading.Content.ReadFromJsonAsync<LedgerBookOperationDto>())!;
            setting.Should().BeEquivalentTo(new { Mode = LedgerBookOperationMode.SinglePerson, Sequence = 1, CanChange = change == HttpStatusCode.OK });
        }

        var changing = await app.GetTestClient().PostAsJsonAsync(route,
            new ChangeLedgerBookOperationRequestDto(LedgerBookOperationMode.SeparateReviewers, 1, "A second person joined."));
        changing.StatusCode.Should().Be(change);
        await store.Received(change == HttpStatusCode.OK ? 1 : 0).ChangeBookOperationAsync(
            Arg.Is<LedgerBookOperationChange>(item => item.DeclaredBy == "owner" && item.ExpectedSequence == 1), Arg.Any<CancellationToken>());

        store.ChangeBookOperationAsync(Arg.Any<LedgerBookOperationChange>(), Arg.Any<CancellationToken>())
            .Returns<LedgerBookOperationDeclarationDto>(_ => throw new LedgerBookValidationException($"{ILedgerBookOperationStore.ChangeConflictCode}: changed"));
        (await app.GetTestClient().PostAsJsonAsync(route, new ChangeLedgerBookOperationRequestDto(LedgerBookOperationMode.SeparateReviewers, 0, "Stale")))
            .StatusCode.Should().Be(change == HttpStatusCode.OK ? HttpStatusCode.Conflict : change);
    }

    private static ILedgerJournalStore SinglePersonLedger()
    {
        var ledger = Substitute.For<ILedgerJournalStore, ILedgerBookOperationReader>();
        ledger.GetLedgerBookAsync(Fixture.Book.LedgerBookId, Arg.Any<CancellationToken>()).Returns(Fixture.Book);
        ledger.GetPeriodAsync(Period, Arg.Any<CancellationToken>()).Returns(Fixture.Open);
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<LedgerJournalEntryRecord>());
        ((ILedgerBookOperationReader)ledger).GetBookOperationModeAsync(Fixture.Book.LedgerBookId, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(LedgerBookOperationMode.SinglePerson);
        return ledger;
    }

    private static Task<LedgerBookOperationDeclarationDto> SetAsync(LedgerPostgresTestDatabase db, LedgerBookOperationMode mode, int expected)
        => db.JournalStore.ChangeBookOperationAsync(new(Fixture.Book.LedgerBookId, mode, expected, "owner", "Synthetic operating change"));

    private static Task<IReadOnlyList<LedgerJournalEntryRecord>> Journals(LedgerPostgresTestDatabase db) => db.JournalStore.GetByPeriodAsync(Period);
}
