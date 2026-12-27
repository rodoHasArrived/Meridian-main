using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Services.Services.Accounting;

namespace Meridian.Ui.Tests.Services;

/// <summary>Desktop settlement of a confirmed balance (ADR-039) over synthetic shared-API responses; no WPF runtime is involved.</summary>
public sealed partial class IntercompanyBalanceConfirmationWorkspaceTests
{
    [Fact]
    public async Task ASettlementIsProposedOnlyForAConfirmedBalance_WithTheExactAmountVersionAndDigest()
    {
        var client = new Client { Status = IntercompanyBalanceConfirmationStatusDto.Confirmed };
        using var view = await LoadAsync(client);
        view.SelectedConfirmation = view.Confirmations.Single();
        Assert.False(view.ProposeSettlementCommand.CanExecute(null));

        view.SettlementAmount = "400000.10";
        Assert.False(view.ProposeSettlementCommand.CanExecute(null));
        view.SettlementPartyOneOffset = " a-cash ";
        Assert.True(view.ProposeSettlementCommand.CanExecute(null));
        await view.ProposeSettlementCommand.ExecuteAsync(null);

        var proposal = Assert.Single(client.SettlementProposals);
        Assert.Equal((ConfirmationId, 1L, "digest-1", 400_000.10m, "USD", MonthEnd, "a-cash", (string?)null),
            (proposal.ConfirmationId, proposal.ExpectedConfirmationVersion, proposal.ExpectedBalanceDigest, proposal.Amount, proposal.Currency,
                proposal.SettlementDate, proposal.PartyOneOffsetAccountNodeId, proposal.PartyTwoOffsetAccountNodeId));
        Assert.Equal("400000.10 USD of 12345678901234567.89", Assert.Single(view.Settlements).Amount);
        Assert.Contains("nothing was posted", view.StatusText);
    }

    [Fact]
    public async Task ApprovalNamesOnlyThisBooksSide_AndReportsTheDraftsWithoutPosting()
    {
        var client = new Client { Status = IntercompanyBalanceConfirmationStatusDto.Confirmed, SettlementStatus = IntercompanySettlementStatusDto.ApprovedByPartyTwo };
        using var view = await LoadAsync(client);
        view.SelectedConfirmation = view.Confirmations.Single();
        await view.LoadSettlementsCommand.ExecuteAsync(null);
        view.SelectedSettlement = view.Settlements.Single();
        Assert.False(view.RejectSettlementCommand.CanExecute(null));

        await view.ApproveSettlementCommand.ExecuteAsync(null);

        var (_, request) = Assert.Single(client.SettlementActions);
        Assert.Equal((IntercompanySettlementActionDto.Approve, (IntercompanyBalanceConfirmationPartyDto?)IntercompanyBalanceConfirmationPartyDto.PartyOne, 2L),
            (request.Action, request.Party, request.ExpectedVersion));
        Assert.Contains("Drafts in journal review: party one journal", view.StatusText);
        Assert.Contains("Nothing was posted.", view.StatusText);
    }

    [Fact]
    public async Task AnApprovedSettlementIsCancelledOnlyWithAReason()
    {
        var client = new Client { Status = IntercompanyBalanceConfirmationStatusDto.Confirmed, SettlementStatus = IntercompanySettlementStatusDto.Approved };
        using var view = await LoadAsync(client);
        view.SelectedConfirmation = view.Confirmations.Single();
        await view.LoadSettlementsCommand.ExecuteAsync(null);
        view.SelectedSettlement = view.Settlements.Single();
        Assert.False(view.CancelSettlementCommand.CanExecute(null));
        view.SettlementReason = "Paid outside the group";

        await view.CancelSettlementCommand.ExecuteAsync(null);

        var (_, request) = Assert.Single(client.SettlementActions);
        Assert.Equal((IntercompanySettlementActionDto.Cancel, (IntercompanyBalanceConfirmationPartyDto?)null, "Paid outside the group"), (request.Action, request.Party, request.Reason));
        Assert.Contains("cancelled", view.StatusText);
    }

    private sealed partial class Client
    {
        public IntercompanySettlementStatusDto? SettlementStatus { get; set; }
        public List<ProposeIntercompanySettlementRequest> SettlementProposals { get; } = [];
        public List<(Guid Id, IntercompanySettlementActionRequest Request)> SettlementActions { get; } = [];

        public Task<ApiResponse<IReadOnlyList<IntercompanySettlementInstructionDto>>> GetSettlementsAsync(Guid accountingArrangementId, CancellationToken ct = default)
            => Task.FromResult(ApiResponse<IReadOnlyList<IntercompanySettlementInstructionDto>>.Ok(SettlementStatus is { } status ? [Instruction(status)] : []));

        public Task<ApiResponse<IntercompanySettlementInstructionDto>> ProposeSettlementAsync(ProposeIntercompanySettlementRequest request, CancellationToken ct = default)
        {
            SettlementProposals.Add(request);
            SettlementStatus = IntercompanySettlementStatusDto.Proposed;
            return Task.FromResult(ApiResponse<IntercompanySettlementInstructionDto>.Ok(Instruction(IntercompanySettlementStatusDto.Proposed) with { Amount = request.Amount }));
        }

        public Task<ApiResponse<IntercompanySettlementActionResultDto>> ActOnSettlementAsync(Guid instructionId, IntercompanySettlementActionRequest request, CancellationToken ct = default)
        {
            SettlementActions.Add((instructionId, request));
            SettlementStatus = IntercompanySettlementStatusDto.Approved;
            return Task.FromResult(ApiResponse<IntercompanySettlementActionResultDto>.Ok(new(Instruction(IntercompanySettlementStatusDto.Approved),
                new(instructionId, [new(IntercompanyBalanceConfirmationPartyDto.PartyOne, LenderBook, Guid.NewGuid(), false)], []))));
        }

        private static IntercompanySettlementInstructionDto Instruction(IntercompanySettlementStatusDto status)
        {
            static IntercompanySettlementSideDto Side(Guid book, IntercompanyAccountRoleDto role, decimal amount)
                => new(Guid.NewGuid(), book, role, amount, "side", null);
            return new(Guid.Parse("f1111111-1111-1111-1111-111111111111"), "tenant-a", "company-a", Profile, Guid.NewGuid(), ConfirmationId, 1, "digest-1",
                MonthEnd, MonthEnd, "USD", 400_000.10m, 12_345_678_901_234_567.89m,
                Side(LenderBook, IntercompanyAccountRoleDto.Receivable, 12_345_678_901_234_567.89m),
                Side(BorrowerBook, IntercompanyAccountRoleDto.Payable, -12_345_678_901_234_567.89m),
                status == IntercompanySettlementStatusDto.Proposed ? 1 : 2, status,
                [new(Guid.NewGuid(), Guid.NewGuid(), IntercompanySettlementActionDto.Propose, null, "treasury", DateTimeOffset.UnixEpoch, null)]);
        }
    }
}
