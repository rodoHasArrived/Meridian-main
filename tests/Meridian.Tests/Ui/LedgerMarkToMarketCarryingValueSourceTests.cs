using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class LedgerMarkToMarketCarryingValueSourceTests
{
    private static readonly Guid BookId = Guid.NewGuid();
    private static readonly Guid SecurityId = Guid.NewGuid();
    private static readonly DateTimeOffset AsOf = DateTimeOffset.Parse("2026-07-15T22:00:00Z");

    [Fact]
    public async Task GetCarryingValuesAsync_UsesNativeBalanceReadAndPreservesMissingVersusZero()
    {
        var store = Substitute.For<ILedgerJournalStore, ILedgerBalanceSnapshotSource>();
        var snapshots = (ILedgerBalanceSnapshotSource)store;
        using var cancellation = new CancellationTokenSource();
        snapshots.ReadTrialBalanceAsOfAsync(BookId, AsOf, null,
                Arg.Is<LedgerLineDimensionSet>(dimensions => dimensions.EntityId == "entity-a"), cancellation.Token)
            .Returns(new Dictionary<LedgerAccount, decimal>
            {
                [LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "broker-a")] = 0m
            });
        MarkToMarketPosition[] positions =
        [
            new("AAPL", 1m, 100m, "broker-a", SecurityId: SecurityId),
            new("MSFT", 1m, 200m, "broker-a", SecurityId: Guid.NewGuid())
        ];
        var request = new MarkToMarketCarryingValueRequest("fund-a", "2026-07", BookId,
            AsOf.ToOffset(TimeSpan.FromHours(-7)), "USD", positions, " entity-a ");

        var result = await new LedgerMarkToMarketCarryingValueSource(store)
            .GetCarryingValuesAsync(request, cancellation.Token);

        result[MarkToMarketCarryingValueKey.FromPosition(positions[0])].Amount.Should().Be(0m);
        result[MarkToMarketCarryingValueKey.FromPosition(positions[1])].Amount.Should().BeNull();
        result.Values.Should().OnlyContain(value => value.CapturedAtUtc == AsOf &&
            value.Source == "durable-ledger-trial-balance" &&
            value.EvidenceReference!.Contains("entityId=entity-a", StringComparison.Ordinal));
        await snapshots.Received(1).ReadTrialBalanceAsOfAsync(BookId, AsOf, null,
            Arg.Is<LedgerLineDimensionSet>(dimensions => dimensions.EntityId == "entity-a"), cancellation.Token);
        await store.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetCarryingValuesAsync_NativeIntegrityFailureDoesNotFallBackToJournalHydration()
    {
        var store = Substitute.For<ILedgerJournalStore, ILedgerBalanceSnapshotSource>();
        ((ILedgerBalanceSnapshotSource)store).ReadTrialBalanceAsOfAsync(BookId, AsOf, null,
                Arg.Any<LedgerLineDimensionSet?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyDictionary<LedgerAccount, decimal>>(
                new LedgerValidationException("Checkpoint integrity failure")));
        var request = new MarkToMarketCarryingValueRequest("fund-a", "2026-07", BookId, AsOf, "USD",
            [new("AAPL", 1m, 100m, "broker-a", SecurityId: SecurityId)]);

        var read = () => new LedgerMarkToMarketCarryingValueSource(store).GetCarryingValuesAsync(request);

        await read.Should().ThrowAsync<LedgerValidationException>().WithMessage("*integrity failure*");
        await store.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("entity-a", 100, 10)]
    [InlineData("entity-b", 200, -90)]
    public async Task PrepareAsync_SharedBookAccount_UsesOnlyRequestedEntityAndRetainsItsScope(
        string entityId, decimal expectedCarrying, decimal expectedAdjustment)
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { Record("entity-a", 100m), Record("entity-b", 200m), Record(null, 300m) });
        var quotes = Substitute.For<IMarkPriceSource>();
        quotes.GetMarkPriceAsync("AAPL", DateOnly.FromDateTime(AsOf.UtcDateTime), Arg.Any<CancellationToken>())
            .Returns(new MarkPriceQuote(110m, "official-close", "price://aapl/2026-07-15",
                PriceAsOf: DateOnly.FromDateTime(AsOf.UtcDateTime)));
        var service = new DailyMarkToMarketService(quotes, new LedgerMarkToMarketCarryingValueSource(store));
        var policy = new DailyPortfolioPricingPolicy("fund-a", "policy-a", "Daily close", "market-close",
            "controller", AsOf.AddDays(-1));

        var result = await service.PrepareAsync(new DailyMarkToMarketRequest(policy, "2026-07", AsOf, "USD",
            [new MarkToMarketPosition("AAPL", 1m, 100m, "broker-a", SecurityId: SecurityId)],
            "preparer", "Daily close", LedgerBookId: BookId, EntityId: entityId));

        var line = result.Projection!.Lines.Should().ContainSingle().Subject;
        line.PriorCarryingValue.Should().Be(expectedCarrying);
        line.MarkAdjustment.Should().Be(expectedAdjustment);
        line.CarryingValueEvidenceReference.Should().Contain($"entityId={entityId}");
        var draft = result.Approvals.Should().ContainSingle().Subject.Draft;
        draft.Lines.Should().OnlyContain(item => item.dimensions!.EntityId == entityId);
        draft.Metadata.Tags!["valuation.entityId"].Should().Be(entityId);
        var evidence = JsonSerializer.Deserialize<ValuationMarkEvidence[]>(draft.Metadata.Tags[ValuationMarkEvidenceGuard.EvidenceTag]);
        evidence.Should().ContainSingle().Which.EntityId.Should().Be(entityId);
        ValuationMarkEvidenceGuard.EnsureValid(draft);
        ValuationMarkEvidenceGuard.Validate(draft.Metadata.Tags[ValuationMarkEvidenceGuard.EvidenceTag], "fund-a",
            DateOnly.FromDateTime(AsOf.UtcDateTime), SecurityId, "broker-a", "AAPL",
            draft.Metadata.Tags[ValuationMarkEvidenceGuard.DigestTag], "another-entity").Should().NotBeNull();
        // A dimension prefilter can be case-sensitive in SQL, so no read may use one.
        await store.Received().QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.LedgerBookId == BookId &&
            query.OccurredTo == AsOf && query.LineDimensions == null), Arg.Any<CancellationToken>());
        await store.DidNotReceive().QueryAsync(Arg.Is<LedgerJournalEntryQuery>(query => query.LineDimensions != null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetCarryingValuesAsync_AfterARename_CarriesTheOldTickersLegacyBalance()
    {
        // Bought as ABC on a ticker-keyed account before SecurityId keying; renamed ABC -> XYZ since.
        var renamedAt = AsOf.AddDays(-5);
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { LegacyBuy("ABC", 1_000m, AsOf.AddDays(-10)) });
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveCanonicalSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<ResolveCanonicalSecurityRequest>();
                var asOf = request.AsOfUtc!.Value;
                Guid[] owner = (request.IdentifierValue, asOf < renamedAt) switch
                {
                    ("ABC", true) or ("XYZ", false) => [SecurityId],
                    _ => []
                };
                return CanonicalSecurityResolution.FromCandidates(request, asOf, owner);
            });
        var position = new MarkToMarketPosition("XYZ", 10m, 100m, "broker-a", SecurityId: SecurityId);
        var request = new MarkToMarketCarryingValueRequest("fund-a", "2026-07", BookId, AsOf, "USD", [position]);
        var key = MarkToMarketCarryingValueKey.FromPosition(position);

        var withResolver = await new LedgerMarkToMarketCarryingValueSource(store, resolver).GetCarryingValuesAsync(request);
        var withoutResolver = await new LedgerMarkToMarketCarryingValueSource(store).GetCarryingValuesAsync(request);

        withResolver[key].Amount.Should().Be(1_000m, "ABC named this security when the balance was posted");
        withoutResolver[key].Amount.Should().BeNull("only the current ticker's legacy account is consulted without a resolver");
    }

    [Fact]
    public async Task GetCarryingValuesAsync_DoesNotMergeALegacyTickerThatNamedAnotherSecurity()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { LegacyBuy("XYZ", 700m, AsOf.AddDays(-30)) });
        var otherSecurity = Guid.NewGuid();
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveCanonicalSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<ResolveCanonicalSecurityRequest>();
                // XYZ belonged to another security when the legacy balance was posted.
                return CanonicalSecurityResolution.FromCandidates(request, request.AsOfUtc!.Value,
                    request.AsOfUtc < AsOf.AddDays(-20) ? [otherSecurity] : [SecurityId]);
            });
        var position = new MarkToMarketPosition("XYZ", 10m, 100m, "broker-a", SecurityId: SecurityId);
        var request = new MarkToMarketCarryingValueRequest("fund-a", "2026-07", BookId, AsOf, "USD", [position]);

        var result = await new LedgerMarkToMarketCarryingValueSource(store, resolver).GetCarryingValuesAsync(request);

        result[MarkToMarketCarryingValueKey.FromPosition(position)].Amount.Should().BeNull();
    }

    [Fact]
    public async Task GetCarryingValuesAsync_AmbiguousLegacyAccountThatMayHoldThisSecurity_FailsClosed()
    {
        // ABC named this security, then was reused by another one, while the legacy account was posted:
        // its balance cannot be split, so the carrying value must not silently omit it.
        var reusedAt = AsOf.AddDays(-15);
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(new[] { LegacyBuy("ABC", 1_000m, AsOf.AddDays(-30)), LegacyBuy("ABC", 400m, AsOf.AddDays(-5)) });
        var otherSecurity = Guid.NewGuid();
        var resolver = Substitute.For<ISecurityResolver>();
        resolver.ResolveCanonicalAsync(Arg.Any<ResolveCanonicalSecurityRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<ResolveCanonicalSecurityRequest>();
                return CanonicalSecurityResolution.FromCandidates(request, request.AsOfUtc!.Value,
                    request.AsOfUtc < reusedAt ? [SecurityId] : [otherSecurity]);
            });
        var position = new MarkToMarketPosition("XYZ", 10m, 100m, "broker-a", SecurityId: SecurityId);
        var request = new MarkToMarketCarryingValueRequest("fund-a", "2026-07", BookId, AsOf, "USD", [position]);

        var read = () => new LedgerMarkToMarketCarryingValueSource(store, resolver).GetCarryingValuesAsync(request);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reclass*");
    }

    private static LedgerJournalEntryRecord LegacyBuy(string ticker, decimal amount, DateTimeOffset occurredAt)
    {
        var id = Guid.NewGuid();
        var entry = new JournalEntry(id, occurredAt, "Retained acquisition",
        [
            new LedgerEntry(Guid.NewGuid(), id, occurredAt, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved(ticker), "broker-a"),
                amount, 0m, "Retained acquisition"),
            new LedgerEntry(Guid.NewGuid(), id, occurredAt, LedgerAccounts.Cash, 0m, amount, "Retained acquisition")
        ]);
        return new LedgerJournalEntryRecord(entry, BookId, Guid.NewGuid(), null, null, 1, occurredAt);
    }

    private static LedgerJournalEntryRecord Record(string? entityId, decimal amount)
    {
        var id = Guid.NewGuid();
        var occurredAt = AsOf.AddDays(-1);
        var dimensions = new LedgerLineDimensionSet(FundId: "fund-a", EntityId: entityId);
        var entry = new JournalEntry(id, occurredAt, "Retained acquisition",
        [
            new LedgerEntry(Guid.NewGuid(), id, occurredAt, LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "broker-a"),
                amount, 0m, "Retained acquisition", dimensions),
            new LedgerEntry(Guid.NewGuid(), id, occurredAt, LedgerAccounts.Cash, 0m, amount,
                "Retained acquisition", dimensions)
        ]);
        return new LedgerJournalEntryRecord(entry, BookId, Guid.NewGuid(), null, null, 1, occurredAt);
    }
}
