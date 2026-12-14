using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Meridian.Testing.SyntheticFinance;

/// <summary>
/// The retained record of a generated scenario: generator identity, effective configuration,
/// counts and SHA-256 digests of each canonical artifact. Two scenarios with equal digests
/// under the same <see cref="GeneratorVersion"/> contain the same financial records.
/// </summary>
/// <remarks>
/// Reproducibility scope: the digest covers the canonical text form written by
/// <see cref="SyntheticScenarioCanonicalText"/> (invariant culture, ordinal ordering, ISO dates,
/// decimals at their stored scale). It is not promised across generator versions.
/// </remarks>
public sealed record SyntheticScenarioManifest(
    string GeneratorVersion,
    SyntheticScenarioSpec Spec,
    DateOnly FirstSession,
    DateOnly LastSession,
    int InstrumentCount,
    int ReferenceBarCount,
    int SecondaryBarCount,
    int ActivityCount,
    int PlannedDiscrepancyCount,
    IReadOnlyDictionary<string, string> ArtifactDigests,
    string ScenarioDigest)
{
    public static SyntheticScenarioManifest Create(SyntheticScenario scenario)
    {
        var artifacts = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["instruments"] = Digest(SyntheticScenarioCanonicalText.Instruments(scenario)),
            ["reference-bars"] = Digest(SyntheticScenarioCanonicalText.Bars(scenario.ReferenceBars)),
            ["secondary-bars"] = Digest(SyntheticScenarioCanonicalText.Bars(scenario.SecondaryBars)),
            ["activity"] = Digest(SyntheticScenarioCanonicalText.Activity(scenario)),
            ["planned-discrepancies"] = Digest(SyntheticScenarioCanonicalText.Discrepancies(scenario)),
        };

        var combined = new StringBuilder()
            .Append(SyntheticScenarioSpec.GeneratorVersion).Append('\n')
            .Append(SyntheticScenarioCanonicalText.Spec(scenario.Spec)).Append('\n');
        foreach (var (name, digest) in artifacts)
            combined.Append(name).Append('=').Append(digest).Append('\n');

        return new SyntheticScenarioManifest(
            SyntheticScenarioSpec.GeneratorVersion,
            scenario.Spec,
            scenario.Sessions[0],
            scenario.Sessions[^1],
            scenario.Instruments.Count,
            scenario.ReferenceBars.Values.Sum(b => b.Count),
            scenario.SecondaryBars.Values.Sum(b => b.Count),
            scenario.Activity.Count,
            scenario.PlannedDiscrepancies.Count,
            artifacts,
            Digest(combined.ToString()));
    }

    /// <summary>Writes the manifest as indented JSON with an explicit synthetic-data banner.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("notice", "SYNTHETIC DATA - generated for testing; not market, account or investment data.");
            writer.WriteString("generatorVersion", GeneratorVersion);
            writer.WriteString("scenarioDigest", ScenarioDigest);
            writer.WriteString("spec", SyntheticScenarioCanonicalText.Spec(Spec));
            writer.WriteString("firstSession", FirstSession.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            writer.WriteString("lastSession", LastSession.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            writer.WriteNumber("instrumentCount", InstrumentCount);
            writer.WriteNumber("referenceBarCount", ReferenceBarCount);
            writer.WriteNumber("secondaryBarCount", SecondaryBarCount);
            writer.WriteNumber("activityCount", ActivityCount);
            writer.WriteNumber("plannedDiscrepancyCount", PlannedDiscrepancyCount);
            writer.WriteStartObject("artifactDigests");
            foreach (var (name, digest) in ArtifactDigests)
                writer.WriteString(name, digest);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string Digest(string canonical)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
}

/// <summary>Culture-invariant, ordinal canonical text for each scenario artifact.</summary>
public static class SyntheticScenarioCanonicalText
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Spec(SyntheticScenarioSpec spec)
    {
        var faults = spec.EffectiveFaults;
        return string.Join(';',
            "name=" + spec.Name,
            "seed=" + spec.Seed.ToString(Invariant),
            "start=" + spec.StartDate.ToString("yyyy-MM-dd", Invariant),
            "sessions=" + spec.SessionCount.ToString(Invariant),
            "instruments=" + spec.InstrumentCount.ToString(Invariant),
            "trades=" + spec.TradeCount.ToString(Invariant),
            "openingCash=" + spec.OpeningCash.ToString(Invariant),
            "commission=" + spec.CommissionPerFill.ToString(Invariant),
            "split=" + spec.IncludeSplit,
            "dividend=" + spec.IncludeDividend,
            "faults.disagreements=" + faults.ProviderCloseDisagreements.ToString(Invariant),
            "faults.disagreementBps=" + faults.DisagreementBasisPoints.ToString(Invariant),
            "faults.rounding=" + faults.ProviderRoundingDifferences.ToString(Invariant),
            "faults.missing=" + faults.ProviderMissingSessions.ToString(Invariant));
    }

    public static string Instruments(SyntheticScenario scenario)
        => Lines(scenario.Instruments.Select(i => string.Join('|', i.Symbol, i.Currency, i.Regime, D(i.InitialPrice))));

    public static string Bars(IReadOnlyDictionary<string, IReadOnlyList<SyntheticBar>> bars)
        => Lines(bars.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .SelectMany(kv => kv.Value)
            .Select(b => string.Join('|', b.Symbol, Date(b.Session), D(b.Open), D(b.High), D(b.Low), D(b.Close), b.Volume.ToString(Invariant))));

    public static string Activity(SyntheticScenario scenario)
        => Lines(scenario.Activity.Select(a => a switch
        {
            SyntheticTrade t => string.Join('|', t.Sequence.ToString(Invariant), "trade", Date(t.Session), t.Symbol,
                t.FillId.ToString("D"), t.OrderId.ToString("D"), t.Quantity.ToString(Invariant), D(t.Price), D(t.Commission)),
            SyntheticSplit s => string.Join('|', s.Sequence.ToString(Invariant), "split", Date(s.Session), s.Symbol,
                s.CorporateActionId.ToString("D"), D(s.Factor)),
            SyntheticCashDividend d => string.Join('|', d.Sequence.ToString(Invariant), "dividend", Date(d.Session), d.Symbol,
                d.CorporateActionId.ToString("D"), D(d.AmountPerShare)),
            _ => throw new NotSupportedException(a.GetType().Name),
        }));

    public static string Discrepancies(SyntheticScenario scenario)
        => Lines(scenario.PlannedDiscrepancies.Select(p => string.Join('|', p.Symbol, Date(p.Session), p.Kind,
            D(p.ReferenceClose), p.ObservedClose is { } observed ? D(observed) : "unavailable")));

    private static string Lines(IEnumerable<string> lines) => string.Join('\n', lines);

    private static string D(decimal value) => value.ToString(Invariant);

    private static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", Invariant);
}

