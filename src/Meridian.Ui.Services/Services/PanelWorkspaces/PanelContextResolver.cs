using Meridian.Contracts.Workstation.PanelWorkspaces;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

public enum PanelContextState
{
    /// <summary>Optional and not chosen.</summary>
    NotSet,

    /// <summary>From the linked group or the workspace.</summary>
    Inherited,

    /// <summary>Set on this panel only.</summary>
    Overridden,

    /// <summary>Set around the panel, but this panel cannot apply it.</summary>
    Unsupported,

    /// <summary>Needed or saved, but there is no value that can safely be used.</summary>
    Unresolved
}

public enum PanelContextSource
{
    None,
    Panel,
    Group,
    Workspace
}

public enum PanelContextReason
{
    None,
    Missing,
    NotRestored,
    StaleIdentity,
    AsOfInFuture,
    RangeAfterAsOf
}

/// <param name="Value">The value in force; null unless inherited or overridden.</param>
/// <param name="Withheld">A value that exists but is not being applied.</param>
public sealed record ResolvedPanelDimension(
    string Dimension,
    PanelContextState State,
    PanelContextSource Source = PanelContextSource.None,
    PanelContextValue? Value = null,
    PanelContextValue? Withheld = null,
    PanelContextReason Reason = PanelContextReason.None);

/// <param name="Values">Only values that are in force.</param>
/// <param name="CanLoad">False while anything the panel uses is unresolved, or its capability is missing.</param>
public sealed record ResolvedPanelContext(
    IReadOnlyList<ResolvedPanelDimension> Dimensions,
    IReadOnlyDictionary<string, PanelContextValue> Values,
    bool CanLoad)
{
    /// <summary>True when both would load the same figures.</summary>
    public bool HasSameValues(ResolvedPanelContext? other)
        => other is not null && other.CanLoad == CanLoad && other.Values.Count == Values.Count
            && Values.All(entry => other.Values.TryGetValue(entry.Key, out var value) && value == entry.Value);
}

/// <summary>
/// Resolves the context one panel actually works with, and says where each part came from. Kept in
/// step with the browser's <c>context.ts</c> by the shared conformance vectors.
/// </summary>
public static class PanelContextResolver
{
    /// <summary>Stable key for "this record", ignoring its label. Null for dates, which cannot go stale.</summary>
    public static string? IdentityKey(string dimension, PanelContextValue? value)
        => value?.Id is null ? null : value.RunId is null ? $"{dimension}:{value.Id}" : $"{dimension}:{value.Id}|{value.RunId}";

    public static ResolvedPanelContext Resolve(
        PanelWorkspaceDocument document,
        PanelInstance panel,
        DateOnly today,
        IReadOnlySet<string>? staleIdentities = null)
    {
        var catalog = PanelWorkspaceCatalog.Current;
        var capability = catalog.FindPanel(panel.Type);
        var group = document.Groups.FirstOrDefault(entry => entry.Id == panel.GroupId);
        (PanelContextSource Source, PanelContextScope? Scope)[] scopes =
        [
            (PanelContextSource.Panel, panel.Overrides), (PanelContextSource.Group, group?.Context), (PanelContextSource.Workspace, document.Context)
        ];
        var dimensions = catalog.DimensionIds.Select(dimension => ResolveOne(dimension, capability, scopes, today, staleIdentities)).ToList();

        var asOf = dimensions.First(static entry => entry.Dimension == PanelContextDimensions.AsOf).Value?.Date;
        var range = dimensions.FindIndex(static entry => entry.Dimension == PanelContextDimensions.DateRange);
        if (asOf is not null && dimensions[range].Value is { } value && value.From > asOf)
            dimensions[range] = dimensions[range] with { State = PanelContextState.Unresolved, Reason = PanelContextReason.RangeAfterAsOf, Value = null, Withheld = value };

        return new(
            dimensions,
            dimensions.Where(static entry => entry.Value is not null).ToDictionary(static entry => entry.Dimension, static entry => entry.Value!),
            capability is not null && dimensions.All(static entry => entry.State != PanelContextState.Unresolved));
    }

