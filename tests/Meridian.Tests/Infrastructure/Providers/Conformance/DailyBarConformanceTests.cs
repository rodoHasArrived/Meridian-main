using System.Globalization;
using System.Text;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Stooq;
using Meridian.Tests.Infrastructure.Providers.Declarative;

namespace Meridian.Tests.Infrastructure.Providers.Conformance;

/// <summary>A previously unknown provider added through configuration only.</summary>
[Trait("Category", "Unit")]
public sealed class DeclarativeDailyBarConformanceTests : HistoricalDailyBarConformanceSuite
{
    protected override IHistoricalDataProvider CreateProvider(ScriptedProviderTransport transport)
    {
        var runtime = new DeclarativeConnectorRuntimeHolder(transport);
        return runtime.Provider;
    }

    protected override string Render(string symbol, IReadOnlyList<ConformanceSession> sessions)
        => DeclarativeConnectorFixtures.Page(null, sessions
            .Select(s => DeclarativeConnectorFixtures.Row(s.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                s.Open ?? (object)"__null__", s.High ?? (object)"__null__", s.Low ?? (object)"__null__",
                s.Close ?? (object)"__null__", s.Volume ?? (object)"__null__", symbol))
            .Select(static row => row.Replace("\"__null__\"", "null", StringComparison.Ordinal))
            .ToArray());

    /// <summary>Keeps the runtime alive for the provider's lifetime.</summary>
    private sealed class DeclarativeConnectorRuntimeHolder
    {
        public DeclarativeConnectorRuntimeHolder(ScriptedProviderTransport transport)
        {
            var runtime = new Meridian.Infrastructure.Adapters.Declarative.DeclarativeConnectorRuntime(
                new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = "conformance-secret" }),
                _ => transport, enableResilience: false);
            var (providers, report) = runtime.CreateProviders(
                [DeclarativeConnectorFixtures.Instance("acme-conformance")],
                readDefinition: DeclarativeConnectorFixtures.Definitions(("acme.json", DeclarativeConnectorFixtures.AcmeDefinition)));
            if (providers.Count != 1)
                throw new InvalidOperationException("Conformance instance failed to register: " +
                    string.Join("; ", report.Failures.SelectMany(static f => f.Diagnostics).Select(static d => d.Message)));
            Provider = providers[0];
        }

        public IHistoricalDataProvider Provider { get; }
    }
}

/// <summary>A compiled CSV adapter proves the same guarantees with its own wire format.</summary>
[Trait("Category", "Unit")]
public sealed class StooqDailyBarConformanceTests : HistoricalDailyBarConformanceSuite
{
    protected override string MediaType => "text/csv";

    protected override IHistoricalDataProvider CreateProvider(ScriptedProviderTransport transport)
        => new StooqHistoricalDataProvider(new HttpClient(transport), log: null, enableResilience: false);

    protected override string Render(string symbol, IReadOnlyList<ConformanceSession> sessions)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        foreach (var s in sessions)
            csv.Append(CultureInfo.InvariantCulture, $"{s.Date:yyyy-MM-dd},{s.Open},{s.High},{s.Low},{s.Close},{s.Volume}\n");
        return csv.ToString();
    }
}

/// <summary>
/// The same guarantees for a CSV vendor added through configuration only: the wire format the
/// Stooq adapter needed compiled code for is now a definition.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DeclarativeCsvDailyBarConformanceTests : HistoricalDailyBarConformanceSuite
{
    protected override string MediaType => "text/csv";

    protected override IHistoricalDataProvider CreateProvider(ScriptedProviderTransport transport)
    {
        var runtime = new Meridian.Infrastructure.Adapters.Declarative.DeclarativeConnectorRuntime(
            new DictionarySecretResolver(new Dictionary<string, string> { ["tabula-key"] = "conformance-secret" }),
            _ => transport, enableResilience: false);
        var (providers, report) = runtime.CreateProviders(
            [DeclarativeConnectorFixtures.Instance("tabula-conformance", definitionPath: "tabula.json")],
            readDefinition: DeclarativeConnectorFixtures.Definitions(("tabula.json", DeclarativeCsvConnectorTests.TabulaDefinition)));
        if (providers.Count != 1)
            throw new InvalidOperationException("Conformance instance failed to register: " +
                string.Join("; ", report.Failures.SelectMany(static f => f.Diagnostics).Select(static d => d.Message)));
        return providers[0];
    }

    protected override string Render(string symbol, IReadOnlyList<ConformanceSession> sessions)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume,Currency\n");
        foreach (var s in sessions)
            csv.Append(CultureInfo.InvariantCulture, $"{s.Date:yyyy-MM-dd},{s.Open},{s.High},{s.Low},{s.Close},{s.Volume},USD\n");
        return csv.ToString();
    }
}
