using System.Text.RegularExpressions;
using Meridian.Core.Config;

namespace Meridian.Core.Diagnostics;

/// <summary>
/// Redacts sensitive values before runtime diagnostics are exported to logs, bundles, or support endpoints.
/// </summary>
public static class RuntimeDiagnosticRedactor
{
    // JSON logs may encode a slash as \/ and a plus as \u002B. Keep escaped quotes as delimiters.
    private const string OptionalQuote = """(?:\\?["']|\\u002[27])?""";
    private const string JsonEscape = @"\\(?:/|u(?!002[27])[0-9a-f]{4})";
    private const string AuthValue = """(?:[^\s"'\\,;{}\[\]()<>&]|""" + JsonEscape + ")+";

    private const string JwtDot = @"(?:\.|\\u002e)";
    private const string JwtChar = @"(?:[A-Za-z0-9_+/=-]|(?!\\u002e)" + JsonEscape + ")";
    private const string Jwt = @"\beyJ" + JwtChar + "*" + JwtDot + JwtChar + "+" + JwtDot + JwtChar + "+";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex JsonProperty = new(
        @"""(?<key>[\w.-]+)""\s*:\s*(?:""(?:[^""\\]|\\.)*""|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)",
        RegexOptions.NonBacktracking);

    private static readonly (Regex Pattern, string Replacement)[] Patterns =
    [
        (new(@"(?<prefix>authorization\s*[:=]\s*" + OptionalQuote + @")(?!(?:Bearer|Basic)\s)" + AuthValue, Options), "${prefix}[REDACTED]"),
        (new(@"(?<prefix>(?:Bearer|Basic)\s+" + OptionalQuote + ")" + AuthValue, Options), "${prefix}[REDACTED]"),
        (new(Jwt, Options), "[REDACTED]"),
        (new(@"(?<scheme>https?://)[^@\s/]+@", Options), "${scheme}[REDACTED]@"),
        (new(@"(?<key>password|secret|secretKey|key|apiKey|api_key|api-key|token|accessToken|refreshToken|clientSecret|connectionString|credential)\s*[:=]\s*(?:\[REDACTED\]|[^\s,;}\]]+)", Options), "${key}=[REDACTED]"),
        (new(@"(?<key>accountNumber|account_number|accountNo|account_no|acctNumber|acct_number|accountId|account_id|externalAccountId|external_account_id|custodianAccountId|custodian_account_id)\s*[:=]\s*[A-Za-z0-9\-]{4,}", Options), "${key}=[REDACTED]"),
        (new(@"(?<separator>[?&])(?<key>api_key|apikey|access_token|refresh_token|token|secret|client_secret|password|credential|authorization|accountNumber|account_number|accountId|account_id|externalAccountId|external_account_id)=[^&\s]+", Options), "${separator}${key}=[REDACTED]")
    ];

    public static string SanitizeText(string? content)
    {
        if (string.IsNullOrEmpty(content))
            return string.Empty;

        // Match the entire JSON value, including escaped quotes, before scanning embedded free text.
        var result = JsonProperty.Replace(content, static match =>
        {
            var key = match.Groups["key"].Value;
            return IsSensitiveKey(key) ? $"\"{key}\":\"[REDACTED]\"" : match.Value;
        });

        foreach (var (pattern, replacement) in Patterns)
        {
            result = pattern.Replace(result, replacement);
        }

        return result;
    }

    public static string SanitizeEnvValue(string key, string value) =>
        IsSensitiveKey(key) || SensitiveValueMasker.IsSensitiveEnvVar(key) ? "[REDACTED]" :
        key.Equals("PATH", StringComparison.OrdinalIgnoreCase) ? "[PATH variable - omitted for brevity]" :
        SanitizeText(value);

    // Delegates to the shared registry so every redaction surface uses one taxonomy.
    public static bool IsSensitiveKey(string key) => SensitiveKeyRegistry.IsSensitive(key);
}