    private static ResolvedPanelDimension ResolveOne(
        string dimension,
        PanelCapability? capability,
        (PanelContextSource Source, PanelContextScope? Scope)[] scopes,
        DateOnly today,
        IReadOnlySet<string>? staleIdentities)
    {
        // The nearest scope that says anything decides, including "this could not be restored".
        var (source, scope) = scopes.FirstOrDefault(entry =>
            entry.Scope is not null && (entry.Scope.Unresolved.Contains(dimension) || entry.Scope.Values.ContainsKey(dimension)));
        var value = scope?.Find(dimension);
        var lost = scope?.Unresolved.Contains(dimension) == true;

        if (capability?.Uses(dimension) != true)
            return scope is null ? new(dimension, PanelContextState.NotSet) : new(dimension, PanelContextState.Unsupported, source, Withheld: value);
        if (lost)
            return Blocked(PanelContextReason.NotRestored);
        if (value is null)
            return capability.RequiredContext.Contains(dimension) ? Blocked(PanelContextReason.Missing) : new(dimension, PanelContextState.NotSet);
        if (IdentityKey(dimension, value) is { } key && staleIdentities?.Contains(key) == true)
            return Blocked(PanelContextReason.StaleIdentity);
        if (value.Date > today)
            return Blocked(PanelContextReason.AsOfInFuture);
        return new(dimension, source == PanelContextSource.Panel ? PanelContextState.Overridden : PanelContextState.Inherited, source, value);

        ResolvedPanelDimension Blocked(PanelContextReason reason) => new(dimension, PanelContextState.Unresolved, source, Withheld: value, Reason: reason);
    }

    public static string FormatValue(PanelContextValue? value) => value switch
    {
        null => string.Empty,
        { Date: { } date } => PanelWorkspaceCodec.FormatDate(date),
        { From: { } from, To: { } to } => $"{PanelWorkspaceCodec.FormatDate(from)} to {PanelWorkspaceCodec.FormatDate(to)}",
        _ => value.Symbol is not null && value.Symbol != value.Label ? $"{value.Label} ({value.Symbol})" : value.Label ?? string.Empty
    };

    /// <summary>Short state name for a chip: where the value came from, or why it is not in force.</summary>
    public static string StateLabel(ResolvedPanelDimension entry, PanelGroup? group) => entry.State switch
    {
        PanelContextState.Inherited => entry.Source == PanelContextSource.Group ? group?.Name ?? "Linked group" : "Workspace",
        PanelContextState.Overridden => "This panel only",
        PanelContextState.Unsupported => "Not applied",
        PanelContextState.Unresolved => entry.Reason == PanelContextReason.Missing ? "Needed" : "Unresolved",
        _ => "Not set"
    };

    /// <summary>One plain sentence for a context entry.</summary>
    public static string Describe(ResolvedPanelDimension entry, PanelGroup? group)
    {
        var definition = PanelWorkspaceCatalog.Current.Dimension(entry.Dimension);
        var from = entry.Source switch
        {
            PanelContextSource.Panel => "this panel",
            PanelContextSource.Group => group?.Name ?? "linked group",
            _ => "the workspace"
        };
        switch (entry.State)
        {
            case PanelContextState.Inherited:
                return $"{definition.Label}: {FormatValue(entry.Value)}, from {from}.";
            case PanelContextState.Overridden:
                return $"{definition.Label}: {FormatValue(entry.Value)}, set on this panel only.";
            case PanelContextState.Unsupported:
                var subject = entry.Withheld is null ? "this is" : $"{FormatValue(entry.Withheld)} is";
                return $"{definition.Label}: {subject} set for {from}, but this panel cannot apply it."
                    + (definition.FinancialScope ? " The figures here are not limited by it." : string.Empty);
            case PanelContextState.Unresolved:
                return $"{definition.Label}: " + entry.Reason switch
                {
                    PanelContextReason.NotRestored => "the saved value could not be restored. Choose it again.",
                    PanelContextReason.StaleIdentity => "the saved record no longer exists or is no longer available to you.",
                    PanelContextReason.AsOfInFuture => "the as-of date has not happened yet.",
                    PanelContextReason.RangeAfterAsOf => "the date range starts after the as-of date.",
                    _ => "choose a value to load this panel."
                };
            default:
                return $"{definition.Label}: not set.";
        }
    }
}
