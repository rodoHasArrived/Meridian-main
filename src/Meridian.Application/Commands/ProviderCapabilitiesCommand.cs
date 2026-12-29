using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.ProviderRouting;
using Meridian.Platform.Results;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles <c>--provider-capabilities</c>: which provider families this build implements for
/// an instrument type and capability, and whether the credentials their adapters read are
/// present. Answers "which provider can backfill bonds here?" for an operator or an agent
/// without starting the host or contacting a vendor.
/// </summary>
internal sealed class ProviderCapabilitiesCommand : ICliCommand
{
    internal const string Flag = "--provider-capabilities";
    private const string InstrumentTypeOption = "--instrument-type";
    private const string CapabilityOption = "--capability";
    private const string FixedIncomeTaskOption = "--fixed-income-task";
    private const string JsonFlag = "--json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly IReadOnlyDictionary<string, ProviderCapabilitySurface> CapabilityNames =
        new Dictionary<string, ProviderCapabilitySurface>(StringComparer.OrdinalIgnoreCase)
        {
            ["streaming"] = ProviderCapabilitySurface.Streaming,
            ["historical"] = ProviderCapabilitySurface.Historical,
            ["backfill"] = ProviderCapabilitySurface.Historical,
            ["search"] = ProviderCapabilitySurface.SymbolSearch,
            ["symbol-search"] = ProviderCapabilitySurface.SymbolSearch,
            ["corporate-actions"] = ProviderCapabilitySurface.CorporateActions,
            ["options"] = ProviderCapabilitySurface.OptionsChain,
            ["options-chain"] = ProviderCapabilitySurface.OptionsChain,
            ["brokerage"] = ProviderCapabilitySurface.Brokerage
        };

    private static readonly string[] CanonicalCapabilityNames =
        ["streaming", "historical", "search", "corporate-actions", "options-chain", "brokerage"];

    private readonly Func<string, string?> _readEnvironment;
    private readonly TextWriter? _out;
    private readonly TextWriter? _error;

    public ProviderCapabilitiesCommand()
        : this(null, null, null)
    {
    }

    internal ProviderCapabilitiesCommand(Func<string, string?>? readEnvironment, TextWriter? output, TextWriter? error)
    {
        _readEnvironment = readEnvironment ?? Environment.GetEnvironmentVariable;
        _out = output;
        _error = error;
    }

    public IReadOnlyList<string> Triggers { get; } = [Flag];

    // Leave mixed host commands and deployment options to normal startup dispatch.
    internal static bool IsStandaloneQuery(string[] args)
    {
        string[] options = [Flag, InstrumentTypeOption, CapabilityOption, FixedIncomeTaskOption, JsonFlag];
        return CliArguments.HasFlag(args, Flag) && args.All(arg =>
            !arg.StartsWith('-') || options.Contains(arg, StringComparer.OrdinalIgnoreCase));
    }

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    public Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        var output = _out ?? Console.Out;
        var error = _error ?? Console.Error;
        if (CliArguments.HasFlag(args, FixedIncomeTaskOption))
            return Task.FromResult(WriteFixedIncomeTask(args, output, error));

        var report = ProviderCapabilityReportBuilder.Build(_readEnvironment);

        var instrumentType = CliArguments.GetValue(args, InstrumentTypeOption);
        if (instrumentType is not null)
        {
            var match = report.InstrumentTypes.FirstOrDefault(type => string.Equals(type, instrumentType.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error.WriteLine($"Error: unknown instrument type '{instrumentType}'.");
                error.WriteLine($"Valid instrument types: {string.Join(", ", report.InstrumentTypes)}");
                return Task.FromResult(CliResult.Fail(ErrorCode.ValidationFailed));
            }

            instrumentType = match;
        }

        ProviderCapabilitySurface? capability = null;
        var capabilityName = CliArguments.GetValue(args, CapabilityOption);
        if (capabilityName is not null)
        {
            if (!CapabilityNames.TryGetValue(capabilityName.Trim(), out var surface))
            {
                error.WriteLine($"Error: unknown capability '{capabilityName}'.");
                error.WriteLine($"Valid capabilities: {string.Join(", ", CanonicalCapabilityNames)}");
                return Task.FromResult(CliResult.Fail(ErrorCode.ValidationFailed));
            }

            capability = surface;
        }

        var filtered = Filter(report, instrumentType, capability);
        output.Write(CliArguments.HasFlag(args, JsonFlag)
            ? JsonSerializer.Serialize(filtered, JsonOptions) + Environment.NewLine
            : Format(filtered, report, instrumentType, capability));
        return Task.FromResult(CliResult.Ok());
    }

