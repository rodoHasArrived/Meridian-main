using Meridian.Ui.Services.Contracts;

namespace Meridian.Ui.Services.Services;

/// <summary>
/// Abstract base class for navigation management shared across desktop applications.
/// Provides shared page registry, history tracking, breadcrumb generation, and event raising.
/// Platform-specific frame navigation is delegated to derived classes.
/// Part of Phase 6C.2 service deduplication (ROADMAP item 6C.2).
/// </summary>
public abstract class NavigationServiceBase
{
    private readonly Stack<NavigationEntry> _navigationHistory = new();
    private readonly Dictionary<string, Type> _pageRegistry = new();

    /// <summary>Event raised when navigation occurs.</summary>
    public event EventHandler<NavigationEventArgs>? Navigated;

    /// <summary>Gets whether navigation can go back in the history.</summary>
    public virtual bool CanGoBack => _navigationHistory.Count > 1;

    /// <summary>
    /// Initializes the navigation service. Call RegisterPages() to populate the page registry.
    /// </summary>
    protected NavigationServiceBase()
    {
        RegisterAllPages();
    }

    /// <summary>
    /// Navigates to a page by tag name.
    /// </summary>
    /// <param name="pageTag">The page tag to navigate to.</param>
    /// <param name="parameter">Optional navigation parameter.</param>
    /// <returns>True if navigation succeeded.</returns>
    public bool NavigateTo(string pageTag, object? parameter = null)
    {
        if (!_pageRegistry.TryGetValue(pageTag, out var pageType))
        {
            OnNavigationFailed(pageTag);
            return false;
        }

        var effectiveParameter = TransformNavigationParameter(pageTag, pageType, parameter);
        var result = NavigateToPageCore(pageTag, pageType, effectiveParameter);

        if (result)
        {
            var entry = new NavigationEntry
            {
                PageTag = pageTag,
                Parameter = effectiveParameter,
                Timestamp = DateTime.UtcNow
            };
            _navigationHistory.Push(entry);

            Navigated?.Invoke(this, new NavigationEventArgs
            {
                PageTag = pageTag,
                Parameter = effectiveParameter
            });
        }

        return result;
    }

    /// <summary>
    /// Navigates to a page type directly.
    /// </summary>
    public bool NavigateTo(Type pageType, object? parameter = null)
    {
        var pageTag = ResolvePageTag(pageType);
        if (!NavigateToPageCore(pageTag, pageType, parameter))
        {
            return false;
        }

        _navigationHistory.Push(new NavigationEntry { PageTag = pageTag, Parameter = parameter, Timestamp = DateTime.UtcNow });
        return true;
    }

    /// <summary>
    /// Navigates back in the history.
    /// </summary>
    public virtual void GoBack()
    {
        if (CanGoBack)
        {
            GoBackCore();
            if (_navigationHistory.Count > 0)
            {
                _navigationHistory.Pop();
            }
        }
    }

    /// <summary>
    /// Removes the breadcrumb for an entry pruned from the native back stack.
    /// The frame still displays the current page.
    /// </summary>
    protected void DiscardPreviousBreadcrumb(string removedPageTag)
    {
        if (_navigationHistory.Count > 1)
        {
            var current = _navigationHistory.Pop();
            if (string.Equals(_navigationHistory.Peek().PageTag, removedPageTag, StringComparison.OrdinalIgnoreCase))
            {
                _navigationHistory.Pop();
            }

            _navigationHistory.Push(current);
        }
    }

    /// <summary>Synchronizes a completed native history traversal with its actual destination.</summary>
    protected void RecordRestoredPage(string pageTag, bool back)
    {
        if (back && _navigationHistory.Count > 0)
        {
            _navigationHistory.Pop();
            if (string.Equals(GetCurrentPageTag(), pageTag, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        _navigationHistory.Push(new NavigationEntry { PageTag = pageTag, Timestamp = DateTime.UtcNow });
    }

    /// <summary>
    /// Gets the page type for a given tag.
    /// </summary>
    public Type? GetPageType(string pageTag)
    {
        return _pageRegistry.TryGetValue(pageTag, out var pageType) ? pageType : null;
    }

    /// <summary>
    /// Gets navigation breadcrumbs (history entries).
    /// </summary>
    public IReadOnlyList<NavigationEntry> GetBreadcrumbs()
    {
        return _navigationHistory.ToArray();
    }

    /// <summary>
    /// Gets all registered page tags.
    /// </summary>
    public IReadOnlyCollection<string> GetRegisteredPages() => _pageRegistry.Keys;

    /// <summary>
    /// Checks if a page tag is registered.
    /// </summary>
    public bool IsPageRegistered(string pageTag) => _pageRegistry.ContainsKey(pageTag);

    /// <summary>
    /// Gets the current page tag from history.
    /// </summary>
    public string? GetCurrentPageTag()
    {
        return _navigationHistory.Count > 0
            ? _navigationHistory.Peek().PageTag
            : null;
    }

    /// <summary>
    /// Clears navigation history.
    /// </summary>
    public virtual void ClearHistory()
    {
        _navigationHistory.Clear();
        ClearHistoryCore();
    }

    /// <summary>
    /// Registers a page in the page registry.
    /// </summary>
    /// <param name="tag">The unique tag for the page.</param>
    /// <param name="pageType">The Type of the page.</param>
    protected void RegisterPage(string tag, Type pageType)
    {
        _pageRegistry[tag] = pageType;
    }

    /// <summary>
    /// When overridden, registers all navigable pages by calling RegisterPage for each.
    /// </summary>
    protected abstract void RegisterAllPages();

    /// <summary>
    /// When overridden, performs the platform-specific navigation to a page type.
    /// </summary>
    /// <param name="pageTag">The registered navigation tag used for metadata-aware routing.</param>
    /// <param name="pageType">The Type of the page to navigate to.</param>
    /// <param name="parameter">Optional navigation parameter.</param>
    /// <returns>True if navigation succeeded.</returns>
    protected abstract bool NavigateToPageCore(string pageTag, Type pageType, object? parameter);

    /// <summary>
    /// When overridden, performs the platform-specific back navigation.
    /// </summary>
    protected abstract void GoBackCore();

    /// <summary>
    /// When overridden, clears the platform-specific navigation stack.
    /// </summary>
    protected abstract void ClearHistoryCore();

    /// <summary>
    /// Allows derived navigation services to normalize or synthesize parameters
    /// for page-tag aliases before a page is created.
    /// </summary>
    protected virtual object? TransformNavigationParameter(string pageTag, Type pageType, object? parameter)
        => parameter;

    /// <summary>
    /// Called when navigation to an unknown page tag is attempted.
    /// </summary>
    protected virtual void OnNavigationFailed(string pageTag)
    {
    }

    private string ResolvePageTag(Type pageType)
    {
        foreach (var entry in _pageRegistry)
        {
            if (entry.Value == pageType)
            {
                return entry.Key;
            }
        }

        return pageType.Name;
    }
}
