using System.Globalization;

namespace Meridian.Storage.Packaging;

/// <summary>
/// Outcome of comparing a package manifest's declared format and minimum reader version with
/// what this build can interpret.
/// </summary>
public enum PackageCompatibilityStatus
{
    /// <summary>The package format and required reader version are both supported.</summary>
    Supported,

    /// <summary>The manifest's package format version is missing or not a version number.</summary>
    MalformedVersion,

    /// <summary>The package uses a format major version this build does not read.</summary>
    UnsupportedFormatVersion,

    /// <summary>The package declares that it needs a newer Meridian reader than this build.</summary>
    RequiresNewerReader
}

/// <summary>Result of <see cref="PackageFormatCompatibility.Assess"/>.</summary>
public sealed record PackageCompatibilityAssessment(PackageCompatibilityStatus Status, string? Reason)
{
    public bool IsSupported => Status == PackageCompatibilityStatus.Supported;
}

/// <summary>
/// Decides whether this build may interpret a portable package. Packages are retained
/// historical evidence: a manifest written under a different format major version, or one that
/// declares it needs a newer reader, may carry fields whose financial meaning this build does not
/// know. Such packages are refused before any content is read or extracted rather than silently
/// reinterpreted. Additive minor and patch changes within format 1 (for example the optional
/// ledger snapshot fields) remain readable.
/// </summary>
public static class PackageFormatCompatibility
{
    /// <summary>The package format version this build writes.</summary>
    public const string CurrentFormatVersion = "1.0.0";

    /// <summary>The only package format major version this build reads.</summary>
    public const int SupportedFormatMajorVersion = 1;

    /// <summary>
    /// The Meridian version this build reports as package creator and compares against a
    /// manifest's <c>minRequiredVersion</c>.
    /// </summary>
    public const string ReaderVersion = "1.6.1";

    public static PackageCompatibilityAssessment Assess(PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (!TryParse(manifest.PackageVersion, out var formatVersion))
        {
            return new PackageCompatibilityAssessment(
                PackageCompatibilityStatus.MalformedVersion,
                $"Package format version '{manifest.PackageVersion ?? "(none)"}' is missing or not a version number; " +
                "the package cannot be interpreted safely.");
        }

        if (formatVersion.Major != SupportedFormatMajorVersion)
        {
            return new PackageCompatibilityAssessment(
                PackageCompatibilityStatus.UnsupportedFormatVersion,
                $"Package format version {manifest.PackageVersion} is not supported; this build reads format " +
                $"{SupportedFormatMajorVersion.ToString(CultureInfo.InvariantCulture)}.x only. " +
                "The package was left unread rather than reinterpreted.");
        }

        // A missing minimum is treated as the format's original baseline: older writers always
        // emitted "1.0.0" here, so absence carries no stronger requirement.
        if (!string.IsNullOrWhiteSpace(manifest.MinRequiredVersion))
        {
            if (!TryParse(manifest.MinRequiredVersion, out var required))
            {
                return new PackageCompatibilityAssessment(
                    PackageCompatibilityStatus.MalformedVersion,
                    $"Package minimum reader version '{manifest.MinRequiredVersion}' is not a version number; " +
                    "the package cannot be interpreted safely.");
            }

            var reader = Version.Parse(ReaderVersion);
            if (required > reader)
            {
                return new PackageCompatibilityAssessment(
                    PackageCompatibilityStatus.RequiresNewerReader,
                    $"Package requires Meridian {manifest.MinRequiredVersion} or later to read; this build is " +
                    $"{ReaderVersion}. The package was left unread rather than reinterpreted.");
            }
        }

        return new PackageCompatibilityAssessment(PackageCompatibilityStatus.Supported, null);
    }

    private static bool TryParse(string? value, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(value))
            return false;

        // Ignore semantic-version pre-release/build suffixes ("1.2.0-beta+abc"); they never
        // change the major version this check depends on.
        var core = value.Trim();
        var suffix = core.IndexOfAny(['-', '+']);
        if (suffix >= 0)
            core = core[..suffix];

        if (!Version.TryParse(core, out var parsed) || parsed is null)
        {
            // Version.TryParse rejects a bare major number ("2"); accept it as "2.0".
            if (!int.TryParse(core, NumberStyles.None, CultureInfo.InvariantCulture, out var major))
                return false;
            parsed = new Version(major, 0);
        }

        version = parsed;
        return true;
    }
}
