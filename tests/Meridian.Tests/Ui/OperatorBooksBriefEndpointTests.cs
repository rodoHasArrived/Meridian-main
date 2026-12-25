using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Ui;

/// <summary>
/// What the books brief says changed since a visit: each part states what it read, and a refused,
/// failed or partial read never looks like "nothing changed". All records are synthetic.
/// </summary>
public sealed class OperatorBooksBriefEndpointTests : IDisposable
{
    private const string Tenant = "tenant-brief";
    private const string Company = "company-brief";
    private const string Fund = "synthetic-fund";
    private const UserPermission Both = UserPermission.ManageDirectLending;

    private static readonly DateTimeOffset Visit = new(2026, 12, 23, 17, 40, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Before = Visit.AddDays(-3);
    private static readonly DateTimeOffset After = Visit.AddHours(5);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-books-brief-tests", Guid.NewGuid().ToString("N"));
    private readonly FileReconciliationBreakQueueRepository _breaks;
    private readonly InMemoryManualJournalEntryDraftStore _journals = new();
    private readonly IFundProfileTenancyRegistry _tenancy = Substitute.For<IFundProfileTenancyRegistry>();
    private readonly IOperatorSurfaceVisitStore _visits = Substitute.For<IOperatorSurfaceVisitStore>();

    public OperatorBooksBriefEndpointTests()
    {
        _breaks = new FileReconciliationBreakQueueRepository(_root, NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        _tenancy.ResolveAsync(Fund, Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership(Fund, Tenant, Company));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ACorrectionAndAClosedBreak_AreBothFoundInOneRead_AndNoVisitIsRecorded()
    {
        await _breaks.SaveAsync(Break("closed") with
        {
            Status = ReconciliationBreakQueueStatus.Resolved,
            ResolvedAt = After,
            Measures = [new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, 100.000000000000000001m, 90m, -10.000000000000000001m, null, "USD")]
        });
        var correction = Correction();
        await _journals.SaveAsync(correction);

        var brief = await ReadAsync();

        brief.Since.Should().Be(Visit);
        brief.Breaks.State.Should().Be(BooksBriefSectionState.Read);
        brief.Breaks.Counts.Should().Be(new BooksBriefBreakCountsDto(0, 0, 1, 0, 0, 0));
        var row = brief.Breaks.Rows.Should().ContainSingle().Subject;
        row.Should().Match<BooksBriefBreakDto>(item => item.BreakId == "closed" && item.Change == BooksBriefBreakChange.Resolved
            && !item.AlsoOpened && item.At == After);
        row.Difference!.ValueExact.Should().Be("-10.000000000000000001");
        brief.Corrections.Should().BeEquivalentTo(new BooksBriefCorrectionSectionDto(BooksBriefSectionState.Read, null, 1,
            [new(correction.JournalEntryId, Fund, correction.LedgerBookId, BooksBriefCorrectionKind.PriorPeriodAdjustment, After, new(450m, "USD"))], false));
        _visits.ReceivedCalls().Should().BeEmpty("reading the brief must not move the baseline it is measured from");
    }

    [Fact]
    public async Task CommentAndReassignment_AreNotChangesToTheBooks()
    {
        await _breaks.SaveAsync(Break("discussed"));
        var scope = new ReconciliationBreakQueueScope(Tenant, Company);
        foreach (var action in new[] { ReconciliationCaseworkAction.AddComment, ReconciliationCaseworkAction.Assign })
        {
            var item = (await _breaks.GetByIdAsync(scope, "discussed"))!;
            (await _breaks.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand("discussed", action, "synthetic-operator",
                $"command-{action}", $"correlation-{action}", "tests", item.Version, Reason: "Synthetic", Assignee: "synthetic-operator",
                Note: "Synthetic note"))).Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        }
        (await _breaks.GetByIdAsync(scope, "discussed"))!.LastUpdatedAt.Should().BeAfter(Visit);

        var brief = await ReadAsync();

        brief.Breaks.State.Should().Be(BooksBriefSectionState.Read);
        brief.Breaks.Rows.Should().BeEmpty();
        brief.Breaks.Counts.Should().Be(new BooksBriefBreakCountsDto(0, 0, 0, 0, 0, 0));
    }

    [Fact]
    public async Task BreaksOfAnotherCompany_NeverAppear()
    {
        await _breaks.SaveAsync(Break("mine", After));
        await _breaks.SaveAsync(Break("other-company", After) with { CompanyId = "company-other" });
        await _breaks.SaveAsync(Break("other-tenant", After) with { TenantId = "tenant-other" });

        var brief = await ReadAsync();

        brief.Breaks.Rows.Should().ContainSingle(row => row.BreakId == "mine");
        brief.Breaks.Counts!.Opened.Should().Be(1);
    }

    [Fact]
    public async Task MoreThanFiveBreaks_ListTheLatestAndCountAll()
    {
        for (var index = 0; index < 7; index++)
            await _breaks.SaveAsync(Break($"break-{index}", After.AddMinutes(index)));

        var breaks = (await ReadAsync()).Breaks;

        breaks.Rows.Select(row => row.BreakId).Should().Equal("break-6", "break-5", "break-4", "break-3", "break-2");
        breaks.HasMore.Should().BeTrue();
        breaks.Counts!.Opened.Should().Be(7);
    }

    [Fact]
    public async Task ClosedBreakWithNoClosingTime_MakesTheListPartial_WithoutATotal()
    {
        var undated = Break("undated") with { Status = ReconciliationBreakQueueStatus.Resolved, LastUpdatedAt = After };
        await _breaks.SaveAsync(undated);

        var breaks = (await ReadAsync()).Breaks;

        breaks.State.Should().Be(BooksBriefSectionState.Partial);
        breaks.Counts.Should().BeNull();
        breaks.Reason.Should().Be("Some closed breaks record no closing time, so they are not listed.");
    }

    public static TheoryData<string, ReconciliationBreakQueueItem, BooksBriefBreakChange?, bool> Changes => new()
    {
        { "opened", Break("b", After), BooksBriefBreakChange.Opened, false },
        { "opened and closed is one row", Break("b", After) with { Status = ReconciliationBreakQueueStatus.Resolved, ResolvedAt = After.AddHours(1) }, BooksBriefBreakChange.Resolved, true },
        { "reopened", Break("b") with { ReopenedAt = After }, BooksBriefBreakChange.Reopened, false },
        { "signed off after an earlier resolution", Break("b") with { Status = ReconciliationBreakQueueStatus.SignedOff, ResolvedAt = Before, DisposedAt = Before, SignedOffAt = After }, null, false },
        { "signed off with no other closing time", Break("b") with { Status = ReconciliationBreakQueueStatus.SignedOff, SignedOffAt = After }, BooksBriefBreakChange.Resolved, false },
        { "waived is stored as resolved", Break("b") with { Status = ReconciliationBreakQueueStatus.Resolved, ResolvedAt = After, DisposedAt = After, Disposition = ReconciliationBreakDispositionDto.Waived }, BooksBriefBreakChange.Waived, false },
        { "superseded is stored as dismissed", Break("b") with { Status = ReconciliationBreakQueueStatus.Dismissed, ResolvedAt = After, DisposedAt = After, Disposition = ReconciliationBreakDispositionDto.Superseded }, BooksBriefBreakChange.Superseded, false },
        { "false positive is stored as resolved", Break("b") with { Status = ReconciliationBreakQueueStatus.Resolved, ResolvedAt = After, Disposition = ReconciliationBreakDispositionDto.Resolved, ResolutionCode = "DismissedFalsePositive" }, BooksBriefBreakChange.Dismissed, false },
        { "closed before the visit", Break("b") with { Status = ReconciliationBreakQueueStatus.Resolved, ResolvedAt = Before }, null, false },
        { "still open", Break("b"), null, false }
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void Break_IsDescribedByItsLatestChange(string because, ReconciliationBreakQueueItem item, BooksBriefBreakChange? expected, bool alsoOpened)
    {
        var row = WorkstationEndpoints.ToBooksBriefBreak(item, Visit);

        (row?.Change).Should().Be(expected, because);
        (row?.AlsoOpened ?? false).Should().Be(alsoOpened, because);
    }

    [Fact]
    public async Task OnlyPostedCorrectionsOfThisCompany_AreListed()
    {
        var closing = Correction() with { EntryType = ManualJournalEntryTypeDto.ClosingEntry };
        var reversal = Correction() with { PriorPeriodAdjustmentSource = null, ReversalOfJournalEntryId = Guid.NewGuid(), PostedAtUtc = After.AddMinutes(1) };
        var rebook = Correction() with { PriorPeriodAdjustmentSource = null, RebookedFromJournalEntryId = Guid.NewGuid(), PostedAtUtc = After.AddMinutes(2) };
        var markReversal = Correction();
        markReversal = markReversal with { PriorPeriodAdjustmentSource = markReversal.PriorPeriodAdjustmentSource! with { ReversePeriodEndMark = true } };
        await _journals.SaveBatchAsync([
            reversal, rebook, closing, markReversal,
            Correction() with { PriorPeriodAdjustmentSource = null, ReversalOfJournalEntryId = closing.JournalEntryId },
            Correction() with { PriorPeriodAdjustmentSource = null },
            Correction() with { Status = ManualJournalEntryStatusDto.Approved, PostedAtUtc = null, ApprovedAtUtc = After },
            Correction() with { PostedAtUtc = Before },
            Correction() with { TenantId = "tenant-other" },
            Correction() with { CompanyId = "company-other" }
        ]);

        var corrections = (await ReadAsync()).Corrections;

        corrections.Count.Should().Be(2);
        corrections.Rows.Select(row => (row.JournalEntryId, row.Kind)).Should().Equal(
            (rebook.JournalEntryId, BooksBriefCorrectionKind.Rebook), (reversal.JournalEntryId, BooksBriefCorrectionKind.Reversal));
    }

    [Fact]
    public void Correction_WithMixedCurrencies_GivesNoAmount()
    {
        var draft = Correction();
        draft = draft with { Lines = [draft.Lines[0], draft.Lines[1] with { Currency = "EUR" }] };

        WorkstationEndpoints.ToBooksBriefCorrection(draft, Visit, new HashSet<Guid>())!.Amount.Should().BeNull();
    }

    [Fact]
    public async Task FundNotRecordedAsTheCallersCompany_IsWithheldAndSaid()
    {
        await _journals.SaveAsync(Correction() with { FundProfileId = "unclaimed-fund" });

        var corrections = (await ReadAsync()).Corrections;

        corrections.State.Should().Be(BooksBriefSectionState.Partial);
        corrections.Count.Should().BeNull();
        corrections.Rows.Should().BeEmpty();
        corrections.Reason.Should().Be("Some corrections are not listed, because their fund is not recorded as your company's.");
    }

    [Theory]
    [InlineData(UserPermission.ViewSecurityMaster, BooksBriefSectionState.Read, BooksBriefSectionState.NotPermitted)]
    [InlineData(UserPermission.ManageLedgerReports, BooksBriefSectionState.NotPermitted, BooksBriefSectionState.Read)]
    [InlineData(UserPermission.ViewLedgerReports, BooksBriefSectionState.NotPermitted, BooksBriefSectionState.NotPermitted)]
    [InlineData(UserPermission.ViewTrades, BooksBriefSectionState.NotPermitted, BooksBriefSectionState.NotPermitted)]
    public async Task EachPart_NeedsItsOwnPermission_AndARefusedPartGivesNoCount(
        UserPermission permission, BooksBriefSectionState breaks, BooksBriefSectionState corrections)
    {
        await _breaks.SaveAsync(Break("opened", After));
        await _journals.SaveAsync(Correction());

        var brief = await ReadAsync(permission);

        brief.Breaks.State.Should().Be(breaks);
        brief.Corrections.State.Should().Be(corrections);
        (brief.Breaks.Counts is null).Should().Be(breaks == BooksBriefSectionState.NotPermitted);
        (brief.Corrections.Count is null).Should().Be(corrections == BooksBriefSectionState.NotPermitted);
        brief.Breaks.Rows.Should().HaveCount(breaks == BooksBriefSectionState.Read ? 1 : 0);
        brief.Corrections.Rows.Should().HaveCount(corrections == BooksBriefSectionState.Read ? 1 : 0);
    }

    [Fact]
    public async Task FailedRead_MakesOnlyItsOwnPartUnavailable()
    {
        await _breaks.SaveAsync(Break("opened", After));
        var journals = Substitute.For<IManualJournalEntryDraftStore>();
        journals.ListFundProfileIdsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new IOException("secret-path"));

        var response = await SendAsync(Query(Visit), Both, journals);
        var text = await response.Content.ReadAsStringAsync();
        var brief = JsonSerializer.Deserialize(text, OperatorBooksBriefJsonContext.Default.OperatorBooksBriefDto)!;

        brief.Breaks.Counts!.Opened.Should().Be(1);
        brief.Corrections.Should().BeEquivalentTo(new BooksBriefCorrectionSectionDto(BooksBriefSectionState.Unavailable, null, null, [], false));
        text.Should().NotContain("secret-path");
    }

    [Fact]
    public async Task FailedOwnershipCheck_IsUnavailable_NotAnEmptyList()
    {
        await _journals.SaveAsync(Correction());
        _tenancy.ResolveAsync(Fund, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());

        (await ReadAsync()).Corrections.State.Should().Be(BooksBriefSectionState.Unavailable);
    }

    [Fact]
    public async Task CancelledRequest_StopsInsteadOfReportingAnUnavailablePart()
    {
        using var cancel = new CancellationTokenSource();
        var journals = Substitute.For<IManualJournalEntryDraftStore>();
        journals.ListFundProfileIdsAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            cancel.Cancel();
            call.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<string>>([]);
        });

