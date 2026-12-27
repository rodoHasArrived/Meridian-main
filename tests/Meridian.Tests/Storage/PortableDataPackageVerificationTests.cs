using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Packaging;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Portable packages are the retained, transferable representation of market data. Validation
/// must attest the bytes a manifest claims (not just entry names), and a package written under a
/// format this build does not read must be refused before anything is interpreted or extracted.
/// All data here is synthetic.
/// </summary>
public sealed class PortableDataPackageVerificationTests : TempDirectoryTestBase
{
    private const string DataPath = "data/AAPL/Trade/2026-01-03.jsonl";
    private static readonly string Payload =
        "{\"Timestamp\":\"2026-01-03T10:00:00Z\",\"Symbol\":\"AAPL\",\"Price\":185.50,\"Size\":100}\n" +
        "{\"Timestamp\":\"2026-01-03T10:00:01Z\",\"Symbol\":\"AAPL\",\"Price\":185.55,\"Size\":200}\n";

    private readonly PortableDataPackager _packager;

    public PortableDataPackageVerificationTests()
    {
        _packager = new PortableDataPackager(TestDataRoot);
    }

    [Fact]
    public async Task Validate_PackageCreatedByThisBuild_AttestsEveryDeclaredFile()
    {
        var packagePath = await CreateRealPackageAsync();

        var result = await _packager.ValidatePackageAsync(packagePath);

        result.IsValid.Should().BeTrue();
        result.ContentVerified.Should().BeTrue();
        result.Compatibility.Should().Be(PackageCompatibilityStatus.Supported);
        result.VerifiedFiles.Should().HaveCount(result.Manifest!.Files.Length).And.NotBeEmpty();
        result.UnverifiedFiles.Should().BeEmpty();
        result.Manifest.PackageVersion.Should().Be(PackageFormatCompatibility.CurrentFormatVersion);
        result.Manifest.CreatorVersion.Should().Be(PackageFormatCompatibility.ReaderVersion);
    }

    [Fact]
    public async Task Validate_SameSizeCorruptedPrice_IsInvalidAndImportAgrees()
    {
        // One digit of a price changes; the entry name and length are unchanged, so a check that
        // only looks for declared entry names reports this package valid.
        var corrupted = Payload.Replace("185.55", "185.56", StringComparison.Ordinal);
        var packagePath = await WritePackageAsync("corrupt.zip", Manifest(Sha(Payload), Payload.Length), corrupted);

        var result = await _packager.ValidatePackageAsync(packagePath);

        result.IsValid.Should().BeFalse();
        result.ContentErrors.Should().ContainSingle(e => e.ErrorType == "ChecksumMismatch" && e.FilePath == DataPath);
        result.Issues.Should().Contain(i => i.Contains("checksum", StringComparison.Ordinal));
        result.VerifiedFiles.Should().BeEmpty();

        var destination = Path.Combine(TestDataRoot, "corrupt-dest");
        var import = await _packager.ImportPackageAsync(packagePath, destination);
        import.Success.Should().BeFalse();
        File.Exists(Path.Combine(destination, DataPath)).Should().BeFalse("a corrupted file must not be presented as retained data");
    }

