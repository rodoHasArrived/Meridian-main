using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class PolygonOptionsChainProviderTests
{
    [Theory]
    [InlineData("expiration")]
    [InlineData("underlying")]
    [InlineData("strike")]
    [InlineData("right")]
    [InlineData("style")]
    [InlineData("multiplier")]
    [InlineData("missing-native-ticker")]
    [InlineData("conflicting-top-level-ticker")]
    public async Task GetChainSnapshotAsync_SnapshotContradictsReference_RejectsFinanciallyDifferentContract(string contradiction)
    {
        var snapshot = Snapshot();
        var details = snapshot["details"]!.AsObject();
        switch (contradiction)
        {
            case "expiration":
                details["expiration_date"] = "2027-01-15";
                break;
            case "underlying":
                snapshot["underlying_asset"]!["ticker"] = "OTHER";
                break;
            case "strike":
                details["strike_price"] = 101m;
                break;
            case "right":
                details["contract_type"] = "put";
                break;
            case "style":
                details["exercise_style"] = "european";
                break;
            case "multiplier":
                details["shares_per_contract"] = 150;
                break;
            case "missing-native-ticker":
                details.Remove("ticker");
                break;
            case "conflicting-top-level-ticker":
                snapshot["ticker"] = NativeTicker(101m);
                break;
        }
        using var handler = ChainHandler(Reference(), snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
    }

    [Theory]
    [InlineData("exercise_style", "bermudan")]
    [InlineData("exercise_style", "unknown")]
    [InlineData("exercise_style", null)]
    [InlineData("contract_type", "other")]
    [InlineData("contract_type", null)]
    [InlineData("type", "binary")]
    [InlineData("type", null)]
    [InlineData("underlying_type", "kpi")]
    [InlineData("underlying_type", null)]
    public async Task GetChainSnapshotAsync_UnverifiedContractEconomics_IsExplicitlyUnavailable(string field, string? value)
    {
        var reference = Reference();
        var snapshot = Snapshot();
        reference[field] = value;
        if (snapshot["details"]!.AsObject().ContainsKey(field))
            snapshot["details"]![field] = value;
        using var handler = ChainHandler(reference, snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable);
    }

    [Theory]
    [InlineData(150)]
    [InlineData(50)]
    [InlineData(100000)]
    public async Task GetChainSnapshotAsync_NonstandardMultiplier_CannotBecomeA100ShareOption(int multiplier)
    {
        var reference = Reference();
        var snapshot = Snapshot();
        reference["shares_per_contract"] = multiplier;
        snapshot["details"]!["shares_per_contract"] = multiplier;
        using var handler = ChainHandler(reference, snapshot);
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_100SharesPlusWarrantDeliverable_IsQuarantinedBeforeVanillaAnalytics()
    {
        var reference = Reference();
        reference["additional_underlyings"] = new JsonArray(new JsonObject
        {
            ["type"] = "equity",
            ["underlying"] = "ACMEWS",
            ["amount"] = 10,
        });
        using var handler = ChainHandler(reference, Snapshot());
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.Unavailable,
            "100 shares alone does not establish that the complete deliverable is standard");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_VerifiedEuropeanIndexContract_RetainsItsClassification()
    {
        var reference = Reference();
        reference["underlying_type"] = "index";
        reference["exercise_style"] = "european";
        var snapshot = Snapshot();
        snapshot["details"]!["exercise_style"] = "european";
        using var handler = ChainHandler(reference, snapshot);
        using var http = new HttpClient(handler);

        var chain = await CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);

        chain.Should().NotBeNull();
        chain!.InstrumentType.Should().Be(InstrumentType.IndexOption);
        var contract = chain.Calls.Should().ContainSingle().Which.Contract;
        contract.InstrumentType.Should().Be(InstrumentType.IndexOption);
        contract.Style.Should().Be(OptionStyle.European);
        contract.OccSymbol.Should().Be(NativeTicker());
    }

    [Theory]
    [InlineData("omitted-snapshot")]
    [InlineData("unreferenced-snapshot")]
    public async Task GetChainSnapshotAsync_ReferenceAndObservationCoverageDiffer_DoesNotReturnAPartialChain(string mismatch)
    {
        using var handler = new RecordingHandler((request, _) => request.RequestUri!.AbsolutePath == ReferencePath
            ? Page(mismatch == "omitted-snapshot" ? [Reference(), Reference(101m)] : [Reference()])
            : Page(mismatch == "omitted-snapshot" ? [Snapshot()] : [Snapshot(), Snapshot(101m)]));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetChainSnapshotAsync("ACME", Expiration, ct: TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.IncompleteResponse);
    }

    [Fact]
    public async Task GetStrikesAsync_DuplicateNativeIdentityAcrossPages_IsNotSilentlyDeduplicated()
    {
        var calls = 0;
        using var handler = new RecordingHandler((_, _) => ++calls == 1
            ? Page([Reference()], Continuation(ReferencePath, "second"))
            : Page([Reference()]));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetStrikesAsync("ACME", Expiration, TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
    }

    [Fact]
    public async Task GetStrikesAsync_ReturnedExpirationDiffersFromFilter_RejectsTheListing()
    {
        using var handler = new RecordingHandler((_, _) => Page([Reference(expiration: new DateOnly(2027, 1, 15))]));
        using var http = new HttpClient(handler);

        Func<Task> fetch = () => CreateSut(http).GetStrikesAsync("ACME", Expiration, TestToken);
        var failure = await fetch.Should().ThrowAsync<ProviderSearchException>();

        failure.Which.Failure.Should().Be(ProviderSearchFailure.MalformedPayload);
    }

    [Fact]
    public async Task GetOptionQuoteAsync_NativeContractIdentity_DrivesReferenceAndSnapshotRequests()
    {
        using var handler = SingleHandler(Reference(), Snapshot());
        using var http = new HttpClient(handler);
        var contract = new OptionContractSpec("ACME", 100m, Expiration, OptionRight.Call, OccSymbol: NativeTicker());

        var quote = await CreateSut(http).GetOptionQuoteAsync(contract, TestToken);

        quote.Should().NotBeNull();
        quote!.Symbol.Should().Be(NativeTicker());
        quote.Contract.OccSymbol.Should().Be(NativeTicker());
        handler.Requests.Select(uri => Uri.UnescapeDataString(uri.AbsolutePath)).Should().BeEquivalentTo(
            ReferencePath + "/" + NativeTicker(), SnapshotPath + "/" + NativeTicker());
    }

    [Fact]
    public async Task GetOptionQuoteAsync_LegacyRequestWithoutNativeSymbol_VerifiesExactOCCIdentity()
    {
        using var handler = SingleHandler(Reference(), Snapshot());
        using var http = new HttpClient(handler);
        var contract = new OptionContractSpec("ACME", 100m, Expiration, OptionRight.Call);

        var quote = await CreateSut(http).GetOptionQuoteAsync(contract, TestToken);

        quote.Should().NotBeNull();
        quote!.Symbol.Should().Be(NativeTicker());
        handler.Requests.Should().AllSatisfy(uri =>
            Uri.UnescapeDataString(uri.AbsolutePath).Should().EndWith("/" + NativeTicker()).And.NotContain(" "));
    }

    [Fact]
    public async Task GetOptionQuoteAsync_ReturnedTermsDisagreeWithRequestedContract_DoesNotUseCallerTermsToRelabelIt()
    {
        using var handler = SingleHandler(Reference(), Snapshot());
        using var http = new HttpClient(handler);
        var requested = new OptionContractSpec("ACME", 101m, Expiration, OptionRight.Call, OccSymbol: NativeTicker());

        Func<Task> fetch = () => CreateSut(http).GetOptionQuoteAsync(requested, TestToken);
        await fetch.Should().ThrowAsync<ProviderSearchException>();
    }

    private static RecordingHandler ChainHandler(JsonObject reference, JsonObject snapshot)
        => new((request, _) => request.RequestUri!.AbsolutePath == ReferencePath
            ? Page([reference]) : Page([snapshot]));

    private static RecordingHandler SingleHandler(JsonObject reference, JsonObject snapshot)
        => new((request, _) =>
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            var result = path.StartsWith(ReferencePath + "/", StringComparison.Ordinal) ? reference : snapshot;
            return Json(new JsonObject
            {
                ["status"] = "OK",
                ["request_id"] = "synthetic-single",
                ["results"] = result.DeepClone(),
            }.ToJsonString());
        });
}
