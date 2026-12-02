using FluentAssertions;
using Meridian.Contracts.Banking;
using Meridian.FinancialOperations.Banking;
using Xunit;

namespace Meridian.Tests.FinancialOperations.Banking;

/// <summary>
/// Scenario coverage for payment maker-checker (#3885) at the service boundary. The failure modes
/// under guard: the initiator approving their own wire by changing the case or padding of their
/// login, an approval that carries no reason or an unbounded one, and a refused approval leaving the
/// payment anywhere other than Pending for the next reviewer.
/// </summary>
public sealed class PaymentMakerCheckerScenarioTests
{
    private static readonly Guid FundEntity = Guid.Parse("3f6c2b19-8a47-4d0e-9b25-71c4e0a9d812");
    private static readonly DateOnly ValueDate = new(2026, 12, 2);

    private static InitiatePaymentRequest VendorWire(decimal amount, string? initiatedBy) =>
        new(amount, ValueDate, "INV-2026-1187", "Fund administrator quarterly fee", "USD")
        {
            BoundInitiatedBy = initiatedBy
        };

    [Theory]
    [InlineData("treasury.ops", "treasury.ops")]
    [InlineData("treasury.ops", "Treasury.Ops")]
    [InlineData("  treasury.ops  ", "TREASURY.OPS")]
    [InlineData("treasury.ops", "  treasury.ops\t")]
    public async Task Initiator_CannotApprove_UnderAnyCaseOrPaddingOfTheirLogin(string initiator, string approver)
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(48_250.00m, initiator));

        var act = () => service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("Matched to administrator invoice INV-2026-1187.", approver));

        var refusal = await act.Should().ThrowAsync<BankingSeparationException>();
        refusal.Which.Message.Should().Be(PaymentApproverSeparation.SelfApprovalRefusal);
        var retained = await service.GetPaymentAsync(pending.PendingPaymentId);
        retained!.Status.Should().Be(PaymentApprovalStatus.Pending, "a refused self-approval must leave the wire for a second operator");
        retained.ReviewedBy.Should().BeNull();
        retained.ReviewNotes.Should().BeNull();
        retained.ReviewedAt.Should().BeNull();
    }

    [Fact]
    public async Task InitiatorIsRetainedTrimmed_AndTheSeparationResultUsesTheSameRule()
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(12_000m, "  ap.clerk  "));

        pending.InitiatedBy.Should().Be("ap.clerk");
        PaymentApproverSeparation.For(pending, "AP.Clerk").Should().Be(
            new PaymentApproverSeparationDto(false, PaymentApproverSeparation.SelfApprovalRefusal, "AP.Clerk"));
        PaymentApproverSeparation.For(pending, "controller").Should().Be(
            new PaymentApproverSeparationDto(true, null, "controller"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankBoundInitiator_IsRetainedAsUnknown_AndStaysApprovable(string? boundInitiator)
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(900m, boundInitiator));

        pending.InitiatedBy.Should().BeNull("a blank login is not an initiator identity");
        PaymentApproverSeparation.For(pending, "controller").CanApprove.Should().BeTrue();

        var approved = await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("Legacy intent reviewed against the bank instruction.", "controller"));

        approved!.Status.Should().Be(PaymentApprovalStatus.Approved);
        approved.InitiatedBy.Should().BeNull();
    }

    [Fact]
    public async Task RefusedSelfApproval_ThenAnIndependentController_ApprovesAndTheReceiptKeepsBothOperators()
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(250_000m, "ap.clerk"));

        await FluentActions.Awaiting(() => service.ApprovePaymentAsync(
                pending.PendingPaymentId,
                new ApprovePaymentRequest("Urgent, approving myself.", "AP.CLERK")))
            .Should().ThrowAsync<BankingSeparationException>();

        var approved = await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("  Call-back to the administrator confirmed account details.  ", "controller"));

        approved!.Status.Should().Be(PaymentApprovalStatus.Approved);
        approved.InitiatedBy.Should().Be("ap.clerk");
        approved.ReviewedBy.Should().Be("controller");
        approved.ReviewNotes.Should().Be("Call-back to the administrator confirmed account details.");
        approved.Amount.Should().Be(250_000m);
        approved.Currency.Should().Be("USD");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t\n ")]
    public async Task ApprovalWithoutNotes_IsRefusedAsInvalidInput_AndThePaymentStaysPending(string? notes)
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(7_500m, "ap.clerk"));

        var act = () => service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest(notes, "controller"));

        var refusal = await act.Should().ThrowAsync<BankingException>();
        refusal.Which.Should().NotBeOfType<BankingSeparationException>("a missing reason is invalid input, not a separation breach");
        refusal.Which.Message.Should().Be("Payment approval requires the approver's notes.");
        (await service.GetPaymentAsync(pending.PendingPaymentId))!.Status.Should().Be(PaymentApprovalStatus.Pending);
    }

    [Fact]
    public async Task ApprovalNotes_AtTheLimitAreAccepted_EvenWhenPaddedBeyondIt()
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(3_100m, "ap.clerk"));
        var atLimit = new string('n', PaymentApproverSeparation.MaximumApprovalNotesLength);

        var approved = await service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("   " + atLimit + "   ", "controller"));

        approved!.ReviewNotes.Should().Be(atLimit, "the limit applies to the reason, not to surrounding whitespace");
    }

    [Fact]
    public async Task ApprovalNotes_OneCharacterOverTheLimit_AreRefused()
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(3_100m, "ap.clerk"));
        var overLimit = new string('n', PaymentApproverSeparation.MaximumApprovalNotesLength + 1);

        var act = () => service.ApprovePaymentAsync(pending.PendingPaymentId, new ApprovePaymentRequest(overLimit, "controller"));

        (await act.Should().ThrowAsync<BankingException>()).Which.Message
            .Should().Contain($"{PaymentApproverSeparation.MaximumApprovalNotesLength} characters or fewer");
        (await service.GetPaymentAsync(pending.PendingPaymentId))!.Status.Should().Be(PaymentApprovalStatus.Pending);
    }

    [Fact]
    public async Task CancelledApproval_DoesNotChangeThePayment()
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(1_000m, "ap.clerk"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => service.ApprovePaymentAsync(
            pending.PendingPaymentId,
            new ApprovePaymentRequest("Reviewed.", "controller"),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await service.GetPaymentAsync(pending.PendingPaymentId))!.Status.Should().Be(PaymentApprovalStatus.Pending);
    }

    [Fact]
    public async Task TwoIndependentControllersRacing_ExactlyOneApprovalIsRecorded()
    {
        var service = new InMemoryBankingService();
        var pending = await service.InitiatePaymentAsync(FundEntity, VendorWire(64_000m, "ap.clerk"));
        var approvers = Enumerable.Range(1, 8).Select(i => $"controller-{i}").ToArray();
        using var start = new ManualResetEventSlim(false);

        var attempts = approvers.Select(approver => Task.Run(async () =>
        {
            start.Wait();
            try
            {
                var result = await service.ApprovePaymentAsync(
                    pending.PendingPaymentId,
                    new ApprovePaymentRequest($"Reviewed by {approver}.", approver));
                return (Approver: approver, Approved: result is not null, Conflict: false);
            }
            catch (BankingConflictException)
            {
                return (Approver: approver, Approved: false, Conflict: true);
            }
        })).ToArray();
        start.Set();
        var outcomes = await Task.WhenAll(attempts);

        outcomes.Count(outcome => outcome.Approved).Should().Be(1);
        outcomes.Count(outcome => outcome.Conflict).Should().Be(approvers.Length - 1);
        var winner = outcomes.Single(outcome => outcome.Approved).Approver;
        var retained = await service.GetPaymentAsync(pending.PendingPaymentId);
        retained!.ReviewedBy.Should().Be(winner);
        retained.ReviewNotes.Should().Be($"Reviewed by {winner}.");
    }
}
