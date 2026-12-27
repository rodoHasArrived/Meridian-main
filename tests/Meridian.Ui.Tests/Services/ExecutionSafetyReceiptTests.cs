using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Execution.Sdk;
using Meridian.Ui.Services;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Ui.Tests.Services;

/// <summary>Read-only synthetic receipts. No broker, execution client or command is dispatched.</summary>
public sealed class ExecutionSafetyReceiptTests
{
    private static readonly TradingActionResult Complete = new(
        "action-1", "Completed", "Cancelled the tracked order.", DateTimeOffset.UnixEpoch,
        StillWorking: [], IncidentId: "incident-1", EvidenceRetained: true)
    {
        Requested = 1,
        Cancelled = 1,
        BrokerVerified = true
    };

    [Theory]
    [InlineData(0, "outcome unknown")]
    [InlineData(500, "outcome unknown")]
    [InlineData(401, "denied")]
    [InlineData(403, "denied")]
    [InlineData(429, "rejected")]
    public void NoReceipt_CannotEstablishThatNothingHappened(int code, string expected)
    {
        var cancel = ExecutionSafetyReceipt.FromCancelAll(ApiResponse<TradingActionResult>.Fail("private data", code));
        var halt = ExecutionSafetyReceipt.FromStop(ApiResponse<ExecutionSafetyReceipt.StopResponse>.Fail("private data", code));
        foreach (var receipt in new[] { cancel, halt })
        {
            receipt.Succeeded.Should().BeFalse();
            receipt.Headline.Should().Contain(expected);
            receipt.Details.Should().Contain("before retrying");
            receipt.ToString().Should().NotContain("private data").And.NotContain("did NOT take effect");
        }
    }

    [Fact]
    public void CancelAll_VerificationAndRetentionAreIndependent()
    {
        var receipt = Cancel(Complete with { EvidenceRetained = false, EvidenceError = "private storage diagnostic" });

        receipt.Succeeded.Should().BeTrue("the sweep was verified even though its evidence was lost");
        receipt.Message.Should().Be(Complete.Message);
        receipt.Details.Should().Contain("action-1").And.Contain("incident-1")
            .And.Contain("not fully retained").And.NotContain("private storage diagnostic");

        var paper = Cancel(Complete with { LocalBookOnly = true, BrokerVerified = false });
        paper.Succeeded.Should().BeTrue();
        paper.Details.Should().Contain("Paper execution").And.NotContain("Broker verification required");
    }

    [Fact]
    public void CancelAll_MissingOrContradictoryEvidenceDoesNotConfirmAClearBook()
    {
        TradingActionResult[] cases =
        [
            Complete with { BrokerVerified = null },
            Complete with { BrokerViewUnavailable = true },
            Complete with { BrokerViewError = "private gateway diagnostic" },
            Complete with { LocalBookOnly = true },
            Complete with { StillWorking = null },
            Complete with { Requested = 2 },
            Complete with { Cancelled = null },
            Complete with { ActionId = "" },
            Complete with { Status = "Accepted" },
            Complete with { Status = "Unknown" }
        ];
        foreach (var result in cases)
        {
            var receipt = Cancel(result);
            receipt.Succeeded.Should().BeFalse();
            receipt.Details.Should().Contain("before retrying").And.NotContain("private gateway diagnostic");
        }
    }

