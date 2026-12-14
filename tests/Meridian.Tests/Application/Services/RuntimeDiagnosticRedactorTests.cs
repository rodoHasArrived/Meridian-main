using FluentAssertions;
using Meridian.Core.Config;
using Meridian.Core.Diagnostics;
using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed class RuntimeDiagnosticRedactorTests
{
    [Fact]
    public void SanitizeText_RedactsEveryCredentialSegment()
    {
        var result = RuntimeDiagnosticRedactor.SanitizeText(DiagnosticTokenSamples.Input);

        DiagnosticTokenSamples.AssertRedacted(result);
        RuntimeDiagnosticRedactor.SanitizeText(result).Should().Be(result);
    }

    [Theory]
    [InlineData("Authorization: first.second+third/fourth==,ok", "Authorization: [REDACTED],ok")]
    [InlineData("authorization='first.second+third/fourth==';ok", "authorization='[REDACTED]';ok")]
    [InlineData("Authorization: bEaReR first.second+third/fourth== ok", "Authorization: bEaReR [REDACTED] ok")]
    [InlineData("Basic first.second+third/fourth==)", "Basic [REDACTED])")]
    [InlineData("Bearer first.second+third/fourth==\" ok", "Bearer [REDACTED]\" ok")]
    [InlineData("failure (eyJHeader.payload.signature)", "failure ([REDACTED])")]
    public void SanitizeText_PreservesSurroundingText(string input, string expected)
    {
        RuntimeDiagnosticRedactor.SanitizeText(input).Should().Be(expected);
    }

    [Fact]
    public void SanitizeText_RedactsEscapedCredentialsInsideJsonMessages()
    {
        const string input = """{"message":"Bearer first\u002Bsecond\/last=, Basic \"first\/second\u003d\", eyJHeader\u002epayload.signature\u002Dtail ok"}""";

        RuntimeDiagnosticRedactor.SanitizeText(input).Should().Be(
            """{"message":"Bearer [REDACTED], Basic \"[REDACTED]\", [REDACTED] ok"}""");
    }

    [Fact]
    public void SanitizeText_RedactsBrokerJsonWithEscapedQuotesAndNumericAccounts()
    {
        const string input = """{"secret_key":"first\"last","access_token":"access","refresh_token":"refresh","account_number":12345678,"status":"rejected"}""";

        RuntimeDiagnosticRedactor.SanitizeText(input).Should().Be(
            """{"secret_key":"[REDACTED]","access_token":"[REDACTED]","refresh_token":"[REDACTED]","account_number":"[REDACTED]","status":"rejected"}""");
    }

    [Theory]
    [InlineData("Authorization: Bearer liveBearerToken123", "liveBearerToken123")]
    [InlineData("secretKey=paper-secret-value", "paper-secret-value")]
    [InlineData("connectionString=Server=db;Password=pwd123", "pwd123")]
    [InlineData("request=/v2/orders?api_key=query-secret&accountId=ACCT-123456", "query-secret")]
    [InlineData("callback=https://operator:url-secret@example.invalid/orders?client_secret=query-secret", "url-secret")]
    [InlineData("callback=https://operator:url-secret@example.invalid/orders?client_secret=query-secret", "query-secret")]
    [InlineData("{\"accountNumber\":\"ACCT-654321\",\"token\":\"json-token\"}", "ACCT-654321")]
    public void SanitizeText_RedactsSecretsAndAccountIdentifiers(string input, string sensitiveValue)
    {
        var sanitized = RuntimeDiagnosticRedactor.SanitizeText(input);

        sanitized.Should().Contain("[REDACTED]");
        sanitized.Should().NotContain(sensitiveValue);
    }

    [Fact]
    public void SanitizeEnvValue_RedactsSensitiveEnvironmentKeys()
    {
        var sanitized = RuntimeDiagnosticRedactor.SanitizeEnvValue("ALPACA_SECRET_KEY", "live-secret");

        sanitized.Should().Be("[REDACTED]");
    }

    [Theory]
    [InlineData("OtlpHeaders")]
    [InlineData("Tracing.OtlpHeaders")]
    [InlineData("MERIDIAN_TRACING__OTLPHEADERS")]
    public void OtlpHeaders_AreSensitiveForConfigurationAndRuntimeDiagnostics(string key)
    {
        const string headers = "x-collector-access=private-collector-value";

        SensitiveValueMasker.IsSensitiveProperty(key).Should().BeTrue();
        SensitiveValueMasker.MaskIfSensitive(key, headers).Should().NotBe(headers).And.Contain("*");
        RuntimeDiagnosticRedactor.IsSensitiveKey(key).Should().BeTrue();
        RuntimeDiagnosticRedactor.SanitizeEnvValue(key, headers).Should().Be("[REDACTED]");
        SensitiveKeyRegistry.IsSensitive("Headers").Should().BeFalse("only OTLP headers carry this sensitivity rule");
    }

    [Fact]
    public void SanitizeEnvValue_OmitsPathValueForBrevity()
    {
        var sanitized = RuntimeDiagnosticRedactor.SanitizeEnvValue("PATH", "C:\\tools;C:\\Windows");

        sanitized.Should().Be("[PATH variable - omitted for brevity]");
    }
}
