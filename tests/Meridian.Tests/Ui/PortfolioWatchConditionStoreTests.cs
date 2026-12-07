using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Saved portfolio watch conditions: validation of units and actions, owner-only personal conditions,
/// revision conflicts, restore, schema compatibility and retained evaluations, all through the real store
/// and evaluator over a temporary data root.
/// </summary>
public sealed class PortfolioWatchConditionStoreTests : IDisposable
{
    private const string Alice = "alice@example.test";
    private const string Bob = "bob@example.test";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("meridian-watch-store-");
    private DateTimeOffset _now = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => _root.Delete(recursive: true);

    private PortfolioWatchConditionStore NewStore() => new(_root.FullName, () => _now);

    private string StorePath => Path.Combine(_root.FullName, "portfolio-watch", "conditions.json");

    private static PortfolioWatchConditionDefinitionDto Concentration(decimal percent, string? symbol = "AAPL", string name = "Apple concentration") =>
        new(name, PortfolioWatchMetrics.SymbolShareOfGross, PortfolioWatchComparators.Above, percent, symbol);

    /// <summary>AAPL 60,000 long, MSFT 40,000 long: gross 100,000, AAPL is 60% of it, 1,500 unrealised loss.</summary>
    private PortfolioWatchSnapshot Snapshot(decimal aaplGross = 60_000m) => new(
        GrossExposure: aaplGross + 40_000m,
        NetExposure: aaplGross + 40_000m,
        SymbolGross: [("AAPL", aaplGross), ("MSFT", 40_000m)],
        UnrealisedPnl: -1_500m,
        PositionCount: 2,
        AsOf: _now);

    [Fact]
    public async Task SavedCondition_SurvivesARestart_AndEveryFieldIsRestored()
    {
        var definition = new PortfolioWatchConditionDefinitionDto(
            "Apple concentration", "Symbol-Share-Of-Gross", "ABOVE", 25m, " aapl ", null, "  Raise at IC if breached  ");
        var created = await NewStore().CreateAsync(
            new CreatePortfolioWatchConditionRequest("personal", definition, "Single-name concentration review"), Alice, canEditShared: false);

        var reloaded = (await NewStore().GetCatalogAsync(Alice)).Conditions.Should().ContainSingle().Subject;

        reloaded.ConditionId.Should().Be(created.ConditionId).And.Be("apple-concentration");
        reloaded.Visibility.Should().Be(PortfolioWatchVisibility.Personal);
        reloaded.Owner.Should().Be(Alice);
        reloaded.Current.Revision.Should().Be(1);
        reloaded.Current.Definition.Should().Be(new PortfolioWatchConditionDefinitionDto(
            "Apple concentration", PortfolioWatchMetrics.SymbolShareOfGross, PortfolioWatchComparators.Above, 25m, "AAPL",
            PortfolioWatchActions.FlagForInvestigation, "Raise at IC if breached"));
        reloaded.Current.Reason.Should().Be("Single-name concentration review");
        reloaded.CompatibilityNotes.Should().BeEmpty();
    }

