using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Tests.TestSupport;
using static Meridian.Tests.TestSupport.IntercompanyBalanceConfirmationFixture;

namespace Meridian.Tests.FinancialOperations.Intercompany;

/// <summary>
/// The lender and borrower confirmed June's 1,000,000 loan balance and a second agreement's 250 balance. Settling and
/// netting them goes through each side's own book, pins the confirmed balances, and reports the settled position until
/// it is confirmed again (ADR-039). Synthetic fixture only.
/// </summary>
public sealed class IntercompanySettlementServiceTests
{
    private static readonly IntercompanyNettingClearingAccountDto[] Clearing =
        [new(LenderBook, "a-netting"), new(BorrowerBook, "b-netting")];

    [Fact]
    public async Task AConfirmedBalanceIsSettledAfterEachSideApproves_AndAnIdenticalRetryReturnsTheRetainedStep()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var confirmed = await ConfirmedAsync(fixture, Profile);
        var request = Propose(confirmed, 1_000_000m);

        var proposed = await service.ProposeAsync(Tenant, Company, "treasury", request);
        Assert.Equal(proposed.InstructionId, (await service.ProposeAsync(Tenant, Company, "treasury", request)).InstructionId);
        var lender = await service.ActAsync(Tenant, Company, "lender-controller", proposed.InstructionId, Approve(proposed, IntercompanyBalanceConfirmationPartyDto.PartyOne));
        var approved = await service.ActAsync(Tenant, Company, "borrower-controller", proposed.InstructionId, Approve(lender, IntercompanyBalanceConfirmationPartyDto.PartyTwo));

