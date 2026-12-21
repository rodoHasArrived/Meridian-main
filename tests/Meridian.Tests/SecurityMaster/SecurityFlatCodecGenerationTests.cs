using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Holds the committed flat-codec arms to the binding table. Both generated files are ordinary
/// source, compiled with the rest; these tests regenerate them from
/// <see cref="SecurityAssetTermsCodecBindings"/> and fail when the committed text differs, so the
/// table is the only place a generated class's codec is edited. Set
/// <c>MERIDIAN_ACCEPT_GENERATED_CODEC=1</c> to write the regenerated files instead of comparing.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SecurityFlatCodecGenerationTests
{
    [Fact]
    public void TheCommittedDecodeArms_AreWhatTheBindingTableGenerates()
        => AssertCommitted(SecurityFlatCodecGenerator.DecodePath, SecurityFlatCodecGenerator.GenerateDecode());

    [Fact]
    public void TheCommittedWriterArms_AreWhatTheBindingTableGenerates()
        => AssertCommitted(SecurityFlatCodecGenerator.WriterPath, SecurityFlatCodecGenerator.GenerateWriter());

    [Fact]
    public void GeneratedClasses_AreDeclaredCatalogClasses_ListedOnce()
    {
        var generated = SecurityAssetTermsCodecBindings.Classes.Select(static binding => binding.AssetClass).ToArray();

        generated.Should().OnlyHaveUniqueItems();
        generated.Should().BeSubsetOf(SecurityAssetTermsSchema.AssetClasses);
        SecurityMasterMapping.GeneratedDecodeClasses.Should().Equal(generated,
            "the decode arms compiled into the mapping are the table's classes");
    }

    [Fact]
    public void ExecutableCodecContributions_CoverEveryImplementedClassExactlyOnce()
    {
        SecurityMasterMapping.AssetPackDecodeClasses.Should().OnlyHaveUniqueItems();
        SecurityMasterMapping.AssetPackDecodeClasses.Should().BeEquivalentTo(SecurityAssetClassCatalog.AssetClasses);
        SecurityMasterMapping.AssetPackDecodeClasses.Should().BeEquivalentTo(
            SecurityAssetTermsCodecBindings.Classes.Select(static binding => binding.AssetClass).Append("CustomAsset"),
            "profile-owned CustomAsset is the sole codec outside the generated class bindings");
    }

    [Fact]
    public void CodecComposition_RejectsMissingDuplicateAndUnimplementedClasses()
    {
        var classes = SecurityAssetClassCatalog.AssetClasses;
        Action missing = () => SecurityMasterMapping.EnsureAssetPackCodecCoverage(classes.Skip(1));
        Action duplicate = () => SecurityMasterMapping.EnsureAssetPackCodecCoverage(classes.Append(classes[0]));
        Action unimplemented = () => SecurityMasterMapping.EnsureAssetPackCodecCoverage(classes.Append("ExchangeTradedFund"));

        missing.Should().Throw<InvalidOperationException>().WithMessage("*Missing:*");
        duplicate.Should().Throw<InvalidOperationException>().WithMessage("*Duplicate*");
        unimplemented.Should().Throw<InvalidOperationException>().WithMessage("*unknown:*ExchangeTradedFund*");
    }

    [Fact]
    public void BondCouponDiagnosticHook_PrecedesTheGeneratedRequiredDateRead()
    {
        var effectiveFrom = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        var request = new CreateSecurityRequest(
            SecurityId: Guid.NewGuid(),
            AssetClass: "Bond",
            CommonTerms: JsonSerializer.SerializeToElement(new { displayName = "Diagnostic order", currency = "USD" }),
            AssetSpecificTerms: JsonSerializer.SerializeToElement(new { couponType = "Floating" }),
            Identifiers: [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, "CODEC-HOOK", true, effectiveFrom)],
            EffectiveFrom: effectiveFrom,
            SourceSystem: "codec-tests",
            UpdatedBy: "codec-tests",
            SourceRecordId: null,
            Reason: "Preserve the coupon diagnostic before required maturity.");

        Action decode = () => SecurityMasterMapping.ToCreateCommand(request);

        decode.Should().Throw<InvalidOperationException>().WithMessage("*floatingIndex*");
    }

    [Theory]
    [MemberData(nameof(GeneratedClasses))]
    public void EveryDeclaredKeyOfAGeneratedClass_IsWrittenByExactlyOneRow(string assetClass)
        => AssertWriterCoverage(assetClass);

    internal static void AssertWriterCoverage(string assetClass)
    {
        // rateUnit and bondWorkflow are written by the snapshot wrapper after the class's own
        // document is stamped (bondWorkflow absent, not null, when undeclared), the declared-schedule
        // containers by the generated version branches, and a read-only field (AuthoringEnabled
        // false, e.g. cashFlowContract) is not written by the codec at all.
        var binding = SecurityAssetTermsCodecBindings.ByAssetClass[assetClass];
        string[] versioned = binding.VersionedSchedules ? ["scheduleConventions", "callSchedule", "putSchedule"] : [];
        string[] writtenAfterStamping = ["rateUnit", "bondWorkflow"];
        var declared = SecurityAssetTermsSchema.Fields(assetClass)
            .Where(static field => field.AuthoringEnabled)
            .Select(static field => field.Key)
            .Where(key => !writtenAfterStamping.Contains(key) && !versioned.Contains(key))
            .ToArray();
        var written = binding.Members
            .Where(static row => row.Key is not null && !row.DecodeOnly)
            .Select(static row => row.Key!)
            .ToArray();

        if (binding.VersionedSchedules)
        {
            SecurityAssetTermsSchema.Fields(assetClass).Select(static field => field.Key)
                .Should().Contain(versioned, $"{assetClass} is flagged as carrying the declared-schedule containers");
        }

        written.Should().OnlyHaveUniqueItems();
        written.Should().BeEquivalentTo(declared, $"the {assetClass} rows must write exactly the keys the schema declares");
    }

    public static TheoryData<string> GeneratedClasses()
    {
        var data = new TheoryData<string>();
        foreach (var binding in SecurityAssetTermsCodecBindings.Classes)
        {
            data.Add(binding.AssetClass);
        }

        return data;
    }

    private static void AssertCommitted(string relativePath, string generated)
    {
        var path = Path.Combine(FindRepositoryRoot(), relativePath);
        if (Environment.GetEnvironmentVariable("MERIDIAN_ACCEPT_GENERATED_CODEC") == "1")
        {
            File.WriteAllText(path, generated);
            return;
        }

        File.Exists(path).Should().BeTrue($"{relativePath} is generated and committed");
        File.ReadAllText(path).ReplaceLineEndings("\n").Should().Be(generated,
            $"{relativePath} must be regenerated from the binding table, not edited");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Unable to locate the repository root from the test output directory.");
    }
}
