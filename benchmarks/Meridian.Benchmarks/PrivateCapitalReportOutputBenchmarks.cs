using BenchmarkDotNet.Attributes;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;

namespace Meridian.Benchmarks;

/// <summary>
/// Private-capital activity projection over a posted fund ledger and its governed report packs:
/// the work behind every manual-journal workbench and private-capital activity request.
/// <see cref="PostedEvents"/> posted capital calls and distributions over 64 investors are spread
/// across 40 quarterly report packs, one per period. Each pack's line provenance lists both ledger
/// lines of every fund event in its period under three statement rows, as a generated pack does.
/// A quarter of the packs are published with manifest evidence. Seed 42.
/// </summary>
[MemoryDiagnoser]
public class PrivateCapitalReportOutputBenchmarks
{
    private const int ReportPacks = 40;
    private const int Investors = 64;
    private PrivateCapitalActivityProjectionInput _input = null!;

    [Params(250, 1_000)]
    public int PostedEvents;

    [GlobalSetup]
    public void Setup() => _input = CreateWorkload(PostedEvents);

    [Benchmark]
    public int Build() => PrivateCapitalActivityProjectionBuilder.Build(_input).ReportOutputs.Count;

    internal static PrivateCapitalActivityProjectionInput CreateWorkload(int postedEvents)
    {
        var random = new Random(42);
        Guid NextGuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        var periodStart = new DateOnly(2017, 1, 1);
        var events = new List<PrivateCapitalFundEventLedgerEvent>(postedEvents);
        var linesByPeriod = new List<ReportPackLineProvenanceDto>[ReportPacks];
        for (var period = 0; period < ReportPacks; period++)
        {
            linesByPeriod[period] = [];
        }

        var currencies = new Dictionary<Guid, string>();
        for (var i = 0; i < postedEvents; i++)
        {
            var period = i * ReportPacks / postedEvents;
            var investor = i % Investors; // Cycle through all synthetic account IDs in each run.
            var isCall = random.Next(3) != 0;
            var type = isCall ? "CapitalCall" : "Distribution";
            var amount = random.Next(10_000, 5_000_000) / 100m;
            var fundEventId = $"fund-event:fund-alpha:{type.ToLowerInvariant()}:{period:D2}:lp-{investor:D3}:{i:D5}";
            var capitalAccountId = $"capital-account:fund-alpha:lp-{investor:D3}";
            var journalEntryId = NextGuid();
            var cashLineId = NextGuid();
            var capitalLineId = NextGuid();
            var postedAt = new DateTimeOffset(periodStart.AddMonths(period * 3).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var lines = new[]
            {
                new PrivateCapitalFundEventLedgerLine(cashLineId, "Assets:Cash", LedgerAccountType.Asset, null, null,
                    isCall ? amount : 0m, isCall ? 0m : amount, isCall ? amount : -amount),
                new PrivateCapitalFundEventLedgerLine(capitalLineId, $"Equity:PartnersCapital:{capitalAccountId}", LedgerAccountType.Equity, null, null,
                    isCall ? 0m : amount, isCall ? amount : 0m, isCall ? amount : -amount)
            };
            currencies[journalEntryId] = "USD";
            events.Add(new PrivateCapitalFundEventLedgerEvent(
                fundEventId,
                type,
                DateOnly.FromDateTime(postedAt.UtcDateTime),
                capitalAccountId,
                $"investor:lp-{investor:D3}",
                PaymentIntentId: null,
                SettlementReference: null,
                IdempotencyKey: $"{type.ToLowerInvariant()}:{i:D5}",
                postedAt,
                postedAt,
                PrivateCapitalFundEventApprovalState.Posted,
                $"approval-{i:D5}",
                "controller",
                [journalEntryId],
                [cashLineId, capitalLineId],
                [new PrivateCapitalFundEventLedgerImpact($"impact-{i:D5}", journalEntryId, postedAt, type, amount, amount, 0m, true, lines)],
                [new PrivateCapitalFundEventCapitalAccountImpact(capitalAccountId, $"investor:lp-{investor:D3}", lines[1].AccountName, null,
                    lines[1].Debit, lines[1].Credit, lines[1].NetNormalBalanceImpact, [capitalLineId])],
                [$"/evidence/fund-events/{Uri.EscapeDataString(fundEventId)}"],
                [],
                []));

            foreach (var row in new[] { "trial-balance", "balance-sheet", "capital-statement" })
            {
                foreach (var line in lines)
                {
                    linesByPeriod[period].Add(new ReportPackLineProvenanceDto(
                        $"{row}:{line.AccountName}",
                        "ledger",
                        journalEntryId.ToString("D"),
                        $"ledger-entry:{line.LedgerEntryId:D}",
                        LedgerEntryId: line.LedgerEntryId.ToString("D")));
                }
            }
        }

        var records = new List<ReportPackWorkflowRecordDto>(ReportPacks);
        for (var period = 0; period < ReportPacks; period++)
        {
            var reportId = NextGuid();
            var createdAt = new DateTimeOffset(periodStart.AddMonths(period * 3 + 3).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var published = period % 4 == 0;
            records.Add(new ReportPackWorkflowRecordDto(
                reportId,
                "fund-alpha",
                string.Empty,
                $"{2017 + period / 4}-Q{period % 4 + 1}",
                new VersionedReportTemplateIdDto("fund-financial-statements", 1),
                published ? ReportPackWorkflowStateDto.Published : ReportPackWorkflowStateDto.PendingApproval,
                1,
                createdAt,
                "controller",
                createdAt,
                [],
                null,
                linesByPeriod[period],
                published
                    ? new ReportPackPublicationManifestDto(
                        $"manifest-{period:D2}",
                        $"/evidence/report-packs/manifest-{period:D2}.json",
                        $"hash-{period:D2}",
                        "controller",
                        createdAt,
                        [new ReportPackEvidenceLinkDto($"evidence-{period:D2}", "Published support", $"/evidence/report-pack/{reportId:D}", "ReportPack")])
                    : null));
        }

        return new PrivateCapitalActivityProjectionInput(
            "fund-alpha",
            null,
            [],
            [],
            [],
            new PostedPrivateCapitalActivityProjection(new PrivateCapitalFundEventLedgerProjection(events), currencies),
            records);
    }
}