        Assert.Equal(IntercompanySettlementStatusDto.Approved, approved.Status);
        Assert.Equal([approved.InstructionId], (await service.ListAsync(Tenant, Company, Profile)).Select(item => item.InstructionId));
        Assert.Contains("at most 0 remains", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProposeAsync(Tenant, Company, "treasury", Propose(confirmed, 1m)))).Message);
    }

    [Fact]
    public async Task BalancesThatMoveBeforeTheFinalApproval_RefuseIt()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var confirmed = await ConfirmedAsync(fixture, Profile);
        var proposed = await service.ProposeAsync(Tenant, Company, "treasury", Propose(confirmed, 500_000m));

        fixture.Balances.Lender = 1_004_166.67m;
        fixture.Balances.Borrower = -1_004_166.67m;

        Assert.Contains("moved since they were confirmed", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ActAsync(Tenant, Company, "group-controller", proposed.InstructionId, Approve(proposed, null)))).Message);
        // A proposal against the stale confirmation is refused too.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProposeAsync(Tenant, Company, "treasury", Propose(confirmed, 1m)));
    }

    [Fact]
    public async Task ASideIsApprovedOnlyThroughItsOwnBook()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var confirmed = await ConfirmedAsync(fixture, Profile);
        var proposed = await service.ProposeAsync(Tenant, Company, "treasury", Propose(confirmed, 1_000m));
        fixture.Owners["borrower-fund"] = new("borrower-fund", Tenant, "company-b");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ActAsync(Tenant, Company, "lender-controller", proposed.InstructionId,
            Approve(proposed, IntercompanyBalanceConfirmationPartyDto.PartyTwo)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ActAsync(Tenant, Company, "lender-controller", proposed.InstructionId,
            Approve(proposed, null)));
        Assert.Equal(IntercompanySettlementStatusDto.ApprovedByPartyOne, (await service.ActAsync(Tenant, Company, "lender-controller",
            proposed.InstructionId, Approve(proposed, IntercompanyBalanceConfirmationPartyDto.PartyOne))).Status);
        Assert.Null(await service.GetAsync(Tenant, "company-c", proposed.InstructionId));
        Assert.Null(await service.GetAsync("tenant-b", Company, proposed.InstructionId));
    }

    [Fact]
    public async Task AnApprovedSettlement_IsReportedUntilTheSettledBalancesAreConfirmedAgain()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var confirmed = await ConfirmedAsync(fixture, Profile);
        var proposed = await service.ProposeAsync(Tenant, Company, "treasury", Propose(confirmed, 1_000_000m) with { SettlementDate = MonthEnd });
        Assert.True((await fixture.Service.SummaryAsync(Tenant, Company, LenderBook, MonthEnd)).AllConfirmed);

        await service.ActAsync(Tenant, Company, "group-controller", proposed.InstructionId, Approve(proposed, null));
        Assert.Equal([IntercompanySettlementRules.SettledAwaitingConfirmationCode],
            (await fixture.Service.SummaryAsync(Tenant, Company, LenderBook, MonthEnd)).Findings.Select(item => item.Code));

        // The settlement drafts post and clear both sides; the moved balances are reported beside the settled finding.
        fixture.Balances.Lender = 0m;
        fixture.Balances.Borrower = 0m;
        Assert.Equal(["BalancesChanged", IntercompanySettlementRules.SettledAwaitingConfirmationCode],
            (await fixture.Service.SummaryAsync(Tenant, Company, LenderBook, MonthEnd)).Findings.Select(item => item.Code));

        await ConfirmedAsync(fixture, Profile);
        Assert.True((await fixture.Service.SummaryAsync(Tenant, Company, LenderBook, MonthEnd)).AllConfirmed);
    }

    [Fact]
    public async Task NettingNeedsAReviewedPermissionPerProfile_AndProposesOneInstructionPerPairThatNetsToZero()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(approveOtherProfile: true, withSettlements: true);
        var service = Settlements(fixture);
        await ConfirmedAsync(fixture, Profile);
        await ConfirmedAsync(fixture, OtherProfile);
        var request = new RunIntercompanyNettingRequest(Guid.NewGuid(), MonthEnd, new(2026, 7, 3), [Profile, OtherProfile], Clearing);

        Assert.Contains("Netting is not permitted", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PreviewNettingAsync(Tenant, Company, "treasury", request))).Message);
        foreach (var profile in new[] { Profile, OtherProfile })
        {
            var permission = await service.ProposePermissionAsync(Tenant, Company, "treasury", new(Guid.NewGuid(), profile, "Group netting agreement"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DecidePermissionAsync(Tenant, Company, "treasury", permission.PermissionId,
                new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, permission.Version)));
            await service.DecidePermissionAsync(Tenant, Company, "group-controller", permission.PermissionId,
                new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, permission.Version));
        }

        var preview = await service.PreviewNettingAsync(Tenant, Company, "treasury", request);
        var run = await service.RunNettingAsync(Tenant, Company, "treasury", request);

        Assert.Equal(preview.RunDigest, run.RunDigest);
        Assert.Equal([(Lender, 1_000_250m), (Borrower, -1_000_250m)], run.Positions.Select(item => (item.EntityId, item.NetPosition)).OrderByDescending(item => item.Item2));
        Assert.Equal(0m, run.Positions.Sum(item => item.NetPosition));
        Assert.Equal((Borrower, Lender, 1_000_250m), (run.NetTransfers.Single().PayerEntityId, run.NetTransfers.Single().ReceiverEntityId, run.NetTransfers.Single().Amount));
        var instructions = (await service.ListAsync(Tenant, Company, Profile)).Concat(await service.ListAsync(Tenant, Company, OtherProfile)).ToArray();
        Assert.Equal(run.InstructionIds.Order(), instructions.Select(item => item.InstructionId).Order());
        Assert.All(instructions, item => Assert.Equal((IntercompanySettlementStatusDto.Proposed, run.RunId, "a-netting", "b-netting"),
            (item.Status, item.NettingRunId!.Value, item.PartyOne.OffsetAccountNodeId!, item.PartyTwo.OffsetAccountNodeId!)));
        Assert.Equal([1_000_000m, 250m], instructions.Select(item => item.Amount).OrderDescending());

        // A retry returns the retained run and proposes nothing more; a new run over the same balances is refused.
        Assert.Equal(run.RunId, (await service.RunNettingAsync(Tenant, Company, "treasury", request)).RunId);
        Assert.Equal(2, (await service.ListAsync(Tenant, Company, Profile)).Count + (await service.ListAsync(Tenant, Company, OtherProfile)).Count);
        Assert.Contains("already has an active settlement", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunNettingAsync(Tenant, Company, "treasury", request with { RequestId = Guid.NewGuid() }))).Message);
    }

    [Fact]
    public async Task ANettingRunIsRefusedWhenAnyPairIsUnconfirmedOrMoved_OrABookHasNoClearingAccount()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(approveOtherProfile: true, withSettlements: true);
        var service = Settlements(fixture);
        await ConfirmedAsync(fixture, Profile);
        foreach (var profile in new[] { Profile, OtherProfile })
        {
            var permission = await service.ProposePermissionAsync(Tenant, Company, "treasury", new(Guid.NewGuid(), profile, "Group netting agreement"));
            await service.DecidePermissionAsync(Tenant, Company, "group-controller", permission.PermissionId,
                new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, permission.Version));
        }
        var request = new RunIntercompanyNettingRequest(Guid.NewGuid(), MonthEnd, MonthEnd, [Profile, OtherProfile], Clearing);

        Assert.Contains("has no confirmed balance", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunNettingAsync(Tenant, Company, "treasury", request))).Message);
        await ConfirmedAsync(fixture, OtherProfile);
        await Assert.ThrowsAsync<ArgumentException>(() => service.RunNettingAsync(Tenant, Company, "treasury", request with { ClearingAccounts = [Clearing[0]] }));
        fixture.Balances.Lender += 1m;
        Assert.Contains("moved since they were confirmed", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunNettingAsync(Tenant, Company, "treasury", request))).Message);
        Assert.Empty(await service.ListAsync(Tenant, Company, OtherProfile));
    }

    [Fact]
    public async Task TheSameBalanceConfirmedAtTwoDates_IsSettledOnce()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var may = await ConfirmedAsync(fixture, Profile, new(2026, 5, 31));
        var june = await ConfirmedAsync(fixture, Profile);
        var first = await service.ProposeAsync(Tenant, Company, "treasury", Propose(may, 1_000_000m));
        await service.ActAsync(Tenant, Company, "group-controller", first.InstructionId, Approve(first, null));

        Assert.Contains("outstanding settlements", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProposeAsync(Tenant, Company, "treasury", Propose(june, 1_000_000m)))).Message);
        // The store refuses it too, whatever the service saw.
        var forged = first with { InstructionId = Guid.NewGuid(), ConfirmationId = june.ConfirmationId };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Settlements!.AppendInstructionAsync(forged, 0));
    }

    [Fact]
    public async Task TheRemainderOfAPartlySettledBalance_IsSettledAfterItIsConfirmedAgainAtTheSameDate()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var first = await service.ProposeAsync(Tenant, Company, "treasury", Propose(await ConfirmedAsync(fixture, Profile), 600_000m) with { SettlementDate = MonthEnd });
        await service.ActAsync(Tenant, Company, "group-controller", first.InstructionId, Approve(first, null));
        fixture.Balances.Lender = 400_000m;
        fixture.Balances.Borrower = -400_000m;
        fixture.Balances.Posted.Add((LenderBook, IntercompanySettlementRules.DraftId(Tenant, first.InstructionId, IntercompanyBalanceConfirmationPartyDto.PartyOne)));
        fixture.Balances.Posted.Add((BorrowerBook, IntercompanySettlementRules.DraftId(Tenant, first.InstructionId, IntercompanyBalanceConfirmationPartyDto.PartyTwo)));

        var restated = await ConfirmedAsync(fixture, Profile);
        Assert.Equal(first.ConfirmationId, restated.ConfirmationId);
        Assert.Equal(400_000m, (await service.ProposeAsync(Tenant, Company, "treasury", Propose(restated, 400_000m))).Amount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ProposeAsync(Tenant, Company, "treasury", Propose(restated, 0.01m)));
    }

    [Fact]
    public async Task AReusedProposalRequestWithOtherTerms_IsRefused()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(withSettlements: true);
        var service = Settlements(fixture);
        var request = Propose(await ConfirmedAsync(fixture, Profile), 10m);
        await service.ProposeAsync(Tenant, Company, "treasury", request);
        Assert.Contains("different terms", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProposeAsync(Tenant, Company, "treasury", request with { Amount = 20m }))).Message);
    }

    [Fact]
    public async Task ANettingRunWithAForeignFunctionalBook_IsRefusedBeforeAnythingIsRetained()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(approveOtherProfile: true, withSettlements: true);
        var service = Settlements(fixture);
        fixture.Balances.OtherFunctionalCurrency = "EUR";
        foreach (var profile in new[] { Profile, OtherProfile })
        {
            await ConfirmedAsync(fixture, profile);
            var permission = await service.ProposePermissionAsync(Tenant, Company, "treasury", new(Guid.NewGuid(), profile, "Group netting agreement"));
            await service.DecidePermissionAsync(Tenant, Company, "group-controller", permission.PermissionId,
                new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, permission.Version));
        }
        var request = new RunIntercompanyNettingRequest(Guid.NewGuid(), MonthEnd, MonthEnd, [Profile, OtherProfile], Clearing);

        Assert.Contains("not kept in USD", (await Assert.ThrowsAsync<InvalidOperationException>(() => service.PreviewNettingAsync(Tenant, Company, "treasury", request))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunNettingAsync(Tenant, Company, "treasury", request));
        Assert.Empty(await service.ListAsync(Tenant, Company, Profile));
        Assert.Empty(await service.ListAsync(Tenant, Company, OtherProfile));
    }

    [Fact]
    public async Task AnInterruptedNettingRun_IsCompletedOnlyByTheSameRequest()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(approveOtherProfile: true, withSettlements: true);
        var service = Settlements(fixture);
        var confirmed = new Dictionary<Guid, IntercompanyBalanceConfirmationDto>();
        foreach (var profile in new[] { Profile, OtherProfile })
        {
            confirmed[profile] = await ConfirmedAsync(fixture, profile);
            var permission = await service.ProposePermissionAsync(Tenant, Company, "treasury", new(Guid.NewGuid(), profile, "Group netting agreement"));
            await service.DecidePermissionAsync(Tenant, Company, "group-controller", permission.PermissionId,
                new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, permission.Version));
        }
        var request = new RunIntercompanyNettingRequest(Guid.NewGuid(), MonthEnd, MonthEnd, [Profile, OtherProfile], Clearing);
        // The host stopped after retaining the first instruction.
        var runId = IntercompanySettlementRules.NettingRunId(Tenant, request.RequestId);
        await fixture.Settlements!.AppendInstructionAsync(IntercompanySettlementRules.Propose(confirmed[Profile], confirmed[Profile].BalanceDigest,
            Propose(confirmed[Profile], 1_000_000m) with { SettlementDate = MonthEnd, PartyOneOffsetAccountNodeId = "a-netting", PartyTwoOffsetAccountNodeId = "b-netting" },
            [], IntercompanySettlementRules.NettingInstructionId(Tenant, request.RequestId, Profile), Tenant, Company, "treasury", DateTimeOffset.UtcNow, runId), 0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunNettingAsync(Tenant, Company, "treasury", request with { SettlementDate = new(2026, 7, 3) }));
        Assert.Empty(await service.ListAsync(Tenant, Company, OtherProfile));
        Assert.Equal(runId, (await service.RunNettingAsync(Tenant, Company, "treasury", request)).RunId);
        Assert.Single(await service.ListAsync(Tenant, Company, OtherProfile));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunNettingAsync(Tenant, Company, "treasury", request with { SettlementDate = new(2026, 7, 3) }));
    }

    [Fact]
    public async Task AnInterruptedNettingRun_IsNotCompletedWithoutAProfileItAlreadyProposed()
    {
        using var fixture = await IntercompanyBalanceConfirmationFixture.CreateAsync(approveOtherProfile: true, withSettlements: true);
        var service = Settlements(fixture);
        foreach (var profile in new[] { Profile, OtherProfile })
        {
            await ConfirmedAsync(fixture, profile);
            var permission = await service.ProposePermissionAsync(Tenant, Company, "treasury", new(Guid.NewGuid(), profile, "Group netting agreement"));
            await service.DecidePermissionAsync(Tenant, Company, "group-controller", permission.PermissionId,
                new(Guid.NewGuid(), IntercompanyNettingPermissionActionDto.Approve, permission.Version));
        }
        var request = new RunIntercompanyNettingRequest(Guid.NewGuid(), MonthEnd, MonthEnd, [Profile, OtherProfile], Clearing);
        // The first attempt also named a third profile and stopped after proposing its settlement.
        var confirmed = (await fixture.ConfirmationStore.FindAsync(Profile, MonthEnd, Company))!;
        var third = IntercompanySettlementRules.Propose(confirmed, confirmed.BalanceDigest, Propose(confirmed, 1_000_000m), [], Guid.NewGuid(), Tenant, Company,
            "treasury", DateTimeOffset.UtcNow, IntercompanySettlementRules.NettingRunId(Tenant, request.RequestId)) with
        { AccountingArrangementId = Guid.NewGuid() };
        await fixture.Settlements!.AppendInstructionAsync(third, 0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RunNettingAsync(Tenant, Company, "treasury", request));

        Assert.Empty(await service.ListAsync(Tenant, Company, Profile));
        Assert.Empty(await service.ListAsync(Tenant, Company, OtherProfile));
    }

    private static IntercompanySettlementService Settlements(IntercompanyBalanceConfirmationFixture fixture)
        => new(fixture.Settlements!, fixture.Service, fixture.ConfirmationStore);

    private static async Task<IntercompanyBalanceConfirmationDto> ConfirmedAsync(IntercompanyBalanceConfirmationFixture fixture, Guid profile, DateOnly? asOf = null)
    {
        var proposed = await fixture.Service.ProposeAsync(Tenant, Company, "accounting-operations", new(Guid.NewGuid(), profile, asOf ?? MonthEnd));
        var lender = await fixture.Service.ActAsync(Tenant, Company, "lender-controller", proposed.ConfirmationId, Confirm(proposed, IntercompanyBalanceConfirmationPartyDto.PartyOne));
        return await fixture.Service.ActAsync(Tenant, Company, "borrower-controller", proposed.ConfirmationId, Confirm(lender, IntercompanyBalanceConfirmationPartyDto.PartyTwo));
    }

    private static ProposeIntercompanySettlementRequest Propose(IntercompanyBalanceConfirmationDto confirmed, decimal amount)
        => new(Guid.NewGuid(), confirmed.ConfirmationId, confirmed.Version, confirmed.BalanceDigest, amount, "USD", new(2026, 7, 3), "a-cash", "b-cash");

    private static IntercompanySettlementActionRequest Approve(IntercompanySettlementInstructionDto current, IntercompanyBalanceConfirmationPartyDto? party)
        => new(Guid.NewGuid(), IntercompanySettlementActionDto.Approve, party, current.Version);
}
