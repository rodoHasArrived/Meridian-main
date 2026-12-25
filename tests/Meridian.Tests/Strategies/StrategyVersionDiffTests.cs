using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Operations;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A reviewer who is told "the saved design changed" must be able to see which governed input moved,
/// and the comparison must never disagree with the artifact identity that actually gates approval.
/// </summary>
public sealed class StrategyVersionDiffTests
{
    private static readonly StrategyRunReadScope ReadScope = new("synthetic-tenant", "synthetic-company");

    [Fact]
    public async Task UneditedDesign_ComparesIdenticalAndKeepsApprovalReusable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var run = await fixture.RecordRunAsync(fixture.Document, fixture.Realism, timeout.Token);

        var diff = (await fixture.Service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        diff.Status.Should().Be(StrategyVersionDiffTokens.StatusCompared);
        diff.IsIdentical.Should().BeTrue();
        diff.ApprovalReusable.Should().BeTrue();
        diff.TargetArtifactId.Should().Be(run.StrategyArtifactId);
        diff.Sections.Select(section => section.Category).Should().Equal(Enum.GetValues<StrategyVersionChangeCategory>());
        diff.Sections.Should().OnlyContain(section => section.Changes.Count == 0);
        Section(diff, StrategyVersionChangeCategory.CostAssumptions).State.Should().Be(StrategyVersionDiffTokens.Unchanged);
    }

    [Fact]
    public async Task EditedSizingUniverseAndRiskGuard_AreReportedUnderTheirOwnGroups()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var run = await fixture.RecordRunAsync(fixture.Document, fixture.Realism, timeout.Token);
        var trade = fixture.Document.Cells.Single(cell => cell.Parameters?.ContainsKey("sizingValue") == true);
        var guard = new StrategyDesignCell("max-volatility", "Volatility guard", "formula", "risk",
            "VOLATILITY_20D < 0.4", ["VOLATILITY_20D"]);
        var edited = fixture.Document with
        {
            Name = "Renamed design",
            Universe = [.. fixture.Document.Universe, "qqq"],
            Cells =
            [
                .. fixture.Document.Cells.Select(cell => cell.CellId == trade.CellId
                    ? cell with { Parameters = new Dictionary<string, string>(cell.Parameters!) { ["sizingValue"] = "20" } }
                    : cell),
                guard
            ]
        };
        var saved = (await fixture.Designs.SaveAsync(fixture.Scope, "operator", edited, fixture.Document.Revision, timeout.Token))!;

