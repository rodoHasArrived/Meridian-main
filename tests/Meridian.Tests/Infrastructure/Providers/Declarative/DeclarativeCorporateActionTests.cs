using System.Net;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Declarative;
using Meridian.ProviderSdk.Declarative;
using Meridian.Storage.Integrations;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>
/// A previously unknown provider supplies corporate actions through configuration only: the
/// definition declares type codes, dates, amounts, ratios and currency; Meridian admits only what
/// the definition explains, withholds incomplete or contradictory histories, and stages the
/// observations in Security Master without provider-specific code or accounting authority.
/// </summary>
public sealed class DeclarativeCorporateActionTests : IDisposable
{
    private const string Secret = "synthetic-secret-value-ca01";
    private static readonly Guid SecurityId = Guid.Parse("6f1c1f9e-6a0a-4d55-9f3c-2a8f7f0b9c11");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 9, 1, 22, 0, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-declarative-ca", Guid.NewGuid().ToString("N"));

    public const string ActionsDefinition = """
        {
          "schemaVersion": 1,
          "connectorId": "acme-prices",
          "displayName": "Acme Prices",
          "connectorVersion": "2.0.0",
          "transport": "rest",
          "baseUrl": "https://api.acme.example",
          "authentication": { "type": "bearer", "secretReference": "acme-api-key" },
          "rateLimit": { "requests": 1000, "windowSeconds": 60, "maxConcurrentRequests": 4 },
          "historicalBars": {
            "path": "/v1/prices/{{symbol}}",
            "query": { "start": "{{startDate}}", "end": "{{endDate}}" },
            "rowsPath": "$.data",
            "fields": { "date": "$.date", "open": "$.o", "high": "$.h", "low": "$.l", "close": "$.c", "volume": "$.v" },
            "semantics": { "priceBasis": "raw", "interval": "daily", "timestampMeaning": "sessionDate", "currency": "USD", "markets": ["US"] }
          },
          "corporateActions": {
            "path": "/v1/actions/{{symbol}}",
            "query": { "from": "{{startDate}}", "to": "{{endDate}}" },
            "rowsPath": "$.events",
            "fields": {
              "type": "$.kind", "exDate": "$.ex", "recordDate": "$.record", "payableDate": "$.pay",
              "cashAmount": "$.cash", "splitNewShares": "$.new", "splitOldShares": "$.old",
              "eventId": "$.id", "eventVersion": "$.rev", "symbol": "$.ticker"
            },
            "types": { "cashDividend": ["CD"], "split": ["FS", "RS"] },
            "pagination": { "type": "cursor", "cursorPath": "$.next", "cursorParameter": "page", "maxPages": 3 },
            "semantics": { "currency": "USD", "historyStart": "2020-01-01" }
          }
        }
        """;

    public DeclarativeCorporateActionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static string Event(string kind, string ex, string? cash = null, string? newShares = null, string? oldShares = null,
        string id = "e1", string rev = "1", string ticker = "ACME", string? record = null, string? pay = null)
    {
        var parts = new List<string> { $"\"kind\":\"{kind}\"", $"\"ex\":\"{ex}\"", $"\"id\":\"{id}\"", $"\"rev\":\"{rev}\"", $"\"ticker\":\"{ticker}\"" };
        if (cash is not null)
            parts.Add($"\"cash\":{cash}");
        if (newShares is not null)
            parts.Add($"\"new\":{newShares}");
        if (oldShares is not null)
            parts.Add($"\"old\":{oldShares}");
        if (record is not null)
            parts.Add($"\"record\":\"{record}\"");
        if (pay is not null)
            parts.Add($"\"pay\":\"{pay}\"");
        return "{" + string.Join(",", parts) + "}";
    }

    private static string Events(string? next, params string[] rows)
        => $$"""{"events":[{{string.Join(",", rows)}}],"next":{{(next is null ? "null" : $"\"{next}\"")}}}""";

