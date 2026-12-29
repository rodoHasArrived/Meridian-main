#if WINDOWS
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class SecurityPassportEditorViewModelTests
{
    private static readonly Guid SecurityId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void ClassifyWorkbenchError_MapsStatusAndCodeToOperatorMessage()
    {
        SecurityPassportEditorViewModel
            .ClassifyWorkbenchError(409, "{\"error\":\"version-conflict\",\"currentVersion\":9}")
            .Should().Contain("v9");
        SecurityPassportEditorViewModel
            .ClassifyWorkbenchError(409, "{\"error\":\"revision-state-conflict\",\"message\":\"not approved\"}")
            .Should().Be("not approved");
        SecurityPassportEditorViewModel
            .ClassifyWorkbenchError(422, "{\"error\":\"workflow-required\"}")
            .Should().Contain("approval workflow");
        SecurityPassportEditorViewModel.ClassifyWorkbenchError(403, null).Should().Contain("permission");
        SecurityPassportEditorViewModel.ClassifyWorkbenchError(401, null).Should().Contain("authenticated");
    }

    [Fact]
    public async Task SchemaPicker_FillsFieldPath_OffersChoices_AndBlocksInvalidValues()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.GetAssetClassDefinitionAsync("Equity", Arg.Any<CancellationToken>())
            .Returns(Meridian.Contracts.SecurityMaster.SecurityAssetClassRegistry.ToDto(
                Meridian.Contracts.SecurityMaster.SecurityAssetClassRegistry.Get("Equity")));
        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            Justification = "Prospectus supplement"
        };

        await viewModel.LoadSchemaAsync("Equity");

        viewModel.HasSchemaFields.Should().BeTrue();
        viewModel.SchemaFields.Should().NotContain(field => field.Key == "preferredTerms", "nested blocks use the term-block route");
        viewModel.SelectedSchemaField = viewModel.SchemaFields.Single(field => field.Key == "classification");
        viewModel.FieldPath.Should().Be("assetSpecificTerms.classification");
        viewModel.SchemaValueChoices.Should().Contain("Preferred");

        viewModel.NewValue = "NotAClassification";
        viewModel.SchemaValueError.Should().NotBeNull();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeFalse();

        viewModel.NewValue = "Preferred";
        viewModel.SchemaValueError.Should().BeNull();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeTrue();

        viewModel.FieldPath = "EconomicDefinition.Coupon";
        viewModel.SelectedSchemaField.Should().BeNull("a typed path detaches the picked term");
    }

    [Fact]
    public void PublishCommand_IsDisabledUntilApproved()
    {
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            SecurityId = SecurityId,
            Version = 7
        };

        viewModel.PublishCommand.CanExecute(null).Should().BeFalse();

        viewModel.RevisionState = SecurityMasterRevisionStateDto.Approved;
        viewModel.PublishCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task SaveDraft_PostsLoadedVersionAndAdvancesLifecycle()
    {
        UpdateSecurityFieldRequest? captured = null;
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.UpdateFieldAsync(SecurityId, Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterEditResultDto>.Ok(EditResult(SecurityMasterRevisionStateDto.Draft, 8))).AndDoes(callInfo => { var request = callInfo.ArgAt<UpdateSecurityFieldRequest>(1); captured = request; });

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            FieldPath = "EconomicDefinition.Coupon",
            Justification = "Vendor confirmation #4821."
        };

        viewModel.SaveDraftCommand.CanExecute(null).Should().BeTrue();
        await viewModel.SaveDraftCommand.ExecuteAsync(null);

        captured.Should().NotBeNull();
        captured!.ExpectedVersion.Should().Be(7);
        captured.FieldPath.Should().Be("EconomicDefinition.Coupon");
        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Draft);
        viewModel.Version.Should().Be(8);
        viewModel.SubmitCommand.CanExecute(null).Should().BeTrue();
        viewModel.BannerIsError.Should().BeFalse();
    }

    [Fact]
    public async Task SaveDraft_OnVersionConflict_RaisesReloadBanner()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.UpdateFieldAsync(SecurityId, Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterEditResultDto>.Fail("{\"error\":\"version-conflict\",\"currentVersion\":9}", 409));

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            FieldPath = "EconomicDefinition.Coupon",
            Justification = "reason"
        };

        await viewModel.SaveDraftCommand.ExecuteAsync(null);

        viewModel.BannerIsError.Should().BeTrue();
        viewModel.HasBanner.Should().BeTrue();
        viewModel.BannerText.Should().Contain("v9");
        viewModel.RevisionState.Should().BeNull();
    }

    [Fact]
    public async Task Submit_StoresWorkflowVersionInExpectedWorkflowVersion_NotPassportVersion()
    {
        // A workflow-backed submit returns the operations approval-workflow version, which must feed the
        // next ExpectedWorkflowVersion (so Approve matches) and must NOT overwrite the passport token.
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.SubmitRevisionAsync(SecurityId, Arg.Any<SubmitSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterEditResultDto>.Ok(EditResult(SecurityMasterRevisionStateDto.Submitted, version: 42)));

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            RevisionId = Guid.NewGuid(),
            RevisionState = SecurityMasterRevisionStateDto.Draft,
            WorkflowId = Guid.NewGuid(),
            ExpectedWorkflowVersion = 1,
            Reviewer = "independent.reviewer"
        };

        await viewModel.SubmitCommand.ExecuteAsync(null);

        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Submitted);
        viewModel.ExpectedWorkflowVersion.Should().Be(42, "the returned workflow version drives the next gate command");
        viewModel.Version.Should().Be(7, "the passport optimistic token must not be clobbered by the workflow version");
        viewModel.ApproveCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void ResolveConflictCommand_IsDisabledUntilConflictInputsArePresent()
    {
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            SecurityId = SecurityId,
            Version = 7
        };

        viewModel.ResolveConflictCommand.CanExecute(null).Should().BeFalse();

        viewModel.ConflictId = Guid.NewGuid();
        viewModel.ChosenWinnerSource = "ProviderB";
        viewModel.ResolveConflictCommand.CanExecute(null).Should().BeFalse("a reason is still required");

        viewModel.ConflictReason = "Vendor B confirmed the corporate action.";
        viewModel.ResolveConflictCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task ResolveConflict_PostsChosenWinnerAndAdvancesPassportVersion()
    {
        var conflictId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        ResolveSourceConflictRequest? captured = null;
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.ResolveConflictAsync(SecurityId, Arg.Any<ResolveSourceConflictRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterConflictResolutionDto>.Ok(
                new SecurityMasterConflictResolutionDto(
                    ConflictId: conflictId,
                    PolicyWinnerSource: "ProviderA",
                    ChosenWinnerSource: "ProviderB",
                    IsPolicyDeviation: true,
                    Reason: "Vendor B confirmed the corporate action.",
                    NewVersion: 9))).AndDoes(callInfo => { var request = callInfo.ArgAt<ResolveSourceConflictRequest>(1); captured = request; });

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            ConflictId = conflictId,
            ChosenWinnerSource = "ProviderB",
            ConflictReason = "Vendor B confirmed the corporate action.",
            AcknowledgePolicyDeviation = true
        };

        await viewModel.ResolveConflictCommand.ExecuteAsync(null);

        captured.Should().NotBeNull();
        captured!.ConflictId.Should().Be(conflictId);
        captured.ExpectedVersion.Should().Be(7, "the passport version is the optimistic-concurrency token");
        captured.ChosenWinnerSource.Should().Be("ProviderB");
        captured.AcknowledgePolicyDeviation.Should().BeTrue();
        viewModel.Version.Should().Be(9, "the resolution result advances the passport version");
        viewModel.RevisionState.Should().BeNull("conflict resolution does not touch the draft lifecycle");
        viewModel.BannerIsError.Should().BeFalse();
        viewModel.StatusText.Should().Contain("policy deviation");

        // The resolved conflict is terminal: its inputs are cleared so the completed request is not
        // preserved or re-executed against the new version.
        viewModel.ConflictId.Should().BeNull();
        viewModel.ChosenWinnerSource.Should().BeEmpty();
        viewModel.ConflictReason.Should().BeEmpty();
        viewModel.AcknowledgePolicyDeviation.Should().BeFalse();
        viewModel.ResolveConflictCommand.CanExecute(null).Should().BeFalse("the resolved conflict must not be re-submittable");
    }

    [Fact]
    public async Task ResolveConflict_OnVersionConflict_RaisesReloadBanner()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.ResolveConflictAsync(SecurityId, Arg.Any<ResolveSourceConflictRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterConflictResolutionDto>.Fail("{\"error\":\"version-conflict\",\"currentVersion\":11}", 409));

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            ConflictId = Guid.NewGuid(),
            ChosenWinnerSource = "ProviderB",
            ConflictReason = "reason"
        };

        await viewModel.ResolveConflictCommand.ExecuteAsync(null);

        viewModel.BannerIsError.Should().BeTrue();
        viewModel.BannerText.Should().Contain("v11");
        viewModel.Version.Should().Be(7, "a rejected resolution must not advance the optimistic token");
    }

    [Fact]
    public void Writes_AreDisabledUntilAPassportIsLoaded()
    {
        // Opened from shell navigation without a passport context: SecurityId is empty, so no governed
        // write may post against the all-zero security id even once field inputs are present.
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            FieldPath = "EconomicDefinition.Coupon",
            Justification = "Vendor confirmation #4821."
        };

        viewModel.HasLoadedPassport.Should().BeFalse();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeFalse();

        viewModel.SecurityId = SecurityId;

        viewModel.HasLoadedPassport.Should().BeTrue();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Parameter_HydratesIdentityAndConcurrencyTokenFromNavigationContext()
    {
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            Parameter = new SecurityPassportEditorParameter(
                SecurityId: SecurityId,
                Version: 12,
                Symbol: "ACME",
                AssetClass: "Equity",
                FundProfileId: "fund-1")
        };

        viewModel.SecurityId.Should().Be(SecurityId);
        viewModel.Version.Should().Be(12);
        viewModel.Symbol.Should().Be("ACME");
        viewModel.AssetClass.Should().Be("Equity");
        viewModel.FundProfileId.Should().Be("fund-1");
        viewModel.HasLoadedPassport.Should().BeTrue();
        viewModel.RevisionState.Should().BeNull("a freshly-loaded passport has no working revision");
    }

    [Fact]
    public void Parameter_RehydrationClearsPriorWriteInputs()
    {
        // The editor instance is reused across contextual launches, so hydrating a new passport must
        // clear the previous security's field-edit, conflict, and approval inputs — otherwise a stale
        // draft could post against the newly assigned security id.
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            Parameter = new SecurityPassportEditorParameter(SecurityId, Version: 7),
            FieldPath = "EconomicDefinition.Coupon",
            NewValue = "5.25",
            EffectiveFrom = new DateTime(2026, 4, 20),
            Justification = "first edit",
            ConflictId = Guid.NewGuid(),
            ChosenWinnerSource = "ProviderB",
            ConflictReason = "reason",
            AcknowledgePolicyDeviation = true,
            WorkflowId = Guid.NewGuid(),
            ExpectedWorkflowVersion = 3,
            Reviewer = "independent.reviewer",
            ReportPackId = "rp-1"
        };

        var nextSecurityId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        viewModel.Parameter = new SecurityPassportEditorParameter(nextSecurityId, Version: 12, AssetClass: "Bond");

        viewModel.SecurityId.Should().Be(nextSecurityId);
        viewModel.Version.Should().Be(12);
        viewModel.AssetClass.Should().Be("Bond");
        viewModel.FieldPath.Should().BeEmpty();
        viewModel.NewValue.Should().BeNull();
        viewModel.EffectiveFrom.Should().BeNull();
        viewModel.Justification.Should().BeEmpty();
        viewModel.ConflictId.Should().BeNull();
        viewModel.ChosenWinnerSource.Should().BeEmpty();
        viewModel.ConflictReason.Should().BeEmpty();
        viewModel.AcknowledgePolicyDeviation.Should().BeFalse();
        viewModel.WorkflowId.Should().BeNull();
        viewModel.ExpectedWorkflowVersion.Should().Be(0);
        viewModel.Reviewer.Should().BeEmpty();
        viewModel.ReportPackId.Should().BeEmpty();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeFalse("the field-edit inputs were reset");
    }

    [Fact]
    public async Task Approve_SendsTheImpactReceiptAndTheEndDateTheReviewerSaw()
    {
        var revisionId = Guid.NewGuid();
        var until = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);
        var receiptId = new string('a', 64);
        ApproveSecurityMasterRevisionRequest? sent = null;
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.GetCorrectionWindowAsync(SecurityId, revisionId, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityCorrectionWindowDto>.Ok(new SecurityCorrectionWindowDto(
                SecurityId, revisionId, "assetSpecificTerms.couponRate", new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
                until, 4, "5.5", "6", ["callSchedule"])));
        client.CreateImpactPreviewAsync(SecurityId, revisionId, Arg.Any<CreateSecurityMasterImpactPreviewRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterImpactPreviewReceipt>.Ok(new SecurityMasterImpactPreviewReceipt(
                "1", new SecurityMasterImpactScope("tenant", "company"), SecurityId, revisionId, 7, "r", "t", null!, null!,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                new SecurityAffectedLedgerBooksResult(SecurityImpactCompleteness.Complete, [], "basis", []), [],
                new SecurityReleasedReportImpact(SecurityImpactCompleteness.Complete, [], "f", []), null, null, [], "d", receiptId)));
        client.ApproveRevisionAsync(SecurityId, Arg.Do<ApproveSecurityMasterRevisionRequest>(request => sent = request), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterEditResultDto>.Fail("stop here", 422));

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            Parameter = new SecurityPassportEditorParameter(
                SecurityId, Version: 7, RevisionId: revisionId, RevisionState: SecurityMasterRevisionStateDto.Submitted)
        };
        await viewModel.LoadCorrectionWindowAsync();

        viewModel.CorrectionWindowText.Should().Contain("until 2026-07-01").And.Contain("version 4").And.Contain("callSchedule");
        viewModel.ApproveCommand.CanExecute(null).Should().BeFalse("the end date has not been acknowledged");

        await viewModel.CreateImpactEvidenceCommand.ExecuteAsync(null);
        viewModel.CorrectionEndSeen = true;
        await viewModel.ApproveCommand.ExecuteAsync(null);

        sent.Should().NotBeNull();
        sent!.ImpactReceiptId.Should().Be(receiptId);
        sent.AcknowledgedGovernsUntil.Should().Be(until);
    }

    [Fact]
    public void ProposedSecurity_CanBeSubmittedButNotFieldEdited()
    {
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            Parameter = new SecurityPassportEditorParameter(
                SecurityId, Version: 0, Symbol: "Bond: Example", RevisionId: Guid.NewGuid(),
                RevisionState: SecurityMasterRevisionStateDto.Draft, IsNewSecurity: true),
            FieldPath = "EconomicDefinition.Coupon",
            Justification = "typed by mistake"
        };

        viewModel.SubmitCommand.CanExecute(null).Should().BeTrue();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeFalse("there is no record to edit yet");
        viewModel.CreateImpactEvidenceCommand.CanExecute(null).Should().BeFalse("there are no canonical terms to compare");
    }

    [Fact]
    public async Task Publish_ClearsCompletedSession_SoItIsNotPreservedOnReuse()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        var revisionId = Guid.NewGuid();
        client.PublishRevisionAsync(SecurityId, Arg.Any<PublishSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityPublicationReceipt>.Ok(new SecurityPublicationReceipt(
                SecurityId: SecurityId,
                RevisionId: revisionId,
                NewVersion: 9,
                RestatementRequired: false,
                RestatementCandidates: Array.Empty<RestatementCandidateDto>())));

        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            RevisionId = revisionId,
            RevisionState = SecurityMasterRevisionStateDto.Approved,
            FieldPath = "EconomicDefinition.Coupon",
            Justification = "vendor confirmation"
        };

        viewModel.HasUnsavedWork.Should().BeTrue();

        await viewModel.PublishCommand.ExecuteAsync(null);

        // A published session is terminal: the working revision and inputs are cleared so a reused editor
        // re-hydrates to the new version instead of re-staging the just-published edit.
        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Published);
        viewModel.StatusText.Should().Be("Published at v9. No restatement required.");
        viewModel.Version.Should().Be(9);
        viewModel.HasUnsavedWork.Should().BeFalse();
        viewModel.FieldPath.Should().BeEmpty();
        viewModel.SaveDraftCommand.CanExecute(null).Should().BeFalse("the published edit must not be re-stageable");
    }

    [Theory]
    [InlineData(0, "Review the affected period in Reporting.")]
    [InlineData(1, "1 report pack proposed for review.")]
    [InlineData(2, "2 report packs proposed for review.")]
    public async Task Publish_RequiredDecisionDoesNotDependOnTheCandidateCount(int count, string expected)
    {
        var revisionId = Guid.NewGuid();
        var reports = Enumerable.Range(0, count)
            .Select(_ => new RestatementCandidateDto(Guid.NewGuid(), Guid.NewGuid(), "2026-Q1", "Coupon", []))
            .ToArray();
        var result = new SecurityPublicationReceipt(SecurityId, revisionId, 9, true, reports);
        var editor = ApprovedEditor(revisionId, Task.FromResult(ApiResponse<SecurityPublicationReceipt>.Ok(result)));

        await editor.PublishCommand.ExecuteAsync(null);

        editor.StatusText.Should().StartWith("Published at v9. Restatement required.")
            .And.Contain(expected).And.NotContain("0 report");
        editor.PublishCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void Publish_RequiresAnExplicitVersionIncludingZero()
    {
        var revisionId = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { securityId = SecurityId, revisionId, restatementRequired = false });
        Action read = () => JsonSerializer.Deserialize<SecurityPublicationReceipt>(json, Meridian.Ui.Services.DesktopJsonOptions.Api);
        read.Should().Throw<JsonException>();

        var result = new SecurityMasterPublishResultDto(SecurityId, revisionId, 0, false, [], []);
        var wire = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        var receipt = JsonSerializer.Deserialize<SecurityPublicationReceipt>(wire, Meridian.Ui.Services.DesktopJsonOptions.Api)!;
        receipt.NewVersion.Should().Be(0);
        receipt.RestatementRequired.Should().BeFalse();
    }

    [Fact]
    public async Task Publish_MissingDecisionIsNotInterpretedAsFalse()
    {
        var revisionId = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { securityId = SecurityId, revisionId, newVersion = 9, restatementCandidates = Array.Empty<object>() });
        var result = JsonSerializer.Deserialize<SecurityPublicationReceipt>(json, Meridian.Ui.Services.DesktopJsonOptions.Api)!;
        var editor = ApprovedEditor(revisionId, Task.FromResult(ApiResponse<SecurityPublicationReceipt>.Ok(result)));

        await editor.PublishCommand.ExecuteAsync(null);

        editor.StatusText.Should().Contain("Published at v9. Restatement status unavailable.");
        editor.StatusText.Should().NotContain("No restatement required");
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("accepted")]
    [InlineData("refused")]
    [InlineData("wrong revision")]
    public async Task Publish_WithoutMatchingReceiptDoesNotConsumeTheRevision(string outcome)
    {
        var revisionId = Guid.NewGuid();
        var response = outcome switch
        {
            "refused" => ApiResponse<SecurityPublicationReceipt>.Fail("forbidden", 403),
            "empty" => ApiResponse<SecurityPublicationReceipt>.Ok(null!),
            "accepted" => ApiResponse<SecurityPublicationReceipt>.Ok(new(SecurityId, revisionId, 9, false, []), 202),
            _ => ApiResponse<SecurityPublicationReceipt>.Ok(new(SecurityId, Guid.NewGuid(), 9, false, []))
        };
        var editor = ApprovedEditor(revisionId, Task.FromResult(response));

        await editor.PublishCommand.ExecuteAsync(null);

        editor.BannerIsError.Should().BeTrue();
        editor.StatusText.Should().BeEmpty();
        editor.Version.Should().Be(7);
        editor.RevisionId.Should().Be(revisionId);
        editor.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Approved);
    }

    [Fact]
    public async Task Publish_LateReceiptDoesNotReplaceAnotherPassport()
    {
        var pending = new TaskCompletionSource<ApiResponse<SecurityPublicationReceipt>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var revisionId = Guid.NewGuid();
        var editor = ApprovedEditor(revisionId, pending.Task);
        var publish = editor.PublishCommand.ExecuteAsync(null);
        editor.Parameter = new SecurityPassportEditorParameter(Guid.NewGuid(), 12, "NEXT");
        pending.SetResult(ApiResponse<SecurityPublicationReceipt>.Ok(new(SecurityId, revisionId, 9, true, [])));
        await publish;

        editor.StatusText.Should().Contain("NEXT").And.NotContain("Published");
        editor.Version.Should().Be(12);
        editor.BannerIsError.Should().BeFalse();
    }

    private static SecurityPassportEditorViewModel ApprovedEditor(Guid revisionId, Task<ApiResponse<SecurityPublicationReceipt>> reply)
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.PublishRevisionAsync(SecurityId, Arg.Any<PublishSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(reply);
        return new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId, Version = 7, RevisionId = revisionId, RevisionState = SecurityMasterRevisionStateDto.Approved
        };
    }

    [Fact]
    public async Task HistoricalWindow_StagesADraftWithUtcDates_AndHandsItToSubmit()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        ProposeHistoricalIdentifierWindowRequest? captured = null;
        client.ProposeHistoricalIdentifierWindowAsync(SecurityId, Arg.Any<ProposeHistoricalIdentifierWindowRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterEditResultDto>.Ok(EditResult(SecurityMasterRevisionStateDto.Draft, 7)))
            .AndDoes(call => { var request = call.ArgAt<ProposeHistoricalIdentifierWindowRequest>(1); captured = request; });
        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            FundProfileId = "fund-1"
        };

        viewModel.ProposeHistoricalWindowCommand.CanExecute(null).Should().BeFalse("an empty form cannot be staged");
        viewModel.WindowValue = "FB";
        viewModel.WindowValidFrom = new DateTime(2012, 5, 18);
        viewModel.WindowValidTo = new DateTime(2022, 6, 9);
        viewModel.WindowEvidenceReference = "evidence-vault://sm/meta-rename";
        viewModel.WindowBlockedReason.Should().Contain("justification");
        viewModel.ProposeHistoricalWindowCommand.CanExecute(null).Should().BeFalse();
        viewModel.WindowJustification = "Listed as FB until the 2022 ticker change.";
        viewModel.WindowBlockedReason.Should().BeNull();
        viewModel.HasUnsavedWork.Should().BeTrue();

        await viewModel.ProposeHistoricalWindowCommand.ExecuteAsync(null);

        captured.Should().NotBeNull();
        captured!.Kind.Should().Be(Meridian.Contracts.SecurityMaster.SecurityIdentifierKind.Ticker);
        captured.Value.Should().Be("FB");
        captured.Provider.Should().BeNull();
        captured.ValidFrom.Should().Be(new DateTimeOffset(2012, 5, 18, 0, 0, 0, TimeSpan.Zero));
        captured.ValidTo.Should().Be(new DateTimeOffset(2022, 6, 9, 0, 0, 0, TimeSpan.Zero));
        captured.ExpectedVersion.Should().Be(7);
        captured.FundProfileId.Should().Be("fund-1");
        captured.Actor.Should().BeEmpty("the proposer is server-derived from the session");
        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Draft);
        viewModel.SubmitCommand.CanExecute(null).Should().BeTrue();
        viewModel.WindowValue.Should().BeEmpty("the staged window's inputs are cleared");
        viewModel.WindowBlockedReason.Should().Contain("Publish or discard the current revision");
        viewModel.ProposeHistoricalWindowCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void HistoricalWindow_UsesTheServerRules_ForProviderSymbolsAndFutureStarts()
    {
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            SecurityId = SecurityId,
            Version = 7,
            WindowValue = "FB",
            WindowValidFrom = new DateTime(2012, 5, 18),
            WindowEvidenceReference = "evidence-vault://sm/x",
            WindowJustification = "Because."
        };
        viewModel.ProposeHistoricalWindowCommand.CanExecute(null).Should().BeTrue();

        viewModel.WindowKind = Meridian.Contracts.SecurityMaster.SecurityIdentifierKind.ProviderSymbol;
        viewModel.WindowProviderLabel.Should().Be("Provider (required)");
        viewModel.WindowBlockedReason.Should().Contain("provider");
        viewModel.ProposeHistoricalWindowCommand.CanExecute(null).Should().BeFalse();

        viewModel.WindowProvider = "polygon";
        viewModel.WindowValidFrom = DateTime.UtcNow.Date.AddDays(1);
        viewModel.WindowBlockedReason.Should().Contain("start before");
        viewModel.WindowKinds.Should().NotContain(option => option.Kind == Meridian.Contracts.SecurityMaster.SecurityIdentifierKind.Unknown);
        viewModel.WindowKinds.Should().Contain(option => option.Label == "ISIN");
    }

    [Fact]
    public async Task HistoricalWindow_RefusedProposal_ShowsTheServerReasonAndKeepsTheInput()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.ProposeHistoricalIdentifierWindowAsync(SecurityId, Arg.Any<ProposeHistoricalIdentifierWindowRequest>(), Arg.Any<CancellationToken>()).Returns(ApiResponse<SecurityMasterEditResultDto>.Fail(
                "{\"error\":\"unprocessable\",\"message\":\"Historical identifier window refused: duplicate.\"}", 422));
        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            WindowValue = "FB",
            WindowValidFrom = new DateTime(2012, 5, 18),
            WindowEvidenceReference = "evidence-vault://sm/x",
            WindowJustification = "Because."
        };

        await viewModel.ProposeHistoricalWindowCommand.ExecuteAsync(null);

        viewModel.BannerIsError.Should().BeTrue();
        viewModel.BannerText.Should().Contain("refused: duplicate");
        viewModel.WindowValue.Should().Be("FB");
        viewModel.RevisionState.Should().BeNull();
    }

    [Fact]
    public async Task SaveDraft_WhenFieldAlreadyStaged_NamesTheFirstStagerInTheBanner()
    {
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.UpdateFieldAsync(SecurityId, Arg.Any<UpdateSecurityFieldRequest>(), Arg.Any<CancellationToken>()).Returns(ApiResponse<SecurityMasterEditResultDto>.Fail(
                "{\"error\":\"field-already-staged\",\"message\":\"already staged\",\"fieldPath\":\"EconomicDefinition.Coupon\","
                + "\"revisionId\":\"33333333-3333-3333-3333-333333333333\",\"stagedBy\":\"alice.ops\",\"state\":\"Draft\"}",
                409));
        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            FieldPath = "EconomicDefinition.Coupon",
            NewValue = "5.25",
            Justification = "Prospectus supplement"
        };

        await viewModel.SaveDraftCommand.ExecuteAsync(null);

        viewModel.BannerIsError.Should().BeTrue();
        viewModel.BannerText.Should().Be(
            "alice.ops already has an open revision on EconomicDefinition.Coupon. Publish or discard it before staging another value.");
        viewModel.RevisionId.Should().BeNull("a refused stage creates no working revision");
        viewModel.FieldPath.Should().Be("EconomicDefinition.Coupon", "the operator's input survives the refusal");
    }

    [Fact]
    public async Task ResolveConflict_WithPendingRevision_AdoptsTheStagedDraftAsTheWorkingRevision()
    {
        var conflictId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var pendingRevisionId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.ResolveConflictAsync(SecurityId, Arg.Any<ResolveSourceConflictRequest>(), Arg.Any<CancellationToken>()).Returns(ApiResponse<SecurityMasterConflictResolutionDto>.Ok(
                new SecurityMasterConflictResolutionDto(conflictId, "ProviderA", "ProviderB", true, "Vendor B confirmed.", 7)
                {
                    PendingRevisionId = pendingRevisionId
                }));
        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            ConflictId = conflictId,
            ChosenWinnerSource = "ProviderB",
            ConflictReason = "Vendor B confirmed.",
            AcknowledgePolicyDeviation = true
        };

        await viewModel.ResolveConflictCommand.ExecuteAsync(null);

        viewModel.RevisionId.Should().Be(pendingRevisionId);
        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Draft);
        viewModel.Version.Should().Be(7, "staging a draft does not advance the passport");
        viewModel.StatusText.Should().Contain("ProviderB").And.Contain("approved and published");
        viewModel.SubmitCommand.CanExecute(null).Should().BeTrue("the staged draft goes through the ordinary approval path");
        viewModel.DiscardRevisionCommand.CanExecute(null).Should().BeTrue();
        viewModel.ConflictId.Should().BeNull("the request is complete; re-sending it would stage a second draft");
    }

    [Fact]
    public async Task DiscardRevision_PostsTheWorkingRevision_AndFreesTheField()
    {
        var revisionId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        DiscardSecurityMasterRevisionRequest? captured = null;
        var client = Substitute.For<IWorkstationSecurityMasterApiClient>();
        client.DiscardRevisionAsync(SecurityId, Arg.Any<DiscardSecurityMasterRevisionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ApiResponse<SecurityMasterEditResultDto>.Ok(
                EditResult(SecurityMasterRevisionStateDto.Rejected, 7) with { RevisionId = revisionId }))
            .AndDoes(call => { var request = call.ArgAt<DiscardSecurityMasterRevisionRequest>(1); captured = request; });
        var viewModel = new SecurityPassportEditorViewModel(client)
        {
            SecurityId = SecurityId,
            Version = 7,
            RevisionId = revisionId,
            RevisionState = SecurityMasterRevisionStateDto.Approved
        };
        viewModel.DiscardRevisionCommand.CanExecute(null).Should().BeFalse("an approved revision is published, not discarded");

        viewModel.RevisionState = SecurityMasterRevisionStateDto.Submitted;
        viewModel.DiscardRevisionCommand.CanExecute(null).Should().BeTrue();
        await viewModel.DiscardRevisionCommand.ExecuteAsync(null);

        captured.Should().NotBeNull();
        captured!.RevisionId.Should().Be(revisionId);
        captured.Actor.Should().BeEmpty("the server derives the actor from the session");
        viewModel.RevisionId.Should().BeNull();
        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Rejected);
        viewModel.HasUnsavedWork.Should().BeFalse();
        viewModel.StatusText.Should().Contain("discarded");
    }

    [Fact]
    public void Parameter_WithRevision_OpensTheEditorOnThatRevision()
    {
        var revisionId = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var viewModel = new SecurityPassportEditorViewModel(Substitute.For<IWorkstationSecurityMasterApiClient>())
        {
            Parameter = new SecurityPassportEditorParameter(SecurityId, 12, "ACME", RevisionId: revisionId,
                RevisionState: SecurityMasterRevisionStateDto.Approved)
        };

        viewModel.RevisionId.Should().Be(revisionId);
        viewModel.RevisionState.Should().Be(SecurityMasterRevisionStateDto.Approved);
        viewModel.PublishCommand.CanExecute(null).Should().BeTrue("a reviewer opening an approved revision can publish it");
        viewModel.StatusText.Should().Contain(revisionId.ToString("D"));
    }

    private static SecurityMasterEditResultDto EditResult(SecurityMasterRevisionStateDto state, long version)
        => new(
            SecurityId: SecurityId,
            RevisionId: Guid.NewGuid(),
            NewVersion: version,
            State: state,
            ChangeEntry: new SecurityMasterChangeHistoryItemDto(
                ChangeId: Guid.NewGuid().ToString("N"),
                StreamVersion: version,
                EventType: "OperatorFieldAnnotation",
                ChangedAtUtc: DateTimeOffset.UtcNow,
                EffectiveAtUtc: DateTimeOffset.UtcNow,
                Actor: "session.actor",
                Origin: "Operator",
                SourceSystem: "operator",
                SourceRecordId: null,
                Reason: "reason",
                Summary: "summary",
                ChangedFields: new[] { "EconomicDefinition.Coupon" },
                ChangedFieldsSummary: "EconomicDefinition.Coupon"));
}
#endif
