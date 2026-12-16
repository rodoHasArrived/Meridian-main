using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Risk.Scenarios;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Hypothetical proposals and minimum cures run end to end over retained statement evidence:
/// comparison against the same baseline, retention, reproduction, legacy compatibility and proof
/// that nothing but the run file is written.
/// </summary>
public sealed partial class MarginStressScenarioServiceTests
{
    [Fact]
    public async Task RunAsync_ProposalsAgainstALeveragedAccount_ComparesThemOnTheRetainedBaselineWithoutTouchingEvidence()
    {
        // 150,000 of XYZ financed by a 50,000 margin loan; equity 100,000.
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        var evidencePath = Path.Combine(_root, "reconciliation", "statement-connector-imports", "ib", "canonical-evidence.json");
        var evidenceBefore = await File.ReadAllBytesAsync(evidencePath);
        var service = CreateService();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var run = await service.RunAsync(new MarginStressRunRequestDto(
            [
                new MarginStressScenarioDto("Equity -20%", -20m),
                new MarginStressScenarioDto("Equity -60%, 10% financing", -60m, StressedFinancingRatePercent: 10m, HorizonDays: 365, DayCountBasis: 365)
            ],
            Retain: true,
            Proposals:
            [
                new MarginStressProposalDto(" Deposit 10k ", "IB-FLEX", "u1", [new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.CashDeposit, Amount: 10_000m)]),
                new MarginStressProposalDto("Trim XYZ", "ib-flex", "U1", [new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "xyz", ReducePercent: 40m)])
            ]), "risk-analyst", ct: timeout.Token);

        run.ModelVersion.Should().Be("3");
        // Current -60% / 10%: headroom -5,000, after 5,000 interest -10,000; deposit (5,000 + 5,000) / 1.1 = 9,090.91.
        var stressed = run.Scenarios[1].Accounts.Single();
        stressed.Cure!.CashDepositToRestoreHeadroom.Should().Be(9_090.91m);
        stressed.Cure.ProRataLongReductionPercent.Should().Be(8.333334m);

        run.Proposals.Should().HaveCount(2);
        var deposit = run.Proposals![0];
        deposit.Proposal.Name.Should().Be("Deposit 10k");
        deposit.SourceFingerprint.Should().Be(run.Baselines.Single().Fingerprint);
        // Deposit: -60% leaves equity 20,000 against 15,000 maintenance; loan 40,000 costs 4,000; after financing +1,000.
        deposit.Comparisons[1].Proposed.StressedHeadroomAfterFinancing.Should().Be(1_000m);
        deposit.Comparisons[1].CurrentModeledBreach.Should().BeTrue();
        deposit.Comparisons[1].ProposedModeledBreach.Should().BeFalse();
        // Trim 40%: XYZ 90,000, no loan; -60% gives equity 46,000 and maintenance 9,000: headroom 37,000.
        var trim = run.Proposals[1];
        trim.Comparisons[1].Proposed.StressedModeledHeadroom.Should().Be(37_000m);
        trim.Comparisons[1].StressedFinancingCostChange.Should().Be(-5_000m);

        (await File.ReadAllBytesAsync(evidencePath)).Should().Equal(evidenceBefore, "a proposal never changes the retained evidence");
        var currentBaseline = (await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Check", 0m)]), "risk-analyst")).Baselines.Single();
        currentBaseline.Fingerprint.Should().Be(run.Baselines.Single().Fingerprint, "the next run still reads the unadjusted account");
        currentBaseline.ProviderMarginLoan.Should().Be(50_000m);

        var retained = await service.GetAsync(run.RunId);
        retained!.Proposals.Should().HaveCount(2);
        (await service.ListAsync()).Single(s => s.RunId == run.RunId).ProposalCount.Should().Be(2);
        var verification = await service.VerifyAsync(run.RunId);
        verification!.ReproductionStatus.Should().Be("Reproduced");
        verification.Differences.Should().BeEmpty();
    }

    [Fact]
    public async Task RunAsync_ProposalForAnAccountOutsideTheRunOrThatCannotBeApplied_IsRejectedAndNothingIsRetained()
    {
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        var service = CreateService();
        var scenarios = new[] { new MarginStressScenarioDto("Equity -20%", -20m) };

        var unknownAccount = () => service.RunAsync(new MarginStressRunRequestDto(scenarios, Retain: true,
            Proposals: [new MarginStressProposalDto("Elsewhere", "ib-flex", "U2", [new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.CashDeposit, Amount: 1m)])]), "analyst");
        var unknownSymbol = () => service.RunAsync(new MarginStressRunRequestDto(scenarios, Retain: true,
            Proposals: [new MarginStressProposalDto("Ghost", "ib-flex", "U1", [new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "NOPE", ReducePercent: 10m)])]), "analyst");

        await unknownAccount.Should().ThrowAsync<InvalidDataException>().WithMessage("*not among the stressed accounts*");
        await unknownSymbol.Should().ThrowAsync<InvalidDataException>().WithMessage("*Proposal 'Ghost'*not a position*");
        (await service.ListAsync()).Should().BeEmpty("a refused request retains nothing");
    }

    [Fact]
    public async Task VerifyAsync_RunRetainedByModelV2WithoutCures_StillReproducesItsOwnFigures()
    {
        await WriteAccountAsync("ib", "ib-flex", "U1", "USD", AsOf, equity: 100_000m, cash: -50_000m, loan: 50_000m,
            [Position("U1", "XYZ", 1_000m, 150_000m, "USD")]);
        var service = CreateService();
        var run = await service.RunAsync(new MarginStressRunRequestDto([new MarginStressScenarioDto("Equity -60%", -60m)], Retain: true), "analyst");

        // Rewrite the retained file as model v2 produced it: same figures, no cure and no proposals.
        var path = Path.Combine(_root, "risk", "margin-stress-runs", $"{run.RunId}.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        json["run"]!["modelVersion"] = "2";
        foreach (var account in json["run"]!["scenarios"]![0]!["accounts"]!.AsArray())
            account!.AsObject().Remove("cure");
        json["run"]!.AsObject().Remove("proposals");
        await File.WriteAllTextAsync(path, json.ToJsonString());

        var legacy = await service.GetAsync(run.RunId);
        legacy!.Scenarios.Single().Accounts.Single().Cure.Should().BeNull("a retained result is never enriched in place");
        var verification = await service.VerifyAsync(run.RunId);

        verification!.RetainedModelVersion.Should().Be("2");
        verification.ReproductionStatus.Should().Be("Reproduced", "cure figures did not exist in v2 and the v2 figures are unchanged");
    }
}
