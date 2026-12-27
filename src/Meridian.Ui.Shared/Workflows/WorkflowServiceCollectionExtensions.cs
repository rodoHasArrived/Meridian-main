using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>
/// Registers workflow definitions, the workflow registry, and file-backed workflow presets.
/// </summary>
public static class WorkflowServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflowLibrary(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IWorkflowDefinitionProvider, BuiltInWorkflowDefinitionProvider>());
        services.TryAddSingleton<WorkflowRegistry>();
        services.AddSingleton<IWorkflowActionCatalog>(sp => sp.GetRequiredService<WorkflowRegistry>());
        services.AddSingleton<WorkflowLibraryService>();
        services.AddSingleton<IWorkflowPresetStore>(sp =>
        {
            var dataRoot = ResolveDataRoot(sp);
            return new FileWorkflowPresetStore(
                dataRoot,
                sp.GetRequiredService<ILogger<FileWorkflowPresetStore>>());
        });
        services.AddSingleton<WorkflowPresetService>();
        // Per-operator default operating scope (C1), stored beside the workflow presets.
        services.AddSingleton<IOperatorScopePreferenceStore>(sp => new FileOperatorScopePreferenceStore(
            ResolveDataRoot(sp),
            sp.GetRequiredService<ILogger<FileOperatorScopePreferenceStore>>()));
        // Per-operator saved worklists over the operator inbox (filters only; never scope or authority).
        services.AddSingleton<IOperatorWorklistStore>(sp => new FileOperatorWorklistStore(
            ResolveDataRoot(sp),
            sp.GetRequiredService<ILogger<FileOperatorWorklistStore>>()));
        // Per-operator investigations: a question, the pages gathered for it, and notes (never a record).
        services.AddSingleton<IInvestigationStore>(sp => new FileInvestigationStore(
            ResolveDataRoot(sp),
            sp.GetRequiredService<ILogger<FileInvestigationStore>>()));
        // Per-operator presentation preferences (theme, density, time zone, descriptions, shortcuts).
        services.AddSingleton<IOperatorPreferenceStore>(sp => new FileOperatorPreferenceStore(
            ResolveDataRoot(sp),
            sp.GetRequiredService<ILogger<FileOperatorPreferenceStore>>()));
        // Per-operator last visit to each surface (C3), for "since your last visit" markers.
        services.AddSingleton<IOperatorSurfaceVisitStore>(sp => new FileOperatorSurfaceVisitStore(
            ResolveDataRoot(sp),
            sp.GetRequiredService<ILogger<FileOperatorSurfaceVisitStore>>()));
        // Which installation this host is (stable per data root, declared environment classification),
        // and the operator's personal workspace items exchanged between devices by host revision.
        services.AddSingleton<IInstallationIdentityProvider>(sp => new FileInstallationIdentityStore(
            ResolveDataRoot(sp),
            ResolveDeclaredEnvironment(sp),
            sp.GetRequiredService<ILogger<FileInstallationIdentityStore>>()));
        services.AddSingleton<IPersonalWorkspaceStore>(sp => new FilePersonalWorkspaceStore(
            ResolveDataRoot(sp),
            sp.GetRequiredService<IInstallationIdentityProvider>(),
            sp.GetRequiredService<ILogger<FilePersonalWorkspaceStore>>()));
        return services;
    }

    /// <summary>
    /// The administrator-declared environment classification. Read from configuration
    /// (<c>Meridian:Installation:Environment</c>) or the <c>MERIDIAN_INSTALLATION_ENVIRONMENT</c>
    /// variable; never copied with a data root and never inferred.
    /// </summary>
    private static string? ResolveDeclaredEnvironment(IServiceProvider services)
    {
        var configuration = services.GetService<Microsoft.Extensions.Configuration.IConfiguration>();
        var configured = configuration?["Meridian:Installation:Environment"];
        return string.IsNullOrWhiteSpace(configured)
            ? Environment.GetEnvironmentVariable("MERIDIAN_INSTALLATION_ENVIRONMENT")
            : configured;
    }

    private static string ResolveDataRoot(IServiceProvider services)
    {
        var applicationConfig = services.GetService<Meridian.Application.UI.ConfigStore>();
        if (applicationConfig is not null)
        {
            return applicationConfig.GetDataRoot();
        }

        var sharedConfig = services.GetService<Meridian.Ui.Shared.Services.ConfigStore>();
        if (sharedConfig is not null)
        {
            return sharedConfig.GetDataRoot();
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Meridian",
            "workstation");
    }
}
