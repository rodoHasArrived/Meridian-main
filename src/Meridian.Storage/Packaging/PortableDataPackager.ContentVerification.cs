using System.IO.Compression;
using System.Security.Cryptography;
using Meridian.Contracts.Integrity;

namespace Meridian.Storage.Packaging;

/// <summary>
/// Read-only content verification for <see cref="PortableDataPackager.ValidatePackageAsync"/>.
/// Every declared data file is hashed in place from the archive (nothing is extracted) and
/// compared with its manifest digest and declared size, so a package reported valid is one whose
/// bytes match the evidence its manifest claims, not merely one whose entry names are present.
/// </summary>
public sealed partial class PortableDataPackager
{
    private async Task<PackageContentVerification> VerifyDeclaredContentAsync(
        string packagePath,
        PackageManifest manifest,
        CancellationToken ct)
    {
        var verification = new PackageContentVerification();

        using var stream = File.OpenRead(packagePath);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var allowedEntries = BuildAllowedEntryPaths(manifest);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);

        // The same entry checks import applies before extraction, reported instead of thrown so
        // an operator sees every problem with the package in one pass.
        var probeRoot = Path.Combine(Path.GetTempPath(), "meridian-package-probe");
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue; // Directory entry.

            try
            {
                ResolveSafeExtractionPath(probeRoot, entry.FullName);
            }
            catch (InvalidDataException)
            {
                verification.UnsafeEntries.Add(entry.FullName);
                continue;
            }

            if (!entries.TryAdd(entry.FullName, entry))
            {
                // Import extracts every entry with CreateNew, so a repeated name would fail there;
                // which copy a reader sees is ambiguous.
                verification.DuplicateEntries.Add(entry.FullName);
                continue;
            }

            if (!allowedEntries.Contains(entry.FullName) && !IsRecognizedSupplementaryPath(entry.FullName))
                verification.UndeclaredEntries.Add(entry.FullName);
        }

        foreach (var file in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();

            if (!entries.TryGetValue(file.Path, out var entry))
            {
                verification.MissingFiles.Add(file.Path);
                continue;
            }

            if (file.SizeBytes > 0 && entry.Length != file.SizeBytes)
            {
                verification.Errors.Add(new ValidationError
                {
                    FilePath = file.Path,
                    ErrorType = "SizeMismatch",
                    ExpectedValue = file.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ActualValue = entry.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Message = "File size does not match manifest"
                });
                continue;
            }

            if (string.IsNullOrEmpty(file.ChecksumSha256))
            {
                // No digest was recorded: the bytes are present but nothing can attest that they
                // are the bytes that were packaged.
                verification.UnverifiedFiles.Add(file.Path);
                continue;
            }

            if (!Sha256Digest.IsWellFormed(file.ChecksumSha256))
            {
                verification.Errors.Add(new ValidationError
                {
                    FilePath = file.Path,
                    ErrorType = "MalformedChecksum",
                    ExpectedValue = file.ChecksumSha256,
                    Message = "Manifest checksum is not a SHA-256 digest"
                });
                continue;
            }

            var actual = await HashEntryBoundedAsync(entry, ct);
            if (Sha256Digest.Compare(actual, file.ChecksumSha256) == Sha256DigestComparison.Match)
            {
                verification.VerifiedFiles.Add(file.Path);
            }
            else
            {
                verification.Errors.Add(new ValidationError
                {
                    FilePath = file.Path,
                    ErrorType = "ChecksumMismatch",
                    ExpectedValue = file.ChecksumSha256,
                    ActualValue = actual,
                    Message = "File checksum does not match manifest"
                });
            }
        }

        return verification;
    }

    /// <summary>
    /// Hashes one entry's decompressed bytes without writing them anywhere, refusing to read past
    /// the entry's declared length so a crafted archive cannot expand without bound.
    /// </summary>
    private static async Task<string> HashEntryBoundedAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = entry.Open();
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > entry.Length)
            {
                throw new InvalidDataException(
                    $"Package entry '{entry.FullName}' expands beyond its declared size of {entry.Length:N0} bytes.");
            }

            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private sealed class PackageContentVerification
    {
        public List<string> VerifiedFiles { get; } = new();
        public List<string> UnverifiedFiles { get; } = new();
        public List<string> MissingFiles { get; } = new();
        public List<string> UndeclaredEntries { get; } = new();
        public List<string> UnsafeEntries { get; } = new();
        public List<string> DuplicateEntries { get; } = new();
        public List<ValidationError> Errors { get; } = new();
    }
}
