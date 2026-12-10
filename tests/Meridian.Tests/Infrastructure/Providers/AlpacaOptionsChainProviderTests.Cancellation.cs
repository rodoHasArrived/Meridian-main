using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    public async Task ContractDiscovery_CancelledWhenEmptyResponseDisposes_CannotReturnSuccessfulEmpty(string operation)
    {
        using var cancellation = Deadline();
        using var handler = new Handler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new TrackingContent(Contracts([])) { OnDispose = cancellation.Cancel }
        });
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), operation, cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().ContainSingle();
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Theory]
    [InlineData("expirations")]
    [InlineData("strikes")]
    [InlineData("chain")]
    [InlineData("quote")]
    public async Task OptionsRead_CancelledBeforeAcquisition_SendsNoRequests(string operation)
    {
        using var cancellation = Deadline();
        cancellation.Cancel();
        using var handler = Market();
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), operation, cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("contracts")]
    [InlineData("snapshots")]
    public async Task OptionsRead_CancelledBetweenPages_DoesNotRequestContinuation(string population)
    {
        using var cancellation = Deadline();
        var path = population == "contracts" ? ContractPath : SnapshotPath;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == path
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new TrackingContent(population == "contracts"
                    ? Contracts([Contract()], "second") : Snapshots([(Ticker(), Snapshot())], "second"))
                {
                    OnDispose = cancellation.Cancel
                }
            }
            : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), population == "contracts" ? "strikes" : "chain", cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Count(uri => uri.AbsolutePath == path).Should().Be(1);
        handler.Contents.Should().OnlyContain(content => content.IsDisposed);
    }

    [Theory]
    [InlineData(ContractPath)]
    [InlineData(AssetPath)]
    [InlineData(SnapshotPath)]
    [InlineData(UnderlyingPath)]
    public async Task GetChainSnapshotAsync_CancelledDuringAcquisition_PropagatesCallerCancellation(string cancelledPath)
    {
        using var cancellation = Deadline();
        using var handler = new Handler((request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath != cancelledPath)
                return DefaultResponse(request);
            ct.CanBeCanceled.Should().BeTrue();
            cancellation.Cancel();
            throw new OperationCanceledException(ct);
        });
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Last().AbsolutePath.Should().Be(cancelledPath);
        handler.Requests.Count(uri => uri.AbsolutePath == cancelledPath).Should().Be(1);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_CancelledDuringOutstandingHttp_WaitsOnlyUntilCallerCancellation()
    {
        using var cancellation = Deadline();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath != ContractPath)
                return DefaultResponse(request);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The cancelled synthetic request cannot return data.");
        });
        using var http = new HttpClient(handler);
        var pending = Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();

            Func<Task> read = () => pending.WaitAsync(TimeSpan.FromSeconds(5));

            await read.Should().ThrowAsync<OperationCanceledException>();
            handler.Requests.Should().ContainSingle();
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    [Fact]
    public async Task GetChainSnapshotAsync_StrikeRange_PreservesNearbyStrikesAfterFullValidation()
    {
        using var timeout = Deadline();
        decimal[] strikes = [90m, 100m, 105m, 110m];
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts(strikes.Select(strike => Contract(strike)))),
            SnapshotPath => Json(Snapshots(strikes.Select(strike => (Ticker(strike), Snapshot())))),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, strikeRange: 1, ct: timeout.Token);

        chain!.Strikes.Should().Equal(90m, 100m, 105m);
        chain.Calls.Select(quote => quote.Contract.Strike).Should().Equal(90m, 100m, 105m);
        chain.Observation!.RequestedStrikeRange.Should().Be(1);
    }

    [Theory]
    [InlineData(0, new[] { 100 })]
    [InlineData(null, new[] { 90, 100, 105 })]
    public async Task GetChainSnapshotAsync_ZeroRangeAndUnspecifiedRange_HaveDifferentDocumentedScopes(int? range, int[] expected)
    {
        using var timeout = Deadline();
        decimal[] strikes = [90m, 100m, 105m];
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts(strikes.Select(strike => Contract(strike)))),
            SnapshotPath => Json(Snapshots(strikes.Select(strike => (Ticker(strike), Snapshot())))),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, strikeRange: range, ct: timeout.Token);

        chain!.Strikes.Should().Equal(expected.Select(strike => (decimal)strike));
        chain.Observation!.RequestedStrikeRange.Should().Be(range);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_InvalidObservationOutsideStrikeRange_StillPreventsCompletenessClaim()
    {
        using var timeout = Deadline();
        var malformed = Snapshot();
        malformed["latestQuote"]!.AsObject().Remove("bp");
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            ContractPath => Json(Contracts([Contract(90m), Contract(), Contract(105m), Contract(300m)])),
            SnapshotPath => Json(Snapshots([(Ticker(90m), Snapshot()), (Ticker(), Snapshot()),
                (Ticker(105m), Snapshot()), (Ticker(300m), malformed)])),
            _ => DefaultResponse(request)
        });
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, strikeRange: 1, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }
}
