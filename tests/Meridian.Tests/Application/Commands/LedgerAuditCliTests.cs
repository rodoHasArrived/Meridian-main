using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.Tests.Application.Commands;

/// <summary>Recovery automation depends on these statuses and exit codes staying distinct.</summary>
public sealed class LedgerAuditCliTests
{
    [Theory]
    [InlineData(7, "verified")]
    [InlineData(0, "not-started")]
    public async Task Verify_IntactChain_SucceedsWithoutCallingAnEmptyChainVerified(long chainedEvents, string status)
    {
        var (exit, result) = await VerifyAsync(() => new LedgerEventAuditVerification(chainedEvents, 2, DateTimeOffset.UnixEpoch));

        exit.Should().Be(LedgerAuditCli.Verified);
        result.GetProperty("status").GetString().Should().Be(status);
        result.GetProperty("chainedEvents").GetInt64().Should().Be(chainedEvents);
    }

    [Fact]
    public async Task Verify_BrokenChain_FailsAsDataIntegrityAndNamesTheBreak()
    {
        var failure = new LedgerValidationException("Ledger audit event 4 has been mutated.");
        failure.Data[LedgerEventAuditFailureData.ChainedEventsVerified] = 3L;

        var (exit, result) = await VerifyAsync(() => throw failure);

        exit.Should().Be(LedgerAuditCli.Broken);
        result.GetProperty("status").GetString().Should().Be("broken");
        result.GetProperty("detail").GetString().Should().Contain("event 4");
        result.GetProperty("chainedEvents").GetInt64().Should().Be(3);
    }

    [Fact]
    public async Task Verify_UnsupportedHashingRules_IsNotReportedAsTampering()
    {
        var failure = new LedgerValidationException("unsupported version");
        failure.Data[LedgerEventAuditFailureData.UnsupportedSchemaVersion] = true;

        var (exit, result) = await VerifyAsync(() => throw failure);

        exit.Should().Be(LedgerAuditCli.CouldNotCheck);
        result.GetProperty("status").GetString().Should().Be("could-not-check");
    }

    [Fact]
    public async Task Verify_ConnectionFailure_NeverPrintsTheConnectionString()
    {
        var (exit, result) = await VerifyAsync(() => throw new InvalidOperationException("Host=private;Password=do-not-echo"));

        exit.Should().Be(LedgerAuditCli.CouldNotCheck);
        result.GetRawText().Should().NotContain("do-not-echo").And.NotContain("private");
    }

    [Fact]
    public async Task Run_WithExtraArguments_RefusesInsteadOfIgnoringThem()
    {
        LedgerAuditCli.Handles([LedgerAuditCli.Flag, "--connection", "x"]).Should().BeTrue();
        using var output = new StringWriter();

        (await LedgerAuditCli.RunAsync([LedgerAuditCli.Flag, "--connection", "x"], output)).Should().Be(LedgerAuditCli.UsageError);
    }

    private static async Task<(int Exit, JsonElement Result)> VerifyAsync(Func<LedgerEventAuditVerification> verify)
    {
        using var output = new StringWriter();
        var exit = await LedgerAuditCli.VerifyAsync(() => new StubVerifier(verify), output);
        using var document = JsonDocument.Parse(output.ToString());
        return (exit, document.RootElement.Clone());
    }

    private sealed class StubVerifier(Func<LedgerEventAuditVerification> verify) : ILedgerEventAuditVerifier
    {
        public Task<LedgerEventAuditVerification> VerifyLedgerEventAuditAsync(CancellationToken ct = default)
            => Task.FromResult(verify());
    }
}
