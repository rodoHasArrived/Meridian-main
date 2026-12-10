using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Fact]
    public async Task GetChainSnapshotAsync_OptionalRootFieldAbsent_UsesFullyValidatedNativeSymbolIdentity()
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract.Remove("root_symbol");
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var verified = chain!.Calls.Single().Contract;
        verified.OccSymbol.Should().Be(Ticker());
        verified.UnderlyingSymbol.Should().Be("ACME");
        verified.Strike.Should().Be(100m);
        verified.Expiration.Should().Be(Expiry);
        verified.Multiplier.Should().Be(100);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_UnrelatedNativeRootWithOtherwiseMatchingUnderlying_IsUnverified()
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract["symbol"] = Ticker(root: "OTHER");
        contract["root_symbol"] = "OTHER";
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>(
            "a native option on another root needs complete governed relationship evidence before it can be bound to ACME");
    }

    [Theory]
    [InlineData("id")]
    [InlineData("symbol")]
    [InlineData("underlying_symbol")]
    [InlineData("underlying_asset_id")]
    [InlineData("expiration_date")]
    [InlineData("type")]
    [InlineData("style")]
    [InlineData("strike_price")]
    [InlineData("multiplier")]
    [InlineData("size")]
    [InlineData("deliverables")]
    public async Task GetChainSnapshotAsync_MissingContractEvidence_NeverInventsTerms(string missing)
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract.Remove(missing);
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("symbol", "OTHER261218C00100000")]
    [InlineData("root_symbol", "OTHER")]
    [InlineData("underlying_symbol", "OTHER")]
    [InlineData("underlying_asset_id", "00000000-0000-0000-0000-000000000001")]
    [InlineData("expiration_date", "2027-01-15")]
    [InlineData("expiration_date", "2026-02-30")]
    [InlineData("type", "put")]
    [InlineData("type", "binary")]
    [InlineData("strike_price", "105")]
    [InlineData("style", "bermudan")]
    public async Task GetChainSnapshotAsync_NativeIdentityOrTermsDisagree_IsExplicitlyUnavailable(string field, string value)
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract[field] = value;
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetStrikesAsync_MetadataAndSymbolAgreeOnWrongExpiration_StillRejectsRequestedScopeMismatch()
    {
        using var timeout = Deadline();
        using var handler = Market(Contract(expiry: new DateOnly(2027, 1, 15)));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetStrikesAsync("ACME", Expiry, timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("100.5")]
    [InlineData("65536")]
    [InlineData("not-a-number")]
    public async Task GetChainSnapshotAsync_InvalidMultiplier_CannotDefaultTruncateOrWrap(string multiplier)
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract["multiplier"] = multiplier;
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_NonstandardRepresentableMultiplier_PreservesPremiumEconomicsAndStyle()
    {
        using var timeout = Deadline();
        var contract = Contract();
        contract["multiplier"] = "10";
        contract["size"] = "10";
        contract["style"] = "european";
        contract["deliverables"]![0]!["amount"] = "10";
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        var chain = await Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.InstrumentType.Should().Be(InstrumentType.EquityOption);
        var quote = chain.Calls.Should().ContainSingle().Which;
        quote.Contract.Multiplier.Should().Be(10);
        quote.Contract.Style.Should().Be(OptionStyle.European);
        quote.NotionalValue.Should().Be(50m, "the 5.00 midpoint is quoted per unit and the native multiplier is ten");
    }

    [Theory]
    [InlineData("adjusted-root")]
    [InlineData("mixed-deliverables")]
    [InlineData("cash")]
    [InlineData("delayed-undetermined")]
    [InlineData("delayed-null")]
    [InlineData("size-differs-from-multiplier")]
    [InlineData("wrong-deliverable-symbol")]
    [InlineData("wrong-deliverable-asset")]
    [InlineData("wrong-allocation")]
    [InlineData("empty-deliverables")]
    public async Task GetChainSnapshotAsync_UnrepresentableDeliverables_RejectsStandardContractProjection(string adjustment)
    {
        using var timeout = Deadline();
        var contract = Contract();
        var deliverable = contract["deliverables"]![0]!.AsObject();
        switch (adjustment)
        {
            case "adjusted-root":
                contract["symbol"] = Ticker(root: "ACME1");
                contract["root_symbol"] = "ACME1";
                break;
            case "mixed-deliverables":
                contract["deliverables"]!.AsArray().Add(new JsonObject { ["type"] = "cash", ["symbol"] = "USD", ["amount"] = "12.50" });
                break;
            case "cash":
                deliverable["type"] = "cash";
                deliverable["symbol"] = "USD";
                deliverable.Remove("asset_id");
                break;
            case "delayed-undetermined":
                deliverable["amount"] = "0";
                deliverable["delayed_settlement"] = true;
                break;
            case "delayed-null":
                deliverable["amount"] = null;
                deliverable["delayed_settlement"] = true;
                break;
            case "size-differs-from-multiplier":
                contract["size"] = "25";
                deliverable["amount"] = "25";
                break;
            case "wrong-deliverable-symbol":
                deliverable["symbol"] = "OTHER";
                break;
            case "wrong-deliverable-asset":
                deliverable["asset_id"] = "00000000-0000-0000-0000-000000000001";
                break;
            case "wrong-allocation":
                deliverable["allocation_percentage"] = "50";
                break;
            case "empty-deliverables":
                contract["deliverables"] = new JsonArray();
                break;
        }
        using var handler = Market(contract);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Theory]
    [InlineData("symbol", "OTHER")]
    [InlineData("id", "00000000-0000-0000-0000-000000000001")]
    [InlineData("class", "crypto")]
    [InlineData("class", "unknown")]
    public async Task GetChainSnapshotAsync_UnderlyingAssetCannotConfirmIdentityOrClass_IsUnavailable(string field, string value)
    {
        using var timeout = Deadline();
        var asset = Asset();
        asset[field] = value;
        using var handler = Market(asset: asset);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_IndexUnderlying_IsNotSilentlyClassifiedAsEquity()
    {
        using var timeout = Deadline();
        var asset = Asset();
        asset["class"] = "us_index";
        asset["exchange"] = "INDEX";
        var contract = Contract();
        contract["style"] = "european";
        using var handler = Market(contract, asset: asset);
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>(
            "the current chain requires a positive underlying price and Alpaca does not supply index spot here");
        handler.Requests.Should().NotContain(uri => uri.AbsolutePath == UnderlyingPath,
            "a stock-trade route cannot establish an index level");
    }

    [Fact]
    public async Task GetOptionQuoteAsync_MetadataReturnsDifferentNativeContract_IsUnavailable()
    {
        using var timeout = Deadline();
        using var handler = Market(Contract(105m));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetOptionQuoteAsync(RequestedContract(), timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_SnapshotNativeSymbolNotInMetadata_IsIncomplete()
    {
        using var timeout = Deadline();
        using var handler = new Handler((request, _) => request.RequestUri!.AbsolutePath == SnapshotPath
            ? Json(Snapshots([(Ticker(105m), Snapshot())])) : DefaultResponse(request));
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which.Outcome
            .Should().Be(OptionsDataOutcome.Incomplete);
    }
}
