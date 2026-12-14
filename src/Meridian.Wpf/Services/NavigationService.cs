using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FrameNavigationMode = System.Windows.Navigation.NavigationMode;
using System.Windows;
using System.Windows.Controls;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services.Contracts;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Contracts;
using Meridian.Wpf.Models;
using Meridian.Wpf.Shell.Services;
using Meridian.Wpf.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Wpf.Services;

/// <summary>
/// WPF-specific navigation service that extends <see cref="NavigationServiceBase"/> with
/// WPF Frame navigation and DI-aware page creation.
/// Implements <see cref="INavigationService"/> with singleton pattern.
/// Phase 6C.2: Shared base class extracts page registry, history tracking, and breadcrumb logic.
/// </summary>
/// <remarks>
/// <para><b>Shell ownership contract (PR-01):</b></para>
/// <list type="bullet">
///   <item><term>NavigationService</term>
///     <description>Owns routing, navigation history, breadcrumbs, back/forward stack,
///     and page-chrome wrapping decisions (<see cref="ShouldWrapWithWorkspaceChrome"/>).
///     Emits <c>Navigated</c> / <c>NavigationRequested</c> events consumed by the shell.</description>
///   </item>
///   <item><term>WorkspaceService</term>
///     <description>Owns workspace layout persistence, session state, dock-layout XML,
///     quick actions, and summary stats. NavigationService writes
///     <c>ActivePageTag</c> into the session via <c>NotifyPageActivated</c>; all other
///     session mutations go through WorkspaceService.</description>
///   </item>
///   <item><term>MainPageViewModel</term>
///     <description>Coordinates between the two services: handles workspace-selection changes,
///     triggers <c>WorkspaceService.ActivateWorkspaceAsync</c>, and refreshes shell context
///     (operating contexts, workflow summaries, inbox) after navigation events.</description>
///   </item>
/// </list>
/// </remarks>
public sealed class NavigationService : NavigationServiceBase, INavigationService
{
    private static readonly Lazy<NavigationService> _instance = new(() => new NavigationService());
    private static readonly DependencyProperty ContentPageTagProperty = DependencyProperty.RegisterAttached(
        "ContentPageTag", typeof(string), typeof(NavigationService), new PropertyMetadata(null));

    internal static string? GetContentPageTag(object? content)
        => content is DependencyObject element ? element.GetValue(ContentPageTagProperty) as string : null;

    // The original route is also needed for compatibility placeholders. The rendered
    // content tag must remain null for these so they do not count as screenshot evidence.
    private static readonly DependencyProperty JournalPageTagProperty = DependencyProperty.RegisterAttached(
        "JournalPageTag", typeof(string), typeof(NavigationService), new PropertyMetadata(null));
    private FrameNavigationMode _navigationMode;
    private long _navigationVersion;
    private Frame? _frame;
    private IServiceProvider? _serviceProvider;
    private WorkspaceChromePresentationMode _presentationMode = WorkspaceChromePresentationMode.Standalone;
    private readonly AsyncLocal<IServiceProvider?> _navigationScopeProvider = new();

    internal event EventHandler<NavigationEventArgs>? NavigationStarting;

    internal bool IsNavigationFrame(Frame frame, WorkspaceChromePresentationMode presentationMode)
        => ReferenceEquals(_frame, frame) && _presentationMode == presentationMode;

    /// <summary>
    /// Gets the content the navigation frame currently shows for <paramref name="pageTag"/>, or
    /// <see langword="null"/> when the frame shows a different page. Used by the shell refresh to
    /// reload the active page in place instead of re-navigating.
    /// </summary>
    internal object? GetActivePageContent(string? pageTag)
    {
        var content = _frame?.Content;
        var contentPageTag = GetContentPageTag(content);
        return contentPageTag is null ||
            string.Equals(
                contentPageTag,
                ShellNavigationCatalog.GetCanonicalPageTag(pageTag ?? string.Empty),
                StringComparison.OrdinalIgnoreCase)
            ? content
            : null;
    }

    /// <summary>
    /// Gets the singleton instance of the NavigationService.
    /// </summary>
    public static NavigationService Instance => _instance.Value;

    /// <inheritdoc />
    public bool IsInitialized => _frame != null;

