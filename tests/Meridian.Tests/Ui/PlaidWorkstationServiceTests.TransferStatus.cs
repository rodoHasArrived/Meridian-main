using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Plaid;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace Meridian.Tests.Ui;

public sealed partial class PlaidWorkstationServiceTests
{
    [Theory]
    [InlineData("pending", PlaidTransferStateDto.Pending, true)]
    [InlineData("posted", PlaidTransferStateDto.Posted, true)]
    [InlineData("settled", PlaidTransferStateDto.Settled, true)]
    [InlineData("funds_available", PlaidTransferStateDto.FundsAvailable, true)]
    [InlineData("returned", PlaidTransferStateDto.Returned, false)]
    [InlineData("failed", PlaidTransferStateDto.Failed, false)]
    [InlineData("cancelled", PlaidTransferStateDto.Cancelled, false)]
    [InlineData("Under_Review", PlaidTransferStateDto.UnknownProviderStatus, true)]
    public async Task RefreshTransfer_RetainsEachStatusAndNeverReleasesThePayment(
        string plaidStatus, PlaidTransferStateDto state, bool laterChangeNeedsAnotherRead)
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        fixture.Client.TransferStatus = plaidStatus;

        var read = await fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);

        read!.State.Should().Be(state);
        read.ProviderStatusText.Should().Be(plaidStatus);
        read.RefreshNeeded.Should().BeFalse();
        read.BlocksFurtherTransfers.Should().BeTrue();
        read.History.Select(record => record.ProviderStatusText).Should().Equal(null, "pending", plaidStatus);

        await fixture.Service.RecordWebhookAsync(TransferWebhook("later", DateTimeOffset.UtcNow.AddMinutes(1)));
        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.RefreshNeeded.Should().Be(laterChangeNeedsAnotherRead);

        var again = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));
        again.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        fixture.Client.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task RefreshTransfer_ReturnedTransfer_KeepsTheReturnReason()
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        fixture.Client.TransferStatus = "returned";
        fixture.Client.TransferObservation = observed => observed with { FailureCode = "R01", FailureReason = "Insufficient funds" };

        var read = await fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);

        (read!.State, read.FailureCode, read.FailureReason).Should().Be((PlaidTransferStateDto.Returned, "R01", "Insufficient funds"));
        read.Summary.Should().Contain("returned").And.Contain("stays blocked");
    }

    [Fact]
    public async Task RefreshTransfer_WorksAfterTransfersAreTurnedOff()
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        fixture.Client.TransferStatus = "settled";
        var transfersOff = new Meridian.Ui.Shared.Services.PlaidWorkstationService(
            fixture.Client, fixture.Repository, fixture.CredentialStore, PlaidOptions.Default,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Meridian.Ui.Shared.Services.PlaidWorkstationService>.Instance,
            fixture.FundAccounts, fixture.Banking);

        (await transfersOff.RefreshTransferAsync(paymentId, fixture.EntityId))!.State.Should().Be(PlaidTransferStateDto.Settled);
        (await transfersOff.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId))).Message.Should().Contain("disabled");
    }

    [Fact]
    public async Task UncertainTransfer_PlaidDoesNotFind_StaysBlockedUntilAnOperatorResolvesIt()
    {
        var (fixture, paymentId) = await UncertainTransferAsync();

        var view = await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId);
        var refresh = () => fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);

        (view!.State, view.RequiresResolution, view.BlocksFurtherTransfers).Should().Be((PlaidTransferStateDto.Uncertain, true, true));
        await refresh.Should().ThrowAsync<HttpRequestException>();
        var after = await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId);
        (after!.State, after.BlocksFurtherTransfers, after.History.Count).Should().Be((PlaidTransferStateDto.Uncertain, true, view.History.Count));
    }

    [Fact]
    public async Task UncertainTransfer_PlaidFindsByItsAuthorization_IsConfirmedWithoutAnOperator()
    {
        var (fixture, paymentId) = await UncertainTransferAsync();
        fixture.Client.TransferForAuthorization = "transfer-7";
        fixture.Client.TransferStatus = "posted";

        var read = await fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);

        (read!.State, read.TransferId, read.RequiresResolution, read.BlocksFurtherTransfers, read.Resolution)
            .Should().Be((PlaidTransferStateDto.Posted, "transfer-7", false, true, null));
        fixture.Client.CreateCalls.Should().Be(1);
    }

    [Fact]
    public async Task UncertainTransfer_FoundWithDifferentTerms_IsNotAccepted()
    {
        var (fixture, paymentId) = await UncertainTransferAsync();
        fixture.Client.TransferForAuthorization = "transfer-7";
        fixture.Client.TransferObservation = observed => observed with { Amount = 41m };

        var refresh = () => fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);

        await refresh.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different amount*");
        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.State.Should().Be(PlaidTransferStateDto.Uncertain);
    }

    [Fact]
    public async Task ResolveTransfer_ConfirmedNotCreated_ReleasesThePaymentAndKeepsTheFinding()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();

        var resolved = await fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, new PlaidTransferResolutionRequest(
            PlaidTransferResolutionOutcomeDto.ConfirmedNotCreated, " No transfer for auth-1 in the dashboard ", ResolvedBy: "owner"));

        (resolved!.State, resolved.BlocksFurtherTransfers, resolved.RequiresResolution)
            .Should().Be((PlaidTransferStateDto.ConfirmedNotCreated, false, false));
        fixture.Client.CreateTransferException = null;
        var retry = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));
        retry.Status.Should().Be(PlaidTransferStatusDto.Created);
        retry.IdempotencyKey.Should().Be($"meridian-pay-{paymentId:N}", "Plaid must still recognise a repeat of the same payment");

        var after = await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId);
        after!.BlocksFurtherTransfers.Should().BeTrue();
        var finding = after.History.Should().ContainSingle(record => record.Resolution != null).Which.Resolution!;
        (finding.Reason, finding.ResolvedBy).Should().Be(("No transfer for auth-1 in the dashboard", "owner"));
        finding.PlaidConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task ResolveTransfer_ConfirmedNotCreated_IsRefusedWhenPlaidHasTheTransfer()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        fixture.Client.TransferForAuthorization = "transfer-7";

        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>().WithMessage("*transfer-7*Read its status*");

        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.State.Should().Be(PlaidTransferStateDto.Uncertain);
        (await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId))).Status.Should().Be(PlaidTransferStatusDto.Blocked);
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("malformed")]
    [InlineData("timeout")]
    [InlineData("other environment")]
    public async Task ResolveTransfer_ConfirmedNotCreated_IsRefusedWithoutAClearAnswer(string failure)
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        fixture.Client.TransferReadException = failure switch
        {
            "unreachable" => new HttpRequestException("connection refused"),
            "malformed" => new InvalidDataException("not a transfer"),
            "timeout" => new TaskCanceledException("timed out"),
            _ => null
        };
        if (failure == "other environment")
        {
            var latest = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
            await fixture.Repository.RecordTransferAsync(latest with { Environment = PlaidEnvironmentDto.Production });
        }

        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>().WithMessage("*did not clearly answer*stays blocked*");

        var view = await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId);
        (view!.State, view.BlocksFurtherTransfers).Should().Be((PlaidTransferStateDto.Uncertain, true));
        view.Resolution.Should().BeNull();
    }

    [Fact]
    public async Task TransferSentWithAnotherPlaidClient_IsNotReadAndCannotBeReleased()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        await SaveCredentialsAsync(fixture, "other-client-id", "other-secret");

        var refresh = () => fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);
        await refresh.Should().ThrowAsync<InvalidOperationException>().WithMessage("*sent with different Plaid credentials*");
        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*stays blocked*sent with different Plaid credentials*");

        fixture.Client.TransferReads.Should().Be(0, "another Plaid client's answer proves nothing");
        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.BlocksFurtherTransfers.Should().BeTrue();

        // A new secret for the same client is still the client the transfer was sent with.
        await SaveCredentialsAsync(fixture, "client-id", "rotated-secret");
        (await Release(fixture, paymentId)())!.Resolution!.PlaidConfirmed.Should().BeTrue();
    }

    [Fact]
    public async Task ResolveTransfer_ConfirmedCreated_WithAnotherPlaidClient_IsRecordedUnconfirmed()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        await SaveCredentialsAsync(fixture, "other-client-id", "other-secret");

        var resolved = await fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, new PlaidTransferResolutionRequest(
            PlaidTransferResolutionOutcomeDto.ConfirmedCreated, "Found in the dashboard", "transfer-1", "owner"));

        (resolved!.BlocksFurtherTransfers, resolved.Resolution!.PlaidConfirmed).Should().Be((true, false));
        fixture.Client.TransferReads.Should().Be(0);
    }

    [Fact]
    public async Task TransferRecords_KeepOnlyADigestOfThePlaidClientId()
    {
        var (created, createdPaymentId) = await CreatedTransferAsync();
        var (uncertain, uncertainPaymentId) = await UncertainTransferAsync();

        var records = (await created.Repository.GetTransfersForPaymentAsync(createdPaymentId))
            .Concat(await uncertain.Repository.GetTransfersForPaymentAsync(uncertainPaymentId))
            .ToArray();

        records.Should().HaveCount(4).And.OnlyContain(record => record.ClientIdDigest == Sha256Digest.ComputeUtf8("client-id"));
        JsonSerializer.Serialize(records).Should().NotContain("client-id");
    }

    [Fact]
    public async Task ResolveTransfer_RecordWithoutAClientDigest_IsNotReleasedByPlaidsNotFoundAnswer()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        var latest = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
        await fixture.Repository.RecordTransferAsync(latest with { ClientIdDigest = null });

        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*which Plaid credentials sent it*stays blocked*dashboard of the account whose credentials sent it*Only if you are sure*approve a new payment*");

        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.BlocksFurtherTransfers.Should().BeTrue();
        // Finding the transfer needs no such proof, because it keeps the payment blocked.
        fixture.Client.TransferForAuthorization = "transfer-7";
        (await fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId))!.TransferId.Should().Be("transfer-7");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task ResolveTransfer_WithoutAnAuthorizationId_IsNeverReleased(string? authorizationId)
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        var latest = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
        await fixture.Repository.RecordTransferAsync(latest with { AuthorizationId = authorizationId });

        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*authorization id*stays blocked*approve a new payment*");

        fixture.Client.TransferReads.Should().Be(0);
        var view = await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId);
        (view!.State, view.BlocksFurtherTransfers).Should().Be((PlaidTransferStateDto.Uncertain, true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task CreateTransfer_ApprovedWithoutAnAuthorizationId_IsNotSubmitted(string? authorizationId)
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture);
        fixture.Client.AuthorizationId = authorizationId!;

        var result = await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId));

        result.Status.Should().Be(PlaidTransferStatusDto.Blocked);
        result.Message.Should().Contain("no authorization id").And.Contain("Nothing was sent");
        (fixture.Client.AuthorizeCalls, fixture.Client.CreateCalls).Should().Be((1, 0));
        (await fixture.Repository.GetTransfersForPaymentAsync(paymentId)).Should().BeEmpty("no transfer was submitted");
    }

    [Fact]
    public async Task ResolveTransfer_RecordChangedWhilePlaidWasAsked_IsRefused()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        var latest = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
        // Appending here also shows that the journal is not locked while Plaid is asked.
        fixture.Client.DuringTransferRead = () => fixture.Repository.RecordTransferAsync(
            latest with { Status = PlaidTransferStatusDto.Created, TransferId = "transfer-7" });

        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>().WithMessage("*record changed*");

        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.TransferId.Should().Be("transfer-7");
    }

    [Fact]
    public async Task ResolveTransfer_UncertainTransfer_WaitsForTheGracePeriod()
    {
        var (fixture, paymentId) = await UncertainTransferAsync();

        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Wait 15 minutes*");

        fixture.Client.TransferReads.Should().Be(0);
    }

    [Fact]
    public async Task ResolveTransfer_ConfirmedCreated_IsCheckedAgainstTheApprovedTerms()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        var created = () => fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, new PlaidTransferResolutionRequest(
            PlaidTransferResolutionOutcomeDto.ConfirmedCreated, "Found in the dashboard", "transfer-9", "owner"));

        fixture.Client.TransferObservation = observed => observed with { Amount = 41m };
        await created.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different amount*");
        fixture.Client.TransferReadException = new PlaidTransferNotFoundException();
        await created.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no transfer 'transfer-9'*");
        (await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId))!.State.Should().Be(PlaidTransferStateDto.Uncertain);

        fixture.Client.TransferObservation = null;
        fixture.Client.TransferReadException = null;
        (await created())!.Resolution!.PlaidConfirmed.Should().BeTrue();

        // Plaid has confirmed this transfer, so a later finding cannot release the payment.
        await Release(fixture, paymentId).Should().ThrowAsync<InvalidOperationException>().WithMessage("*Plaid has confirmed*");
    }

    [Fact]
    public async Task RefreshTransfer_RetainedSubCentAmount_IsComparedWithTheAmountPlaidWasSent()
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        var latest = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
        await fixture.Repository.RecordTransferAsync(latest with { Amount = 42.005m });
        fixture.Client.TransferStatus = "posted";
        fixture.Client.TransferObservation = observed => observed with { Amount = 42.01m };

        (await fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId))!.State.Should().Be(PlaidTransferStateDto.Posted);

        fixture.Client.TransferObservation = observed => observed with { Amount = 42.00m };
        var otherAmount = () => fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);
        await otherAmount.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different amount*");
    }

    [Theory]
    [InlineData(" PLAID-TEST-TENANT ", "plaid-test-company", true)]
    [InlineData("another-tenant", "plaid-test-company", false)]
    [InlineData("plaid-test-tenant", "another-company", false)]
    [InlineData(null, null, false)]
    [InlineData(null, "plaid-test-company", false)]
    [InlineData("plaid-test-tenant", " ", false)]
    public async Task TransferEndpoints_AnswerForAnotherTenantsPaymentAsIfItWereMissing(string? tenantId, string? companyId, bool visible)
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        var bound = (await fixture.Banking.GetPaymentAsync(paymentId))! with { TenantId = tenantId, CompanyId = companyId, LedgerBookId = Guid.NewGuid() };
        await using var app = await CreateEndpointAppAsync(fixture, includeActor: true, transferService: ServiceWithPayment(fixture, bound));
        var client = app.GetTestClient();
        string Url(string route) => route.Replace("{pendingPaymentId:guid}", paymentId.ToString("D")) + $"?entityId={fixture.EntityId:D}";
        static StringContent Json(object body) => new(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        Task<HttpResponseMessage> Create(Guid id) => client.PostAsync(UiApiRoutes.PlaidSandboxTransfer, Json(TransferRequest(fixture, id)));
        var before = await fixture.Repository.GetTransfersForPaymentAsync(paymentId);

        var read = await client.GetAsync(Url(UiApiRoutes.PlaidTransfer));
        var status = await client.PostAsync(Url(UiApiRoutes.PlaidTransferStatusRead), null);
        var resolution = await client.PostAsync(Url(UiApiRoutes.PlaidTransferResolution), Json(new PlaidTransferResolutionRequest(
            PlaidTransferResolutionOutcomeDto.ConfirmedNotCreated, "not mine")));
        var create = await Create(paymentId);

        // For the caller's own payment, Plaid's report cannot be overruled and a repeat stays blocked.
        var expected = visible
            ? new[] { HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Conflict }
            : new[] { HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound };
        new[] { read.StatusCode, status.StatusCode, resolution.StatusCode, create.StatusCode }.Should().Equal(expected);
        (await Create(Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        if (!visible)
            (await fixture.Repository.GetTransfersForPaymentAsync(paymentId)).Should().Equal(before);
    }

    [Fact]
    public async Task BoundPayment_IsNotFoundWhenTheCallerIsNotStated()
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        var service = ServiceWithPayment(fixture, (await fixture.Banking.GetPaymentAsync(paymentId))! with { TenantId = "tenant-a", CompanyId = "company-a" });

        var read = () => service.GetTransferAsync(paymentId, fixture.EntityId);

        await read.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task UnboundPayment_IsAvailableOnlyToACallerWithoutATenantOrCompany()
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        Task<PlaidTransferLifecycleDto?> Read(string? tenantId, string? companyId)
            => fixture.Service.GetTransferAsync(paymentId, fixture.EntityId, new PlaidTransferCaller(tenantId, companyId));

        (await Read(null, null)).Should().NotBeNull("a deployment without tenants works as before");
        (await Read(" ", "")).Should().NotBeNull();
        var withTenant = () => Read("tenant-a", null);
        var withCompany = () => Read(null, "company-a");
        await withTenant.Should().ThrowAsync<KeyNotFoundException>();
        await withCompany.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task ResolveTransfer_ConfirmedCreated_StaysBlockedAndIsCheckedAgainstPlaid()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        PlaidTransferResolutionRequest Created(string id) => new(
            PlaidTransferResolutionOutcomeDto.ConfirmedCreated, "Found in the dashboard", id, "owner");

        // Plaid cannot be reached. The finding is still recorded, because it keeps the payment blocked.
        fixture.Client.TransferReadException = new HttpRequestException("connection refused");
        var resolved = await fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, Created("transfer-9"));
        resolved!.Resolution!.PlaidConfirmed.Should().BeFalse();
        fixture.Client.TransferReadException = null;
        (resolved!.State, resolved.TransferId, resolved.RefreshNeeded, resolved.BlocksFurtherTransfers)
            .Should().Be((PlaidTransferStateDto.Created, "transfer-9", true, true));

        // A mistyped id that belongs to another transfer is refused, and the operator can correct it.
        fixture.Client.TransferObservation = observed => observed with { AuthorizationId = "auth-other" };
        var wrong = () => fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId);
        await wrong.Should().ThrowAsync<InvalidOperationException>().WithMessage("*different authorization*");
        fixture.Client.TransferObservation = null;
        await fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, Created("transfer-1"));

        fixture.Client.TransferStatus = "posted";
        (await fixture.Service.RefreshTransferAsync(paymentId, fixture.EntityId))!.State.Should().Be(PlaidTransferStateDto.Posted);

        // Once Plaid itself has reported the transfer, no operator finding can release the payment.
        var release = () => fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId,
            new PlaidTransferResolutionRequest(PlaidTransferResolutionOutcomeDto.ConfirmedNotCreated, "changed my mind", ResolvedBy: "owner"));
        await release.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Plaid has confirmed*");
    }

    [Fact]
    public async Task ResolveTransfer_RefusesIncompleteFindingsAutomationAndInFlightSubmissions()
    {
        var (fixture, paymentId) = await UncertainTransferAsync();
        var valid = new PlaidTransferResolutionRequest(PlaidTransferResolutionOutcomeDto.ConfirmedNotCreated, "checked", ResolvedBy: "owner");
        Func<Task> Resolve(PlaidTransferResolutionRequest request) => () => fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, request);

        await Resolve(valid with { Reason = " " }).Should().ThrowAsync<ArgumentException>();
        await Resolve(valid with { ResolvedBy = null }).Should().ThrowAsync<ArgumentException>();
        await Resolve(valid with { TransferId = "transfer-9" }).Should().ThrowAsync<ArgumentException>();
        await Resolve(valid with { Outcome = PlaidTransferResolutionOutcomeDto.ConfirmedCreated }).Should().ThrowAsync<ArgumentException>();
        await Resolve(valid with { Outcome = default }).Should().ThrowAsync<ArgumentException>();
        await Resolve(valid with { ActionOrigin = OperationsActionOriginDto.AutomationAssistant }).Should().ThrowAsync<HumanOperatorRequiredException>();
        var otherEntity = () => fixture.Service.ResolveTransferAsync(paymentId, Guid.NewGuid(), valid);
        await otherEntity.Should().ThrowAsync<KeyNotFoundException>();
        (await fixture.Repository.GetTransfersForPaymentAsync(paymentId)).Should().HaveCount(2);

        // A write-ahead record with no outcome may still be in flight, then becomes resolvable.
        var inFlight = await ApprovedPaymentAsync(fixture);
        var submitting = new PlaidTransferResult(PlaidTransferStatusDto.Authorized, "submitting", "auth-2",
            PendingPaymentId: inFlight, CreatedAt: DateTimeOffset.UtcNow, ClientIdDigest: Sha256Digest.ComputeUtf8("client-id"));
        await fixture.Repository.RecordTransferAsync(submitting);
        var early = () => fixture.Service.ResolveTransferAsync(inFlight, fixture.EntityId, valid);
        await early.Should().ThrowAsync<InvalidOperationException>().WithMessage("*in flight*");
        await fixture.Repository.RecordTransferAsync(submitting with { CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-16) });
        (await early())!.State.Should().Be(PlaidTransferStateDto.ConfirmedNotCreated);
    }

    [Fact]
    public async Task TransferWebhook_IsRetainedOnceAndLeavesItemsAlone()
    {
        var (fixture, paymentId) = await CreatedTransferAsync();
        await fixture.Repository.UpdateItemStatusAsync("item-1", PlaidItemStatusDto.Revoked, null, null, null);
        var webhook = TransferWebhook("event-1", DateTimeOffset.UtcNow.AddMinutes(1)) with { ItemId = "item-1" };

        (await fixture.Service.RecordWebhookAsync(webhook)).Duplicate.Should().BeFalse();
        (await fixture.Service.RecordWebhookAsync(webhook)).Duplicate.Should().BeTrue();

        (await fixture.Repository.GetItemAsync("item-1"))!.Status.Should().Be(PlaidItemStatusDto.Revoked);
        var view = await fixture.Service.GetTransferAsync(paymentId, fixture.EntityId);
        (view!.RefreshNeeded, view.LastTransferWebhookAt).Should().Be((true, webhook.ReceivedAt));
    }

    [Fact]
    public async Task TransferEndpoints_AttributeTheOperatorAndRefuseMissingActors()
    {
        var (fixture, paymentId) = await AgedUncertainTransferAsync();
        string Url(string route, Guid entityId) => route.Replace("{pendingPaymentId:guid}", paymentId.ToString("D")) + $"?entityId={entityId:D}";
        using var forged = new StringContent(
            """{"outcome":"ConfirmedCreated","reason":"found it","transferId":"transfer-1","resolvedBy":"forged"}""", Encoding.UTF8, "application/json");

        var bound = (await fixture.Banking.GetPaymentAsync(paymentId))! with
        { TenantId = "plaid-test-tenant", CompanyId = "plaid-test-company", LedgerBookId = Guid.NewGuid() };
        var service = ServiceWithPayment(fixture, bound);
        await using (var anonymous = await CreateEndpointAppAsync(fixture, includeActor: false, transferService: service))
        {
            (await anonymous.GetTestClient().GetAsync(Url(UiApiRoutes.PlaidTransfer, fixture.EntityId))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await anonymous.GetTestClient().PostAsync(Url(UiApiRoutes.PlaidTransferStatusRead, fixture.EntityId), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        await using var app = await CreateEndpointAppAsync(fixture, includeActor: true, transferService: service);
        var client = app.GetTestClient();
        (await client.GetAsync(Url(UiApiRoutes.PlaidTransfer, Guid.NewGuid()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync(Url(UiApiRoutes.PlaidTransferStatusRead, fixture.EntityId), null)).StatusCode.Should().Be(HttpStatusCode.BadGateway, "Plaid was asked and did not find the transfer");
        var view = JsonDocument.Parse(await client.GetStringAsync(Url(UiApiRoutes.PlaidTransfer, fixture.EntityId))).RootElement;
        view.GetProperty("state").GetString().Should().Be("Uncertain");

        (await client.PostAsync(Url(UiApiRoutes.PlaidTransferResolution, fixture.EntityId), forged)).StatusCode.Should().Be(HttpStatusCode.OK);
        var retained = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
        (retained.TransferId, retained.Resolution!.ResolvedBy).Should().Be(("transfer-1", "plaid-http-operator"));
    }

    private static PlaidWebhookEventDto TransferWebhook(string eventId, DateTimeOffset receivedAt)
        => new(eventId, "unknown", "TRANSFER", "TRANSFER_EVENTS_UPDATE", receivedAt);

    private static async Task<(PlaidFixture Fixture, Guid PaymentId)> CreatedTransferAsync()
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture);
        (await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId))).Status.Should().Be(PlaidTransferStatusDto.Created);
        return (fixture, paymentId);
    }

    /// <summary>An uncertain transfer whose submission is older than the wait before it may be resolved.</summary>
    private static async Task<(PlaidFixture Fixture, Guid PaymentId)> AgedUncertainTransferAsync()
    {
        var (fixture, paymentId) = await UncertainTransferAsync();
        var latest = (await fixture.Repository.GetTransfersForPaymentAsync(paymentId))[^1];
        await fixture.Repository.RecordTransferAsync(latest with { CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-16) });
        return (fixture, paymentId);
    }

    private static Task SaveCredentialsAsync(PlaidFixture fixture, string clientId, string secret)
        => fixture.CredentialStore.SaveAsync(new ProviderCredentialSaveRequest(
            "plaid",
            new Dictionary<string, string?> { ["ClientId"] = clientId, ["Secret"] = secret },
            Environment: "sandbox",
            Actor: "test"));

    private static Func<Task<PlaidTransferLifecycleDto?>> Release(PlaidFixture fixture, Guid paymentId)
        => () => fixture.Service.ResolveTransferAsync(paymentId, fixture.EntityId, new PlaidTransferResolutionRequest(
            PlaidTransferResolutionOutcomeDto.ConfirmedNotCreated, "checked", ResolvedBy: "owner"));

    private static async Task<(PlaidFixture Fixture, Guid PaymentId)> UncertainTransferAsync()
    {
        var fixture = await LinkedTransferFixtureAsync();
        var paymentId = await ApprovedPaymentAsync(fixture);
        fixture.Client.CreateTransferException = new HttpRequestException("connection reset after send");
        (await fixture.Service.CreateSandboxTransferAsync(TransferRequest(fixture, paymentId))).Status.Should().Be(PlaidTransferStatusDto.Uncertain);
        return (fixture, paymentId);
    }
}