/// <summary>
/// Writes a failure package (manifest plus the specific mismatch) so a failed generated case can
/// be reproduced from its seed. Files go to an explicit directory, else <c>MERIDIAN_SYNTHETIC_ARTIFACT_DIR</c> when set,
/// otherwise to a <c>synthetic-finance-failures</c> folder beside the test assembly. The writer
/// only creates new files; it never deletes or overwrites anything.
/// </summary>
public static class SyntheticScenarioEvidence
{
    public const string ArtifactDirectoryVariable = "MERIDIAN_SYNTHETIC_ARTIFACT_DIR";
    public const string SeedOverrideVariable = "MERIDIAN_SYNTHETIC_SEEDS";

    /// <summary>
    /// Seeds to run: the comma-separated <c>MERIDIAN_SYNTHETIC_SEEDS</c> override when set (to
    /// reproduce a retained failure), otherwise the supplied defaults.
    /// </summary>
    public static IEnumerable<ulong> Seeds(IEnumerable<ulong> defaults)
    {
        var overrideValue = Environment.GetEnvironmentVariable(SeedOverrideVariable);
        if (string.IsNullOrWhiteSpace(overrideValue))
            return defaults;

        return overrideValue
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture))
            .ToArray();
    }

    public static string WriteFailure(SyntheticScenario scenario, string testName, Exception failure, string? directory = null)
    {
        var root = directory ?? Environment.GetEnvironmentVariable(ArtifactDirectoryVariable);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(AppContext.BaseDirectory, "synthetic-finance-failures");

        Directory.CreateDirectory(root);
        var manifest = scenario.Manifest;
        var path = Path.Combine(root, $"{Sanitize(testName)}-seed{scenario.Spec.Seed.ToString(CultureInfo.InvariantCulture)}-{manifest.ScenarioDigest[..12]}-{Guid.NewGuid():N}.txt");
        var text = new StringBuilder()
            .AppendLine("SYNTHETIC DATA - generated for testing; not market, account or investment data.")
            .AppendLine("test: " + testName)
            .AppendLine($"reproduce: set {SeedOverrideVariable}={scenario.Spec.Seed.ToString(CultureInfo.InvariantCulture)} and rerun the test filtered to '{testName}'")
            .AppendLine("manifest:")
            .AppendLine(manifest.ToJson())
            .AppendLine("failure:")
            .AppendLine(failure.Message)
            .ToString();
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            writer.Write(text);
        return path;
    }

    private static string Sanitize(string value)
        => new(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
}
