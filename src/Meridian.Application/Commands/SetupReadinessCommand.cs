using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.Setup;
using Meridian.Application.UI;
using Meridian.Contracts.Workstation;
using Meridian.Core.Config;
using Meridian.Execution.Sdk;
using Meridian.Platform.Results;
using Microsoft.Extensions.Configuration;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles <c>--setup-readiness</c>: the Setup Assistant's capability readiness and ordered setup
/// plan for this installation, evaluated from its configuration without starting the host. It is
/// meant for installers, deployment scripts and administrators on headless machines; the browser
/// Settings panel remains the place to see host-verified readiness.
/// </summary>
/// <remarks>
/// The command is read-only. It never writes configuration or personal setup progress, never
/// connects to a database or provider, and never grants trading authority. Runtime checks that
/// only a running host can observe are reported as unverified, so a zero exit code means
/// "nothing selected is blocked by configuration", not "verified ready".
/// </remarks>
internal sealed class SetupReadinessCommand : ICliCommand
{
    internal const string Flag = "--setup-readiness";
    internal const string ProfileOption = "--setup-profile";
    internal const string CapabilitiesOption = "--setup-capabilities";
    internal const string PageOption = "--setup-page";
    private const string JsonFlag = "--json";
    private const string BrokerageSection = "Execution:Brokerage";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Func<SetupAssistantService> _assessment;
    private readonly TextWriter? _output;
    private readonly TextWriter? _error;

    public SetupReadinessCommand(string configPath)
        : this(() => SetupAssistantService.CreateOfflineAssessment(new ConfigStore(configPath), () => ReadBrokerage(configPath)))
    {
    }

    internal SetupReadinessCommand(Func<SetupAssistantService> assessment, TextWriter? output = null, TextWriter? error = null)
    {
        _assessment = assessment ?? throw new ArgumentNullException(nameof(assessment));
        _output = output;
        _error = error;
    }

    public IReadOnlyList<string> Triggers { get; } = [Flag];

    /// <summary>
    /// True when the arguments ask only for the setup readiness assessment (plus <c>--config</c>),
    /// so the bootstrapper can answer it before preparing configuration, logging or self-healing.
    /// </summary>
    internal static bool IsStandaloneQuery(string[] args)
    {
        string[] options = [Flag, ProfileOption, CapabilitiesOption, PageOption, JsonFlag, "--config"];
        return CliArguments.HasFlag(args, Flag) && args.All(arg =>
            !arg.StartsWith('-') || options.Contains(arg, StringComparer.OrdinalIgnoreCase));
    }

    public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

    public async Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        var output = _output ?? Console.Out;
        var error = _error ?? Console.Error;

