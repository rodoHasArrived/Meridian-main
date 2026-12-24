using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Tests.SecurityMaster;

/// <summary>Whose terms and corporate actions a replay uses when a ticker's record names more than one security.</summary>
public sealed partial class SecurityTermsAppliedThenPostgresTests
{
    [SecurityMasterDatabaseFact]
    public async Task ImportedBond_IsNeverReplayedAsTheSharesOfARetiredHolder()
    {
        var symbol = "OR" + _tag;
        var retired = await CreateAsync("Equity", symbol, new { shareClass = "Common" });
        await _writer.DeactivateAsync(new(retired, 1, new DateTimeOffset(2015, 1, 1, 0, 0, 0, TimeSpan.Zero), "test", "steward", null, "delisted"));
        var bond = await CreateWithSecondaryTickerAsync("Bond", symbol, DateTimeOffset.UtcNow);

        (await _query.FindTickerOwnersAsync(symbol, AppliedOn.StartOf(BeforeLoad).Instant, AppliedOn.StartOf(BeforeLoad).Instant)).Should().BeEmpty();
        await FluentActions.Awaiting(() => RunAsync(symbol, BeforeLoad, 98m)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*2 securities*{bond}*Bond*not assumed to be shares*");
        Input(await RunAsync(symbol, AfterLoad, 98m)).SecurityId.Should().Be(bond);
    }

    // One security only may carry a value as its primary identifier, so a second one holds the ticker as a secondary.
    private async Task<Guid> CreateWithSecondaryTickerAsync(string assetClass, string ticker, DateTimeOffset from)
    {
        var id = Guid.NewGuid();
        object terms = assetClass == "Bond" ? BondTerms("2040-06-15", 5m) : new { shareClass = "Common" };
        await _writer.CreateAsync(new(id, assetClass, Common(ticker, null), JsonSerializer.SerializeToElement(terms),
            [new(SecurityIdentifierKind.InternalCode, id.ToString("N"), true, from), new(SecurityIdentifierKind.Ticker, ticker, false, from)],
            from, "test", "steward", null, null));
        return id;
    }
}
