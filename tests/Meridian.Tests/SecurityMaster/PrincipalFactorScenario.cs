using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

internal static class PrincipalFactorScenario
{
    internal static readonly Guid BondId = Guid.Parse("362b907d-075f-47b3-9ba1-874240861000");
    internal static readonly DateOnly October = new(2026, 10, 1);
    internal static readonly DateTimeOffset AsOf = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    internal static readonly DateTimeOffset KnownNovember1 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    internal static readonly DateTimeOffset KnownNovember5 = new(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);

    internal static SecurityMasterCashFlowService Service(ISecurityFactorObservationStore? observations, ISecurityCashFlowReceiptStore? receipts = null,
        TimeProvider? clock = null, ISecurityTermsValidTimeReader? timeline = null, DateTimeOffset? updated = null,
        SecurityDetailDto? pool = null, StructuredCashFlowSourceKind kind = StructuredCashFlowSourceKind.CalculatedBullet,
        IBusinessDayCalendarSource? calendars = null)
    {
        pool ??= Bond();
        var sources = Substitute.For<ISecurityMasterCashFlowStore>();
        var source = Source() with { SecurityId = pool.SecurityId, SourceKind = kind };
        if (updated.HasValue)
            source = source with { LastUpdatedUtc = updated };
        sources.GetSourceAsync(pool.SecurityId, Arg.Any<CancellationToken>()).Returns(source);
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetRecordedByIdAsOfAsync(pool.SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(pool);
        query.GetByIdAsync(pool.SecurityId, Arg.Any<CancellationToken>()).Returns(pool);
        return new SecurityMasterCashFlowService(calendars, sources, [], query, NullLogger<SecurityMasterCashFlowService>.Instance,
            receiptStore: receipts, clock: clock, validTime: timeline, factorObservations: observations);
    }

    internal static SecurityCashFlowSourceDto Source()
        => new(BondId, StructuredCashFlowSourceKind.CalculatedBullet, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), false, null, null);

    // A monthly 30/360 structured-credit note, par 1,000,000, 6% from 2026-01-01 to 2027-01-01, with a
    // contractual factor of 1 at issue and 0.95 from September.
    internal static SecurityDetailDto Bond()
    {
        var terms = JsonSerializer.SerializeToElement(new
        {
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = 6,
            rateUnit = "Percent",
            issueDate = "2026-01-01",
            maturityDate = "2027-01-01",
            par = 1_000_000m,
            fixedCouponRate = 6m,
            paymentFrequency = "Monthly",
            dayCountConvention = "30/360",
            factorScheduleEntries = new[]
            {
                new { asOfDate = "2026-01-01", factor = 1m },
                new { asOfDate = "2026-09-01", factor = 0.95m }
            }
        });
        return new SecurityDetailDto(BondId, "StructuredCredit", SecurityStatusDto.Active, "Pool 2026-A", "USD",
            JsonSerializer.SerializeToElement(new { displayName = "Pool 2026-A", currency = "USD" }), terms,
            [new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, "123456783", true, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero))], [],
            1, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), null);
    }

    internal static SecurityDetailDto DeclaredBond(int? principal = null)
    {
        var terms = JsonSerializer.SerializeToElement(new
        {
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = 2,
            issueDate = "2026-01-01",
            maturity = "2027-01-01",
            par = 1_000_000m,
            couponType = "Fixed",
            couponRate = 6m,
            paymentFrequency = "Monthly",
            dayCount = "30/360",
            scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent" },
            factorScheduleEntries = Bond().AssetSpecificTerms.GetProperty("factorScheduleEntries")
        }).Deserialize<Dictionary<string, JsonElement>>()!;
        if (principal is { } payment)
            terms["principalSchedule"] = JsonSerializer.SerializeToElement(payment == 0
                ? Array.Empty<StructuredPrincipalScheduleEntry>()
                : [new(October.AddMonths(-1), 50_000m), new(October, payment)]);
        return Bond() with { AssetClass = "Bond", AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
    }

    internal static SecurityDetailDto WithTerms(SecurityDetailDto security, params (string Name, object? Value)[] changes)
    {
        var terms = security.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        foreach (var (name, value) in changes)
        {
            if (value is null)
                terms.Remove(name);
            else
                terms[name] = JsonSerializer.SerializeToElement(value);
        }
        return security with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
    }

    internal static async Task<ISecurityTermsValidTimeReader> TimelineAsync(params SecurityDetailDto[] versions)
    {
        var reader = Substitute.For<ISecurityTermsValidTimeReader>();
        var periods = new List<SecurityTermsValidTimeSegment>();
        for (var index = 0; index < versions.Length; index++)
        {
            var version = CashFlowEngineShadowComparerTests.Timeline(versions[index]);
            var period = (await version.GetTimelineAsync(BondId)).Single();
            periods.Add(period with { ValidTo = versions.ElementAtOrDefault(index + 1)?.EffectiveFrom });
        }
        reader.GetTimelineAsync(BondId, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(periods);
        return reader;
    }

    // October's factor observed at 0.874 on October 28, restated to 0.861 on November 3.
    internal static FixedObservations Restated() => new(
    [
        new SecurityFactorObservationRecord(Guid.Parse("99ABFE73-4760-4B7F-8AC7-000000000001"), BondId, October, 0.874m, "Trustee report", null,
            new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.Zero), "ops"),
        new SecurityFactorObservationRecord(Guid.Parse("99ABFE73-4760-4B7F-8AC7-000000000002"), BondId, October, 0.861m, "Trustee restatement", null,
            new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.Zero), "ops")
    ]);

    internal sealed class FixedObservations(IReadOnlyList<SecurityFactorObservationRecord> rows) : ISecurityFactorObservationStore
    {
        public Task<SecurityFactorObservationRecord> RecordAsync(Guid securityId, DateOnly effectiveDate, decimal factor,
            string source, string? evidenceRef, string actor, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<SecurityFactorObservationRecord>> ListAsync(Guid securityId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SecurityFactorObservationRecord>>(rows.Where(row => row.SecurityId == securityId).ToArray());
    }

    internal sealed class InMemoryReceipts : ISecurityCashFlowReceiptStore
    {
        private readonly Dictionary<string, SecurityCashFlowCalculationReceipt> _rows = new();
        internal int Count => _rows.Count;
        public Task RetainAsync(SecurityCashFlowCalculationReceipt receipt, CancellationToken ct = default) { _rows[receipt.ContentSha256] = receipt; return Task.CompletedTask; }
        public Task<SecurityCashFlowCalculationReceipt?> GetAsync(string contentSha256, CancellationToken ct = default)
            => Task.FromResult(_rows.GetValueOrDefault(contentSha256));
    }
}
