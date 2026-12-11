using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.Serialization;

namespace Meridian.Application.SecurityMaster;

/// <summary>Outcome of reading an exchange package: the package when it verified, otherwise the reasons.</summary>
public sealed record SecurityMasterExchangeReadResult(
    SecurityMasterExchangePackage? Package,
    IReadOnlyList<string> Errors)
{
    public bool IsValid => Package is not null && Errors.Count == 0;
}

/// <summary>
/// Reads and verifies an untrusted <c>meridian.security-master-exchange</c> document before any of it
/// is planned, reconciled or imported. A package is refused as a whole when its schema or version is
/// not supported, its content hash does not match, or its sections contradict each other; partial
/// trust in an altered package is never extended.
/// </summary>
public static class SecurityMasterExchangePackageReader
{
    /// <summary>Upper bound on the package text, in characters.</summary>
    public const int MaxPackageLength = 64 * 1024 * 1024;

    /// <summary>Upper bound on securities per package.</summary>
    public const int MaxSecurities = 200_000;

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 64 };

    /// <summary>
    /// Whether the JSON text is an object carrying this package's schema id (rather than the legacy
    /// bare array of create requests the JSON import also accepts).
    /// </summary>
    public static bool IsPackageDocument(string? content)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Length > MaxPackageLength)
            return false;
        var first = content.AsSpan().TrimStart();
        if (first.Length == 0 || first[0] != '{')
            return false;
        try
        {
            using var document = JsonDocument.Parse(content, DocumentOptions);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && TryGetString(document.RootElement, "schema", out var schema)
                   && string.Equals(schema, SecurityMasterExchangeSchema.Id, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static SecurityMasterExchangeReadResult Read(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return Refuse("The package is empty.");
        if (content.Length > MaxPackageLength)
            return Refuse($"The package exceeds the {MaxPackageLength:N0}-character limit.");

        try
        {
            using (var document = JsonDocument.Parse(content, DocumentOptions))
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return Refuse("The package must be a JSON object.");
                if (!TryGetString(root, "schema", out var schema) || !string.Equals(schema, SecurityMasterExchangeSchema.Id, StringComparison.Ordinal))
                    return Refuse($"Not a {SecurityMasterExchangeSchema.Id} package (schema '{schema ?? "missing"}').");
                if (!root.TryGetProperty("schemaVersion", out var versionElement)
                    || versionElement.ValueKind != JsonValueKind.Number
                    || !versionElement.TryGetInt32(out var version))
                {
                    return Refuse("The package does not state an integer schemaVersion.");
                }

                if (version != SecurityMasterExchangeSchema.CurrentVersion)
                {
                    return Refuse(version > SecurityMasterExchangeSchema.CurrentVersion
                        ? $"Schema version {version} was written by a newer Meridian; this build reads version {SecurityMasterExchangeSchema.CurrentVersion} only. Nothing was interpreted."
                        : $"Schema version {version} is not supported; this build reads version {SecurityMasterExchangeSchema.CurrentVersion} only.");
                }
            }

            var package = JsonSerializer.Deserialize(content, SecurityMasterExchangeJsonContext.Default.SecurityMasterExchangePackage);
            if (package is null)
                return Refuse("The package is empty.");

            var errors = new List<string>();
            if (package.Securities is null || package.Crosswalk is null || package.Omissions is null
                || package.ControlTotals is null || package.Notes is null || package.Scope is null
                || string.IsNullOrWhiteSpace(package.ContentSha256))
            {
                return Refuse("The package is missing a required section (scope, contentSha256, securities, crosswalk, omissions, controlTotals or notes).");
            }

            if (package.Securities.Count > MaxSecurities)
                return Refuse($"The package carries {package.Securities.Count:N0} securities; the limit is {MaxSecurities:N0}.");

            if (package.Securities.Any(static s => s is null || s.Identifiers?.Any(static i => i is null) == true)
                || package.Crosswalk.Any(static e => e is null)
                || package.Omissions.Any(static o => o is null)
                || package.ControlTotals.Any(static t => t is null || t.Count < 0))
            {
                return Refuse("The package contains an empty entry or a negative control count.");
            }

            var actual = SecurityMasterExchangeExporter.ComputeContentHash(package);
            if (!string.Equals(actual, package.ContentSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Refuse($"Content hash mismatch: the package states {package.ContentSha256} but its content hashes to {actual}. The package was altered after export; nothing was imported.");
            }

            var duplicateIds = package.Securities
                .GroupBy(static s => s.SecurityId)
                .Where(static g => g.Count() > 1)
                .Select(static g => g.Key)
                .ToArray();
            foreach (var duplicate in duplicateIds)
                errors.Add($"Security {duplicate} appears more than once in the securities section.");

            var securityIds = package.Securities.Select(static s => s.SecurityId).ToHashSet();
            foreach (var security in package.Securities)
            {
                if (security.Identifiers is null || security.Identifiers.Count == 0)
                    errors.Add($"Security {security.SecurityId} carries no identifiers.");
                if (security.Identifiers?.Any(static i => i.Kind == SecurityIdentifierKind.Unknown) == true)
                    errors.Add($"Security {security.SecurityId} carries an identifier of unknown kind.");
            }

            foreach (var entry in package.Crosswalk.Where(static e => e.CarriedInSecurities))
            {
                if (!securityIds.Contains(entry.SecurityId))
                    errors.Add($"Crosswalk entry {entry.Namespace}:{entry.Value} says it travels with security {entry.SecurityId}, which the securities section does not contain.");
            }

            var stated = package.ControlTotals
                .Where(static t => string.Equals(t.Status, nameof(SecurityStatusDto.Active), StringComparison.Ordinal))
                .Sum(static t => (long)t.Count);
            var notCreatable = package.Omissions
                .Where(static o => o.Code == SecurityMasterExchangeOmissionCodes.NoCurrentPrimaryIdentifier)
                .Select(static o => o.SecurityId)
                .Distinct()
                .Count();
            if (stated != package.Securities.Count + notCreatable)
            {
                errors.Add($"Control totals state {stated} active securities but the package carries {package.Securities.Count} importable and {notCreatable} non-creatable ones.");
            }

            return errors.Count == 0
                ? new SecurityMasterExchangeReadResult(package, [])
                : new SecurityMasterExchangeReadResult(null, errors);
        }
        catch (JsonException ex)
        {
            return Refuse($"The package is not valid JSON for schema version {SecurityMasterExchangeSchema.CurrentVersion}: {ex.Message}");
        }
    }

    /// <summary>
    /// The create requests in a JSON import file: a verified package's securities, or the legacy bare
    /// array. Returns false with the refusal reasons when a package does not verify.
    /// </summary>
    internal static bool TryReadImportRequests(
        string content,
        out List<CreateSecurityRequest> requests,
        out IReadOnlyList<string> errors)
    {
        if (IsPackageDocument(content))
        {
            var read = Read(content);
            requests = read.Package?.Securities.ToList() ?? [];
            errors = read.Errors;
            return read.IsValid;
        }

        requests = JsonSerializer.Deserialize(content, SecurityMasterJsonContext.Default.ListCreateSecurityRequest)
            ?? throw new JsonException("A Security Master JSON import must contain an array or exchange package.");
        errors = [];
        return true;
    }

    /// <summary>Serializes a package with the contract's own JSON metadata.</summary>
    public static string Serialize(SecurityMasterExchangePackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return JsonSerializer.Serialize(package, SecurityMasterExchangeJsonContext.Default.SecurityMasterExchangePackage);
    }

    private static SecurityMasterExchangeReadResult Refuse(string error) => new(null, [error]);

    private static bool TryGetString(JsonElement element, string name, out string? value)
    {
        value = element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
        return value is not null;
    }
}