    [Fact]
    public void CancelAll_ReportsAllSurvivorsBeyondTheTenNamedInProse()
    {
        var orders = Enumerable.Range(1, 12)
            .Select(index => new KillSwitchSweepFailure($"ord-{index}", "XYZ", "Broker rejected token=secret-value"))
            .ToArray();
        var receipt = Cancel(Complete with
        {
            Status = "Partial",
            Requested = 13,
            StillWorking = orders,
            BrokerVerified = false,
            Message = "Cancelled 1 of 13. Broker returned token=secret-value."
        });

        receipt.Succeeded.Should().BeFalse();
        receipt.Details.Should().Contain("Partial").And.Contain("Cancelled 1 of 13")
            .And.Contain("ord-12 · XYZ · Broker rejected").And.Contain("Orders requiring verification · 12");
        receipt.ToString().Should().NotContain("secret-value");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void UnestablishedSweep_NeverInfersACancelledPopulationOrOneRealSurvivor(int preCount)
    {
        var sweep = KillSwitchSweepResult.Unestablished(preCount);
        var stop = Stop(JsonSerializer.Serialize(new { circuitBreaker = new { isOpen = true }, sweep }, DesktopJsonOptions.Api));
        var cancel = Cancel(Complete with
        {
            Status = sweep.Outcome.ToString(),
            Message = sweep.Describe(),
            Requested = sweep.Requested,
            Cancelled = sweep.Cancelled,
            BrokerVerified = false,
            StillWorking = sweep.StillWorking
        });
        foreach (var receipt in new[] { stop, cancel })
        {
            receipt.Succeeded.Should().BeFalse();
            receipt.Headline.Should().Contain("outcome unknown");
            receipt.ToString().Should().NotContain("0 of").And.NotContain("verification · 1")
                .And.NotContain("Local sweep complete").And.NotContain("Completed");
        }
    }

    [Theory]
    [InlineData("""{"circuitBreaker":{"isOpen":true}}""", "Circuit breaker open. No cancellation receipt.")]
    [InlineData("""{"circuitBreaker":{"isOpen":false}}""", "Circuit breaker closed")]
    [InlineData("""{"circuitBreaker":{}}""", "Circuit breaker state unknown")]
    public void Stop_BreakerStateAloneNeverCertifiesASweep(string body, string expected)
    {
        var receipt = Stop(body);
        receipt.Succeeded.Should().BeFalse();
        receipt.Headline.Should().Contain(expected);
        receipt.Details.Should().Contain("broker book");
    }

    [Theory]
    [InlineData("\"Completed\"", true, false, true)]
    [InlineData("0", true, false, true)]
    [InlineData("null", true, false, false)]
    [InlineData("99", true, false, false)]
    [InlineData("\"Failed\"", true, false, false)]
    [InlineData("\"Completed\"", true, true, false)]
    [InlineData("\"Completed\"", false, false, false)]
    public void Stop_RequiresAnOpenBreakerAndConfirmedCancellation(
        string outcome, bool open, bool uncertified, bool succeeded)
    {
        var receipt = Stop(JsonSerializer.Serialize(new
        {
            circuitBreaker = new { isOpen = open },
            asOf = "2026-10-11T20:30:00-04:00",
            sweep = new
            {
                outcome = JsonSerializer.Deserialize<JsonElement>(outcome),
                requested = 0,
                cancelled = 0,
                stillWorking = Array.Empty<object>(),
                brokerVerified = true,
                brokerListingUncertified = uncertified
            }
        }));

        receipt.Succeeded.Should().Be(succeeded);
        receipt.Details.Should().Contain("2026-10-12 00:30:00 UTC");
        if (uncertified)
            receipt.Details.Should().Contain("uncertified");
    }

    [Fact]
    public void Stop_PartialSweepShowsBreakerAndSummaryOnlyWithoutFullBookReadAuthority()
    {
        var receipt = Stop("""
            {"circuitBreaker":{"isOpen":true},
             "sweep":{"outcome":"Partial","requested":2,"cancelled":1,"incidentId":"incident-2","evidenceRetained":true,
                      "stillWorking":[{"orderId":"ord-2","symbol":"XYZ","reason":"private reason"}]}}
            """);

        receipt.Succeeded.Should().BeFalse();
        receipt.Headline.Should().Contain("Circuit breaker open").And.Contain("Orders require verification");
        receipt.Details.Should().Contain("Cancelled 1 of 2").And.Contain("Broker verification required");
        receipt.ToString().Should().NotContain("ord-2").And.NotContain("XYZ")
            .And.NotContain("private reason").And.NotContain("incident-2");
    }

    [Theory]
    [InlineData("""{"isOpen":true}""", null, null, true, "Circuit breaker open. Paper cancellation complete.")]
    [InlineData("""{"isOpen":true}""", true, null, true, "Circuit breaker open. Paper cancellation complete.")]
    [InlineData("""{"isOpen":true}""", false, true, false, "a restart reopens it from its recovery marker")]
    public void Stop_AnUnsavedHaltIsNeverAFullSuccess(
        string breakerJson, bool? haltPersisted, bool? markerWritten, bool expectedSuccess, string expected)
    {
        var sweepJson = JsonSerializer.Serialize(KillSwitchSweepResult.From(1, 1, []) with { LocalBookOnly = true }, DesktopJsonOptions.Api);
        var body = $$"""{"circuitBreaker":{{breakerJson}},"sweep":{{sweepJson}}"""
            + (haltPersisted is { } persisted ? $$""","haltPersisted":{{(persisted ? "true" : "false")}}""" : "")
            + (markerWritten is { } marker ? $$""","haltPendingTripMarkerWritten":{{(marker ? "true" : "false")}}""" : "")
            + "}";

        var receipt = Stop(body);

        receipt.Succeeded.Should().Be(expectedSuccess);
        receipt.Headline.Should().Contain(expected);
    }

    [Fact]
    public void Stop_AHaltHeldOnlyInMemorySaysARestartWouldResume()
    {
        var sweep = KillSwitchSweepResult.From(1, 1, []) with { LocalBookOnly = true };
        var receipt = Stop(JsonSerializer.Serialize(
            new { circuitBreaker = new { isOpen = true }, sweep, haltPersisted = false, haltPendingTripMarkerWritten = false },
            DesktopJsonOptions.Api));

        receipt.Succeeded.Should().BeFalse();
        receipt.Headline.Should().Contain("in memory only").And.Contain("a restart would resume submissions");
        receipt.Details.Should().Contain("The halt could not be saved");
    }

    private static ExecutionSafetyReceipt Cancel(TradingActionResult result) =>
        ExecutionSafetyReceipt.FromCancelAll(ApiResponse<TradingActionResult>.Ok(result));

    private static ExecutionSafetyReceipt Stop(string body) =>
        ExecutionSafetyReceipt.FromStop(ApiResponse<ExecutionSafetyReceipt.StopResponse>.Ok(
            JsonSerializer.Deserialize<ExecutionSafetyReceipt.StopResponse>(body, DesktopJsonOptions.Api)!));
}
