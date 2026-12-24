using Meridian.Contracts.Api;

namespace Meridian.Core.Config;

/// <summary>
/// The external accounts one connection reaches with one login. A connection that lists none has one
/// account, its <see cref="ProviderConnectionConfig.ExternalAccountId"/>. That account always stays the
/// identity its saved credentials and host selection are held under, whatever else is listed.
/// </summary>
public static class ProviderConnectionAccounts
{
    /// <summary>More than any login is known to manage; it bounds a mistaken or hostile request.</summary>
    public const int MaximumAccounts = 200;

    private const int MaximumTextLength = 120;

    /// <summary>Every listed account, including those whose sync is turned off. Empty when none is named.</summary>
    public static IReadOnlyList<ProviderConnectionAccountDto> Of(ProviderConnectionConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.Accounts?.Where(static account => !string.IsNullOrWhiteSpace(account?.ExternalAccountId)).ToArray()
            ?? (string.IsNullOrWhiteSpace(connection.ExternalAccountId) ? [] : [new(connection.ExternalAccountId)]);
    }

    /// <summary>
    /// The list to retain, trimmed. Throws <see cref="ArgumentException"/> for a list that does not
    /// describe one login: identifiers are compared exactly, because institutions issue case-sensitive ones.
    /// </summary>
    public static ProviderConnectionAccountDto[] Validate(
        IReadOnlyList<ProviderConnectionAccountDto?> accounts, string? externalAccountId)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        if (accounts.Count is 0 or > MaximumAccounts)
            throw Invalid($"List between 1 and {MaximumAccounts} accounts, or leave the list out for a one-account connection.");
        if (accounts.Any(static account => string.IsNullOrWhiteSpace(account?.ExternalAccountId)))
            throw Invalid("Every listed account needs an external account identifier.");

        var normalized = accounts.Select(static account => new ProviderConnectionAccountDto(
            account!.ExternalAccountId.Trim(),
            string.IsNullOrWhiteSpace(account.DisplayName) ? null : account.DisplayName.Trim(),
            account.Enabled)).ToArray();
        if (normalized.Any(static account => !IsPlainText(account.ExternalAccountId)
                || account.DisplayName is { } name && !IsPlainText(name)))
            throw Invalid($"Account identifiers and names are at most {MaximumTextLength} characters, without control characters.");
        if (normalized.Select(static account => account.ExternalAccountId).Distinct(StringComparer.Ordinal).Count() != normalized.Length)
            throw Invalid("The same external account is listed more than once.");
        if (!normalized.Any(account => string.Equals(account.ExternalAccountId, externalAccountId, StringComparison.Ordinal)))
            throw Invalid("The list must include the connection's own external account.");
        if (!normalized.Any(static account => account.Enabled))
            throw Invalid("At least one account must stay enabled. Disable the connection to stop them all.");
        return normalized;
    }

    /// <summary>
    /// True when the connection lists <paramref name="externalAccountId"/> and has it turned on. A list
    /// edited by hand into something invalid reaches no account.
    /// </summary>
    public static bool Reaches(ProviderConnectionConfig connection, string externalAccountId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalAccountId);
        try
        {
            var accounts = connection.Accounts is { } listed ? Validate(listed, connection.ExternalAccountId?.Trim()) : Of(connection);
            return accounts.Any(account => account.Enabled
                && string.Equals(account.ExternalAccountId.Trim(), externalAccountId.Trim(), StringComparison.Ordinal));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>An institution's own account name when it can be retained as a label; otherwise null.</summary>
    public static string? LabelOrNull(string? name)
        => string.IsNullOrWhiteSpace(name) || !IsPlainText(name.Trim()) ? null : name.Trim();

    private static bool IsPlainText(string value)
        => value.Length <= MaximumTextLength && !value.Any(char.IsControl);

    private static ArgumentException Invalid(string message)
        => new(message);
}
