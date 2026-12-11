using System.Net;
using System.Web;
using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Theory]
    [InlineData("chain", 1)]
    [InlineData("chain", 2)]
    [InlineData("quote", 1)]
    [InlineData("quote", 2)]
    public async Task OptionsRead_MissingRequiredSnapshotContinuationMarker_CannotProveExhaustion(string operation, int malformedPage)
    {
        using var timeout = Deadline();
        var page = 0;
        var path = operation == "chain" ? SnapshotPath : SingleSnapshotPath;
        using var handler = new Handler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != path)
                return DefaultResponse(request);
            var body = System.Text.Json.Nodes.JsonNode.Parse(Snapshots([(Ticker(), Snapshot())], "next"))!;
            if (++page == malformedPage)
                body.AsObject().Remove("next_page_token");
            return Json(body.ToJsonString());
        });
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), operation, timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(malformedPage == 1 ? OptionsDataOutcome.Unavailable : OptionsDataOutcome.Incomplete);
        page.Should().Be(malformedPage);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_MultipleContractAndSnapshotPages_RequiresBothExhaustedPopulations()
    {
        using var timeout = Deadline();
        var contractTokens = new List<string?>();
        var snapshotTokens = new List<string?>();
        using var handler = new Handler((request, _) =>
        {
            var uri = request.RequestUri!;
            var token = HttpUtility.ParseQueryString(uri.Query)["page_token"];
            if (uri.AbsolutePath == ContractPath)
            {
                contractTokens.Add(token);
                return token is null ? Json(Contracts([Contract()], "metadata+/=")) : Json(Contracts([Contract(105m)]));
            }
            if (uri.AbsolutePath == SnapshotPath)
            {
                snapshotTokens.Add(token);
                HttpUtility.ParseQueryString(uri.Query)["feed"].Should().Be("opra");
                HttpUtility.ParseQueryString(uri.Query)["expiration_date"].Should().Be("2026-12-18");
                return token is null
                    ? Json(Snapshots([(Ticker(), Snapshot())], "quotes+/="))
                    : Json(Snapshots([(Ticker(105m), Snapshot())]));
            }
            return DefaultResponse(request);
        });
        using var http = new HttpClient(handler);

        var chain = await Create(http, feed: "opra").GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Strikes.Should().Equal(100m, 105m);
        chain.Calls.Should().HaveCount(2);
        chain.Observation!.ReferencePages.Should().Be(2);
        chain.Observation.SnapshotPages.Should().Be(2);
        contractTokens.Should().Equal(null, "metadata+/=");
        snapshotTokens.Should().Equal(null, "quotes+/=");
        handler.Requests.Should().OnlyContain(uri => uri.Scheme == "https" &&
            (uri.Host == "paper-api.alpaca.markets" || uri.Host == "data.alpaca.markets"));
    }

    [Theory]
    [InlineData("contracts")]
    [InlineData("snapshots")]
    public async Task OptionsRead_RepeatedPageToken_IsIncompleteAndBounded(string population)
    {
        using var timeout = Deadline();
        var path = population == "contracts" ? ContractPath : SnapshotPath;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == path
            ? Json(population == "contracts" ? Contracts([Contract()], "again") : Snapshots([(Ticker(), Snapshot())], "again"))
            : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), population == "contracts" ? "strikes" : "chain", timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        handler.Requests.Count(uri => uri.AbsolutePath == path).Should().Be(2);
    }

    [Theory]
    [InlineData("contracts", HttpStatusCode.Unauthorized)]
    [InlineData("contracts", HttpStatusCode.TooManyRequests)]
    [InlineData("snapshots", HttpStatusCode.Forbidden)]
    [InlineData("snapshots", HttpStatusCode.ServiceUnavailable)]
    public async Task OptionsRead_LaterPageFailure_IsIncompleteNotEmpty(string population, HttpStatusCode status)
    {
        using var timeout = Deadline();
        var page = 0;
        var path = population == "contracts" ? ContractPath : SnapshotPath;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath != path
            ? DefaultResponse(request)
            : ++page == 1
                ? Json(population == "contracts" ? Contracts([Contract()], "second") : Snapshots([(Ticker(), Snapshot())], "second"))
                : Json("{\"message\":\"unavailable\"}", status));
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), population == "contracts" ? "strikes" : "chain", timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        page.Should().Be(2);
    }

    [Theory]
    [InlineData("contracts", "{}")]
    [InlineData("contracts", "{\"option_contracts\":null,\"next_page_token\":null}")]
    [InlineData("contracts", "{\"option_contracts\":[],\"next_page_token\":3}")]
    [InlineData("snapshots", "{}")]
    [InlineData("snapshots", "{\"snapshots\":null,\"next_page_token\":null}")]
    [InlineData("snapshots", "{\"snapshots\":[],\"next_page_token\":null}")]
    [InlineData("snapshots", "<html>not-json</html>")]
    public async Task OptionsRead_MalformedLaterPage_CannotCertifyPartialPopulation(string population, string malformed)
    {
        using var timeout = Deadline();
        var page = 0;
        var path = population == "contracts" ? ContractPath : SnapshotPath;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath != path
            ? DefaultResponse(request)
            : ++page == 1
                ? Json(population == "contracts" ? Contracts([Contract()], "second") : Snapshots([(Ticker(), Snapshot())], "second"))
                : Json(malformed));
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), population == "contracts" ? "strikes" : "chain", timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Theory]
    [InlineData("contracts", 20)]
    [InlineData("snapshots", 10)]
    public async Task OptionsRead_UnendingUniqueCursors_HitsBoundWithoutClaimingCompleteness(string population, int limit)
    {
        using var timeout = Deadline();
        var page = 0;
        var path = population == "contracts" ? ContractPath : SnapshotPath;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == path
            ? Json(population == "contracts"
                ? Contracts([Contract()], "cursor-" + ++page)
                : Snapshots([(Ticker(), Snapshot())], "cursor-" + ++page))
            : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => FetchAsync(Create(http), population == "contracts" ? "strikes" : "chain", timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
        page.Should().Be(limit);
    }

    [Theory]
    [InlineData("contracts")]
    [InlineData("snapshots")]
    public async Task OptionsRead_IdenticalDuplicateAcrossPages_IsAdmittedOnlyOnce(string population)
    {
        using var timeout = Deadline();
        var page = 0;
        var path = population == "contracts" ? ContractPath : SnapshotPath;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == path
            ? Json(population == "contracts"
                ? Contracts([Contract()], ++page == 1 ? "second" : null)
                : Snapshots([(Ticker(), Snapshot())], ++page == 1 ? "second" : null))
            : DefaultResponse(request));
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Calls.Should().ContainSingle();
        chain.Strikes.Should().Equal(100m);
        page.Should().Be(2);
    }

    [Theory]
    [InlineData("contract-symbol")]
    [InlineData("contract-id")]
    [InlineData("snapshot")]
    public async Task OptionsRead_ConflictingDuplicate_RejectsInsteadOfOverwriting(string conflict)
    {
        using var timeout = Deadline();
        var page = 0;
        var path = conflict == "snapshot" ? SnapshotPath : ContractPath;
        var changedContract = conflict == "contract-id" ? Contract(105m) : Contract();
        if (conflict == "contract-id")
            changedContract["id"] = Contract()["id"]!.DeepClone();
        else
            changedContract["open_interest"] = "238";
        var changedSnapshot = Snapshot();
        changedSnapshot["latestQuote"]!["bp"] = 4.80m;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath != path
            ? DefaultResponse(request)
            : ++page == 1
                ? Json(conflict == "snapshot" ? Snapshots([(Ticker(), Snapshot())], "second") : Contracts([Contract()], "second"))
                : Json(conflict == "snapshot" ? Snapshots([(Ticker(), changedSnapshot)]) : Contracts([changedContract])));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Theory]
    [InlineData("latestQuote", "ax", "M")]
    [InlineData("latestQuote", "bx", "M")]
    [InlineData("latestQuote", "c", "B")]
    [InlineData("latestTrade", "x", "M")]
    [InlineData("latestTrade", "c", "S")]
    public async Task GetChainSnapshotAsync_DuplicateWithChangedVenueOrCondition_IsConflictingEvidence(string component, string field, string changedValue)
    {
        using var timeout = Deadline();
        var second = Snapshot();
        second[component]![field] = changedValue;
        var page = 0;
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath != SnapshotPath
            ? DefaultResponse(request)
            : ++page == 1
                ? Json(Snapshots([(Ticker(), Snapshot())], "second"))
                : Json(Snapshots([(Ticker(), second)])));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_DuplicateJsonSnapshotKey_IsRejectedBeforeLastValueWins()
    {
        using var timeout = Deadline();
        var row = Snapshot().ToJsonString();
        var body = "{\"snapshots\":{\"" + Ticker() + "\":" + row + ",\"" + Ticker() + "\":" + row + "},\"next_page_token\":null}";
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == SnapshotPath
            ? Json(body) : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetExpirationsAsync_OversizedMetadataPage_IsExplicitlyUnavailable()
    {
        using var timeout = Deadline();
        var oversized = new string(' ', 8 * 1024 * 1024 + 1) + Contracts([]);
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == ContractPath
            ? Json(oversized) : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetExpirationsAsync("ACME", timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
        handler.Requests.Count(uri => uri.AbsolutePath == ContractPath).Should().Be(1);
    }
}
