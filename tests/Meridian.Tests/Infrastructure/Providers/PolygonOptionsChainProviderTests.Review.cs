using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Core.Exceptions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Theory]
    [InlineData("OCASPS", "call", "american", InstrumentType.EquityOption)]
    [InlineData("OPEICS", "put", "european", InstrumentType.IndexOption)]
    public async Task GetChainSnapshotAsync_StandardContractWithCFIAndNoUnderlyingType_RetainsVerifiedClassification(
        string cfi, string right, string style, InstrumentType expected)
    {
        var reference = Reference(right: right);
        reference.Remove("underlying_type");
        reference["cfi"] = cfi;
        reference["exercise_style"] = style;
        var snapshot = Snapshot(right: right);
        snapshot["details"]!["exercise_style"] = style;
        using var handler = ChainHandler(reference, snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.InstrumentType.Should().Be(expected);
        var quote = chain.Calls.Concat(chain.Puts).Should().ContainSingle().Which;
        quote.Contract.InstrumentType.Should().Be(expected);
        quote.Contract.Right.Should().Be(right == "put" ? OptionRight.Put : OptionRight.Call);
        quote.Contract.Style.Should().Be(style == "european" ? OptionStyle.European : OptionStyle.American);
    }

    [Theory]
    [InlineData("underlying")]
    [InlineData("right")]
    [InlineData("style")]
    public async Task GetChainSnapshotAsync_CFIContradictsExplicitTerms_RejectsTheContract(string mismatch)
    {
        var right = mismatch == "right" ? "put" : "call";
        var reference = Reference(right: right);
        var snapshot = Snapshot(right: right);
        reference["cfi"] = "OCASPS";
        if (mismatch == "underlying")
            reference["underlying_type"] = "index";
        if (mismatch == "style")
        {
            reference["exercise_style"] = "european";
            snapshot["details"]!["exercise_style"] = "european";
        }
        using var handler = ChainHandler(reference, snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
    }

    [Theory]
    [InlineData("OCASPN")]
    [InlineData("OCAFPS")]
    public async Task GetChainSnapshotAsync_UnsupportedCFI_IsUnavailableRatherThanAssumedEquity(string cfi)
    {
        var reference = Reference();
        reference.Remove("underlying_type");
        reference["cfi"] = cfi;
        using var handler = ChainHandler(reference, Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_ValidCFIButMissingContractTypeDeclaration_DoesNotAssumeStandardEconomics()
    {
        var reference = Reference();
        reference.Remove("type");
        reference.Remove("underlying_type");
        reference["cfi"] = "OCASPS";
        using var handler = ChainHandler(reference, Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable,
            "the provider explicitly leaves standard versus binary unverified when type is absent");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_UnderlyingPricesOneNanosecondApart_SelectsNewestWithoutTickRoundingConflict()
    {
        var earlier = Snapshot(100m);
        var later = Snapshot(105m);
        later["underlying_asset"]!["last_updated"] = UnderlyingNanos + 1;
        later["underlying_asset"]!["price"] = 106m;
        AtNanoseconds(UnderlyingNanos).Should().Be(AtNanoseconds(UnderlyingNanos + 1),
            "the fixture deliberately places both observations in the same 100 ns DateTime tick");
        using var handler = new RecordingHandler((request, _) => request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference(100m), Reference(105m)]) : Page([earlier, later]));
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.UnderlyingPrice.Should().Be(106m);
        chain.Observation!.Underlying!.UnixNanoseconds.Should().Be(UnderlyingNanos + 1);
        chain.Calls.Single(quote => quote.Contract.Strike == 100m).UnderlyingPrice.Should().Be(105m);
        chain.Calls.Single(quote => quote.Contract.Strike == 105m).UnderlyingPrice.Should().Be(106m);
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, false)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task GetExpirationsAsync_PartialHttpResponse_CannotEstablishCompleteDiscovery(HttpStatusCode status, bool contentRange)
    {
        using var handler = new RecordingHandler((_, _) =>
        {
            var response = Page([Reference()]);
            response.StatusCode = status;
            if (contentRange)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 9, 20);
            return response;
        });
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetExpirationsAsync("ACME", TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.IncompleteResponse);
        failure.Which.ToString().Should().NotContain(ApiKey);
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    public async Task GetExpirationsAsync_RedirectResponse_IsTransportFailureWithoutFollowingOrExposingCredentials(HttpStatusCode status)
    {
        using var handler = new RecordingHandler((_, _) =>
        {
            var response = new HttpResponseMessage(status)
            {
                ReasonPhrase = "Synthetic redirect " + ApiKey,
            };
            response.Headers.Location = new Uri("https://untrusted.example/options?apiKey=" + Uri.EscapeDataString(ApiKey));
            return response;
        });
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetExpirationsAsync("ACME", TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.TransportError);
        failure.Which.ToString().Should().NotContain(ApiKey).And.NotContain("untrusted.example");
        handler.Requests.Should().ContainSingle().Which.Host.Should().Be("api.polygon.io");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_DecemberSecondQuoteRetrievedDecemberNinth_PreservesAgeWithoutExtendingDaysToExpiry()
    {
        var olderQuoteNanos = QuoteNanos - 7L * 24 * 60 * 60 * 1_000_000_000;
        var snapshot = Snapshot();
        snapshot["last_quote"]!["last_updated"] = olderQuoteNanos;
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.Timestamp.Should().Be(AtNanoseconds(olderQuoteNanos));
        chain.Observation!.RetrievedAt.Should().Be(RetrievedAt);
        chain.DaysToExpiration.Should().Be(9,
            "a stale source quote must not extend December 18 expiry from the December 9 acquisition date");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetChainSnapshotAsync_PutActivityMissingOrExplicitlyZero_RatiosRetainThatDistinction(bool missing)
    {
        var call = Snapshot();
        call["day"]!["volume"] = 100;
        call["open_interest"] = 100;
        var put = Snapshot(right: "put");
        if (missing)
        {
            put["day"]!.AsObject().Remove("volume");
            put.Remove("open_interest");
        }
        else
        {
            put["day"]!["volume"] = 0;
            put["open_interest"] = 0;
        }
        using var handler = new RecordingHandler((request, _) => request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([Reference(), Reference(right: "put")]) : Page([call, put]));
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        decimal? expectedRatio = missing ? null : 0m;
        chain!.PutCallVolumeRatio.Should().Be(expectedRatio);
        chain.PutCallOpenInterestRatio.Should().Be(expectedRatio);
    }
}
