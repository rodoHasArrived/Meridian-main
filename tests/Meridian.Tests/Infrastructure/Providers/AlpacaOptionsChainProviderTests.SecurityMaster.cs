using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaOptionsChainProviderTests
{
    [Theory]
    [InlineData("strike")]
    [InlineData("multiplier")]
    [InlineData("exerciseStyle")]
    [InlineData("isAdjusted")]
    public async Task GetChainSnapshotAsync_GovernedTermsConflict_CannotBeOverwrittenByNativeMetadata(string term)
    {
        using var timeout = Deadline();
        var terms = MasteredTerms();
        switch (term)
        {
            case "strike":
                terms[term] = 105m;
                break;
            case "multiplier":
                terms[term] = 10m;
                break;
            case "exerciseStyle":
                terms[term] = "European";
                break;
            case "isAdjusted":
                terms[term] = true;
                break;
        }
        var master = Mastered(MasteredSecurity(terms));
        using var handler = Market();
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, securityMaster: master).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        await read.Should().ThrowAsync<OptionsDataUnavailableException>();
    }

    [Fact]
    public async Task GetChainSnapshotAsync_GovernedAndNativeIdentityAgree_PreservesVerifiedTerms()
    {
        using var timeout = Deadline();
        var master = Mastered(MasteredSecurity(MasteredTerms()));
        using var handler = Market();
        using var http = new HttpClient(handler);

        var chain = await Create(http, securityMaster: master).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        chain!.Calls.Single().Contract.Strike.Should().Be(100m);
        chain.Calls.Single().Contract.Multiplier.Should().Be(100);
        await master.Received().GetByIdentifierAsync(SecurityIdentifierKind.ProviderSymbol, Ticker(), "alpaca",
            Arg.Any<CancellationToken>(), null);
        await master.Received().GetByIdentifierAsync(SecurityIdentifierKind.OccOptionSymbol, Ticker(), null,
            Arg.Any<CancellationToken>(), null);
    }

    [Fact]
    public async Task GetChainSnapshotAsync_SecurityMasterFailure_DoesNotLeakPrivateDetails()
    {
        using var timeout = Deadline();
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), null)
            .Returns<Task<SecurityDetailDto?>>(_ => throw new HttpRequestException("https://private.invalid/?secret=" + SecretKey));
        using var handler = Market();
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, securityMaster: master).GetChainSnapshotAsync("ACME", Expiry, ct: timeout.Token);

        var error = (await read.Should().ThrowAsync<OptionsDataUnavailableException>()).Which;
        error.ToString().Should().NotContain(SecretKey).And.NotContain("private.invalid");
    }

    [Fact]
    public async Task GetChainSnapshotAsync_SecurityMasterReadCancelled_PreservesCancellation()
    {
        using var cancellation = Deadline();
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), null)
            .Returns<Task<SecurityDetailDto?>>(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
        using var handler = Market();
        using var http = new HttpClient(handler);

        Func<Task> read = () => Create(http, securityMaster: master).GetChainSnapshotAsync("ACME", Expiry, ct: cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static JsonObject MasteredTerms() => new()
    {
        ["underlyingId"] = UnderlyingId,
        ["expiry"] = "2026-12-18",
        ["putCall"] = "Call",
        ["strike"] = 100m,
        ["multiplier"] = 100m,
        ["exerciseStyle"] = "American",
        ["isAdjusted"] = false
    };

    private static SecurityDetailDto MasteredSecurity(JsonObject terms) => new(
        Guid.Parse("00000000-0000-0000-0000-000000000101"), SecurityAssetClassNames.Option,
        SecurityStatusDto.Active, "Synthetic ACME option", "USD", JsonSerializer.SerializeToElement(new { }),
        JsonSerializer.SerializeToElement(terms), [], [], 1, DateTimeOffset.MinValue, null);

    private static ISecurityMasterQueryService Mastered(SecurityDetailDto security)
    {
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetByIdentifierAsync(Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), null).Returns(security);
        var underlying = new SecurityDetailDto(Guid.Parse(UnderlyingId), SecurityAssetClassNames.Equity,
            SecurityStatusDto.Active, "Synthetic ACME equity", "USD", JsonSerializer.SerializeToElement(new { }),
            JsonSerializer.SerializeToElement(new { }),
            [new(SecurityIdentifierKind.Ticker, "ACME", true, DateTimeOffset.MinValue)], [], 1, DateTimeOffset.MinValue, null);
        master.GetByIdAsync(Guid.Parse(UnderlyingId), Arg.Any<CancellationToken>()).Returns(underlying);
        return master;
    }
}
