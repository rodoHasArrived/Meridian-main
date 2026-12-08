using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Ui.Services;
using Xunit;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// How the desktop reads the host's preservation-hold register before local cleanup: unknown is
/// never read as "no holds", and a hold over every symbol stops cleanup outright.
/// </summary>
public sealed class MarketDataPreservationHoldClientTests
{
    [Fact]
    public void ARegisterReadFromTheHost_GivesItsActiveHeldSymbols_AndIgnoresReleasedHolds()
    {
        var read = MarketDataPreservationHoldClient.Classify(Ok(new HostPreservationHoldRegister
        {
            Revision = 3,
            ActiveCount = 1,
            Holds =
            [
                Hold("h-1", "Vendor price challenge", ["gld", "SLV"]),
                Hold("h-0", "Year-end audit", ["SPY"], released: true)
            ]
        }));

        read.State.Should().Be(HostHoldRegisterState.Available);
        read.ActiveHolds.Select(static hold => hold.HoldId).Should().Equal("h-1");
        read.HeldSymbols.Should().BeEquivalentTo("GLD", "SLV");
        read.BlocksAllCleanup.Should().BeNull();
    }

    [Fact]
    public void AnActiveHoldWithNoSymbols_BlocksAllLocalCleanup()
    {
        var read = MarketDataPreservationHoldClient.Classify(Ok(new HostPreservationHoldRegister
        {
            Revision = 1,
            ActiveCount = 1,
            Holds = [Hold("h-all", "Regulator request", [], from: "2024-01-01")]
        }));

        read.BlocksAllCleanup.Should().Be("Host hold 'Regulator request' covers every symbol (every symbol · every event type · from 2024-01-01 onward).");
    }

    [Theory]
    [InlineData(409, HostHoldRegisterState.Unreadable, true)]
    [InlineData(500, HostHoldRegisterState.Unreadable, true)]
    [InlineData(403, HostHoldRegisterState.NotPermitted, true)]
    [InlineData(401, HostHoldRegisterState.NotPermitted, true)]
    [InlineData(503, HostHoldRegisterState.NotOffered, false)]
    [InlineData(404, HostHoldRegisterState.NotOffered, false)]
    [InlineData(0, HostHoldRegisterState.NotOffered, false)]
    public void AFailedRead_IsClassified_SoThatHoldsThatMayExistAreNeverTreatedAsAbsent(int status, HostHoldRegisterState expected, bool blocks)
    {
        var read = MarketDataPreservationHoldClient.Classify(new ApiResponse<HostPreservationHoldRegister>
        {
            Success = false,
            StatusCode = status,
            ErrorMessage = "The hold register failed its content hash."
        });

        read.State.Should().Be(expected);
        read.HeldSymbols.Should().BeEmpty();
        (read.BlocksAllCleanup is not null).Should().Be(blocks);
    }

    [Fact]
    public void TheHostsJson_DeserializesIntoTheDesktopModel()
    {
        const string json = """
            {"revision":2,"activeCount":1,"holds":[{"holdId":"a1","reason":"Audit","symbols":["IWM"],"from":"2024-01-01","to":"2024-03-31",
            "eventTypes":["Trade"],"placedBy":"ops-lead","placedAtUtc":"2026-12-01T09:00:00+00:00","releasedBy":null,"releasedAtUtc":null,"releaseReason":null}]}
            """;

        var register = JsonSerializer.Deserialize<HostPreservationHoldRegister>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var hold = register.Holds.Single();
        hold.IsActive.Should().BeTrue();
        hold.DescribeScope().Should().Be("IWM · Trade · 2024-01-01 to 2024-03-31");
        hold.PlacedBy.Should().Be("ops-lead");
    }

    private static ApiResponse<HostPreservationHoldRegister> Ok(HostPreservationHoldRegister register) =>
        new() { Success = true, StatusCode = 200, Data = register };

    private static HostPreservationHold Hold(string id, string reason, List<string> symbols, bool released = false, string? from = null) => new()
    {
        HoldId = id,
        Reason = reason,
        Symbols = symbols,
        From = from,
        PlacedBy = "ops-lead",
        PlacedAtUtc = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        ReleasedAtUtc = released ? new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero) : null,
        ReleasedBy = released ? "controller" : null,
        ReleaseReason = released ? "Closed" : null
    };
}
