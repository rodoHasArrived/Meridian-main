using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Harness = Meridian.Tests.SecurityMaster.Workbench.SecurityCreationGovernanceTests.Harness;

namespace Meridian.Tests.SecurityMaster.Workbench;

/// <summary>
/// The one rule every in-process caller shares: under the Institutional profile a new security becomes a
/// creation draft or is refused, never a security. The service enforces it for callers that skip the gate.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityMasterCreationGateTests
{
    private const string Author = "synthetic.importer";

    [Fact]
    public async Task TheService_RefusesBothDirectCreates_OnlyUnderTheInstitutionalProfile()
    {
        var harness = new Harness();
        await harness.Canonical.Service.Invoking(s => s.CreateAsync(Request("DIR")))
            .Should().ThrowAsync<GovernedCreationRequiredException>().WithMessage("GovernedCreationRequired*");
        await harness.Canonical.Service.Invoking(s => s.CreateWithConflictsAsync(Request("DIR"), default))
            .Should().ThrowAsync<GovernedCreationRequiredException>();
        harness.Canonical.Appended.Should().BeEmpty();

        var standard = new Harness(profile: SecurityMasterGovernanceProfile.Standard);
        await standard.Canonical.Service.CreateAsync(Request("DIR"));
        standard.Canonical.Appended.Should().ContainSingle();
    }

    // The single create the desktop editor makes. Its view model only shows this result.
    [Fact]
    public async Task OperatorCreate_IsStagedAndNeverReportedAsCreated_UnderTheInstitutionalProfile()
    {
        var harness = new Harness();
        var gate = Gate(harness);
        var proposal = new SecurityMasterCreationProposal(Author, "Created via WPF UI");

        var staged = await gate.BeginRun().SubmitAsync(harness.Canonical.Service, Request("DESK"), proposal, default);
        var again = await gate.BeginRun().SubmitAsync(harness.Canonical.Service, Request("DESK"), proposal, default);

        staged.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftStaged);
        staged.Created.Should().BeNull();
        staged.Message.Should().Contain("does not exist until a second person approves");
        again.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftPending);
        again.RevisionId.Should().Be(staged.RevisionId);
        harness.Canonical.Appended.Should().BeEmpty();

        var standard = new Harness(profile: SecurityMasterGovernanceProfile.Standard);
        var created = await Gate(standard).BeginRun().SubmitAsync(standard.Canonical.Service, Request("DESK"), proposal, default);
        created.Outcome.Should().Be(SecurityMasterCreationOutcome.Created);
        created.Created!.Version.Should().Be(1);
    }

    [Fact]
    public async Task ARerunFindsItsDraft_BehindMoreThanOnePageOfOlderDrafts()
    {
        var harness = new Harness();
        await SeedOlderDraftsAsync(harness);
        var proposal = new SecurityMasterCreationProposal(Author, "synthetic load");
        var staged = await Gate(harness).BeginRun().StageAsync(Request("LATE"), proposal, default);
        var rerun = await Gate(harness).BeginRun().StageAsync(Request("LATE"), proposal, default);

        staged.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftStaged);
        rerun.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftPending);
        rerun.RevisionId.Should().Be(staged.RevisionId);
    }

    [Fact]
    public async Task AnOpenDraftWithOtherTerms_IsNamed_AndOneWithAnotherFigi_IsAConflict()
    {
        var harness = new Harness();
        var run = Gate(harness).BeginRun();
        var proposal = new SecurityMasterCreationProposal(Author, "synthetic load");
        var figi = new SecurityIdentifierDto(SecurityIdentifierKind.Figi, "BBG000B9XRY4", false, DateTimeOffset.UtcNow);
        var original = Request("SHARE");
        original = original with { Identifiers = [.. original.Identifiers, figi] };
        var staged = await run.StageAsync(original, proposal, default);

        var renamed = await run.StageAsync(Request("SHARE") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { displayName = "Corrected name", currency = "USD" })
        }, proposal, default);
        var reused = Request("SHARE");
        var conflict = await run.StageAsync(
            reused with { Identifiers = [.. reused.Identifiers, figi with { Value = "BBG000BPH459" }] }, proposal, default);

        renamed.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftPending);
        renamed.ChangedFields.Should().Equal("commonTerms.displayName");
        renamed.Message.Should().Contain("different terms");
        conflict.Outcome.Should().Be(SecurityMasterCreationOutcome.Refused);
        conflict.Message.Should().Contain("ticker reuse").And.Contain(staged.RevisionId!.Value.ToString("D"));
        (await OpenDraftsAsync(harness)).Should().ContainSingle();
    }

    [Fact]
    public async Task AShareQuotedInPence_IsStagedAndCreatedAsGbx_AndARepeatedRowDoesNotDiffer()
    {
        var harness = new Harness();
        var proposal = new SecurityMasterCreationProposal(Author, "London listing");

        var staged = await Gate(harness).BeginRun().StageAsync(Listing("VOD", "GBp"), proposal, default);
        var rerun = await Gate(harness).BeginRun().StageAsync(Listing("VOD", "GBp"), proposal, default);
        var cents = await Gate(harness).BeginRun().StageAsync(Listing("NPN", "ZAc"), proposal, default);

        staged.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftStaged, staged.Message);
        var draft = (await harness.Revisions.GetAsync(staged.RevisionId!.Value))!;
        SecurityMasterSecurityCreation.Parse(draft.RevisionId, draft.FieldValue).Security.CommonTerms.GetProperty("currency").GetString()
            .Should().Be("GBX", "the reviewer sees what publish stores");
        rerun.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftPending);
        rerun.ChangedFields.Should().BeEmpty();
        cents.Outcome.Should().Be(SecurityMasterCreationOutcome.Refused);
        cents.Message.Should().Contain("'ZAc' names a minor unit");

        await harness.SubmitAsync(draft.RevisionId, Author, "ops.reviewer", draft.SecurityId);
        await harness.ApproveAsync(draft.RevisionId, "ops.reviewer", draft.SecurityId);
        await harness.PublishAsync(draft.RevisionId, draft.SecurityId);

        harness.Canonical.Upserted.Should().ContainSingle().Which.Currency.Should().Be("GBX");
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), harness.Store, new SecurityMasterCreateValidator(harness.Canonical.Service));
        var plan = await planner.ClassifyRequestAsync(Listing("VOD", "GBp"), DateTimeOffset.UtcNow);
        plan.MatchedSecurityId.Should().Be(draft.SecurityId);
        plan.ChangedFields.Should().NotContain("commonTerms.currency");
    }

    // A draft staged before pence was read holds the row as it was written.
    [Fact]
    public async Task AnOlderDraftThatStillSaysPence_IsReadAsGbx()
    {
        var harness = new Harness();
        var older = Listing("VOD", "GBp");
        var draft = await harness.Revisions.CreateDraftAsync(older.SecurityId, Author, SecurityMasterSecurityCreation.FieldPath,
            older.EffectiveFrom, "older load", null,
            new SecurityMasterRevisionFieldValue(SecurityMasterSecurityCreation.Serialize(new(older, null, "older load", Author))));

        var rerun = await Gate(harness).BeginRun().StageAsync(Listing("VOD", "GBX"), new(Author, "London listing"), default);

        rerun.RevisionId.Should().Be(draft.RevisionId);
        rerun.ChangedFields.Should().BeEmpty();
    }

    private static CreateSecurityRequest Listing(string ticker, string currency)
        => Request(ticker) with { CommonTerms = JsonSerializer.SerializeToElement(new { displayName = $"{ticker} ordinary shares", currency }) };

    // Feed and file rows get a new security id on every run, so the reviewer's decision is found by identifier.
    [Fact]
    public async Task ARejectedDraft_IsNotStagedAgain_UnlessTheRowChanged_OrAPersonAsks()
    {
        var harness = new Harness();
        var load = new SecurityMasterCreationProposal(Author, "synthetic load");
        var staged = await Gate(harness).BeginRun().StageAsync(Request("NOPE"), load, default);
        await RejectAsync(harness, staged.RevisionId!.Value);

        var rerun = await Gate(harness).BeginRun().StageAsync(Request("NOPE"), load, default);

        rerun.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftRejected);
        rerun.RevisionId.Should().Be(staged.RevisionId);
        rerun.Message.Should().Contain("rejected").And.Contain(staged.RevisionId.Value.ToString("D"));
        (await OpenDraftsAsync(harness)).Should().BeEmpty();

        var asked = await Gate(harness).BeginRun().StageAsync(Request("NOPE"), load with { ProposeAgainAfterRejection = true }, default);
        asked.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftStaged, "a person may propose it again");
        await RejectAsync(harness, asked.RevisionId!.Value);

        var changed = await Gate(harness).BeginRun().StageAsync(Request("NOPE") with
        {
            CommonTerms = JsonSerializer.SerializeToElement(new { displayName = "Corrected name", currency = "USD" })
        }, load, default);
        changed.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftStaged, "a changed row is a new proposal");
    }

    // A CIK, an LEI and the primary flag do not say which security a row is, but a corrected one is a changed row.
    [Theory]
    [InlineData("cik")]
    [InlineData("lei")]
    [InlineData("primary")]
    [InlineData("retired")]
    public async Task ARejectedDraft_IsStagedAgain_WhenOnlyAnIdentifierWasCorrected(string correction)
    {
        var harness = new Harness();
        var load = new SecurityMasterCreationProposal(Author, "synthetic load");
        var staged = await Gate(harness).BeginRun().StageAsync(Row("0000000001", "254900OPPU84GM83MG36", figiIsPrimary: false, null), load, default);
        await RejectAsync(harness, staged.RevisionId!.Value);

        (await Gate(harness).BeginRun().StageAsync(Row("0000000001", "254900OPPU84GM83MG36", figiIsPrimary: false, null), load, default))
            .Outcome.Should().Be(SecurityMasterCreationOutcome.DraftRejected, "nothing changed");

        var corrected = await Gate(harness).BeginRun().StageAsync(
            Row(correction == "cik" ? "0000000002" : "0000000001",
                correction == "lei" ? "5493001KJTIIGC8Y1R12" : "254900OPPU84GM83MG36",
                correction == "primary",
                correction == "retired" ? new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero) : null), load, default);

        corrected.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftStaged, corrected.Message);

        static CreateSecurityRequest Row(string cik, string lei, bool figiIsPrimary, DateTimeOffset? tickerEnds)
        {
            var row = Request("FIXD");
            var since = row.EffectiveFrom.AddDays(-1);
            return row with
            {
                Identifiers =
                [
                    .. row.Identifiers.Select(identifier => identifier with { IsPrimary = !figiIsPrimary, ValidTo = tickerEnds }),
                    new(SecurityIdentifierKind.Figi, "BBG000B9XRY4", figiIsPrimary, since),
                    new(SecurityIdentifierKind.Cik, cik, false, since),
                    new(SecurityIdentifierKind.Lei, lei, false, since)
                ]
            };
        }
    }

    [Fact]
    public async Task FileImport_CountsARejectedRowApart_AndDoesNotFail()
    {
        var harness = new Harness();
        const string file = "Ticker,Name,AssetClass,Currency\nSYNA,Synthetic Alpha,Equity,USD\n";
        var first = await Importer(harness, Gate(harness)).ImportAsync(file, ".csv", Author);
        await RejectAsync(harness, first.Rows[0].PendingRevisionId!.Value);

        var rerun = await Importer(harness, Gate(harness)).ImportAsync(file, ".csv", Author);

        rerun.Rows.Single().Outcome.Should().Be(SecurityMasterImportOutcome.DraftRejected);
        (rerun.DraftsStaged, rerun.DraftsRejected, rerun.Skipped, rerun.Failed).Should().Be((0, 1, 1, 0));
        rerun.Errors.Should().BeEmpty();
        (await OpenDraftsAsync(harness)).Should().BeEmpty();
    }

    // POST import/plan?stageDrafts=true stages through the same run, so it sees every open draft.
    [Fact]
    public async Task PlanThatStagesDrafts_FindsItsDraft_BehindMoreThanOnePageOfOlderDrafts()
    {
        var harness = new Harness();
        await SeedOlderDraftsAsync(harness);
        const string file = "Ticker,Name,AssetClass,Currency\nLATE,Late listing,Equity,USD\nSYNR,Rejected listing,Equity,USD\n";
        var planner = new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), harness.Store, new SecurityMasterCreateValidator(harness.Canonical.Service));
        var proposal = new SecurityMasterCreationProposal(Author, "Import of csv file");

        var first = await planner.PlanAsync(file, "csv", Author, Gate(harness).BeginRun(), proposal);
        await RejectAsync(harness, first.Rows[1].PendingRevisionId!.Value);
        var second = await planner.PlanAsync(file, "csv", Author, Gate(harness).BeginRun(), proposal);

        first.Rows.Should().OnlyContain(row => row.Disposition == SecurityMasterImportRowDisposition.Create && row.PendingRevisionId != null && row.Message == null);
        second.Rows[0].Disposition.Should().Be(SecurityMasterImportRowDisposition.Create);
        second.Rows[0].PendingRevisionId.Should().Be(first.Rows[0].PendingRevisionId);
        second.Rows[0].Message.Should().Contain("already awaiting approval");
        second.Rows[1].Disposition.Should().Be(SecurityMasterImportRowDisposition.Refused);
        second.Rows[1].PendingRevisionId.Should().BeNull();
        second.Rows[1].Message.Should().Contain("rejected");
        (await OpenDraftsAsync(harness)).Should().HaveCount(1006);
    }

    private static Task RejectAsync(Harness harness, Guid revisionId)
        => harness.Revisions.TransitionAsync(revisionId, SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Rejected, "ops.reviewer");

    internal static async Task SeedOlderDraftsAsync(Harness harness)
    {
        for (var i = 0; i < 1005; i++)
        {
            var other = Request($"OLD{i}");
            await harness.Revisions.CreateDraftAsync(other.SecurityId, Author, SecurityMasterSecurityCreation.FieldPath,
                other.EffectiveFrom, "older load", null,
                new SecurityMasterRevisionFieldValue(SecurityMasterSecurityCreation.Serialize(new(other, null, "older load", Author))));
        }
    }

    [Fact]
    public async Task AnUnreadableDraftStore_StopsTheRow_AndIsReadAgainForTheNext()
    {
        var harness = new Harness();
        var revisions = Substitute.For<ISecurityMasterRevisionStore>();
        revisions.ListByStatesAsync(Arg.Any<IReadOnlyCollection<SecurityMasterRevisionStateDto>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IReadOnlyList<SecurityMasterRevisionRecord>>(new IOException("store down")),
                call => harness.Revisions.ListByStatesAsync(call.Arg<IReadOnlyCollection<SecurityMasterRevisionStateDto>>(), call.Arg<int>()));
        var proposal = new SecurityMasterCreationProposal(Author, "synthetic load");
        var existing = await Gate(harness).BeginRun().StageAsync(Request("DOWN"), proposal, default);
        var run = new SecurityMasterCreationGate(harness.Governance, Scopes(harness), revisions).BeginRun();

        await run.Invoking(r => r.StageAsync(Request("DOWN"), proposal, default)).Should().ThrowAsync<IOException>();
        var next = await run.StageAsync(Request("DOWN"), proposal, default);

        next.Outcome.Should().Be(SecurityMasterCreationOutcome.DraftPending, "a failed read is not an empty list of drafts");
        next.RevisionId.Should().Be(existing.RevisionId);
    }

    [Fact]
    public async Task FileImport_ReceiptNamesEachDraft_AndCountsItApartFromImported()
    {
        var harness = new Harness();
        var importer = Importer(harness, Gate(harness));
        const string file = "Ticker,Name,AssetClass,Currency\nSYNA,Synthetic Alpha,Equity,USD\nSYNA,Synthetic Alpha,Equity,USD\nSYNB,Synthetic Beta,Equity,USD\n";

        var result = await importer.ImportAsync(file, ".csv", Author);

        result.Rows.Select(row => row.Outcome).Should().Equal(
            SecurityMasterImportOutcome.DraftStaged, SecurityMasterImportOutcome.DuplicateRow, SecurityMasterImportOutcome.DraftStaged);
        result.Rows[0].StreamVersion.Should().BeNull("only a created row confirms a stream version");
        (result.Imported, result.DraftsStaged, result.Skipped, result.Failed).Should().Be((0, 2, 1, 0));
        var draft = (await harness.Revisions.GetAsync(result.Rows[0].PendingRevisionId!.Value))!;
        SecurityMasterSecurityCreation.Parse(draft.RevisionId, draft.FieldValue).EvidenceReference.Should().StartWith("import file sha256:");
        var completed = importer.GetSnapshot().LastCompleted!;
        (completed.Total, completed.Imported, completed.DraftsStaged).Should().Be((3, 0, 2));
    }

    internal static SecurityMasterImportService Importer(Harness harness, ISecurityMasterCreationGate? gate)
        => new(harness.Canonical.Service, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance,
            planner: new SecurityMasterImportPlanner(new SecurityMasterCsvParser(), harness.Store, new SecurityMasterCreateValidator(harness.Canonical.Service)),
            creationGate: gate);

    internal static SecurityMasterCreationGate Gate(Harness harness) => new(harness.Governance, Scopes(harness), harness.Revisions);

    internal static IServiceScopeFactory Scopes(Harness harness)
        => new ServiceCollection().AddScoped<ISecurityMasterWorkbenchCommandService>(_ => harness.Workbench)
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    internal static Task<IReadOnlyList<SecurityMasterRevisionRecord>> OpenDraftsAsync(Harness harness)
        => harness.Revisions.ListByStatesAsync([SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted,
            SecurityMasterRevisionStateDto.Approved], int.MaxValue);

    internal static CreateSecurityRequest Request(string ticker)
        => new(Guid.NewGuid(), "Equity",
            JsonSerializer.SerializeToElement(new { displayName = "Synthetic listing", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { classification = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, true, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow, "synthetic-feed", "feed-provider", ticker, "Synthetic reference load");
}
