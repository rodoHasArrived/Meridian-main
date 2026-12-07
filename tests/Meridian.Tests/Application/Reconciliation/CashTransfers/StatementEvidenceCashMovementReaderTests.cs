using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;
using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.Tests.Application.Reconciliation.CashTransfers;

public sealed class StatementEvidenceCashMovementReaderTests : IDisposable
{
    private static readonly Guid BrokerAccount = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid BankAccount = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-cash-transfer-evidence-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ReadAsync_BrokerDelivery_ReadsOnlyEventsTheBrokerTypedAsCashTransfers()
    {
        var asOf = new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero);
        await RetainAsync("broker", Artifact(
            BrokerAccount,
            asOf,
            snapshots: [Snapshot("U100", asOf)],
            events:
            [
                Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, new DateTimeOffset(2026, 6, 26, 14, 0, 0, TimeSpan.Zero), 250_000m),
                Event("wd-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashWithdrawal, new DateTimeOffset(2026, 6, 27, 14, 0, 0, TimeSpan.Zero), -40_000m),
                Event("int-1", BrokerageActivityCategory.Interest, BrokerageActivitySubtype.MarginInterest, new DateTimeOffset(2026, 6, 28, 14, 0, 0, TimeSpan.Zero), -610m),
                Event("div-1", BrokerageActivityCategory.Dividend, BrokerageActivitySubtype.CashDividend, new DateTimeOffset(2026, 6, 29, 14, 0, 0, TimeSpan.Zero), 250_000m)
            ],
            // A broker delivery repeats its events as rows; they must not become second legs.
            records: [CashRow("U100", new DateOnly(2026, 6, 26), 250_000m, "dep-1")]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Should().HaveCount(2);
        result.Movements.Should().OnlyContain(movement =>
            movement.FundAccountId == BrokerAccount && movement.DeclaredTransfer && movement.Source == CashMovementSource.StatementEvidence);
        result.Movements.Select(movement => (movement.ExternalId, movement.BookingDate, movement.Amount, movement.TypeLabel)).Should().BeEquivalentTo(
            [
                ("dep-1", new DateOnly(2026, 6, 26), 250_000m, "CashDeposit"),
                ("wd-1", new DateOnly(2026, 6, 27), -40_000m, "CashWithdrawal")
            ]);
        result.ObservedThrough[BrokerAccount].Should().Be(new DateOnly(2026, 6, 29),
            "coverage is the latest dated activity, not the time the snapshot was fetched");
        result.UnattributedEvents.Should().Be(0);
    }

    [Fact]
    public async Task ReadAsync_BankDelivery_ReadsCashRowsUntypedAndBalanceDateAsCoverage()
    {
        await RetainAsync("bank", Artifact(
            BankAccount,
            new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero),
            records:
            [
                CashRow("DE00-1", new DateOnly(2026, 6, 24), -250_000m, "NTRY-1", valueDate: new DateOnly(2026, 6, 25)),
                new StatementCanonicalRecord(StatementRecordKind.CashBalance, "DE00-1", string.Empty, 0m, 0m, 750_000m, "cashbalance", new DateOnly(2026, 6, 30), Currency: "USD"),
                new StatementCanonicalRecord(StatementRecordKind.Transaction, "DE00-1", "AAPL", 10m, 200m, -2_000m, "buy", new DateOnly(2026, 6, 24), Currency: "USD"),
                new StatementCanonicalRecord(StatementRecordKind.Fee, "DE00-1", string.Empty, 0m, 0m, -25m, "fee", new DateOnly(2026, 6, 24), Currency: "USD")
            ]));

        var result = await Reader().ReadAsync((_, _) => true);

        var movement = result.Movements.Should().ContainSingle().Subject;
        movement.DeclaredTransfer.Should().BeFalse("a bank does not say which lines are transfers to the holder's own accounts");
        movement.Amount.Should().Be(-250_000m);
        movement.BookingDate.Should().Be(new DateOnly(2026, 6, 24));
        movement.ValueDate.Should().Be(new DateOnly(2026, 6, 25));
        movement.Currency.Should().Be("USD");
        movement.Reference.Should().Be("NTRY-1");
        result.ObservedThrough[BankAccount].Should().Be(new DateOnly(2026, 6, 30));
    }

