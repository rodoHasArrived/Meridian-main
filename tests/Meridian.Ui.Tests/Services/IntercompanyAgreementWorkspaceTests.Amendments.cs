using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Services.Services.Accounting;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Desktop parity for the amendment workflow (ADR-036): an expiring finding opens a pre-filled amendment draft, the
/// approved version is the default re-pin target, a retried re-pin keeps its identity, and the tenant horizon needs a
/// separate approver. Synthetic loan only; nothing here approves legal terms or accounting configuration.
/// </summary>
public sealed partial class IntercompanyAgreementWorkspaceTests
{
    [Fact]
    public async Task AnExpiringFinding_OpensAPrefilledAmendmentDraft_WithoutSavingIt()
    {
        var client = new AmendmentClient();
        var view = new IntercompanyAgreementWorkspace(client) { LedgerBook = Guid.NewGuid().ToString("D") };
        view.SelectedObligationFinding = new("intercompany.agreement.expiring", "Warning", "Operating loan legal coverage ends on 2026-12-01.",
            AgreementId: client.Detail.AgreementId, AgreementVersion: 2);

        await view.StartAmendmentFromFindingCommand.ExecuteAsync(null);

        Assert.True(view.IsEditing);
        Assert.Equal(nameof(IntercompanyAgreementActionDto.Amend), view.EditorAction);
        Assert.Equal("Operating loan", view.Name);
        Assert.Equal("2", view.RepinAgreementVersion);
        Assert.Empty(client.Repins);
    }

    [Fact]
    public async Task ReDraftingAfterAnUnconfirmedAttempt_ReusesTheSameRequestIdentity()
    {
        var client = new AmendmentClient { FailFirstRepin = true };
        var view = new IntercompanyAgreementWorkspace(client);
        view.SelectedObligationFinding = new("intercompany.agreement.expiring", "Warning", "Expiring", AgreementId: client.Detail.AgreementId);
        await view.InspectObligationAgreementCommand.ExecuteAsync(null);
        view.RepinReason = "July rate amendment";

        await view.DraftProfileRepinsCommand.ExecuteAsync(null);
        await view.DraftProfileRepinsCommand.ExecuteAsync(null);

        Assert.Equal(2, client.Repins.Count);
        Assert.Equal(client.Repins[0].RequestId, client.Repins[1].RequestId);
        Assert.Equal(2, client.Repins[1].AgreementVersion);
        Assert.Equal("Drafted", Assert.Single(view.RepinOutcomes).Outcome);
        Assert.Contains("ready for accounting review", view.RepinStatus);
    }

    [Fact]
    public async Task TheTenantHorizon_IsLoadedAsTheDefault_AndAPendingChangeOffersOnlyReview()
    {
        var client = new AmendmentClient();
        var view = new IntercompanyAgreementWorkspace(client);

        await view.LoadTenantHorizonCommand.ExecuteAsync(null);

        Assert.Equal(60, view.ExpiryHorizonDays);
        Assert.NotNull(view.PendingHorizon);
        Assert.False(view.ProposeHorizonCommand.CanExecute(null));
        Assert.True(view.ApproveHorizonCommand.CanExecute(null));
        Assert.False(view.RejectHorizonCommand.CanExecute(null));
        Assert.Contains("Someone else must approve it", view.HorizonStatus);
    }

    private sealed class AmendmentClient : IWorkstationIntercompanyAgreementApiClient
    {
        public AmendmentClient()
        {
            var terms = new IntercompanyAgreementDraftDto("IC-LOAN", "Operating loan", Guid.NewGuid(), "Lender", Guid.NewGuid(), "Borrower",
                IntercompanyAgreementTypeDto.Loan, "USD", new(2026, 1, 1), Terms: new(FixedAnnualRate: 0.05m));
            var at = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
            var first = new IntercompanyAgreementRevisionDto(Guid.NewGuid(), 1, null, null, IntercompanyAgreementActionDto.Activate, terms, Guid.NewGuid(),
                "hash-1", ["author"], "author", "reviewer", at, "Approved");
            var second = first with
            {
                AgreementVersion = 2,
                Action = IntercompanyAgreementActionDto.Amend,
                PayloadHash = "hash-2",
                Terms = terms with { Action = IntercompanyAgreementActionDto.Amend, EffectiveFrom = new(2026, 7, 1) }
            };
            Detail = new(first.AgreementId, 5, terms.Code, terms.Name, terms.PartyOneId, terms.PartyOneRole, terms.PartyTwoId, terms.PartyTwoRole,
                terms.AgreementType, terms.Currency, DateOnly.FromDateTime(DateTime.UtcNow), IntercompanyAgreementStatusDto.Active, 2, second, [], [first, second], [],
                new(false, false, false, false, false, true, true));
        }

        public IntercompanyAgreementDetailDto Detail { get; }
        public bool FailFirstRepin { get; set; }
        public List<DraftIntercompanyProfileRepinsRequest> Repins { get; } = [];

        public Task<ApiResponse<IntercompanyAgreementListDto>> ListAsync(IntercompanyAgreementQueryDto query, CancellationToken ct = default)
            => Task.FromResult(ApiResponse<IntercompanyAgreementListDto>.Ok(new([Detail], null)));
        public Task<ApiResponse<IntercompanyAgreementDetailDto>> GetAsync(Guid agreementId, DateOnly asOf, CancellationToken ct = default)
            => Task.FromResult(ApiResponse<IntercompanyAgreementDetailDto>.Ok(Detail));
        public Task<ApiResponse<IntercompanyAgreementJournalLinesDto>> GetJournalLinesAsync(Guid agreementId, Guid ledgerBookId, DateOnly asOf, string? cursor = null, CancellationToken ct = default)
            => Task.FromResult(ApiResponse<IntercompanyAgreementJournalLinesDto>.Fail("Ledger unavailable", 503));
        public Task<ApiResponse<IntercompanyAgreementCommandResultDto>> ExecuteAsync(string action, IntercompanyAgreementCommandDto command, CancellationToken ct = default)
            => Task.FromResult(ApiResponse<IntercompanyAgreementCommandResultDto>.Fail("Not used", 503));

        public Task<ApiResponse<IntercompanyProfileRepinResultDto>> DraftProfileRepinsAsync(Guid agreementId, DraftIntercompanyProfileRepinsRequest request, CancellationToken ct = default)
        {
            Repins.Add(request);
            if (FailFirstRepin && Repins.Count == 1)
                return Task.FromResult(ApiResponse<IntercompanyProfileRepinResultDto>.Fail("Service unreachable", 0, true));
            return Task.FromResult(ApiResponse<IntercompanyProfileRepinResultDto>.Ok(new(agreementId, request.AgreementVersion, "hash-2", new(2026, 7, 1), null,
                [new(Guid.NewGuid(), "LOAN-PRINCIPAL", IntercompanyAccountingTemplateKindDto.Loan, "Drafted", "Draft revision 2 pins version 2.", PreviousAgreementVersion: 1)])));
        }

        public Task<ApiResponse<IntercompanyObligationHorizonDto>> GetObligationHorizonAsync(CancellationToken ct = default)
            => Task.FromResult(ApiResponse<IntercompanyObligationHorizonDto>.Ok(new(60, Guid.NewGuid(), 2,
                [new(Guid.NewGuid(), "tenant-a", "company-a", 90, 1, IntercompanyObligationHorizonStatusDto.Proposed, null,
                    [new(Guid.NewGuid(), Guid.NewGuid(), IntercompanyObligationHorizonActionDto.Propose, "controller-a", DateTimeOffset.UnixEpoch, "Annual renewals")])])));
    }
}
