using System.Text.RegularExpressions;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// A governed security creation refused before any draft was written, with each reason kept as a
/// structured issue (code, message, affected fields, suggested action) so a form can show it on the
/// field. The message stays the joined text existing callers read.
/// </summary>
public sealed class SecurityCreationRefusedException : ArgumentException
{
    public const string AlreadyExists = "SM_CREATE_ALREADY_EXISTS";
    public const string AlreadyStaged = "SM_CREATE_ALREADY_STAGED";
    public const string IdentifierOwned = "SM_CREATE_IDENTIFIER_OWNED";
    public const string IdentifierProposed = "SM_CREATE_IDENTIFIER_PROPOSED";
    public const string JustificationRequired = "SM_CREATE_JUSTIFICATION_REQUIRED";

    public SecurityCreationRefusedException(IReadOnlyList<SecurityValidationIssueDto> issues, string paramName)
        : base("Security creation refused: " + string.Join("; ", issues.Select(static issue => $"[{issue.Code}] {issue.Message}")), paramName)
        => Issues = issues;

    private SecurityCreationRefusedException(string message, SecurityValidationIssueDto issue, string paramName)
        : base("Security creation refused: " + message, paramName)
        => Issues = [issue];

    /// <summary>Every reason, in the order the checks ran.</summary>
    public IReadOnlyList<SecurityValidationIssueDto> Issues { get; }

    internal static SecurityCreationRefusedException For(
        string code, string message, IReadOnlyList<string> affectedFields, string suggestedAction, string paramName)
        => new(message, new SecurityValidationIssueDto(
            SecurityValidationSeverityDto.Error, code, "Create refused", message, affectedFields, suggestedAction, []), paramName);

    /// <summary>
    /// The form fields a refusal message names: the class's declared terms as
    /// <c>assetSpecificTerms.{key}</c>, plus the display name, currency and identifiers. The domain
    /// writes the term's own name into its message ("Bond coupon rate must be …", "ContractSize must …"),
    /// so a whole-word match on the declared names is enough; a message that names none returns none.
    /// </summary>
    internal static IReadOnlyList<string> FieldsNamedIn(string message, string? assetClass)
    {
        var fields = new List<string>();
        if (Names(message, "displayName"))
        {
            fields.Add("displayName");
        }

        if (Names(message, "currency"))
        {
            fields.Add("currency");
        }

        if (Names(message, "identifier") || Names(message, "identifiers"))
        {
            fields.Add("identifiers");
        }

        fields.AddRange(SecurityAssetTermsSchema.Fields(SecurityAssetClassCatalog.Canonicalize(assetClass ?? string.Empty))
            .Where(field => Names(message, field.Key))
            .Select(static field => $"assetSpecificTerms.{field.Key}"));
        return fields;
    }

    private static bool Names(string message, string key)
        => Regex.IsMatch(
            message,
            $@"\b(?:{Regex.Escape(key)}|{Regex.Escape(SecurityAssetClassRegistry.Humanize(key))})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
