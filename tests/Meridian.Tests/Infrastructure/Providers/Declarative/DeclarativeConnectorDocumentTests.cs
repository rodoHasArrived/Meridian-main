using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.ProviderSdk.Declarative;
using Xunit;
using static Meridian.Tests.Infrastructure.Providers.Declarative.DeclarativeConnectorFixtures;

namespace Meridian.Tests.Infrastructure.Providers.Declarative;

/// <summary>Validation, security and export rules for shareable connector definitions.</summary>
public sealed class DeclarativeConnectorDocumentTests
{
    [Fact]
    public void ValidDefinition_ProducesTypedSpecWithDeclaredFinancialSemantics()
    {
        var result = DeclarativeConnectorDocument.Parse(AcmeDefinition);

        result.Diagnostics.Should().BeEmpty();
        result.IsValid.Should().BeTrue();
        var spec = result.Spec!;
        spec.ConnectorId.Should().Be("acme-prices");
        spec.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        spec.Currency.Should().Be("USD");
        spec.AuthenticationType.Should().Be(DeclarativeAuthenticationType.Bearer);
        spec.SecretReference.Should().Be("acme-api-key");
        spec.RateLimitScope.Should().Be(DeclarativeRateLimitScope.Credential);
        spec.HistoricalBars!.MaxPages.Should().Be(5);
        spec.Revision.Should().StartWith("sha256:").And.HaveLength("sha256:".Length + 64);
    }

    [Theory]
    [InlineData("gbp", "GBP")]
    [InlineData("GBp", "GBX")]
    [InlineData("GBX", "GBX")]
    public void DeclaredPence_AreNeverReadAsPounds(string declared, string expected)
        => DeclarativeConnectorDocument.Parse(Edit("historicalBars.semantics", "currency", declared))
            .Spec!.Currency.Should().Be(expected);

    public static TheoryData<string, string, object?, string> MaliciousOrInvalidEdits => new()
    {
        // path, property, value, expected diagnostic code
        { "", "baseUrl", "http://api.acme.example", "insecure-scheme" },
        { "", "baseUrl", "https://user:pass@api.acme.example", "embedded-credential" },
        { "", "baseUrl", "https://10.0.0.5", "private-network" },
        { "", "baseUrl", "https://169.254.169.254", "private-network" },
        { "", "baseUrl", "https://localhost:8443", "private-network" },
        { "", "baseUrl", "https://api.acme.example/?key=abc", "invalid-url" },
        { "", "connectorId", "alpaca", "reserved-identifier" },
        { "", "connectorId", "polygon-io", "reserved-identifier" },
        { "", "connectorId", "Bad ID", "invalid-identifier" },
        { "", "transport", "websocket", "unsupported-transport" },
        { "", "schemaVersion", 2, "unsupported-schema-version" },
        { "authentication", "secretReference", "sk_live_ABCDEF/123==", "invalid-secret-reference" },
        { "authentication", "type", "header", "invalid-name" },
        { "historicalBars", "method", "POST", "unsupported-value" },
        { "historicalBars", "path", "/v1/../admin/{{symbol}}", "invalid-path" },
        { "historicalBars", "path", "//evil.example/{{symbol}}", "invalid-path" },
        { "historicalBars", "path", "/v1/{{symbol}}?x=1", "invalid-path" },
        { "historicalBars", "path", "/v1/{{accountNumber}}", "unknown-placeholder" },
        { "historicalBars", "rowsPath", "$..data[*]", "invalid-path" },
        { "historicalBars.semantics", "priceBasis", "unknown", "undeclared-price-basis" },
        { "historicalBars.semantics", "priceBasis", null, "undeclared-price-basis" },
        { "historicalBars.semantics", "interval", "1m", "unsupported-value" },
        { "historicalBars.semantics", "currency", "dollars", "required" },
        { "historicalBars.semantics", "currency", "ZAc", "unsupported-minor-unit" },
        { "historicalBars.semantics", "currency", "ZAr", "unsupported-minor-unit" },
        { "historicalBars.semantics", "currency", "ILA", "unsupported-minor-unit" },
        { "historicalBars.semantics", "timestampMeaning", "unixSeconds", "required" },
        { "historicalBars.fields", "volume", null, "required" },
        { "rateLimit", "maxConcurrentRequests", 500, "out-of-range" },
        { "", "maxResponseBytes", 1_000_000_000, "out-of-range" },
        { "", "timeoutSeconds", 120, "out-of-range" },
    };