    private DeclarativeHistoricalDataProvider Activate(StubHandler handler, string id = "acme-ca", string definition = ActionsDefinition,
        IDeclarativeConnectorEvidenceStore? store = null, DeclarativeInstrumentMappingConfig[]? windows = null, int? priority = null)
    {
        var runtime = new DeclarativeConnectorRuntime(new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = Secret }),
            _ => handler, timeProvider: _clock, enableResilience: false, evidence: store);
        var instance = Instance(id);
        var report = runtime.Discover([instance with { InstrumentMap = windows ?? [], Priority = priority ?? instance.Priority }], Definitions(("acme.json", definition)));
        report.Failures.Should().BeEmpty();
        return runtime.Activate(report.Instances.Single(), out var failure)!.Also(_ => failure.Should().BeNull());
    }

    [Fact]
    public void Definition_WithCorporateActions_ParsesTypedCapabilityAndDefaultsLineageToConnector()
    {
        var parsed = DeclarativeConnectorDocument.Parse(ActionsDefinition);

        parsed.Diagnostics.Should().BeEmpty();
        var actions = parsed.Spec!.CorporateActions!;
        actions.CashDividendCodes.Should().BeEquivalentTo("CD");
        actions.SplitCodes.Should().BeEquivalentTo("FS", "RS");
        actions.HistoryStart.Should().Be(new DateOnly(2020, 1, 1));
        actions.Currency.Should().Be("USD");
        parsed.Spec.UpstreamLineage.Should().Be("acme-prices");
        DeclarativeConnectorDocument.Export(parsed.Definition!).Should().NotContain(Secret);
    }

    [Fact]
    public void Definition_WithoutCorporateActions_KeepsItsRevision()
    {
        // Existing definitions must not change identity because the schema gained an optional capability.
        var parsed = DeclarativeConnectorDocument.Parse(AcmeDefinition);
        parsed.Spec!.CorporateActions.Should().BeNull();
        DeclarativeConnectorDocument.Export(parsed.Definition!).Should().NotContain("corporateActions").And.NotContain("upstreamLineage");
    }

    [Theory]
    [InlineData("\"types\": { \"cashDividend\": [\"CD\"], \"split\": [\"FS\", \"RS\"] }", "\"types\": {}", "corporateActions.types", "required")]
    [InlineData("\"types\": { \"cashDividend\": [\"CD\"], \"split\": [\"FS\", \"RS\"] }", "\"types\": { \"cashDividend\": [\"X\"], \"split\": [\"x\"] }", "corporateActions.types", "ambiguous-type-code")]
    [InlineData("\"semantics\": { \"currency\": \"USD\", \"historyStart\": \"2020-01-01\" }", "\"semantics\": { \"historyStart\": \"2020-01-01\" }", "corporateActions.semantics.currency", "required")]
    [InlineData("\"semantics\": { \"currency\": \"USD\", \"historyStart\": \"2020-01-01\" }", "\"semantics\": { \"currency\": \"ZAr\", \"historyStart\": \"2020-01-01\" }", "corporateActions.semantics.currency", "unsupported-minor-unit")]
    [InlineData("\"semantics\": { \"currency\": \"USD\", \"historyStart\": \"2020-01-01\" }", "\"semantics\": { \"currency\": \"USD\" }", "corporateActions.semantics.historyStart", "required")]
    [InlineData("\"splitOldShares\": \"$.old\",", "\"splitOldShares\": \"$.old\", \"splitFactor\": \"$.f\",", "corporateActions.fields.splitFactor", "ambiguous-split-ratio")]
    [InlineData("\"path\": \"/v1/actions/{{symbol}}\"", "\"path\": \"/v1/actions/{{account}}\"", "corporateActions.path", "unknown-placeholder")]
    [InlineData("\"path\": \"/v1/actions/{{symbol}}\"", "\"method\": \"POST\", \"path\": \"/v1/actions/{{symbol}}\"", "corporateActions.method", "unsupported-value")]
    [InlineData("\"connectorVersion\": \"2.0.0\"", "\"connectorVersion\": \"2.0.0\", \"upstreamLineage\": \"Not Valid\"", "upstreamLineage", "invalid-identifier")]
    public void Definition_RejectsUnexplainedCorporateActionSemantics(string find, string replace, string path, string code)
    {
        var parsed = DeclarativeConnectorDocument.Parse(ActionsDefinition.Replace(find, replace, StringComparison.Ordinal));

        parsed.IsValid.Should().BeFalse();
        parsed.Diagnostics.Should().Contain(d => d.Path == path && d.Code == code);
    }

    [Fact]
    public void Definition_CannotDeclareAConsequentialOperationInsideTheCapability()
    {
        var parsed = DeclarativeConnectorDocument.Parse(ActionsDefinition.Replace(
            "\"rowsPath\": \"$.events\"", "\"rowsPath\": \"$.events\", \"electDividendReinvestment\": true", StringComparison.Ordinal));

        parsed.IsValid.Should().BeFalse();
        parsed.Diagnostics.Single().Code.Should().Be("malformed-document");
    }

    [Fact]
    public async Task Fetch_AdmitsDividendsSplitsAndReverseSplitsWithProvenance()
    {
        var handler = StubHandler.Json(Events(null,
            Event("CD", "2026-02-07", cash: "0.24", id: "div-1", record: "2026-02-09", pay: "2026-02-20"),
            Event("FS", "2025-06-02", newShares: "4", oldShares: "1", id: "split-1"),
            Event("RS", "2024-03-01", newShares: "1", oldShares: "8", id: "rsplit-1"),
            Event("CD", "2026-02-07", cash: "0.24", id: "div-1", record: "2026-02-09", pay: "2026-02-20"),
            Event("MERGER", "2023-05-01", id: "m-1")));
        var provider = Activate(handler);

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Complete, string.Join(",", result.Failures.Select(f => f.Code)));
        result.Actions.Select(a => (a.ActionType, a.ExDate)).Should().Equal(
            (CorporateActionEventTypes.ReverseStockSplit, new DateOnly(2024, 3, 1)),
            (CorporateActionEventTypes.StockSplit, new DateOnly(2025, 6, 2)),
            (CorporateActionEventTypes.Dividend, new DateOnly(2026, 2, 7)));
        var dividend = result.Actions[2];
        dividend.Amount.Should().Be(0.24m);
        dividend.Currency.Should().Be("USD");
        dividend.RecordDate.Should().Be(new DateOnly(2026, 2, 9));
        dividend.PayableDate.Should().Be(new DateOnly(2026, 2, 20));
        dividend.SourceProvider.Should().Be("acme-ca");
        dividend.SourceEventId.Should().Be("div-1");
        dividend.SourceEventVersion.Should().Be("1");
        dividend.EvidenceHash.Should().StartWith("sha256:");
        dividend.EvidenceReference.Should().Be("declarative:acme-ca");
        dividend.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
        result.Actions[1].SplitFromFactor.Should().Be(1m);
        result.Actions[1].SplitToFactor.Should().Be(4m);
        result.Actions[0].SplitFromFactor.Should().Be(8m);
        result.Actions[0].SplitToFactor.Should().Be(1m);

        result.Coverage!.Start.Should().Be(new DateOnly(2020, 1, 1));
        result.Coverage.End.Should().Be(new DateOnly(2026, 9, 1));
        result.Coverage.Types.Should().ContainEquivalentOf(new CorporateActionTypeCoverage("cash-dividend", CorporateActionTypeCoverageStatus.Complete, 1));
        result.Coverage.Types.Should().ContainEquivalentOf(new CorporateActionTypeCoverage("split", CorporateActionTypeCoverageStatus.Complete, 2));
        result.Coverage.Types.Should().Contain(t => t.ProviderEventType == "MERGER" && t.Status == CorporateActionTypeCoverageStatus.NotRequested && t.Observations == 1);

        var request = handler.Requests.Single();
        request.Uri.AbsolutePath.Should().Be("/v1/actions/ACME");
        request.Uri.Query.Should().Be("?from=2020-01-01&to=2026-09-01");
        request.Authorization.Should().Be($"Bearer {Secret}");
    }

    [Fact]
    public async Task Fetch_DeclaredPence_StaysPence()
    {
        // A definition that says "GBp" for every amount published 12.5 pence as 12.50 pounds.
        var definition = ActionsDefinition.Replace("\"semantics\": { \"currency\": \"USD\", \"historyStart\"", "\"semantics\": { \"currency\": \"GBp\", \"historyStart\"", StringComparison.Ordinal);

        var result = await Activate(StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "12.5", id: "div-1"))), definition: definition)
            .FetchCorporateActionsAsync("ACME", SecurityId);

        var dividend = result.Actions.Should().ContainSingle().Subject;
        dividend.Currency.Should().Be("GBX");
        dividend.Amount.Should().Be(12.5m);
    }

    [Theory]
    [InlineData("GBP", "GBP")]
    [InlineData("GBp", "GBX")]
    [InlineData("ZAr", null)]
    public async Task Fetch_MappedMinorUnitCurrency_IsKeptOrWithheld(string stated, string? expected)
    {
        var definition = ActionsDefinition.Replace("\"cashAmount\": \"$.cash\"", "\"cashAmount\": \"$.cash\", \"currency\": \"$.ccy\"", StringComparison.Ordinal);
        var row = Event("CD", "2026-02-07", cash: "12.5", id: "div-1").Replace("{", $"{{\"ccy\":\"{stated}\",", StringComparison.Ordinal);

        var result = await Activate(StubHandler.Json(Events(null, row)), definition: definition).FetchCorporateActionsAsync("ACME", SecurityId);

        if (expected is null)
        {
            result.IsComplete.Should().BeFalse();
            result.Failures.Should().Contain(failure => failure.Code == "currency-unsupported");
            result.Observations.Should().BeEmpty();
            return;
        }

        result.IsComplete.Should().BeTrue();
        var dividend = result.Actions.Should().ContainSingle().Subject;
        dividend.Currency.Should().Be(expected);
        dividend.Amount.Should().Be(12.5m);
    }

    [Fact]
    public async Task Fetch_CurrencyDeclaredAsPence_NeverLabelsTheAmountPounds()
    {
        // 12.5 pence declared as "GBp" was returned as GBP 12.50, a hundred times too large.
        var definition = ActionsDefinition.Replace("\"currency\": \"USD\", \"historyStart\"", "\"currency\": \"GBp\", \"historyStart\"", StringComparison.Ordinal);

        var result = await Activate(StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "12.5", id: "div-1"))), definition: definition)
            .FetchCorporateActionsAsync("ACME", SecurityId);

        var dividend = result.Actions.Should().ContainSingle().Subject;
        dividend.Currency.Should().Be("GBX");
        dividend.Amount.Should().Be(12.5m);
    }

    [Theory]
    [InlineData("ZAc")]
    [InlineData("ZAr")]
    [InlineData("ILA")]
    public void DeclaredMinorUnitWithoutAnAcceptedCode_IsRefused(string declared)
    {
        var definition = ActionsDefinition.Replace("\"currency\": \"USD\", \"historyStart\"", $"\"currency\": \"{declared}\", \"historyStart\"", StringComparison.Ordinal);

        var result = DeclarativeConnectorDocument.Parse(definition);

        result.IsValid.Should().BeFalse();
        result.Diagnostics.Should().ContainSingle(item =>
            item.Path == "corporateActions.semantics.currency" && item.Code == "unsupported-minor-unit");
    }

    [Theory]
    [InlineData("""{"kind":"CD","ex":"2026-02-07","id":"d","rev":"1","ticker":"ACME"}""", "missing-field")]
    [InlineData("""{"kind":"CD","ex":"2026-02-07","cash":null,"id":"d","rev":"1","ticker":"ACME"}""", "missing-field")]
    [InlineData("""{"kind":"CD","ex":"2026-02-07","cash":-0.1,"id":"d","rev":"1","ticker":"ACME"}""", "invalid-record")]
    [InlineData("""{"kind":"CD","ex":"2026-02-07","cash":"abc","id":"d","rev":"1","ticker":"ACME"}""", "invalid-record")]
    [InlineData("""{"kind":"CD","ex":"07/02/2026","cash":0.2,"id":"d","rev":"1","ticker":"ACME"}""", "invalid-record")]
    [InlineData("""{"kind":"FS","ex":"2026-02-07","new":0,"old":1,"id":"s","rev":"1","ticker":"ACME"}""", "invalid-record")]
    [InlineData("""{"kind":"FS","ex":"2026-02-07","new":2,"id":"s","rev":"1","ticker":"ACME"}""", "invalid-record")]
    [InlineData("""{"kind":"CD","ex":"2026-02-07","cash":0.2,"id":"d","rev":"1","ticker":"OTHER"}""", "instrument-mismatch")]
    [InlineData("""{"ex":"2026-02-07","cash":0.2,"id":"d","rev":"1","ticker":"ACME"}""", "missing-field")]
    public async Task Fetch_WithholdsHistoryWhenARowCannotBeExplained(string row, string code)
    {
        var provider = Activate(StubHandler.Json(Events(null, row, Event("FS", "2025-06-02", newShares: "2", oldShares: "1", id: "ok"))));

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Partial);
        result.IsComplete.Should().BeFalse();
        result.Observations.Should().BeEmpty("only complete histories are eligible for ingestion");
        result.Failures.Should().Contain(f => f.Code == code);
    }

    [Fact]
    public async Task Fetch_ZeroDividendAndOneForOneSplitDeclareNoEvent()
    {
        var provider = Activate(StubHandler.Json(Events(null,
            Event("CD", "2026-02-07", cash: "0", id: "zero"),
            Event("FS", "2025-06-02", newShares: "3", oldShares: "3", id: "neutral"))));

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Complete);
        result.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task Fetch_ConflictingStatementsOfOneEventAreNotAdmitted_ButAmendmentsAreRetained()
    {
        var conflicting = Activate(StubHandler.Json(Events(null,
            Event("CD", "2026-02-07", cash: "0.24", id: "div-1"),
            Event("CD", "2026-02-07", cash: "0.25", id: "div-1"))));
        var conflict = await conflicting.FetchCorporateActionsAsync("ACME", SecurityId);
        conflict.Status.Should().Be(CorporateActionFetchStatus.Partial);
        conflict.Failures.Should().ContainSingle(f => f.Code == "conflicting-observation" && f.Scope == "cash-dividend");
        conflict.Actions.Should().BeEmpty();

        var amended = Activate(StubHandler.Json(Events(null,
            Event("CD", "2026-02-07", cash: "0.24", id: "div-1", rev: "1"),
            Event("CD", "2026-02-07", cash: "0.25", id: "div-1", rev: "2"))), id: "acme-ca-2");
        var revision = await amended.FetchCorporateActionsAsync("ACME", SecurityId);
        revision.Status.Should().Be(CorporateActionFetchStatus.Complete);
        revision.Actions.Select(a => (a.SourceEventVersion, a.Amount)).Should().BeEquivalentTo(new[] { ("1", (decimal?)0.24m), ("2", (decimal?)0.25m) });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fetch_NeutralAndPositiveStatementsOfOneEventConflict(bool dividend)
    {
        var neutral = dividend ? Event("CD", "2026-02-07", cash: "0") : Event("FS", "2026-02-07", newShares: "1", oldShares: "1");
        var action = dividend ? Event("CD", "2026-02-07", cash: "0.25") : Event("FS", "2026-02-07", newShares: "2", oldShares: "1");
        var provider = Activate(StubHandler.Json(Events(null, neutral, action)));

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Partial);
        result.Failures.Should().ContainSingle(f => f.Code == "conflicting-observation");
        result.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task Fetch_MissingNativeIds_HasStableDistinctIdentitiesAndRowEvidence()
    {
        const string first = """{"kind":"CD","ex":"2026-02-07","cash":0.24,"ticker":"ACME"}""";
        const string second = """{"kind":"CD","ex":"2026-03-07","cash":0.24,"ticker":"ACME"}""";
        var calls = 0;
        var provider = Activate(new StubHandler(_ => StubHandler.Ok(
            ++calls == 1 ? Events(null, first) : Events(null, second, first))));

        var initial = (await provider.FetchCorporateActionsAsync("ACME", SecurityId)).Actions.Single();
        var history = (await provider.FetchCorporateActionsAsync("ACME", SecurityId)).Actions;

        initial.SourceEventId.Should().StartWith("synthetic-");
        history.Select(x => x.SourceEventId).Should().HaveCount(2).And.OnlyHaveUniqueItems();
        history.Single(x => x.SourceEventId == initial.SourceEventId).EvidenceHash.Should().Be(initial.EvidenceHash);
        history.Select(x => x.EvidenceHash).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Fetch_SameIdentityAndVersionOnDifferentDates_WithholdsTheConflict()
    {
        var provider = Activate(StubHandler.Json(Events(null,
            Event("CD", "2026-02-07", cash: "0.24"), Event("CD", "2026-03-07", cash: "0.24"))));

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Actions.Should().BeEmpty();
        result.Failures.Should().ContainSingle(f => f.Code == "conflicting-observation");
    }

    [Fact]
    public async Task Fetch_OrphanVersion_CannotIdentifyAnEvent()
    {
        var provider = Activate(StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "0.24", id: ""))));

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Actions.Should().BeEmpty();
        result.Status.Should().Be(CorporateActionFetchStatus.Partial);
    }

    [Fact]
    public async Task Fetch_EnforcesOnePageBudgetAcrossIdentifierWindows()
    {
        var pages = 0;
        var provider = Activate(new StubHandler(_ => StubHandler.Ok(Events(++pages % 2 == 1 ? "next" : null))),
            windows: [new("ACME", "OLD", null, "2025-01-01"), new("ACME", "ACME", "2025-01-02", null)]);

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Incomplete);
        result.Observations.Should().BeEmpty();
        pages.Should().Be(3);
    }

    [Fact]
    public async Task Fetch_FollowsCursorAndReportsIncompleteWhenPagesRunOut()
    {
        var pages = 0;
        var endless = Activate(new StubHandler(_ => StubHandler.Ok(Events($"p{++pages}", Event("CD", $"2026-02-0{pages}", cash: "0.1", id: $"d{pages}")))));

        var result = await endless.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Incomplete);
        result.Observations.Should().BeEmpty();
        pages.Should().Be(3, "the definition bounds the fetch at maxPages");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.TooManyRequests, "rate-limited")]
    [InlineData(HttpStatusCode.BadGateway, "transport-error")]
    [InlineData(HttpStatusCode.Redirect, "invalid-response")]
    public async Task Fetch_TransportFailuresAreExplicitAndNeverEmptyHistories(HttpStatusCode status, string code)
    {
        var provider = Activate(new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("{}") }));

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Failed);
        result.Failures.Single().Code.Should().Be(code);
        result.Reason.Should().BeNull();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"rows":[]}""")]
    public async Task Fetch_MalformedResponsesFailExplicitly(string body)
    {
        var result = await Activate(StubHandler.Json(body)).FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Failed);
        result.Failures.Single().Code.Should().Be("invalid-response");
    }

    [Fact]
    public async Task Fetch_CallerCancellationIsRethrown()
    {
        using var cts = new CancellationTokenSource();
        var provider = Activate(new StubHandler(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return StubHandler.Ok("{}");
        }));

        var act = () => provider.FetchCorporateActionsAsync("ACME", SecurityId, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Fetch_UnmappedInstrumentUnderRefusePolicyIsUnresolvedAndSendsNothing()
    {
        var handler = StubHandler.Json(Events(null));
        var runtime = new DeclarativeConnectorRuntime(new DictionarySecretResolver(new Dictionary<string, string> { ["acme-api-key"] = Secret }),
            _ => handler, timeProvider: _clock, enableResilience: false);
        var report = runtime.Discover([Instance("acme-ca") with { UnmappedInstruments = "refuse" }], Definitions(("acme.json", ActionsDefinition)));
        var provider = runtime.Activate(report.Instances.Single(), out _)!;

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        result.Status.Should().Be(CorporateActionFetchStatus.Unavailable);
        result.Failures.Single().Code.Should().Be("unresolved-instrument");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Fetch_InstanceWithoutCapabilityIsUnavailable()
    {
        var runtime = Runtime(StubHandler.Json("{}"), ("acme-api-key", Secret));
        var report = runtime.Discover([Instance("acme-bars")], Definitions(("acme.json", AcmeDefinition)));
        var provider = runtime.Activate(report.Instances.Single(), out _)!;

        provider.SupportsCorporateActions.Should().BeFalse();
        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);
        result.Status.Should().Be(CorporateActionFetchStatus.Unavailable);
    }

    [Fact]
    public async Task Fetch_PriorityChange_PreservesReplayIdentityAndRecordsNewCoverage()
    {
        var body = Events(null, Event("CD", "2026-02-07", cash: "0.24"));
        var before = await Activate(StubHandler.Json(body), priority: 40).FetchCorporateActionsAsync("ACME", SecurityId);
        var after = await Activate(StubHandler.Json(body), priority: 70).FetchCorporateActionsAsync("ACME", SecurityId);

        after.Coverage!.DataQuality.Should().NotBe(before.Coverage!.DataQuality);
        var first = before.Actions.Single();
        var replay = after.Actions.Single();
        replay.SourceEventId.Should().Be(first.SourceEventId);
        replay.SourceEventVersion.Should().Be(first.SourceEventVersion);
        replay.EvidenceReference.Should().Be(first.EvidenceReference);
        replay.EvidenceHash.Should().Be(first.EvidenceHash);
    }

    [Fact]
    public async Task Fetch_RetainsTheConfigurationRevisionNamedByCoverage()
    {
        var store = new FileDeclarativeConnectorEvidenceStore(_root);
        var provider = Activate(StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "0.24"))), store: store);

        var result = await provider.FetchCorporateActionsAsync("ACME", SecurityId);

        var revisions = await new FileDeclarativeConnectorEvidenceStore(_root).GetRevisionsAsync("acme-ca");
        var revision = revisions.Should().ContainSingle().Subject;
        result.Coverage!.DataQuality.Should().Be("declarative:acme-ca@" + revision.InstanceRevision);
        revision.Definition.Should().Contain("corporateActions").And.NotContain(Secret);
    }

    [Fact]
    public async Task Adapter_UnactivatedInstanceIsExplicit_AndOtherInstancesKeepWorking()
    {
        var handler = StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "0.24")));
        var active = Activate(handler);
        var working = new DeclarativeCorporateActionProvider("acme-ca", "acme-prices", () => active);
        var missing = new DeclarativeCorporateActionProvider("acme-ca-sandbox", "acme-prices", () => null);
        var impostor = new DeclarativeCorporateActionProvider("acme-other", "acme-prices", () => active);

        (await missing.FetchWithOutcomeAsync("ACME", SecurityId)).Failures.Single().Code.Should().Be("instance-not-activated");
        (await impostor.FetchWithOutcomeAsync("ACME", SecurityId)).Status.Should().Be(CorporateActionFetchStatus.Unavailable,
            "an adapter never serves another instance's observations under its own identity");
        var outcome = await working.FetchWithOutcomeAsync("ACME", SecurityId);
        outcome.Status.Should().Be(CorporateActionFetchStatus.Complete);
        working.ReleaseStatus.Should().Be(CorporateActionProviderReleaseStatusDto.ReviewOnly);
        working.UpstreamLineage.Should().Be("acme-prices");
    }

    [Fact]
    public void Registration_PublishesOnlyInstancesThatDeclareTheCapability()
    {
        var services = new ServiceCollection();
        var config = new AppConfig
        {
            Backfill = new BackfillConfig
            {
                DeclarativeConnectors =
                [
                    Instance("acme-ca", definitionPath: "actions.json"),
                    Instance("acme-ca-sandbox", definitionPath: "actions.json", environment: "sandbox", secretReference: "acme-sandbox-key"),
                    Instance("acme-bars", definitionPath: "acme.json"),
                    Instance("acme-off", definitionPath: "actions.json", enabled: false),
                ]
            }
        };

        var published = ProviderServiceExtensions.AddDeclarativeCorporateActionProviders(services, config,
            readDefinition: Definitions(("actions.json", ActionsDefinition), ("acme.json", AcmeDefinition)));

        published.Should().Equal("acme-ca", "acme-ca-sandbox");
        using var sp = services.BuildServiceProvider();
        var providers = sp.GetServices<ICorporateActionProvider>().ToArray();
        providers.Select(p => p.ProviderId).Should().Equal("acme-ca", "acme-ca-sandbox");
        providers.Should().OnlyContain(p => p.UpstreamLineage == "acme-prices");
    }

    [Fact]
    public async Task SecurityMasterIngest_StagesDeclarativeObservations_AndTwoInstancesOfOneUpstreamAreOneConfirmation()
    {
        var first = Activate(StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "0.24", id: "div-1"))), id: "acme-ca");
        var second = Activate(StubHandler.Json(Events(null, Event("CD", "2026-02-07", cash: "0.24", id: "div-1"))), id: "acme-ca-backup");
        var store = Substitute.For<ISecurityMasterStore>();
        store.LoadActiveAsync(Arg.Any<CancellationToken>()).Returns(new[] { Projection() });
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        eventStore.LoadCorporateActionsAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(Array.Empty<CorporateActionDto>());
        var commands = Substitute.For<ISecurityMasterCorporateActionCommandService>();
        var orchestrator = new CorporateActionIngestOrchestrator(
            [new DeclarativeCorporateActionProvider("acme-ca", first.UpstreamLineage, () => first),
             new DeclarativeCorporateActionProvider("acme-ca-backup", second.UpstreamLineage, () => second)],
            store, eventStore, commands, NullLogger<CorporateActionIngestOrchestrator>.Instance);

        var result = await orchestrator.IngestAsync(new CorporateActionIngestRequest(MinimumSourcesToApply: 2));

        result.Errors.Should().BeEmpty();
        result.Applied.Should().Be(0, "observations from a definition are review-only and never become accounting records by themselves");
        var proposal = result.Proposals.Should().ContainSingle().Subject;
        proposal.AgreeingSources.Should().BeEquivalentTo("acme-ca", "acme-ca-backup");
        proposal.IndependentLineages.Should().Equal("acme-prices");
        proposal.Amount.Should().Be(0.24m);
        await commands.DidNotReceiveWithAnyArgs().AppendAsync(default!, default);
    }

    private static SecurityProjectionRecord Projection()
        => new(
            SecurityId: SecurityId,
            AssetClass: "Equity",
            Status: SecurityStatusDto.Active,
            DisplayName: "Acme Corp",
            Currency: "USD",
            PrimaryIdentifierKind: "Ticker",
            PrimaryIdentifierValue: "ACME",
            CommonTerms: System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone(),
            AssetSpecificTerms: System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone(),
            Provenance: System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone(),
            Version: 1,
            EffectiveFrom: DateTimeOffset.UtcNow.AddYears(-1),
            EffectiveTo: null,
            Identifiers: new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME", true, DateTimeOffset.UtcNow.AddYears(-1), null, null)
            },
            Aliases: Array.Empty<SecurityAliasDto>());
}

internal static class DeclarativeTestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
