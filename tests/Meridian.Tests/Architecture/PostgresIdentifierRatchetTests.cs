using System.Text.RegularExpressions;
using FluentAssertions;
using Meridian.Storage;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Architecture;

/// <summary>
/// Ratchet against new hand-written PostgreSQL identifier checks. Schema and table names are
/// interpolated into SQL text, so the rule that makes that safe lives once, in
/// <see cref="PostgresIdentifier"/>. Before it existed the same check had been written about thirty
/// times, as loops, LINQ and regular expressions that did not all accept the same names.
/// <para>
/// The scan is a tripwire, not a proof: it reads PostgreSQL sources (named <c>Postgres*</c> or
/// importing Npgsql) for the spellings found so far, and it allows a file as a whole.
/// The allowed set may only shrink. Each remaining site differs deliberately from the shared rule
/// (see <c>docs/engineering/dead-code-inventory.md</c>, 2026-12-20 second pass) and moving it is a
/// behavior change that needs its own review.
/// </para>
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class PostgresIdentifierRatchetTests
{
    // Repository-relative, forward-slash paths of the only PostgreSQL sources that may spell the rule.
    private static readonly string[] AllowedSites =
    [
        // Throws InvalidOperationException and accepts a leading digit.
        "src/Meridian.FinancialOperations/OperationsContinuity/PostgresOperationsContinuityStore.cs",
        // Accepts non-ASCII letters (char.IsLetter); narrowing it rejects names it accepts today.
        "src/Meridian.Storage/AssetOperations/PostgresAssetOperationsProjectionStore.cs",
        // The four ledger stores below throw InvalidOperationException and accept a leading digit.
        "src/Meridian.Storage/Ledger/PostgresAccountingConfigurationStore.cs",
        "src/Meridian.Storage/Ledger/PostgresFundProfileTenancyRegistry.cs",
        "src/Meridian.Storage/Ledger/PostgresLedgerCurrencyBackfill.cs",
        "src/Meridian.Storage/Ledger/PostgresLedgerJournalStore.cs",
        // The shared rule itself.
        "src/Meridian.Storage/PostgresIdentifier.cs",
        // Stricter: lower case only, at most 63 characters; the project does not reference Storage.
        "src/Meridian.Strategies/Services/PostgresReconciliationBreakQueueStateStore.cs",
    ];

    private static readonly string[] SkippedPathSegments = ["/bin/", "/obj/", "/node_modules/"];

    [Fact]
    public void TheSourcesSpellingAPostgresIdentifierRule_AreExactlyTheAllowedSites()
    {
        var sites = FindHandWrittenRuleSites();

        sites.Except(AllowedSites, StringComparer.Ordinal).Should().BeEmpty(
            "a PostgreSQL schema, table or column name is checked with PostgresIdentifier.IsValid or "
            + "PostgresIdentifier.Require, never with a new loop or regular expression");
        AllowedSites.Except(sites, StringComparer.Ordinal).Should().BeEmpty(
            "an allowed site that no longer spells the rule must leave AllowedSites so the ratchet only ever shrinks");
    }

    [Fact]
    public void AllowedSites_AreSortedAndDistinct()
    {
        AllowedSites.Should().OnlyHaveUniqueItems();
        AllowedSites.Should().BeInAscendingOrder(StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> FindHandWrittenRuleSites()
    {
        var root = FindRepositoryRoot();
        var sites = new List<string>();
        foreach (var file in RepositoryFileWalker.EnumerateFiles(Path.Combine(root, "src"), "*.cs"))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (SkippedPathSegments.Any(segment => ("/" + relative).Contains(segment, StringComparison.Ordinal)))
            {
                continue;
            }

            var isPostgresSource = Path.GetFileName(file).StartsWith("Postgres", StringComparison.Ordinal);
            var text = File.ReadAllText(file);
            if ((isPostgresSource || text.Contains("using Npgsql", StringComparison.Ordinal))
                && HandWrittenRule().IsMatch(text))
            {
                sites.Add(relative);
            }
        }

        sites.Should().Contain(
            "src/Meridian.Storage/PostgresIdentifier.cs",
            "the scan must find the shared rule; missing it means the source root or the rule moved");
        sites.Sort(StringComparer.Ordinal);
        return sites;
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

    // A character-class regular expression for an identifier, a leading-character test, or a
    // per-character "letter, digit or underscore" test.
    [GeneratedRegex(
        @"\[(?:a-zA-Z|A-Za-z|a-z)_?\]\[[A-Za-z0-9_-]+\]"
        + @"|Is(?:Ascii)?Letter\(\w+\[0\]\)"
        + @"|Is(?:Ascii)?LetterOrDigit\(\w+\)\s*\|\|\s*\w+\s*==\s*'_'"
        + @"|(?:Is(?:Ascii)?LetterOrDigit\(\w+\)|isAsciiAlphanumeric)\s*&&\s*\w+\s*!=\s*'_'",
        RegexOptions.CultureInvariant)]
    private static partial Regex HandWrittenRule();
}
