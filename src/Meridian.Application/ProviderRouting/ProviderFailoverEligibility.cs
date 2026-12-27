using Meridian.Core.Config;
using Meridian.ProviderSdk;

namespace Meridian.Application.ProviderRouting;

/// <summary>What the routing policy decides about one backup listed on a binding.</summary>
public enum ProviderBackupOutcome : byte
{
    /// <summary>The policy lets this backup stand in for an unhealthy primary.</summary>
    Eligible = 0,

    /// <summary>The effective safety mode never activates a backup.</summary>
    FailoverNotAllowedByMode = 1,

    /// <summary>The policy lists permitted backups and this one is not among them.</summary>
    ExcludedByPolicyConnectionList = 2,

    /// <summary>The policy lists permitted provider families and this backup's family is not among them.</summary>
    ExcludedByPolicyFamilyList = 3,

    /// <summary>The backup is not a connection this route can see.</summary>
    NotVisible = 4,

    /// <summary>Refused by the same-institution rule; see <see cref="SameInstitutionFailoverOutcome"/>.</summary>
    PrimaryInstitutionNotStated = 5,

    /// <inheritdoc cref="PrimaryInstitutionNotStated"/>
    BackupInstitutionNotStated = 6,

    /// <inheritdoc cref="PrimaryInstitutionNotStated"/>
    DifferentInstitution = 7,

    /// <inheritdoc cref="PrimaryInstitutionNotStated"/>
    DifferentExternalAccount = 8,

    /// <inheritdoc cref="PrimaryInstitutionNotStated"/>
    DifferentEnvironment = 9,

    /// <inheritdoc cref="PrimaryInstitutionNotStated"/>
    DifferentOwner = 10,

    /// <summary>The binding names one account and the backup does not list it, or has it turned off.</summary>
    BackupAccountUnavailable = 11
}

/// <summary>The policy decision for one backup listed on a binding.</summary>
public readonly record struct ProviderBackupEvaluation(string BackupConnectionId, ProviderBackupOutcome Outcome, string Reason)
{
    public bool IsEligible => Outcome is ProviderBackupOutcome.Eligible;

    /// <summary>True when the same-institution rule, and not a policy list or the mode, refused the backup.</summary>
    public bool IsInstitutionRefusal => Outcome is ProviderBackupOutcome.PrimaryInstitutionNotStated
        or ProviderBackupOutcome.BackupInstitutionNotStated
        or ProviderBackupOutcome.DifferentInstitution
        or ProviderBackupOutcome.DifferentExternalAccount
        or ProviderBackupOutcome.DifferentEnvironment
        or ProviderBackupOutcome.DifferentOwner;
}

/// <summary>
/// The single policy rule for which of a binding's listed backups may stand in for its primary. The
/// router selects from the eligible ones; the institution view shows every decision. Whether a
/// backup is enabled, offers the capability and matches a particular request's scope is decided per
/// request by the router and is not part of this rule.
/// </summary>
public static class ProviderFailoverEligibility
{
    /// <summary>
    /// The safety mode in force for a binding: the policy's, or the binding's override when the
    /// override is allowed. An override may always tighten; for account capabilities it never relaxes.
    /// </summary>
    public static ProviderSafetyMode ResolveEffectiveMode(
        ProviderCapabilityKind capability, ProviderSafetyMode policyMode, ProviderSafetyMode? bindingOverride)
        => bindingOverride is { } requested && ProviderSafetyModes.IsOverrideAllowed(capability, policyMode, requested)
            ? requested
            : policyMode;

    /// <summary>Evaluates every backup the binding lists, in the order listed.</summary>
    /// <param name="binding">The binding whose <see cref="ProviderBindingConfig.FailoverConnectionIds"/> are evaluated.</param>
    /// <param name="primary">The binding's own connection.</param>
    /// <param name="connections">The connections this route can see, by identifier.</param>
    /// <param name="policy">The effective policy, with any allowed binding override already applied.</param>
    public static IReadOnlyList<ProviderBackupEvaluation> Evaluate(
        ProviderBindingConfig binding,
        ProviderConnectionConfig primary,
        IReadOnlyDictionary<string, ProviderConnectionConfig> connections,
        ProviderSafetyPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(policy);

        var listed = binding.FailoverConnectionIds ?? Array.Empty<string>();
        if (listed.Length == 0)
            return Array.Empty<ProviderBackupEvaluation>();

        var results = new List<ProviderBackupEvaluation>(listed.Length);
        foreach (var id in listed)
        {
            if (!ProviderSafetyModes.AllowsAutomaticFailover(policy.Mode))
            {
                results.Add(new(id, ProviderBackupOutcome.FailoverNotAllowedByMode,
                    $"Safety mode '{policy.Mode}' never activates a backup, so this one is not used."));
                continue;
            }

            if (policy.AllowedFailoverConnectionIds is { Count: > 0 } allowedIds &&
                !allowedIds.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                results.Add(new(id, ProviderBackupOutcome.ExcludedByPolicyConnectionList,
                    $"The policy for '{policy.Capability}' lists the backups it permits, and '{id}' is not one of them."));
                continue;
            }

            connections.TryGetValue(id, out var backup);
            if (policy.AllowedProviderFamilies is { Count: > 0 } allowedFamilies &&
                (backup is null || !allowedFamilies.Contains(backup.ProviderFamilyId, StringComparer.OrdinalIgnoreCase)))
            {
                results.Add(new(id, ProviderBackupOutcome.ExcludedByPolicyFamilyList,
                    $"The policy for '{policy.Capability}' lists the provider families it permits, and '{id}' is not in one of them."));
                continue;
            }

            if (backup is not null && ProviderBindingAccounts.RefusalFor(binding, backup) is { } accountRefusal)
            {
                results.Add(new(id, ProviderBackupOutcome.BackupAccountUnavailable, accountRefusal));
                continue;
            }

            if (policy.Mode != ProviderSafetyMode.SameInstitutionOnly)
            {
                // Health-aware failover accepts any listed backup; the router reports one it cannot find.
                results.Add(new(id, ProviderBackupOutcome.Eligible,
                    $"Safety mode '{policy.Mode}' lets any listed backup stand in for an unhealthy primary."));
                continue;
            }

            if (backup is null)
            {
                results.Add(new(id, ProviderBackupOutcome.NotVisible,
                    $"Backup connection '{id}' is not a connection this route can see."));
                continue;
            }

            var evaluation = ProviderInstitutionIdentity.EvaluateSameInstitutionFailover(primary, backup);
            results.Add(new(id, Map(evaluation.Outcome), evaluation.Reason));
        }

        return results;
    }

    private static ProviderBackupOutcome Map(SameInstitutionFailoverOutcome outcome) => outcome switch
    {
        SameInstitutionFailoverOutcome.Eligible => ProviderBackupOutcome.Eligible,
        SameInstitutionFailoverOutcome.PrimaryInstitutionNotStated => ProviderBackupOutcome.PrimaryInstitutionNotStated,
        SameInstitutionFailoverOutcome.BackupInstitutionNotStated => ProviderBackupOutcome.BackupInstitutionNotStated,
        SameInstitutionFailoverOutcome.DifferentInstitution => ProviderBackupOutcome.DifferentInstitution,
        SameInstitutionFailoverOutcome.DifferentExternalAccount => ProviderBackupOutcome.DifferentExternalAccount,
        SameInstitutionFailoverOutcome.DifferentEnvironment => ProviderBackupOutcome.DifferentEnvironment,
        SameInstitutionFailoverOutcome.DifferentOwner => ProviderBackupOutcome.DifferentOwner,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown same-institution outcome.")
    };
}
