using Meridian.Core.Config;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Application.ProviderRouting;

/// <summary>Why a same-institution backup is, or is not, allowed to stand in for a primary.</summary>
public enum SameInstitutionFailoverOutcome : byte
{
    /// <summary>Same stated institution, same external account and same environment.</summary>
    Eligible = 0,

    /// <summary>The primary connection does not state its institution, so nothing can be compared.</summary>
    PrimaryInstitutionNotStated = 1,

    /// <summary>The backup connection does not state its institution.</summary>
    BackupInstitutionNotStated = 2,

    /// <summary>The two connections state different institutions.</summary>
    DifferentInstitution = 3,

    /// <summary>The two connections name different external accounts, or only one names an account.</summary>
    DifferentExternalAccount = 4,

    /// <summary>One connection is paper and the other live, or their credential environments differ.</summary>
    DifferentEnvironment = 5,

    /// <summary>The two connections are retained for different tenants.</summary>
    DifferentOwner = 6
}

/// <summary>The outcome of comparing a primary connection with one configured backup.</summary>
public readonly record struct SameInstitutionFailoverEvaluation(SameInstitutionFailoverOutcome Outcome, string Reason)
{
    public bool IsEligible => Outcome is SameInstitutionFailoverOutcome.Eligible;
}

/// <summary>
/// The single rule for what "the same institution" means between two connections. The router and the
/// operator's institution view both read it. An institution is only ever the label the operator
/// stated on the connection: it is never inferred from the provider family, the display name or the
/// account number, because two connections sharing an adapter are not thereby one counterparty.
/// </summary>
public static class ProviderInstitutionIdentity
{
    /// <summary>
    /// The comparison key for a stated institution label: trimmed, inner whitespace collapsed and
    /// case folded. Null when no institution was stated. Spelling differences beyond case and spacing
    /// are different institutions; nothing is matched approximately.
    /// </summary>
    public static string? NormalizeKey(string? institutionId)
    {
        var label = NormalizeLabel(institutionId);
        return label?.ToUpperInvariant();
    }

