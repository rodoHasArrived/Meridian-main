using Meridian.Contracts.Ledger;
using Meridian.Ui.Services;
using Meridian.Ui.Services.Services.Accounting;

namespace Meridian.Ui.Tests.Services;

public sealed partial class WorkstationIntercompanyAgreementApiClientTests
{
    private static readonly Guid SettlementId = Guid.Parse("f1111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task SettlementActionsPostToTheInstruction_AndReadExactDecimalStrings()
    {
        var request = new IntercompanySettlementActionRequest(Guid.Parse("e2222222-2222-2222-2222-222222222222"), IntercompanySettlementActionDto.Approve,
            IntercompanyBalanceConfirmationPartyDto.PartyOne, 1);
        var recordsRequest = true;
        using var api = new ApiClientService(new Factory((message, _) =>
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal($"/api/ledger/intercompany/settlements/{SettlementId:D}/actions", message.RequestUri!.AbsolutePath);
            var requestId = recordsRequest ? request.RequestId : Guid.NewGuid();
            var drafts = $$"""{"instructionId":"{{SettlementId:D}}","drafts":[],"skipped":["Party two: the book belongs to another company, which prepares its own draft."]}""";
            return ConfirmationResponse("{\"instruction\":" + InstructionJson(requestId) + ",\"drafts\":" + drafts + "}");
        }));
        var client = new WorkstationIntercompanyAgreementApiClient(api);

        var response = await client.ActOnSettlementAsync(SettlementId, request);
        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal((12_345_678_901_234_567.89m, 400_000.10m), (response.Data!.Instruction.ConfirmedAmount, response.Data.Instruction.Amount));
        Assert.Single(response.Data.Drafts!.Skipped);

        recordsRequest = false;
        Assert.Contains("does not record this request", (await client.ActOnSettlementAsync(SettlementId, request)).ErrorMessage);
    }

    private static string InstructionJson(Guid requestId)
        => $$"""
        {"instructionId":"{{SettlementId:D}}","tenantId":"tenant-a","companyId":"company-a","accountingArrangementId":"c1111111-1111-1111-1111-111111111111",
         "intercompanyAgreementId":"cc111111-1111-1111-1111-111111111111","confirmationId":"d1111111-1111-1111-1111-111111111111","confirmationVersion":3,
         "confirmationBalanceDigest":"digest-1","asOf":"2026-06-30","settlementDate":"2026-07-03","currency":"USD","amount":"400000.10",
         "confirmedAmount":"12345678901234567.89",
         "partyOne":{"entityId":"a1111111-1111-1111-1111-111111111111","ledgerBookId":"{{ConfirmationBook:D}}","role":"Receivable","confirmedSignedBalance":"12345678901234567.89","confirmedSideDigest":"one","offsetAccountNodeId":"a-cash"},
         "partyTwo":{"entityId":"b1111111-1111-1111-1111-111111111111","ledgerBookId":"{{ConfirmationCounterpartyBook:D}}","role":"Payable","confirmedSignedBalance":"-12345678901234567.89","confirmedSideDigest":"two","offsetAccountNodeId":null},
         "version":2,"status":"ApprovedByPartyOne",
         "events":[{"eventId":"e1111111-1111-1111-1111-111111111111","requestId":"{{requestId:D}}","action":"Approve","party":"PartyOne","actor":"lender-controller","recordedAt":"2026-07-02T09:00:00Z","reason":null}]}
        """;
}
