using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>
/// The account one route is for: the account named by the best-matching binding that names one, whether or
/// not that binding can be used. When it cannot, the route is refused. A binding for another account, or a
/// less specific one for the whole connection, never takes over.
/// </summary>
internal sealed class ProviderRouteAccount
{
    public const string NoSubstitute = "No binding for another account, or for the whole connection, is used instead.";

    private ProviderBindingConfig? _binding;
    private int _scopeRank;

    /// <summary>Why the binding cannot be used at all, or null when it produced a candidate.</summary>
    public string? Refusal { get; private set; }

    /// <summary>Records a binding that matches the route. Bindings of equal rank and priority keep their configured order.</summary>
    public void Consider(ProviderBindingConfig binding, int scopeRank, string? refusal)
    {
        if (ProviderBindingAccounts.Named(binding) is null ||
            _binding is not null && !RanksAbove(scopeRank, binding.Priority))
            return;
        (_binding, _scopeRank, Refusal) = (binding, scopeRank, refusal);
    }

    /// <summary>
    /// The candidate, marked as never selectable when it would change the route's account. A binding for the
    /// whole connection that ranks above the named one was the operator's first choice, so it stays.
    /// </summary>
    public ProviderRouteDecision Apply(ProviderRouteDecision candidate, int bindingScopeRank, int bindingPriority)
    {
        if (_binding is null ||
            string.Equals(candidate.ExternalAccountId, ProviderBindingAccounts.Named(_binding), StringComparison.Ordinal) ||
            candidate.ExternalAccountId is null && RanksAbove(bindingScopeRank, bindingPriority))
            return candidate;
        return candidate with
        {
            IsForAnotherAccount = true,
            PolicyGate = $"Binding '{_binding.BindingId}' names the account for this route. {NoSubstitute}"
        };
    }

    private bool RanksAbove(int scopeRank, int priority)
        => scopeRank > _scopeRank || scopeRank == _scopeRank && priority < _binding!.Priority;
}
