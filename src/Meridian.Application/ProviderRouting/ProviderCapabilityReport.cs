using System.Reflection;
using Meridian.Contracts.Api;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.DataSources;
using WizardProviderDescriptor = Meridian.Application.Wizard.Metadata.ProviderDescriptor;
using WizardProviderRegistry = Meridian.Application.Wizard.Metadata.ProviderRegistry;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// Whether the credentials a provider's adapters declare are present. Presence is never
/// authentication, entitlement or a successful connection.
/// </summary>
public enum ProviderCredentialState
{
    /// <summary>The adapters declare no required credential.</summary>
    NoCredentialsRequired,

    /// <summary>Every required credential has a value in at least one of its declared variables.</summary>
    CredentialsPresent,

    /// <summary>
    /// Some required credentials are missing, but at least one is set or at least one capability
    /// works without them (Nasdaq Data Link backfill works anonymously; its search needs the key).
    /// </summary>
    CredentialsIncomplete,

    /// <summary>No required credential has a value and every capability needs one.</summary>
    CredentialsMissing
}

/// <summary>Capability surfaces a provider family can implement.</summary>
public enum ProviderCapabilitySurface
{
    Streaming,
    Historical,
    SymbolSearch,
    CorporateActions,
    OptionsChain,
    Brokerage
}

/// <summary>
/// A credential as the provider's adapter classes declare it through
/// <see cref="RequiresCredentialAttribute"/>: the variables the adapter itself reads at runtime,
/// and the capability surfaces whose adapter cannot work without it.
/// </summary>
public sealed record ProviderCredentialDeclaration(
    string Name,
    string DisplayName,
    IReadOnlyList<string> EnvironmentVariables,
    IReadOnlyList<ProviderCapabilitySurface> RequiredFor)
{
    /// <summary>No adapter of the family needs this credential to work.</summary>
    public bool Optional => RequiredFor.Count == 0;
}

/// <summary>A declared credential and whether one of its variables currently has a value. Never the value.</summary>
public sealed record ProviderCredentialPresence(
    string Name,
    string DisplayName,
    IReadOnlyList<string> EnvironmentVariables,
    bool Optional,
    IReadOnlyList<ProviderCapabilitySurface> RequiredFor,
    bool Present);

/// <summary>
/// One implemented capability surface, the instrument types it is declared for, and the
/// required credentials for it that are not set.
/// </summary>
public sealed record ProviderSurfaceCapability(
    ProviderCapabilitySurface Surface,
    IReadOnlyList<string> InstrumentTypes,
    IReadOnlyList<string> MissingCredentials);

/// <summary>
/// One provider family: what this build implements (from the adapter-verified catalog), the
/// credentials its adapters read, whether they are present, and prerequisites this report
/// cannot check.
/// </summary>
public sealed record ProviderCapabilityReportEntry(
    string ProviderId,
    string DisplayName,
    IReadOnlyList<ProviderSurfaceCapability> Surfaces,
    ProviderCredentialState CredentialState,
    IReadOnlyList<ProviderCredentialPresence> Credentials,
    IReadOnlyList<string> UncheckedPrerequisites,
    string? AccessNote);

/// <summary>Provider capability report: implementation support joined with credential presence.</summary>
public sealed record ProviderCapabilityReport(
    DateTimeOffset GeneratedAt,
    string EvidenceScope,
    IReadOnlyList<string> InstrumentTypes,
    IReadOnlyList<ProviderCapabilityReportEntry> Providers);

/// <summary>
/// Builds the provider capability report from the same sources the runtime uses:
/// <see cref="ProviderInstrumentCapabilityMatrixService"/> (the per-instrument rules the
/// browser Data workspace shows) and the <see cref="RequiresCredentialAttribute"/> declarations
/// on each catalogued adapter type. It reads environment variable presence only.
/// </summary>
public static class ProviderCapabilityReportBuilder
{
    /// <summary>States what the report can and cannot establish.</summary>
    public const string EvidenceScope =
        "Implementation support comes from the provider capability catalog in this build. " +
        "Credential presence is read from environment variables only; values in the configuration file are not inspected. " +
        "Present credentials are not verified: authentication, entitlement and connectivity are not checked.";

    public static ProviderCapabilityReport Build(Func<string, string?>? readEnvironment = null, TimeProvider? clock = null)
    {
        readEnvironment ??= Environment.GetEnvironmentVariable;
        var matrix = new ProviderInstrumentCapabilityMatrixService().GetMatrix();
        var descriptors = ProviderCapabilityDescriptorCatalog.Descriptors
            .ToDictionary(static descriptor => descriptor.ProviderId, StringComparer.OrdinalIgnoreCase);

        var entries = matrix.Providers
            .Select(row => BuildEntry(row, descriptors[row.ProviderId], readEnvironment))
            .ToArray();

        return new ProviderCapabilityReport(
            GeneratedAt: (clock ?? TimeProvider.System).GetUtcNow(),
            EvidenceScope: EvidenceScope,
            InstrumentTypes: matrix.InstrumentTypes,
            Providers: entries);
    }

