#if WINDOWS
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels;
using NSubstitute.ExceptionExtensions;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.Tests.ViewModels;

public sealed class SecurityMasterEditViewModelTests
{
    [Fact]
    public void CreateNew_UsesCatalogAssetClassesAndIdentifierPreferences()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateViewModel();

            viewModel.AssetClasses.Should().BeEquivalentTo(SecurityAssetClassCatalog.AssetClasses);

            viewModel.AssetClass = "Option";

            viewModel.IdentifierKinds.Should().Contain("OccOptionSymbol");
            viewModel.SupportsSelectedAssetClassCreateWorkflow.Should().BeFalse();

            viewModel.AssetClass = "Equity";

            viewModel.IdentifierKinds.Should().Contain("Ticker");
            viewModel.SupportsSelectedAssetClassCreateWorkflow.Should().BeTrue();
        });
    }

    [Fact]
    public void LoadForEdit_LoadsCommonTermsAndLocksUnsafeIdentityEdits()
    {
        WpfTestThread.Run(() =>
        {
            var viewModel = CreateViewModel();

            viewModel.LoadForEdit(CreateSecurityDetail(
                assetClass: "Bond",
                identifierKind: SecurityIdentifierKind.Cusip,
                identifierValue: "037833100",
                commonTerms: new
                {
                    displayName = "Apple Senior Note",
                    currency = "USD",
                    exchange = "TRACE",
                    issuerName = "Apple Inc."
                },
                assetSpecificTerms: new
                {
                    schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                    maturity = "2030-01-15"
                }));

            viewModel.IsEditMode.Should().BeTrue();
            viewModel.Exchange.Should().Be("TRACE");
            viewModel.IssuerName.Should().Be("Apple Inc.");
            viewModel.PrimaryIdentifierKind.Should().Be("CUSIP");
            viewModel.CanChangeAssetClass.Should().BeFalse();
            viewModel.CanEditPrimaryIdentifier.Should().BeFalse();
            viewModel.AssetClassEditabilityHint.Should().Contain("fixed");
            viewModel.PrimaryIdentifierEditabilityHint.Should().Contain("read-only");
        });
    }

    [Fact]
    public void SavePageSource_BindsReadOnlyEditHints()
    {
        var xaml = File.ReadAllText(GetRepositoryFilePath(@"src\Meridian.Wpf\Views\SecurityMasterPage.xaml"));

        xaml.Should().Contain("{Binding EditVm.CanChangeAssetClass}");
        xaml.Should().Contain("{Binding EditVm.AssetClassEditabilityHint}");
        xaml.Should().Contain("{Binding EditVm.CanEditPrimaryIdentifier}");
        xaml.Should().Contain("{Binding EditVm.PrimaryIdentifierEditabilityHint}");
    }

    [Fact]
    public void SaveAsync_WhenCreatingUnsupportedAssetClass_ShowsValidationErrorWithoutCallingService()
    {
        WpfTestThread.Run(async () =>
        {
            var service = Substitute.For<ISecurityMasterService>();
            var viewModel = CreateViewModel(service);
            viewModel.AssetClass = "Bond";
            viewModel.DisplayName = "Apple Senior Note";
            viewModel.Currency = "USD";
            viewModel.PrimaryIdentifierValue = "037833100";

            await viewModel.SaveCommand.ExecuteAsync(null);

            viewModel.HasErrors.Should().BeTrue();
            viewModel.ValidationErrors.Should().ContainSingle();
            viewModel.ValidationErrors[0].Should().Contain("Bond");
            viewModel.StatusText.Should().Contain("Create blocked");
            _ = service.DidNotReceive().CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void SaveAsync_WhenEditing_SendsCommonTermsAndAssetSpecificPatch()
    {
        WpfTestThread.Run(async () =>
        {
            AmendSecurityTermsRequest? capturedRequest = null;
            var detail = CreateSecurityDetail(
                assetClass: "Equity",
                identifierKind: SecurityIdentifierKind.Ticker,
                identifierValue: "AAPL",
                commonTerms: new
                {
                    displayName = "Apple Inc.",
                    currency = "USD",
                    exchange = "NASDAQ",
                    issuerName = "Apple Inc."
                },
                assetSpecificTerms: new
                {
                    schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                    classification = "Common"
                });
            var service = Substitute.For<ISecurityMasterService>();
            service.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>())
                .Returns(detail).AndDoes(callInfo => { var request = callInfo.ArgAt<AmendSecurityTermsRequest>(0); capturedRequest = request; });

            var viewModel = CreateViewModel(service);
            viewModel.LoadForEdit(detail);
            viewModel.DisplayName = "Apple Inc. Class A";
            viewModel.Currency = "USD";
            viewModel.Exchange = "XNAS";
            viewModel.IssuerName = "Apple Issuer";

            await viewModel.SaveCommand.ExecuteAsync(null);

            capturedRequest.Should().NotBeNull();
            capturedRequest!.CommonTerms.Should().NotBeNull();
            capturedRequest.CommonTerms!.Value.GetProperty("displayName").GetString().Should().Be("Apple Inc. Class A");
            capturedRequest.CommonTerms!.Value.GetProperty("currency").GetString().Should().Be("USD");
            capturedRequest.CommonTerms!.Value.GetProperty("exchange").GetString().Should().Be("XNAS");
            capturedRequest.CommonTerms!.Value.GetProperty("issuerName").GetString().Should().Be("Apple Issuer");
            capturedRequest.AssetSpecificTermsPatch.Should().NotBeNull();
            capturedRequest.AssetSpecificTermsPatch!.Value.GetProperty("classification").GetString().Should().Be("Common");
            viewModel.StatusText.Should().Contain("saved successfully");
            _ = service.Received().AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// The audit field records the signed-in operator. It previously carried the constant "User",
    /// which named nobody.
    /// </summary>
    [Fact]
    public void SaveAsync_WhenEditing_RecordsTheSignedInOperatorAsTheAuthor()
    {
        WpfTestThread.Run(async () =>
        {
            AmendSecurityTermsRequest? capturedRequest = null;
            var detail = CreateEquityDetail();
            var service = Substitute.For<ISecurityMasterService>();
            service.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>())
                .Returns(detail).AndDoes(callInfo => { var request = callInfo.ArgAt<AmendSecurityTermsRequest>(0); capturedRequest = request; });

            var viewModel = CreateViewModel(service, new StubAuthorizationSource("jordan.rivera"));
            viewModel.LoadForEdit(detail);
            viewModel.DisplayName = "Apple Inc. Class A";

            await viewModel.SaveCommand.ExecuteAsync(null);

            capturedRequest.Should().NotBeNull();
            capturedRequest!.UpdatedBy.Should().Be("jordan.rivera");

            // SourceSystem names the originating system for conflict precedence, not the actor.
            capturedRequest.SourceSystem.Should().Be("WPF-UI");
        });
    }

    /// <summary>
    /// With nobody signed in there is no honest author for the write, so the save is refused rather
    /// than recorded against a placeholder.
    /// </summary>
    [Fact]
    public void SaveAsync_WhenNoOperatorIsSignedIn_RefusesTheWrite()
    {
        WpfTestThread.Run(async () =>
        {
            var detail = CreateEquityDetail();

            // Strict with no setup: any call to the service fails the test.
            var service = Substitute.For<ISecurityMasterService>();

            var viewModel = CreateViewModel(service, new StubAuthorizationSource(actor: null));
            viewModel.LoadForEdit(detail);
            viewModel.DisplayName = "Apple Inc. Class A";

            viewModel.SaveCommand.CanExecute(null).Should().BeFalse();
            await viewModel.SaveCommand.ExecuteAsync(null);

            _ = service.DidNotReceive().AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public void SaveAsync_WhenOperatorIsViewOnly_RefusesTheWrite()
    {
        WpfTestThread.Run(async () =>
        {
            var detail = CreateEquityDetail();
            var service = Substitute.For<ISecurityMasterService>();
            var viewModel = CreateViewModel(
                service,
                new StubAuthorizationSource("desktop.viewer", hasModifyPermission: false));
            viewModel.LoadForEdit(detail);

            viewModel.SaveCommand.CanExecute(null).Should().BeFalse();
            await viewModel.SaveCommand.ExecuteAsync(null);

            _ = service.DidNotReceive().AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>());
        });
    }

    private static SecurityDetailDto CreateEquityDetail()
        => CreateSecurityDetail(
            assetClass: "Equity",
            identifierKind: SecurityIdentifierKind.Ticker,
            identifierValue: "AAPL",
            commonTerms: new
            {
                displayName = "Apple Inc.",
                currency = "USD",
                exchange = "NASDAQ",
                issuerName = "Apple Inc."
            },
            assetSpecificTerms: new
            {
                schemaVersion = SecurityMasterSchemaVersions.LegacyAssetSpecificTerms,
                classification = "Common"
            });

    /// <summary>
    /// The desktop lane reaches ISecurityMasterService in process, so this save is the last point
    /// where the ModifySecurityMaster grant every HTTP mutation route requires can be enforced.
    /// </summary>
    [Fact]
    public void SaveAsync_WhenOperatorLacksModifySecurityMaster_RefusesTheWriteBeforeTheService()
    {
        WpfTestThread.Run(async () =>
        {
            var detail = CreateEquityDetail();

            // Strict with no setup: any call to the service fails the test.
            var service = Substitute.For<ISecurityMasterService>();

            var viewModel = CreateViewModel(
                service,
                mutationAuthorization: new StubMutationAuthorization(granted: false));
            viewModel.LoadForEdit(detail);
            viewModel.DisplayName = "Apple Inc. Class A";

            await viewModel.SaveCommand.ExecuteAsync(null);

            viewModel.StatusText.Should().Contain("not permitted");
            service.ReceivedCalls().Should().BeEmpty();
        });
    }

    /// <summary>
    /// A dialog composed without any authorization seam has nobody who checked the write is
    /// allowed, so it refuses rather than defaulting open.
    /// </summary>
    [Fact]
    public void SaveAsync_WhenComposedWithoutAuthorizationSeam_RefusesTheWrite()
    {
        WpfTestThread.Run(async () =>
        {
            var service = Substitute.For<ISecurityMasterService>();

            var viewModel = SecurityMasterEditViewModel.CreateNew(
                WpfServices.LoggingService.Instance,
                NotificationService.Instance,
                service);
            viewModel.LoadForEdit(CreateEquityDetail());
            viewModel.DisplayName = "Apple Inc. Class A";

            await viewModel.SaveCommand.ExecuteAsync(null);

            viewModel.StatusText.Should().Contain("not permitted");
            service.ReceivedCalls().Should().BeEmpty();
        });
    }

    [Fact]
    public void SaveAsync_WhenGovernedTermAmendmentsAreRequired_RefusesTheDirectAmendment()
    {
        WpfTestThread.Run(async () =>
        {
            var service = Substitute.For<ISecurityMasterService>();
            var policy = Substitute.For<Meridian.Application.SecurityMaster.IGovernedTermAmendmentPolicy>();
            policy.RefusalReason.Returns("Direct term amendments are disabled by governance policy.");

            var viewModel = SecurityMasterEditViewModel.CreateNew(
                WpfServices.LoggingService.Instance,
                NotificationService.Instance,
                service,
                new StubAuthorizationSource("desktop.operator"),
                new StubMutationAuthorization(granted: true),
                policy);
            viewModel.LoadForEdit(CreateEquityDetail());
            viewModel.DisplayName = "Apple Inc. Class A";

            await viewModel.SaveCommand.ExecuteAsync(null);

            viewModel.StatusText.Should().Contain("disabled by governance policy");
            service.ReceivedCalls().Should().BeEmpty();
        });
    }

    [Fact]
    public void SaveAsync_WhenTheServiceRefusesUnderGovernance_ReportsTheRefusalWithoutAPolicy()
    {
        // Composed without the policy, the editor still cannot write directly: the service enforces
        // RequireGovernedTermAmendments itself, and the editor reports its refusal.
        WpfTestThread.Run(async () =>
        {
            var service = Substitute.For<ISecurityMasterService>();
            service.AmendTermsAsync(Arg.Any<AmendSecurityTermsRequest>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new Meridian.Application.SecurityMaster.GovernedTermAmendmentRequiredException());

            var viewModel = CreateViewModel(service);
            viewModel.LoadForEdit(CreateEquityDetail());
            viewModel.DisplayName = "Apple Inc. Class A";

            await viewModel.SaveCommand.ExecuteAsync(null);

            viewModel.StatusText.Should().Contain("disabled by governance policy");
        });
    }

    [Theory]
    [InlineData(Meridian.Application.SecurityMaster.SecurityMasterGovernanceProfile.Institutional)]
    [InlineData(Meridian.Application.SecurityMaster.SecurityMasterGovernanceProfile.Standard)]
    public void SaveAsync_WhenCreating_FollowsTheGovernanceProfile(
        Meridian.Application.SecurityMaster.SecurityMasterGovernanceProfile profile)
    {
        // The desktop composes no workbench command service, so under the Institutional profile it can
        // only refuse and say how to proceed. SecurityMasterCreationGate's own tests cover staging.
        WpfTestThread.Run(async () =>
        {
            var institutional = profile == Meridian.Application.SecurityMaster.SecurityMasterGovernanceProfile.Institutional;
            var service = Substitute.For<ISecurityMasterService>();
            service.CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>()).Returns(CreateEquityDetail());
            var viewModel = SecurityMasterEditViewModel.CreateNew(
                WpfServices.LoggingService.Instance,
                NotificationService.Instance,
                service,
                new StubAuthorizationSource("desktop.operator"),
                new StubMutationAuthorization(granted: true),
                creationGate: new Meridian.Application.SecurityMaster.SecurityMasterCreationGate(
                    SecurityMasterViewModelTests.GovernanceRequirements(profile)));
            var saved = 0;
            viewModel.SaveCompleted += _ => saved++;
            viewModel.DisplayName = "Synthetic listing";
            viewModel.PrimaryIdentifierValue = "SYN";

            await viewModel.SaveCommand.ExecuteAsync(null);

            saved.Should().Be(institutional ? 0 : 1);
            if (institutional)
            {
                viewModel.StatusText.Should().Contain("GovernedCreationRequired").And.Contain("browser workstation");
                service.ReceivedCalls().Should().BeEmpty();
            }
            else
            {
                viewModel.StatusText.Should().Be("Security saved successfully.");
            }
        });
    }

    [Fact]
    public void SaveAsync_WhenTheServiceRefusesACreateUnderGovernance_ReportsTheRefusalWithoutAGate()
    {
        WpfTestThread.Run(async () =>
        {
            var service = Substitute.For<ISecurityMasterService>();
            service.CreateAsync(Arg.Any<CreateSecurityRequest>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new Meridian.Application.SecurityMaster.GovernedCreationRequiredException());
            var viewModel = CreateViewModel(service);
            viewModel.DisplayName = "Synthetic listing";
            viewModel.PrimaryIdentifierValue = "SYN";

            await viewModel.SaveCommand.ExecuteAsync(null);

            viewModel.StatusText.Should().Contain("GovernedCreationRequired");
        });
    }

    private static SecurityMasterEditViewModel CreateViewModel(
        ISecurityMasterService? service = null,
        WpfServices.IDesktopAuthorizationSource? operatorContext = null,
        WpfServices.IDesktopMutationAuthorization? mutationAuthorization = null)
        => SecurityMasterEditViewModel.CreateNew(
            WpfServices.LoggingService.Instance,
            NotificationService.Instance,
            service ?? Substitute.For<ISecurityMasterService>(),
            operatorContext ?? new StubAuthorizationSource("desktop.operator"),
            mutationAuthorization ?? new StubMutationAuthorization(granted: true));

    /// <summary>
    /// Stands in for the desktop session. <c>actor</c> of <c>null</c> models a process with nobody
    /// signed in, which governed writes must refuse rather than attribute to a placeholder.
    /// </summary>
    private sealed class StubAuthorizationSource(
        string? actor,
        bool hasModifyPermission = true) : WpfServices.IDesktopAuthorizationSource
    {
        public bool TryAuthorize(UserPermission permission, out string resolved)
        {
            resolved = actor ?? string.Empty;
            return permission == UserPermission.ModifySecurityMaster
                   && hasModifyPermission
                   && actor is { Length: > 0 };
        }

        public bool TryGetAuthenticatedActor(out string resolved)
            => TryAuthorize(UserPermission.ModifySecurityMaster, out resolved);
    }

    private static SecurityDetailDto CreateSecurityDetail(
        string assetClass,
        SecurityIdentifierKind identifierKind,
        string identifierValue,
        object commonTerms,
        object assetSpecificTerms)
        => new(
            SecurityId: Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            AssetClass: assetClass,
            Status: SecurityStatusDto.Active,
            DisplayName: "Security Detail",
            Currency: "USD",
            CommonTerms: JsonSerializer.SerializeToElement(commonTerms),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(assetSpecificTerms),
            Identifiers:
            [
                new SecurityIdentifierDto(
                    Kind: identifierKind,
                    Value: identifierValue,
                    IsPrimary: true,
                    ValidFrom: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))
            ],
            Aliases: [],
            Version: 3,
            EffectiveFrom: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            EffectiveTo: null);

    private static string GetRepositoryFilePath(string relativePath)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate repository file '{relativePath}' from '{AppContext.BaseDirectory}'.");
    }

    /// <summary>
    /// Stands in for the desktop mutation gate. <c>granted: false</c> models an operator the HTTP
    /// lane would refuse — for example a signed-in viewer, or a credential-free host whose
    /// MDC_ANONYMOUS_ROLE names a read-only role.
    /// </summary>
    private sealed class StubMutationAuthorization(bool granted) : WpfServices.IDesktopMutationAuthorization
    {
        public bool IsGranted(UserPermission permission) => granted;
    }
}
#endif
