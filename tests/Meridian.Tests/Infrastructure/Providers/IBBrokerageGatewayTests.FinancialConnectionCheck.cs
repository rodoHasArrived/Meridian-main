using Meridian.Tools.FinancialConnectionCheck;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class IBBrokerageGatewayTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("U123456")]
    [InlineData("DU789")]
    [InlineData("DU123456,U123456")]
    [InlineData("DU123456,DU789")]
    public async Task ReadCheck_RequiresOneVerifiedManagedAccountBeforeRequestingReports(string? managed)
    {
        var reads = 0;
        var client = new FakeIbBrokerageClient
        {
            ManagedAccounts = managed,
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) => { ++reads; c.RaiseAccountSummaryCompleted(id); },
            OnRequestPositions = c => { ++reads; c.RaisePositionsCompleted(); }
        };
        await using var gateway = CreateSut(client);
        await gateway.ConnectAsync();

        await Assert.ThrowsAsync<InvalidDataException>(() => ConnectionCheck.ReadTwsAsync(PaperCheck(), gateway, default));
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadCheck_DiscardsEvidenceIfTheManagedSessionChangedDuringTheRead(bool replaceSession)
    {
        var client = new FakeIbBrokerageClient
        {
            OnRequestNextValidId = c => c.RaiseNextValidId(9001),
            OnRequestAccountSummary = (c, id) =>
            {
                c.RaiseAccountSummary(new(id, "DU123456", "NetLiquidation", "12", "USD", DateTimeOffset.UtcNow));
                c.RaiseAccountSummary(new(id, "DU123456", "TotalCashValue", "0", "USD", DateTimeOffset.UtcNow));
                c.RaiseAccountSummaryCompleted(id);
            },
            OnRequestPositions = c =>
            {
                if (replaceSession)
                {
                    c.RaiseManagedAccounts("DU789");
                    c.RaiseManagedAccounts("DU123456");
                }
                c.RaisePositionsCompleted();
            }
        };
        await using var gateway = CreateSut(client);
        await gateway.ConnectAsync();

        var read = ConnectionCheck.ReadTwsAsync(PaperCheck(), gateway, default);
        if (replaceSession)
            await Assert.ThrowsAsync<InvalidDataException>(() => read);
        else
            Assert.Equal("cash-equity-position-list", await read);
    }

    private static VerificationTarget PaperCheck() => new("ibkr:paper", name => name switch
    {
        "MERIDIAN_VERIFY_IBKR_ACCOUNT_ID" => "DU123456",
        "MERIDIAN_VERIFY_IBKR_PORT" => "7497",
        "MERIDIAN_VERIFY_IBKR_CLIENT_ID" => "1",
        "MERIDIAN_VERIFY_IBKR_READ_ONLY" => "1",
        _ => null
    });
}
