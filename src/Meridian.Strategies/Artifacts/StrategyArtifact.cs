using System.Globalization;
using System.Text;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Services;

namespace Meridian.Strategies.Artifacts;

public enum StrategyAuthoringRoute
{
    Code,
    Designer,
    QuantScript,
    ComposedResearch
}

/// <summary>The inputs that determine how one retained strategy revision trades.</summary>
public sealed record StrategyArtifact(
    string StrategyId,
    StrategyAuthoringRoute Route,
    string SourceRevision,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<string> Universe,
    string? DataDependency,
    string? ExecutionRealism,
    IReadOnlyDictionary<string, string>? RiskLimits = null,
    StrategyDesignDocument? DesignerDocument = null,
    string? ScriptSource = null,
    string? ComposedDefinitionJson = null)
{
    public const string IdPrefix = "sa1-";
    public const string ComposedResearchPrefix = "composed-research-";

    public static bool IsValidId(string? value) =>
        value is { Length: 68 } && value.StartsWith(IdPrefix, StringComparison.Ordinal)
        && value.AsSpan(IdPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;

    public string ComputeId()
    {
        var canonical = new StringBuilder();
        Append(canonical, "meridian.strategy-artifact.v1");
        Append(canonical, StrategyId);
        Append(canonical, Route.ToString());
        Append(canonical, SourceRevision);
        AppendMap(canonical, Parameters);
        foreach (var symbol in Universe.Select(symbol => symbol.Trim().ToUpperInvariant())
                     .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            Append(canonical, symbol);
        Append(canonical, null);
        Append(canonical, DataDependency);
        Append(canonical, ExecutionRealism);
        AppendMap(canonical, RiskLimits);
        Append(canonical, ScriptSource);
        if (Route == StrategyAuthoringRoute.ComposedResearch)
            Append(canonical, ComposedDefinitionJson);
        if (DesignerDocument is { } document)
        {
            Append(canonical, document.DocumentId);
            Append(canonical, document.Version);
            Append(canonical, document.DatasetReference);
            foreach (var symbol in document.Universe)
                Append(canonical, symbol);
            Append(canonical, null);
            foreach (var cell in document.Cells)
            {
                Append(canonical, cell.CellId);
                Append(canonical, cell.Kind.ToString());
                Append(canonical, cell.Purpose.ToString());
                Append(canonical, cell.Source);
                Append(canonical, cell.DisabledReason);
                foreach (var field in cell.FieldRefs)
                    Append(canonical, field);
                Append(canonical, null);
                AppendMap(canonical, cell.Parameters);
            }
            Append(canonical, null);
            foreach (var transition in document.Transitions)
            {
                Append(canonical, transition.TransitionId);
                Append(canonical, transition.FromCellId);
                Append(canonical, transition.ToCellId);
                Append(canonical, transition.Kind.ToString());
                Append(canonical, transition.Condition);
                Append(canonical, transition.MaxIterations?.ToString(CultureInfo.InvariantCulture));
            }

            // The retained document's authored inputs are bound directly as well as through the
            // realism and risk-limit inputs. Appended only when present, so artifacts of documents
            // without them keep their ids.
            var authoredCosts = DesignerAuthoredInputs.DescribeCosts(document);
            if (authoredCosts.Count > 0)
            {
                Append(canonical, "designer-authored-costs.v1");
                foreach (var (key, value) in authoredCosts)
                {
                    Append(canonical, key);
                    Append(canonical, value);
                }
                Append(canonical, null);
            }

            if (DesignerAuthoredInputs.ToRiskLimitMap(document) is { } authoredLimits)
            {
                Append(canonical, "designer-authored-risk-limits.v1");
                AppendMap(canonical, authoredLimits);
            }
        }

        return IdPrefix + Sha256Digest.ComputeUtf8(canonical.ToString());
    }

    /// <summary>Scoped immutable research identity, deliberately not a deployable executable.</summary>
    public static StrategyArtifact FromComposedResearch(string tenantId, string companyId, string definitionId, StrategyDefinition definition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(definitionId);
        ArgumentNullException.ThrowIfNull(definition);
        var scope = new StringBuilder();
        Append(scope, tenantId);
        Append(scope, companyId);
        Append(scope, definitionId);
        var json = StrategyDefinitionJson.Serialize(definition);
        var dependency = string.Join(",", definition.Series.Where(series => series.EconomicInput is not null)
            .Select(series => series.EconomicInput!.ReceiptSha256).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return new(ComposedResearchPrefix + Sha256Digest.ComputeUtf8(scope.ToString()),
            StrategyAuthoringRoute.ComposedResearch, Sha256Digest.ComputeUtf8(json),
            new Dictionary<string, string>(), definition.Instruments.Select(instrument => instrument.Symbol).ToArray(),
            dependency, null, ComposedDefinitionJson: json);
    }

    public static StrategyArtifact FromCode(
        string strategyId,
        IBacktestStrategy strategy,
        IReadOnlyDictionary<string, string> parameters,
        BacktestRequest request,
        string? dataDependency = null,
        IReadOnlyDictionary<string, string>? riskLimits = null) =>
        new(strategyId, StrategyAuthoringRoute.Code, CodeRevision(strategy.GetType()), CaptureCodeParameters(strategy, parameters),
            request.Symbols ?? [], dataDependency, request.ToRealismDescriptor().ToCanonicalString(), riskLimits);

    public static StrategyArtifact FromDesigner(
        StrategyDesignDocument document,
        IReadOnlyDictionary<string, string>? parameters = null,
        BacktestRequest? request = null) =>
        new(document.DocumentId, StrategyAuthoringRoute.Designer, DesignerDocumentRevision.ComputeHash(document),
            parameters ?? new Dictionary<string, string>(), document.Universe, document.DatasetReference,
            request?.ToRealismDescriptor().ToCanonicalString(), DesignerAuthoredInputs.ToRiskLimitMap(document),
            DesignerDocument: document);

    /// <summary>
    /// Retains a scoped Designer executable independently of a particular replay window or dataset snapshot.
    /// The run input hash separately binds those experiment inputs and the exact saved draft revision.
    /// </summary>
    public static StrategyArtifact FromScopedDesigner(
        StrategyDesignDocument document,
        StrategyRunReadScope scope,
        ExecutionRealismDescriptor realism)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(realism);
        var realismHash = DesignerStrategyVersion.ComputeRealismHash(realism);
        return new(
            DesignerStrategyVersion.ComputeStrategyId(scope, document.DocumentId),
            StrategyAuthoringRoute.Designer,
            DesignerDocumentRevision.ComputeHash(document),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [DesignerStrategyVersion.VersionKey] = DesignerStrategyVersion.Compute(document, realismHash),
                [DesignerStrategyVersion.RealismKey] = realismHash
            },
            document.Universe,
            document.DatasetReference,
            realism.ToCanonicalString(),
            DesignerAuthoredInputs.ToRiskLimitMap(document),
            DesignerDocument: document);
    }

    public static string CodeRevision(Type implementation)
    {
        var revision = $"{implementation.FullName}@{implementation.Module.ModuleVersionId:D}";
        if (string.IsNullOrEmpty(implementation.Assembly.Location))
            return revision;
        using var binary = File.OpenRead(implementation.Assembly.Location);
        return $"{revision}:{Sha256Digest.Compute(binary)}";
    }

    internal static IReadOnlyDictionary<string, string> CaptureCodeParameters(
        IBacktestStrategy strategy, IReadOnlyDictionary<string, string> declared)
    {
        var parameters = new Dictionary<string, string>(declared, StringComparer.OrdinalIgnoreCase);
        switch (strategy)
        {
            case BuyAndHoldLiveStrategy buyAndHold:
                parameters["quantity"] = buyAndHold.QuantityPerSymbol.ToString(CultureInfo.InvariantCulture);
                break;
            case MovingAverageCrossoverLiveStrategy crossover:
                var actual = crossover.EffectiveParameters;
                parameters["fastPeriod"] = actual.FastPeriod.ToString(CultureInfo.InvariantCulture);
                parameters["slowPeriod"] = actual.SlowPeriod.ToString(CultureInfo.InvariantCulture);
                parameters["quantity"] = actual.Quantity.ToString(CultureInfo.InvariantCulture);
                parameters["barBased"] = actual.BarBased ? "true" : "false";
                break;
        }
        return parameters;
    }

    private static void AppendMap(StringBuilder builder, IReadOnlyDictionary<string, string>? values)
    {
        foreach (var pair in (values ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            Append(builder, pair.Key);
            Append(builder, pair.Value);
        }
        Append(builder, null);
    }

    private static void Append(StringBuilder builder, string? value)
    {
        if (value is null)
            builder.Append("-1:");
        else
            builder.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }
}