        var profileId = CliArguments.GetValue(args, ProfileOption);
        if (CliArguments.HasFlag(args, ProfileOption) && (string.IsNullOrWhiteSpace(profileId) || profileId.StartsWith("--", StringComparison.Ordinal)))
        {
            await error.WriteLineAsync($"Error: {ProfileOption} requires a profile id, for example {ProfileOption} strategy-research.").ConfigureAwait(false);
            await WriteKnownProfilesAsync(error).ConfigureAwait(false);
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        IReadOnlyList<string>? capabilityIds = null;
        if (CliArguments.HasFlag(args, CapabilitiesOption))
        {
            var raw = CliArguments.GetValue(args, CapabilitiesOption);
            if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("--", StringComparison.Ordinal))
            {
                await error.WriteLineAsync($"Error: {CapabilitiesOption} requires a comma-separated list, for example {CapabilitiesOption} security-master,portfolio-records.").ConfigureAwait(false);
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }

            capabilityIds = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (CliArguments.HasFlag(args, PageOption))
        {
            var raw = CliArguments.GetValue(args, PageOption);
            if (SetupPageCapabilities.NormalizePage(raw) is not { } page)
            {
                await error.WriteLineAsync($"Error: {PageOption} requires a workstation page path, for example {PageOption} /accounting/close.").ConfigureAwait(false);
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }

            // Exiting 0 here would read as "this page is ready" when nothing was assessed.
            var pageCapabilities = SetupPageCapabilities.Resolve(page);
            if (pageCapabilities.Count == 0)
            {
                await error.WriteLineAsync($"Error: No setup requirement is declared for {page}, so its readiness cannot be assessed.").ConfigureAwait(false);
                await error.WriteLineAsync("Pages with declared requirements: " + string.Join(", ",
                    SetupPageCapabilities.DeclaredRoutes.Where(static route => SetupPageCapabilities.Resolve(route).Count > 0))).ConfigureAwait(false);
                return CliResult.Fail(ErrorCode.ValidationFailed);
            }

            capabilityIds = [.. capabilityIds ?? [], .. pageCapabilities];
        }

        SetupAssistantPlanDto plan;
        try
        {
            plan = await _assessment().EvaluateSelectionAsync(profileId, capabilityIds, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await error.WriteLineAsync($"Error: {ex.Message.Split(" (Parameter", 2)[0]}").ConfigureAwait(false);
            await WriteKnownProfilesAsync(error).ConfigureAwait(false);
            await error.WriteLineAsync("Capabilities: " + string.Join(", ", SetupAssistantPlanner.CapabilityIds)).ConfigureAwait(false);
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        var report = SetupReadinessReport.From(plan);
        if (CliArguments.HasFlag(args, JsonFlag))
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(report, JsonOptions)).ConfigureAwait(false);
        }
        else
        {
            await WriteTextAsync(output, report).ConfigureAwait(false);
        }

        return report.BlockedCapabilityIds.Count == 0
            ? CliResult.Ok()
            : CliResult.Fail(ErrorCode.ConfigurationInvalid);
    }

    /// <summary>
    /// Reads the brokerage posture from the same section the host binds
    /// (<c>Execution:Brokerage</c>) and asks the host's order gate about it. No credentials are read.
    /// </summary>
    internal static SetupBrokerageEvidence? ReadBrokerage(string configPath)
    {
        try
        {
            var builder = new ConfigurationBuilder();
            // Before its file exists a new installation starts with these settings, so the answer must too.
            if (NewInstallationDefaults.IsNewInstallation(configPath))
                builder.AddInMemoryCollection(NewInstallationDefaults.HostSettings);
            var configuration = builder
                .AddJsonFile(Path.GetFullPath(configPath), optional: true, reloadOnChange: false)
                .AddEnvironmentVariables()
                .Build();
            var section = configuration.GetSection(BrokerageSection);
            var brokerage = new BrokerageConfiguration();
            section.Bind(brokerage);
            return SetupBrokerageEvidence.FromConfiguration(brokerage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidDataException or InvalidOperationException or JsonException)
        {
            // An unreadable file cannot establish a brokerage posture; the planner shows it as unverified.
            return null;
        }
    }

    private static async Task WriteKnownProfilesAsync(TextWriter writer)
    {
        await writer.WriteLineAsync("Profiles: " + string.Join(", ", SetupAssistantPlanner.Profiles.Select(profile => profile.Id))).ConfigureAwait(false);
    }

    private static async Task WriteTextAsync(TextWriter output, SetupReadinessReport report)
    {
        var plan = report.Plan;
        var environment = plan.Environment;
        var lines = new List<string>
        {
            plan.EvaluatedBy == SetupAssistantPlanner.OfflineEvaluator
                ? "Meridian setup readiness (offline: evaluated from this machine's configuration, no running host)"
                : $"Meridian setup readiness (evaluated by {plan.EvaluatedBy})",
            new string('=', 72),
            $"  Version:        {environment.ApplicationVersion}",
            $"  Configuration:  {environment.ConfigurationPath} ({(environment.ConfigurationFileExists ? "present" : "missing; built-in defaults")})",
            $"  Data directory: {environment.DataRoot} ({DescribeDataRoot(environment)})",
            $"  Persistence:    {environment.PersistenceMode}",
            $"  Market data:    {environment.MarketDataSource}",
            $"  Existing installation: {(environment.ExistingInstallationDetected ? "yes" : "no")}",
            $"  Goal:           {DescribeGoal(plan)}",
            string.Empty,
            "Selected capabilities:"
        };

        foreach (var capability in plan.Capabilities.Where(item => item.IsSelected))
        {
            lines.Add($"  [{Label(capability.Status)}] {capability.Label} ({capability.Id})");
            lines.Add($"      {capability.StatusDetail}");
            lines.AddRange(capability.Limitations.Select(limitation => $"      - {limitation}"));
        }

        lines.Add(string.Empty);
        if (plan.Plan.Count == 0)
        {
            lines.Add("Setup steps: none for the selected capabilities.");
        }
        else
        {
            lines.Add("Setup steps (in dependency order):");
            foreach (var step in plan.Plan)
            {
                lines.Add($"  {step.Order}. {step.Label} [{Label(step.Status)}]{(step.IsDeferred ? " (deferred)" : string.Empty)}");
                lines.Add($"     {step.Detail}");
                if (step.Remediation is { } remediation)
                {
                    lines.Add($"     Fix: {remediation.Summary}");
                    if (remediation.ConfigurationKeys.Count > 0)
                    {
                        lines.Add($"     Settings: {string.Join(", ", remediation.ConfigurationKeys)}{(remediation.RequiresHostRestart ? " (restart the host after changing)" : string.Empty)}");
                    }

                    if (remediation.DocumentationPath is { } docs)
                        lines.Add($"     Guide: {docs}");
                }

                lines.Add($"     Unblocks: {string.Join(", ", step.UnblocksCapabilityIds)}");
            }
        }

        var others = plan.Capabilities.Where(item => !item.IsSelected).ToArray();
        if (others.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"Capabilities you can add later ({CapabilitiesOption}):");
            lines.AddRange(others.Select(capability => $"  [{Label(capability.Status)}] {capability.Label} ({capability.Id})"));
        }

        if (plan.SelectedProfileId is null)
        {
            lines.Add(string.Empty);
            lines.Add($"Goals ({ProfileOption}):");
            lines.AddRange(plan.Profiles.Select(profile => $"  {profile.Id,-26} {profile.Label}"));
        }

        lines.Add(string.Empty);
        lines.AddRange(plan.Notices.Select(notice => $"Note: {notice}"));
        lines.Add(string.Empty);
        lines.Add($"Result: {report.Outcome}. {report.OutcomeDetail}");

        foreach (var line in lines)
        {
            await output.WriteLineAsync(line).ConfigureAwait(false);
        }
    }

    private static string DescribeGoal(SetupAssistantPlanDto plan)
    {
        var profile = plan.Profiles.FirstOrDefault(item => item.Id.Equals(plan.SelectedProfileId, StringComparison.OrdinalIgnoreCase));
        var goal = profile is null ? "none selected (local workstation only)" : $"{profile.Label} ({profile.Id})";
        return plan.AdditionalCapabilityIds.Count == 0 ? goal : $"{goal} + {string.Join(", ", plan.AdditionalCapabilityIds)}";
    }

    private static string DescribeDataRoot(SetupEnvironmentDto environment)
    {
        if (!environment.DataRootExists)
            return "does not exist";
        return environment.DataRootFreeBytes is { } free
            ? string.Create(CultureInfo.InvariantCulture, $"exists, {free / (1024d * 1024d * 1024d):F1} GB free")
            : "exists, free space unknown";
    }

    internal static string Label(SetupPrerequisiteStatus status) => status switch
    {
        SetupPrerequisiteStatus.Satisfied => "verified",
        SetupPrerequisiteStatus.ConfiguredUnverified => "configured, not verified",
        SetupPrerequisiteStatus.Degraded => "degraded",
        SetupPrerequisiteStatus.NotConfigured => "not configured",
        SetupPrerequisiteStatus.Invalid => "rejected",
        SetupPrerequisiteStatus.Unavailable => "unavailable",
        SetupPrerequisiteStatus.Pending => "still being checked",
        SetupPrerequisiteStatus.Unverified => "unverified",
        SetupPrerequisiteStatus.Restricted => "governed separately",
        _ => status.ToString()
    };

    internal static string Label(SetupCapabilityStatus status) => status switch
    {
        SetupCapabilityStatus.Ready => "READY",
        SetupCapabilityStatus.AvailableUnverified => "CONFIGURED, NOT VERIFIED",
        SetupCapabilityStatus.Degraded => "DEGRADED",
        SetupCapabilityStatus.NotConfigured => "NOT CONFIGURED",
        SetupCapabilityStatus.ConfigurationIncomplete => "SETUP INCOMPLETE",
        SetupCapabilityStatus.ConfigurationInvalid => "CONFIGURATION REJECTED",
        SetupCapabilityStatus.DependencyUnavailable => "DEPENDENCY UNAVAILABLE",
        SetupCapabilityStatus.Unverified => "UNVERIFIED",
        SetupCapabilityStatus.RestrictedByAuthorization => "GOVERNED SEPARATELY",
        _ => status.ToString().ToUpperInvariant()
    };
}

/// <summary>
/// Machine-readable result of <c>--setup-readiness</c>. <see cref="Outcome"/> is one of
/// <c>setup-blocked</c>, <c>not-verified</c> or <c>ready</c>; governed capabilities (live trading)
/// never count toward any of them because setup cannot establish their authority.
/// </summary>
internal sealed record SetupReadinessReport(
    string Outcome,
    string OutcomeDetail,
    IReadOnlyList<string> SelectedCapabilityIds,
    IReadOnlyList<string> BlockedCapabilityIds,
    IReadOnlyList<string> NotVerifiedCapabilityIds,
    IReadOnlyList<string> GovernedCapabilityIds,
    SetupAssistantPlanDto Plan)
{
    public static SetupReadinessReport From(SetupAssistantPlanDto plan)
    {
        var selected = plan.Capabilities.Where(item => item.IsSelected).ToArray();
        var governed = selected.Where(item => item.Status == SetupCapabilityStatus.RestrictedByAuthorization).Select(item => item.Id).ToArray();
        var blocked = selected.Where(item => SetupAssistantPlanner.IsBlocking(item.Status)).Select(item => item.Id).ToArray();
        var notVerified = selected
            .Where(item => item.Status is not SetupCapabilityStatus.Ready and not SetupCapabilityStatus.RestrictedByAuthorization
                && !SetupAssistantPlanner.IsBlocking(item.Status))
            .Select(item => item.Id)
            .ToArray();

        var (outcome, detail) = blocked.Length > 0
            ? ("setup-blocked", $"{blocked.Length} selected capabilit{(blocked.Length == 1 ? "y needs" : "ies need")} configuration before it can work: {string.Join(", ", blocked)}.")
            : notVerified.Length > 0
                ? ("not-verified", $"Nothing selected is blocked by configuration, but {string.Join(", ", notVerified)} {(notVerified.Length == 1 ? "is" : "are")} not verified. Start the host and open Settings to verify.")
                : ("ready", "Every selected capability is verified ready.");
        if (governed.Length > 0)
            detail += $" {string.Join(", ", governed)} stay governed separately; setup never grants trading authority.";

        return new SetupReadinessReport(outcome, detail, selected.Select(item => item.Id).ToArray(), blocked, notVerified, governed, plan);
    }
}
