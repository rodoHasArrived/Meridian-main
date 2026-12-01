namespace Meridian.Rehearsal.Tests.Scenarios;

/// <summary>
/// Reads item ids and exit-criterion counts from the canonical roadmap registry. The registry is
/// kept in one canonical layout (checked by <c>tests/scripts/test_canonical_roadmap_yaml.py</c>),
/// so a line reader is enough and no YAML package is needed.
/// </summary>
public static class RoadmapExitCriteria
{
    public static string RegistryPath() => Path.Combine(RepositoryRoot.Find(), "docs", "roadmap", "data", "roadmap-items.yml");

    public static IReadOnlyDictionary<string, int> Load() => Parse(File.ReadLines(RegistryPath()));

    public static IReadOnlyDictionary<string, int> Parse(IEnumerable<string> lines)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        string? current = null;
        var inCriteria = false;
        foreach (var line in lines)
        {
            if (line.StartsWith("  - id: ", StringComparison.Ordinal))
            {
                current = line["  - id: ".Length..].Trim().Trim('"');
                counts[current] = 0;
                inCriteria = false;
            }
            else if (current is not null && line.StartsWith("    ", StringComparison.Ordinal) && line.Length > 4 && line[4] != ' ' && line[4] != '-')
            {
                inCriteria = line.StartsWith("    exit_criteria:", StringComparison.Ordinal);
            }
            else if (inCriteria && line.StartsWith("      - ", StringComparison.Ordinal))
            {
                counts[current!]++;
            }
        }

        return counts;
    }

    /// <summary>Every coverage entry that names an unknown item or a criterion the item does not have.</summary>
    public static IReadOnlyList<string> Violations(RehearsalScenario scenario, IReadOnlyDictionary<string, int> registry)
    {
        var violations = new List<string>();
        foreach (var checkpoint in scenario.Checkpoints)
        {
            foreach (var coverage in checkpoint.Covers)
            {
                if (!registry.TryGetValue(coverage.Item, out var count))
                {
                    violations.Add($"{scenario.Id}/{checkpoint.Id}: unknown roadmap item '{coverage.Item}'");
                    continue;
                }

                foreach (var index in coverage.Criteria.Where(index => index > count))
                    violations.Add($"{scenario.Id}/{checkpoint.Id}: {coverage.Item} has {count} exit criteria, not {index}");
            }
        }

        return violations;
    }
}
