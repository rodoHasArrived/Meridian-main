using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Exchanges reassign tickers. A file row is the security that holds its ticker now, not one that held it
/// once, and a row whose ISIN, CUSIP, SEDOL or FIGI contradicts the holder is never sent to amend it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterImportReassignedIdentifierPostgresTests(SecurityMasterDatabaseFixture fixture)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    [SecurityMasterDatabaseFact]
    public Task AReleasedTicker_CreatesTheNewSecurity() => ATickerItsOldSecurityNoLongerHolds_CreatesTheNewSecurity("released");

    [SecurityMasterDatabaseFact]
    public Task AnInactiveSecuritysTicker_CreatesTheNewSecurity() => ATickerItsOldSecurityNoLongerHolds_CreatesTheNewSecurity("inactive");

    private async Task ATickerItsOldSecurityNoLongerHolds_CreatesTheNewSecurity(string reason)
    {
        using var desk = new Desk(fixture.Options);
        var ticker = Unique("RT");
        var old = await desk.MasterAsync(primary: Isin(), secondary: Ticker(ticker, validTo: reason == "released" ? DateTimeOffset.UtcNow.AddDays(-30) : null));
        if (reason == "inactive")
            await desk.DeactivateAsync(old);

        var (plan, row) = await desk.ImportAsync(Row(ticker, "New holder", Isin().Value));

        plan.Disposition.Should().Be(SecurityMasterImportRowDisposition.Create);
        row.Outcome.Should().Be(SecurityMasterImportOutcome.Created, "{0}", row.Message);
        row.SecurityId.Should().NotBe(old);
    }

    [SecurityMasterDatabaseFact]
    public Task AReleasedPrimaryTicker_IsRefused() => ATickerThatIsStillTheOldSecuritysPrimary_IsRefusedWithItsHolder("released");

    [SecurityMasterDatabaseFact]
    public Task AnInactiveSecuritysPrimaryTicker_IsRefused() => ATickerThatIsStillTheOldSecuritysPrimary_IsRefusedWithItsHolder("inactive");

    private async Task ATickerThatIsStillTheOldSecuritysPrimary_IsRefusedWithItsHolder(string reason)
    {
        using var desk = new Desk(fixture.Options);
        var ticker = Unique("PT");
        var old = await desk.MasterAsync(primary: Ticker(ticker, validTo: reason == "released" ? DateTimeOffset.UtcNow.AddDays(-30) : null), secondary: Isin());
        if (reason == "inactive")
            await desk.DeactivateAsync(old);

        var (plan, row) = await desk.ImportAsync(Row(ticker, "New holder", Isin().Value));

        plan.Disposition.Should().Be(SecurityMasterImportRowDisposition.Refused);
        row.Outcome.Should().Be(SecurityMasterImportOutcome.Refused);
        row.Message.Should().Contain(old.ToString("D")).And.Contain("primary identifier");
    }

    [SecurityMasterDatabaseFact]
    public async Task ARowWhoseIsinContradictsTheTickersHolder_IsAmbiguous_NotAnAmendmentOfIt()
    {
        using var desk = new Desk(fixture.Options);
        var ticker = Unique("CT");
        var holder = await desk.MasterAsync(primary: Isin(), secondary: Ticker(ticker));

        var (plan, row) = await desk.ImportAsync(Row(ticker, "Another issuer", Isin().Value));

        plan.Disposition.Should().Be(SecurityMasterImportRowDisposition.Ambiguous);
        plan.MatchedSecurityId.Should().BeNull();
        plan.CandidateSecurityIds.Should().Equal(holder);
        row.Outcome.Should().Be(SecurityMasterImportOutcome.Ambiguous);
        row.Message.Should().Contain("Isin").And.Contain(holder.ToString("D")).And.NotContain("amendment");
    }

    [SecurityMasterDatabaseFact]
    public async Task ARowThatNamesItsSecurity_MayStillCorrectItsIsin()
    {
        using var desk = new Desk(fixture.Options);
        var ticker = Unique("ID");
        var id = await desk.MasterAsync(primary: Ticker(ticker), secondary: Isin());
        var file = JsonSerializer.Serialize(new[]
        {
            new
            {
                securityId = id, assetClass = "Equity", commonTerms = new { displayName = "Listing", currency = "USD" },
                assetSpecificTerms = new { classification = "Common" },
                identifiers = new[] { new { kind = "Ticker", value = ticker, isPrimary = true }, new { kind = "Isin", value = Isin().Value, isPrimary = false } }
            }
        });

        var plan = (await desk.Planner.PlanAsync(file, "json", "synthetic.steward")).Rows.Single();

        plan.Disposition.Should().Be(SecurityMasterImportRowDisposition.AmendProposal);
        plan.ChangedFields.Should().Equal("identifiers");
    }

    [SecurityMasterDatabaseFact]
    public async Task AnIsinStillNamesItsSecurity_AfterItIsDeactivated()
    {
        using var desk = new Desk(fixture.Options);
        var isin = Isin();
        var id = await desk.MasterAsync(primary: isin, secondary: Ticker(Unique("MT")));
        await desk.DeactivateAsync(id);

        var (plan, row) = await desk.ImportAsync(Row(Unique("NT"), "Listing", isin.Value));

        plan.MatchedSecurityId.Should().Be(id);
        row.Outcome.Should().Be(SecurityMasterImportOutcome.AmendmentRequired);
        row.Message.Should().Contain("inactive");
    }

    private static string Row(string ticker, string name, string isin)
        => $"Ticker,Name,AssetClass,Currency,Exchange,ISIN\n{ticker},{name},Equity,USD,XNYS,{isin}\n";

    private static string Unique(string prefix) => $"{prefix}{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";

    private static SecurityIdentifierDto Ticker(string value, DateTimeOffset? validTo = null)
        => new(SecurityIdentifierKind.Ticker, value, false, DateTimeOffset.UtcNow.AddYears(-2), validTo);

    /// <summary>A fresh, checksum-valid ISIN, so no two tests share an instrument.</summary>
    private static SecurityIdentifierDto Isin()
    {
        var body = "US" + Random.Shared.NextInt64(100_000_000, 999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var digits = string.Concat(body.Select(static c => char.IsDigit(c) ? c.ToString() : (c - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[digits.Length - 1 - i] - '0';
            digit = i % 2 == 0 ? digit * 2 : digit;
            sum += digit / 10 + digit % 10;
        }

        return new(SecurityIdentifierKind.Isin, $"{body}{(10 - sum % 10) % 10}", false, DateTimeOffset.UtcNow.AddYears(-2));
    }

    private sealed class Desk : IDisposable
    {
        private readonly PostgresSecurityMasterStore _store;
        private readonly SecurityMasterService _canonical;
        private readonly SecurityMasterImportService _importer;

        public Desk(SecurityMasterOptions options)
        {
            var events = new PostgresSecurityMasterEventStore(options);
            var snapshots = new PostgresSecurityMasterSnapshotStore(options);
            _store = new(options);
            _canonical = new(events, snapshots, _store, new SecurityMasterAggregateRebuilder(events, snapshots), options,
                NullLogger<SecurityMasterService>.Instance, canonicalWriteScope: new PostgresSecurityMasterCanonicalWriteScope(options));
            Planner = new(new SecurityMasterCsvParser(), _store, new SecurityMasterCreateValidator(_canonical));
            _importer = new(_canonical, new SecurityMasterCsvParser(), NullLogger<SecurityMasterImportService>.Instance, planner: Planner);
        }

        public SecurityMasterImportPlanner Planner { get; }

        public void Dispose() => _canonical.Dispose();

        public async Task<Guid> MasterAsync(SecurityIdentifierDto primary, SecurityIdentifierDto secondary)
            => (await _canonical.CreateAsync(new(Guid.NewGuid(), "Equity",
                JsonSerializer.SerializeToElement(new { displayName = "Listing", currency = "USD" }),
                JsonSerializer.SerializeToElement(new { classification = "Common" }),
                [primary with { IsPrimary = true }, secondary], DateTimeOffset.UtcNow.AddYears(-2), "vendor-file", "ops.steward", null, "Listing"))).SecurityId;

        public Task DeactivateAsync(Guid id)
            => _canonical.DeactivateAsync(new(id, 1, DateTimeOffset.UtcNow.AddMinutes(-1), "vendor-file", "ops.steward", null, "Delisted"));

        public async Task<(SecurityMasterImportPlanRow Plan, SecurityMasterImportRowReceipt Row)> ImportAsync(string file)
        {
            var plan = await Planner.PlanAsync(file, "csv", "synthetic.steward");
            var result = await _importer.ImportAsync(file, "csv", "synthetic.steward");
            return (plan.Rows.Single(), result.Rows.Single());
        }
    }
}
