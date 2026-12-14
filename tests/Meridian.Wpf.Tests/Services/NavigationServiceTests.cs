using System.Windows.Controls;
using System.Reflection;
using Meridian.Contracts.Workstation;
using Meridian.Wpf.Models;
using Meridian.Wpf.Contracts;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.Views;
using Meridian.Wpf.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Wpf.Tests.Services;

/// <summary>
/// Tests for NavigationService singleton service.
/// Validates navigation functionality, page registration, and history tracking.
/// </summary>
[CollectionDefinition("NavigationServiceSerialCollection", DisableParallelization = true)]
public sealed class NavigationServiceSerialCollection
{
}

[Collection("NavigationServiceSerialCollection")]
public sealed class NavigationServiceTests : IDisposable
{
    public NavigationServiceTests()
    {
        NavigationService.Instance.ResetForTests();
    }

    public void Dispose()
    {
        NavigationService.Instance.ResetForTests();
    }

    [Fact]
    public void Instance_ShouldReturnSingleton()
    {
        // Arrange & Act
        var instance1 = NavigationService.Instance;
        var instance2 = NavigationService.Instance;

        // Assert
        instance1.Should().NotBeNull();
        instance2.Should().NotBeNull();
        instance1.Should().BeSameAs(instance2, "NavigationService should be a singleton");
    }

    [Fact]
    public void Initialize_WithValidFrame_ShouldSetFrame()
    {
        WpfTestThread.Run(() =>
        {
            // Arrange
            var service = NavigationService.Instance;
            var frame = new Frame();

            // Act
            service.Initialize(frame);

            // Assert
            service.IsInitialized.Should().BeTrue("frame was provided to Initialize");
            service.CanGoBack.Should().BeFalse("newly initialized frame should have no navigation history");
        });
    }

    [Fact]
    public void Initialize_WithNullFrame_ShouldThrowArgumentNullException()
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        Action act = () => service.Initialize(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>()
            .WithParameterName("frame");
    }

    [Fact]
    public void IsPageRegistered_WithUnknownPage_ShouldReturnFalse()
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var isRegistered = service.IsPageRegistered("NonExistentPage12345");

