using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Wpf.Models;
using Meridian.Wpf.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Shell.ViewModels;

/// <summary>
/// Explains, above the current desktop page, why it is limited on the connected host and what to
/// configure. The host decides which capabilities a page needs and words the headline, so the
/// desktop and browser workstations cannot disagree.
/// </summary>
public sealed class PageReadinessViewModel : BindableBase
{
    private readonly IWorkstationPageReadinessApiClient? _client;
    private int _revision;
    private string _headline = string.Empty;
    private string _detail = string.Empty;
    private bool _isVisible;

    public PageReadinessViewModel(IWorkstationPageReadinessApiClient? client = null)
    {
        _client = client;
    }

    public bool IsVisible
    {
        get => _isVisible;
        private set => SetProperty(ref _isVisible, value);
    }

    public string Headline
    {
        get => _headline;
        private set => SetProperty(ref _headline, value);
    }

    public string Detail
    {
        get => _detail;
        private set => SetProperty(ref _detail, value);
    }

    /// <summary>
    /// The workstation page path that stands for a desktop page. Pages the Security Master switch
    /// gates resolve to the Security Master page, and Direct lending to the loan book. Every other page sits under its workspace, whose
    /// home page is the workspace root. Returns null for a page outside every workspace.
    /// </summary>
    public static string? ResolvePagePath(string? pageTag)
    {
        if (string.IsNullOrWhiteSpace(pageTag))
        {
            return null;
        }

        var tag = ShellNavigationCatalog.GetCanonicalPageTag(pageTag);
        if (FeatureCapabilityCatalog.FindByDesktopPage(tag)?.CapabilityKey == FeatureCapabilityCatalog.SecurityMasterKey)
        {
            return "/accounting/security-master";
        }

        if (string.Equals(tag, "DirectLending", StringComparison.OrdinalIgnoreCase))
        {
            return "/portfolio/loan-book";
        }

        var workspaceId = ShellNavigationCatalog.InferWorkspaceIdForPageTag(tag);
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            return null;
        }

        return string.Equals(ShellNavigationCatalog.GetWorkspace(workspaceId)?.HomePageTag, tag, StringComparison.OrdinalIgnoreCase)
            ? $"/{workspaceId}"
            : $"/{workspaceId}/{tag}";
    }

    /// <summary>
    /// Loads the readiness of a page. A failed read shows nothing: it is not evidence that the
    /// page is limited. A read that finishes after a newer one started is dropped.
    /// </summary>
    public async Task RefreshAsync(string? pageTag, CancellationToken ct = default)
    {
        var revision = Interlocked.Increment(ref _revision);
        await ApplyAsync(revision, null).ConfigureAwait(false);

        if (_client is null || ResolvePagePath(pageTag) is not { } page)
        {
            return;
        }

        SetupPageReadinessDto? readiness;
        try
        {
            readiness = await _client.GetAsync(page, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();
        await ApplyAsync(revision, readiness).ConfigureAwait(false);
    }

    private async Task ApplyAsync(int revision, SetupPageReadinessDto? readiness)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyCurrent(revision, readiness);
            return;
        }

        // Awaited so a finished refresh means the notice is up to date.
        await dispatcher.InvokeAsync(() => ApplyCurrent(revision, readiness));
    }

    private void ApplyCurrent(int revision, SetupPageReadinessDto? readiness)
    {
        if (revision != Volatile.Read(ref _revision))
        {
            return;
        }

        var limited = readiness?.Capabilities?.Where(static capability => capability.NeedsAttention).ToArray() ?? [];
        Headline = string.Join("; ", limited.Select(static capability => capability.Headline));
        Detail = string.Join(Environment.NewLine, limited.SelectMany(static capability => capability.Steps.Count == 0
            ? [capability.StatusDetail]
            : capability.Steps.Select(static step => step.Remediation is { } remediation
                ? $"{step.Detail} {remediation.Summary}"
                : step.Detail)));
        IsVisible = limited.Length > 0;
    }
}