    [Fact]
    public async Task Validate_TruncatedFile_ReportsSizeMismatch()
    {
        var truncated = Payload[..(Payload.Length / 2)];
        var packagePath = await WritePackageAsync("truncated.zip", Manifest(Sha(Payload), Payload.Length), truncated);

        var result = await _packager.ValidatePackageAsync(packagePath);

        result.IsValid.Should().BeFalse();
        result.ContentErrors.Should().ContainSingle(e => e.ErrorType == "SizeMismatch"
            && e.ExpectedValue == Payload.Length.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Validate_FileWithoutChecksum_IsValidButNotContentVerified()
    {
        var packagePath = await WritePackageAsync("no-digest.zip", Manifest(checksum: string.Empty, Payload.Length), Payload);

        var result = await _packager.ValidatePackageAsync(packagePath);

        result.IsValid.Should().BeTrue("the bytes are present and nothing contradicts the manifest");
        result.ContentVerified.Should().BeFalse("no digest exists to attest the content");
        result.UnverifiedFiles.Should().Equal(DataPath);
        result.Warnings.Should().ContainSingle(w => w.Contains("no checksum", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Validate_MalformedManifestDigest_IsInvalid()
    {
        var packagePath = await WritePackageAsync("bad-digest.zip", Manifest("not-a-digest", Payload.Length), Payload);

        var result = await _packager.ValidatePackageAsync(packagePath);

        result.IsValid.Should().BeFalse();
        result.ContentErrors.Should().ContainSingle(e => e.ErrorType == "MalformedChecksum");
    }

    [Fact]
    public async Task Validate_UppercaseDigestOfSameBytes_ValidatesAndImports()
    {
        var packagePath = await WritePackageAsync(
            "upper.zip", Manifest(Sha(Payload).ToUpperInvariant(), Payload.Length), Payload);

        (await _packager.ValidatePackageAsync(packagePath)).ContentVerified.Should().BeTrue();

        var import = await _packager.ImportPackageAsync(packagePath, Path.Combine(TestDataRoot, "upper-dest"));
        import.Success.Should().BeTrue("validation and import must agree on what matches");
        import.FilesValidated.Should().Be(1);
    }

    [Fact]
    public async Task Validate_UndeclaredEntry_IsInvalidLikeImport()
    {
        var packagePath = await WritePackageAsync(
            "undeclared.zip", Manifest(Sha(Payload), Payload.Length), Payload,
            extraEntries: new Dictionary<string, string> { ["data/MSFT/Trade/2026-01-03.jsonl"] = "{}\n" });

        var result = await _packager.ValidatePackageAsync(packagePath);
        result.IsValid.Should().BeFalse();
        result.UndeclaredEntries.Should().Equal("data/MSFT/Trade/2026-01-03.jsonl");

        var import = await _packager.ImportPackageAsync(packagePath, Path.Combine(TestDataRoot, "undeclared-dest"));
        import.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData("2.0.0", null, PackageCompatibilityStatus.UnsupportedFormatVersion)]
    [InlineData("0.9.0", null, PackageCompatibilityStatus.UnsupportedFormatVersion)]
    [InlineData("1.0.0", "99.0.0", PackageCompatibilityStatus.RequiresNewerReader)]
    [InlineData("one", null, PackageCompatibilityStatus.MalformedVersion)]
    [InlineData("1.0.0", "soon", PackageCompatibilityStatus.MalformedVersion)]
    public async Task UnsupportedFormat_IsRefusedByValidateAndImportBeforeAnythingIsExtracted(
        string packageVersion, string? minRequired, PackageCompatibilityStatus expected)
    {
        var manifest = Manifest(Sha(Payload), Payload.Length);
        manifest.PackageVersion = packageVersion;
        if (minRequired is not null)
            manifest.MinRequiredVersion = minRequired;
        var packagePath = await WritePackageAsync($"fmt-{Guid.NewGuid():N}.zip", manifest, Payload);

        var validation = await _packager.ValidatePackageAsync(packagePath);
        validation.IsValid.Should().BeFalse();
        validation.Compatibility.Should().Be(expected);
        validation.VerifiedFiles.Should().BeEmpty("content is not interpreted under an unsupported format");

        var destination = Path.Combine(TestDataRoot, $"fmt-dest-{Guid.NewGuid():N}");
        var import = await _packager.ImportPackageAsync(packagePath, destination);
        import.Success.Should().BeFalse();
        import.ValidationErrors.Should().ContainSingle(e => e.ErrorType == "UnsupportedPackageVersion");
        import.FilesExtracted.Should().Be(0);
        Directory.Exists(destination).Should().BeFalse("a refused package must not create or touch the destination");
    }

    [Fact]
    public async Task LegacyManifestWithoutVersionFields_RemainsReadableAndReproducesPrices()
    {
        // Older writers might omit the version fields entirely; format 1 is the original baseline.
        var manifestJson = JsonNode.Parse(JsonSerializer.Serialize(Manifest(Sha(Payload), Payload.Length)))!.AsObject();
        manifestJson.Remove("packageVersion");
        manifestJson.Remove("minRequiredVersion");
        manifestJson.Remove("creatorVersion");
        var packagePath = await WritePackageAsync("legacy.zip", manifestJson.ToJsonString(), Payload);

        var validation = await _packager.ValidatePackageAsync(packagePath);
        validation.Compatibility.Should().Be(PackageCompatibilityStatus.Supported);
        validation.ContentVerified.Should().BeTrue();

        var destination = Path.Combine(TestDataRoot, "legacy-dest");
        var import = await _packager.ImportPackageAsync(packagePath, destination);
        import.Success.Should().BeTrue();
        ReadPrices(Path.Combine(destination, DataPath)).Should().Equal(185.50m, 185.55m);
    }

    [Fact]
    public async Task RoundTrip_ArchivedDatasetReproducesOriginalPricesExactly()
    {
        var packagePath = await CreateRealPackageAsync();
        var validation = await _packager.ValidatePackageAsync(packagePath);
        validation.ContentVerified.Should().BeTrue();

        var destination = Path.Combine(TestDataRoot, "roundtrip-dest");
        var import = await _packager.ImportPackageAsync(packagePath, destination);
        import.Success.Should().BeTrue();

        var restored = Directory.GetFiles(destination, "*.jsonl", SearchOption.AllDirectories).Should().ContainSingle().Subject;
        ReadPrices(restored).Should().Equal(185.50m, 185.55m);
        Sha(await File.ReadAllTextAsync(restored)).Should().Be(validation.Manifest!.Files.Single().ChecksumSha256);
    }

    [Theory]
    [InlineData("1.0.0", null, true)]
    [InlineData("1.7.3-beta+abc", "1.0.0", true)]
    [InlineData("1", "1.6.1", true)]
    [InlineData("2", null, false)]
    [InlineData("1.0.0", "1.6.2", false)]
    [InlineData("", null, false)]
    public void Assess_ComparesFormatMajorAndMinimumReader(string packageVersion, string? minRequired, bool supported)
    {
        var manifest = new PackageManifest { PackageVersion = packageVersion, MinRequiredVersion = minRequired! };

        PackageFormatCompatibility.Assess(manifest).IsSupported.Should().Be(supported);
    }

    private async Task<string> CreateRealPackageAsync()
    {
        var sourcePath = Path.Combine(TestDataRoot, "AAPL", "Trade", "2026-01-03.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        await File.WriteAllTextAsync(sourcePath, Payload);

        var result = await _packager.CreatePackageAsync(new PackageOptions
        {
            Name = "verification-test",
            OutputDirectory = TestOutputDir,
            IncludeQualityReport = false,
            VerifyChecksums = true
        });
        result.Success.Should().BeTrue(result.Error);
        return result.PackagePath!;
    }

    private static PackageManifest Manifest(string checksum, long size) => new()
    {
        PackageId = "synthetic-package",
        Name = "synthetic",
        TotalFiles = 1,
        Files =
        [
            new PackageFileEntry
            {
                Path = DataPath,
                Symbol = "AAPL",
                EventType = "Trade",
                ChecksumSha256 = checksum,
                SizeBytes = size
            }
        ]
    };

    private Task<string> WritePackageAsync(
        string name, PackageManifest manifest, string payload, Dictionary<string, string>? extraEntries = null)
        => WritePackageAsync(name, JsonSerializer.Serialize(manifest), payload, extraEntries);

    private async Task<string> WritePackageAsync(
        string name, string manifestJson, string payload, Dictionary<string, string>? extraEntries = null)
    {
        Directory.CreateDirectory(TestOutputDir);
        var packagePath = Path.Combine(TestOutputDir, name);
        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create);
        await WriteEntryAsync(archive, "manifest.json", manifestJson);
        await WriteEntryAsync(archive, DataPath, payload);
        foreach (var (path, content) in extraEntries ?? new Dictionary<string, string>())
            await WriteEntryAsync(archive, path, content);
        return packagePath;
    }

    private static async Task WriteEntryAsync(ZipArchive archive, string path, string content)
    {
        await using var stream = archive.CreateEntry(path).Open();
        await stream.WriteAsync(new UTF8Encoding(false).GetBytes(content));
    }

    private static string Sha(string content) => Sha256Digest.ComputeUtf8(content);

    private static decimal[] ReadPrices(string path) => File.ReadAllLines(path)
        .Where(line => line.Length > 0)
        .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("Price").GetDecimal())
        .ToArray();
}
