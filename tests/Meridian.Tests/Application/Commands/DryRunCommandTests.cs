using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Core.Config;
using Serilog;
using Xunit;

namespace Meridian.Tests.Application.Commands;

/// <summary>
/// Tests for the DryRunCommand CLI handler.
/// </summary>
public sealed class DryRunCommandTests
{
    private static readonly AppConfig TestConfig = new()
    {
        DataRoot = "test-data"
    };

    private static readonly ILogger Logger = new LoggerConfiguration()
        .MinimumLevel.Debug()
        .WriteTo.Console()
        .CreateLogger();

    [Fact]
    public void CanHandle_WithDryRunFlag_ReturnsTrue()
    {
        var cmd = CreateCommand();
        cmd.CanHandle(new[] { "--dry-run" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_CaseInsensitive_ReturnsTrue()
    {
        var cmd = CreateCommand();
        cmd.CanHandle(new[] { "--DRY-RUN" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_WithOtherFlags_ReturnsFalse()
    {
        var cmd = CreateCommand();
        cmd.CanHandle(new[] { "--help" }).Should().BeFalse();
    }

    [Fact]
    public void CanHandle_EmptyArgs_ReturnsFalse()
    {
        var cmd = CreateCommand();
        cmd.CanHandle(Array.Empty<string>()).Should().BeFalse();
    }

    [Fact]
    public void CanHandle_WithDryRunAndOffline_ReturnsTrue()
    {
        var cmd = CreateCommand();
        cmd.CanHandle(new[] { "--dry-run", "--offline" }).Should().BeTrue();
    }

    [Fact]
    public void CanHandle_WithCheckConfigAlias_ReturnsTrue()
    {
        // Help advertises --check-config as --dry-run --offline; it used to be parsed but unhandled.
        CreateCommand().CanHandle(new[] { "--check-config" }).Should().BeTrue();
    }

    [Theory]
    [InlineData("--wal-repair", "--dry-run")]
    [InlineData("--wal-repair", "--workload", "backfill", "--dry-run")]
    [InlineData("--runbook-run", "rb-1", "--dry-run")]
    public void CanHandle_DefersToCommandsThatImplementTheirOwnDryRun(params string[] args)
    {
        // These commands preview (scan-only WAL repair, runbook dry run, provider ingest preview).
        // The generic handler used to win dispatch and make those previews unreachable.
        DryRunCommand.CommandOwnsDryRun(args).Should().BeTrue();
        CreateCommand().DefersToOwner(args).Should().BeTrue();
        CreateCommand().CanHandle(args).Should().BeFalse();
    }

    [Theory]
    // A write branch of the owner itself: RunbookCommands handles --runbook-create before --runbook-run.
    [InlineData("--runbook-create", "nightly", "--runbook-steps", "custom:x", "--runbook-run", "existing", "--dry-run")]
    // Another command registered between this handler and the owner would win dispatch and write.
    [InlineData("--wal-repair", "--package", "--dry-run")]
    [InlineData("--security-master-ingest", "--provider", "edgar", "--import-bars-csv", "bars.csv", "--dry-run")]
    public async Task ExecuteAsync_RefusesDryRunNamingMoreThanOneCommand(params string[] args)
    {
        var cmd = CreateCommand();
        cmd.DefersToOwner(args).Should().BeFalse("deferring could let a writing command win dispatch");
        cmd.CanHandle(args).Should().BeTrue();

        var result = await cmd.ExecuteAsync(args);

        result.Error.Should().Be(Meridian.Platform.Results.ErrorCode.ValidationFailed);
    }

    [Fact]
    public void CanHandle_WithoutCommandTriggers_NeverDefers()
    {
        // Without the registered triggers the handler cannot prove the owner is the only command named.
        var configService = new Meridian.Application.Services.ConfigurationService(Logger);
        var cmd = new DryRunCommand(TestConfig, configService, Logger);

        cmd.CanHandle(new[] { "--wal-repair", "--dry-run" }).Should().BeTrue();
    }

    [Fact]
    public void PolygonPreview_DefersOnlyForAnUnambiguousDryRun()
    {
        string[] args = ["--security-master-ingest", "--provider", "polygon", "--dry-run"];
        var command = CreateCommand();
        command.DefersToOwner(args).Should().BeTrue();
        DryRunCommand.UnsupportedDryRunCombination(args).Should().BeNull();
        command.DefersToOwner([.. args, "--check-config"]).Should().BeFalse();
        command.DefersToOwner([.. args, "--wal-repair"]).Should().BeFalse();
    }

    [Theory]
    [InlineData("--security-master-ingest", "./securities.csv", "--dry-run")]
    // The host command graph composes no Security Master services, so even the providers whose handlers
    // implement --dry-run cannot preview from the CLI. Refuse rather than hand off to a ConfigurationInvalid.
    [InlineData("--security-master-ingest", "--provider", "edgar", "--dry-run")]
    [InlineData("--security-master-ingest", "--provider", "nasdaq-trader", "--dry-run")]
    [InlineData("--security-master-ingest", "--provider", "corporate-actions", "--dry-run")]
    [InlineData("--runbook-create", "nightly", "--runbook-steps", "custom:x", "--dry-run")]
    public async Task ExecuteAsync_RefusesDryRunForCommandsWithoutOne(params string[] args)
    {
        // Deferring would run the real write, and generic validation would pretend to be its preview.
        var cmd = CreateCommand();
        cmd.CanHandle(args).Should().BeTrue();
        DryRunCommand.UnsupportedDryRunCombination(args).Should().NotBeNull();

        var result = await cmd.ExecuteAsync(args);

        result.ExitCode.Should().NotBe(0);
        result.Error.Should().Be(Meridian.Platform.Results.ErrorCode.ValidationFailed);
    }

    [Fact]
    public void UnsupportedDryRunCombination_PlainDryRun_ReturnsNull()
    {
        DryRunCommand.UnsupportedDryRunCombination(new[] { "--dry-run", "--offline" }).Should().BeNull();
    }

    [Fact]
    public async Task Dispatcher_RoutesWalRepairDryRunToWalRepair_EvenWhenDryRunIsRegisteredFirst()
    {
        var walRepair = new FlagCommand("--wal-repair");
        var dispatcher = new CommandDispatcher(CreateCommand(), walRepair);

        var (handled, result) = await dispatcher.TryDispatchAsync(new[] { "--wal-repair", "--dry-run" });

        handled.Should().BeTrue();
        result.ExitCode.Should().Be(0);
        walRepair.Executed.Should().BeTrue();
    }

    [Theory]
    [InlineData("--dry-run", "--runbook-run")]
    [InlineData("--runbook-run", "--dry-run")]
    [InlineData("--check-config", "--wal-repair")]
    [InlineData("--runbook-run", "saved", "--check-config")]
    [InlineData("--runbook-run", "saved", "--dry-run", "--runbook-create", "other")]
    [InlineData("--dry-run", "--wal-repair", "--apply")]
    public async Task Dispatcher_RejectsMixedOperationsBeforeExecution(params string[] args)
    {
        var commands = new[] { new FlagCommand("--wal-repair"), new FlagCommand("--runbook-run"), new FlagCommand("--runbook-create") };
        var dispatcher = new CommandDispatcher(commands[0], commands[1], commands[2], CreateCommand());
        var (handled, result) = await dispatcher.TryDispatchAsync(args);
        handled.Should().BeTrue();
        result.Error.Should().Be(Meridian.Platform.Results.ErrorCode.ValidationFailed);
        commands.Should().OnlyContain(command => !command.Executed);
    }

    [Fact]
    public async Task Dispatcher_RefusesUnavailableIngestWithoutExecutingTheSymbolsCommand()
    {
        var symbols = new FlagCommand("--symbols");
        var ingest = new FlagCommand("--security-master-ingest");
        var dispatcher = new CommandDispatcher(symbols, CreateCommand(), ingest);
        var (handled, result) = await dispatcher.TryDispatchAsync(["--security-master-ingest", "--provider", "corporate-actions", "--symbols", "RISE", "--dry-run"]);
        symbols.Executed.Should().BeFalse();
        ingest.Executed.Should().BeFalse();
        handled.Should().BeTrue();
        result.Error.Should().Be(Meridian.Platform.Results.ErrorCode.ValidationFailed);
    }

    private sealed class FlagCommand(string flag) : ICliCommand
    {
        public bool Executed { get; private set; }

        public IReadOnlyList<string> Triggers => new[] { flag };

        public bool CanHandle(string[] args) => CliArguments.MatchesAnyFlag(args, Triggers);

        public Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
        {
            Executed = true;
            return Task.FromResult(CliResult.Ok());
        }
    }

    // Stand-ins for the registered commands, including the three dry-run owners. The runbook stand-in
    // mirrors RunbookCommands.CanHandle, which needs a value after --runbook-create or --runbook-run.
    private static readonly ICliCommand[] OtherCommands =
    [
        new StubCommand(["--help"]),
        new StubCommand(["--wal-repair"]),
        new StubCommand(["--runbook-list", "--runbook-create", "--runbook-run"], args =>
            CliArguments.HasFlag(args, "--runbook-list")
            || CliArguments.GetValue(args, "--runbook-create") is not null
            || CliArguments.GetValue(args, "--runbook-run") is not null),
        new StubCommand(["--security-master-ingest", "--security-master-normalize-corporate-actions"]),
        new StubCommand(["--package"]),
        new StubCommand(["--import-bars-csv"]),
        new StubCommand(["--statement-import"]),
    ];

    [Fact]
    public async Task RunbookRunWithoutId_IsRefused_InsteadOfFallingThroughToStartup()
    {
        // RunbookCommands does not accept --runbook-run without an id. Deferring would leave no handler,
        // and the host would continue into normal startup despite --dry-run.
        string[] args = ["--dry-run", "--runbook-run"];
        var cmd = CreateCommand();
        cmd.DefersToOwner(args).Should().BeFalse();
        cmd.CanHandle(args).Should().BeTrue();

        var result = await cmd.ExecuteAsync(args);

        result.Error.Should().Be(Meridian.Platform.Results.ErrorCode.ValidationFailed);
    }

    [Theory]
    [InlineData("--check-config", "--wal-repair")]
    [InlineData("--check-config", "--runbook-run", "existing")]
    [InlineData("--check-config", "--dry-run", "--wal-repair")]
    public void CheckConfigAlias_NeverDefersToAnOwner(params string[] args)
    {
        // Owners read only the literal --dry-run flag, so deferring the alias would repair WAL files or
        // execute a runbook instead of validating configuration.
        var cmd = CreateCommand();
        cmd.DefersToOwner(args).Should().BeFalse();
        cmd.CanHandle(args).Should().BeTrue();
        DryRunCommand.RequestsOwnerDryRun(args).Should().BeFalse();
    }

    private static DryRunCommand CreateCommand()
    {
        var configService = new Meridian.Application.Services.ConfigurationService(Logger);
        return new DryRunCommand(TestConfig, configService, Logger, () => OtherCommands);
    }

    private sealed class StubCommand(string[] triggers, Func<string[], bool>? canHandle = null) : ICliCommand
    {
        public IReadOnlyList<string> Triggers => triggers;

        public bool CanHandle(string[] args)
            => canHandle?.Invoke(args) ?? CliArguments.MatchesAnyFlag(args, Triggers);

        public Task<CliResult> ExecuteAsync(string[] args, CancellationToken ct = default)
            => Task.FromResult(CliResult.Ok());
    }
}
