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
/// path is reachable. Dispatch is deferred only when that command's flag is the only command flag in the
/// arguments and that command accepts them: otherwise a command registered between this one and the
/// owner (or a write branch of the owner itself, such as --runbook-create) could win dispatch and write
/// under a requested dry run, or no command would accept the arguments and the host would start.
/// A command that writes and has no dry-run mode is refused when combined with --dry-run, rather than
/// silently substituting generic startup validation for the requested preview.
/// </remarks>
internal sealed class DryRunCommand : ICliCommand
{
    private static readonly string[] s_securityMasterPreviewProviders =
        ["nasdaq-trader", "edgar", "corporate-actions", "corporate-action"];

    private readonly AppConfig _cfg;
    private readonly ConfigurationService _configService;
    private readonly ILogger _log;
    private readonly Func<IEnumerable<ICliCommand>>? _otherCommands;

    /// <param name="otherCommands">
    /// Every other registered command, read lazily at dispatch. Without it this handler cannot prove an
    /// owner is the only command named and accepts the arguments, so it never defers.
    /// </param>
    public DryRunCommand(
        AppConfig cfg,
        ConfigurationService configService,
        ILogger log,
        Func<IEnumerable<ICliCommand>>? otherCommands = null)
    {
        _cfg = cfg;
        _configService = configService;
        _log = log;
        _otherCommands = otherCommands;
    }

    public IReadOnlyList<string> Triggers { get; } = ["--dry-run", "--check-config"];

    public bool CanHandle(string[] args)
        => CliArguments.MatchesAnyFlag(args, Triggers) && !DefersToOwner(args);

    /// <summary>The other commands' flags present in the arguments, case-insensitively and distinct.</summary>
    internal IReadOnlyList<string> CommandFlagsPresent(string[] args)
        => OtherCommands()
            .SelectMany(static command => command.Triggers)
            .Where(trigger => !Triggers.Contains(trigger, StringComparer.OrdinalIgnoreCase)
                && CliArguments.HasFlag(args, trigger))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// True when the arguments name exactly one other command, that command implements --dry-run, and it
    /// accepts the arguments (so a malformed request such as --runbook-run without an id is not dropped).
    /// </summary>
    internal bool DefersToOwner(string[] args)
    {
        if (_otherCommands is null || !RequestsOwnerDryRun(args))
            return false;

        var flags = CommandFlagsPresent(args);
        if (flags.Count != 1)
            return false;

        var owner = OtherCommands().FirstOrDefault(command =>
            command.Triggers.Contains(flags[0], StringComparer.OrdinalIgnoreCase));
        return owner is not null && owner.CanHandle(args);
    }

    /// <summary>
    /// True when a literal --dry-run is combined with an owning command. The --check-config alias never
    /// defers: owners read only the literal --dry-run flag, so deferring the alias would run the real
    /// repair or runbook instead of configuration validation.
    /// </summary>
    internal static bool RequestsOwnerDryRun(string[] args)
        => CliArguments.HasFlag(args, "--dry-run")
            && !CliArguments.HasFlag(args, "--check-config")
            && CommandOwnsDryRun(args);

    private IEnumerable<ICliCommand> OtherCommands()
        => (_otherCommands?.Invoke() ?? []).Where(command => !ReferenceEquals(command, this));

    /// <summary>
    /// True when the arguments name a command whose own handler implements --dry-run.
    /// </summary>
    internal static bool CommandOwnsDryRun(string[] args)
    {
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
        var refusal = UnsupportedDryRunCombination(args);
        if (refusal is null && RequestsOwnerDryRun(args) && CommandFlagsPresent(args) is { Count: > 1 } flags)
        {
            refusal = $"--dry-run applies to one command at a time; found {string.Join(", ", flags)}.";
        }

        if (refusal is null && RequestsOwnerDryRun(args) && _otherCommands is not null && !DefersToOwner(args)
            && CommandFlagsPresent(args).Count == 1)
        {
            refusal = "the command combined with --dry-run is missing a required value; for example "
                + "--runbook-run needs a runbook id.";
        }

        if (refusal is not null)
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
