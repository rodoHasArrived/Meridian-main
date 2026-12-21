using System.Diagnostics;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Validation;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Domain;
using Meridian.Storage.SecurityMaster;
using Meridian.Storage.SecurityMaster.AssetPacks;
using Microsoft.FSharp.Reflection;
using Xunit.Abstractions;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Unit")]
public sealed class SecurityAssetClassIntegrationTests(ITestOutputHelper output)
{
    [Fact]
    public void DeclarationAlone_ReportsAllMissingComponentsTogether()
    {
        var declaration = new SecurityAssetClassDeclaration("SyntheticNote", "Other", "Synthetic", "SyntheticNote");

        Diagnose(declaration).Should().Equal(
            "SecurityAssetClassModules entry",
            "SecurityAssetTermsSchema fields",
            "SecurityKind union case",
            "F# AssetClassRegistry classification",
            "SecurityAssetTermsCodecBindings writer binding",
            "generated decoder",
            "asset pack decoder",
            "SecurityAssetValidationModules contribution",
            "SecurityTermsStorageModules projection disposition",
            "SecurityAssetPackRegistry readiness row",
            "SecurityAssetTermsSchemaRoundTripTests.FullPayloads fixture");
    }

    [Fact]
    public void HandWrittenWriter_DoesNotRequireGeneratedCodec()
    {
        var declaration = new SecurityAssetClassDeclaration("SyntheticProfile", "Other", null, "SyntheticProfile",
            HandWrittenWriterArm: true);

        var gaps = Diagnose(declaration);

        gaps.Should().Contain("asset pack decoder")
            .And.NotContain("generated decoder")
            .And.NotContain("SecurityAssetTermsCodecBindings writer binding");
    }

    public static IEnumerable<object[]> Declarations()
        => SecurityAssetClassDeclarations.All.Select(static declaration => new object[] { declaration.Name });

    [Theory]
    [MemberData(nameof(Declarations))]
    public void EveryDeclaration_HasItsIntegrationComponents(string name)
    {
        var gaps = Diagnose(SecurityAssetClassDeclarations.All.Single(item => item.Name == name));

        gaps.Should().BeEmpty($"{name} must be integrated across the Security Master");
    }

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyCollection<string>>> MigrationTables =
        new(SecurityTermsProjectionRegistryTests.ReadShippedMigrationDdl);

    private List<string> Diagnose(SecurityAssetClassDeclaration declaration)
    {
        var name = declaration.Name;
        var gaps = new List<string>();

        // Some registries reject incomplete composition at type initialization. Keep checking
        // independent contributions and preserve the underlying refusal in the report.
        bool Check(string component, Func<bool> probe)
        {
            try
            {
                if (probe())
                    return true;
                gaps.Add(component);
            }
            catch (Exception error)
            {
                gaps.Add($"{component} — {error.GetBaseException().Message}");
            }

            return false;
        }

        Check("SecurityAssetClassModules entry", () =>
            SecurityAssetClassModules.Find(name) is { } module
            && module.Descriptor.AssetClass == name
            && module.UsesOpaqueProfileCodec == declaration.HandWrittenWriterArm);
        Check("SecurityAssetTermsSchema fields", () => SecurityAssetTermsSchema.AssetClasses.Contains(name));
        Check("SecurityKind union case", () =>
            FSharpType.GetUnionCases(typeof(SecurityKind), null).Any(item => item.Name == name));
        Check("F# AssetClassRegistry classification", () => AssetClassRegistry.assetClasses.Contains(name));

        if (!declaration.HandWrittenWriterArm)
        {
            if (Check("SecurityAssetTermsCodecBindings writer binding", () =>
                SecurityAssetTermsCodecBindings.ByAssetClass.ContainsKey(name)))
            {
                Check("generated writer field coverage", () =>
                {
                    SecurityFlatCodecGenerationTests.AssertWriterCoverage(name);
                    return true;
                });
                Check("generated flat-writer-dispatch", () =>
                {
                    var region = SecurityClassPlumbingGenerator.GenerateAll([declaration], SecurityAssetTermsCodecBindings.ByAssetClass)
                        .Single(item => item.Id == "flat-writer-dispatch");
                    var (_, lines, start, end) = SecurityClassPlumbingGenerationTests.ReadRegion(region);
                    return lines.GetRange(start + 1, end - start - 1).Contains(region.Lines.Single());
                });
            }

            Check("generated decoder", () => SecurityMasterMapping.GeneratedDecodeClasses.Contains(name));
        }

        Check("asset pack decoder", () => SecurityMasterMapping.AssetPackDecodeClasses.Contains(name));
        Check("SecurityAssetValidationModules contribution", () =>
            SecurityAssetValidationModules.All.Count(item => item.AssetClass == name) == 1
            && AssetClassValidatorRegistry.CreateDefault().TryGetValidator(name, out _));
        SecurityTermsStorageContribution? storage = null;
        Check("SecurityTermsStorageModules projection disposition", () =>
        {
            storage = SecurityTermsStorageModules.All.SingleOrDefault(item => item.AssetClass == name);
            return storage is not null;
        });
        Check("SecurityAssetPackRegistry readiness row", () =>
            SecurityAssetPackRegistry.ReadinessSpecifications.Count(item => item.AssetClass == name) == 1);

        SecurityProjectionRecord? projection = null;
        if (SecurityAssetTermsSchemaRoundTripTests.FullPayloads.TryGetValue(name, out var payload))
        {
            var timer = Stopwatch.StartNew();
            Check("byte-stable decoder and writer round trip", () =>
            {
                projection = SecurityAssetTermsSchemaRoundTripTests.AssertRoundTripIsByteStable(name, payload);
                return true;
            });
            output.WriteLine($"{name} round trip {(projection is null ? "failed" : "passed")} in {timer.Elapsed.TotalMilliseconds:F3} ms");
        }
        else
        {
            gaps.Add("SecurityAssetTermsSchemaRoundTripTests.FullPayloads fixture");
            output.WriteLine($"{name} round trip blocked by missing fixture");
        }

        if (storage is not null)
        {
            Check("projection writer fan-out", () =>
            {
                var writers = PostgresSecurityMasterStore.ProjectionWritersFor(null, name);
                return storage.ProjectionKind == SecurityTermsProjectionKind.TermsJsonOnly
                    ? writers.Count == 0
                    : writers.SequenceEqual([name]);
            });
        }

        if (storage?.Descriptor is { } descriptor)
        {
            Check("projection migration tables and columns", () =>
            {
                SecurityTermsProjectionRegistryTests.AssertProjectionTables(MigrationTables.Value, descriptor);
                return true;
            });
            if (projection is not null)
                Check("canonical payload projection", () =>
                    PostgresSecurityMasterStore.TryBuildTermsProjection(descriptor, projection, out _));
        }

        output.WriteLine($"{name} has {gaps.Count} integration gaps. {string.Join(", ", gaps)}");
        return gaps;
    }
}