    [Fact]
    public async Task PersonalConditions_AreIndependentPerUser_AndHiddenFromOthers()
    {
        var store = NewStore();
        var alices = await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(25m), "Mine"), Alice, false);
        await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(40m), "Mine too"), Bob, false);

        var aliceCatalog = await store.GetCatalogAsync(Alice);
        var bobCatalog = await store.GetCatalogAsync(Bob);
        var bobEdit = () => store.ReviseAsync(alices.ConditionId,
            new RevisePortfolioWatchConditionRequest(1, Concentration(5m), "Not mine"), Bob, canEditShared: true);

        aliceCatalog.Conditions.Should().ContainSingle().Which.Current.Definition.Threshold.Should().Be(25m);
        bobCatalog.Conditions.Should().ContainSingle().Which.Current.Definition.Threshold.Should().Be(40m);
        (await bobEdit.Should().ThrowAsync<PortfolioWatchConditionException>())
            .Which.Code.Should().Be("unknown_condition", "another user's personal condition is not disclosed, even to config editors");
    }

    [Fact]
    public async Task SharedConditions_NeedConfigAuthorityToCreateOrChange_ButEveryoneCanRead()
    {
        var store = NewStore();
        var refused = () => store.CreateAsync(new CreatePortfolioWatchConditionRequest("shared", Concentration(25m), "Desk-wide"), Bob, false);
        (await refused.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("not_permitted");

        var shared = await store.CreateAsync(new CreatePortfolioWatchConditionRequest("shared", Concentration(25m), "Desk-wide"), Alice, true);
        var bobRevise = () => store.ReviseAsync(shared.ConditionId, new RevisePortfolioWatchConditionRequest(1, Concentration(30m), "Looser"), Bob, false);

        (await store.GetCatalogAsync(Bob)).Conditions.Should().ContainSingle().Which.Visibility.Should().Be(PortfolioWatchVisibility.Shared);
        (await bobRevise.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("not_permitted");
    }

    [Theory]
    [InlineData("block-orders")]
    [InlineData("reduce-position")]
    [InlineData("raise-risk-limit")]
    public async Task AConditionThatClaimsOrderOrLimitAuthority_IsRefused(string action)
    {
        var store = NewStore();
        var attempt = () => store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal",
            Concentration(25m) with { Action = action }, "Try to act"), Alice, canEditShared: true);

        (await attempt.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("action_not_permitted");
        File.Exists(StorePath).Should().BeFalse("a refused definition writes nothing");
    }

    [Theory]
    [InlineData(PortfolioWatchMetrics.SymbolShareOfGross, 125, "AAPL", "between 0 and 100")]
    [InlineData(PortfolioWatchMetrics.PositionCount, 2.5, null, "whole number")]
    [InlineData(PortfolioWatchMetrics.GrossExposure, -1, null, "cannot be negative")]
    [InlineData(PortfolioWatchMetrics.GrossExposure, 1000, "AAPL", "remove the symbol")]
    [InlineData("var-95", 10, null, "metric this host can measure")]
    public void InvalidUnitsAndCombinations_AreRefusedBeforeSaving(string metric, double threshold, string? symbol, string expected)
    {
        var attempt = () => PortfolioWatchConditionEvaluator.Normalize(
            new PortfolioWatchConditionDefinitionDto("Check", metric, PortfolioWatchComparators.Above, (decimal)threshold, symbol));

        var failure = attempt.Should().Throw<PortfolioWatchConditionException>().Which;
        failure.Code.Should().Be("invalid_definition");
        failure.Problems.Should().Contain(problem => problem.Contains(expected));
    }

    [Fact]
    public async Task ConcurrentEdits_ProduceAnExplicitRevisionConflict()
    {
        var store = NewStore();
        var created = await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(25m), "Start"), Alice, false);

        await store.ReviseAsync(created.ConditionId, new RevisePortfolioWatchConditionRequest(1, Concentration(30m), "First tab"), Alice, false);
        var secondTab = () => store.ReviseAsync(created.ConditionId,
            new RevisePortfolioWatchConditionRequest(1, Concentration(20m), "Second tab"), Alice, false);

        (await secondTab.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("stale_revision");
        (await store.GetCatalogAsync(Alice)).Conditions.Single().Current.Definition.Threshold.Should().Be(30m);
    }

    [Fact]
    public async Task Evaluation_ReachesTheExposure_FlagsABreach_AndReportsTheTransition()
    {
        var store = NewStore();
        await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(50m), "Concentration"), Alice, false);

        var first = (await store.EvaluateAsync(Alice, Snapshot(aaplGross: 40_000m))).Should().ContainSingle().Subject;
        _now = _now.AddHours(1);
        var second = (await store.EvaluateAsync(Alice, Snapshot(aaplGross: 60_000m))).Should().ContainSingle().Subject;

        first.State.Should().Be(PortfolioWatchStates.Clear);
        first.ObservedValue.Should().Be(50m, "40,000 of 80,000 gross is 50%, which is not above 50%");
        first.Changed.Should().BeFalse("there was nothing to compare with");
        second.State.Should().Be(PortfolioWatchStates.Flagged);
        second.ObservedValue.Should().Be(60m);
        second.PreviousState.Should().Be(PortfolioWatchStates.Clear);
        second.Changed.Should().BeTrue();
        second.Explanation.Should().Be("AAPL share of gross 60% is above the threshold 50%.");
        (await store.GetEvaluationHistoryAsync(first.ConditionId, Alice)).Should().HaveCount(2);
    }

    [Fact]
    public async Task ARevisedThreshold_ReachesTheNextEvaluation_AndEarlierEvaluationsKeepTheirRevision()
    {
        var store = NewStore();
        var created = await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(50m), "Start"), Alice, false);
        await store.EvaluateAsync(Alice, Snapshot());
        await store.ReviseAsync(created.ConditionId, new RevisePortfolioWatchConditionRequest(1, Concentration(70m), "Mandate allows 70%"), Alice, false);
        _now = _now.AddHours(1);

        var after = (await store.EvaluateAsync(Alice, Snapshot())).Single();
        var history = await store.GetEvaluationHistoryAsync(created.ConditionId, Alice);

        after.State.Should().Be(PortfolioWatchStates.Clear);
        after.Revision.Should().Be(2);
        after.Threshold.Should().Be(70m);
        history.Last().Should().Match<PortfolioWatchEvaluationDto>(evaluation =>
            evaluation.Revision == 1 && evaluation.Threshold == 50m && evaluation.State == PortfolioWatchStates.Flagged);
    }

    [Fact]
    public async Task EvaluationsAreRetainedPerEvaluator_SoSharedConditionsNeverCompareAcrossScopes()
    {
        var store = NewStore();
        await store.CreateAsync(new CreatePortfolioWatchConditionRequest("shared", Concentration(50m), "Desk"), Alice, true);

        await store.EvaluateAsync(Alice, Snapshot(aaplGross: 60_000m));
        _now = _now.AddMinutes(5);
        var bobs = (await store.EvaluateAsync(Bob, Snapshot(aaplGross: 10_000m))).Single();

        bobs.State.Should().Be(PortfolioWatchStates.Clear);
        bobs.PreviousState.Should().BeNull("Alice's evaluation measured Alice's accounts, not Bob's");
        (await store.GetCatalogAsync(Alice)).Conditions.Single().LastEvaluation!.State.Should().Be(PortfolioWatchStates.Flagged);
        (await store.GetCatalogAsync(Bob)).Conditions.Single().LastEvaluation!.State.Should().Be(PortfolioWatchStates.Clear);
    }

    [Fact]
    public async Task RestoringARevision_CopiesItForward_AndEvaluatesNothing()
    {
        var store = NewStore();
        var created = await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(25m), "Start"), Alice, false);
        await store.ReviseAsync(created.ConditionId, new RevisePortfolioWatchConditionRequest(1, Concentration(35m), "Looser"), Alice, false);

        var restored = await store.RestoreAsync(created.ConditionId, new RestorePortfolioWatchConditionRequest(2, 1, "Back to 25%"), Alice, false);

        restored.Current.Revision.Should().Be(3);
        restored.Current.RestoredFromRevision.Should().Be(1);
        restored.Current.Definition.Threshold.Should().Be(25m);
        restored.History.Select(static revision => revision.Revision).Should().Equal(3, 2, 1);
        restored.LastEvaluation.Should().BeNull("restoring a draft never runs it");
    }

    [Fact]
    public async Task ArchivedConditions_StopBeingEvaluated_ButKeepTheirHistory()
    {
        var store = NewStore();
        var created = await store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(25m), "Start"), Alice, false);
        await store.ArchiveAsync(created.ConditionId, new ArchivePortfolioWatchConditionRequest(1, "Position closed"), Alice, false);

        (await store.EvaluateAsync(Alice, Snapshot())).Should().BeEmpty();
        (await store.GetCatalogAsync(Alice)).Conditions.Should().BeEmpty();
        (await store.GetCatalogAsync(Alice, includeArchived: true)).Conditions.Should().ContainSingle().Which.IsArchived.Should().BeTrue();
    }

    [Fact]
    public async Task AFileFromANewerSchema_IsRefused_AndLeftUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        const string future = """{"schemaVersion":2,"conditions":[],"evaluations":[],"audit":[]}""";
        await File.WriteAllTextAsync(StorePath, future);
        var store = NewStore();

        var read = () => store.GetCatalogAsync(Alice);
        var write = () => store.CreateAsync(new CreatePortfolioWatchConditionRequest("personal", Concentration(25m), "Start"), Alice, false);

        (await read.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("unsupported_schema");
        (await write.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("unsupported_schema");
        (await File.ReadAllTextAsync(StorePath)).Should().Be(future);
    }

    [Fact]
    public async Task AnOlderConditionWithARetiredMetricAndField_IsKeptAndExplained_NotSilentlyDropped()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        await File.WriteAllTextAsync(StorePath, $$"""
            {
              "schemaVersion": 1,
              "conditions": [{
                "conditionId": "legacy-var", "visibility": "personal", "owner": "{{Alice}}", "isArchived": false,
                "revisions": [
                  { "revision": 1, "changedBy": "{{Alice}}", "changedAtUtc": "2026-01-02T00:00:00+00:00", "reason": "Old", "restoredFromRevision": null,
                    "definition": { "name": "Gross cap", "metric": "gross-exposure", "comparator": "above", "threshold": 500000, "symbol": null, "action": null, "note": null } },
                  { "revision": 2, "changedBy": "{{Alice}}", "changedAtUtc": "2026-02-02T00:00:00+00:00", "reason": "Older host", "restoredFromRevision": null,
                    "definition": { "name": "VaR watch", "metric": "var-95", "comparator": "above", "threshold": 10, "symbol": null, "action": null, "note": null, "lookbackDays": 250 } }
                ],
                "reviewCadence": "weekly"
              }],
              "evaluations": [],
              "audit": []
            }
            """);
        var store = NewStore();

        var condition = (await store.GetCatalogAsync(Alice)).Conditions.Should().ContainSingle().Subject;
        var evaluation = (await store.EvaluateAsync(Alice, Snapshot())).Single();
        var restored = await store.RestoreAsync("legacy-var", new RestorePortfolioWatchConditionRequest(2, 1, "Back to a metric this host measures"), Alice, false);
        var restoreRetired = () => store.RestoreAsync("legacy-var", new RestorePortfolioWatchConditionRequest(3, 2, "Try the retired one"), Alice, false);
        var saved = await File.ReadAllTextAsync(StorePath);

        condition.CompatibilityNotes.Should().Contain(note => note.Contains("reviewCadence"))
            .And.Contain(note => note.Contains("lookbackDays"))
            .And.Contain(note => note.Contains("'var-95' is not measured"));
        evaluation.State.Should().Be(PortfolioWatchStates.NotEvaluable);
        evaluation.ObservedValue.Should().BeNull();
        restored.Current.Definition.Metric.Should().Be(PortfolioWatchMetrics.GrossExposure);
        (await restoreRetired.Should().ThrowAsync<PortfolioWatchConditionException>()).Which.Code.Should().Be("incompatible_revision");
        saved.Should().Contain("reviewCadence").And.Contain("lookbackDays", "settings this host does not use are kept on save");
    }

    [Theory]
    [InlineData(PortfolioWatchMetrics.GrossExposure, PortfolioWatchComparators.Above, 90_000, null, PortfolioWatchStates.Flagged, 100_000)]
    [InlineData(PortfolioWatchMetrics.NetExposure, PortfolioWatchComparators.Below, 0, null, PortfolioWatchStates.Clear, 100_000)]
    [InlineData(PortfolioWatchMetrics.UnrealisedLoss, PortfolioWatchComparators.Above, 1_000, null, PortfolioWatchStates.Flagged, 1_500)]
    [InlineData(PortfolioWatchMetrics.PositionCount, PortfolioWatchComparators.Below, 3, null, PortfolioWatchStates.Flagged, 2)]
    [InlineData(PortfolioWatchMetrics.SymbolShareOfGross, PortfolioWatchComparators.Above, 55, null, PortfolioWatchStates.Flagged, 60)]
    [InlineData(PortfolioWatchMetrics.SymbolShareOfGross, PortfolioWatchComparators.Above, 1, "TSLA", PortfolioWatchStates.Clear, 0)]
    public void EachMetric_MeasuresTheSnapshotOnItsOwnUnit(
        string metric, string comparator, double threshold, string? symbol, string expectedState, double expectedValue)
    {
        var definition = PortfolioWatchConditionEvaluator.Normalize(
            new PortfolioWatchConditionDefinitionDto("Check", metric, comparator, (decimal)threshold, symbol));

        var measurement = PortfolioWatchConditionEvaluator.Measure(definition, Snapshot());

        measurement.State.Should().Be(expectedState);
        measurement.ObservedValue.Should().Be((decimal)expectedValue);
    }

    [Fact]
    public void AShareOfAnEmptyBook_IsNotEvaluable_RatherThanZero()
    {
        var definition = PortfolioWatchConditionEvaluator.Normalize(Concentration(25m));

        var measurement = PortfolioWatchConditionEvaluator.Measure(definition,
            new PortfolioWatchSnapshot(0m, 0m, [], 0m, 0, DateTimeOffset.UnixEpoch));

        measurement.State.Should().Be(PortfolioWatchStates.NotEvaluable);
        measurement.ObservedValue.Should().BeNull();
    }
}
