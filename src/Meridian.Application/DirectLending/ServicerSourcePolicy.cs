namespace Meridian.Application.DirectLending;

/// <summary>
/// Server-owned identity namespace and allowed receiving facilities. A source account is
/// the servicer's original collection account, independent of the target cash account.
/// </summary>
public sealed record ServicerSourceBinding(
    string TenantId,
    string EntityId,
    string SourceBindingId,
    string SourceAccountId,
    string FundAccountId,
    string CashAccountId,
    IReadOnlyList<Guid> LoanIds,
    [property: System.Text.Json.Serialization.JsonRequired] bool StableEventIds = true,
    Guid? LedgerBookId = null,
    IReadOnlyList<string>? AuthorizedActors = null,
    IReadOnlyList<string>? TrustedSubmitters = null)
{
    public bool Allows(Guid loanId, string? fundAccountId, string? cashAccountId)
        => LoanIds.Contains(loanId) && FundAccountId == fundAccountId && CashAccountId == cashAccountId;
}

public interface IServicerSourcePolicy
{
    bool IsConfigured => true;

    ServicerSourceBinding? Resolve(string? sourceBindingId, string? sourceAccountId);
}

/// <summary>Authenticated scope supplied by the host for the current operation.</summary>
public sealed record ServicerSourceCaller(string TenantId, string EntityId, string Actor, Guid? LedgerBookId);

/// <summary>
/// A fixed set of server-provisioned bindings. HTTP hosts must supply a caller resolver.
/// Trusted in-process callers may supply a pre-authorized list (for example in tests).
/// </summary>
public sealed class ServicerSourcePolicy : IServicerSourcePolicy
{
    private readonly ServicerSourceBinding[] _bindings;
    private readonly Func<ServicerSourceCaller?>? _current;

    public ServicerSourcePolicy(IEnumerable<ServicerSourceBinding> bindings, Func<ServicerSourceCaller?>? current = null)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        _current = current;
        _bindings = bindings.Select(binding =>
        {
            if (binding is null ||
                Invalid(binding.TenantId) || Invalid(binding.EntityId) || Invalid(binding.SourceBindingId) ||
                Invalid(binding.SourceAccountId) || Invalid(binding.FundAccountId) || Invalid(binding.CashAccountId) ||
                binding.LoanIds is not { Count: > 0 } || binding.LoanIds.Contains(Guid.Empty) ||
                binding.LedgerBookId == Guid.Empty ||
                current is not null && binding.AuthorizedActors is not { Count: > 0 } ||
                binding.AuthorizedActors?.Any(Invalid) == true || binding.TrustedSubmitters?.Any(Invalid) == true ||
                binding.TrustedSubmitters?.Any(actor => binding.AuthorizedActors?.Contains(actor) != true) == true)
            {
                throw new ArgumentException("Invalid servicer source binding or operator entitlement.", nameof(bindings));
            }

            return binding with
            {
                LoanIds = Array.AsReadOnly(binding.LoanIds.ToArray()),
                AuthorizedActors = Array.AsReadOnly((binding.AuthorizedActors ?? []).ToArray()),
                TrustedSubmitters = Array.AsReadOnly((binding.TrustedSubmitters ?? []).ToArray())
            };
        }).ToArray();

        if (_bindings.GroupBy(b => (b.TenantId, b.EntityId, b.SourceBindingId, b.SourceAccountId))
            .Any(group => group.Count() > 1))
        {
            throw new ArgumentException("A servicer source must have a single binding within its scope.", nameof(bindings));
        }

        // The loan registry uses a globally unique LoanId. An operator cannot delegate the
        // same facility to another tenant or posting book by adding a second source profile.
        if (_bindings.SelectMany(b => b.LoanIds.Select(id => (Id: id, Scope: (b.TenantId, b.EntityId, b.LedgerBookId))))
            .GroupBy(item => item.Id).Any(group => group.Select(item => item.Scope).Distinct().Count() > 1))
        {
            throw new ArgumentException("A loan cannot belong to two servicer authority scopes.", nameof(bindings));
        }

        static bool Invalid(string value) => string.IsNullOrWhiteSpace(value) || value != value.Trim();
    }

    public bool IsConfigured => _bindings.Length != 0;

    public ServicerSourceBinding? Resolve(string? sourceBindingId, string? sourceAccountId)
    {
        var caller = _current?.Invoke();
        if (_current is not null && caller is null)
            return null;

        ServicerSourceBinding? selected = null;
        foreach (var binding in _bindings)
        {
            if (caller is not null && (caller.TenantId != binding.TenantId ||
                caller.EntityId != binding.EntityId || caller.LedgerBookId != binding.LedgerBookId ||
                binding.AuthorizedActors?.Contains(caller.Actor, StringComparer.Ordinal) != true))
                continue;

            // A legacy request without selectors can use one unambiguous source. A partial
            // or unrecognized pair must never fall back to a different account.
            if ((sourceBindingId is not null || sourceAccountId is not null) &&
                (binding.SourceBindingId != sourceBindingId || binding.SourceAccountId != sourceAccountId))
                continue;
            if (selected is not null)
                return null;

            // Entitlement to review a source is not authority to assert an event ID for it.
            selected = caller is null || binding.TrustedSubmitters!.Contains(caller.Actor, StringComparer.Ordinal)
                ? binding
                : binding with { StableEventIds = false };
        }

        return selected;
    }
}