    [Theory]
    [MemberData(nameof(MaliciousOrInvalidEdits))]
    public void InvalidOrMaliciousDefinition_IsRejectedWithActionableDiagnostic(string parent, string property, object? value, string code)
    {
        var json = Edit(parent, property, value);

        var result = DeclarativeConnectorDocument.Parse(json);

        result.IsValid.Should().BeFalse();
        result.Spec.Should().BeNull();
        result.Diagnostics.Should().Contain(d => d.Code == code, "editing {0}.{1} must be refused", parent, property);
        result.Diagnostics.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Message) && !string.IsNullOrWhiteSpace(d.Path));
    }

    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData("GBX", "GBX")]
    [InlineData("gbp", "GBP")]
    public void DeclaredCurrency_IsReadBeforeItsCaseIsFolded(string stated, string expected)
    {
        // Upper-casing "GBp" published every pence bar as pounds, a hundred times too large.
        var result = DeclarativeConnectorDocument.Parse(Edit("historicalBars.semantics", "currency", stated));

        result.IsValid.Should().BeTrue();
        result.Spec!.Currency.Should().Be(expected);
    }

    [Theory]
    [InlineData("ZAr")]
    [InlineData("ZAc")]
    [InlineData("ILA")]
    [InlineData("USd")]
    public void DeclaredMinorUnitWithoutACode_IsRefusedWithTheReason(string stated)
    {
        var result = DeclarativeConnectorDocument.Parse(Edit("historicalBars.semantics", "currency", stated));

        result.IsValid.Should().BeFalse();
        var diagnostic = result.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Code.Should().Be("unsupported-minor-unit");
        diagnostic.Path.Should().Be("historicalBars.semantics.currency");
        diagnostic.Message.Should().Contain(stated).And.Contain("minor unit");
    }

    [Fact]
    public void ForbiddenHeaderName_CannotCarryTheSecret()
    {
        var json = Edit("authentication", "type", "header");
        json = EditJson(json, "authentication", "name", "Host");

        DeclarativeConnectorDocument.Parse(json).Diagnostics.Should().Contain(d => d.Code == "forbidden-header");
    }

    [Theory]
    [InlineData("submitOrders")]
    [InlineData("transferFunds")]
    [InlineData("apiKey")]
    public void UndeclaredCapabilityOrInlineSecretProperty_IsRejectedNotIgnored(string property)
    {
        var node = JsonNode.Parse(AcmeDefinition)!.AsObject();
        node[property] = new JsonObject { ["method"] = "POST", ["path"] = "/orders" };

        var result = DeclarativeConnectorDocument.Parse(node.ToJsonString());

        result.IsValid.Should().BeFalse();
        result.Diagnostics.Should().ContainSingle(d => d.Code == "malformed-document")
            .Which.Message.Should().Contain(property);
    }

    [Fact]
    public void LoopbackHttp_RequiresOperatorPrivateNetworkPermission()
    {
        var json = Edit("", "baseUrl", "http://127.0.0.1:5005");

        DeclarativeConnectorDocument.Parse(json).IsValid.Should().BeFalse();
        DeclarativeConnectorDocument.Parse(json, new DeclarativeConnectorValidationOptions(AllowPrivateNetwork: true))
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public void Export_ContainsSecretReferenceOnly_AndRoundTripsToTheSameRevision()
    {
        var parsed = DeclarativeConnectorDocument.Parse(AcmeDefinition);

        var exported = DeclarativeConnectorDocument.Export(parsed.Definition!);
        var reparsed = DeclarativeConnectorDocument.Parse(exported);

        exported.Should().Contain("\"secretReference\": \"acme-api-key\"");
        exported.Should().NotContainAny("Bearer ", "password", "token\":");
        reparsed.Spec!.Revision.Should().Be(parsed.Spec!.Revision);
    }

    [Fact]
    public void ChangingAnyMapping_ChangesTheRevision()
    {
        var original = DeclarativeConnectorDocument.Parse(AcmeDefinition).Spec!.Revision;
        var changed = DeclarativeConnectorDocument.Parse(Edit("historicalBars.fields", "close", "$.adjClose")).Spec!.Revision;

        changed.Should().NotBe(original);
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("2606:4700::1111", false)]
    public void NetworkPolicy_ClassifiesPrivateAndLocalAddresses(string address, bool isPrivate)
        => DeclarativeNetworkPolicy.IsPrivateOrLocal(IPAddress.Parse(address)).Should().Be(isPrivate);

    [Theory]
    [InlineData("$", true)]
    [InlineData("$.data", true)]
    [InlineData("$.result[0].bars", true)]
    [InlineData("$.a-b.c_d", true)]
    [InlineData("$[0][\"AVG.INTWO\"].v", true)]
    [InlineData("$[\"\"]", false)]
    [InlineData("$[\".name\"]", false)]
    [InlineData("$[\"name.\"]", false)]
    [InlineData("$[\"a..b\"]", false)]
    [InlineData("$[\"*\"]", false)]
    [InlineData("$[\"a.b\"", false)]
    [InlineData("$[\"a.b]", false)]
    [InlineData("$[\"a.b\",\"c\"]", false)]
    [InlineData("$[\"a\\.b\"]", false)]
    [InlineData("$.a.b.c.d.e.f.g.h.i.j.k.l.m.n.o.p[\"a.b\"]", false)]
    [InlineData("data", false)]
    [InlineData("$.data[*]", false)]
    [InlineData("$..close", false)]
    [InlineData("$.data[?(@.x)]", false)]
    public void JsonPath_AcceptsOnlyTheConstrainedSubset(string path, bool valid)
        => DeclarativeJsonPath.TryParse(path, out _, out _).Should().Be(valid);

    [Fact]
    public void JsonPath_QuotedMemberNeverFallsBackToNestedNames()
    {
        using var row = System.Text.Json.JsonDocument.Parse("""{"AVG":{"INTWO":17}}""");
        DeclarativeJsonPath.Parse("$[\"AVG.INTWO\"]").TryRead(row.RootElement, out _).Should().BeFalse();
        DeclarativeJsonPath.Parse("$.AVG.INTWO").TryRead(row.RootElement, out var value).Should().BeTrue();
        value.GetInt32().Should().Be(17);
    }

    [Theory]
    [InlineData("bank-of-canada-corra.json")]
    [InlineData("example-rest-daily-bars.json")]
    [InlineData("example-rest-fx-fixings.json")]
    [InlineData("example-rest-rate-fixings.json")]
    public void ShippedExampleDefinition_IsValid(string file)
    {
        var result = DeclarativeConnectorDocument.Parse(File.ReadAllText(ShippedDefinitionPath(file)));

        result.Diagnostics.Should().BeEmpty();
    }

    private static string Edit(string parent, string property, object? value) => EditJson(AcmeDefinition, parent, property, value);

    private static string EditJson(string json, string parent, string property, object? value)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        var target = root;
        if (parent.Length > 0)
        {
            foreach (var part in parent.Split('.'))
                target = target[part]!.AsObject();
        }

        target[property] = value switch
        {
            null => null,
            string s => JsonValue.Create(s),
            int i => JsonValue.Create(i),
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };
        return root.ToJsonString();
    }
}