    /// <summary>
    /// Credentials declared by the adapter types of a provider family, merged by credential name.
    /// A credential is required for a surface when that surface's adapter declares it without
    /// <see cref="RequiresCredentialAttribute.Optional"/>.
    /// </summary>
    public static IReadOnlyList<ProviderCredentialDeclaration> GetCredentialDeclarations(ProviderCapabilityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var merged = new Dictionary<string, (string DisplayName, List<string> Variables, List<ProviderCapabilitySurface> RequiredFor)>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var undeclaredSurfaces = new List<ProviderCapabilitySurface>();
        foreach (var (type, surface) in SurfaceImplementations(descriptor))
        {
            var attributes = type.GetCustomAttributes<RequiresCredentialAttribute>(inherit: true).ToArray();
            if (attributes.Length == 0 && surface is { } undeclared)
                undeclaredSurfaces.Add(undeclared);

            foreach (var attribute in attributes)
            {
                if (!merged.TryGetValue(attribute.Name, out var existing))
                {
                    order.Add(attribute.Name);
                    existing = (attribute.DisplayName ?? attribute.Name, [], []);
                    merged[attribute.Name] = existing;
                }

                var variables = attribute.EnvironmentVariables.Length == 0 ? [attribute.Name] : attribute.EnvironmentVariables;
                foreach (var variable in variables)
                {
                    if (!existing.Variables.Contains(variable, StringComparer.OrdinalIgnoreCase))
                        existing.Variables.Add(variable);
                }

                if (!attribute.Optional && surface is { } required && !existing.RequiredFor.Contains(required))
                    existing.RequiredFor.Add(required);
            }
        }

        // Some adapters receive the family's keys through their factory and declare nothing. An
        // undeclared adapter is not evidence that it works anonymously, so it is treated as needing
        // every credential the family requires elsewhere. Only an explicit Optional declaration
        // (Nasdaq Data Link backfill) marks a surface as working without the key.
        foreach (var name in order)
        {
            var requiredFor = merged[name].RequiredFor;
            if (requiredFor.Count == 0)
                continue;

            foreach (var surface in undeclaredSurfaces.Where(surface => !requiredFor.Contains(surface)))
                requiredFor.Add(surface);
        }

        return order
            .Select(name => new ProviderCredentialDeclaration(
                name,
                merged[name].DisplayName,
                merged[name].Variables.ToArray(),
                merged[name].RequiredFor.Order().ToArray()))
            .ToArray();
    }

    /// <summary>
    /// Adapter types with the surface they implement. Types that implement no reported surface
    /// (symbol resolvers, compatibility sources) still contribute declarations, never requirements.
    /// </summary>
    private static IEnumerable<(Type Type, ProviderCapabilitySurface? Surface)> SurfaceImplementations(ProviderCapabilityDescriptor descriptor)
    {
        (Type? Type, ProviderCapabilitySurface Surface)[] surfaces =
        [
            (descriptor.Streaming, ProviderCapabilitySurface.Streaming),
            (descriptor.Historical, ProviderCapabilitySurface.Historical),
            (descriptor.Search, ProviderCapabilitySurface.SymbolSearch),
            (descriptor.CorporateActions, ProviderCapabilitySurface.CorporateActions),
            (descriptor.Options, ProviderCapabilitySurface.OptionsChain),
            (descriptor.Brokerage, ProviderCapabilitySurface.Brokerage)
        ];

        foreach (var (type, surface) in surfaces)
        {
            if (type is not null)
                yield return (type, surface);
        }

        foreach (var type in descriptor.Implementations().Except(surfaces.Where(static item => item.Type is not null).Select(static item => item.Type!)))
            yield return (type, null);
    }

    /// <summary>Whether any of the credential's declared variables has a non-blank value.</summary>
    public static bool IsPresent(ProviderCredentialDeclaration declaration, Func<string, string?> readEnvironment)
        => declaration.EnvironmentVariables.Any(variable => !string.IsNullOrWhiteSpace(readEnvironment(variable)));

    /// <summary>
    /// Classifies credential presence across a provider's surfaces; optional credentials never
    /// make a provider incomplete.
    /// </summary>
    public static ProviderCredentialState ClassifyCredentials(
        IReadOnlyList<ProviderCredentialPresence> credentials,
        IReadOnlyList<ProviderSurfaceCapability> surfaces)
    {
        var required = credentials.Where(static credential => !credential.Optional).ToArray();
        if (required.Length == 0)
            return ProviderCredentialState.NoCredentialsRequired;

        if (required.All(static credential => credential.Present))
            return ProviderCredentialState.CredentialsPresent;

        var anyUsableSurface = surfaces.Any(static surface => surface.MissingCredentials.Count == 0);
        return anyUsableSurface || required.Any(static credential => credential.Present)
            ? ProviderCredentialState.CredentialsIncomplete
            : ProviderCredentialState.CredentialsMissing;
    }

