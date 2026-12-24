using FluentAssertions;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Storage.Operations;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>A strategy intent's sizing explanation is retained with its claim and read back unchanged.</summary>
public sealed class OrderIntentJournalSizingTests
{
    private static readonly Guid Account = Guid.Parse("6d9f2a44-31f0-4d1e-9b0e-6a1f3c2b7e10");

    [Fact]
    public async Task StrategyIntentClaim_RetainsItsSizingExplanation_AndOtherClaimsHaveNone()
    {
        var root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "intent-sizing", Guid.NewGuid().ToString("N"));
        try
        {
            var journal = new OrderIntentJournal(new FileOperationalCaseHistoryStore(root));
            var sizing = new OrderSizingExplanation(OrderSizingRules.FixedNotional, 49.41m, OrderSizingRounding.Floor, 49m)
            {
                SizingValue = 5_000m,
                Price = 101.2m,
                PriceSource = "designer-window-last"
            };
            var authority = new StrategyOrderAuthority("designer", "run-1", new string('b', 64), "approval-1", "session-1");
            var sized = Intent(authority, sizing);
            var unsized = Intent(authority, sizing: null);
            var ticket = Intent(authority: null, sizing);

            foreach (var intent in new[] { sized, unsized, ticket })
                (await journal.TryClaimAsync(OrderIntentJournal.CaseId(intent), new string('c', 64), intent,
                    intent.IntentId.ToString("N"), default)).Should().BeTrue();

            OrderIntentJournal.ReadSizingExplanation(await journal.ReadAsync(OrderIntentJournal.CaseId(sized), default))
                .Should().BeEquivalentTo(sizing);
            OrderIntentJournal.ReadSizingExplanation(await journal.ReadAsync(OrderIntentJournal.CaseId(unsized), default))
                .Should().BeNull();
            OrderIntentJournal.ReadSizingExplanation(await journal.ReadAsync(OrderIntentJournal.CaseId(ticket), default))
                .Should().BeNull("only a strategy intent's sizing is retained as strategy evidence");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static OrderIntent Intent(StrategyOrderAuthority? authority, OrderSizingExplanation? sizing) => new(
        Guid.NewGuid(), "tenant", "company", Account, "actor",
        new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 49m,
            FundAccountId = Account,
            SizingExplanation = sizing
        },
        authority);
}
