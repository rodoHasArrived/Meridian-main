using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster.Workbench;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Security Master review Priority 3: the import dry run validates each row as the create itself would,
/// so a row the create would refuse is reported with its code before anything is written, and a row that
/// repeats an earlier row of the same file is skipped.
/// </summary>
public sealed class SecurityMasterImportPlannerValidationTests
{
    [Fact]
    public async Task TenRowFile_WithTwoDuplicatesAndOneBadRow_Plans7Create2Skip1Refuse_AndWritesNothing()
    {
        var (planner, store, upserted) = CreatePlanner();
        var rows = Enumerable.Range(0, 8).Select(i => Row($"NEW{i}")).ToList();
        rows.Insert(3, Row("NEW0"));                 // duplicate of row 0
        rows.Insert(7, Row("NEW1"));                 // duplicate of row 1
        rows[5] = Row("BADROW", primary: false);     // no primary identifier: the create refuses it
        rows.Should().HaveCount(10);

        var plan = await planner.PlanAsync(Json(rows), "json", "ops.importer");

        plan.ParseErrors.Should().BeEmpty();
        plan.Count(SecurityMasterImportRowDisposition.Create).Should().Be(7);
        plan.Count(SecurityMasterImportRowDisposition.Duplicate).Should().Be(2);
        plan.Count(SecurityMasterImportRowDisposition.Refused).Should().Be(1);
        var refused = plan.Rows.Single(row => row.Disposition == SecurityMasterImportRowDisposition.Refused);
        refused.RowIndex.Should().Be(5);
        refused.SourceRowNumber.Should().Be(6);
        plan.SourceRowKind.Should().Be("jsonItem");
        refused.Issues.Should().Contain(issue => issue.Code == "primary_identifier_invalid"
            && issue.Severity == SecurityValidationSeverityDto.Error);
        refused.Message.Should().Contain("primary_identifier_invalid");
        plan.Rows.Where(row => row.Disposition == SecurityMasterImportRowDisposition.Duplicate)
            .Select(row => row.RowIndex).Should().Equal(3, 7);
        upserted.Should().BeEmpty("a plan writes nothing");
        await store.DidNotReceiveWithAnyArgs().UpsertProjectionAsync(default!, default);
    }