    /// <summary>The stated label with surrounding and repeated whitespace removed; null when blank.</summary>
    public static string? NormalizeLabel(string? institutionId)
    {
        if (string.IsNullOrWhiteSpace(institutionId))
            return null;

        return string.Join(' ', institutionId.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Decides whether <paramref name="backup"/> may stand in for <paramref name="primary"/> under
    /// <see cref="Meridian.ProviderSdk.ProviderSafetyMode.SameInstitutionOnly"/>. A backup is the same
    /// relationship reached another way: the same stated institution, the same external account (or
    /// neither names one) and the same environment. Anything else would silently change whose
    /// account, or which environment, the answer describes.
    /// </summary>
    public static SameInstitutionFailoverEvaluation EvaluateSameInstitutionFailover(
        ProviderConnectionConfig primary,
        ProviderConnectionConfig backup)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(backup);

        // One owner's connection never stands in for another's, whatever labels they share.
        if (!string.Equals(primary.TenantId, backup.TenantId, StringComparison.Ordinal))
        {
            return new(SameInstitutionFailoverOutcome.DifferentOwner,
                $"Backup connection '{backup.ConnectionId}' is not retained for the same owner as '{primary.ConnectionId}'.");
        }

        var primaryKey = NormalizeKey(primary.InstitutionId);
        if (primaryKey is null)
        {
            return new(SameInstitutionFailoverOutcome.PrimaryInstitutionNotStated,
                $"Connection '{primary.ConnectionId}' does not state its institution, so no backup can be shown to be the same institution.");
        }

        var backupKey = NormalizeKey(backup.InstitutionId);
        if (backupKey is null)
        {
            return new(SameInstitutionFailoverOutcome.BackupInstitutionNotStated,
                $"Backup connection '{backup.ConnectionId}' does not state its institution.");
        }

        if (!string.Equals(primaryKey, backupKey, StringComparison.Ordinal))
        {
            return new(SameInstitutionFailoverOutcome.DifferentInstitution,
                $"Backup connection '{backup.ConnectionId}' is at '{NormalizeLabel(backup.InstitutionId)}', not '{NormalizeLabel(primary.InstitutionId)}'.");
        }

        var primaryAccount = NormalizeOptional(primary.ExternalAccountId);
        var backupAccount = NormalizeOptional(backup.ExternalAccountId);
        // Account identifiers are compared exactly: institutions issue case-sensitive identifiers.
        if (!string.Equals(primaryAccount, backupAccount, StringComparison.Ordinal))
        {
            return new(SameInstitutionFailoverOutcome.DifferentExternalAccount,
                primaryAccount is null || backupAccount is null
                    ? $"Only one of '{primary.ConnectionId}' and '{backup.ConnectionId}' names an external account, so they cannot be shown to describe the same account."
                    : $"Backup connection '{backup.ConnectionId}' names a different external account than '{primary.ConnectionId}'.");
        }

        // The names above are one account each. A login that reaches several must be matched in full, or a
        // backup could be selected for an account it does not reach.
        if (!ProviderConnectionAccounts.Of(primary).Select(static account => account.ExternalAccountId.Trim())
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(ProviderConnectionAccounts.Of(backup).Select(static account => account.ExternalAccountId.Trim())))
        {
            return new(SameInstitutionFailoverOutcome.DifferentExternalAccount,
                $"Backup connection '{backup.ConnectionId}' does not list the same external accounts as '{primary.ConnectionId}'.");
        }

        if (!SameEnvironment(primary, backup))
        {
            return new(SameInstitutionFailoverOutcome.DifferentEnvironment,
                $"Backup connection '{backup.ConnectionId}' is in a different environment than '{primary.ConnectionId}'; paper and live evidence are never substituted for each other.");
        }

        return new(SameInstitutionFailoverOutcome.Eligible,
            $"Backup connection '{backup.ConnectionId}' reaches the same account at '{NormalizeLabel(primary.InstitutionId)}' in the same environment.");
    }

    /// <summary>
    /// True when the two connections' evidence is shown to belong to one environment. One paper and
    /// one live never match. When both state a credential environment the two must be equal; when
    /// only one states it they do not match; when neither states it, a paper connection matches only
    /// another paper connection, because nothing else says which environment a read-only login reads.
    /// </summary>
    internal static bool SameEnvironment(ProviderConnectionConfig first, ProviderConnectionConfig second)
    {
        var firstPaper = first.ConnectionMode is Meridian.ProviderSdk.ProviderConnectionMode.Paper;
        var secondPaper = second.ConnectionMode is Meridian.ProviderSdk.ProviderConnectionMode.Paper;
        var firstLive = first.ConnectionMode is Meridian.ProviderSdk.ProviderConnectionMode.Live;
        var secondLive = second.ConnectionMode is Meridian.ProviderSdk.ProviderConnectionMode.Live;
        if ((firstPaper && secondLive) || (firstLive && secondPaper))
            return false;

        var firstEnvironment = NormalizeOptional(first.CredentialEnvironment);
        var secondEnvironment = NormalizeOptional(second.CredentialEnvironment);
        if (firstEnvironment is null && secondEnvironment is null)
            return firstPaper == secondPaper;

        // Environments are retained lower-cased by the ownership workflow; legacy rows may not be.
        return firstEnvironment is not null && secondEnvironment is not null &&
            string.Equals(firstEnvironment, secondEnvironment, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The longest institution label retained.</summary>
    public const int MaxLabelLength = 120;

    /// <summary>
    /// Returns the label to retain, or throws when it is too long or carries a control or invisible
    /// formatting character. Two labels that look alike must compare alike.
    /// </summary>
    public static string? ValidateLabel(string? institutionId)
    {
        var label = NormalizeLabel(institutionId);
        if (label is null)
            return null;
        if (label.Length > MaxLabelLength)
            throw new ArgumentException("The institution label is too long.", nameof(institutionId));
        if (label.Any(character => char.IsControl(character) ||
                char.GetUnicodeCategory(character) is System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("The institution label contains a control or invisible character.", nameof(institutionId));
        return label;
    }
}
