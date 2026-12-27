using FluentAssertions;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Ratchet against a new copy of the report-writer grid checks in the shared UI layer. The
/// fallback checks were written five times in <c>Meridian.Ui.Shared</c> and had drifted on the
/// column-dictionary rule before they were consolidated into
/// <c>Meridian.Reporting.ReadModels.ReportWriterGridValidation</c> (see
/// <c>docs/engineering/dead-code-inventory.md</c>, 2026-12-21 pass). This is a tripwire on the
/// check id, not a proof that no other spelling exists.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class ReportWriterGridValidationRatchetTests
{
    private const string SharedOwner = "src/Meridian.Reporting.ReadModels/ReportWriterGridValidation.cs";

    [Fact]
    public void OnlyTheSharedOwner_BuildsTheColumnDictionaryCheck_InReportingAndUi()
    {
        var root = FindRepositoryRoot();
        var sites = new[] { "Meridian.Ui.Shared", "Meridian.Reporting.ReadModels" }
            .SelectMany(project => RepositoryFileWalker.EnumerateFiles(Path.Combine(root, "src", project), "*.cs"))
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Where(relative => !relative.Contains("/bin/", StringComparison.Ordinal)
                && !relative.Contains("/obj/", StringComparison.Ordinal))
            .Where(relative => File.ReadAllText(Path.Combine(root, relative))
                .Contains("\"column-dictionary\"", StringComparison.Ordinal))
            .ToArray();

        sites.Should().Equal(
            [SharedOwner],
            "the fallback grid checks are built by ReportWriterGridValidation.BuildFallbackChecks; "
            + "a second copy is how the column-dictionary rule drifted before");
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

        throw new InvalidOperationException("Unable to locate Meridian repository root from test output directory.");
    }
}
