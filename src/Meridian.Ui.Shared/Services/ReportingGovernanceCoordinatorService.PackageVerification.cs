using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Identity.Auth;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// A point-in-time inspection of a released revision. Logical bytes count each artifact once,
/// including separate references to identical content. Only a full pass establishes this total.
/// </summary>
public sealed record ReportingPackageVerification(
    string RunId,
    int Revision,
    string Outcome,
    int ReleasedArtifactCount,
    long? VerifiedLogicalBytes,
    IReadOnlyList<string> AffectedArtifactIds)
{
    public bool Verified => Outcome == "Verified";
    public string ProviderLicensing => "NotAssessed";
    public string FinancialReconstruction => "NotAssessed";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ReportingPackageVerification))]
internal sealed partial class ReportingPackageVerificationJsonContext : JsonSerializerContext;

public sealed partial class ReportingGovernanceCoordinatorService
{
    /// <summary>
    /// Inspect the requested historical release using its retained inputs. Vault reads retain
    /// their ordinary access and integrity audits. No current valuation or release is generated.
    /// </summary>
    public async Task<ReportingPackageVerification> VerifyReleasedPackageAsync(
        string runId,
        ReportingGovernanceCallerContext caller,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        cancellationToken.ThrowIfCancellationRequested();
        if ((caller.Permissions & (UserPermission.DeliverReporting | UserPermission.AdminMaintenance)) == 0)
            throw new ReportingGovernanceAuthorizationException("Inspecting a released package requires reporting delivery permission.");

        var run = await GetAsync(runId, caller, cancellationToken).ConfigureAwait(false);
        EnsureRetainedArtifactsAreDiscoverable(run);
        if (run.GovernanceState != GovernedReportingState.Released || run.Release is not { } release)
            throw new ReportingGovernanceException("Package verification requires a released reporting run.");

        ReportingPackageVerification Failure(string outcome, ReportingArtifactIdentity? identity = null)
        {
            // A missing blob can break several logical artifacts. Only return IDs from the
            // authorized release, never an untrusted store error, provider path or content hash.
            var affected = identity is not null && identity.TenantId == run.Scope.TenantId
                ? release.Artifacts.Where(item => item.ArtifactHash == identity.ContentHashSha256)
                    .Select(static item => item.ArtifactId).Order(StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
            return new(run.RunId, run.Revision, outcome,
                release.Artifacts.IsDefault ? 0 : release.Artifacts.Length, null, affected);
        }

        try
        {
            ReportingGovernanceCanonicalValidation.ValidateGovernedRun(run);
            var verified = await ReadAndVerifyRetainedPackageAsync(run, caller, cancellationToken).ConfigureAwait(false);
            return new(run.RunId, run.Revision, "Verified", verified.Artifacts.Length,
                verified.Artifacts.Sum(static item => item.ByteLength), []);
        }
        catch (ReportingArtifactNotFoundException ex)
        {
            return Failure("MissingContent", ex.Identity);
        }
        catch (ReportingArtifactIntegrityException ex)
        {
            return Failure("CorruptContent", ex.Identity);
        }
        catch (Exception ex) when (ex is ReportingArtifactCatalogIntegrityException or InvalidDataException
            or JsonException or ArgumentException or ReportingGovernanceException and not ReportingGovernanceAuthorizationException)
        {
            return Failure("InconsistentEvidence");
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or TimeoutException)
        {
            throw new IOException("Unable to verify the released reporting package and its access audit.", ex);
        }
    }

    private static void ValidateReleasedCatalog(
        GovernedReportingRun run,
        ReportingReleaseReceipt release,
        ReportingRetainedArtifactPackage package)
    {
        var expected = release.Artifacts.ToDictionary(static item => item.ArtifactId, StringComparer.Ordinal);
        foreach (var record in package.Artifacts)
        {
            if (!expected.Remove(record.ArtifactId, out var reference)
                || record.RunId != run.RunId || record.SeriesId != run.SeriesId || record.Revision != run.Revision
                || !Equals(record.Scope, run.Scope) || !AccessScopesEqual(record.Access, run.Access)
                || !Equals(record.Snapshot, run.Snapshot) || record.Identity.TenantId != run.Scope.TenantId
                || record.ManifestId != release.ManifestId || record.ManifestHash != release.ManifestHash
                || record.Identity.ContentHashSha256 != reference.ArtifactHash || record.ByteLength != reference.ByteLength)
            {
                throw new ReportingArtifactCatalogIntegrityException("The catalog conflicts with the reporting release receipt.");
            }
        }

        if (expected.Count != 0)
            throw new ReportingArtifactCatalogIntegrityException("The catalog omits released artifacts.");
    }
}
