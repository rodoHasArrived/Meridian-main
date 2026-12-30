using System.Text.Json;
using Meridian.Infrastructure.Adapters.OpenFigi;

namespace Meridian.Tests.Infrastructure.Providers.Simulation;

public sealed partial class RequestPlanCertificationTests
{
    private sealed class OversizedBatchException : Exception;

    // ZZG followed by eight digits and a MOD-10 digit. The ZZG prefix contributes 22.
    private static string SyntheticFigi(string ticker)
    {
        var digits = ticker[2..].PadLeft(8, '0');
        var sum = 22;
        for (int i = 0; i < digits.Length; i++)
        {
            var n = (digits[i] - '0') * (i % 2 == 0 ? 2 : 1);
            sum += n / 10 + n % 10;
        }
        return FormattableString.Invariant($"ZZG{digits}{(10 - sum % 10) % 10}");
    }

    private static async Task OpenFigi(Assessment plan, CancellationToken ct)
    {
        var authorized = true;
        var parameters = true;
        var identity = true;
        var cancelled = true;
        var complete = true;
        var bounded = true;
        var withinLimit = true;
        var reserved = true;

        foreach (var (keyed, count) in new[] { (false, 10), (true, 101), (false, 11) })
        {
            var limit = keyed ? 100 : 10;
            var symbols = Enumerable.Range(1, count).Select(i => FormattableString.Invariant($"ZZ{i:D3}")).ToArray();
            var pages = symbols.Chunk(limit).ToArray();
            var steps = pages.Select(page => new SimulationStep("POST", "/v3/mapping", 200,
                JsonSerializer.Serialize(page.Select(t => new
                {
                    data = new[] { new { figi = SyntheticFigi(t), ticker = t, marketSector = "Equity", exchCode = "US" } }
                })))).ToArray();
            using var sim = new ProviderSimulation(new($"mapping-{count}", 1, "api.openfigi.com", steps));
            var sizes = new List<int>();
            var wire = new Dispatch(sim)
            {
                Inspect = async (request, index) =>
                {
                    var present = request.Headers.TryGetValues("X-OPENFIGI-APIKEY", out var keys);
                    authorized &= keyed ? present && keys!.SequenceEqual([Key]) : !present;
                    await request.Content!.LoadIntoBufferAsync(1_000_000, ct);
                    using var document = JsonDocument.Parse(await request.Content.ReadAsByteArrayAsync(ct));
                    var jobs = document.RootElement.EnumerateArray().ToArray();
                    sizes.Add(jobs.Length);
                    if (jobs.Length > limit)
                        throw new OversizedBatchException();
                    parameters &= jobs.Select(j => j.GetProperty("idValue").GetString()).SequenceEqual(pages[index]) &&
                        jobs.All(j => j.GetProperty("idType").GetString() == "TICKER" &&
                            j.GetProperty("marketSecDes").GetString() == "Equity" &&
                            j.GetProperty("exchCode").GetString() == "US" && j.EnumerateObject().Count() == 4);
                }
            };
            using var client = new HttpClient(wire);
            // Explicit empty key disables ambient credential fallback.
            using var provider = new OpenFigiClient(keyed ? Key : string.Empty, client);
            wire.Usage = () => provider.RequestsInWindow;
            cancelled &= await RefusesCancelled(token => provider.BulkLookupByTickersAsync(symbols, "US", ct: token))
                && wire.Sent == 0;
            try
            {
                var mapped = await provider.BulkLookupByTickersAsync(symbols, "US", ct: ct);
                complete &= sim.Complete && wire.Exact;
                reserved &= wire.Reserved;
                bounded &= wire.Sent == pages.Length && sizes.SequenceEqual(pages.Select(p => p.Length));
                identity &= mapped.Count == symbols.Length && symbols.All(t =>
                    mapped.TryGetValue(t, out var rows) && rows.Count == 1 && rows[0].Ticker == t && rows[0].Figi == SyntheticFigi(t));
                plan.Observe(sim.ScenarioDigest, new { keyed, sizes, mapped = mapped.Select(x => new { x.Key, ids = x.Value.Select(r => r.Figi) }) });
            }
            catch (OversizedBatchException) when (!keyed && count == 11)
            {
                // A denied boundary case is failure evidence, never a completed transcript.
                withinLimit = false;
                plan.Observe(sim.ScenarioDigest, new { keyed, sizes, refused = true });
            }
        }

        // A matching success alone cannot detect a client that blindly zips positions.
        const string swapped = """
            [{"data":[{"figi":"ZZG000000026","ticker":"ZZ002","marketSector":"Equity","exchCode":"US"}]},
             {"data":[{"figi":"ZZG000000017","ticker":"ZZ001","marketSector":"Equity","exchCode":"US"}]}]
            """;
        var step = new SimulationStep("POST", "/v3/mapping", 200, swapped,
            HeaderName: "X-OPENFIGI-APIKEY", HeaderValue: Key,
            RequestJsonSubset: """[{"idValue":"ZZ001"},{"idValue":"ZZ002"}]""");
        using var mismatch = new ProviderSimulation(new("mapping-swapped", 1, "api.openfigi.com", [step, step]));
        var probe = new Dispatch(mismatch);
        using var http = new HttpClient(probe);
        using var mapping = new OpenFigiClient(Key, http);
        probe.Usage = () => mapping.RequestsInWindow;
        var rejected = false;
        try
        {
            await mapping.BulkLookupByTickersAsync(["ZZ001", "ZZ002"], "US", ct: ct);
        }
        catch (InvalidDataException) { rejected = true; }
        cancelled &= await Interrupted(probe, token =>
            mapping.BulkLookupByTickersAsync(["ZZ001", "ZZ002"], "US", ct: token), ct);
        complete &= mismatch.Complete && probe.Exact;
        plan.Observe(mismatch.ScenarioDigest, new { rejected, cancelled, probe.Sent });

        plan.Check(Endpoint, complete, "mapping-v3-accepted-fixtures");
        plan.Check(Instrument, parameters && identity, "equity-tickers-us");
        plan.Authorization(authorized);
        plan.Check(Parameters, parameters && complete, "ordered-mapping-terms");
        plan.Check(Batch, withinLimit, "anonymous-ten-keyed-hundred");
        plan.Unverified(Durable, "mapping-no-retention-proof");
        plan.Check(Budget, reserved && probe.Reserved, "mapping-slot-before-each-post");
        plan.Check(Progress, bounded && complete, "keyed-101-jobs-two-batches");
        plan.Check(Cancellation, cancelled, "cancel-before-and-after-mapping");
        plan.Check(Identity, identity && complete && rejected, "reject-swapped-tickers");
    }
}
