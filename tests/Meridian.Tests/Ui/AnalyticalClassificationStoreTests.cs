using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// A portfolio manager keeps "Core / Satellite / Hedge" sleeves and a research-theme grouping over
/// the same holdings. Guards against: a sleeve edit silently overwriting a colleague's concurrent
/// edit, one user's personal grouping leaking to or being changed by another user, a personal
/// grouping posing as an authoritative classification, and a newer or older stored format being
/// silently rewritten or stripped on load.
/// </summary>
public sealed class AnalyticalClassificationStoreTests : IDisposable
{
    private const string Pm = "pm@example.test";
    private const string Analyst = "analyst@example.test";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-classifications-");

    public void Dispose() => _root.Delete(recursive: true);

    private AnalyticalClassificationStore NewStore() =>
        new(_root.FullName, () => new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero));

    private string StorePath => Path.Combine(_root.FullName, "portfolio-classifications", "classifications.json");

    private static CreateAnalyticalClassificationRequest Sleeves(string scope = AnalyticalClassificationScopes.Personal) => new(
        "Portfolio sleeves",
        "Core holdings versus tactical satellites",
        scope,
        ["Core", "Satellite", "Hedge"],
        [new("aapl", "core"), new(" MSFT ", "Core"), new("NVDA", "Satellite"), new("SPY", "Hedge")]);

    [Fact]
    public async Task SavedSleeves_SurviveARestart_WithEverySettingCanonicalized()
    {
        var created = await NewStore().CreateAsync(Sleeves(), Pm, canEditShared: false);

        // A new store instance over the same data root stands in for a host restart.
        var restored = await NewStore().GetAsync(created.SchemeId, Pm, canEditShared: false);

        restored.SchemeId.Should().Be("portfolio-sleeves");
        restored.Scope.Should().Be(AnalyticalClassificationScopes.Personal);
        restored.Owner.Should().Be(Pm);
        restored.CanEdit.Should().BeTrue();
        restored.Current.Revision.Should().Be(1);
        restored.Current.Description.Should().Be("Core holdings versus tactical satellites");
        restored.Current.Buckets.Should().Equal("Core", "Satellite", "Hedge");
        restored.Current.Assignments.Should().Equal(
            new AnalyticalClassificationAssignmentDto("AAPL", "Core"),
            new AnalyticalClassificationAssignmentDto("MSFT", "Core"),
            new AnalyticalClassificationAssignmentDto("NVDA", "Satellite"),
            new AnalyticalClassificationAssignmentDto("SPY", "Hedge"));
        restored.CompatibilityNotes.Should().BeEmpty();
    }

    [Fact]
    public async Task PersonalClassifications_StayWithTheirOwner()
    {
        var store = NewStore();
        var pmSleeves = await store.CreateAsync(Sleeves(), Pm, canEditShared: false);
        // The analyst may use the same name for their own grouping without clashing.
        await store.CreateAsync(Sleeves() with { Buckets = ["Core", "Other"], Assignments = [new("AAPL", "Other")] }, Analyst, canEditShared: false);

        var pmCatalog = await store.GetCatalogAsync(Pm, canEditShared: false);
        var analystCatalog = await store.GetCatalogAsync(Analyst, canEditShared: false);
        var analystReadsPm = () => store.GetAsync(pmSleeves.SchemeId, Analyst, canEditShared: false);
        var analystEditsPm = () => store.UpdateAsync(pmSleeves.SchemeId,
            new UpdateAnalyticalClassificationRequest(1, "Portfolio sleeves", null, ["Core"], []), Analyst, canEditShared: true);

        pmCatalog.Schemes.Should().ContainSingle().Which.Current.Buckets.Should().Equal("Core", "Satellite", "Hedge");
        analystCatalog.Schemes.Should().ContainSingle().Which.Current.Buckets.Should().Equal("Core", "Other");
        (await analystReadsPm.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("unknown_classification");
        (await analystEditsPm.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("unknown_classification",
            "config authority does not reach another user's personal grouping");
    }

    [Fact]
    public async Task SharedClassifications_NeedConfigAuthorityToCreateOrChange()
    {
        var store = NewStore();
        var refused = () => store.CreateAsync(Sleeves(AnalyticalClassificationScopes.Shared), Pm, canEditShared: false);
        (await refused.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("not_permitted");

        var shared = await store.CreateAsync(Sleeves(AnalyticalClassificationScopes.Shared), "controller@example.test", canEditShared: true);
        var readerView = await store.GetAsync(shared.SchemeId, Analyst, canEditShared: false);
        var readerEdit = () => store.UpdateAsync(shared.SchemeId,
            new UpdateAnalyticalClassificationRequest(1, "Portfolio sleeves", null, ["Core"], []), Analyst, canEditShared: false);

        readerView.CanEdit.Should().BeFalse();
        (await readerEdit.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("not_permitted");
    }

    [Fact]
    public async Task ConcurrentEdits_TheSecondSaveGetsAnExplicitRevisionConflict()
    {
        var store = NewStore();
        var created = await store.CreateAsync(Sleeves(), Pm, canEditShared: false);
        var first = new UpdateAnalyticalClassificationRequest(1, "Portfolio sleeves", null, ["Core", "Satellite"], [new("NVDA", "Core")]);
        var second = new UpdateAnalyticalClassificationRequest(1, "Portfolio sleeves", null, ["Core", "Hedge"], [new("SPY", "Hedge")]);

        var saved = await store.UpdateAsync(created.SchemeId, first, Pm, canEditShared: false);
        var lost = () => store.UpdateAsync(created.SchemeId, second, Pm, canEditShared: false);

        saved.Current.Revision.Should().Be(2);
        var conflict = (await lost.Should().ThrowAsync<AnalyticalClassificationException>()).Which;
        conflict.Code.Should().Be("stale_revision");
        conflict.Message.Should().Contain("revision 2");
        (await store.GetAsync(created.SchemeId, Pm, false)).Current.Assignments
            .Should().Equal([new AnalyticalClassificationAssignmentDto("NVDA", "Core")], "the first save is not overwritten");
    }

    [Fact]
    public async Task RestoringAnEarlierRevision_AddsARevisionAndKeepsHistoryIntact()
    {
        var store = NewStore();
        var created = await store.CreateAsync(Sleeves(), Pm, canEditShared: false);
        await store.UpdateAsync(created.SchemeId,
            new UpdateAnalyticalClassificationRequest(1, "Portfolio sleeves", null, ["Core"], [new("AAPL", "Core")]), Pm, false);

        var restored = await store.RestoreAsync(created.SchemeId, new RestoreAnalyticalClassificationRequest(2, 1), Pm, false);

        restored.Current.Revision.Should().Be(3);
        restored.Current.Change.Should().Be("Restored");
        restored.Current.RestoredFromRevision.Should().Be(1);
        restored.Current.Buckets.Should().Equal("Core", "Satellite", "Hedge");
        restored.History.Select(static revision => revision.Revision).Should().Equal(3, 2, 1);
        restored.History[1].Buckets.Should().Equal(["Core"], "revision 2 is retained as it was saved");
        var audit = await store.GetAuditAsync();
        audit.Select(static entry => entry.Action).Should().Equal("Restored", "Revised", "Created");
    }

    [Fact]
    public async Task ArchivedClassifications_LeaveTheCatalogButKeepTheirFile()
    {
        var store = NewStore();
        var created = await store.CreateAsync(Sleeves(), Pm, canEditShared: false);

        await store.ArchiveAsync(created.SchemeId, new ArchiveAnalyticalClassificationRequest(1), Pm, false);

        (await store.GetCatalogAsync(Pm, false)).Schemes.Should().BeEmpty();
        (await File.ReadAllTextAsync(StorePath)).Should().Contain("\"archived\": true");
    }

    [Theory]
    [InlineData("Asset class")]
    [InlineData("asset-class")]
    [InlineData("Collateral eligibility")]
    [InlineData("Issuer")]
    public void NamesThatReadAsAuthoritativeClassifications_AreRefused(string name)
    {
        var act = () => AnalyticalClassificationStore.Validate(name, null, ["Equity"], []);

        act.Should().Throw<AnalyticalClassificationException>()
            .Which.Problems.Should().ContainSingle().Which.Should().Contain("authoritative Meridian classification");
    }

    [Fact]
    public void Validation_ReportsEveryProblemAtOnce()
    {
        var act = () => AnalyticalClassificationStore.Validate(
            " ",
            null,
            ["Core", "core", "Unclassified"],
            [new("AAPL", "Core"), new("AAPL", "Satellite"), new("BRK B", "Core"), new("MSFT", "Growth")]);

        var problems = act.Should().Throw<AnalyticalClassificationException>().Which.Problems;
        problems.Should().Contain("Name the classification.");
        problems.Should().Contain(problem => problem.Contains("listed more than once"));
        problems.Should().Contain(problem => problem.Contains("where unassigned symbols go"));
        problems.Should().Contain(problem => problem.Contains("AAPL is assigned to \"Satellite\""));
        problems.Should().Contain(problem => problem.Contains("\"BRK B\" is not a symbol"));
        problems.Should().Contain(problem => problem.Contains("MSFT is assigned to \"Growth\""));
    }

    [Fact]
    public async Task AFieldFromAnotherFormat_IsReportedAndKeptOnTheNextSave()
    {
        var store = NewStore();
        var created = await store.CreateAsync(Sleeves(), Pm, canEditShared: false);
        var document = JsonNode.Parse(await File.ReadAllTextAsync(StorePath))!;
        document["schemes"]![0]!["weightOverrides"] = new JsonObject { ["AAPL"] = 0.25m };
        await File.WriteAllTextAsync(StorePath, document.ToJsonString());

        var loaded = await NewStore().GetAsync(created.SchemeId, Pm, false);
        await NewStore().UpdateAsync(created.SchemeId,
            new UpdateAnalyticalClassificationRequest(1, "Portfolio sleeves", null, ["Core"], [new("AAPL", "Core")]), Pm, false);

        loaded.CompatibilityNotes.Should().ContainSingle()
            .Which.Should().Be("Stored field \"weightOverrides\" is not used by this version of Meridian. It is kept unchanged and has no effect.");
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(StorePath))!;
        saved["schemes"]![0]!["weightOverrides"]!["AAPL"]!.GetValue<decimal>().Should().Be(0.25m,
            "an unrecognized field is never silently discarded");
    }

    [Fact]
    public async Task AFileFromANewerSchema_IsRefusedAndLeftUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        const string newer = """{"schemaVersion":2,"schemes":[],"audit":[]}""";
        await File.WriteAllTextAsync(StorePath, newer);
        var store = NewStore();

        var read = () => store.GetCatalogAsync(Pm, false);
        var write = () => store.CreateAsync(Sleeves(), Pm, false);

        (await read.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("unsupported_schema");
        (await write.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("unsupported_schema");
        (await File.ReadAllTextAsync(StorePath)).Should().Be(newer);
    }

    [Fact]
    public async Task SavingIdenticalContent_IsRefusedAsNoChange()
    {
        var store = NewStore();
        var created = await store.CreateAsync(Sleeves(), Pm, canEditShared: false);
        var current = created.Current;

        var act = () => store.UpdateAsync(created.SchemeId,
            new UpdateAnalyticalClassificationRequest(1, current.Name, current.Description, current.Buckets,
                current.Assignments.Select(static a => new AnalyticalClassificationAssignmentDto(a.Symbol.ToLowerInvariant(), a.Bucket)).ToArray()),
            Pm, false);

        (await act.Should().ThrowAsync<AnalyticalClassificationException>()).Which.Code.Should().Be("no_change");
        JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(StorePath))
            .GetProperty("audit").GetArrayLength().Should().Be(1);
    }
}
