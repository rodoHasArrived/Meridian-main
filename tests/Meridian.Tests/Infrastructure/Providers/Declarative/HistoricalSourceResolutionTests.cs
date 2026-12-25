using System.Net;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// Financially gated, explainable source resolution: mandatory constraints are evaluated before
/// ranking, failover stays inside the eligible set, and observations that contradict the
/// requirement are refused rather than substituted.
/// </summary>
public sealed class HistoricalSourceResolutionTests
{
    private static readonly DateOnly From = new(2026, 1, 5);
    private static readonly DateOnly To = new(2026, 1, 9);

    /// <summary>The same synthetic vendor publishing fully adjusted prices.</summary>
    private static string AdjustedDefinition => AcmeDefinition
        .Replace("\"connectorId\": \"acme-prices\"", "\"connectorId\": \"acme-adjusted\"", StringComparison.Ordinal)
        .Replace("\"priceBasis\": \"raw\"", "\"priceBasis\": \"fullyAdjusted\"", StringComparison.Ordinal);

    /// <summary>The same synthetic vendor's euro listing.</summary>
    private static string EuroDefinition => AcmeDefinition
        .Replace("\"connectorId\": \"acme-prices\"", "\"connectorId\": \"acme-euro\"", StringComparison.Ordinal)
        .Replace("\"currency\": \"USD\"", "\"currency\": \"EUR\"", StringComparison.Ordinal);

    private static HistoricalSourceCandidate Candidate(string id, int priority, HistoricalPriceBasis? basis = HistoricalPriceBasis.Raw,
        string? currency = "USD", HistoricalDataUse[]? uses = null, string state = "active", string kind = "declarative")
        => new(id, kind, state, priority, basis, currency, ["US"], uses);

    [Fact]
    public void MandatoryConstraints_AreEvaluatedBeforePriority_AndEveryExclusionIsExplained()
    {
        var requirement = new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD", HistoricalDataUse.Backtest);

        var decision = HistoricalSourceResolver.Resolve(requirement,
        [
            Candidate("adjusted-first", 1, HistoricalPriceBasis.FullyAdjusted),
            Candidate("euro-second", 2, currency: "EUR"),
            Candidate("native-third", 3, basis: null, currency: null, kind: "native"),
            Candidate("disabled-fourth", 4, state: "disabled"),
            Candidate("raw-usd", 50),
            Candidate("raw-usd-backup", 70),
        ]);

        decision.Status.Should().Be("resolved");
        decision.EligibleInOrder.Should().Equal("raw-usd", "raw-usd-backup");
        Codes(decision, "adjusted-first").Should().Contain("price-basis-mismatch");
        Codes(decision, "euro-second").Should().Contain("currency-mismatch");
        Codes(decision, "native-third").Should().Contain(["price-basis-undeclared", "currency-undeclared"]);
        Codes(decision, "disabled-fourth").Should().Contain("source-disabled");
        decision.Evaluations.Take(2).Select(e => e.Rank).Should().Equal(1, 2);
        decision.Evaluations.Skip(2).Should().OnlyContain(e => !e.Eligible && e.Rank == null && e.Findings[0].Blocking);
    }

    [Fact]
    public void ARequirementInPence_IsNeverServedInPounds()
    {
        var requirement = new HistoricalSourcePolicy { Currency = "GBp" }.ToRequirement("VOD", From, To);

        var decision = HistoricalSourceResolver.Resolve(requirement, [Candidate("pounds", 1, currency: "GBP"), Candidate("pence", 2, currency: "GBX")]);

        requirement.Currency.Should().Be("GBX");
        decision.EligibleInOrder.Should().Equal("pence");
        Codes(decision, "pounds").Should().Contain("currency-mismatch");
        new HistoricalSourcePolicy { Currency = "ZAr" }.Validate().Should().ContainSingle().Which.Should().Contain("minor unit");
    }

