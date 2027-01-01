using Meridian.Platform.Results;
using Serilog;

namespace Meridian.Application.Commands;

/// <summary>
/// Dispatches CLI arguments to the appropriate command handler.
/// Iterates through registered handlers and executes the first match.
/// </summary>
internal sealed class CommandDispatcher
{
    private readonly ICliCommand[] _commands;
    private readonly ILogger _logger;

    public CommandDispatcher(params ICliCommand[] commands)
        : this(commands.AsEnumerable())
    {
    }

    public CommandDispatcher(IEnumerable<ICliCommand> commands, ILogger? logger = null)
    {
        _commands = commands?.ToArray() ?? throw new ArgumentNullException(nameof(commands));
        _logger = logger ?? Serilog.Core.Logger.None;
    }

    /// <summary>
    /// Tries to dispatch the args to a registered command.
    /// Returns a <see cref="CliResult"/> with <c>Handled=true</c> if a command matched.
    /// Returns <c>Handled=false</c> if no command matched (caller should continue normal startup).
    /// </summary>
    public async Task<(bool Handled, CliResult Result)> TryDispatchAsync(string[] args, CancellationToken ct = default)
    {
        // A configuration check must never fall through to a command that writes.
        // Resolve preview ownership before registration order can select a different handler.
        var commands = _commands;
        var checkConfig = CliArguments.HasFlag(args, "--check-config");
        // A mixed command must never reach an earlier write handler before comparison validation.
        if (args.Contains(StatementImportCommands.CompareCash, StringComparer.OrdinalIgnoreCase))
            commands = _commands.OfType<StatementImportCommands>().ToArray();
        else if ((checkConfig || CliArguments.HasFlag(args, "--dry-run")) && _commands.Any(c => c is DryRunCommand))
        {
            var symbolsAreInput = CliArguments.HasFlag(args, "--security-master-ingest")
                || CliArguments.HasFlag(args, "--simulate-execution");
            var operations = _commands.Where(c => c is not DryRunCommand).SelectMany(c => c.Triggers)
                .Where(flag => flag.StartsWith("--", StringComparison.Ordinal) && CliArguments.HasFlag(args, flag))
                .Where(flag => !symbolsAreInput || flag != "--symbols")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var runbookId = CliArguments.GetValue(args, "--runbook-run");
            if (CliArguments.HasFlag(args, "--runbook-run") &&
                (string.IsNullOrWhiteSpace(runbookId) || runbookId.StartsWith("--", StringComparison.Ordinal)))
            {
                Console.Error.WriteLine("Supply a runbook ID after --runbook-run.");
                return (true, CliResult.Fail(ErrorCode.ValidationFailed));
            }

            if (operations.Length > 1 || (checkConfig && operations.Length != 0) || CliArguments.HasFlag(args, "--apply"))
            {
                Console.Error.WriteLine("Use --check-config alone or specify one operation with --dry-run.");
                return (true, CliResult.Fail(ErrorCode.ValidationFailed));
            }

            if (operations.Length == 1 && (DryRunCommand.RequestsOwnerDryRun(args) || operations[0] == "--simulate-execution"))
                commands = _commands.Where(c => c.Triggers.Contains(operations[0], StringComparer.OrdinalIgnoreCase)).ToArray();
            else
                commands = _commands.Where(c => c is DryRunCommand).ToArray();
        }

        foreach (var command in commands)
        {
            if (command.CanHandle(args))
            {
                try
                {
                    var result = await command.ExecuteAsync(args, ct);
                    return (true, result);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    _logger.Warning(
                        ex,
                        "CLI command {CommandType} failed during dispatch.",
                        command.GetType().FullName);
                    throw;
                }
            }
        }

        // An owner may reject malformed arguments. Never let a preview start the normal host.
        if (commands != _commands)
            return (true, CliResult.Fail(ErrorCode.ValidationFailed));

        return (false, CliResult.Ok());
    }
}
