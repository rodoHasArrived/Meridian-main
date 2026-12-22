using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Risk.Scenarios;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Revised assumptions must remain tied to the selected retained financial observations, even
/// after current evidence changes. Expected equity, maintenance and financing deltas are stated
/// independently of the production model; all persistence uses the real isolated run store.
/// </summary>
public sealed partial class MarginStressScenarioServiceTests
{
    [Fact]
    public async Task RunAsync_FrozenBaselineAfterSourceChanges_PreservesOriginalEvidenceAndComparesIndependentFinancialDeltas()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var service = CreateService();
        var reference = await RetainExplorationReferenceAsync(service, timeout.Token);
        var referencePath = ExplorationRunPath(reference.RunId);
        var referenceBytes = await File.ReadAllBytesAsync(referencePath, timeout.Token);
        var originalEvidencePath = Path.Combine(_root, "reconciliation", "statement-connector-imports", "frozen", "canonical-evidence.json");
        var originalEvidenceBytes = await File.ReadAllBytesAsync(originalEvidencePath, timeout.Token);

        // Authorized synthetic intake changes current assets to 180,000 and equity to 130,000.
        await WriteAccountAsync("updated", "ib-flex", "U1", "USD", AsOf.AddDays(1),
            equity: 130_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 180_000m, "USD")]);
        var noCurrentReads = ExplorationServiceWithoutCurrentReads(out var baselineSource);
        var candidate = await noCurrentReads.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised -30%", -30m, 7.5m)], Retain: true,
            SourceRunId: reference.RunId), "reviewer", ct: timeout.Token).WaitAsync(timeout.Token);

        candidate.RunId.Should().NotBe(reference.RunId);
        candidate.SourceRunId.Should().Be(reference.RunId);
        candidate.Baselines.Should().BeEquivalentTo(reference.Baselines, options => options.WithStrictOrdering());
        var original = reference.Scenarios.Single().Accounts.Single();
        var revised = candidate.Scenarios.Single().Accounts.Single();
        original.StressedEquity.Should().Be(70_000m); // 150,000 x 80% - 50,000.
        original.StressedModeledHeadroom.Should().Be(40_000m); // 70,000 - 120,000 x 25%.
        revised.StressedEquity.Should().Be(55_000m); // 150,000 x 70% - 50,000.
        revised.StressedModeledHeadroom.Should().Be(28_750m); // 55,000 - 105,000 x 25%.
        revised.MarginLoan.Should().Be(50_000m);
        original.HorizonFinancingCostAtStressedRate.Should().Be(2_500m);
        revised.HorizonFinancingCostAtStressedRate.Should().Be(3_750m);

        var comparison = await noCurrentReads.CompareAsync(new(reference.RunId, "Reference -20%",
            candidate.RunId, "Revised -30%"), ct: timeout.Token).WaitAsync(timeout.Token);
        comparison.Status.Should().Be("Comparable");
        comparison.Reasons.Should().BeEmpty();
        comparison.ReferenceScenario.EquityPriceChangePercent.Should().Be(-20m);
        comparison.CandidateScenario.EquityPriceChangePercent.Should().Be(-30m);
        var delta = comparison.Accounts.Should().ContainSingle().Which;
        delta.StressedEquityChange.Should().Be(-15_000m);
        delta.StressedHeadroomChange.Should().Be(-11_250m);
        delta.StressedFinancingCostChange.Should().Be(1_250m); // 50,000 x (7.5% - 5%).
        delta.HeadroomAfterFinancingChange.Should().Be(-12_500m);
        comparison.CurrencyTotals.Should().ContainSingle().Which.StressedEquityChange.Should().Be(-15_000m);
        baselineSource.ReceivedCalls().Should().BeEmpty("frozen execution and comparison need no current account evidence");

        var latest = await service.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Latest -30%", -30m, 7.5m)], Retain: true), "reviewer",
            ct: timeout.Token).WaitAsync(timeout.Token);
        latest.SourceRunId.Should().BeNull();
        latest.Scenarios.Single().Accounts.Single().StressedEquity.Should().Be(76_000m); // 130,000 - 180,000 x 30%.
        var incompatible = await noCurrentReads.CompareAsync(new(reference.RunId, "Reference -20%",
            latest.RunId, "Latest -30%"), ct: timeout.Token).WaitAsync(timeout.Token);
        AssertExplorationNotComparable(incompatible);

        (await File.ReadAllBytesAsync(referencePath, timeout.Token)).Should().Equal(referenceBytes);
        (await File.ReadAllBytesAsync(originalEvidencePath, timeout.Token)).Should().Equal(originalEvidenceBytes);
        var reopened = await noCurrentReads.GetAsync(candidate.RunId, ct: timeout.Token).WaitAsync(timeout.Token);
        reopened.Should().BeEquivalentTo(candidate);
        var store = new MarginStressRunStore(_root);
        var sourceRecord = await store.GetAsync(reference.RunId, timeout.Token).WaitAsync(timeout.Token);
        var revisedRecord = await store.GetAsync(candidate.RunId, timeout.Token).WaitAsync(timeout.Token);
        revisedRecord!.Owners.Should().BeEquivalentTo(sourceRecord!.Owners);
        var summary = (await noCurrentReads.ListAsync(ct: timeout.Token).WaitAsync(timeout.Token))
            .Single(item => item.RunId == candidate.RunId);
        summary.SourceRunId.Should().Be(reference.RunId);
    }

    [Fact]
    public async Task RunAsync_FrozenSourceContainsProposal_ReusesUnadjustedBaselineAndAppliesOnlyExplicitNewProposal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var service = CreateService();
        var source = await RetainExplorationReferenceAsync(service, timeout.Token, includeProposal: true);
        source.Proposals.Should().ContainSingle();
        var sourceBytes = await File.ReadAllBytesAsync(ExplorationRunPath(source.RunId), timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out _);

        var withoutProposal = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: source.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        withoutProposal.Proposals.Should().BeNullOrEmpty();
        withoutProposal.Baselines.Single().ReportedEquity.Should().Be(100_000m);
        withoutProposal.Scenarios.Single().Accounts.Single().StressedEquity.Should().Be(55_000m);

        var withProposal = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true,
            Proposals: [ExplorationDeposit("New deposit", 10_000m)], SourceRunId: source.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        var proposal = withProposal.Proposals.Should().ContainSingle().Which;
        proposal.Proposal.Name.Should().Be("New deposit");
        proposal.AdjustedBaseline.ReportedEquity.Should().Be(110_000m);
        proposal.AdjustedBaseline.ProviderMarginLoan.Should().Be(40_000m);
        proposal.Comparisons.Single().Proposed.StressedEquity.Should().Be(65_000m);
        (await File.ReadAllBytesAsync(ExplorationRunPath(source.RunId), timeout.Token)).Should().Equal(sourceBytes);
    }

    [Fact]
    public async Task RunAsync_FrozenBaselineWithAccountSelectors_IsRejectedWithoutRetainingANewRun()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);

        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], [new("ib-flex", "U1")], Retain: true,
            SourceRunId: source.RunId), "analyst", ct: timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<InvalidDataException>();
        ExplorationRunFiles().Should().ContainSingle();
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_UnknownOrHiddenFrozenSource_IsUnavailableWithoutCurrentEvidenceFallback(bool hidden)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);
        var sourceId = hidden ? source.RunId : "ffffffffffffffffffffffffffffffff";
        Func<MarginStressRunOwner, bool> visible = _ => !hidden;

        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: sourceId),
            "analyst", visible, timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<KeyNotFoundException>();
        ExplorationRunFiles().Should().ContainSingle();
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("../../accounting/ledger")]
    [InlineData("not-a-run")]
    [InlineData("")]
    public async Task RunAsync_MalformedFrozenSourceId_IsRefusedBeforeSourceReads(string sourceId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);
        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: sourceId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<InvalidDataException>();
        ExplorationRunFiles().Should().BeEmpty();
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("account-result")]
    [InlineData("currency-total")]
    [InlineData("proposal-result")]
    [InlineData("missing-baselines")]
    [InlineData("duplicate-baselines")]
    [InlineData("missing-results")]
    [InlineData("missing-owners")]
    [InlineData("malformed-json")]
    public async Task RunAsync_InconsistentRetainedSource_IsRefusedAndOriginalArtifactIsNotRepairedSilently(string alteration)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = await RetainExplorationReferenceAsync(CreateService(), timeout.Token, includeProposal: true);
        var path = ExplorationRunPath(source.RunId);
        await AlterExplorationArtifactAsync(path, alteration, timeout.Token);
        var before = await File.ReadAllBytesAsync(path, timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);

        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: source.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<InvalidDataException>();
        ExplorationRunFiles().Should().ContainSingle();
        (await File.ReadAllBytesAsync(path, timeout.Token)).Should().Equal(before);
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_CancelledFrozenRevision_DoesNotPublishAPartialRun()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var before = await File.ReadAllBytesAsync(ExplorationRunPath(source.RunId), timeout.Token);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);

        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: source.RunId),
            "analyst", ct: cancelled.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        ExplorationRunFiles().Should().ContainSingle();
        (await File.ReadAllBytesAsync(ExplorationRunPath(source.RunId), timeout.Token)).Should().Equal(before);
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task CompareAsync_PartialUsdAndCompleteEur_PreservesNativeCurrencyCoverageAndMissingVersusZero()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await WriteAccountAsync("usd", "ib-flex", "U1", "USD", AsOf, 20_000m, 0m, null,
            [Position("U1", "XYZ", 100m, 10_000m, "USD"), Position("U1", "UNVALUED", 1m, 0m, "USD")]);
        await WriteAccountAsync("eur", "ib-flex", "E1", "EUR", AsOf, 50_000m, 0m, 0m,
            [Position("E1", "EUR-STOCK", 100m, 50_000m, "EUR")]);
        var source = await CreateService().RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Ten down", -10m)], Retain: true), "analyst",
            ct: timeout.Token).WaitAsync(timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out _);
        var revised = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Twenty down", -20m)], Retain: true, SourceRunId: source.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);

        var comparison = await frozen.CompareAsync(new(source.RunId, "Ten down", revised.RunId, "Twenty down"),
            ct: timeout.Token).WaitAsync(timeout.Token);

        comparison.Status.Should().Be("Comparable", "partial pricing is disclosed, not silently converted into a full portfolio claim");
        var usd = comparison.Accounts.Single(row => row.Reference.Currency == "USD");
        usd.Reference.Coverage.Should().Be("Partial");
        usd.Candidate.Coverage.Should().Be("Partial");
        usd.StressedEquityChange.Should().Be(-1_000m); // Only 10,000 of known stock reprices.
        usd.StressedHeadroomChange.Should().BeNull();
        usd.HeadroomAfterFinancingChange.Should().BeNull();
        usd.StressedFinancingCostChange.Should().BeNull();
        usd.Candidate.Positions.Single(row => row.Symbol == "UNVALUED").StressedMarketValue.Should().BeNull();
        var eur = comparison.Accounts.Single(row => row.Reference.Currency == "EUR");
        eur.StressedEquityChange.Should().Be(-5_000m);
        eur.StressedHeadroomChange.Should().Be(-3_750m);
        eur.StressedFinancingCostChange.Should().Be(0m, "the reported zero loan has a genuine zero financing cost");
        comparison.CurrencyTotals.Should().HaveCount(2);
        comparison.CurrencyTotals.Single(row => row.Reference.Currency == "USD").StressedEquityChange.Should().Be(-1_000m);
        comparison.CurrencyTotals.Single(row => row.Reference.Currency == "EUR").StressedEquityChange.Should().Be(-5_000m);
        comparison.CurrencyTotals.Single(row => row.Reference.Currency == "USD").Candidate.CompleteCoverageAccountCount.Should().Be(0);
    }

    [Theory]
    [InlineData("evidence-path")]
    [InlineData("owner")]
    [InlineData("model-id")]
    [InlineData("model-version")]
    public async Task CompareAsync_DifferentRetainedEvidenceOwnerOrModel_ExplainsIncompatibilityWithoutDeltas(string difference)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reference = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out _);
        var candidate = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: reference.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        var path = ExplorationRunPath(candidate.RunId);
        var artifact = JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!;
        switch (difference)
        {
            case "evidence-path":
                artifact["run"]!["baselines"]![0]!["evidencePath"] = "different-source.json";
                break;
            case "owner":
                artifact["owners"]![0]!["fundAccountId"] = "different-fund";
                break;
            case "model-id":
                artifact["run"]!["modelId"] = "other-model";
                break;
            case "model-version":
                artifact["run"]!["modelVersion"] = "2";
                break;
        }
        await File.WriteAllTextAsync(path, artifact.ToJsonString(), timeout.Token);
        var before = await File.ReadAllBytesAsync(path, timeout.Token);

        var result = await frozen.CompareAsync(new(reference.RunId, "Reference -20%", candidate.RunId, "Revised"),
            ct: timeout.Token).WaitAsync(timeout.Token);

        AssertExplorationNotComparable(result);
        (await File.ReadAllBytesAsync(path, timeout.Token)).Should().Equal(before);
    }

    [Fact]
    public async Task CompareAsync_DifferentAccountPopulations_RefusesAnApparentlyComparableSubtotal()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var service = CreateService();
        await RetainExplorationReferenceAsync(service, timeout.Token);
        await WriteAccountAsync("second", "ib-flex", "U2", "USD", AsOf, 20_000m, 0m, 0m,
            [Position("U2", "SECOND", 100m, 20_000m, "USD")]);
        var both = await service.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Both accounts", -20m)], Retain: true), "analyst",
            ct: timeout.Token).WaitAsync(timeout.Token);
        var single = await service.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("One account", -30m)], [new("ib-flex", "U1")], Retain: true),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);

        var result = await service.CompareAsync(new(both.RunId, "Both accounts", single.RunId, "One account"),
            ct: timeout.Token).WaitAsync(timeout.Token);

        AssertExplorationNotComparable(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("MIXED")]
    public async Task CompareAsync_IdenticalBaselinesWithoutOneKnownCurrency_RefusesMonetaryDeltas(string currency)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await WriteAccountAsync("unknown-currency", "ib-flex", "U1", currency, AsOf,
            equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, currency)]);
        var service = CreateService();
        var reference = await service.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Reference", -20m)], Retain: true), "analyst",
            ct: timeout.Token).WaitAsync(timeout.Token);
        var candidate = await service.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Candidate", -30m)], Retain: true), "analyst",
            ct: timeout.Token).WaitAsync(timeout.Token);
        candidate.Baselines.Should().BeEquivalentTo(reference.Baselines);
        reference.Baselines.Should().ContainSingle().Which.Currency.Should().Be(currency);
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);

        var comparison = await frozen.CompareAsync(new(reference.RunId, "Reference", candidate.RunId, "Candidate"),
            ct: timeout.Token).WaitAsync(timeout.Token);

        AssertExplorationNotComparable(comparison);
        comparison.Reasons.Should().Contain(reason => reason.Contains("currency", StringComparison.OrdinalIgnoreCase));
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_RetainedSourceHasInvalidOrSelfReferentialLineage_RefusesReuseWithoutChangingTheArtifact(bool selfReference)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var path = ExplorationRunPath(source.RunId);
        var artifact = JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!;
        artifact["run"]!["sourceRunId"] = selfReference ? source.RunId : "not-a-retained-run-id";
        await File.WriteAllTextAsync(path, artifact.ToJsonString(), timeout.Token);
        var before = await File.ReadAllBytesAsync(path, timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);

        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: source.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<InvalidDataException>();
        ExplorationRunFiles().Should().ContainSingle();
        (await File.ReadAllBytesAsync(path, timeout.Token)).Should().Equal(before);
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("baseline")]
    [InlineData("account-result")]
    [InlineData("currency-total")]
    [InlineData("proposal-result")]
    public async Task CompareAsync_InconsistentRetainedFinancialInputsOrResults_RejectsTheArtifact(string alteration)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reference = await RetainExplorationReferenceAsync(CreateService(), timeout.Token, includeProposal: true);
        var frozen = ExplorationServiceWithoutCurrentReads(out _);
        var candidate = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: reference.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        await AlterExplorationArtifactAsync(ExplorationRunPath(reference.RunId), alteration, timeout.Token);

        var act = () => frozen.CompareAsync(new(reference.RunId, "Reference -20%", candidate.RunId, "Revised"),
            ct: timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<InvalidDataException>();
        ExplorationRunFiles().Should().HaveCount(2);
    }

    [Fact]
    public async Task CompareAsync_CandidateOwnerIsNotVisible_DoesNotExposeItsFinancialResults()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reference = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out var baselineSource);
        var candidate = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: reference.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        var path = ExplorationRunPath(candidate.RunId);
        var artifact = JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!;
        artifact["owners"]![0]!["fundAccountId"] = "restricted-fund";
        await File.WriteAllTextAsync(path, artifact.ToJsonString(), timeout.Token);
        Func<MarginStressRunOwner, bool> visible = owner => owner.FundAccountId != "restricted-fund";

        var act = () => frozen.CompareAsync(new(reference.RunId, "Reference -20%", candidate.RunId, "Revised"),
            visible, timeout.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<KeyNotFoundException>();
        (await frozen.GetAsync(candidate.RunId, visible, timeout.Token).WaitAsync(timeout.Token)).Should().BeNull();
        ExplorationRunFiles().Should().HaveCount(2);
        baselineSource.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task CompareAsync_CallerCancels_PreservesBothRetainedArtifacts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reference = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out _);
        var candidate = await frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: reference.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        var referenceBytes = await File.ReadAllBytesAsync(ExplorationRunPath(reference.RunId), timeout.Token);
        var candidateBytes = await File.ReadAllBytesAsync(ExplorationRunPath(candidate.RunId), timeout.Token);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => frozen.CompareAsync(new(reference.RunId, "Reference -20%", candidate.RunId, "Revised"),
            ct: cancelled.Token).WaitAsync(timeout.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await File.ReadAllBytesAsync(ExplorationRunPath(reference.RunId), timeout.Token)).Should().Equal(referenceBytes);
        (await File.ReadAllBytesAsync(ExplorationRunPath(candidate.RunId), timeout.Token)).Should().Equal(candidateBytes);
    }

    [Fact]
    public async Task RunAsync_LegacyModelRemainsReadable_RefusesFrozenReinterpretationAndPreservesLegacyJson()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var source = await RetainExplorationReferenceAsync(CreateService(), timeout.Token);
        var path = ExplorationRunPath(source.RunId);
        var artifact = JsonNode.Parse(await File.ReadAllTextAsync(path, timeout.Token))!;
        artifact["run"]!["modelVersion"] = "2";
        foreach (var account in artifact["run"]!["scenarios"]![0]!["accounts"]!.AsArray())
            account!.AsObject().Remove("cure");
        artifact["run"]!.AsObject().Remove("proposals");
        artifact["run"]!.AsObject().Remove("sourceRunId");
        await File.WriteAllTextAsync(path, artifact.ToJsonString(), timeout.Token);
        var before = await File.ReadAllBytesAsync(path, timeout.Token);
        var frozen = ExplorationServiceWithoutCurrentReads(out _);

        var legacy = await frozen.GetAsync(source.RunId, ct: timeout.Token).WaitAsync(timeout.Token);
        legacy!.SourceRunId.Should().BeNull();
        legacy.ModelVersion.Should().Be("2");
        legacy.Scenarios.Single().Accounts.Single().StressedEquity.Should().Be(70_000m);
        var serialized = JsonSerializer.SerializeToNode(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        serialized.ContainsKey("sourceRunId").Should().BeFalse();
        var act = () => frozen.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Revised", -30m)], Retain: true, SourceRunId: source.RunId),
            "analyst", ct: timeout.Token).WaitAsync(timeout.Token);
        await act.Should().ThrowAsync<InvalidDataException>();
        (await File.ReadAllBytesAsync(path, timeout.Token)).Should().Equal(before);
        ExplorationRunFiles().Should().ContainSingle();
    }

    private async Task<MarginStressRunDto> RetainExplorationReferenceAsync(MarginStressScenarioService service,
        CancellationToken ct, bool includeProposal = false)
    {
        await WriteAccountAsync("frozen", "ib-flex", "U1", "USD", AsOf, 100_000m, -50_000m, 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        return await service.RunAsync(new MarginStressRunRequestDto(
            [ExplorationScenario("Reference -20%", -20m)], Retain: true,
            Proposals: includeProposal ? [ExplorationDeposit("Old deposit", 20_000m)] : null),
            "analyst", ct: ct).WaitAsync(ct);
    }

    private MarginStressScenarioService ExplorationServiceWithoutCurrentReads(out IMarginStressBaselineSource source)
    {
        source = Substitute.For<IMarginStressBaselineSource>();
        source.ReadAccountsAsync(Arg.Any<Func<MarginStressRunOwner, bool>?>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<MarginStressSourceAccount>>(_ => throw new InvalidOperationException("Current evidence must not be consulted by retained exploration."));
        return new(source, new MarginStressRunStore(_root));
    }

    private static MarginStressScenarioDto ExplorationScenario(string name, decimal priceChange, decimal rate = 5m)
        => new(name, priceChange, StressedFinancingRatePercent: rate, HorizonDays: 365, DayCountBasis: 365);

    private static MarginStressProposalDto ExplorationDeposit(string name, decimal amount)
        => new(name, "ib-flex", "U1", [new(MarginStressAdjustmentKinds.CashDeposit, Amount: amount)]);

    private string ExplorationRunPath(string id) => Path.Combine(_root, "risk", "margin-stress-runs", $"{id}.json");

    private string[] ExplorationRunFiles()
    {
        var directory = Path.Combine(_root, "risk", "margin-stress-runs");
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
    }

    private static void AssertExplorationNotComparable(MarginStressRunComparisonDto result)
    {
        result.Status.Should().Be("NotComparable");
        result.Reasons.Should().NotBeEmpty();
        result.Accounts.Should().BeEmpty();
        result.CurrencyTotals.Should().BeEmpty();
    }

    private static async Task AlterExplorationArtifactAsync(string path, string alteration, CancellationToken ct)
    {
        var artifact = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
        var run = artifact["run"]!;
        switch (alteration)
        {
            case "baseline":
                run["baselines"]![0]!["reportedEquity"] = 900_000m;
                break;
            case "account-result":
                run["scenarios"]![0]!["accounts"]![0]!["stressedEquity"] = 900_000m;
                break;
            case "currency-total":
                run["scenarios"]![0]!["currencyTotals"]![0]!["stressedEquity"] = 900_000m;
                break;
            case "proposal-result":
                run["proposals"]![0]!["adjustedBaseline"]!["reportedEquity"] = 900_000m;
                break;
            case "missing-baselines":
                run["baselines"]!.AsArray().Clear();
                break;
            case "duplicate-baselines":
                run["baselines"]!.AsArray().Add(run["baselines"]![0]!.DeepClone());
                break;
            case "missing-results":
                run["scenarios"]![0]!["accounts"]!.AsArray().Clear();
                break;
            case "missing-owners":
                artifact["owners"]!.AsArray().Clear();
                break;
        }
        await File.WriteAllTextAsync(path, alteration == "malformed-json" ? "{ malformed" : artifact.ToJsonString(), ct);
    }
}