    [Fact]
    public async Task ReadAsync_DeliveryCoveringSeveralExternalAccounts_IsCountedAndLeftOut()
    {
        var asOf = new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero);
        await RetainAsync("multi", Artifact(
            BrokerAccount,
            asOf,
            snapshots: [Snapshot("U100", asOf), Snapshot("U200", asOf)],
            events: [Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, asOf, 10_000m)]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Should().BeEmpty("the delivery does not say which of its two accounts received the cash");
        result.UnattributedEvents.Should().Be(1);
    }

    [Fact]
    public async Task ReadAsync_EvidenceTheCallerMayNotSee_ContributesNothingNotEvenCoverage()
    {
        var asOf = new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero);
        await RetainAsync("broker", Artifact(
            BrokerAccount,
            asOf,
            snapshots: [Snapshot("U100", asOf)],
            events: [Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, asOf, 10_000m)]));
        await RetainAsync("no-owner", Artifact(
            fundAccountId: null,
            asOf,
            events: [Event("dep-2", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, asOf, 10_000m)]));
        var asked = new List<(Guid, string?)>();

        var result = await Reader().ReadAsync((account, external) =>
        {
            asked.Add((account, external));
            return false;
        });

        result.Movements.Should().BeEmpty();
        result.ObservedThrough.Should().BeEmpty();
        result.UnattributedEvents.Should().Be(0);
        asked.Should().Equal([(BrokerAccount, "U100")], "visibility is decided on the fund account and the external account its snapshot names");
    }

    [Fact]
    public async Task ReadAsync_NewestDeliveryIsSuppliedFirst()
    {
        var older = new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero);
        var newer = new DateTimeOffset(2026, 7, 31, 21, 0, 0, TimeSpan.Zero);
        await RetainAsync("june", Artifact(BrokerAccount, older,
            events: [Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, older, 10_000m)]));
        await RetainAsync("july", Artifact(BrokerAccount, newer,
            events: [Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, older, 10_500m)]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Select(movement => movement.Amount).Should().Equal(10_500m, 10_000m);
    }

    [Fact]
    public async Task ReadAsync_EventNamingAnotherExternalAccount_IsNotAttributedToTheSnapshotAccount()
    {
        var asOf = new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero);
        var forOtherAccount = Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, asOf, 10_000m) with
        {
            Metadata = new Dictionary<string, string> { [BrokerageActivityMetadataKeys.AccountId] = "U200" }
        };
        await RetainAsync("flex", Artifact(BrokerAccount, asOf, snapshots: [Snapshot("U100", asOf)], events: [forOtherAccount]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Should().BeEmpty("the deposit belongs to U200, not to the fund account bound to U100");
        result.UnattributedEvents.Should().Be(1);
    }

    [Fact]
    public async Task ReadAsync_BrokerDeliveryWithoutASnapshot_IsCheckedAgainstTheAccountItsEventsName()
    {
        var at = new DateTimeOffset(2026, 6, 26, 14, 0, 0, TimeSpan.Zero);
        var named = Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, at, 10_000m) with
        {
            Metadata = new Dictionary<string, string> { [BrokerageActivityMetadataKeys.AccountId] = "U100" }
        };
        await RetainAsync("activity-only", Artifact(BrokerAccount, at, events: [named]));
        var asked = new List<(Guid, string?)>();

        var result = await Reader().ReadAsync((account, external) =>
        {
            asked.Add((account, external));
            return external == "U100";
        });

        asked.Should().Equal((BrokerAccount, "U100"));
        result.Movements.Should().ContainSingle();
    }

    [Fact]
    public async Task ReadAsync_BankFileCoveringTwoAccounts_IsCountedAndLeftOut()
    {
        await RetainAsync("bank-multi", Artifact(
            BankAccount,
            new DateTimeOffset(2026, 7, 1, 6, 0, 0, TimeSpan.Zero),
            records:
            [
                CashRow("DE00-1", new DateOnly(2026, 6, 24), -250_000m, "NTRY-1"),
                CashRow("DE00-2", new DateOnly(2026, 6, 24), 250_000m, "NTRY-2")
            ]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Should().BeEmpty();
        result.UnattributedEvents.Should().Be(2);
    }

    [Fact]
    public async Task ReadAsync_BrokerDeliveryWithNoEvents_DoesNotReadItsRowsAsBankLines()
    {
        var asOf = new DateTimeOffset(2026, 7, 10, 21, 0, 0, TimeSpan.Zero);
        await RetainAsync("positions-only", Artifact(
            BrokerAccount,
            asOf,
            snapshots: [Snapshot("U100", asOf)],
            records: [CashRow("U100", new DateOnly(2026, 6, 25), -610m, "INT-1")]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Should().BeEmpty("a broker's interest row is not a transfer candidate");
        result.ObservedThrough[BrokerAccount].Should().Be(new DateOnly(2026, 6, 25), "the snapshot was fetched on 10 July but nothing is dated after 25 June");
    }

    [Fact]
    public async Task ReadAsync_EventDate_IsTheCalendarDateTheProviderReported()
    {
        // 20:30 New York time on 30 June is already 1 July in UTC; the provider said 30 June.
        var reported = new DateTimeOffset(2026, 6, 30, 20, 30, 0, TimeSpan.FromHours(-4));
        await RetainAsync("broker", Artifact(BrokerAccount, reported,
            events: [Event("dep-1", BrokerageActivityCategory.Cash, BrokerageActivitySubtype.CashDeposit, reported, 10_000m)]));

        var result = await Reader().ReadAsync((_, _) => true);

        result.Movements.Should().ContainSingle().Which.BookingDate.Should().Be(new DateOnly(2026, 6, 30));
    }

    private StatementEvidenceCashMovementReader Reader() => new(new StatementCanonicalEvidenceReader(_root));

    private async Task RetainAsync(string import, StatementCanonicalEvidenceArtifact artifact)
    {
        var path = Path.Combine(_root, "reconciliation", "statement-connector-imports", import, "canonical-evidence.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));
    }

    private static StatementCanonicalEvidenceArtifact Artifact(
        Guid? fundAccountId,
        DateTimeOffset retainedAt,
        IReadOnlyList<BrokerageAccountSnapshotDto>? snapshots = null,
        IReadOnlyList<BrokerageActivityEventDto>? events = null,
        IReadOnlyList<StatementCanonicalRecord>? records = null)
        => new(
            ConnectorId: "test",
            ProfileId: "test",
            RetainedAtUtc: retainedAt,
            Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
            Records: records ?? [],
            AccountSnapshots: snapshots ?? [],
            ActivityEvents: events ?? [],
            ActivityCursors: [],
            TaxLots: [],
            BorrowPositions: [],
            FundAccountId: fundAccountId?.ToString("D"));

    private static BrokerageAccountSnapshotDto Snapshot(string externalAccount, DateTimeOffset asOf)
        => new("alpaca", externalAccount, asOf, "USD", "Active", BrokerageMarginRegime.RegulationT, Cash: 1m, Equity: 1m, BuyingPower: 1m);

    private static BrokerageActivityEventDto Event(
        string id, BrokerageActivityCategory category, BrokerageActivitySubtype subtype, DateTimeOffset at, decimal amount)
        => new(id, subtype.ToString(), category, subtype, at, "USD", amount);

    private static StatementCanonicalRecord CashRow(string account, DateOnly date, decimal amount, string id, DateOnly? valueDate = null)
        => new(StatementRecordKind.Transaction, account, string.Empty, 0m, 0m, amount, "transaction", date, valueDate, "USD", ExternalTransactionId: id);
}
