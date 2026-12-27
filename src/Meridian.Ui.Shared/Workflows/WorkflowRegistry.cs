using Meridian.Core.Diagnostics;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>
/// Indexes workflow definitions and resolves actions from ids, inbox kinds, and API routes.
/// </summary>
public sealed class WorkflowRegistry : IWorkflowActionCatalog
{
    private readonly IReadOnlyList<WorkflowDefinitionDto> _definitions;
    private readonly IReadOnlyList<WorkflowActionDto> _actions;
    private readonly Dictionary<string, WorkflowActionDto> _actionsById;
    private readonly Dictionary<OperatorWorkItemKindDto, WorkflowActionDto> _actionsByWorkItemKind;

    private readonly Dictionary<string, List<WorkflowDefinitionDto>> _memberships = new(StringComparer.OrdinalIgnoreCase);

    public WorkflowRegistry(IEnumerable<IWorkflowDefinitionProvider> providers)
    {
        var providerList = providers?.ToArray() ?? [];
        if (providerList.Length == 0)
        {
            providerList = [new BuiltInWorkflowDefinitionProvider()];
        }

        var sources = providerList
            .SelectMany(provider => provider.GetWorkflowDefinitions()
                .Select(definition => (Definition: Snapshot(definition), Owner: provider.GetType().FullName ?? provider.GetType().Name)))
            .OrderBy(static item => item.Definition.WorkspaceId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.Definition.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static item => item.Definition.WorkflowId, StringComparer.Ordinal)
            .ThenBy(static item => item.Owner, StringComparer.Ordinal)
            .ToArray();

        var workflowOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var actions = new Dictionary<string, (WorkflowActionDto Action, string Source)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (workflow, owner) in sources)
        {
            ExtensionDiagnostics.Validate(workflow.WorkflowId, owner, owner);
            if (!workflowOwners.TryAdd(workflow.WorkflowId, owner))
                throw ExtensionDiagnostics.Conflict("workflow", workflow.WorkflowId, workflowOwners[workflow.WorkflowId], owner);

            var source = $"{owner}/{workflow.WorkflowId}";
            foreach (var action in workflow.Actions)
            {
                ExtensionDiagnostics.Validate(action.ActionId, owner, source);
                if (actions.TryAdd(action.ActionId, (action, source)))
                {
                    _memberships.Add(action.ActionId, [workflow]);
                    continue;
                }

                var previous = actions[action.ActionId];
                var memberships = _memberships[action.ActionId];
                if (ReferenceEquals(memberships[^1], workflow) || !IsSameAction(previous.Action, action))
                    throw ExtensionDiagnostics.Conflict("workflow action", action.ActionId, previous.Source, source);

                memberships.Add(workflow);
            }
        }

        _definitions = Array.AsReadOnly(sources.Select(static item => item.Definition).ToArray());
        _actions = Array.AsReadOnly(actions.Values.Select(static item => item.Action)
            .OrderBy(static action => action.ActionId, StringComparer.OrdinalIgnoreCase).ToArray());