    /// <summary>The instrument types one surface is declared for on a provider row.</summary>
    public static IReadOnlyList<string> InstrumentTypesFor(ProviderInstrumentCapabilityRowDto row, ProviderCapabilitySurface surface)
        => surface == ProviderCapabilitySurface.Brokerage
            ? row.Surfaces.Brokerage ? row.DeclaredInstrumentTypes : []
            : row.Cells.Where(cell => surface switch
                {
                    ProviderCapabilitySurface.Streaming => cell.Stream,
                    ProviderCapabilitySurface.Historical => cell.Backfill,
                    ProviderCapabilitySurface.SymbolSearch => cell.SymbolSearch,
                    ProviderCapabilitySurface.CorporateActions => cell.CorporateActions,
                    ProviderCapabilitySurface.OptionsChain => cell.OptionsChain,
                    _ => false
                })
                .Select(static cell => cell.InstrumentType)
                .ToArray();

    private static ProviderCapabilityReportEntry BuildEntry(
        ProviderInstrumentCapabilityRowDto row,
        ProviderCapabilityDescriptor descriptor,
        Func<string, string?> readEnvironment)
    {
        var credentials = GetCredentialDeclarations(descriptor)
            .Select(declaration => new ProviderCredentialPresence(
                declaration.Name,
                declaration.DisplayName,
                declaration.EnvironmentVariables,
                declaration.Optional,
                declaration.RequiredFor,
                IsPresent(declaration, readEnvironment)))
            .ToArray();

        var surfaces = Enum.GetValues<ProviderCapabilitySurface>()
            .Where(surface => IsImplemented(row.Surfaces, surface))
            .Select(surface => new ProviderSurfaceCapability(
                surface,
                InstrumentTypesFor(row, surface),
                credentials
                    .Where(credential => !credential.Present && credential.RequiredFor.Contains(surface))
                    .Select(static credential => credential.Name)
                    .ToArray()))
            .ToArray();

        return new ProviderCapabilityReportEntry(
            ProviderId: row.ProviderId,
            DisplayName: ResolveDisplayName(descriptor),
            Surfaces: surfaces,
            CredentialState: ClassifyCredentials(credentials, surfaces),
            Credentials: credentials,
            UncheckedPrerequisites: DescribeUncheckedPrerequisites(descriptor),
            AccessNote: FindWizardDescriptor(descriptor.ProviderId)?.FreeTierDescription is { Length: > 0 } note ? note : null);
    }

    private static bool IsImplemented(ProviderCapabilitySurfaceDto surfaces, ProviderCapabilitySurface surface)
        => surface switch
        {
            ProviderCapabilitySurface.Streaming => surfaces.Streaming,
            ProviderCapabilitySurface.Historical => surfaces.Historical,
            ProviderCapabilitySurface.SymbolSearch => surfaces.SymbolSearch,
            ProviderCapabilitySurface.CorporateActions => surfaces.CorporateActions,
            ProviderCapabilitySurface.OptionsChain => surfaces.OptionsChain,
            ProviderCapabilitySurface.Brokerage => surfaces.Brokerage,
            _ => false
        };

    private static IReadOnlyList<string> DescribeUncheckedPrerequisites(ProviderCapabilityDescriptor descriptor)
    {
        var notes = new List<string>();
        if (descriptor.ExecutionMode == IBProviderCapabilityExecutionMode.SimulationWhenVendorSdkUnavailable)
        {
            notes.Add("Needs a running TWS or IB Gateway session; not checked by this report.");
            notes.Add("Builds without the vendor IB API use a simulation client instead of live data.");
        }

        if (string.Equals(descriptor.ProviderId, "synthetic", StringComparison.OrdinalIgnoreCase))
            notes.Add("Generates synthetic data for development and tests; it is not market data.");

        if (descriptor.HasBrokerage)
            notes.Add("Brokerage order routing is governed separately; credentials alone never enable live execution.");

        return notes;
    }

    private static string ResolveDisplayName(ProviderCapabilityDescriptor descriptor)
    {
        var wizard = FindWizardDescriptor(descriptor.ProviderId);
        if (wizard is not null)
            return wizard.DisplayName;

        var attribute = descriptor.Implementations()
            .Select(static type => type.GetCustomAttribute<DataSourceAttribute>(inherit: false))
            .FirstOrDefault(attribute => attribute is not null &&
                ProviderIdentity.EqualsId(attribute.Id, descriptor.ProviderId));
        return attribute?.DisplayName ?? descriptor.ProviderId;
    }

    /// <summary>The setup-wizard descriptor for a catalogued provider family, if the wizard lists it.</summary>
    public static WizardProviderDescriptor? FindWizardDescriptor(string providerId)
        => WizardProviderRegistry.All.FirstOrDefault(descriptor => ProviderIdentity.EqualsId(descriptor.Name, providerId));
}
