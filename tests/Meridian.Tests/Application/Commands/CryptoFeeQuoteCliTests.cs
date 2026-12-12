using Xunit;

namespace Meridian.Tests.Application.Commands;

public sealed class CryptoFeeQuoteCliTests
{
    [Theory]
    [InlineData("1,250.25", "", 0)]
    [InlineData("1,25", "", 2)]
    [InlineData("125", "--multiplier invalid", 2)]
    [InlineData("125", "--currency", 2)]
    [InlineData("125", "--side invalid", 2)]
    public async Task QuoteDistinguishesValidEconomicsFromMalformedArguments(string price, string options, int expected)
    {
        string[] args = ["--fee-quote", "--schedule", "lean.public.crypto", "--instrument", "Crypto",
            "--price", price, "--quantity", "0.25", .. options.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        Assert.Equal(expected, await ExternalEngineCli.RunAsync(args));
    }
}
