using System.Reflection;
using FluentAssertions;
using Meridian.Application.Setup;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Setup Assistant remediation steps name a repository document for the operator to read. These
/// paths are plain strings, so a moved or retired document would go unnoticed: the
/// live-execution step pointed at a redirect stub in the retired <c>docs/operations/</c> lane.
/// Every <c>*Documentation</c> constant must name a current document, not a redirect stub.
/// </summary>
public sealed class SetupAssistantDocumentationLinkTests
{
    public static TheoryData<string, string> DocumentationPaths()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in new[] { typeof(SetupAssistantPlanner), typeof(SetupUpgradeReadinessAssessor) })
        {
            var fields = type
                .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(field => field.IsLiteral
                    && field.FieldType == typeof(string)
                    && field.Name.EndsWith("Documentation", StringComparison.Ordinal));
            foreach (var field in fields)
            {
                data.Add($"{type.Name}.{field.Name}", (string)field.GetRawConstantValue()!);
            }
        }

        return data;
    }

    [Fact]
    public void DocumentationConstants_AreDiscovered()
    {
        // Guards the reflection filter: an empty set would make the theory below pass vacuously.
        DocumentationPaths().Should().HaveCountGreaterThanOrEqualTo(4);
    }

    [Theory]
    [MemberData(nameof(DocumentationPaths))]
    public void DocumentationPath_NamesCurrentDocument(string constant, string path)
    {
        path.Should().StartWith("docs/", "{0} is shown to operators as a repository-relative document", constant);
        path.Should().NotStartWith("docs/operations/", "{0} must not route through the retired docs/operations/ lane", constant);

        var fullPath = Path.Combine(FindRepositoryRoot(), path.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(fullPath).Should().BeTrue("{0} names {1}, which must exist", constant, path);

        var header = string.Join('\n', File.ReadLines(fullPath).Take(12));
        header.Should().NotContain("archive-migration-stub", "{0} must name the canonical document, not a redirect stub", constant);
    }

    private static string FindRepositoryRoot()
    {
        var candidate = new DirectoryInfo(AppContext.BaseDirectory);
        while (candidate is not null)
        {
            if (File.Exists(Path.Combine(candidate.FullName, "Meridian.sln")))
            {
                return candidate.FullName;
            }

            candidate = candidate.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }
}
