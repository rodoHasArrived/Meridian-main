using Meridian.Tests.TestHelpers;
using Xunit;

namespace Meridian.Tests.Architecture;

/// <summary>
/// ADR-033 and the entity-master adoption plan: the entity master owns identity, the fund-structure lifecycle
/// owns whether a tenant may post. No posting, ledger, consolidation or intercompany path may read the entity
/// master or its fund-structure links, so an accounting transaction never depends on (or holds a lock in) a
/// cross-context store, and consolidation and intercompany controls stay keyed on fund-structure entity ids.
/// </summary>
public sealed class EntityMasterPostingIsolationTests
{
    private static readonly string[] PostingRoots =
    [
        Path.Combine("src", "Meridian.Ledger"),
        Path.Combine("src", "Meridian.FSharp.Ledger"),
        Path.Combine("src", "Meridian.FinancialOperations"),
        Path.Combine("src", "Meridian.Storage", "Ledger"),
        Path.Combine("src", "Meridian.Application", "Ledger"),
    ];

    private static readonly string[] ForbiddenNeedles =
    [
        "Meridian.Contracts.EntityMaster",
        "IEntityMasterStore",
        "IEntityMasterLinkStore",
        "EntityMasterLinkService",
        "MasterEntityId",
    ];

    [Fact]
    public void PostingPaths_DoNotReadTheEntityMaster()
    {
        var repoRoot = FindRepositoryRoot();
        var offenders = PostingRoots
            .Select(root => Path.Combine(repoRoot, root))
            .Where(Directory.Exists)
            .SelectMany(root => RepositoryFileWalker.EnumerateFiles(root, "*.cs")
                .Concat(RepositoryFileWalker.EnumerateFiles(root, "*.fs")))
            .Where(static file => !IsBuildOutput(file))
            .SelectMany(file =>
            {
                var text = File.ReadAllText(file);
                return ForbiddenNeedles
                    .Where(text.Contains)
                    .Select(needle => $"{Path.GetRelativePath(repoRoot, file)} contains '{needle}'");
            })
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.True(
            offenders.Length == 0,
            "Posting, ledger, consolidation and intercompany paths must not read the entity master (ADR-033):" +
            Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    private static bool IsBuildOutput(string file)
    {
        var separator = Path.DirectorySeparatorChar;
        return file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
            || file.Contains($"{separator}obj{separator}", StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Meridian.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root.");
    }
}
