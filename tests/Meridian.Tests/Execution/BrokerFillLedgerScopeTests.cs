using FluentAssertions;
using Meridian.Contracts.Tenancy;
using Meridian.Execution.Events;
using Meridian.Execution.Sdk;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// Broker fills record the fund, entity and currency of their account, which the governed ledger needs
/// to post them and to correct one in a closed period. What is recorded must survive every retry.
/// </summary>
public sealed class BrokerFillLedgerScopeTests
{
    private const string Fund = "synthetic-fund";
    private static readonly Guid AccountId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid EntityId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
    private static readonly BrokerFillLedgerScope Scope = new(Fund, EntityId.ToString("D"), "USD");

    [Fact]
    public async Task NewFill_RecordsFundEntityAndCurrencyOnEveryLine()
    {
        await using var host = new BrokerFillLedgerHarness(Declare()) { LedgerScopeSource = Returns(Scope) };

        await host.PostAsync(Fill(OrderSide.Buy, 10m, 100m, 1), Fill(OrderSide.Sell, 4m, 110m, 2, commission: 1m));

        (await host.PendingAsync()).Should().BeEmpty();
        var journal = (await host.LedgerAsync()).Journal;
        journal.Should().HaveCount(3);
        AssertScoped(journal.SelectMany(static entry => entry.Lines), Scope);
    }

