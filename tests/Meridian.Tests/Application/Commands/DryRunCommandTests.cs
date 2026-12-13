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
    [InlineData("--security-master-ingest", "--provider", "edgar", "--dry-run")]
    [InlineData("--security-master-ingest", "--provider", "nasdaq-trader", "--dry-run")]
    [InlineData("--security-master-ingest", "--provider", "corporate-actions", "--dry-run")]
    public void CanHandle_DefersToCommandsThatImplementTheirOwnDryRun(params string[] args)
    {
        // These commands preview (scan-only WAL repair, runbook dry run, provider ingest preview).
        // The generic handler used to win dispatch and make those previews unreachable.
        DryRunCommand.CommandOwnsDryRun(args).Should().BeTrue();
        CreateCommand().CanHandle(args).Should().BeFalse();
    }

    [Theory]
    [InlineData("--security-master-ingest", "./securities.csv", "--dry-run")]
    [InlineData("--security-master-ingest", "--provider", "polygon", "--dry-run")]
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
    public async Task Dispatcher_TreatsSymbolsAsInputToCorporateActionPreview()
    {
        var symbols = new FlagCommand("--symbols");
        var ingest = new FlagCommand("--security-master-ingest");
        var dispatcher = new CommandDispatcher(symbols, CreateCommand(), ingest);
        await dispatcher.TryDispatchAsync(["--security-master-ingest", "--provider", "corporate-actions", "--symbols", "RISE", "--dry-run"]);
        symbols.Executed.Should().BeFalse();
        ingest.Executed.Should().BeTrue();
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

    private static DryRunCommand CreateCommand()
    {
        var configService = new Meridian.Application.Services.ConfigurationService(Logger);
        return new DryRunCommand(TestConfig, configService, Logger);
    }
}
