using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// Two USD facilities share a borrower, security and symbol. All payment counts and allocations
/// come from servicing history, independently of the statement's view of its own attempts.
/// </summary>
public sealed class DirectLendingServicerStatementRemittanceIdentityTests : IAsyncLifetime
{
    private static readonly Guid Term = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Revolver = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Security = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly DateOnly Date = new(2026, 11, 30);
    private static readonly ServicerSourceBinding Source = new(
        "tenant-synthetic", "entity-synthetic", "servicer-binding-1", "SRC-001",
        "fund-synthetic", "cash-synthetic", [Term, Revolver]);
    private readonly InMemoryDirectLendingService _loans = new();
    private readonly InMemoryServicerStatementBatchStore _store = new();

    public async Task InitializeAsync()
    {
        var common = DirectLendingServicerStatementServiceTests.BuildCreateRequest("DL-SHARED", prepaymentPenaltyRate: 0.02m);
        var terms = common.Terms with { SecurityMasterReference = common.Terms.SecurityMasterReference! with { SecurityId = Security } };
        foreach (var (id, name, amount) in new[] { (Term, "Acme Term", 100_000m), (Revolver, "Acme Revolver", 40_000m) })
        {
            await _loans.CreateLoanAsync(common with { LoanId = id, FacilityName = name, Terms = terms });
            await _loans.ActivateLoanAsync(id, new ActivateLoanRequest(common.EffectiveDate));
            await _loans.BookDrawdownAsync(id, new BookDrawdownRequest(amount, common.EffectiveDate, common.EffectiveDate.AddDays(2), $"wire-{id:D}"));
            // At 8% Act/360, twenty days covers two $80 interest allocations even on the smaller facility.
            for (var days = 25; days > 5; days--)
                await _loans.PostDailyAccrualAsync(id, new PostDailyAccrualRequest(Date.AddDays(-days)));
            await _loans.AssessFeeAsync(id, new AssessFeeRequest("Servicer", 30m, Date.AddDays(-2), null));
            await _loans.ChargePrepaymentPenaltyAsync(id, new ChargePrepaymentPenaltyRequest(amount, Date.AddDays(-1), null));
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SeparateDeliveries_SameRowIdAndLegacyDigestOnTwoFacilities_ApplyBothReceipts()
    {
        var service = Service();
        var first = await service.ImportAsync(Request(Payment(Term)));
        var second = await service.ImportAsync(Request(Payment(Revolver, "PAY-B-1")));

        first.BatchId.Should().NotBeEmpty();
        second.BatchId.Should().NotBeEmpty().And.NotBe(first.BatchId);
        var a = first.Preview.Rows.Single();
        var b = second.Preview.Rows.Single();
        a.RowHash.Should().Be(b.RowHash);
        a.Identity!.EventKey.Should().Be("d450741668b3722ad0b3d7c0a0e05e7d016f589cb670a8c17a1d5f8909e1a916");
        b.Identity!.EventKey.Should().Be("74e5a294bc1ea3b79e5e7ff2631daa04af82b1129e999d463d0fceaafea9a20d");
        a.Identity.OwnerId.Should().NotBeNull().And.NotBe(b.Identity.OwnerId!.Value);
        a.Identity.AttributionHash.Should().NotBe(b.Identity.AttributionHash);
        a.Identity.ReportedHash.Should().Be(b.Identity.ReportedHash);
        (await _loans.GetServicerTransactionLinesAsync(first.BatchId)).Should().ContainSingle(line => line.LoanId == Term);
        (await _loans.GetServicerTransactionLinesAsync(second.BatchId)).Should().ContainSingle(line => line.LoanId == Revolver);
        await AssertPaymentsAsync(100_000m, 40_000m, 0);

        (await service.ApplyAsync(first.BatchId, new(["1"]))).AppliedRowCount.Should().Be(1);
        (await service.ApplyAsync(second.BatchId, new([]))).AppliedRowCount.Should().Be(1);

        await AssertPaymentsAsync(99_100m, 39_100m, 2);
        var allocations = (await _loans.GetPaymentAllocationsAsync(Term)).Concat(await _loans.GetPaymentAllocationsAsync(Revolver)).ToArray();
        allocations.Should().HaveCount(8);
        allocations.GroupBy(x => x.TargetType).ToDictionary(g => g.Key, g => g.Sum(x => x.AllocatedAmount))
            .Should().BeEquivalentTo(new Dictionary<string, decimal>
            {
                ["PrincipalOutstanding"] = 1_800m,
                ["InterestAccrued"] = 160m,
                ["FeeBalance"] = 30m,
                ["PenaltyAccrued"] = 10m
            });
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("raw-json")]
    [InlineData("rows")]
    public async Task Retry_AfterApply_ChangingRepresentationAndRowLocatorCannotPostAgain(string format)
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        (await service.ApplyAsync(original.BatchId, new([]))).AppliedRowCount.Should().Be(1);

        var row = Payment(Term) with { RowId = "retry-2", GrossAmount = 1000.00m, RowHash = "forged", RawPayloadJson = "untrusted" };
        var retry = Request(row) with { SourceFileName = "copy", StatementRunId = "rerun", ServicerName = "New display name" };
        retry = format switch
        {
            "csv" => retry with
            {
                Rows = null,
                SourceFormat = "csv",
                RawPayload = "sourceEventId,loanId,securityId,rowId,kind,effectiveDate,settlementDate,currency,applyMode,penaltyAmount,feeAmount,interestAmount,principalAmount,grossAmount\n" +
                    $"PAY-A-1,{Term:D},{Security:D},retry-2,Remittance,2026-11-30,2026-12-01,USD,ApplyMixedPayment,5,15,80,900,1000.00"
            },
            "raw-json" => retry with { Rows = null, RawPayload = JsonSerializer.Serialize(retry.Rows, JsonSerializerOptions.Web) },
            _ => retry
        };

        var restarted = Service();
        var result = await restarted.ImportAsync(retry);
        result.BatchId.Should().BeEmpty();
        result.Preview.Issues.Should().Contain(i => i.IssueCode == "servicer-statement.duplicate-row");
        result.Preview.Rows.Single().Identity!.Disposition.Should().Be("Repeat");
        result.Preview.Rows.Single().Identity!.OwnerId.Should().Be(original.Preview.Rows.Single().Identity!.OwnerId);
        (await restarted.ListBatchesAsync()).Should().ContainSingle();
        (await restarted.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        await AssertPaymentsAsync(99_100m, 40_000m, 1);
    }

    [Fact]
    public async Task TwoIndependentReceiptsForOneLoan_OneCallerCommand_UseDistinctDurableChildCommands()
    {
        var service = Service();
        var caller = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "test", false);
        var imported = await service.ImportAsync(Request(Payment(Term), Payment(Term, "PAY-A-2") with { RowId = "2" }));

        (await service.ApplyAsync(imported.BatchId, new(["1", "2"]), caller)).AppliedRowCount.Should().Be(2);
        (await Service().ApplyAsync(imported.BatchId, new(["2", "1"]), caller)).AppliedRowCount.Should().Be(0);

        var attempts = (await _store.LoadAsync()).Batches.Single().ApplyAttempts;
        attempts.Should().HaveCount(2).And.OnlyContain(a => a.Applied == true && a.CallerCommandId == caller.CommandId);
        attempts.Select(a => a.Claim!.CommandId).Should().OnlyHaveUniqueItems().And.NotContain(caller.CommandId!.Value);
        var events = (await _loans.GetHistoryAsync(Term)).Where(e => e.EventType == "loan.mixed-payment-applied");
        events.Select(e => e.CommandId!.Value).Should().BeEquivalentTo(attempts.Select(a => a.Claim!.CommandId));
        await AssertPaymentsAsync(98_200m, 40_000m, 2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepeatedEventInFile_BothRowsRefusedInEitherOrder(bool conflict, bool reverse)
    {
        var first = Payment(Term) with { ServicerLoanNumber = "T1" };
        var second = Payment(conflict ? Revolver : Term) with { RowId = "2" };
        var result = await Service().ImportAsync(reverse ? Request(second, first) : Request(first, second));

        result.BatchId.Should().BeEmpty();
        result.Preview.ReadyToApplyRowCount.Should().Be(0);
        result.Preview.Rows.Should().HaveCount(2).And.OnlyContain(row =>
            row.Identity!.Disposition == (conflict ? "InFileConflict" : "InFileRepeat"));
        var state = await _store.LoadAsync();
        state.Aliases.Should().BeEmpty();
        state.Batches.Should().BeEmpty();
        state.LoanNumbers.Should().BeEmpty();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Fact]
    public async Task Correction_PreviewDoesNotHold_ImportHoldsThenReviewSupersedesUnappliedRevision()
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var proposal = Request(Payment(Revolver));
        var before = await _store.LoadAsync();
        var preview = await service.PreviewAsync(proposal);
        preview.Rows.Single().Identity!.Disposition.Should().Be("AttributionConflict");
        (await _store.LoadAsync()).Version.Should().Be(before.Version);
        (await service.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(1);

        var held = await service.ImportAsync(proposal);
        held.BatchId.Should().BeEmpty();
        held.ReviewId.Should().NotBeNull();
        var restarted = Service();
        var review = (await restarted.GetReviewAsync(held.ReviewId!.Value))!;
        review.Prior!.LoanId.Should().Be(Term);
        review.Proposed.LoanId.Should().Be(Revolver);
        (await restarted.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(0);
        (await restarted.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        (await restarted.ApplyAsync(original.BatchId, new([]))).RequestedRowCount.Should().Be(0);

        var decision = new ServicerRemittanceReviewRequestDto("AcceptReplacement", review.ExpectedVersion,
            "Signed corrected notice 7", "Reviewed the facility designation.");
        var stale = () => restarted.ReviewAsync(review.ReviewId, decision with { ExpectedVersion = review.ExpectedVersion - 1 }, "ops");
        (await stale.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);
        var revised = (await restarted.ReviewAsync(review.ReviewId, decision, "ops"))!;
        revised.BatchId.Should().NotBeEmpty().And.NotBe(original.BatchId);
        var identity = revised.Preview.Rows.Single().Identity!;
        identity.OwnerId.Should().Be(original.Preview.Rows.Single().Identity!.OwnerId);
        identity.Revision.Should().Be(2);
        (await restarted.GetReviewAsync(review.ReviewId))!.Actor.Should().Be("ops");
        await AssertPaymentsAsync(100_000m, 40_000m, 0);

        (await restarted.ApplyAsync(revised.BatchId, new(["1"]))).AppliedRowCount.Should().Be(1);
        (await restarted.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        var replay = await restarted.ImportAsync(Request(Payment(Term)));
        replay.Preview.Rows.Single().Identity!.Disposition.Should().Be("SupersededReplay");
        await AssertPaymentsAsync(100_000m, 39_100m, 1);
    }

    [Theory]
    [InlineData("target")]
    [InlineData("amount")]
    [InlineData("successor")]
    public async Task AppliedCorrection_NeverReopensACompletedReceipt(string change)
    {
        var service = Service();
        var first = Payment(Term);
        var original = await service.ImportAsync(Request(first));
        (await service.ApplyAsync(original.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        var corrected = change switch
        {
            "target" => Payment(Revolver),
            "amount" => first with { GrossAmount = 1_100m, PrincipalAmount = 1_000m },
            _ => Payment(Revolver, "PAY-NEW") with { CorrectsSourceEventId = first.SourceEventId }
        };

        var result = await service.ImportAsync(Request(corrected));

        result.BatchId.Should().BeEmpty();
        result.Preview.ReadyToApplyRowCount.Should().Be(0);
        result.Preview.Rows.Single().Identity!.Disposition.Should().Be("AppliedCorrection");
        result.Preview.Rows.Single().Identity!.OwnerId.Should().Be(original.Preview.Rows.Single().Identity!.OwnerId);
        (await service.ApplyAsync(original.BatchId, new(["1"], ServicerStatementApplyMode.ApplyPrincipalPayment)))
            .AppliedRowCount.Should().Be(0);
        (await service.ListBatchesAsync()).Should().ContainSingle();
        await AssertPaymentsAsync(99_100m, 40_000m, 1);
    }

    [Fact]
    public async Task MissingEventId_ExternalReferenceAndClientIdentityCannotAuthorizeAReceipt()
    {
        var service = Service();
        var forged = new ServicerRemittanceIdentityDto("New", "arbitrary", "arbitrary", "arbitrary", Guid.NewGuid(), 1);
        foreach (var id in new[] { Term, Revolver })
        {
            var row = Payment(id, null) with { ExternalRef = "payment-1", Identity = forged, Status = ServicerStatementRowStatus.Applied };
            var result = await service.ImportAsync(Request(row));
            result.BatchId.Should().BeEmpty();
            result.Preview.ReadyToApplyRowCount.Should().Be(0);
            result.Preview.Rows.Single().Identity!.Disposition.Should().Be("IdentityReview");
            result.Preview.Rows.Single().Identity!.OwnerId.Should().NotBe(forged.OwnerId!.Value);
        }

        (await service.ListBatchesAsync()).Should().BeEmpty();
        (await _store.LoadAsync()).Aliases.Should().BeEmpty();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Fact]
    public async Task UntrustedSource_CannotAuthorizeAnEventIdBySupplyingIt()
    {
        var service = Service(Source with { StableEventIds = false });
        var result = await service.ImportAsync(Request(Payment(Term)));

        result.BatchId.Should().BeEmpty();
        result.Preview.Rows.Single().Identity!.Disposition.Should().Be("IdentityReview");
        result.Preview.ReadyToApplyRowCount.Should().Be(0);
        (await _store.LoadAsync()).Aliases.Should().BeEmpty();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Fact]
    public async Task WeakSource_SubmittedKnownId_CannotDiscloseOrHoldPriorReceipt()
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var weak = Service(Source with { StableEventIds = false });

        var result = await weak.ImportAsync(Request(Payment(Revolver)));
        var observation = result.Preview.Rows.Single().Identity!;
        observation.Disposition.Should().Be("IdentityReview");
        observation.OwnerId.Should().BeNull();
        observation.PriorEvidenceRoute.Should().BeNull();
        observation.Differences.Should().BeNullOrEmpty();
        (await service.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(1);
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Fact]
    public async Task ConfirmDistinct_IndependentEvidenceCanBeUsedOnce_LinkExistingAddsNoPayment()
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term, null)));
        var review = (await service.GetReviewAsync(original.ReviewId!.Value))!;
        var confirm = new ServicerRemittanceReviewRequestDto("ConfirmDistinct", review.ExpectedVersion,
            "Bank receipt A491", "Verified against the collection account statement.");
        var accepted = (await service.ReviewAsync(review.ReviewId, confirm, "ops"))!;
        accepted.BatchId.Should().NotBeEmpty();
        (await service.ReviewAsync(review.ReviewId, confirm, "ops"))!.BatchId.Should().Be(accepted.BatchId);

        var redelivery = await service.ImportAsync(Request(Payment(Term, null) with { RowId = "renumbered" }));
        var another = (await service.GetReviewAsync(redelivery.ReviewId!.Value))!;
        var reuse = () => service.ReviewAsync(another.ReviewId, confirm with { ExpectedVersion = another.ExpectedVersion }, "ops");
        (await reuse.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code.Should().Be(DirectLendingErrorCode.Conflict);

        var owner = accepted.Preview.Rows.Single().Identity!.OwnerId;
        var link = await service.ReviewAsync(another.ReviewId,
            new("LinkExisting", another.ExpectedVersion, confirm.Evidence, "Same receipt.", owner), "ops");
        link!.BatchId.Should().BeEmpty();
        (await service.GetReviewAsync(another.ReviewId))!.LinkedOwnerId.Should().Be(owner);
        (await service.ListBatchesAsync()).Should().ContainSingle();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
        (await service.ApplyAsync(accepted.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        await AssertPaymentsAsync(99_100m, 40_000m, 1);
    }

    [Fact]
    public async Task LinkedReplacement_HoldsAliasUntilAccepted_RejectsCycle()
    {
        var service = Service();
        var first = await service.ImportAsync(Request(Payment(Term)));
        var successor = Payment(Revolver, "PAY-NEW") with { CorrectsSourceEventId = "PAY-A-1" };
        var held = await service.ImportAsync(Request(successor));
        var review = (await service.GetReviewAsync(held.ReviewId!.Value))!;
        var pendingChain = await service.PreviewAsync(Request(Payment(Term, "PAY-NEXT") with { CorrectsSourceEventId = "PAY-NEW" }));
        pendingChain.Rows.Single().Identity!.Disposition.Should().Be("InvalidPredecessor");

        var revised = (await service.ReviewAsync(review.ReviewId,
            new("AcceptReplacement", review.ExpectedVersion, "Corrected notice 11", "Confirmed successor."), "ops"))!;
        revised.Preview.Rows.Single().Identity!.OwnerId.Should().Be(first.Preview.Rows.Single().Identity!.OwnerId);
        var cycle = await service.ImportAsync(Request(Payment(Term) with { CorrectsSourceEventId = "PAY-NEW" }));
        cycle.Preview.Rows.Single().Identity!.Disposition.Should().Be("InvalidPredecessor");
        (await service.ApplyAsync(first.BatchId, new([]))).AppliedRowCount.Should().Be(0);
        (await service.ApplyAsync(revised.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        (await service.ImportAsync(Request(successor))).Preview.Rows.Single().Identity!.Disposition.Should().Be("Repeat");
        await AssertPaymentsAsync(100_000m, 39_100m, 1);
    }

    [Fact]
    public async Task DuplicatedCorrectionInFile_HoldsKnownOwner()
    {
        var service = Service();
        var first = await service.ImportAsync(Request(Payment(Term)));
        var redirected = Payment(Revolver);
        var result = await service.ImportAsync(Request(redirected, redirected with { RowId = "2" }));

        result.BatchId.Should().BeEmpty();
        result.ReviewId.Should().NotBeNull();
        (await service.GetBatchAsync(first.BatchId))!.ReadyToApplyRowCount.Should().Be(0);
        (await service.ApplyAsync(first.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        (await service.ListBatchesAsync()).Should().ContainSingle();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("cash")]
    [InlineData("loan")]
    [InlineData("invalid")]
    public async Task InvalidOrUnauthorizedCorrection_NeverPlacesAHold(string change)
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var row = Payment(Revolver);
        var rejected = change switch
        {
            "source" => await service.ImportAsync(Request(row) with { SourceAccountId = "unprovisioned" }),
            "cash" => await service.ImportAsync(Request(row with { CashAccountId = "unprovisioned" })),
            "loan" => await Service(Source with { LoanIds = [Term] }).ImportAsync(Request(row)),
            _ => await service.ImportAsync(Request(row with { GrossAmount = -1m }))
        };

        rejected.BatchId.Should().BeEmpty();
        rejected.ReviewId.Should().BeNull();
        rejected.Preview.Issues.Should().Contain(i => i.Severity == "Error");
        (await _store.LoadAsync()).Reviews.Should().BeEmpty();
        (await service.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(1);
        (await service.ApplyAsync(original.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        await AssertPaymentsAsync(99_100m, 40_000m, 1);
    }

    [Fact]
    public async Task ChangedDefaultMode_OnAReadyRow_IsBlockedBeforeAttempt()
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var changed = await service.ApplyAsync(original.BatchId, new(["1"], ServicerStatementApplyMode.ApplyPrincipalPayment));

        changed.AppliedRowCount.Should().Be(0);
        changed.Issues.Should().Contain(i => i.Severity == "Error");
        (await _store.LoadAsync()).Batches.Single().ApplyAttempts.Should().BeEmpty();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Fact]
    public async Task TermsChangedAfterAdmission_BothSelectionsRequireRevalidation()
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var terms = (await _loans.GetLoanAsync(Term))!.CurrentTerms;
        await _loans.AmendTermsAsync(Term, new AmendLoanTermsRequest(terms with { FixedAnnualRate = 0.09m }, "New fixed rate"));

        (await service.ApplyAsync(original.BatchId, new([]))).AppliedRowCount.Should().Be(0);
        (await service.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        (await _store.LoadAsync()).Batches.Single().ApplyAttempts.Should().BeEmpty();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);

        var held = await service.ImportAsync(Request(Payment(Term)));
        held.Preview.Rows.Single().Identity!.Differences.Should().Contain("termsVersion");
        var reviewed = (await service.ReviewAsync(held.ReviewId!.Value,
            new("AcceptReplacement", held.ExpectedVersion!.Value, "Amendment 1", "Confirmed current loan terms."), "ops"))!;
        reviewed.Preview.Rows.Single().Identity!.OwnerId.Should().Be(original.Preview.Rows.Single().Identity!.OwnerId);
        (await service.ApplyAsync(original.BatchId, new(["1"]))).AppliedRowCount.Should().Be(0);
        (await service.ApplyAsync(reviewed.BatchId, new(["1"]))).AppliedRowCount.Should().Be(1);
        await AssertPaymentsAsync(99_100m, 40_000m, 1);
    }

    [Fact]
    public async Task ValidCorrectionInRejectedDelivery_HoldsOriginalWithoutLearningNumbers_RejectRestoresOriginal()
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var correction = Payment(Revolver) with { ServicerLoanNumber = "NEW-REV" };
        var another = Payment(Term, "PAY-A-2") with { RowId = "2", ServicerLoanNumber = "NEW-TERM" };
        var held = await service.ImportAsync(Request(correction, another));

        held.BatchId.Should().BeEmpty();
        held.Preview.ReadyToApplyRowCount.Should().Be(0);
        (await service.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(0);
        (await service.ListBatchesAsync()).Should().ContainSingle();
        (await service.ListServicerLoanNumbersAsync()).Should().BeEmpty();
        (await _store.LoadAsync()).Aliases.Should().ContainSingle();

        var review = (await service.GetReviewAsync(held.ReviewId!.Value))!;
        await service.ReviewAsync(review.ReviewId, new("RejectCorrection", review.ExpectedVersion,
            "Servicer confirmed original term receipt", "Revolver notice withdrawn."), "ops");
        (await service.GetBatchAsync(original.BatchId))!.ReadyToApplyRowCount.Should().Be(1);
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
        (await service.ApplyAsync(original.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        await AssertPaymentsAsync(99_100m, 40_000m, 1);
    }

    [Fact]
    public async Task DanglingOrConflictingPredecessor_DoesNotReassignEitherOwner()
    {
        var service = Service();
        var first = await service.ImportAsync(Request(Payment(Term)));
        var second = await service.ImportAsync(Request(Payment(Revolver, "PAY-B-1")));
        var before = await _store.LoadAsync();
        foreach (var row in new[]
        {
            Payment(Term, "PAY-C-1") with { CorrectsSourceEventId = "DOES-NOT-EXIST" },
            Payment(Term) with { CorrectsSourceEventId = "PAY-B-1" }
        })
        {
            var denied = await service.ImportAsync(Request(row));
            denied.BatchId.Should().BeEmpty();
            denied.Preview.Rows.Single().Identity!.Disposition.Should().Be("InvalidPredecessor");
        }

        (await _store.LoadAsync()).Version.Should().Be(before.Version);
        (await service.GetBatchAsync(first.BatchId))!.ReadyToApplyRowCount.Should().Be(1);
        (await service.GetBatchAsync(second.BatchId))!.ReadyToApplyRowCount.Should().Be(1);
    }

    [Fact]
    public async Task TwoServicesRacingToReserveOneEvent_CreateOneBatchAndOwner()
    {
        var gate = new DelayedCommit(_store);
        var first = Service(store: gate).ImportAsync(Request(Payment(Term)));
        await gate.Arrived;
        var winner = await Service().ImportAsync(Request(Payment(Term)));
        gate.Release();
        var loser = await first;

        winner.BatchId.Should().NotBeEmpty();
        loser.BatchId.Should().BeEmpty();
        loser.Preview.Rows.Single().Identity!.Disposition.Should().Be("Repeat");
        var state = await _store.LoadAsync();
        state.Aliases.Should().ContainSingle();
        state.Batches.Should().ContainSingle().Which.Batch.BatchId.Should().Be(winner.BatchId);
        state.Reservations.Should().BeEmpty();
        await AssertPaymentsAsync(100_000m, 40_000m, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoServices_ConcurrentSelectionsOrCorrection_WinnerFencesStaleAttempt(bool correction)
    {
        var service = Service();
        var original = await service.ImportAsync(Request(Payment(Term)));
        var gate = new DelayedCommit(_store);
        var stale = Service(store: gate).ApplyAsync(original.BatchId, new(["1"]));
        await gate.Arrived;
        if (correction)
            (await service.ImportAsync(Request(Payment(Revolver)))).ReviewId.Should().NotBeNull();
        else
            (await service.ApplyAsync(original.BatchId, new([]))).AppliedRowCount.Should().Be(1);
        gate.Release();

        (await stale).AppliedRowCount.Should().Be(0);
        (await _store.LoadAsync()).Batches.Single().ApplyAttempts.Should().HaveCount(correction ? 0 : 1);
        await AssertPaymentsAsync(correction ? 100_000m : 99_100m, 40_000m, correction ? 0 : 1);
    }

    // Give each service its own process gate. Hold one writer immediately before its first
    // compare-and-swap so the competing writer deterministically advances the shared snapshot.
    private sealed class DelayedCommit(IServicerStatementBatchStore inner) : IServicerStatementBatchStore
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Arrived => _arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        public void Release() => _released.TrySetResult();
        public Task<ServicerStatementState> LoadAsync(CancellationToken ct = default) => inner.LoadAsync(ct);

        public async Task<bool> TryCommitAsync(long expectedVersion, ServicerStatementState next,
            RemittanceReport? report = null, CancellationToken ct = default)
        {
            _arrived.TrySetResult();
            await _released.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return await inner.TryCommitAsync(expectedVersion, next, report, ct);
        }
    }

    private DirectLendingServicerStatementService Service(ServicerSourceBinding? source = null, IServicerStatementBatchStore? store = null)
        => new(_loans, store ?? _store, new ServicerSourcePolicy([source ?? Source]));

    private static ServicerStatementImportRequestDto Request(params ServicerStatementRowDto[] rows)
        => new(ServicerStatementKind.Remittance, "Northwind", Date, "json", "notice.json", null,
            FundAccountId: Source.FundAccountId, CashAccountId: Source.CashAccountId, Rows: rows,
            SourceBindingId: Source.SourceBindingId, SourceAccountId: Source.SourceAccountId);

    private static ServicerStatementRowDto Payment(Guid loan, string? eventId = "PAY-A-1")
        => new(RowId: "1", Kind: ServicerStatementKind.Remittance, RowNumber: 1, Status: ServicerStatementRowStatus.Mapped,
            LoanId: loan, SecurityId: Security, SecuritySymbol: null, ExternalLoanReference: null, ServicerLoanNumber: null,
            BorrowerReference: "Acme Borrower LLC", FundAccountId: Source.FundAccountId, CashAccountId: Source.CashAccountId,
            StatementDate: Date, EffectiveDate: Date, SettlementDate: Date.AddDays(1),
            PrincipalOutstanding: null, InterestAccruedUnpaid: null, FeesAccruedUnpaid: null, PenaltyAccruedUnpaid: null,
            CommitmentAvailable: null, GrossAmount: 1_000m, PrincipalAmount: 900m, InterestAmount: 80m,
            FeeAmount: 15m, PenaltyAmount: 5m, Currency: CurrencyCode.USD, ExternalRef: null, RowHash: "untrusted",
            RawPayloadJson: "", SuggestedApplyMode: ServicerStatementApplyMode.ApplyMixedPayment, SourceEventId: eventId);

    private async Task AssertPaymentsAsync(decimal expectedTerm, decimal expectedRevolver, int expectedPayments)
    {
        (await _loans.GetServicingStateAsync(Term))!.Balances.PrincipalOutstanding.Should().Be(expectedTerm);
        (await _loans.GetServicingStateAsync(Revolver))!.Balances.PrincipalOutstanding.Should().Be(expectedRevolver);
        var events = (await _loans.GetHistoryAsync(Term)).Concat(await _loans.GetHistoryAsync(Revolver))
            .Where(e => e.EventType == "loan.mixed-payment-applied").ToArray();
        events.Should().HaveCount(expectedPayments);
        if (expectedPayments > 0)
            events.Select(e => e.CommandId).Should().NotContainNulls().And.OnlyHaveUniqueItems();
        var cash = (await _loans.GetCashTransactionsAsync(Term)).Concat(await _loans.GetCashTransactionsAsync(Revolver))
            .Where(c => c.TransactionType == "MixedPayment").ToArray();
        cash.Should().HaveCount(expectedPayments);
        cash.Sum(c => c.Amount).Should().Be(expectedPayments * 1_000m);
        cash.Select(c => c.SourceEventId).Should().BeEquivalentTo(events.Select(e => e.EventId));
    }
}
