namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>How serious a <see cref="StrategyDefinitionDiagnostic"/> is.</summary>
public enum StrategyDiagnosticSeverity
{
    /// <summary>The definition can run, but something in it is probably not what was meant.</summary>
    Warning,

    /// <summary>The definition cannot run until this is fixed.</summary>
    Error
}

/// <summary>One finding about a strategy definition.</summary>
/// <param name="Severity">Whether it blocks the definition from running.</param>
/// <param name="Path">
/// Where it is, as a path into the definition document: for example <c>series[2].expression</c>
/// or <c>rules[0].exits[1].when</c>. Empty for a finding about the definition as a whole.
/// </param>
/// <param name="Message">What is wrong, written for the strategy author.</param>
public sealed record StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity Severity, string Path, string Message)
{
    /// <inheritdoc/>
    public override string ToString() => Path.Length == 0 ? Message : $"{Path}: {Message}";
}

/// <summary>Raised when a strategy definition cannot be compiled into a runnable strategy.</summary>
public sealed class StrategyDefinitionException : Exception
{
    /// <summary>Creates an exception for a single problem.</summary>
    public StrategyDefinitionException(string message)
        : this([new StrategyDefinitionDiagnostic(StrategyDiagnosticSeverity.Error, "", message)])
    {
    }

    /// <summary>Creates an exception carrying every finding.</summary>
    public StrategyDefinitionException(IReadOnlyList<StrategyDefinitionDiagnostic> diagnostics)
        : base(string.Join(Environment.NewLine, diagnostics
            .Where(diagnostic => diagnostic.Severity == StrategyDiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.ToString())))
    {
        Diagnostics = diagnostics;
    }

    /// <summary>Every finding, errors and warnings, in document order.</summary>
    public IReadOnlyList<StrategyDefinitionDiagnostic> Diagnostics { get; }
}

/// <summary>Checks a strategy definition without running it.</summary>
public static class StrategyDefinitionValidator
{
    /// <summary>
    /// Returns every error and warning in <paramref name="definition"/>. A definition with no
    /// errors can be run by <see cref="ComposedStrategy"/> with the same vocabulary.
    /// </summary>
    /// <param name="definition">Definition to check.</param>
    /// <param name="extensions">Vocabulary to check it against; the built-in one when omitted.</param>
    /// <param name="referenceData">Recorded instrument terms the definition may read; none when omitted.</param>
    public static IReadOnlyList<StrategyDefinitionDiagnostic> Validate(
        StrategyDefinition definition, StrategyExtensions? extensions = null, StrategyReferenceData? referenceData = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return CompiledStrategyDefinition.Compile(definition, extensions ?? StrategyExtensions.CreateDefault(), referenceData).Diagnostics;
    }

    /// <summary>
    /// The series the engine evaluates each day, in order: components written out, and a series
    /// calculated for a group replaced by one per member. Empty when the definition cannot be expanded.
    /// </summary>
    /// <param name="definition">Definition to expand.</param>
    /// <param name="extensions">Vocabulary it is written in; the built-in one when omitted.</param>
    public static IReadOnlyList<ExpandedSeries> ExpandedSeries(StrategyDefinition definition, StrategyExtensions? extensions = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var expansion = StrategyDefinitionExpansion.Expand(definition, extensions ?? StrategyExtensions.CreateDefault());
        return expansion.Diagnostics.Any(diagnostic => diagnostic.Severity == StrategyDiagnosticSeverity.Error)
            ? []
            : [.. expansion.Definition.Series.Select(series => new ExpandedSeries(series.Name, series.Expression))];
    }

    /// <summary>True when <paramref name="diagnostics"/> contains no error.</summary>
    public static bool IsRunnable(IReadOnlyList<StrategyDefinitionDiagnostic> diagnostics) =>
        diagnostics.All(diagnostic => diagnostic.Severity != StrategyDiagnosticSeverity.Error);
}