    [Fact]
    public void ExternalUses_RequireDeclaredEntitlement_AndInternalUseIsAssumedOnlyWhenUndeclared()
    {
        var candidates = new[]
        {
            Candidate("undeclared", 1),
            Candidate("research-only", 2, uses: [HistoricalDataUse.Research]),
            Candidate("licensed-for-reports", 3, uses: [HistoricalDataUse.Research, HistoricalDataUse.Redistribution]),
        };

        var redistribution = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, null, null, HistoricalDataUse.Redistribution), candidates);
        var backtest = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, null, null, HistoricalDataUse.Backtest), candidates);

        redistribution.EligibleInOrder.Should().Equal("licensed-for-reports");
        Codes(redistribution, "undeclared").Should().Contain("use-not-entitled");
        backtest.EligibleInOrder.Should().Equal("undeclared");
        Codes(backtest, "undeclared").Should().Contain("entitlement-undeclared");
        Codes(backtest, "research-only").Should().Contain("use-not-entitled");
    }

    [Fact]
    public void NoEligibleSource_IsAnExplicitUnavailableDecision()
    {
        var decision = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.SplitAdjusted, "USD"),
            [Candidate("raw", 1), Candidate("adjusted", 2, HistoricalPriceBasis.FullyAdjusted)]);

        decision.Status.Should().Be("unavailable");
        decision.IsResolved.Should().BeFalse();
        decision.Evaluations.Should().HaveCount(2).And.OnlyContain(e => e.Findings.Any(f => f.Code == "price-basis-mismatch"));
    }

    [Fact]
    public void PinnedSources_OrderAndLimitResolution_ButNeverOverrideConstraints()
    {
        var decision = HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, null,
                PinnedSources: ["pinned-but-adjusted", "pinned-b", "pinned-a"]),
            [
                Candidate("pinned-a", 1), Candidate("pinned-b", 99), Candidate("pinned-but-adjusted", 1, HistoricalPriceBasis.FullyAdjusted),
                Candidate("not-pinned", 0),
            ]);

        decision.EligibleInOrder.Should().Equal("pinned-b", "pinned-a");
        Codes(decision, "pinned-but-adjusted").Should().Contain("price-basis-mismatch");
        Codes(decision, "not-pinned").Should().Contain("not-pinned");
    }

    [Fact]
    public void UnknownPriceBasis_CannotBeRequired()
    {
        var act = () => HistoricalSourceResolver.Resolve(
            new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Unknown, null), []);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ConfiguredInstances_ResolveAndServeThroughTheirDeclaredSemantics_WithFailoverOnlyAmongEligibleSources()
    {
        // The raw primary fails, the adjusted instance has the best priority but the wrong basis,
        // and the euro instance the wrong currency: only the raw backup may serve.
        var handler = new StubHandler(request => request.RequestUri!.Host switch
        {
            "primary.acme.example" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => StubHandler.Ok(GoodPage)
        });
        using var runtime = Runtime(handler, ("acme-api-key", "k"));
        var definitions = Definitions(("acme.json", AcmeDefinition), ("adjusted.json", AdjustedDefinition), ("euro.json", EuroDefinition));
        var (providers, report) = runtime.CreateProviders(
        [
            Instance("acme-adjusted", priority: 1, definitionPath: "adjusted.json"),
            Instance("acme-euro", priority: 2, definitionPath: "euro.json"),
            Instance("acme-primary", priority: 10, baseUrlOverride: "https://primary.acme.example"),
            Instance("acme-backup", priority: 20, baseUrlOverride: "https://backup.acme.example"),
            Instance("acme-off", priority: 0, enabled: false),
            Instance("acme-unlicensed", priority: 5) with { SecretReference = "missing-key" },
        ], readDefinition: definitions);
        try
        {
            var reader = new ResolvedHistoricalSourceReader(providers, runtime.DescribeCandidates(report, providers.Select(p => p.Name)));

            var result = await reader.ReadAsync(new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, "USD"));

            result.Status.Should().Be("served");
            result.ServedBy.Should().Be("acme-backup");
            result.Bars.Should().HaveCount(2).And.OnlyContain(b => b.Source == "acme-backup" && b.PriceBasis == HistoricalPriceBasis.Raw);
            result.Attempts.Select(a => (a.SourceId, a.Outcome)).Should().Equal(("acme-primary", "failed"), ("acme-backup", "served"));
            result.Decision.EligibleInOrder.Should().Equal("acme-primary", "acme-backup");
            Codes(result.Decision, "acme-adjusted").Should().Contain("price-basis-mismatch");
            Codes(result.Decision, "acme-euro").Should().Contain("currency-mismatch");
            Codes(result.Decision, "acme-off").Should().Contain("source-disabled");
            Codes(result.Decision, "acme-unlicensed").Should().Contain("source-inactive");
            handler.Requests.Select(r => r.Uri.Host).Should().NotContain(["api.acme.example"],
                "no request is sent to a source excluded by a financial constraint");
        }
        finally
        {
            foreach (var provider in providers)
                provider.Dispose();
        }
    }

    [Fact]
    public async Task ObservationsThatContradictTheRequirement_AreRefusedAndTheNextEligibleSourceIsAsked()
    {
        // A native adapter that declares nothing but returns adjusted prices for a raw request.
        var mislabelled = new FixedProvider("native-vendor", 1,
            [new HistoricalBar("AAPL", From, 10m, 11m, 9m, 10m, 100, Source: "native-vendor", PriceBasis: HistoricalPriceBasis.FullyAdjusted)]);
        var correct = new FixedProvider("native-raw", 2,
            [new HistoricalBar("AAPL", From, 10m, 11m, 9m, 10.5m, 100, Source: "native-raw", PriceBasis: HistoricalPriceBasis.Raw)]);
        var reader = new ResolvedHistoricalSourceReader([mislabelled, correct]);

        var result = await reader.ReadAsync(new HistoricalSourceRequirement("AAPL", From, To, null, null));
        var strict = reader.Resolve(new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, null));

        result.ServedBy.Should().Be("native-vendor", "with no basis required, the declared priority decides");
        strict.Status.Should().Be("unavailable", "native adapters do not declare a basis before acquisition, so a basis requirement excludes them");

        var declaredRaw = new ResolvedHistoricalSourceReader([mislabelled, correct],
        [
            new HistoricalSourceCandidate("native-vendor", "native", "active", 1, HistoricalPriceBasis.Raw, null, [], null),
            new HistoricalSourceCandidate("native-raw", "native", "active", 2, HistoricalPriceBasis.Raw, null, [], null),
        ]);
        var refused = await declaredRaw.ReadAsync(new HistoricalSourceRequirement("AAPL", From, To, HistoricalPriceBasis.Raw, null));

        refused.ServedBy.Should().Be("native-raw");
        refused.Attempts[0].Outcome.Should().Be("refused-observations");
        refused.Attempts[0].Detail.Should().Contain("FullyAdjusted");
        refused.Bars.Should().OnlyContain(b => b.PriceBasis == HistoricalPriceBasis.Raw);
    }

    [Theory]
    [InlineData("gbp", "GBP")]
    [InlineData("GBp", "GBX")]
    [InlineData("ZAr", null)]
    public void ADeclaredMinorUnit_NeverBecomesTheMajorCurrency(string declared, string? expected)
    {
        var candidate = new HistoricalSourceCandidate("lse", "native", "active", 1, HistoricalPriceBasis.Raw, "USD", [], null);

        ResolvedHistoricalSourceReader.ApplyDeclaration(candidate, new HistoricalSourceDeclarationConfig("lse", Currency: declared))
            .DeclaredCurrency.Should().Be(expected);
    }

    [Fact]
    public async Task EveryEligibleSourceEmpty_IsReportedAsEmpty_AndCancellationPropagates()
    {
        var reader = new ResolvedHistoricalSourceReader([new FixedProvider("a", 1, []), new FixedProvider("b", 2, [])]);

        var result = await reader.ReadAsync(new HistoricalSourceRequirement("AAPL", From, To, null, null));
        result.Status.Should().Be("empty");
        result.Attempts.Should().HaveCount(2);

        using var cts = new CancellationTokenSource();
        var blocking = new ResolvedHistoricalSourceReader([new FixedProvider("slow", 1, [], hang: true)]);
        var pending = blocking.ReadAsync(new HistoricalSourceRequirement("AAPL", From, To, null, null), cts.Token);
        cts.Cancel();
        var act = async () => await pending;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void InstrumentIdentity_IsAMandatoryConstraint()
    {
        var diagnostics = new List<DeclarativeConnectorDiagnostic>();
        var refuseUnmapped = DeclarativeInstrumentMap.Create([new("META", "FB", null, new DateOnly(2026, 1, 6))],
            DeclarativeUnmappedInstrumentPolicy.Refuse, diagnostics)!;
        var candidates = new[]
        {
            Candidate("mapped", 1) with { InstrumentMap = refuseUnmapped },
            Candidate("pass-through", 2) with { InstrumentMap = DeclarativeInstrumentMap.PassThrough },
        };

        var aapl = HistoricalSourceResolver.Resolve(new HistoricalSourceRequirement("AAPL", From, To, null, null), candidates);
        var meta = HistoricalSourceResolver.Resolve(new HistoricalSourceRequirement("META", From, To, null, null), candidates);

        aapl.EligibleInOrder.Should().Equal("pass-through");
        Codes(aapl, "mapped").Should().Contain("instrument-unresolved");
        meta.EligibleInOrder.Should().Equal("mapped", "pass-through");
        Codes(meta, "mapped").Should().Contain("instrument-partially-mapped");
        meta.Evaluations.First(e => e.SourceId == "mapped").Instrument!.Unresolved.Should().ContainSingle();
    }

    private static IReadOnlyList<string> Codes(HistoricalSourceDecision decision, string sourceId)
        => decision.Evaluations.Single(e => e.SourceId == sourceId).Findings.Select(f => f.Code).ToArray();

    private sealed class FixedProvider(string name, int priority, IReadOnlyList<HistoricalBar> bars, bool hang = false) : IHistoricalDataProvider
    {
        public string Name => name;
        public string DisplayName => name;
        public string Description => "synthetic";
        public int Priority => priority;

        public async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
        {
            if (hang)
                await Task.Delay(Timeout.Infinite, ct);
            return bars;
        }
    }
}