    [Fact]
    public async Task FillGivenLotsButNeverPosted_TakesItsScopeOnceAndKeepsItsLots()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());
        var fill = Fill(OrderSide.Buy, 10m, 100m, 1);
        TradeExecutedEvent before;
        await using (var book = host.OpenBook())
            before = await book.ResolveAsync(fill, host.SecurityId);

        host.LedgerScopeSource = Returns(Scope);
        await using (var book = host.OpenBook())
            (await book.ResolveAsync(fill, host.SecurityId)).AccountingEvidence.Should().BeEquivalentTo(before.AccountingEvidence);
        // The scope was retained, so neither a restart nor a moved account changes it.
        host.LedgerScopeSource = Returns(Scope with { EntityId = Guid.NewGuid().ToString("D") });
        await host.PostAsync(fill);

        (await host.PendingAsync()).Should().BeEmpty();
        AssertScoped((await host.LedgerAsync()).Journal.Should().ContainSingle().Which.Lines, Scope);
    }

    [Fact]
    public async Task InactiveSecurity_KeepsTheFillPendingBecauseTheLedgerWouldRefuseIt()
    {
        await using var host = new BrokerFillLedgerHarness(Declare()) { LedgerScopeSource = Returns(Scope) };
        host.RetiredAt[host.SecurityId] = Start.AddDays(1);

        await host.PostAsync(Fill(OrderSide.Buy, 10m, 100m, 1));

        (await host.PendingAsync()).Should().ContainSingle().Which.LastFailure.Should().Contain("not active in the Security Master");
        (await host.LedgerAsync()).Journal.Should().BeEmpty();
    }

    [Fact]
    public async Task LedgerWithoutBooks_PostsWithoutScope()
    {
        await using var host = new BrokerFillLedgerHarness(Declare());

        await host.PostAsync(Fill(OrderSide.Buy, 10m, 100m, 1));

        AssertUnscoped((await host.LedgerAsync()).Journal.Should().ContainSingle().Which);
    }

    [Fact]
    public async Task AccountMovedAfterLotsWereRetained_RetryKeepsTheRetainedScope()
    {
        await using var host = new BrokerFillLedgerHarness(Declare()) { LedgerScopeSource = Returns(Scope) };
        var fill = Fill(OrderSide.Buy, 10m, 100m, 1);
        await using (var book = host.OpenBook())
            await book.ResolveAsync(fill, host.SecurityId);

        host.LedgerScopeSource = Returns(Scope with { EntityId = Guid.NewGuid().ToString("D") });
        await host.PostAsync(fill);

        (await host.PendingAsync()).Should().BeEmpty();
        AssertScoped((await host.LedgerAsync()).Journal.Should().ContainSingle().Which.Lines, Scope);
    }

    [Fact]
    public async Task UnknownScope_KeepsTheFillAndLaterSalesPendingUntilItIsFixed()
    {
        await using var host = new BrokerFillLedgerHarness(Declare())
        {
            LedgerScopeSource = static (_, _) => throw new InvalidDataException("The fund account names no legal entity.")
        };
        await host.PostAsync(Fill(OrderSide.Buy, 10m, 100m, 1), Fill(OrderSide.Sell, 4m, 110m, 2));
        (await host.PendingAsync()).Should().HaveCount(2);
        (await host.LedgerAsync()).Journal.Should().BeEmpty();

        host.LedgerScopeSource = Returns(Scope);
        await host.PostAsync();

        (await host.PendingAsync()).Should().BeEmpty();
        AssertScoped((await host.LedgerAsync()).Journal.SelectMany(static entry => entry.Lines), Scope);
    }

    [Fact]
    public async Task Posting_ActsForTheTenantThatOwnsTheBook()
    {
        string? tenant = null;
        await using var host = new BrokerFillLedgerHarness(Declare())
        {
            OwnerTenant = static _ => Task.FromResult<string?>("synthetic-tenant"),
            LedgerScopeSource = (_, _) =>
            {
                tenant = FundScopeTenantAuthority.CurrentTenantId;
                return Task.FromResult(Scope);
            }
        };

        await host.PostAsync(Fill(OrderSide.Buy, 10m, 100m, 1));

        (await host.PendingAsync()).Should().BeEmpty();
        tenant.Should().Be("synthetic-tenant");
    }

    [Fact]
    public async Task UnknownOwner_KeepsTheFillAndLaterSalesPendingUntilItIsFixed()
    {
        var lookups = 0;
        await using var host = new BrokerFillLedgerHarness(Declare())
        {
            LedgerScopeSource = Returns(Scope),
            // Only the purchase fails, so the sale after it must wait for its lots.
            OwnerTenant = _ => ++lookups == 1
                ? throw new UnauthorizedAccessException("The ledger book has no confirmed owner.")
                : Task.FromResult<string?>("synthetic-tenant")
        };

        await host.PostAsync(Fill(OrderSide.Buy, 10m, 100m, 1), Fill(OrderSide.Sell, 4m, 110m, 2));
        (await host.PendingAsync()).Should().HaveCount(2);
        (await host.LedgerAsync()).Journal.Should().BeEmpty();

        await host.PostAsync();
        (await host.PendingAsync()).Should().BeEmpty();
        (await host.LedgerAsync()).Journal.Should().HaveCount(2);
    }

    private static void AssertScoped(IEnumerable<LedgerEntry> lines, BrokerFillLedgerScope scope)
        => lines.Should().NotBeEmpty().And.OnlyContain(line => line.Dimensions != null
            && line.Dimensions.FundId == scope.FundId && line.Dimensions.EntityId == scope.EntityId
            && line.Currency != null && line.Currency.IsFunctionalCurrency && line.Currency.FunctionalCurrency == scope.Currency);

    private static void AssertUnscoped(JournalEntry entry)
        => entry.Lines.Should().OnlyContain(line => line.Dimensions == null && line.Currency == null);

    private static Func<string, CancellationToken, Task<BrokerFillLedgerScope>> Returns(BrokerFillLedgerScope scope)
        => (_, _) => Task.FromResult(scope);

    private static BrokerFillLotOptions Declare()
        => new() { Accounts = [new BrokerAccountOpeningLots { FinancialAccountId = AccountId.ToString("D"), AsOf = Start.AddDays(-1) }] };

    private static TradeExecutedEvent Fill(OrderSide side, decimal quantity, decimal price, int hours, decimal commission = 0m)
        => new(Guid.NewGuid(), $"order-{hours}", "AAPL", side, quantity, price, commission, 0m, 0m, Start.AddHours(hours), AccountId.ToString("D"))
        {
            AccountingEvidenceVersion = 1
        };
}