        var act = () => SendAsync(Query(Visit), Both, journals, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("?since=yesterday")]
    [InlineData("?since=2026-12-23T17:40:00")]
    [InlineData("?since=2999-01-01T00:00:00Z")]
    public async Task SinceWithoutAPastTimeAndItsOffset_IsRefused(string query)
        => (await SendAsync(query, Both)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

    [Fact]
    public async Task AccountTheCallerCannotRead_IsRefused()
        => (await SendAsync($"{Query(Visit)}&fundAccountId={Guid.NewGuid()}", Both)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

    private static string Query(DateTimeOffset since) => $"?since={Uri.EscapeDataString(since.ToString("O"))}";

    private async Task<OperatorBooksBriefDto> ReadAsync(UserPermission permissions = Both)
    {
        var response = await SendAsync(Query(Visit), permissions);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync(OperatorBooksBriefJsonContext.Default.OperatorBooksBriefDto))!;
    }

    private async Task<HttpResponseMessage> SendAsync(string query, UserPermission permissions, IManualJournalEntryDraftStore? journals = null, CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IReconciliationBreakQueueRepository>(_breaks);
        builder.Services.AddSingleton(journals ?? _journals);
        builder.Services.AddSingleton(_tenancy);
        builder.Services.AddSingleton(_visits);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "synthetic-operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = Company;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = Tenant;
            await next();
        });
        app.UseRouting();
        typeof(WorkstationEndpoints).GetMethod("MapOperatorBooksBriefEndpoint", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [app.MapGroup("/api/workstation")]);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();
        var response = await client.GetAsync($"/api/workstation/operator/books-brief{query}", ct);
        await response.Content.LoadIntoBufferAsync(ct);
        return response;
    }

    private static ReconciliationBreakQueueItem Break(string id, DateTimeOffset? detectedAt = null) => new(
        id, "synthetic-run", "Synthetic", ReconciliationBreakCategory.CashMismatch, ReconciliationBreakQueueStatus.Open, 10m,
        "Synthetic difference", null, detectedAt ?? Before, detectedAt ?? Before)
    {
        TenantId = Tenant,
        CompanyId = Company
    };

    private static ManualJournalEntryDraftDto Correction()
    {
        var target = Guid.NewGuid();
        return new ManualJournalEntryDraftDto(Guid.NewGuid(), ManualJournalEntryStatusDto.Posted, Fund, Guid.NewGuid(), AccountingBasisKindDto.Gaap,
            new DateOnly(2026, 12, 24), target.ToString("D"), null, null, "USD", "Synthetic", "synthetic-preparer", Before, After, 1,
            [
                new("debit", AccountingTemplateLineSideDto.Debit, 450m, "USD", "Assets/Synthetic"),
                new("credit", AccountingTemplateLineSideDto.Credit, 450m, "USD", "Income/Synthetic")
            ], [], [], TotalDebits: 450m, TotalCredits: 450m, PostedAtUtc: After, TenantId: Tenant, CompanyId: Company)
        {
            PriorPeriodAdjustmentSource = new(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 11, 30), target,
                new DateOnly(2026, 12, 24), "synthetic-intent", "Synthetic reason", ReversePeriodEndMark: false)
        };
    }
}
