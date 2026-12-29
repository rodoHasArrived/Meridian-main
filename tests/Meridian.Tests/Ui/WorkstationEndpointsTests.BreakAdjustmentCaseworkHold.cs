using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

// test-gap-F001: a break corrected by an adjusting journal must not be closed out, singly or in
// bulk, while that journal is still on its way to the ledger. Otherwise period close is unblocked
// by a correction the books do not yet carry, and the journal can still be rejected. #3971 covered
// the single-case resolve and waive routes; these scenarios cover sign-off, bulk resolve and the
// adjusting-journal route that creates the link in the first place.
public sealed partial class WorkstationEndpointsTests
{
    private static readonly Guid AdjustmentLedgerBookId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task ResolveAndSignOff_UnverifiedCashEffect_PreserveOpenBreak()
    {
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterBulkCaseworkHandoff(services);
            journals.Register(services);
        });
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var client = app.GetTestClient();
        var scope = TestReconciliationQueueScope;
        var item = await SeedInvestigatingBreakAsync(repository, "cash-proof", withLedgerBook: true, cashMismatch: true);
        var prepared = await app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>().PrepareAsync(
            scope, AdjustmentRequest(item) with { CreditAccountPath = "Liabilities:Suspense" }, "controller-1");
        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Posted);
        var linked = (await repository.GetByIdAsync(scope, item.BreakId))!;
        var resolve = new ResolveReconciliationBreakRequest(item.BreakId, ReconciliationBreakQueueStatus.Resolved,
            "ops-user", linked.EvidenceLinks!.Single(), "Bank fee correction")
        {
            ExpectedVersion = linked.Version,
            RootCauseCode = "LedgerClassification",
            ResolutionCode = "LedgerAdjusted"
        };

        var response = await client.PostAsJsonAsync(
            UiApiRoutes.ReconciliationBreakResolve.Replace("{breakId}", item.BreakId), resolve, ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("cash effect");
        (await repository.GetByIdAsync(scope, item.BreakId)).Should().BeEquivalentTo(linked);

        // Reproduce a case resolved before the posting control was enforced.
        var early = await repository.ApplyCaseworkCommandAsync(scope, new ReconciliationCaseworkCommand(
            linked.BreakId, ReconciliationCaseworkAction.Resolve, "controller-a", "early:resolve", "early:resolve",
            "unit-test", linked.Version, Reason: "Bank fee correction", RootCauseCode: "LedgerClassification",
            ResolutionCode: "LedgerAdjusted", Note: "Bank fee correction", EvidenceLinks: linked.EvidenceLinks));
        early.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success, early.Error);
        var resolved = (await repository.GetByIdAsync(scope, item.BreakId))!;

        var signOff = await client.PostAsJsonAsync(
            SignOffRoute(item.BreakId), SignOffCommand(resolved, "cash-proof:signoff"), ServerJsonOptions);

        signOff.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await signOff.Content.ReadAsStringAsync()).Should().Contain("cash effect");
        (await repository.GetByIdAsync(scope, item.BreakId)).Should().BeEquivalentTo(resolved);
    }

    [Fact]
    public async Task MapWorkstationEndpoints_BulkResolve_RefusesTheWholeBatchWhileOneBreaksAdjustingJournalIsUnposted()
    {
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterBulkCaseworkHandoff(services);
            journals.Register(services);
        });
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var client = app.GetTestClient();

        // Two June breaks under investigation. Only the bank-fee break needs a correcting journal;
        // the timing break resolves on its own evidence.
        var feeBreak = await SeedInvestigatingBreakAsync(repository, "bulk-hold-bank-fee", withLedgerBook: true);
        var timingBreak = await SeedInvestigatingBreakAsync(repository, "bulk-hold-timing", withLedgerBook: false);
        var prepared = await app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>().PrepareAsync(
            TestReconciliationQueueScope, AdjustmentRequest(feeBreak), "controller-1");
        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Submitted);

        var timingBefore = (await repository.GetByIdAsync(TestReconciliationQueueScope, timingBreak.BreakId))!;
        var feeBefore = (await repository.GetByIdAsync(TestReconciliationQueueScope, feeBreak.BreakId))!;
        var resolve = BulkResolveRequest("bulk-hold:dry-run", [feeBreak.BreakId, timingBreak.BreakId]);

        var whileSubmitted = await client.PostAsJsonAsync(
            UiApiRoutes.ReconciliationBreakBulkExecute, ReviewedExecute(resolve, "bulk-hold:execute-submitted"), ServerJsonOptions);

        whileSubmitted.StatusCode.Should().Be(HttpStatusCode.Conflict, "one break in the batch still waits on its adjusting journal");
        var problem = await whileSubmitted.Content.ReadAsStringAsync();
        problem.Should().Contain(prepared.Draft.JournalEntryId.ToString("D")).And.Contain("post it or reject it");

        // Nothing in the batch moved: not the held break, and not its unrelated neighbour either.
        var timingAfterHold = (await repository.GetByIdAsync(TestReconciliationQueueScope, timingBreak.BreakId))!;
        timingAfterHold.Status.Should().Be(ReconciliationBreakQueueStatus.InReview);
        timingAfterHold.Version.Should().Be(timingBefore.Version, "a refused batch changes no case");
        timingAfterHold.ResolvedBy.Should().BeNull();
        var feeAfterHold = (await repository.GetByIdAsync(TestReconciliationQueueScope, feeBreak.BreakId))!;
        feeAfterHold.Status.Should().Be(ReconciliationBreakQueueStatus.InReview);
        feeAfterHold.Version.Should().Be(feeBefore.Version);
        feeAfterHold.BlockedOutputs.Should().Contain("PeriodClose", "the period stays blocked until the correction is booked");
        (await repository.GetAuditHistoryAsync(timingBreak.BreakId))
            .Should().NotContain(entry => entry.EventType.StartsWith("BulkAction", StringComparison.Ordinal),
                "a refused batch leaves no per-case bulk audit entry");

        // Once the journal posts, the same two breaks resolve together through the governed preview.
        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Posted);
        var preview = await client.PostAsJsonAsync(UiApiRoutes.ReconciliationBreakBulkDryRun, resolve, ServerJsonOptions);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        (await preview.Content.ReadFromJsonAsync<ReconciliationBulkCaseworkResult>(ServerJsonOptions))!
            .Results.Should().HaveCount(2).And.OnlyContain(result => result.WouldSucceed);

        var afterPosting = await client.PostAsJsonAsync(
            UiApiRoutes.ReconciliationBreakBulkExecute, ReviewedExecute(resolve, "bulk-hold:execute-posted"), ServerJsonOptions);
        afterPosting.StatusCode.Should().Be(HttpStatusCode.OK);
        (await afterPosting.Content.ReadFromJsonAsync<ReconciliationBulkCaseworkResult>(ServerJsonOptions))!
            .SucceededCount.Should().Be(2);
        foreach (var breakId in new[] { feeBreak.BreakId, timingBreak.BreakId })
        {
            var resolved = (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!;
            resolved.Status.Should().Be(ReconciliationBreakQueueStatus.Resolved);
            resolved.ResolvedBy.Should().Be("ops-user", "the session operator resolves, not the browser-supplied actor");
        }
    }

    [Fact]
    public async Task MapWorkstationEndpoints_SignOffRoute_HoldsAResolvedBreakWhoseAdjustingJournalIsStillUnposted()
    {
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            RegisterBulkCaseworkHandoff(services);
            journals.Register(services);
        });
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var client = app.GetTestClient();

        var feeBreak = await SeedInvestigatingBreakAsync(repository, "signoff-hold-bank-fee", withLedgerBook: true);
        var prepared = await app.Services.GetRequiredService<ReconciliationBreakAdjustmentService>().PrepareAsync(
            TestReconciliationQueueScope, AdjustmentRequest(feeBreak), "controller-1");
        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Approved);

        // The break was resolved while its journal was still unposted -- as the live resolve route
        // allowed before #3971 (test-gap-D001). The queue itself does not check journals, so such
        // breaks can already exist. Sign-off is the last gate before period close.
        var linked = (await repository.GetByIdAsync(TestReconciliationQueueScope, feeBreak.BreakId))!;
        var resolvedEarly = await repository.ApplyCaseworkCommandAsync(TestReconciliationQueueScope, new ReconciliationCaseworkCommand(
            linked.BreakId, ReconciliationCaseworkAction.Resolve, "controller-a", "signoff-hold:resolve", "signoff-hold:resolve",
            "unit-test", linked.Version, Reason: "Bank fee booked by the adjusting journal.",
            RootCauseCode: "LedgerClassification", ResolutionCode: "LedgerAdjusted",
            Note: "Bank fee booked by the adjusting journal.", EvidenceLinks: ["journal:je-2026-06-30-fee"]));
        resolvedEarly.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        var resolved = resolvedEarly.Item!;
        resolved.Status.Should().Be(ReconciliationBreakQueueStatus.Resolved);

        var whileApproved = await client.PostAsJsonAsync(
            SignOffRoute(resolved.BreakId), SignOffCommand(resolved, "signoff-hold:approved"), ServerJsonOptions);

        whileApproved.StatusCode.Should().Be(HttpStatusCode.Conflict, "an approved but unposted journal is not yet in the books");
        (await whileApproved.Content.ReadAsStringAsync()).Should().Contain("is Approved").And.Contain("post it or reject it");
        var held = (await repository.GetByIdAsync(TestReconciliationQueueScope, resolved.BreakId))!;
        held.Status.Should().Be(ReconciliationBreakQueueStatus.Resolved, "a held sign-off changes nothing");
        held.SignedOffBy.Should().BeNull();
        held.SignoffStatus.Should().Be("ready-for-signoff");
        held.Version.Should().Be(resolved.Version);

        journals.SetStatus(prepared.Draft.JournalEntryId, ManualJournalEntryStatusDto.Posted);
        var afterPosting = await client.PostAsJsonAsync(
            SignOffRoute(resolved.BreakId), SignOffCommand(held, "signoff-hold:posted"), ServerJsonOptions);

        afterPosting.StatusCode.Should().Be(HttpStatusCode.OK);
        var signedOff = (await repository.GetByIdAsync(TestReconciliationQueueScope, resolved.BreakId))!;
        signedOff.Status.Should().Be(ReconciliationBreakQueueStatus.SignedOff);
        signedOff.SignedOffBy.Should().Be("ops-user", "an independent signer, distinct from the resolver");
    }

    [Fact]
    public async Task MapWorkstationEndpoints_AdjustingJournalRoute_PreparesOneBalancedJournalAsTheSessionOperatorWithinItsTenant()
    {
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(journals.Register, currentUserPermissions: UserPermission.ManageDirectLending);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var client = app.GetTestClient();

        // The seeded break carries a 25.00 variance; with no explicit amount the journal books it.
        var feeBreak = await SeedInvestigatingBreakAsync(repository, "adjusting-route-bank-fee", withLedgerBook: true);
        var request = AdjustmentRequest(feeBreak);

        var first = await client.PostAsJsonAsync(AdjustingJournalRoute(feeBreak.BreakId), request, ServerJsonOptions);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = (await first.Content.ReadFromJsonAsync<ReconciliationBreakAdjustmentResult>(ServerJsonOptions))!;
        result.DraftAlreadyExisted.Should().BeFalse();
        var draft = result.Draft;
        result.Break.AdjustmentReview!.JournalEntryId.Should().Be(draft.JournalEntryId);
        result.Break.AdjustmentReview.BlockedReason.Should().Contain("post it or reject it");
        result.Break.PermittedCommands!.Single(command => command.Action == "Resolve").Enabled.Should().BeFalse();
        draft.Status.Should().Be(ManualJournalEntryStatusDto.Draft, "the route prepares a draft; posting stays with the workbench");
        draft.PreparedBy.Should().Be("ops-user", "the preparer is the authenticated operator");
        draft.Currency.Should().Be("USD");
        draft.Lines.Should().HaveCount(2);
        draft.Lines.Should().ContainSingle(line => line.Side == AccountingTemplateLineSideDto.Debit
            && line.Amount == 25m && line.AccountPath == "Expenses/Bank Fees");
        draft.Lines.Should().ContainSingle(line => line.Side == AccountingTemplateLineSideDto.Credit
            && line.Amount == 25m && line.AccountPath == "Assets/Cash");

        var journalLink = ReconciliationBreakAdjustmentService.BuildJournalLink("fund-alpha", draft.JournalEntryId);
        var linked = (await repository.GetByIdAsync(TestReconciliationQueueScope, feeBreak.BreakId))!;
        linked.EvidenceLinks.Should().Contain(journalLink);
        linked.Status.Should().Be(ReconciliationBreakQueueStatus.InReview, "preparing a correction never resolves the break");
        (await repository.GetAuditHistoryAsync(feeBreak.BreakId)).Should().Contain(entry =>
            entry.CommandId == "break-adjustment-link:" + draft.JournalEntryId.ToString("N") && entry.Actor == "ops-user");

        // A retry (double click, lost response) returns the same journal: one correction per break.
        var retry = await client.PostAsJsonAsync(AdjustingJournalRoute(feeBreak.BreakId), request, ServerJsonOptions);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        var retried = (await retry.Content.ReadFromJsonAsync<ReconciliationBreakAdjustmentResult>(ServerJsonOptions))!;
        retried.DraftAlreadyExisted.Should().BeTrue();
        retried.Draft.JournalEntryId.Should().Be(draft.JournalEntryId);
        journals.SaveCount.Should().Be(1, "a retried request must not create a second correcting journal");
        (await repository.GetByIdAsync(TestReconciliationQueueScope, feeBreak.BreakId))!.EvidenceLinks!
            .Count(link => link.StartsWith(ReconciliationBreakAdjustmentService.JournalLinkScheme, StringComparison.Ordinal))
            .Should().Be(1);

        // A body naming another break is refused before anything is written.
        var mismatched = await client.PostAsJsonAsync(
            AdjustingJournalRoute(feeBreak.BreakId), request with { BreakId = "some-other-break" }, ServerJsonOptions);
        mismatched.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Another tenant's break with a ledger book is invisible to this operator: no journal is prepared.
        var foreignScope = new ReconciliationBreakQueueScope("tenant-other", "tenant-other");
        var foreign = BuildBreakQueueItem("adjusting-route-foreign", AdjustmentLedgerBookId) with
        {
            FundProfileId = "fund-other",
            TenantId = "tenant-other",
            CompanyId = "tenant-other"
        };
        (await repository.CreateIfMissingAsync(foreignScope, foreign)).Should().BeTrue();
        var crossTenant = await client.PostAsJsonAsync(
            AdjustingJournalRoute(foreign.BreakId), AdjustmentRequest(foreign), ServerJsonOptions);
        crossTenant.StatusCode.Should().Be(HttpStatusCode.NotFound);
        journals.SaveCount.Should().Be(1, "neither the mismatched nor the cross-tenant request prepared a journal");
        (await repository.GetByIdAsync(foreignScope, foreign.BreakId))!.EvidenceLinks
            .Should().BeNullOrEmpty("the foreign break gained no journal link");
    }

    [Fact]
    public async Task AdjustingJournalRoute_RequiresJournalPermissionAndRetainedPostingEvidence()
    {
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(journals.Register, currentUserPermissions: UserPermission.ModifySecurityMaster);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var item = await SeedInvestigatingBreakAsync(repository, "no-journal-access", withLedgerBook: true);
        var response = await app.GetTestClient().PostAsJsonAsync(AdjustingJournalRoute(item.BreakId), AdjustmentRequest(item), ServerJsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        journals.SaveCount.Should().Be(0);
        var pasted = new ResolveReconciliationBreakRequest(item.BreakId, ReconciliationBreakQueueStatus.Resolved,
            "ops-user", "journal:invented", "Correction")
        { ExpectedVersion = item.Version, RootCauseCode = "LedgerClassification", ResolutionCode = "LedgerAdjusted" };
        var resolution = await app.GetTestClient().PostAsJsonAsync(UiApiRoutes.ReconciliationBreakResolve.Replace("{breakId}", item.BreakId), pasted, ServerJsonOptions);
        resolution.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await repository.GetByIdAsync(TestReconciliationQueueScope, item.BreakId))!.Version.Should().Be(item.Version);
    }

    [Theory]
    [InlineData(UserPermission.ManageDirectLending, true)]
    [InlineData(UserPermission.ModifySecurityMaster, false)]
    [InlineData(UserPermission.ViewDirectLending, false)]
    public async Task BankJournalProposal_ReadsChartOnlyForOperatorsWithJournalAndReconciliationAccess(
        UserPermission permission, bool eligible)
    {
        var h = new BankProposalHarness();
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            journals.Register(services);
            services.AddSingleton(h.Service);
        }, currentUserPermissions: permission, currentUserTenantId: h.Item.TenantId, currentUserCompanyId: h.Item.CompanyId);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var scope = new ReconciliationBreakQueueScope(h.Item.TenantId!, h.Item.CompanyId!);
        (await repository.CreateIfMissingAsync(scope, h.Item)).Should().BeTrue();
        var route = UiApiRoutes.ReconciliationBreakQueueById.Replace("{breakId}", h.Item.BreakId);
        var detail = await app.GetTestClient().GetFromJsonAsync<ReconciliationBreakQueueItem>(route, ServerJsonOptions);
        (detail!.BankProposal is not null).Should().Be(eligible);
        var prepare = detail.PermittedCommands!.Single(command => command.Action == "PrepareAdjustment");
        prepare.Enabled.Should().Be(eligible, "the save form follows this command");
        prepare.DisabledReason.Should().Be(eligible ? null : "Journal and reconciliation access are required.");
        if (!eligible)
            h.Configuration.ReceivedCalls().Should().BeEmpty();
        (await repository.GetByIdAsync(scope, h.Item.BreakId))!.BankProposal.Should().BeNull();
        journals.SaveCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false, "Resume the bank statement report")]
    [InlineData(true, "free-form adjustment cannot use a bank comparison")]
    public async Task BankCaseWithoutAProposal_KeepsPreparationDisabledAndSaysWhy(bool reviewUnavailable, string reason)
    {
        var h = new BankProposalHarness();
        h.Run = h.Run with { BankReview = h.Run.BankReview! with { Current = false } };
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            if (reviewUnavailable)
                services.RemoveAll<BankJournalReviewAdapter>();
            else
                services.AddSingleton(h.Service);
            journals.Register(services);
        }, currentUserPermissions: UserPermission.ManageDirectLending, currentUserTenantId: h.Item.TenantId, currentUserCompanyId: h.Item.CompanyId);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        (await repository.CreateIfMissingAsync(new(h.Item.TenantId!, h.Item.CompanyId!), h.Item)).Should().BeTrue();

        var detail = (await app.GetTestClient().GetFromJsonAsync<ReconciliationBreakQueueItem>(
            UiApiRoutes.ReconciliationBreakQueueById.Replace("{breakId}", h.Item.BreakId), ServerJsonOptions))!;

        detail.BankProposal.Should().BeNull();
        var prepare = detail.PermittedCommands!.Single(command => command.Action == "PrepareAdjustment");
        prepare.Enabled.Should().BeFalse();
        prepare.DisabledReason.Should().Contain(reason);
    }

    [Fact]
    public async Task AdjustingJournalRoute_SavesTheShownBankProposalOnceAndRefusesAChangedOne()
    {
        var h = new BankProposalHarness();
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(h.Service);
            journals.Register(services);
        }, currentUserPermissions: UserPermission.ManageDirectLending, currentUserTenantId: h.Item.TenantId, currentUserCompanyId: h.Item.CompanyId);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        var scope = new ReconciliationBreakQueueScope(h.Item.TenantId!, h.Item.CompanyId!);
        (await repository.CreateIfMissingAsync(scope, h.Item)).Should().BeTrue();
        var client = app.GetTestClient();
        var detail = (await client.GetFromJsonAsync<ReconciliationBreakQueueItem>(
            UiApiRoutes.ReconciliationBreakQueueById.Replace("{breakId}", h.Item.BreakId), ServerJsonOptions))!;
        var proposal = detail.BankProposal!;
        var request = new PrepareReconciliationBreakAdjustmentRequest(detail.BreakId, detail.Version, proposal.AccountingDate,
            detail.AccountingPeriodId!, proposal.Currency, proposal.OffsetAccountPaths[0], proposal.CashAccountPath,
            "Reviewed fee.", ProposalFingerprint: proposal.Fingerprint);

        var stale = await client.PostAsJsonAsync(AdjustingJournalRoute(detail.BreakId), request with { ProposalFingerprint = "stale" }, ServerJsonOptions);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        journals.SaveCount.Should().Be(0);

        foreach (var repeated in new[] { false, true })
        {
            var response = await client.PostAsJsonAsync(AdjustingJournalRoute(detail.BreakId), request, ServerJsonOptions);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var saved = (await response.Content.ReadFromJsonAsync<ReconciliationBreakAdjustmentResult>(ServerJsonOptions))!;
            saved.DraftAlreadyExisted.Should().Be(repeated);
            saved.Draft.BankMovement!.ProposalFingerprint.Should().Be(proposal.Fingerprint);
            saved.Break.BankProposal.Should().BeNull("a linked case offers no second journal");
            saved.Break.AdjustmentReview!.ProjectedCashResidual.Should().Be("0");
        }
        journals.SaveCount.Should().Be(1);
    }

    // The capital-call routes need capital access. A bank case leads to the same journal, so it needs the same.
    [Theory]
    [InlineData(UserPermission.ManageDirectLending, true)]
    [InlineData(UserPermission.ModifySecurityMaster | UserPermission.ManageLedgerReports, false)]
    public async Task DepositProposal_ShowsAndSavesCapitalCallsOnlyWithCapitalAccess(UserPermission permission, bool allowed)
    {
        var h = new BankProposalHarness("Deposit", "40");
        h.UseCapitalCall();
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(sp =>
            {
                h.UseQueue(sp.GetRequiredService<IReconciliationBreakQueueRepository>());
                return h.Service;
            });
            journals.Register(services);
        }, currentUserPermissions: permission, currentUserTenantId: h.Item.TenantId, currentUserCompanyId: h.Item.CompanyId);
        var repository = app.Services.GetRequiredService<IReconciliationBreakQueueRepository>();
        (await repository.CreateIfMissingAsync(new(h.Item.TenantId!, h.Item.CompanyId!), h.Item)).Should().BeTrue();
        var client = app.GetTestClient();
        var detail = (await client.GetFromJsonAsync<ReconciliationBreakQueueItem>(
            UiApiRoutes.ReconciliationBreakQueueById.Replace("{breakId}", h.Item.BreakId), ServerJsonOptions))!;
        (detail.BankProposal is not null).Should().Be(allowed);
        if (!allowed)
            detail.PermittedCommands!.Single(command => command.Action == "PrepareAdjustment").DisabledReason
                .Should().Be("Capital-call access is required to link this deposit.");
        var proposal = (await h.Service.ReviewAsync(detail, default)).Proposal!;

        var response = await client.PostAsJsonAsync(AdjustingJournalRoute(detail.BreakId), new PrepareReconciliationBreakAdjustmentRequest(
            detail.BreakId, detail.Version, proposal.AccountingDate, detail.AccountingPeriodId!, proposal.Currency, proposal.CashAccountPath,
            proposal.OffsetAccountPaths[0], "Reviewed wire.", ProposalFingerprint: proposal.Fingerprint,
            SettlementId: proposal.Settlements![0].Id), ServerJsonOptions);

        response.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
        journals.SaveCount.Should().Be(allowed ? 1 : 0);
        h.RetainedCash.Should().HaveCount(allowed ? 1 : 0);
        if (!allowed)
            return;

        var saved = (await response.Content.ReadFromJsonAsync<ReconciliationBreakAdjustmentResult>(ServerJsonOptions))!;
        saved.Break.BankProposal.Should().BeNull("the draft is still active");
        journals.SetStatus(saved.Draft.JournalEntryId, ManualJournalEntryStatusDto.Rejected);
        var rejected = (await client.GetFromJsonAsync<ReconciliationBreakQueueItem>(
            UiApiRoutes.ReconciliationBreakQueueById.Replace("{breakId}", h.Item.BreakId), ServerJsonOptions))!;
        rejected.AdjustmentReview!.Status.Should().Be("Rejected");
        rejected.BankProposal!.Settlements.Should().NotBeEmpty("a rejected journal lets the reviewer choose again");
        rejected.PermittedCommands!.Single(command => command.Action == "PrepareAdjustment").Enabled.Should().BeTrue();
    }

    // Paying an accrual is ordinary journal work, so it needs no capital access.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PaymentProposal_IsShownAndSavedWithJournalAccessOnly_WhileLoanCashNeedsLoanAccess(bool loanAccess)
    {
        var h = new BankProposalHarness("Payment", "-40");
        h.Chart = h.Chart with { ChartOfAccounts = [.. h.Chart.ChartOfAccounts, new("accrued", "Liabilities:Accrued", "Accrued Expenses Payable", "Liability")] };
        var (id, at) = (Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        var loan = LoanDrawdown(h);
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns([loan, new LedgerJournalEntryRecord(new(id, at, "Audit fee",
            [new(Guid.NewGuid(), id, at, LedgerAccounts.FundOperatingExpenseFor("fund"), 40m, 0m, "Audit fee"),
             new(Guid.NewGuid(), id, at, LedgerAccounts.AccruedExpensesPayableFor("fund"), 0m, 40m, "Audit fee")]), Guid.NewGuid(), Guid.NewGuid(), null, null, 1, at)]);
        var journals = new AdjustmentJournalFixture();
        await using var app = await CreateAppAsync(services =>
        {
            services.AddSingleton(sp =>
            {
                h.UseQueue(sp.GetRequiredService<IReconciliationBreakQueueRepository>(), ledger);
                return h.Service;
            });
            journals.Register(services);
        }, currentUserPermissions: UserPermission.ModifySecurityMaster | UserPermission.ManageLedgerReports |
            (loanAccess ? UserPermission.ManageDirectLending : UserPermission.None), currentUserTenantId: h.Item.TenantId, currentUserCompanyId: h.Item.CompanyId);
        (await app.Services.GetRequiredService<IReconciliationBreakQueueRepository>().CreateIfMissingAsync(new(h.Item.TenantId!, h.Item.CompanyId!), h.Item)).Should().BeTrue();
        var client = app.GetTestClient();
        var detail = (await client.GetFromJsonAsync<ReconciliationBreakQueueItem>(
            UiApiRoutes.ReconciliationBreakQueueById.Replace("{breakId}", h.Item.BreakId), ServerJsonOptions))!;
        var proposal = detail.BankProposal!;
        proposal.Settlements!.Select(option => option.Kind).Should().Equal(loanAccess ? ["Payable", "Loan"] : ["Payable"]);
        proposal.OffsetAccountPaths.Should().Equal(loanAccess ? ["Liabilities:Accrued", "Assets:Cash"] : ["Liabilities:Accrued"]);
        var request = new PrepareReconciliationBreakAdjustmentRequest(
            detail.BreakId, detail.Version, proposal.AccountingDate, detail.AccountingPeriodId!, proposal.Currency, proposal.OffsetAccountPaths[0],
            proposal.CashAccountPath, "Reviewed invoice.", ProposalFingerprint: proposal.Fingerprint, SettlementId: proposal.Settlements![0].Id);
        if (!loanAccess)
            (await client.PostAsJsonAsync(AdjustingJournalRoute(detail.BreakId), request with { SettlementId = $"loan:{Guid.NewGuid():D}" }, ServerJsonOptions))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var response = await client.PostAsJsonAsync(AdjustingJournalRoute(detail.BreakId), request, ServerJsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await response.Content.ReadFromJsonAsync<ReconciliationBreakAdjustmentResult>(ServerJsonOptions))!;
        saved.Draft.BankMovement!.Payable!.AccrualJournalEntryId.Should().Be(id);
    }

    private static LedgerJournalEntryRecord LoanDrawdown(BankProposalHarness h)
    {
        var (id, loan) = (Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        var at = new DateTimeOffset(h.Booking.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return new(new(id, at, "Loan drawdown funding",
            [new(Guid.NewGuid(), id, at, new LedgerAccount("Loan Principal", LedgerAccountType.Asset, FinancialAccountId: loan), 40m, 0m, "Loan drawdown funding"),
             new(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: loan), 0m, 40m, "Loan drawdown funding")],
            new JournalEntryMetadata(ActivityType: "loan.drawdown-booked", EffectiveDate: h.Booking,
                Tags: new Dictionary<string, string> { ["loanId"] = loan })), Guid.Parse(loan), Guid.NewGuid(), null, null, 1, at);
    }

    // The general queue fixture has no comparable values. A bank fee needs verified USD evidence.
    private static ReconciliationBreakQueueItem BuildBankFeeBreak(string breakId) =>
        BuildBreakQueueItem(breakId, AdjustmentLedgerBookId) with
        {
            Measures = [new(ReconciliationBreakMeasureKindDto.Value, 125m, 100m, 25m, 0m, "USD")]
        };

    private static async Task<ReconciliationBreakQueueItem> SeedInvestigatingBreakAsync(
        IReconciliationBreakQueueRepository repository,
        string breakId,
        bool withLedgerBook,
        bool cashMismatch = false)
    {
        var seeded = (withLedgerBook ? BuildBankFeeBreak(breakId) : BuildBreakQueueItem(breakId, null)) with
        {
            FundProfileId = "fund-alpha",
            AssignedTo = "controller-a",
            // The unrelated timing case retains its own evidence. It cannot borrow the fee journal.
            ResolutionCode = withLedgerBook ? "LedgerAdjusted" : "EvidenceAccepted",
            EvidenceLinks = withLedgerBook ? null : ["evidence:timing-confirmation"]
        };
        if (cashMismatch)
        {
            seeded = seeded with
            {
                Category = ReconciliationBreakCategory.CashMismatch,
                SourceType = "statement",
                AccountingPeriodId = "2026-06",
                AsOfDate = new DateOnly(2026, 6, 30)
            };
        }
        (await repository.CreateIfMissingAsync(TestReconciliationQueueScope, seeded)).Should().BeTrue();
        var current = (await repository.GetByIdAsync(TestReconciliationQueueScope, breakId))!;
        var investigating = await repository.ApplyCaseworkCommandAsync(TestReconciliationQueueScope, new ReconciliationCaseworkCommand(
            breakId, ReconciliationCaseworkAction.TransitionStatus, "controller-a", $"{breakId}:investigate", $"{breakId}:investigate",
            "unit-test", current.Version, Reason: "Investigating the June cash variance.",
            Status: ReconciliationCaseLifecycleState.Investigating));
        investigating.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success, investigating.Error);
        return investigating.Item!;
    }

    private static PrepareReconciliationBreakAdjustmentRequest AdjustmentRequest(ReconciliationBreakQueueItem item)
        => new(
            item.BreakId,
            item.Version,
            new DateOnly(2026, 6, 30),
            "2026-06",
            "usd",
            "Expenses/Bank Fees",
            "Assets/Cash",
            "Unbooked bank fee found on the June statement.");

    private static ReconciliationBulkCaseworkRequest BulkResolveRequest(string operationId, IReadOnlyList<string> breakIds)
        => BulkRequest(operationId, ReconciliationCaseworkAction.Resolve, breakIds, dryRun: true) with
        {
            Reason = "June variances explained.",
            Note = "June variances explained.",
            RootCauseCode = "LedgerClassification",
            ResolutionCode = null,
            EvidenceLinks = []
        };

    private static ReconciliationCaseworkCommand SignOffCommand(ReconciliationBreakQueueItem item, string commandId)
        => new(
            item.BreakId,
            ReconciliationCaseworkAction.SignOff,
            Actor: "browser-spoof",
            CommandId: commandId,
            CorrelationId: commandId,
            Source: "browser-workstation",
            ExpectedVersion: item.Version,
            Note: "June bank-fee correction reviewed.");

    private static string SignOffRoute(string breakId)
        => UiApiRoutes.ReconciliationBreakSignOff.Replace("{breakId}", Uri.EscapeDataString(breakId));

    private static string AdjustingJournalRoute(string breakId)
        => UiApiRoutes.ReconciliationBreakAdjustingJournal.Replace("{breakId}", Uri.EscapeDataString(breakId));

    /// <summary>
    /// Stands in for the manual journal workbench at its storage boundary: it keeps prepared drafts
    /// so a test can move a journal through Submitted, Approved and Posted.
    /// </summary>
    private sealed class AdjustmentJournalFixture
    {
        private readonly Dictionary<Guid, ManualJournalEntryDraftDto> _drafts = [];

        public int SaveCount { get; private set; }

        public void Register(IServiceCollection services)
        {
            var store = Substitute.For<IManualJournalEntryDraftStore>();
            store.GetAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>(), Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(call => _drafts.GetValueOrDefault(call.ArgAt<Guid>(1)));
            services.AddSingleton(sp => new ReconciliationBreakAdjustmentService(
                sp.GetRequiredService<IReconciliationBreakQueueRepository>(), store, SaveAsync,
                reviewBank: sp.GetService<BankJournalReviewAdapter>() is { } bank ? bank.ReviewProposalAsync : null,
                prepareSettlement: sp.GetService<BankJournalReviewAdapter>() is { } settlements ? settlements.PrepareSettlementAsync : null));
        }

        public void SetStatus(Guid journalEntryId, ManualJournalEntryStatusDto status)
            => _drafts[journalEntryId] = _drafts[journalEntryId] with { Status = status };

        private Task<ManualJournalEntryDraftDto> SaveAsync(SaveManualJournalEntryDraftRequest request, CancellationToken _)
        {
            SaveCount++;
            var draft = request.Draft with { Version = 1 };
            _drafts[draft.JournalEntryId] = draft;
            return Task.FromResult(draft);
        }
    }
}