    [Fact]
    public async Task StagingCsvWithMissingCurrencyAndDuplicate_RefersToPhysicalLinesAndStagesOnlyTheEligibleRequest()
    {
        var (planner, _, upserted) = CreatePlanner();
        const string csv = "Ticker,Name,AssetClass,Currency\n\nMISS,Missing currency,Equity,  \n"
            + "JP1,Listed equity,Equity,JPY\n\nJP1,Listed equity,Equity,JPY";
        var stagedCurrencies = new List<string?>();

        var plan = await planner.PlanAsync(csv, ".CSV", "ops.importer", (request, _) =>
        {
            stagedCurrencies.Add(request.CommonTerms.GetProperty("currency").GetString());
            return Task.FromResult(Guid.NewGuid());
        });

        plan.SourceRowKind.Should().Be("csvLine");
        plan.ParseRefusals.Should().Equal(new SecurityMasterImportParseRefusal(3, "Row 3: Missing required field 'Currency'"));
        plan.ParseErrors.Should().Equal("Row 3: Missing required field 'Currency'");
        plan.Rows.Select(row => row.RowIndex).Should().Equal(0, 1);
        plan.Rows.Select(row => row.SourceRowNumber).Should().Equal(4, 6);
        plan.Rows[0].PendingRevisionId.Should().NotBeNull();
        plan.Rows[1].Disposition.Should().Be(SecurityMasterImportRowDisposition.Duplicate);
        plan.Rows[1].Message.Should().Contain("CSV line 4");
        stagedCurrencies.Should().Equal("JPY");
        upserted.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{", "json")]
    [InlineData("null", "json")]
    [InlineData(null, "csv")]
    [InlineData("[]", "xls")]
    public async Task UnreadableInputHasAFileDiagnosticAndNoRows(string? content, string extension)
    {
        var (planner, _, upserted) = CreatePlanner();

        var plan = await planner.PlanAsync(content!, extension, "ops.importer");

        plan.FileError.Should().NotBeNullOrWhiteSpace();
        plan.ParseErrors.Should().Equal(plan.FileError!);
        plan.Rows.Should().BeEmpty();
        plan.ParseRefusals.Should().BeEmpty();
        upserted.Should().BeEmpty();
    }

    [Fact]
    public async Task BareJsonArray_ReportsInvalidGuidAndKeepsBothValidSourceItems()
    {
        var (planner, _, _) = CreatePlanner();
        var invalid = Row("BAD");
        var input = Json([Row("FIRST"), invalid, Row("LAST")])
            .Replace(invalid.SecurityId.ToString("D"), "invalid-security-id", StringComparison.OrdinalIgnoreCase);
        var staged = new List<string>();
        var result = await planner.PlanAsync(input, ".json", "ops.importer", (request, _) =>
        {
            staged.Add(request.Identifiers.Single().Value);
            return Task.FromResult(Guid.NewGuid());
        });

        result.FileError.Should().BeNull();
        result.ParseRefusals.Should().ContainSingle().Which.SourceRowNumber.Should().Be(2);
        result.Rows.Select(row => row.SourceRowNumber).Should().Equal(1, 3);
        staged.Should().Equal("FIRST", "LAST");
    }

    [Fact]
    public async Task EmptyJsonArrayCompletesAndNullItemsRetainTheirSourceOrdinal()
    {
        var (planner, _, _) = CreatePlanner();

        var empty = await planner.PlanAsync("[]", "json", "ops.importer");
        empty.Rows.Should().BeEmpty();
        empty.ParseErrors.Should().BeEmpty();
        empty.FileError.Should().BeNull();

        var mixed = await planner.PlanAsync("[null," + Json([Row("VALID")])[1..], "json", "ops.importer");
        mixed.ParseRefusals.Should().ContainSingle().Which.SourceRowNumber.Should().Be(1);
        mixed.Rows.Should().ContainSingle().Which.SourceRowNumber.Should().Be(2);
        mixed.Rows[0].RowIndex.Should().Be(0);
    }

    [Fact]
    public async Task StagingDrafts_GivesEachCreateRowItsPendingRevision_AndAStagingRefusalRefusesTheRow()
    {
        var (planner, _, _) = CreatePlanner();
        var staged = new List<string>();
        var revisionIds = new Dictionary<string, Guid>();

        var plan = await planner.PlanAsync(Json([Row("ONE"), Row("TWO"), Row("THREE")]), "json", "ops.importer",
            stageDraft: (request, _) =>
            {
                var ticker = request.Identifiers[0].Value;
                if (ticker == "THREE")
                {
                    throw new ArgumentException("Security creation refused: a draft is already staged.");
                }

                staged.Add(ticker);
                revisionIds[ticker] = Guid.NewGuid();
                return Task.FromResult(revisionIds[ticker]);
            });

        staged.Should().Equal("ONE", "TWO");
        plan.Rows[0].PendingRevisionId.Should().Be(revisionIds["ONE"]);
        plan.Rows[1].PendingRevisionId.Should().Be(revisionIds["TWO"]);
        plan.Rows[2].Disposition.Should().Be(SecurityMasterImportRowDisposition.Refused);
        plan.Rows[2].Message.Should().Contain("already staged");
        plan.Rows[2].PendingRevisionId.Should().BeNull();
    }

    [Fact]
    public async Task RefusedFirstRow_AllowsCorrectedRowToStageOnce()
    {
        var (planner, _, _) = CreatePlanner();
        var plan = await planner.PlanAsync(Json([Row("ABC", primary: false), Row("ABC"), Row("ABC")]),
            "json", "ops.importer", stageDraft: (_, _) => Task.FromResult(Guid.Parse("00000000-0000-0000-0000-000000000007")));

        plan.Rows.Select(r => r.Disposition).Should().Equal(SecurityMasterImportRowDisposition.Refused,
            SecurityMasterImportRowDisposition.Create, SecurityMasterImportRowDisposition.Duplicate);
        plan.Rows[2].SourceRowNumber.Should().Be(3);
        plan.Rows[2].Message.Should().Contain("JSON item 2");
        plan.Rows.Where(r => r.PendingRevisionId.HasValue).Should().ContainSingle().Which.RowIndex.Should().Be(1);
    }

    [Fact]
    public async Task AmbiguousFirstRow_AllowsCorrectedRowToStageOnce()
    {
        var (planner, store, _) = CreatePlanner();
        var corrected = Row("ABC");
        var conflicting = corrected with
        {
            Identifiers =
            [
                .. corrected.Identifiers,
                new(SecurityIdentifierKind.Isin, "US0378331005", false, DateTimeOffset.UtcNow)
            ]
        };
        store.FindIdentityClaimsAsync(SecurityIdentifierKind.Isin, "US0378331005", null, Arg.Any<DateTimeOffset>(),
                true, Arg.Any<CancellationToken>())
            .Returns([new SecurityIdentityClaim(Guid.NewGuid(), false), new SecurityIdentityClaim(Guid.NewGuid(), false)]);
        var revision = Guid.NewGuid();

        var plan = await planner.PlanAsync(Json([conflicting, corrected, corrected]), "json", "ops.importer",
            stageDraft: (_, _) => Task.FromResult(revision));

        plan.Rows.Select(row => row.Disposition).Should().Equal(SecurityMasterImportRowDisposition.Ambiguous,
            SecurityMasterImportRowDisposition.Create, SecurityMasterImportRowDisposition.Duplicate);
        plan.Rows.Select(row => row.PendingRevisionId).Should().Equal(null, revision, null);
    }

    [Fact]
    public async Task ClaimWithUnreadableProjection_CannotStageACreation()
    {
        var (planner, store, upserted) = CreatePlanner();
        var claimant = Guid.Parse("00000000-0000-0000-0000-000000000003");
        store.FindIdentityClaimsAsync(SecurityIdentifierKind.Ticker, "ABC", null, Arg.Any<DateTimeOffset>(),
                true, Arg.Any<CancellationToken>())
            .Returns([new SecurityIdentityClaim(claimant, false)]);

        var plan = await planner.PlanAsync(Json([Row("ABC")]), "json", "ops.importer",
            stageDraft: (_, _) => throw new InvalidOperationException("A claimed identity must never stage a creation."));

        var row = plan.Rows.Single();
        row.Disposition.Should().Be(SecurityMasterImportRowDisposition.Refused);
        row.CandidateSecurityIds.Should().Equal(claimant);
        row.PendingRevisionId.Should().BeNull();
        upserted.Should().BeEmpty();
    }

    [Fact]
    public void RefusalMessages_SplitIntoCodedErrorIssues()
    {
        var issues = SecurityMasterCreateValidator.RefusalIssues(
            "[primary_identifier_invalid] Exactly one primary.; [duplicate_identifier_active] Duplicate ticker.");
        issues.Select(issue => issue.Code).Should().Equal("primary_identifier_invalid", "duplicate_identifier_active");
        issues.Should().OnlyContain(issue => issue.Severity == SecurityValidationSeverityDto.Error);
        issues[0].Message.Should().Be("Exactly one primary.");

        SecurityMasterCreateValidator.RefusalIssues("Asset pack admission refused 'X'.")
            .Should().ContainSingle().Which.Code.Should().Be(SecurityMasterCreateValidator.UncodedRefusal);
    }

    private static (SecurityMasterImportPlanner Planner, ISecurityMasterStore Store, List<SecurityProjectionRecord> Upserted) CreatePlanner()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.FindIdentityClaimsAsync(
                Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityIdentityClaim>());
        var canonical = new CanonicalAmendHarness(store);
        var planner = new SecurityMasterImportPlanner(
            new SecurityMasterCsvParser(), store, new SecurityMasterCreateValidator(canonical.Service));
        return (planner, store, canonical.Upserted);
    }

    private static CreateSecurityRequest Row(string ticker, bool primary = true)
        => new(
            Guid.NewGuid(),
            "Equity",
            JsonSerializer.SerializeToElement(new { displayName = $"{ticker} Common", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { shareClass = "Common" }),
            [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, ticker, primary, DateTimeOffset.UtcNow)],
            DateTimeOffset.UtcNow,
            "vendor-file",
            "ops.importer",
            null,
            "bulk import");

    private static string Json(List<CreateSecurityRequest> rows)
        => JsonSerializer.Serialize(rows, SecurityMasterJsonContext.Default.ListCreateSecurityRequest);
}