    /// <inheritdoc />
    public override bool CanGoBack => _frame?.CanGoBack ?? false;

    private NavigationService()
    {
    }

    /// <summary>
    /// Sets the DI service provider used to resolve page instances.
    /// Called once during application startup after the DI container is built.
    /// </summary>
    public void SetServiceProvider(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));

        // Feature switches can hide pages at runtime; tell navigation lists to rebuild when one
        // changes so they never keep offering a page that would now be refused.
        _capabilitySubscription?.Dispose();
        _capabilitySubscription = serviceProvider.GetService<Meridian.Wpf.Features.IFeatureCapabilityGate>()?.Changes
            .Subscribe(new CapabilityChangeRelay(this));
    }

    /// <summary>
    /// Raised when a feature switch that can hide pages changes. Handlers may run off the UI thread.
    /// </summary>
    public event EventHandler? PageAvailabilityChanged;

    private IDisposable? _capabilitySubscription;

    private void RaisePageAvailabilityChanged() => PageAvailabilityChanged?.Invoke(this, EventArgs.Empty);

    private sealed class CapabilityChangeRelay(NavigationService owner) : IObserver<Meridian.Core.Config.CapabilityChangedEvent>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(Meridian.Core.Config.CapabilityChangedEvent value)
        {
            if (Meridian.Core.Config.FeatureCapabilityCatalog.All.Any(descriptor =>
                    string.Equals(descriptor.CapabilityKey, value.CapabilityKey, StringComparison.OrdinalIgnoreCase)
                    && descriptor.DesktopPageTags is { Count: > 0 }))
            {
                owner.RaisePageAvailabilityChanged();
            }
        }
    }

    /// <summary>
    /// Initializes the navigation service with the main frame.
    /// </summary>
    public void Initialize(Frame frame)
        => Initialize(frame, WorkspaceChromePresentationMode.Standalone);

    public void Initialize(Frame frame, WorkspaceChromePresentationMode presentationMode)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_frame is not null)
        {
            _frame.Navigating -= OnFrameNavigating;
            _frame.Navigated -= OnFrameNavigated;
            _navigationVersion++;
        }
        _frame = frame;
        _frame.Navigating += OnFrameNavigating;
        _frame.Navigated += OnFrameNavigated;
        _presentationMode = presentationMode;
    }

    private static string? JournalPageTag(object? content)
        => (content as DependencyObject)?.GetValue(JournalPageTagProperty) as string ?? GetContentPageTag(content);

    private void OnFrameNavigating(object sender, System.Windows.Navigation.NavigatingCancelEventArgs e)
    {
        if (_frame is not { } frame || !ReferenceEquals(e.Navigator, frame))
        {
            return;
        }

        var version = ++_navigationVersion;
        _navigationMode = e.NavigationMode;
        var target = JournalPageTag(e.Content);
        if (!IsHiddenHistoryPage(e.NavigationMode, target))
        {
            return;
        }

        e.Cancel = true;
        if (e.NavigationMode == FrameNavigationMode.Back)
        {
            // WPF restores the journal index when cancellation completes. Prune only
            // the refused destination and only if no other navigation intervened.
            var current = frame.Content;
            frame.Dispatcher.InvokeAsync(() =>
            {
                if (_navigationVersion != version || !ReferenceEquals(frame, _frame) ||
                    !ReferenceEquals(current, frame.Content) || !frame.CanGoBack || frame.RemoveBackEntry() is null)
                {
                    return;
                }

                DiscardPreviousBreadcrumb(target!);
                GoBackCore();
            });
        }
    }

    private void OnFrameNavigated(object sender, System.Windows.Navigation.NavigationEventArgs e)
    {
        if (ReferenceEquals(e.Navigator, _frame) &&
            _navigationMode is FrameNavigationMode.Back or FrameNavigationMode.Forward &&
            JournalPageTag(e.Content) is { } pageTag)
        {
            RecordRestoredPage(pageTag, _navigationMode == FrameNavigationMode.Back);
        }
    }

    internal bool IsHiddenHistoryPage(System.Windows.Navigation.NavigationMode mode, string? pageTag)
        => (mode is System.Windows.Navigation.NavigationMode.Back or System.Windows.Navigation.NavigationMode.Forward)
           && !string.IsNullOrWhiteSpace(pageTag)
           && FindSwitchedOffCapability(ShellNavigationCatalog.GetCanonicalPageTag(pageTag)) is not null;

    /// <summary>
    /// Clears frame and DI state so WPF tests can start from a known navigation baseline.
    /// </summary>
    public void ResetForTests()
    {
        if (_frame is not null)
        {
            _frame.Navigating -= OnFrameNavigating;
            _frame.Navigated -= OnFrameNavigated;
            _navigationVersion++;
        }
        _frame = null;
        _serviceProvider = null;
        _capabilitySubscription?.Dispose();
        _capabilitySubscription = null;
        PageAvailabilityChanged = null;
        _navigationScopeProvider.Value = null;
        NavigationStarting = null;
        _presentationMode = WorkspaceChromePresentationMode.Standalone;
        ClearHistory();
    }

    /// <inheritdoc />
    protected override void RegisterAllPages()
    {
        IShellPageRegistry pageRegistry = ShellPageRegistryBuilder.BuildDefault();
        foreach (var page in pageRegistry.Pages)
        {
            RegisterPage(page.PageTag, page.PageType);

            foreach (var alias in page.Aliases)
            {
                RegisterPage(alias, page.PageType);
            }
        }
    }

    /// <summary>
    /// Creates page content without mutating the frame navigation stack.
    /// Used by workstation shells when embedding pages into dock panes.
    /// </summary>
    public FrameworkElement CreatePageContent(
        string pageTag,
        object? parameter = null,
        WorkspaceChromePresentationMode presentationMode = WorkspaceChromePresentationMode.Docked,
        IServiceScope? workspaceScope = null)
    {
        var canonicalPageTag = ShellNavigationCatalog.GetCanonicalPageTag(pageTag);
        var switchedOff = FindSwitchedOffCapability(canonicalPageTag);
        if (switchedOff is not null)
        {
            return CreateCapabilitySwitchedOffContent(canonicalPageTag, switchedOff);
        }

        var requestedPageType = GetPageType(pageTag) ?? GetPageType(canonicalPageTag)
            ?? throw new InvalidOperationException($"Unknown page tag '{pageTag}'.");
        var pageType = GetPageType(canonicalPageTag) ?? requestedPageType;
        var effectiveParameter = parameter ?? TransformNavigationParameter(pageTag, requestedPageType, null);

        return CreatePageContentCore(
            canonicalPageTag,
            pageType,
            effectiveParameter,
            presentationMode,
            workspaceScope?.ServiceProvider ?? ResolveWorkspaceServiceProvider(canonicalPageTag));
    }

    /// <summary>
    /// Navigates using the explicit scope or the registered workspace's retained scope.
    /// </summary>
    public bool NavigateTo(string pageTag, object? parameter = null, IServiceScope? workspaceScope = null)
    {
        var previousProvider = _navigationScopeProvider.Value;
        _navigationScopeProvider.Value = workspaceScope?.ServiceProvider ?? ResolveWorkspaceServiceProvider(pageTag);
        try
        {
            var canonicalPageTag = ShellNavigationCatalog.GetCanonicalPageTag(pageTag);
            var requestedPageType = GetPageType(pageTag) ?? GetPageType(canonicalPageTag);
            if (requestedPageType is null)
            {
                return base.NavigateTo(pageTag, parameter);
            }

            var effectiveParameter = parameter ?? TransformNavigationParameter(pageTag, requestedPageType, null);
            return base.NavigateTo(canonicalPageTag, effectiveParameter);
        }
        finally
        {
            _navigationScopeProvider.Value = previousProvider;
        }
    }

    /// <inheritdoc />
    public bool IsPageAvailable(string pageTag)
        => IsPageRegistered(pageTag)
           && FindSwitchedOffCapability(ShellNavigationCatalog.GetCanonicalPageTag(pageTag)) is null;

    /// <summary>
    /// Returns the feature capability that hides this page when it is switched off, or null when
    /// the page is not gated, its switch is on, or no capability gate is composed.
    /// </summary>
    private Meridian.Core.Config.FeatureCapabilityDescriptor? FindSwitchedOffCapability(string canonicalPageTag)
    {
        var descriptor = Meridian.Core.Config.FeatureCapabilityCatalog.FindByDesktopPage(canonicalPageTag);
        if (descriptor is null)
        {
            return null;
        }

        var gate = _serviceProvider?.GetService<Meridian.Wpf.Features.IFeatureCapabilityGate>();
        return gate is null || gate.IsEnabled(descriptor.CapabilityKey) ? null : descriptor;
    }

    private static FrameworkElement CreateCapabilitySwitchedOffContent(string pageTag, Meridian.Core.Config.FeatureCapabilityDescriptor descriptor)
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(24)
        };

        panel.Children.Add(new TextBlock
        {
            Text = $"{ShellNavigationCatalog.GetPageTitle(pageTag)} is switched off",
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        });

        panel.Children.Add(new TextBlock
        {
            Text = $"The '{descriptor.DisplayName}' feature capability is off, so this page is hidden. " +
                   "Turn it back on in Settings > Capability toggles to open it.",
            TextWrapping = TextWrapping.Wrap
        });

        System.Windows.Automation.AutomationProperties.SetAutomationId(panel, "FeatureCapabilitySwitchedOff");
        return panel;
    }

    private IServiceProvider? ResolveWorkspaceServiceProvider(string pageTag)
    {
        var workspaceId = ShellNavigationCatalog.InferWorkspaceIdForPageTag(pageTag);
        return string.IsNullOrWhiteSpace(workspaceId)
            ? null
            : _serviceProvider?.GetService<WorkspaceService>()?.GetOrCreateWorkspaceScope(workspaceId)?.ServiceProvider;
    }

    /// <inheritdoc />
    protected override bool NavigateToPageCore(string pageTag, Type pageType, object? parameter)
    {
        // Every navigation path (by tag through either overload or the interface, or by type)
        // reaches this method, so the feature-switch check lives here. A switched-off page is
        // explained on screen instead of opened, and the navigation reports that it did not happen.
        var canonicalPageTag = ShellNavigationCatalog.GetCanonicalPageTag(pageTag);
        var switchedOff = FindSwitchedOffCapability(canonicalPageTag);
        if (switchedOff is not null)
        {
            LoggingService.Instance.LogInfo(
                "Navigation to a page switched off by a feature capability was refused.",
                ("page", canonicalPageTag),
                ("capability", switchedOff.CapabilityKey));
            // A refused navigation must leave both the frame and its journal untouched.
            _serviceProvider?.GetService<NotificationService>()?.ShowNotification(
                $"{ShellNavigationCatalog.GetPageTitle(canonicalPageTag)} is switched off",
                $"Turn on '{switchedOff.DisplayName}' in Settings > Capability toggles to open it.");
            return false;
        }

        if (_frame == null)
            return false;

        try
        {
            NavigationStarting?.Invoke(this, new NavigationEventArgs { PageTag = pageTag, Parameter = parameter });
            var content = CreatePageContentCore(
                pageTag,
                pageType,
                parameter,
                _presentationMode,
                _navigationScopeProvider.Value);
            content.SetValue(JournalPageTagProperty, pageTag);
            var result = _frame.Navigate(content);
            if (!result && _serviceProvider is null)
            {
                return true;
            }

            if (result)
            {
                // Trigger onboarding tour for the navigated page if applicable
                if (!string.IsNullOrWhiteSpace(pageTag))
                {
                    CheckOnboardingTourForPage(pageTag);
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            var pageName = pageType.Name;
            LoggingService.Instance.LogError("Navigation to {Page} failed: {Error}", ex,
                ("Page", pageName), ("Error", ex.ToString()));
            if (_serviceProvider is null)
            {
                try
                {
                    _frame.Navigate(new Page());
                }
                catch (Exception blankNavEx)
                {
                    // Last-resort blank navigation failed too; nothing more we can do here.
                    LoggingService.Instance.LogDebug(
                        "Fallback blank-page navigation failed.",
                        ("exception", blankNavEx.GetType().Name),
                        ("message", blankNavEx.Message));
                }

                return true;
            }

            _frame.Navigate(CreateNavigationErrorPage(pageName, ex));

            try
            {
                MessageBox.Show(
                    $"Navigation to '{pageName}' failed.\n\n{ex.Message}",
                    "Navigation Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (Exception dialogEx)
            {
                // Last-resort path: keep the error page visible even if the dialog fails.
                LoggingService.Instance.LogDebug(
                    "Navigation error dialog failed to display.",
                    ("exception", dialogEx.GetType().Name),
                    ("message", dialogEx.Message));
            }

            return false;
        }
    }

    /// <summary>
    /// Checks if an onboarding tour should be shown for the navigated page
    /// and raises the TourAvailable event if so.
    /// </summary>
    private static void CheckOnboardingTourForPage(string pageTag)
    {
        try
        {
            var tourService = Meridian.Ui.Services.OnboardingTourService.Instance;
            if (tourService.IsTourActive)
                return;

            var tour = tourService.GetTourForPage(pageTag);
            if (tour != null)
            {
                tourService.StartTour(tour.Id);
            }
        }
        catch (Exception ex)
        {
            // Onboarding tours are optional UX; a failure here must not block navigation.
            LoggingService.Instance.LogDebug(
                "Failed to evaluate onboarding tour for page.",
                ("exception", ex.GetType().Name),
                ("message", ex.Message),
                ("page", pageTag));
        }
    }

    /// <inheritdoc />
    public override void GoBack()
        // Unlike the synchronous base implementation, wait for the frame to confirm
        // navigation before changing breadcrumbs. Back can be cancelled.
        => GoBackCore();

    /// <inheritdoc />
    protected override void GoBackCore()
    {
        if (_frame?.CanGoBack == true)
        {
            _frame.GoBack();
        }
    }

    /// <inheritdoc />
    protected override void ClearHistoryCore()
    {
        if (_frame is null)
        {
            return;
        }

        if (!_frame.Dispatcher.CheckAccess())
        {
            _frame.Dispatcher.Invoke(ClearHistoryCore);
            return;
        }

        while (_frame.CanGoBack)
        {
            _frame.RemoveBackEntry();
        }
    }

    /// <inheritdoc />
    protected override object? TransformNavigationParameter(string pageTag, Type pageType, object? parameter)
    {
        if (parameter is not null)
        {
            return parameter;
        }

        var evidenceSubject = TryResolveEvidenceWorkbenchSubject(pageTag);
        if (evidenceSubject is not null)
        {
            // The Evidence Workbench page parses "{subjectKind}/{subjectId}" via its Parameter.
            return evidenceSubject;
        }

        return pageTag switch
        {
            "FundBanking" => new FundOperationsNavigationContext(Tab: FundOperationsTab.Banking),
            "FundPortfolio" => new FundOperationsNavigationContext(Tab: FundOperationsTab.Portfolio),
            "FundCashFinancing" => new FundOperationsNavigationContext(Tab: FundOperationsTab.CashFinancing),
            "FundLedger" => new FundOperationsNavigationContext(Tab: FundOperationsTab.Journal),
            "OperationsClose" => new FundOperationsNavigationContext(Tab: FundOperationsTab.ReportPack),
            "FundTrialBalance" => new FundOperationsNavigationContext(Tab: FundOperationsTab.TrialBalance),
            "FundReconciliation" => new FundOperationsNavigationContext(Tab: FundOperationsTab.Reconciliation),
            "FundAuditTrail" => new FundOperationsNavigationContext(Tab: FundOperationsTab.AuditTrail),
            "FundReportPack" => new FundOperationsNavigationContext(Tab: FundOperationsTab.ReportPack),
            _ => parameter
        };
    }

    private static string? TryResolveEvidenceWorkbenchSubject(string pageTag)
    {
        var trimmed = pageTag.Trim();
        const string prefix = "EvidenceWorkbench:";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var subject = trimmed[prefix.Length..].Trim().TrimStart('/');
        return string.IsNullOrWhiteSpace(subject) ? null : subject;
    }

    /// <summary>
    /// Creates a page instance using the DI container if available, falling back to Activator.
    /// When no service provider is configured and the page type has no parameterless constructor
    /// (e.g. in unit tests), a placeholder <see cref="Page"/> is returned so that navigation
    /// orchestration (history tracking, event raising) can still be validated.
    /// </summary>
    private FrameworkElement CreatePageContentCore(
        string pageTag,
        Type pageType,
        object? parameter,
        WorkspaceChromePresentationMode presentationMode,
        IServiceProvider? scopedProvider = null)
    {
        var serviceProvider = scopedProvider ?? _serviceProvider;
        var page = CreatePage(pageTag, pageType, serviceProvider);
        // Construction failures retain their compatibility UI, but a fallback does not
        // establish that the registered page is rendered for screenshot readiness.
        var renderedPageTag = pageType.IsInstanceOfType(page) ? pageTag : null;
        if (page is IWorkspaceShellPageContextAware contextAware)
        {
            contextAware.ApplyWorkspaceShellPageTag(pageTag);
        }

        if (page is not FrameworkElement element)
        {
            throw new InvalidOperationException($"Page '{pageType.Name}' is not a FrameworkElement.");
        }

        serviceProvider?.GetService<IViewModelViewResolver>()?.AutoWire(element, serviceProvider);
        ApplyNavigationParameter(page, parameter);

        if (serviceProvider is not null &&
            page is Page wpfPage &&
            ShouldWrapWithWorkspaceChrome(pageTag, pageType))
        {
            element = new WorkspaceDeepPageHostPage(
                this,
                serviceProvider.GetService<WorkspaceShellContextService>(),
                pageTag,
                wpfPage,
                parameter,
                presentationMode);
        }

        // Keep rendered content identity separate from the shell's requested navigation state.
        element.SetValue(ContentPageTagProperty, renderedPageTag);
        return element;
    }

    private static bool ShouldWrapWithWorkspaceChrome(string pageTag, Type pageType)
    {
        if (pageType == typeof(WorkspaceDeepPageHostPage))
        {
            return false;
        }

        if (ShellNavigationCatalog.IsWorkspaceShellPageTag(pageTag))
        {
            return false;
        }

        return ShellNavigationCatalog.GetPage(pageTag) is not null;
    }

    private object CreatePage(string pageTag, Type pageType, IServiceProvider? serviceProvider)
    {
        if (serviceProvider != null)
        {
            try
            {
                return serviceProvider.GetService(pageType) ?? ActivatorUtilities.CreateInstance(serviceProvider, pageType);
            }
            catch (Exception ex)
            {
                // Unit tests and partial workspace scopes may not load the full app resource graph.
                LoggingService.Instance.LogError("Construction of page '{PageTag}' ({PageType}) failed; using compatibility fallback.", ex,
                    ("PageTag", pageTag), ("PageType", pageType.Name));
                return CreateFallbackPage(pageTag, serviceProvider);
            }
        }

        try
        {
            return Activator.CreateInstance(pageType) ?? new Page();
        }
        catch (Exception)
        {
            // Unit tests exercise shell routing without app DI/resources; use an inert page.
            return CreateFallbackPage(pageTag, serviceProvider);
        }
    }

    private static Page CreateFallbackPage(string pageTag, IServiceProvider? serviceProvider)
    {
        if (ShellNavigationCatalog.IsWorkspaceShellPageTag(pageTag))
        {
            return serviceProvider?.GetService<WorkspaceCapabilityHomePage>()
                ?? (serviceProvider is null
                    ? new WorkspaceCapabilityHomePage()
                    : ActivatorUtilities.CreateInstance<WorkspaceCapabilityHomePage>(serviceProvider));
        }

        return new Page();
    }

    private static void ApplyNavigationParameter(object page, object? parameter)
    {
        if (parameter is null || page is not Page wpfPage || wpfPage.DataContext is null)
        {
            return;
        }

        var parameterProperty = wpfPage.DataContext.GetType().GetProperty("Parameter");
        parameterProperty?.SetValue(wpfPage.DataContext, parameter);
    }

    private static Page CreateNavigationErrorPage(string pageName, Exception ex)
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(24)
        };

        panel.Children.Add(new TextBlock
        {
            Text = $"Unable to open {pageName}",
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        });

        panel.Children.Add(new TextBlock
        {
            Text = ex.Message,
            TextWrapping = TextWrapping.Wrap
        });

        return new Page
        {
            Content = panel
        };
    }
}
