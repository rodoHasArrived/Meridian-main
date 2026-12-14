using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Generated lot plans: a book holding 100 ACME shares bought at $10 meets an accepted corporate
/// action. The plan is attached to the case as unreviewed evidence; nothing is drafted or posted.
/// </summary>
public sealed class CorporateActionLotPlanProposerTests
{
    private static readonly Guid Acme = Guid.Parse("0b7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a01");
    private static readonly Guid SpinCo = Guid.Parse("0b7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a02");
    private static readonly Guid Book = Guid.Parse("0b7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a03");
    private static readonly Guid Position = Guid.Parse("0b7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a04");
    private static readonly Guid ActionId = Guid.Parse("0b7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a05");
    private static readonly DateOnly ExDate = new(2026, 11, 16);

    [Fact]
    public async Task Split_ProposesAWholeUnitSuccessor_CarryingTheFullBasis_AndAttachesItAsEvidence()
    {
        var fixture = new Fixture(Action(CorporateActionEventTypes.StockSplit, splitRatio: 2m));

        var result = await fixture.Proposer.ProposeAsync(fixture.Case, "preparer@fund");

        result.Outcome.Should().Be(CorporateActionLotPlanProposalResultDto.Attached);
        var line = result.Plan!.Lines.Should().ContainSingle().Subject;
        line.Issues.Should().BeEmpty();
        line.Successors.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            SecurityId = Acme,
            Role = "Successor",
            ProposedLotId = "LOT-1-SPL20261116",
            Quantity = 200m,
            BasisAllocationPercent = 100m,
            FunctionalCostBasis = 1_000m,
        });
        result.Plan.IsComplete.Should().BeTrue();
        result.Plan.HoldingsAsOf.Should().Be(ExDate.AddDays(-1));

        await fixture.Operations.Received(1).AddEvidenceAsync(Arg.Is<AddCorporateActionEvidenceRequestDto>(request =>
            request.EvidenceKind == CorporateActionEvidenceKinds.LotPlanProposal
            && request.EvidenceHash == result.PlanHashSha256
            && request.IdempotencyKey.EndsWith(result.PlanHashSha256!)
            && request.ExpectedVersion == fixture.Case.Version
            && request.Actor == "preparer@fund"
            && CorporateActionEvidenceKinds.IsTrustedReference(request.EvidenceReference)
            && request.Metadata!.Value.GetProperty("lines").GetArrayLength() == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SpinOff_KeepsTheParent_ProposesTheChild_AndLeavesTheAllocationToTheReviewer()
    {
        var fixture = new Fixture(Action(CorporateActionEventTypes.SpinOff, distributionRatio: 0.25m, newSecurityId: SpinCo));

        var plan = (await fixture.Proposer.BuildAsync(fixture.Case)).Plan!;

        var line = plan.Lines.Should().ContainSingle().Subject;
        line.Successors.Select(static successor => (successor.SecurityId, successor.Role, successor.Quantity))
            .Should().Equal((Acme, "Successor", 100m), (SpinCo, "Child", 25m));
        line.Successors.Should().OnlyContain(static successor => successor.BasisAllocationPercent == null);
        line.Issues.Should().ContainSingle().Which.Should().Contain("allocation");
        plan.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task FractionalSplit_IsFlaggedForCashInLieu()
    {
        var fixture = new Fixture(Action(CorporateActionEventTypes.StockSplit, splitRatio: 1.5m), openQuantity: 101m);

        var line = (await fixture.Proposer.BuildAsync(fixture.Case)).Plan!.Lines.Single();

        line.Successors.Single().Quantity.Should().Be(151.5m);
        line.Issues.Should().ContainSingle().Which.Should().Contain("cash in lieu");
    }

    [Fact]
    public async Task NonLotAction_IsNotApplicable_AndAttachesNothing()
    {
        var fixture = new Fixture(Action(CorporateActionEventTypes.Dividend));

        var result = await fixture.Proposer.ProposeAsync(fixture.Case, "preparer@fund");

        result.Outcome.Should().Be(CorporateActionLotPlanProposalResultDto.NotApplicable);
        fixture.Operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task ApprovedCase_IsNotApplicable()
    {
        var fixture = new Fixture(Action(CorporateActionEventTypes.StockSplit, splitRatio: 2m), state: CorporateActionCaseStates.Approved);

        var result = await fixture.Proposer.ProposeAsync(fixture.Case, "preparer@fund");

        result.Outcome.Should().Be(CorporateActionLotPlanProposalResultDto.NotApplicable);
        result.Reason.Should().Contain("Approved");
    }

    [Fact]
    public async Task SamePlanProposedAgain_ReportsAlreadyAttached()
    {
        var fixture = new Fixture(Action(CorporateActionEventTypes.StockSplit, splitRatio: 2m));
        fixture.Operations.AddEvidenceAsync(Arg.Any<AddCorporateActionEvidenceRequestDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new CorporateActionIdempotencyConflictException(fixture.Case.CaseId, "lot-plan"));

        var result = await fixture.Proposer.ProposeAsync(fixture.Case, "preparer@fund");

        result.Outcome.Should().Be(CorporateActionLotPlanProposalResultDto.AlreadyAttached);
    }

    private static CorporateActionDto Action(
        string eventType,
        decimal? splitRatio = null,
        decimal? distributionRatio = null,
        Guid? newSecurityId = null) =>
        new(ActionId, Acme, eventType, ExDate, PayDate: null, DividendPerShare: eventType == CorporateActionEventTypes.Dividend ? 0.5m : null,
            Currency: "USD", SplitRatio: splitRatio, NewSecurityId: newSecurityId, DistributionRatio: distributionRatio,
            AcquirerSecurityId: null, ExchangeRatio: null, SubscriptionPricePerShare: null, RightsPerShare: null);

    private sealed class Fixture
    {
        public ICorporateActionOperationsService Operations { get; } = Substitute.For<ICorporateActionOperationsService>();
        public CorporateActionProcessingCaseDto Case { get; }
        public CorporateActionLotPlanProposer Proposer { get; }

        public Fixture(CorporateActionDto action, decimal openQuantity = 100m, string state = CorporateActionCaseStates.TermsConfirmed)
        {
            var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
            Case = new CorporateActionProcessingCaseDto(Guid.NewGuid(), Guid.NewGuid(), ActionId, Acme,
                new CorporateActionCaseScopeDto("tenant", "company", LedgerBookId: Book.ToString()),
                state, 4, null, null, null, "ingest", now, "ingest", now);

            var corporateActions = Substitute.For<ISecurityCorporateActionsQueryService>();
            corporateActions.GetCorporateActionsAsync(Acme, Arg.Any<CancellationToken>()).Returns([action]);

            var book = new AccountingBookContextDto(Book, "fund-1", Guid.NewGuid(), FundStructureNodeKindDto.Fund,
                "Fund", "USD", default, "policy", "v1");
            var positions = Substitute.For<IInstrumentPositionProjectionStore>();
            positions.GetAsOfAsync(Acme, Book, ExDate.AddDays(-1), Arg.Any<CancellationToken>()).Returns(
                new InstrumentPositionProjectionSnapshot(Acme, [],
                    [new BookPositionDto(Position, Acme, Guid.NewGuid(), book, BookPositionSides.Long, "Active", new DateOnly(2026, 1, 5), Version: 3)],
                    [], []));

            var acquired = new DateOnly(2026, 1, 5);
            var basis = openQuantity * 10m;
            var lotRecordId = Guid.NewGuid();
            var evidence = new RetainedEvidenceIdentityDto("acquisition-evidence", "evidence://synthetic/acquisition", new string('a', 64),
                "Synthetic", "fill-1", "Accepted", "synthetic-source-validation", now,
                acquired, 1, now, "synthetic-source-validation", "OpenLotAcquisition", lotRecordId.ToString("D"));
            var lot = new LedgerTaxLotRecord(lotRecordId, Book, new LedgerAccount("Investments", LedgerAccountType.Asset, Symbol: "ACME"),
                "LOT-1", acquired, openQuantity, openQuantity, 10m, "USD", now, now, Version: 2, SecurityId: Acme, BookPositionId: Position,
                Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1m, basis, basis, acquired, null, [evidence]));
            var lots = Substitute.For<ILedgerJournalStore>();
            lots.ListOpenTaxLotsByAssetScopeAsync(Book, Acme, Position, ExDate.AddDays(-1), Arg.Any<CancellationToken>())
                .Returns([lot]);

            Operations.AddEvidenceAsync(Arg.Any<AddCorporateActionEvidenceRequestDto>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<AddCorporateActionEvidenceRequestDto>();
                    var evidence = new CorporateActionEvidenceDto(Guid.NewGuid(), Case.CaseId, request.EvidenceKind, request.EvidenceReference,
                        request.EvidenceHash, request.Description, request.Metadata, Case.Version + 1, request.Actor, now);
                    return new CorporateActionEvidenceMutationResultDto(Case with { Version = Case.Version + 1 }, evidence, false);
                });
            Proposer = new CorporateActionLotPlanProposer(Operations, corporateActions, positions, lots, new FixedTimeProvider(now));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
