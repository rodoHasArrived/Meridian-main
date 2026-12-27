using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Platform.Results;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles <c>--feature-capabilities</c>: the workstation's feature switches as this
/// installation's configuration resolves them, which surfaces honour each one, the desktop pages
/// each hides, and the Setup Assistant readiness each feature depends on. It answers "is this
/// feature on, and can it actually work here?" for administrators and scripts without a running host.
/// </summary>
/// <remarks>
/// Read-only: it never writes configuration and never connects to a database or provider. Setup
/// readiness is the offline evaluation, so runtime checks stay unverified, exactly as
/// <c>--setup-readiness</c> reports them.
/// </remarks>
internal sealed class FeatureCapabilitiesCommand : ICliCommand
{
    internal const string Flag = "--feature-capabilities";
    private const string JsonFlag = "--json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ConfigStore _configStore;
    private readonly Func<SetupAssistantService> _assessment;
    private readonly TextWriter? _output;

    public FeatureCapabilitiesCommand(string configPath)
        : this(
            new ConfigStore(configPath),
            () => SetupAssistantService.CreateOfflineAssessment(new ConfigStore(configPath), () => SetupReadinessCommand.ReadBrokerage(configPath)))
    {
    }

    internal FeatureCapabilitiesCommand(ConfigStore configStore, Func<SetupAssistantService> assessment, TextWriter? output = null)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
        _assessment = assessment ?? throw new ArgumentNullException(nameof(assessment));
        _output = output;
    }

    public IReadOnlyList<string> Triggers { get; } = [Flag];

    /// <summary>
    /// True when the arguments ask only for this report (plus <c>--config</c> and <c>--json</c>), so
    /// the bootstrapper can answer it before preparing configuration or logging.
    /// </summary>
    internal static bool IsStandaloneQuery(string[] args)
    {
        string[] options = [Flag, JsonFlag, "--config"];
        return CliArguments.HasFlag(args, Flag) && args.All(arg =>
            !arg.StartsWith('-') || options.Contains(arg, StringComparer.OrdinalIgnoreCase));
    }

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    public async Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        var output = _output ?? Console.Out;
        var report = await BuildReportAsync(ct).ConfigureAwait(false);

        if (CliArguments.HasFlag(args, JsonFlag))
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(report, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await WriteTextAsync(output, report).ConfigureAwait(false);
        }

        return CliResult.Ok();
    }

    internal async Task<FeatureCapabilitiesReport> BuildReportAsync(CancellationToken ct)
    {
        var overrides = FeatureCapabilityResolver.NormalizeOverrides(_configStore.Load().FeatureCapabilities?.Overrides);
        var linkedSetupIds = FeatureCapabilityCatalog.All
            .Select(static descriptor => descriptor.SetupCapabilityId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        IReadOnlyDictionary<string, SetupCapabilityDto> setup = new Dictionary<string, SetupCapabilityDto>(StringComparer.Ordinal);
        string? setupEvaluatedBy = null;
        if (linkedSetupIds.Length > 0)
        {
            var plan = await _assessment().EvaluateSelectionAsync(null, linkedSetupIds, ct).ConfigureAwait(false);
            setup = plan.Capabilities.ToDictionary(static capability => capability.Id, StringComparer.Ordinal);
            setupEvaluatedBy = plan.EvaluatedBy;
        }

        var rows = FeatureCapabilityCatalog.All.Select(descriptor =>
        {
            var resolution = FeatureCapabilityResolver.Resolve(descriptor, overrides);
            SetupCapabilityDto? dependency = null;
            if (descriptor.SetupCapabilityId is { } setupId)
            {
                setup.TryGetValue(setupId, out dependency);
            }

            return new FeatureCapabilityReportRow(
                descriptor.CapabilityKey,
                descriptor.DisplayName,
                descriptor.Workspace,
                resolution.IsEnabled,
                resolution.Source.ToString(),
                descriptor.IsPermanent,
                FeatureCapabilityResolver.DescribeEnforcingSurfaces(descriptor),
                FeatureCapabilityResolver.DescribeEnforcementGap(descriptor),
                descriptor.DesktopPageTags ?? Array.Empty<string>(),
                descriptor.SetupCapabilityId,
                dependency?.Label ?? SetupAssistantPlanner.GetCapabilityLabel(descriptor.SetupCapabilityId),
                dependency?.Status,
                dependency?.StatusDetail);
        }).ToArray();

        var unrecognized = FeatureCapabilityResolver.FindUnrecognizedOverrides(FeatureCapabilityCatalog.All, overrides)
            .Select(static entry => new FeatureCapabilityUnrecognizedOverrideDto(entry.CapabilityKey, entry.ConfiguredValue))
            .ToArray();

        return new FeatureCapabilitiesReport(setupEvaluatedBy, rows, unrecognized);
    }

    private static async Task WriteTextAsync(TextWriter output, FeatureCapabilitiesReport report)
    {
        var lines = new List<string>
        {
            "Meridian feature capabilities (from this machine's configuration, no running host)",
            new string('=', 72)
        };

        foreach (var row in report.Capabilities)
        {
            var state = row.IsPermanent ? "ALWAYS ON" : row.IsEnabled ? "ON" : "OFF";
            lines.Add($"  [{state}] {row.DisplayName} ({row.CapabilityKey})");
            lines.Add($"      Decided by: {row.StateSource}; read by: {(row.EnforcedBy.Count == 0 ? "no surface" : string.Join(", ", row.EnforcedBy))}");
            if (row.DesktopPageTags.Count > 0)
            {
                lines.Add($"      Hides desktop pages when off: {string.Join(", ", row.DesktopPageTags)}");
            }

            if (row.EnforcementGap is { } gap)
            {
                lines.Add($"      Note: {gap}");
            }

            if (row.SetupCapabilityId is { } setupId)
            {
                var status = row.SetupStatus is { } value ? SetupReadinessCommand.Label(value) : "NOT EVALUATED";
                lines.Add($"      Needs setup: {row.SetupCapabilityLabel ?? setupId} ({setupId}) [{status}]");
            }
        }

        if (report.UnrecognizedOverrides.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Configured overrides that match no declared capability (they change nothing):");
            lines.AddRange(report.UnrecognizedOverrides.Select(entry => $"  {entry.CapabilityKey} = {(entry.ConfiguredValue ? "on" : "off")}"));
        }

        lines.Add(string.Empty);
        lines.Add("A switch that is on does not configure its feature; run --setup-readiness for what to configure next.");

        foreach (var line in lines)
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }
    }
}

/// <summary>Machine-readable result of <c>--feature-capabilities</c>.</summary>
/// <param name="SetupEvaluatedBy">Who evaluated the linked setup readiness (<c>offline-cli</c> here).</param>
internal sealed record FeatureCapabilitiesReport(
    string? SetupEvaluatedBy,
    IReadOnlyList<FeatureCapabilityReportRow> Capabilities,
    IReadOnlyList<FeatureCapabilityUnrecognizedOverrideDto> UnrecognizedOverrides);

/// <summary>One feature switch with its resolved state, enforcement and linked setup readiness.</summary>
internal sealed record FeatureCapabilityReportRow(
    string CapabilityKey,
    string DisplayName,
    string? Workspace,
    bool IsEnabled,
    string StateSource,
    bool IsPermanent,
    IReadOnlyList<string> EnforcedBy,
    string? EnforcementGap,
    IReadOnlyList<string> DesktopPageTags,
    string? SetupCapabilityId,
    string? SetupCapabilityLabel,
    SetupCapabilityStatus? SetupStatus,
    string? SetupStatusDetail);