    private static CliResult WriteFixedIncomeTask(string[] args, TextWriter output, TextWriter error)
    {
        if (CliArguments.HasFlag(args, InstrumentTypeOption) || CliArguments.HasFlag(args, CapabilityOption))
        {
            error.WriteLine("Use --fixed-income-task separately from --instrument-type and --capability.");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        var matrix = new ProviderInstrumentCapabilityMatrixService().GetMatrix();
        var declarations = matrix.Providers.SelectMany(provider => (provider.FixedIncomeTasks ?? [])
            .Select(task => new { provider.ProviderId, task.Task, task.AdapterSupport, task.Detail })).ToArray();
        var requested = CliArguments.GetValue(args, FixedIncomeTaskOption)?.Trim();
        var providers = declarations.Where(row => string.Equals(row.Task, requested, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (providers.Length == 0)
        {
            var names = declarations.Select(row => row.Task).Distinct();
            error.WriteLine($"Valid fixed-income tasks: {string.Join(", ", names)}");
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        const string evidenceScope = "Adapter declarations in this build. Account configuration, entitlement, connectivity and observation freshness are unchecked.";
        if (CliArguments.HasFlag(args, JsonFlag))
            output.WriteLine(JsonSerializer.Serialize(new { matrix.GeneratedAt, evidenceScope, providers }, JsonOptions));
        else
        {
            output.WriteLine($"Fixed-income task: {providers[0].Task}");
            output.WriteLine(evidenceScope);
            foreach (var provider in providers)
                output.WriteLine($"  {provider.ProviderId}: {provider.AdapterSupport} — {provider.Detail}");
        }

        return CliResult.Ok();
    }

    /// <summary>
    /// Keeps providers that implement the requested capability for the requested instrument type
    /// and narrows each provider's surfaces to the matching ones.
    /// </summary>
    internal static ProviderCapabilityReport Filter(
        ProviderCapabilityReport report,
        string? instrumentType,
        ProviderCapabilitySurface? capability)
    {
        if (instrumentType is null && capability is null)
            return report;

        var providers = report.Providers
            .Select(provider => provider with
            {
                Surfaces = provider.Surfaces
                    .Where(surface => capability is null || surface.Surface == capability)
                    .Where(surface => instrumentType is null ||
                        surface.InstrumentTypes.Contains(instrumentType, StringComparer.OrdinalIgnoreCase))
                    .ToArray()
            })
            .Where(static provider => provider.Surfaces.Count > 0)
            .ToArray();

        return report with { Providers = providers };
    }

    internal static string Format(
        ProviderCapabilityReport filtered,
        ProviderCapabilityReport full,
        string? instrumentType,
        ProviderCapabilitySurface? capability)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine(DescribeFilter(instrumentType, capability) is { Length: > 0 } scope
            ? $"Provider capabilities for {scope}"
            : "Provider capabilities");
        sb.AppendLine(new string('-', 72));

        if (filtered.Providers.Count == 0)
        {
            sb.AppendLine($"  No catalogued provider implements {DescribeFilter(instrumentType, capability)}.");
            if (instrumentType is not null)
            {
                var alternatives = Filter(full, instrumentType, null).Providers
                    .SelectMany(static provider => provider.Surfaces.Select(surface => $"{provider.ProviderId} ({FormatSurface(surface.Surface)})"))
                    .ToArray();
                sb.AppendLine(alternatives.Length == 0
                    ? $"  No catalogued provider covers {instrumentType} for any capability."
                    : $"  Other {instrumentType} capabilities: {string.Join(", ", alternatives)}");
            }
        }

        foreach (var provider in filtered.Providers)
        {
            sb.AppendLine();
            sb.AppendLine($"  {provider.ProviderId,-12} {provider.DisplayName,-30} {FormatCredentialState(provider.CredentialState)}");
            foreach (var surface in provider.Surfaces)
            {
                var types = surface.InstrumentTypes.Count == 0 ? "(no instrument type)" : string.Join(", ", surface.InstrumentTypes);
                var blocked = surface.MissingCredentials.Count == 0 ? "" : $"  [needs {string.Join(", ", surface.MissingCredentials)}]";
                sb.AppendLine($"      {FormatSurface(surface.Surface) + ":",-19} {types}{blocked}");
            }

            foreach (var credential in provider.Credentials)
            {
                var state = credential.Present ? "set" : credential.Optional ? "not set (optional)" : "not set";
                sb.AppendLine($"      Credential {credential.DisplayName}: {state} — {string.Join(" or ", credential.EnvironmentVariables)}");
            }

            foreach (var prerequisite in provider.UncheckedPrerequisites)
                sb.AppendLine($"      Note: {prerequisite}");

            if (provider.AccessNote is not null)
                sb.AppendLine($"      Access: {provider.AccessNote}");
        }

        var ready = filtered.Providers.Count(static provider => provider.Surfaces.All(static surface => surface.MissingCredentials.Count == 0));
        sb.AppendLine();
        sb.AppendLine($"  {ready} of {filtered.Providers.Count} listed providers have every listed capability's required credentials set.");
        sb.AppendLine($"  {filtered.EvidenceScope}");
        sb.AppendLine("  Next: --validate-credentials and --test-connectivity check the configured providers.");
        sb.AppendLine("  Filters: --instrument-type <type>, --capability <" + string.Join("|", CanonicalCapabilityNames) + ">, --json");
        sb.AppendLine();
        return sb.ToString();
    }

    internal static string FormatSurface(ProviderCapabilitySurface surface) => surface switch
    {
        ProviderCapabilitySurface.Streaming => "Streaming",
        ProviderCapabilitySurface.Historical => "Historical",
        ProviderCapabilitySurface.SymbolSearch => "Symbol search",
        ProviderCapabilitySurface.CorporateActions => "Corporate actions",
        ProviderCapabilitySurface.OptionsChain => "Options chain",
        ProviderCapabilitySurface.Brokerage => "Brokerage",
        _ => surface.ToString()
    };

    private static string FormatCredentialState(ProviderCredentialState state) => state switch
    {
        ProviderCredentialState.NoCredentialsRequired => "[no credentials required]",
        ProviderCredentialState.CredentialsPresent => "[credentials set, not verified]",
        ProviderCredentialState.CredentialsIncomplete => "[credentials incomplete]",
        ProviderCredentialState.CredentialsMissing => "[credentials missing]",
        _ => state.ToString()
    };

    private static string DescribeFilter(string? instrumentType, ProviderCapabilitySurface? capability)
        => (instrumentType, capability) switch
        {
            (null, null) => "",
            (not null, null) => instrumentType,
            (null, not null) => FormatSurface(capability.Value).ToLowerInvariant(),
            _ => $"{FormatSurface(capability!.Value).ToLowerInvariant()} on {instrumentType}"
        };
}