        // Reserve every canonical ID before resolving aliases, regardless of provider order.
        _actionsById = _actions.ToDictionary(static action => action.ActionId, StringComparer.OrdinalIgnoreCase);
        _actionsByWorkItemKind = [];
        foreach (var action in _actions)
        {
            foreach (var alias in action.Aliases)
            {
                if (string.IsNullOrWhiteSpace(alias))
                    continue;
                if (!_actionsById.TryAdd(alias, action))
                {
                    var previous = _actionsById[alias];
                    throw ExtensionDiagnostics.Conflict("workflow alias", alias,
                        $"{actions[previous.ActionId].Source}/{previous.ActionId}",
                        $"{actions[action.ActionId].Source}/{action.ActionId}");
                }
            }

            if (action.WorkItemKind is not { } kind || _actionsByWorkItemKind.TryAdd(kind, action))
                continue;

            // The records workflow owns explicit break-queue routes. Unrouted inbox
            // breaks open the reconciliation review. No other implicit override is allowed.
            var existing = _actionsByWorkItemKind[kind];
            if (kind == OperatorWorkItemKindDto.ReconciliationBreak &&
                existing.ActionId == WorkflowActionIds.AccountingRecordsReviewReconciliationCases &&
                action.ActionId == WorkflowActionIds.AccountingReviewReconciliation)
            {
                _actionsByWorkItemKind[kind] = action;
                continue;
            }

            throw ExtensionDiagnostics.Conflict("work item kind", kind.ToString(),
                actions[existing.ActionId].Source, actions[action.ActionId].Source);
        }
    }

    private static WorkflowDefinitionDto Snapshot(WorkflowDefinitionDto workflow) => workflow with
    {
        EvidenceTags = Array.AsReadOnly(workflow.EvidenceTags.ToArray()),
        MarketPatternTags = Array.AsReadOnly(workflow.MarketPatternTags.ToArray()),
        Actions = Array.AsReadOnly(workflow.Actions.Select(static action => action with
        {
            RoutePrefixes = Array.AsReadOnly(action.RoutePrefixes.ToArray()),
            RouteContains = Array.AsReadOnly(action.RouteContains.ToArray()),
            Aliases = Array.AsReadOnly(action.Aliases.ToArray())
        }).ToArray())
    };

    private static bool IsSameAction(WorkflowActionDto left, WorkflowActionDto right)
        => left with { RoutePrefixes = right.RoutePrefixes, RouteContains = right.RouteContains, Aliases = right.Aliases } == right
           && left.RoutePrefixes.SequenceEqual(right.RoutePrefixes)
           && left.RouteContains.SequenceEqual(right.RouteContains)
           && left.Aliases.SequenceEqual(right.Aliases);

    internal IReadOnlyList<WorkflowDefinitionDto> GetMemberships(WorkflowActionDto action)
        => _memberships[action.ActionId];

    public static WorkflowRegistry CreateDefault()
        => new([new BuiltInWorkflowDefinitionProvider()]);

    public IReadOnlyList<WorkflowDefinitionDto> GetWorkflowDefinitions() => _definitions;

    public IReadOnlyList<WorkflowActionDto> GetActions() => _actions;

    public WorkflowActionDto? ResolveAction(string? actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId))
        {
            return null;
        }

        return _actionsById.TryGetValue(actionId, out var action) ? action : null;
    }

    public WorkflowActionDto? ResolveOperatorWorkItem(OperatorWorkItemDto? workItem)
    {
        if (workItem is null)
        {
            return null;
        }

        var explicitTarget = ResolveRoute(workItem.TargetRoute);
        if (explicitTarget is not null)
        {
            return explicitTarget;
        }

        if (_actionsByWorkItemKind.TryGetValue(workItem.Kind, out var kindTarget))
        {
            return kindTarget;
        }

        return null;
    }

    public WorkflowActionDto? ResolveRoute(string? targetRoute)
    {
        if (string.IsNullOrWhiteSpace(targetRoute))
        {
            return null;
        }

        var normalizedRoute = NormalizeRoute(targetRoute);
        foreach (var action in _actions)
        {
            if (action.RoutePrefixes.Any(prefix => RouteEqualsOrStartsWith(normalizedRoute, prefix)) ||
                action.RouteContains.Any(fragment => normalizedRoute.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
            {
                return action;
            }
        }

        return null;
    }

    public string ResolveTargetPageTag(string? actionId, string fallbackPageTag)
    {
        var action = ResolveAction(actionId);
        return string.IsNullOrWhiteSpace(action?.TargetPageTag)
            ? fallbackPageTag
            : action.TargetPageTag;
    }

    private static string NormalizeRoute(string targetRoute)
        => targetRoute.Split('?', 2)[0].TrimEnd('/');

    private static bool RouteEqualsOrStartsWith(string route, string knownRoute)
    {
        if (string.IsNullOrWhiteSpace(knownRoute))
        {
            return false;
        }

        var normalizedKnownRoute = knownRoute.TrimEnd('/');
        return string.Equals(route, normalizedKnownRoute, StringComparison.OrdinalIgnoreCase) ||
               route.StartsWith($"{normalizedKnownRoute}/", StringComparison.OrdinalIgnoreCase);
    }
}