        // Assert
        isRegistered.Should().BeFalse("non-existent page should not be registered");
    }

    [Fact]
    public void CanGoBack_BeforeInitialization_ShouldReturnFalse()
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act & Assert – service is not yet initialized; both guards must hold
        service.IsInitialized.Should().BeFalse("Initialize has not been called yet");
        service.CanGoBack.Should().BeFalse("service without frame should not allow going back");
    }

    [Fact]
    public void NavigateTo_WithUnregisteredPageTag_ShouldReturnFalse()
    {
        WpfTestThread.Run(() =>
        {
            // Arrange
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);

            // Act
            var result = service.NavigateTo("NonExistentPage");

            // Assert
            result.Should().BeFalse("navigation to unregistered page should fail");
        });
    }

    [Fact]
    public void GetRegisteredPages_ShouldReturnNonEmptyCollection()
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var registeredPages = service.GetRegisteredPages();

        // Assert
        registeredPages.Should().NotBeNull();
        registeredPages.Should().NotBeEmpty("NavigationService should have registered pages");
    }

    [Fact]
    public void GetRegisteredPages_ShouldMatchShellNavigationCatalogIncludingAliases()
    {
        var service = NavigationService.Instance;

        var registeredPages = service.GetRegisteredPages().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var catalogPages = ShellNavigationCatalog.GetRegisteredPageTags().ToHashSet(StringComparer.OrdinalIgnoreCase);

        registeredPages.Should().BeEquivalentTo(catalogPages);
    }

    [Fact]
    public void CreatePageContent_WithWorkspaceScope_ShouldResolvePageFromScope()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var scopedPage = new WorkspaceCapabilityHomePage();
            var services = new ServiceCollection();
            services.AddSingleton(scopedPage);

            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();

            var content = service.CreatePageContent("PortfolioShell", workspaceScope: scope);

            content.Should().BeSameAs(scopedPage);
        });
    }

    [Fact]
    public void HomeContentAndNavigation_WithoutExplicitScope_ShouldUseTheRetainedWorkspaceScope()
    {
        WpfTestThread.Run(() =>
        {
            RunMatUiAutomationFacade.EnsureApplicationResources();
            WorkspaceService.Instance.ResetForTests();
            using var provider = (ServiceProvider)RunMatUiAutomationFacade.CreateMainPageServiceProvider(validateScopes: true);
            var service = NavigationService.Instance;
            service.SetServiceProvider(provider);

            try
            {
                Action resolveScopedServiceFromRoot = () => provider.GetRequiredService<StrategyWorkspaceShellPresentationService>();
                resolveScopedServiceFromRoot.Should().Throw<InvalidOperationException>(
                    "the native Development host rejects resolving workspace-scoped presentation services from its root");

                var content = service.CreatePageContent("ResearchShell");
                content.Should().BeOfType<StrategyWorkspaceShellPage>();
                NavigationService.GetContentPageTag(content).Should().Be("StrategyShell");

                var workspaceService = provider.GetRequiredService<WorkspaceService>();
                var retainedScope = workspaceService.GetWorkspaceScope("strategy");
                retainedScope.Should().NotBeNull();
                var retainedPresentation = retainedScope!.ServiceProvider.GetRequiredService<StrategyWorkspaceShellPresentationService>();
                var presentationField = typeof(StrategyWorkspaceShellViewModel)
                    .GetField("_presentationService", BindingFlags.Instance | BindingFlags.NonPublic)!;
                presentationField.GetValue(content.DataContext).Should().BeSameAs(retainedPresentation);

                var frame = new Frame();
                service.Initialize(frame);
                service.NavigateTo("StrategyShell").Should().BeTrue();
                RunMatUiAutomationFacade.DrainDispatcher();
                frame.Content.Should().BeOfType<StrategyWorkspaceShellPage>();
                presentationField.GetValue(((Page)frame.Content).DataContext).Should().BeSameAs(retainedPresentation);

                using var explicitScope = provider.CreateScope();
                var explicitContent = service.CreatePageContent("StrategyShell", workspaceScope: explicitScope);
                explicitContent.Should().BeOfType<StrategyWorkspaceShellPage>();
                var explicitPresentation = explicitScope.ServiceProvider.GetRequiredService<StrategyWorkspaceShellPresentationService>();
                explicitPresentation.Should().NotBeSameAs(retainedPresentation);
                presentationField.GetValue(explicitContent.DataContext).Should().BeSameAs(explicitPresentation,
                    "an explicit caller scope must take precedence over the retained workspace scope");
            }
            finally
            {
                WorkspaceService.Instance.ResetForTests();
                service.ResetForTests();
            }
        });
    }

    [Theory]
    [InlineData("PortfolioShell")]
    [InlineData("RunMat")]
    public void CreatePageContent_WhenPageConstructionFails_ShouldNotCertifyFallbackAsRendered(string pageTag)
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var pageType = service.GetPageType(pageTag)!;
            var constructionAttempted = false;
            var services = new ServiceCollection();
            services.AddTransient(pageType, _ =>
            {
                constructionAttempted = true;
                throw new InvalidOperationException("Injected page construction failure");
            });

            using var provider = services.BuildServiceProvider();
            service.SetServiceProvider(provider);

            var content = service.CreatePageContent(pageTag);
            var fallback = NavigationHostInspector.ResolveInnermostContent(content);

            constructionAttempted.Should().BeTrue();
            fallback.Should().BeAssignableTo<Page>("compatibility fallback behavior is retained");
            pageType.IsInstanceOfType(fallback).Should().BeFalse();
            NavigationService.GetContentPageTag(content).Should().BeNull(
                "a fallback must not satisfy the rendered-page readiness check");
        });
    }

    [Fact]
    public void NavigateTo_WithWorkspaceScope_ShouldResolvePageFromScope()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);

            var rootPage = new WorkspaceCapabilityHomePage();
            var scopedPage = new WorkspaceCapabilityHomePage();

            var rootServices = new ServiceCollection();
            rootServices.AddSingleton<WorkspaceCapabilityHomePage>(rootPage);
            using var rootProvider = rootServices.BuildServiceProvider();
            service.SetServiceProvider(rootProvider);

            var scopedServices = new ServiceCollection();
            scopedServices.AddSingleton<WorkspaceCapabilityHomePage>(scopedPage);
            using var scopedProvider = scopedServices.BuildServiceProvider();
            using var scope = scopedProvider.CreateScope();

            service.CreatePageContent("PortfolioShell", workspaceScope: scope)
                .Should()
                .BeSameAs(scopedPage);

            var result = service.NavigateTo("PortfolioShell", workspaceScope: scope);

            result.Should().BeTrue();
            service.GetCurrentPageTag().Should().Be("PortfolioShell");

            service.CreatePageContent("PortfolioShell")
                .Should()
                .BeSameAs(rootPage);

            var fallbackResult = service.NavigateTo("PortfolioShell");

            fallbackResult.Should().BeTrue();
            service.GetCurrentPageTag().Should().Be("PortfolioShell");
        });
    }

    [Fact]
    public void IsPageRegistered_WithKnownPage_ShouldReturnTrue()
    {
        // Arrange
        var service = NavigationService.Instance;
        var registeredPages = service.GetRegisteredPages();
        var firstPage = registeredPages.FirstOrDefault();

        // Skip test if no pages are registered (shouldn't happen in production)
        if (firstPage == null)
        {
            return;
        }

        // Act
        var isRegistered = service.IsPageRegistered(firstPage);

        // Assert
        isRegistered.Should().BeTrue($"page '{firstPage}' should be registered");
    }

    [Theory]
    [InlineData("Backtest")]
    [InlineData("StrategyRuns")]
    [InlineData("RunDetail")]
    [InlineData("RunPortfolio")]
    [InlineData("RunLedger")]
    [InlineData("LeanIntegration")]
    [InlineData("PortfolioImport")]
    [InlineData("TradingHours")]
    public void IsPageRegistered_WorkflowPages_ShouldReturnTrue(string pageTag)
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var isRegistered = service.IsPageRegistered(pageTag);

        // Assert
        isRegistered.Should().BeTrue($"workflow page '{pageTag}' must be registered so it is reachable from primary navigation");
    }

    [Theory]
    [InlineData("Dashboard")]
    [InlineData("LiveData")]
    [InlineData("Charts")]
    [InlineData("RunMat")]
    [InlineData("StrategyRuns")]
    [InlineData("OrderBook")]
    [InlineData("Watchlist")]
    public void IsPageRegistered_StrategySectionPages_ShouldReturnTrue(string pageTag)
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var isRegistered = service.IsPageRegistered(pageTag);

        // Assert
        isRegistered.Should().BeTrue($"strategy section page '{pageTag}' must be registered and reachable");
    }

    [Theory]
    [InlineData("Provider")]
    [InlineData("ProviderHealth")]
    [InlineData("Symbols")]
    [InlineData("Backfill")]
    [InlineData("Storage")]
    [InlineData("DataExport")]
    [InlineData("PackageManager")]
    public void IsPageRegistered_DataSectionPages_ShouldReturnTrue(string pageTag)
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var isRegistered = service.IsPageRegistered(pageTag);

        // Assert
        isRegistered.Should().BeTrue($"data section page '{pageTag}' must be registered and reachable");
    }

    [Theory]
    [InlineData("DataQuality")]
    [InlineData("SystemHealth")]
    [InlineData("Diagnostics")]
    [InlineData("Settings")]
    [InlineData("AdminMaintenance")]
    public void IsPageRegistered_SettingsSectionPages_ShouldReturnTrue(string pageTag)
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var isRegistered = service.IsPageRegistered(pageTag);

        // Assert
        isRegistered.Should().BeTrue($"settings section page '{pageTag}' must be registered and reachable");
    }

    [Fact]
    public void GetPageType_WithRegisteredPage_ShouldReturnType()
    {
        // Arrange
        var service = NavigationService.Instance;
        var registeredPages = service.GetRegisteredPages();
        var firstPage = registeredPages.FirstOrDefault();

        // Skip test if no pages are registered
        if (firstPage == null)
        {
            return;
        }

        // Act
        var pageType = service.GetPageType(firstPage);

        // Assert
        pageType.Should().NotBeNull($"registered page '{firstPage}' should have a type");
    }

    [Theory]
    [InlineData("ResearchWorkspace", "StrategyShell")]
    [InlineData("ResearchShell", "StrategyShell")]
    [InlineData("DataOperationsShell", "DataShell")]
    [InlineData("GovernanceShell", "AccountingShell")]
    [InlineData("OperationsContinuity", "OperationsContinuity")]
    [InlineData("OperationsClose", "FundLedger")]
    [InlineData("BacktestStudio", "Backtest")]
    [InlineData("RunBrowser", "StrategyRuns")]
    [InlineData("TradingWorkspace", "TradingShell")]
    [InlineData("Blotter", "PositionBlotter")]
    [InlineData("Providers", "Provider")]
    [InlineData("Alerts", "NotificationCenter")]
    [InlineData("Preferences", "Settings")]
    public void GetPageType_WithAlias_ShouldResolveCanonicalPageType(string alias, string canonicalPageTag)
    {
        var service = NavigationService.Instance;

        service.IsPageRegistered(alias).Should().BeTrue($"alias '{alias}' should be registered");
        service.GetPageType(alias).Should().Be(service.GetPageType(canonicalPageTag));
        ShellNavigationCatalog.GetCanonicalPageTag(alias).Should().Be(canonicalPageTag);
    }

    [Theory]
    [InlineData("ResearchShell", "StrategyShell")]
    [InlineData("DataOperationsShell", "DataShell")]
    [InlineData("GovernanceShell", "AccountingShell")]
    [InlineData("Blotter", "PositionBlotter")]
    public void NavigateTo_WithAlias_ShouldStoreCanonicalPageTag(string alias, string canonicalPageTag)
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);
            string? navigatedPageTag = null;

            service.Navigated += (_, args) => navigatedPageTag = args.PageTag;

            var result = service.NavigateTo(alias);

            result.Should().BeTrue($"alias '{alias}' should remain routable");
            navigatedPageTag.Should().Be(canonicalPageTag);
            service.GetCurrentPageTag().Should().Be(canonicalPageTag);
            service.GetBreadcrumbs().Should().ContainSingle(entry => entry.PageTag == canonicalPageTag);
        });
    }

    [Fact]
    public void NavigateTo_WithOperationsCloseAlias_ShouldStoreFundLedgerAndKeepReportPackContext()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);
            object? navigatedParameter = null;

            service.Navigated += (_, args) => navigatedParameter = args.Parameter;

            var result = service.NavigateTo("OperationsClose");

            result.Should().BeTrue("OperationsClose should remain a WPF compatibility alias");
            service.GetCurrentPageTag().Should().Be("FundLedger");
            navigatedParameter.Should().BeOfType<FundOperationsNavigationContext>()
                .Which.Tab.Should().Be(FundOperationsTab.ReportPack);
        });
    }

    [Fact]
    public void NavigateTo_WithParameterizedEvidenceWorkbenchTarget_ShouldStoreEvidenceWorkbenchPage()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);
            string? navigatedPageTag = null;
            object? navigatedParameter = null;

            service.Navigated += (_, args) =>
            {
                navigatedPageTag = args.PageTag;
                navigatedParameter = args.Parameter;
            };

            var result = service.NavigateTo("EvidenceWorkbench:accounting-record/accounting-record-2026-05");

            result.Should().BeTrue("parameterized EvidenceWorkbench targets should route to the evidence workbench page");
            navigatedPageTag.Should().Be("EvidenceWorkbench");
            navigatedParameter.Should().BeOfType<string>()
                .Which.Should().Be("accounting-record/accounting-record-2026-05");
            service.GetCurrentPageTag().Should().Be("EvidenceWorkbench");
            service.GetBreadcrumbs().Should().ContainSingle(entry => entry.PageTag == "EvidenceWorkbench");
        });
    }

    [Fact]
    public void CreatePageContent_WithParameterizedEvidenceWorkbenchTarget_ShouldCreateEvidenceWorkbenchContent()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;

            var content = service.CreatePageContent("EvidenceWorkbench:accounting-record/accounting-record-2026-05");

            content.Should().NotBeNull();
            ShellNavigationCatalog.GetCanonicalPageTag("EvidenceWorkbench:accounting-record/accounting-record-2026-05")
                .Should()
                .Be("EvidenceWorkbench");
        });
    }

    [Fact]
    public void GetPageType_WithUnregisteredPage_ShouldReturnNull()
    {
        // Arrange
        var service = NavigationService.Instance;

        // Act
        var pageType = service.GetPageType("NonExistentPage12345");

        // Assert
        pageType.Should().BeNull("unregistered page should return null type");
    }

    [Fact]
    public void NavigateTo_WithValidPageTag_ShouldNavigateAndRaiseEvent()
    {
        WpfTestThread.Run(() =>
        {
            // Arrange
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);

            var registeredPages = service.GetRegisteredPages();
            var pageTag = registeredPages.FirstOrDefault();

            // Skip test if no pages are registered
            if (pageTag == null)
            {
                return;
            }

            bool eventRaised = false;
            string? navigatedPageTag = null;

            service.Navigated += (sender, args) =>
            {
                eventRaised = true;
                navigatedPageTag = args.PageTag;
            };

            // Act
            var result = service.NavigateTo(pageTag);

            // Assert
            result.Should().BeTrue($"navigation to registered page '{pageTag}' should succeed");
            eventRaised.Should().BeTrue("Navigated event should be raised");
            navigatedPageTag.Should().Be(pageTag, "event should contain correct page tag");
        });
    }

    [Fact]
    public void GetBreadcrumbs_AfterNavigation_ShouldContainEntry()
    {
        WpfTestThread.Run(() =>
        {
            // Arrange
            var service = NavigationService.Instance;
            var frame = new Frame();
            service.Initialize(frame);

            var registeredPages = service.GetRegisteredPages();
            var pageTag = registeredPages.FirstOrDefault();

            // Skip test if no pages are registered
            if (pageTag == null)
            {
                return;
            }

            // Act
            service.NavigateTo(pageTag);
            var breadcrumbs = service.GetBreadcrumbs();

            // Assert
            breadcrumbs.Should().NotBeNull();
            breadcrumbs.Should().NotBeEmpty("breadcrumbs should contain navigation history");
            breadcrumbs.Should().Contain(b => b.PageTag == pageTag, "breadcrumbs should contain navigated page");
        });
    }

    [Fact]
    public void SwitchedOffCapability_HidesItsPages_AndExplainsInsteadOfOpeningThem()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var gate = new StubFeatureCapabilityGate(Meridian.Core.Config.FeatureCapabilityCatalog.TradingHoursKey);
            var services = new ServiceCollection();
            services.AddSingleton<Meridian.Wpf.Features.IFeatureCapabilityGate>(gate);
            using var provider = services.BuildServiceProvider();
            service.SetServiceProvider(provider);
            service.Initialize(new Frame());

            service.IsPageAvailable("TradingHours").Should().BeFalse("its feature switch is off");
            service.IsPageAvailable("LiveData").Should().Be(service.IsPageRegistered("LiveData"), "no switch controls Live data");

            var content = service.CreatePageContent("TradingHours");
            System.Windows.Automation.AutomationProperties.GetAutomationId(content)
                .Should().Be("FeatureCapabilitySwitchedOff", "a docked pane explains the switch instead of opening the page");
            service.NavigateTo("TradingHours").Should().BeFalse("the page was not opened");
            ((INavigationService)service).NavigateTo("TradingHours").Should().BeFalse(
                "navigation through the interface takes the base overload and must be refused too");
            service.NavigateTo(typeof(TradingHoursPage)).Should().BeFalse("navigation by page type is refused too");

            // Back restores page instances from the frame journal without opening them again, so
            // the page Back would return to is checked against the switches as they stand now.
            static Meridian.Ui.Services.Contracts.NavigationEntry Entry(string tag) => new() { PageTag = tag };
            service.FindSwitchedOffBackTarget([Entry("LiveData"), Entry("TradingHours")])!.CapabilityKey
                .Should().Be(Meridian.Core.Config.FeatureCapabilityCatalog.TradingHoursKey,
                    "a page switched off after it was visited must not come back through Back");
            service.FindSwitchedOffBackTarget([Entry("TradingHours"), Entry("LiveData")]).Should().BeNull();
            service.FindSwitchedOffBackTarget([Entry("LiveData")]).Should().BeNull("there is no page to go back to");

            service.IsHiddenHistoryPage(System.Windows.Navigation.NavigationMode.Forward, "TradingHours")
                .Should().BeTrue("the frame can restore content without a matching breadcrumb");
            service.IsHiddenHistoryPage(System.Windows.Navigation.NavigationMode.Back, "TradingHours").Should().BeTrue();
            service.IsHiddenHistoryPage(System.Windows.Navigation.NavigationMode.Back, "LiveData").Should().BeFalse();
            service.IsHiddenHistoryPage(System.Windows.Navigation.NavigationMode.New, "TradingHours").Should().BeFalse();
            service.IsHiddenHistoryPage(System.Windows.Navigation.NavigationMode.Forward, null).Should().BeFalse();

            var raised = 0;
            service.PageAvailabilityChanged += (_, _) => raised++;
            gate.Publish(new Meridian.Core.Config.CapabilityChangedEvent(Meridian.Core.Config.FeatureCapabilityCatalog.TradingHoursKey, true));
            gate.Publish(new Meridian.Core.Config.CapabilityChangedEvent("desktop.trading.workspace", true));
            raised.Should().Be(1, "only switches that hide pages change what navigation can offer");
        });
    }

    [Fact]
    public void GoBack_SkipsDisabledEntryWithoutAddingAnotherFrameOrLosingTheCurrentBreadcrumb()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var frame = new Frame { JournalOwnership = System.Windows.Navigation.JournalOwnership.OwnsJournal };
            service.Initialize(frame);
            service.NavigateTo("LiveData").Should().BeTrue();
            RunMatUiAutomationFacade.DrainDispatcher();
            var first = frame.Content;
            service.NavigateTo("TradingHours").Should().BeTrue();
            RunMatUiAutomationFacade.DrainDispatcher();
            service.NavigateTo("Settings").Should().BeTrue();
            RunMatUiAutomationFacade.DrainDispatcher();

            var gate = new StubFeatureCapabilityGate(Meridian.Core.Config.FeatureCapabilityCatalog.TradingHoursKey);
            using var provider = new ServiceCollection()
                .AddSingleton<Meridian.Wpf.Features.IFeatureCapabilityGate>(gate)
                .BuildServiceProvider();
            service.SetServiceProvider(provider);
            var current = frame.Content;
            var journalCount = frame.BackStack.Cast<object>().Count();
            service.NavigateTo("TradingHours").Should().BeFalse();
            RunMatUiAutomationFacade.DrainDispatcher();
            frame.Content.Should().BeSameAs(current);
            frame.BackStack.Cast<object>().Count().Should().Be(journalCount);
            service.GetCurrentPageTag().Should().Be("Settings");

            service.GoBack();
            RunMatUiAutomationFacade.DrainDispatcher();
            frame.Content.Should().BeSameAs(first);
            frame.CanGoBack.Should().BeFalse();
            service.GetBreadcrumbs().Should().ContainSingle(entry => entry.PageTag == "LiveData");

            service.GoBack();
            RunMatUiAutomationFacade.DrainDispatcher();
            frame.Content.Should().BeSameAs(first);
            service.GetCurrentPageTag().Should().Be("LiveData");
        });
    }

    [Fact]
    public void CommandPalette_FiltersSearchResultsAndRefreshesWhenSwitchChanges()
    {
        WpfTestThread.Run(() =>
        {
            var service = NavigationService.Instance;
            var key = Meridian.Core.Config.FeatureCapabilityCatalog.TradingHoursKey;
            var gate = new StubFeatureCapabilityGate(key);
            using var provider = new ServiceCollection()
                .AddSingleton<Meridian.Wpf.Features.IFeatureCapabilityGate>(gate)
                .BuildServiceProvider();
            service.SetServiceProvider(provider);
            using var vm = new MainPageViewModel(service, Meridian.Ui.Services.Services.FixtureModeDetector.Instance);
            vm.ShowCommandPaletteCommand.Execute(null);
            vm.CommandPaletteQuery = "Trading hours";
            vm.CommandPalettePages.Should().NotContain(page => page.PageTag == "TradingHours");

            gate.Disabled = false;
            gate.Publish(new Meridian.Core.Config.CapabilityChangedEvent(key, true));
            RunMatUiAutomationFacade.DrainDispatcher();
            vm.CommandPalettePages.Should().Contain(page => page.PageTag == "TradingHours");
            gate.Disabled = true;
            gate.Publish(new Meridian.Core.Config.CapabilityChangedEvent(key, false));
            RunMatUiAutomationFacade.DrainDispatcher();
            vm.CommandPalettePages.Should().NotContain(page => page.PageTag == "TradingHours");
        });
    }

    private sealed class StubFeatureCapabilityGate(string disabledKey) : Meridian.Wpf.Features.IFeatureCapabilityGate, IObservable<Meridian.Core.Config.CapabilityChangedEvent>
    {
        private readonly List<IObserver<Meridian.Core.Config.CapabilityChangedEvent>> _observers = [];

        public IObservable<Meridian.Core.Config.CapabilityChangedEvent> Changes => this;

        public bool Disabled { get; set; } = true;

        public bool IsEnabled(string key) => !Disabled || !string.Equals(key, disabledKey, StringComparison.OrdinalIgnoreCase);

        public void SetEnabled(string key, bool enabled) => throw new NotSupportedException();

        public Task SetEnabledAsync(string key, bool enabled, CancellationToken ct = default) => throw new NotSupportedException();

        public IDisposable Subscribe(IObserver<Meridian.Core.Config.CapabilityChangedEvent> observer)
        {
            _observers.Add(observer);
            return new Unsubscriber(() => _observers.Remove(observer));
        }

        public void Publish(Meridian.Core.Config.CapabilityChangedEvent change)
        {
            foreach (var observer in _observers.ToArray())
            {
                observer.OnNext(change);
            }
        }

        private sealed class Unsubscriber(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }
}
