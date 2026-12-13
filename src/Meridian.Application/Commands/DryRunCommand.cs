using Meridian.Core.Config;
using Meridian.Platform.Results;
using Meridian.Application.Services;
using Serilog;

namespace Meridian.Application.Commands;

/// <summary>
/// Handles the --dry-run CLI command and its --check-config alias (--dry-run --offline).
/// Performs comprehensive validation without starting the collector (QW-93).
/// </summary>
/// <remarks>
/// Commands that implement their own --dry-run mode (WAL repair, runbook runs and the Security Master
/// provider ingests that preview) are dispatched to that command instead, so their scan-only or preview
/// path is reachable. A command that writes and has no dry-run mode is refused when combined with
/// --dry-run, rather than silently substituting generic startup validation for the requested preview.
/// </remarks>
internal sealed class DryRunCommand : ICliCommand
{
    private static readonly string[] s_securityMasterPreviewProviders =
        ["nasdaq-trader", "edgar", "corporate-actions", "corporate-action"];

    private readonly AppConfig _cfg;
    private readonly ConfigurationService _configService;
    private readonly ILogger _log;

    public DryRunCommand(AppConfig cfg, ConfigurationService configService, ILogger log)
    {
        _cfg = cfg;
        _configService = configService;
        _log = log;
    }

    public IReadOnlyList<string> Triggers { get; } = ["--dry-run", "--check-config"];

    public bool CanHandle(string[] args)
        => CliArguments.MatchesAnyFlag(args, Triggers) && !CommandOwnsDryRun(args);

    /// <summary>
    /// True when the arguments name a command whose own handler implements --dry-run.
    /// </summary>
    internal static bool CommandOwnsDryRun(string[] args)
    {
        if (CliArguments.HasFlag(args, "--check-config") || !CliArguments.HasFlag(args, "--dry-run"))
            return false;

        if (CliArguments.HasFlag(args, "--wal-repair") || CliArguments.HasFlag(args, "--runbook-run"))
            return true;

        if (!CliArguments.HasFlag(args, "--security-master-ingest"))
            return false;

        var provider = CliArguments.GetValue(args, "--provider");
        return provider is not null
            && s_securityMasterPreviewProviders.Contains(provider, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns why --dry-run cannot be combined with the requested command, or null when it can.
    /// </summary>
    internal static string? UnsupportedDryRunCombination(string[] args)
    {
        if (CliArguments.HasFlag(args, "--security-master-ingest"))
            return "--security-master-ingest has no dry-run mode for file or Polygon ingest; "
                + "only --provider nasdaq-trader, edgar and corporate-actions accept --dry-run.";

        if (CliArguments.HasFlag(args, "--runbook-create"))
            return "--runbook-create has no dry-run mode; use --runbook-run <id> --dry-run to preview a saved runbook.";

        return null;
    }

    public async Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
    {
        if (UnsupportedDryRunCombination(args) is { } refusal)
        {
            Console.Error.WriteLine($"Refused: {refusal}");
            _log.Warning("Dry-run refused for an unsupported command combination: {Reason}", refusal);
            return CliResult.Fail(ErrorCode.ValidationFailed);
        }

        _log.Information("Running in dry-run mode...");
        DryRunService.EnableDryRunMode();

        var offline = CliArguments.HasFlag(args, "--offline") || CliArguments.HasFlag(args, "--check-config");
        var options = new DryRunOptions(
            ValidateConfiguration: true,
            ValidateFileSystem: true,
            ValidateConnectivity: !offline,
            ValidateProviders: true,
            ValidateSymbols: true,
            ValidateResources: true
        );

        var result = await _configService.DryRunValidationAsync(_cfg, options, ct);
        var dryRunService = new DryRunService();
        var report = dryRunService.GenerateReport(result);
        Console.WriteLine(report);

        return CliResult.FromBool(result.OverallSuccess, ErrorCode.ValidationFailed);
    }
}
