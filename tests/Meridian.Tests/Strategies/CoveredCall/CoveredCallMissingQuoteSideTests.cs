using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Ui.Shared.Services.CoveredCall;
using Xunit;

namespace Meridian.Tests.Strategies.CoveredCall;

/// <summary>
/// A thin options market can report one quote side without the other. Such observations stay
/// readable in the chain but must not become executable covered-call candidates with invented prices.
/// </summary>
public sealed class CoveredCallMissingQuoteSideTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Scenario_OneSidedOptionMarket_OnlyCompleteQuotesBecomeCoveredCallCandidates(
        bool missingBid, bool missingAsk)
    {
        var observedAt = new DateTimeOffset(2026, 12, 9, 16, 0, 0, TimeSpan.Zero);
        var expiry = new DateOnly(2027, 1, 15);
        var partialQuote = new OptionQuote(observedAt, "O:XYZ270115C00105000",
            new OptionContractSpec("XYZ", 105m, expiry, OptionRight.Call),
            missingBid ? null : 2m, null, missingAsk ? null : 2.2m, null, 100m);
        var completeQuote = new OptionQuote(observedAt, "O:XYZ270115C00110000",
            new OptionContractSpec("XYZ", 110m, expiry, OptionRight.Call),
            1m, 10, 1.2m, 12, 100m, Delta: 0.2m, OpenInterest: 1000, Volume: 100);
        var snapshot = new OptionChainSnapshot(observedAt, "XYZ", 100m, expiry,
            new[] { 105m, 110m }, new[] { partialQuote, completeQuote }, Array.Empty<OptionQuote>());

        var candidates = CoveredCallChainProviderFactory.ConvertCalls(snapshot, new DateOnly(2026, 12, 9));

        snapshot.TotalContracts.Should().Be(2, "the readable observation remains part of the chain");
        var candidate = candidates.Should().ContainSingle().Subject;
        candidate.Strike.Should().Be(110m);
        candidate.Bid.Should().Be(1m);
        candidate.Ask.Should().Be(1.2m);
        candidate.Multiplier.Should().Be(100);
    }
}
