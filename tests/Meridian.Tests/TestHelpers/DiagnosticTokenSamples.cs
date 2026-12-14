using FluentAssertions;

namespace Meridian.Tests.TestHelpers;

internal static class DiagnosticTokenSamples
{
    private const string Jwt = "eyJAuthHeader.AuthPayload.AuthSignature";
    private const string BareJwt = "eyJBareHeader.BarePayload.BareSignature";
    private const string Base64 = "FirstBlock+SecondBlock/LastBlock==";
    private const string JsonToken = "JsonFirst.JsonMiddle+JsonNext/JsonLast=";

    public const string Input =
        $"auth-probe Bearer {Jwt}, Basic {Base64}; Bearer {Base64} " +
        $"{{\"Authorization\":\"Bearer {JsonToken}\"}} {BareJwt} end-probe";

    public static void AssertRedacted(string output)
    {
        output.Should().Contain("auth-probe").And.Contain("end-probe").And.Contain("[REDACTED]");
        foreach (var token in new[] { Jwt, BareJwt, Base64, JsonToken })
        {
            foreach (var fragment in token.Split(['.', '+', '/', '='], StringSplitOptions.RemoveEmptyEntries))
            {
                output.Should().NotContain(fragment);
            }
        }
    }
}