        var diff = (await fixture.Service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        diff.IsIdentical.Should().BeFalse();
        diff.ApprovalReusable.Should().BeFalse();
        diff.TargetArtifactId.Should().Be(
            StrategyArtifact.FromScopedDesigner(saved, fixture.Scope, fixture.Realism).ComputeId(),
            "the comparison target must be the version a new backtest of the saved design would retain");
        Section(diff, StrategyVersionChangeCategory.Universe).Changes.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new StrategyVersionChange(
                StrategyVersionChangeCategory.Universe, "QQQ", StrategyVersionDiffTokens.Added, null, "QQQ"));
        var sizing = Section(diff, StrategyVersionChangeCategory.DecisionRules).Changes.Should().ContainSingle().Subject;
        sizing.Subject.Should().EndWith("sizingValue");
        sizing.BaseValue.Should().Be(trade.Parameters!["sizingValue"]);
        sizing.TargetValue.Should().Be("20");
        Section(diff, StrategyVersionChangeCategory.RiskLimits).Changes.Should().ContainSingle()
            .Which.ChangeKind.Should().Be(StrategyVersionDiffTokens.Added);
        Section(diff, StrategyVersionChangeCategory.Parameters).Changes.Should().BeEmpty(
            "derived version digests restate the other groups and are not authored parameters");
        Section(diff, StrategyVersionChangeCategory.CostAssumptions).Changes.Should().BeEmpty();
        diff.Summary.Should().Contain("universe").And.Contain("decision rules").And.Contain("risk limits")
            .And.NotContain("Renamed design");
    }

    [Fact]
    public async Task ResavedWithoutChanges_IsIdenticalButStillRequiresANewBacktest()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var run = await fixture.RecordRunAsync(fixture.Document, fixture.Realism, timeout.Token);
        await fixture.Designs.SaveAsync(fixture.Scope, "operator",
            fixture.Document with { Name = "Renamed design" }, fixture.Document.Revision, timeout.Token);

        var diff = (await fixture.Service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        diff.IsIdentical.Should().BeTrue();
        diff.ApprovalReusable.Should().BeFalse("promotion pins the exact saved revision, not only its content");
        diff.Summary.Should().Contain("saved again");
    }

    [Fact]
    public async Task TwoRuns_DifferingOnlyInCosts_ReportTheCostFieldAndNothingElse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var first = await fixture.RecordRunAsync(fixture.Document, fixture.Realism, timeout.Token);
        var second = await fixture.RecordRunAsync(fixture.Document,
            (fixture.Request with { SlippageBasisPoints = 5m }).ToRealismDescriptor(), timeout.Token);

        var diff = (await fixture.Service.GetAsync(first.RunId, second.RunId, ReadScope, timeout.Token))!;

        diff.IsIdentical.Should().BeFalse();
        diff.ApprovalReusable.Should().BeFalse();
        diff.Sections.Where(section => section.State == StrategyVersionDiffTokens.Changed)
            .Should().ContainSingle().Which.Category.Should().Be(StrategyVersionChangeCategory.CostAssumptions);
        Section(diff, StrategyVersionChangeCategory.CostAssumptions).Changes.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new StrategyVersionChange(StrategyVersionChangeCategory.CostAssumptions,
                nameof(ExecutionRealismDescriptor.SlippageBasisPoints), StrategyVersionDiffTokens.Changed, "0", "5"));
    }

    [Fact]
    public async Task DraftAuthoringCostsAndLimits_ReportsEachChange_AndTargetsWhatItsBacktestWouldRetain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var run = await fixture.RecordRunAsync(fixture.Document, fixture.Realism, timeout.Token);
        var costs = CostAndFillSettings.FromRequest(fixture.Request) with { SlippageBasisPoints = 25m };
        var edited = fixture.Document with
        {
            CostAssumptions = CostAndFillPresetStore.ToDto(costs),
            RiskLimits = new StrategyDesignRiskLimits(MaxDailyLoss: 500m)
        };
        var saved = (await fixture.Designs.SaveAsync(fixture.Scope, "operator", edited, fixture.Document.Revision, timeout.Token))!;

        var diff = (await fixture.Service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        diff.IsIdentical.Should().BeFalse();
        diff.ApprovalReusable.Should().BeFalse();
        diff.TargetArtifactId.Should().Be(
            StrategyArtifact.FromScopedDesigner(saved, fixture.Scope, costs.ApplyTo(fixture.Request).ToRealismDescriptor()).ComputeId(),
            "authored costs replace the run's own, exactly as a backtest of the saved design would");
        var costChanges = Section(diff, StrategyVersionChangeCategory.CostAssumptions).Changes;
        costChanges.Should().ContainEquivalentOf(new StrategyVersionChange(StrategyVersionChangeCategory.CostAssumptions,
            nameof(ExecutionRealismDescriptor.SlippageBasisPoints), StrategyVersionDiffTokens.Changed, "0", "25"));
        costChanges.Should().ContainEquivalentOf(new StrategyVersionChange(StrategyVersionChangeCategory.CostAssumptions,
            "Cost assumption source", StrategyVersionDiffTokens.Changed, "Cost and fill preset", "Authored in the design"));
        Section(diff, StrategyVersionChangeCategory.RiskLimits).Changes.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new StrategyVersionChange(StrategyVersionChangeCategory.RiskLimits,
                DesignerAuthoredInputs.MaxDailyLossKey, StrategyVersionDiffTokens.Added, null, "500"));
        diff.Summary.Should().Contain("cost assumptions").And.Contain("risk limits");
    }

    [Fact]
    public void SavedDesignsWithoutARun_ItemizeAuthoredCostsFromTheDocuments()
    {
        var document = new StrategyDesignService().GetTemplates()
            .Single(template => template.TemplateId == "equity-price-filter").Document;
        var costs = CostAndFillPresetStore.ToDto(CostAndFillSettings.RequestDefaults);
        var before = StrategyArtifact.FromDesigner(document with { CostAssumptions = costs });
        var after = StrategyArtifact.FromDesigner(document with { CostAssumptions = costs with { SlippageBasisPoints = 40m } });

        var changes = Changes(StrategyArtifactDiff.Compare(before, after), StrategyVersionChangeCategory.CostAssumptions);

        changes.Should().ContainSingle().Which.Should().BeEquivalentTo(new StrategyVersionChange(
            StrategyVersionChangeCategory.CostAssumptions, "Authored SlippageBasisPoints", StrategyVersionDiffTokens.Changed, "5", "40"));
        before.ComputeId().Should().NotBe(after.ComputeId());
    }

    [Fact]
    public void AuthoredCostChanges_TheRecordedRealismDoesNotReflect_AreStillItemized()
    {
        var document = new StrategyDesignService().GetTemplates()
            .Single(template => template.TemplateId == "equity-price-filter").Document;
        var costs = CostAndFillPresetStore.ToDto(CostAndFillSettings.RequestDefaults);
        // Both artifacts carry the same realism, as one recorded by a route that never applied
        // the authored costs would, so only the documents explain the id difference.
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), ["SPY"]);
        var before = StrategyArtifact.FromDesigner(document with { CostAssumptions = costs with { SlippageBasisPoints = 5m } }, null, request);
        var after = StrategyArtifact.FromDesigner(document with { CostAssumptions = costs with { SlippageBasisPoints = 40m } }, null, request);

        var changes = Changes(StrategyArtifactDiff.Compare(before, after), StrategyVersionChangeCategory.CostAssumptions);

        before.ExecutionRealism.Should().Be(after.ExecutionRealism);
        before.ComputeId().Should().NotBe(after.ComputeId());
        changes.Should().ContainSingle().Which.Should().BeEquivalentTo(new StrategyVersionChange(
            StrategyVersionChangeCategory.CostAssumptions, "Authored SlippageBasisPoints", StrategyVersionDiffTokens.Changed, "5", "40"));
    }

    [Fact]
    public void AuthoredCostChanges_TheRealismAlreadyShows_AreNotListedTwice()
    {
        var document = new StrategyDesignService().GetTemplates()
            .Single(template => template.TemplateId == "equity-price-filter").Document;
        var costs = CostAndFillSettings.RequestDefaults;
        var request = new BacktestRequest(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5), ["SPY"]);
        var scope = new StrategyRunReadScope("synthetic-tenant", "synthetic-company");
        StrategyArtifact Scoped(decimal slippage)
        {
            var settings = costs with { SlippageBasisPoints = slippage };
            return StrategyArtifact.FromScopedDesigner(document with { CostAssumptions = CostAndFillPresetStore.ToDto(settings) },
                scope, settings.ApplyTo(request).ToRealismDescriptor());
        }

        var changes = Changes(StrategyArtifactDiff.Compare(Scoped(5m), Scoped(40m)), StrategyVersionChangeCategory.CostAssumptions);

        changes.Should().ContainSingle().Which.Should().BeEquivalentTo(new StrategyVersionChange(
            StrategyVersionChangeCategory.CostAssumptions, nameof(ExecutionRealismDescriptor.SlippageBasisPoints),
            StrategyVersionDiffTokens.Changed, "5", "40"));
    }

    [Fact]
    public async Task RunsOutsideTheCallerScope_AreNotFoundAsEitherSide()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var run = await fixture.RecordRunAsync(fixture.Document, fixture.Realism, timeout.Token);
        var other = new StrategyRunReadScope("synthetic-tenant", "other-company");

        (await fixture.Service.GetAsync(run.RunId, null, other, timeout.Token)).Should().BeNull();
        (await fixture.Service.GetAsync(run.RunId, "missing-run", ReadScope, timeout.Token)).Should().BeNull();
    }

    [Fact]
    public async Task RunWithoutARetainedVersion_IsReportedUnversionedInsteadOfCompared()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var run = fixture.CreateRun(fixture.Document, fixture.Realism);
        await fixture.Runs.RecordRunAsync(run, timeout.Token);

        var diff = (await fixture.Service.GetAsync(run.RunId, null, ReadScope, timeout.Token))!;

        diff.Status.Should().Be(StrategyVersionDiffTokens.StatusUnversioned);
        diff.ApprovalReusable.Should().BeFalse();
        diff.Sections.Should().BeEmpty();
    }

    [Fact]
    public void CodeArtifacts_CompareParametersRiskLimitsAndSourceWithoutExposingScriptText()
    {
        var before = new StrategyArtifact("momentum", StrategyAuthoringRoute.QuantScript, "quantscript",
            new Dictionary<string, string> { ["lookback"] = "20", ["threshold"] = "0.5" }, ["SPY", " qqq "], "bars-daily", null,
            new Dictionary<string, string> { ["maxDrawdownPercent"] = "10" }, ScriptSource: "secret-alpha-v1");
        var after = before with
        {
            Parameters = new Dictionary<string, string> { ["lookback"] = "30", ["window"] = "5" },
            Universe = ["QQQ", "SPY"],
            RiskLimits = new Dictionary<string, string> { ["maxDrawdownPercent"] = "15" },
            ScriptSource = "secret-alpha-v2"
        };

        var sections = StrategyArtifactDiff.Compare(before, after);

        Changes(sections, StrategyVersionChangeCategory.Parameters).Select(change => (change.Subject, change.ChangeKind))
            .Should().BeEquivalentTo(new[]
            {
                ("lookback", StrategyVersionDiffTokens.Changed),
                ("threshold", StrategyVersionDiffTokens.Removed),
                ("window", StrategyVersionDiffTokens.Added)
            });
        Changes(sections, StrategyVersionChangeCategory.Universe).Should().BeEmpty("symbol order and casing are not identity");
        Changes(sections, StrategyVersionChangeCategory.RiskLimits).Should().ContainSingle()
            .Which.TargetValue.Should().Be("15");
        var script = Changes(sections, StrategyVersionChangeCategory.DecisionRules).Should().ContainSingle().Subject;
        (script.BaseValue + script.TargetValue).Should().NotContain("secret-alpha");
        sections.Single(section => section.Category == StrategyVersionChangeCategory.CostAssumptions)
            .State.Should().Be(StrategyVersionDiffTokens.NotRecorded);
    }

    [Theory]
    [InlineData("label")]
    [InlineData("disabled")]
    [InlineData("cell-order")]
    [InlineData("transition")]
    [InlineData("dataset")]
    [InlineData("universe-order")]
    [InlineData("authored-costs")]
    [InlineData("risk-limits")]
    public async Task ItemizedChanges_AgreeWithArtifactIdentityForEveryDocumentEdit(string edit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = await Fixture.CreateAsync(timeout.Token);
        var document = fixture.Document with { Universe = ["SPY", "QQQ"] };
        var first = document.Cells[0];
        var edited = edit switch
        {
            "label" => document with { Cells = [first with { Label = "Renamed cell" }, .. document.Cells.Skip(1)] },
            "disabled" => document with { Cells = [first with { DisabledReason = "Paused by reviewer" }, .. document.Cells.Skip(1)] },
            "cell-order" => document with { Cells = [.. document.Cells.Reverse()] },
            "transition" => document with
            {
                Transitions = [.. document.Transitions,
                    new StrategyDesignTransition("extra", first.CellId, document.Cells[^1].CellId, "next", string.Empty)]
            },
            "dataset" => document with { DatasetReference = document.DatasetReference + "-v2" },
            "authored-costs" => document with { CostAssumptions = CostAndFillPresetStore.ToDto(CostAndFillSettings.RequestDefaults) },
            "risk-limits" => document with { RiskLimits = new StrategyDesignRiskLimits(MaxGrossExposure: 10_000m) },
            _ => document with { Universe = ["QQQ", "SPY"] }
        };
        var before = StrategyArtifact.FromScopedDesigner(document, fixture.Scope, fixture.Realism);
        var after = StrategyArtifact.FromScopedDesigner(edited, fixture.Scope, fixture.Realism);

        var itemized = StrategyArtifactDiff.Compare(before, after).Sum(section => section.Changes.Count);

        (itemized == 0).Should().Be(before.ComputeId() == after.ComputeId(),
            "a version that cannot reuse approval must always show the reviewer at least one reason");
    }

    private static StrategyVersionDiffSection Section(StrategyVersionDiffDto diff, StrategyVersionChangeCategory category) =>
        diff.Sections.Single(section => section.Category == category);

    private static IReadOnlyList<StrategyVersionChange> Changes(
        IReadOnlyList<StrategyVersionDiffSection> sections, StrategyVersionChangeCategory category) =>
        sections.Single(section => section.Category == category).Changes;

    internal sealed class Fixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("meridian-version-diff-");
        public StrategyRunReadScope Scope { get; } = new(ReadScope.TenantId, ReadScope.CompanyId);
        public BacktestRequest Request { get; } = new(new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 5),
            Symbols: ["SPY"], SlippageBasisPoints: 0m, AdjustForCorporateActions: false, FillTiming: FillTiming.NextBar);
        public ExecutionRealismDescriptor Realism => Request.ToRealismDescriptor();
        public StrategyDesignDocument Document { get; private set; } = null!;
        public ScopedStrategyDesignStore Designs { get; }
        public StrategyRunStore Runs { get; }
        public StrategyArtifactRegistry Artifacts { get; }
        public StrategyVersionDiffService Service { get; }

        private Fixture()
        {
            var history = new FileOperationalCaseHistoryStore(Root.FullName);
            Designs = new ScopedStrategyDesignStore(history);
            Runs = new StrategyRunStore(history);
            Artifacts = new StrategyArtifactRegistry(Root.FullName);
            Service = new StrategyVersionDiffService(Runs, Artifacts, Designs);
        }

        public static async Task<Fixture> CreateAsync(CancellationToken ct)
        {
            var fixture = new Fixture();
            try
            {
                var document = new StrategyDesignService().GetTemplates()
                    .Single(template => template.TemplateId == "equity-price-filter").Document;
                fixture.Document = (await fixture.Designs.SaveAsync(fixture.Scope, "operator", document, null, ct))!;
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public async Task<StrategyRunEntry> RecordRunAsync(
            StrategyDesignDocument document, ExecutionRealismDescriptor realism, CancellationToken ct)
        {
            var artifactId = await Artifacts.RetainAsync(StrategyArtifact.FromScopedDesigner(document, Scope, realism), ct);
            var run = CreateRun(document, realism).WithStrategyArtifact(artifactId);
            await Runs.RecordRunAsync(run, ct);
            return run;
        }

        public StrategyRunEntry CreateRun(StrategyDesignDocument document, ExecutionRealismDescriptor realism)
        {
            var realismHash = DesignerStrategyVersion.ComputeRealismHash(realism);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DesignerStrategyVersion.TenantKey] = Scope.TenantId!,
                [DesignerStrategyVersion.CompanyKey] = Scope.CompanyId!,
                [DesignerDocumentLiveSource.DesignerDocumentParameterKey] = document.DocumentId,
                [DesignerStrategyVersion.DraftRevisionKey] = document.Revision!,
                [DesignerStrategyVersion.VersionKey] = DesignerStrategyVersion.Compute(document, realismHash),
                [DesignerStrategyVersion.RealismKey] = realismHash,
                [DesignerStrategyVersion.DataProvenanceKey] = "simulated",
                [DesignerStrategyVersion.DataSnapshotKey] = new string('a', 64),
                ["symbols"] = "SPY"
            };
            return StrategyRunEntry.StartForFundAccount(
                DesignerStrategyVersion.ComputeStrategyId(Scope, document.DocumentId), document.Name, RunType.Backtest,
                Guid.Parse("bc6a7728-54da-45d4-94c4-103d612d776a"),
                datasetReference: document.DatasetReference, parameterSet: parameters, executionRealism: realism) with
            {
                DataProvenanceToken = "simulated"
            };
        }

        public void Dispose() => Root.Delete(recursive: true);
    }
}
