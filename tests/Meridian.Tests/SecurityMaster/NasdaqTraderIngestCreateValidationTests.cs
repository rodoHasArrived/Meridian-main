using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.NasdaqTrader;
using Meridian.Storage.SecurityMaster;
using Meridian.Tests.SecurityMaster.Workbench;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// The Nasdaq Trader ingest builds its own create requests. Each one must pass the same create
/// validation an operator import would, so a directory run cannot fail row-by-row at write time.
/// </summary>
public sealed class NasdaqTraderIngestCreateValidationTests
{
    private const string OtherListed =
        "ACT Symbol|Security Name|Exchange|CQS Symbol|ETF|Round Lot Size|Test Issue|NASDAQ Symbol\n" +
        "ZRT|Zeta Realty Trust Common Stock|N|ZRT|N|100|N|ZRT\n" +
        "ZRT$D|Zeta Realty Trust 6.375% Series D Cumulative Redeemable Preferred Stock|N|ZRTpD|N|100|N|ZRT-D\n" +
        "ZSH$B|Zeta Shipping Depositary Shares Representing 1/100th Perpetual Preferred Series B|A|ZSHpB|N|100|N|ZSH-B\n" +
        "ZTP|Zeta Capital Trust I|N|ZTP|N|100|N|ZTP\n" +
        "ZADR|Zeta Holdings plc American Depositary Shares|Z|ZADR|N|100|N|ZADR\n" +
        "File Creation Time: 1207202611:01||||||\n";

    [Fact]
    public async Task Every_equity_scope_request_passes_create_validation()
    {
        var store = Substitute.For<ISecurityMasterStore>();
        store.FindIdentityClaimsAsync(
                Arg.Any<SecurityIdentifierKind>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityIdentityClaim>());
        var validator = new SecurityMasterCreateValidator(new CanonicalAmendHarness(store).Service);

        var batch = NasdaqTraderSecurityMasterIngestProvider.BuildBatch(
            [NasdaqSymbolDirectoryParser.Parse(OtherListed, NasdaqSymbolDirectoryFile.OtherListed)],
            NasdaqTraderIngestScope.Equity);

        batch.Requests.Should().HaveCount(5);
        foreach (var request in batch.Requests)
        {
            var issues = await validator.ValidateAsync(request);
            issues.Where(issue => issue.Severity is SecurityValidationSeverityDto.Error or SecurityValidationSeverityDto.Critical)
                .Should().BeEmpty("{0} must be creatable as built", request.Identifiers[0].Value);
        }
    }
}
