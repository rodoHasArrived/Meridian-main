using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.Reconciliation;

/// <summary>Whether one casework decision may be submitted now, and if not, why.</summary>
/// <param name="Action">The server's action name, for example <c>Waive</c> or <c>SignOff</c>.</param>
/// <param name="Enabled">True only when the server permits the action and the form is complete.</param>
/// <param name="Reason">Why the action is unavailable; empty when it is enabled.</param>
public sealed record CaseworkActionDecision(string Action, bool Enabled, string Reason);

/// <summary>
/// Combines the server's published casework permissions with the operator's form inputs.
/// <para>
/// The server decides lifecycle, authority and separation of duties: it publishes
/// <see cref="ReconciliationPermittedCommandDto"/> for each case and the current user, computed by
/// the same validator its commands run. A workstation must not re-derive that decision from the
/// case's lifecycle state, so this type only adds what the server cannot know before submission —
/// whether the operator has filled in the fields the decision needs. When the server published
/// nothing, every decision is unavailable rather than assumed allowed.
/// </para>
/// </summary>
public static class CaseworkActionAvailability
{
    public const string NotPublished =
        "The server did not publish which casework decisions this case allows, so none are offered. Reload the case.";

    /// <param name="permitted">The case's published permissions; null when the server sent none.</param>
    /// <param name="action">The server's action name.</param>
    /// <param name="missingInput">What the form still needs, or null when it is complete.</param>
    public static CaseworkActionDecision Evaluate(
        IReadOnlyList<ReconciliationPermittedCommandDto>? permitted,
        string action,
        string? missingInput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);

        if (permitted is null)
            return new(action, false, NotPublished);

        var entry = permitted.FirstOrDefault(command => string.Equals(command.Action, action, StringComparison.Ordinal));
        if (entry is null)
            return new(action, false, $"The server does not offer {Label(action)} for this case.");

        if (!entry.Enabled)
        {
            return new(action, false, string.IsNullOrWhiteSpace(entry.DisabledReason)
                ? $"{Label(action)} is not permitted for this case."
                : entry.DisabledReason.Trim());
        }

        return string.IsNullOrWhiteSpace(missingInput)
            ? new(action, true, string.Empty)
            : new(action, false, missingInput.Trim());
    }

    /// <summary>One line per unavailable decision, in the order given, for the operator's guidance text.</summary>
    public static string Describe(IEnumerable<CaseworkActionDecision> decisions)
    {
        var lines = decisions
            .Where(static decision => !decision.Enabled)
            .Select(static decision => $"{Label(decision.Action)}: {decision.Reason}")
            .ToArray();
        return lines.Length == 0 ? "Every casework decision shown is available." : string.Join(Environment.NewLine, lines);
    }

    public static string Label(string action) => action switch
    {
        "SignOff" => "Sign-off",
        "TransitionStatus" => "Status change",
        "SetRootCause" => "Root cause",
        "SetResolution" => "Resolution",
        _ => action
    };
}

/// <summary>The fields of a case that a casework decision can change, as the operator saw them.</summary>
public sealed record CaseworkCaseSnapshot(
    string BreakId,
    string Status,
    string LifecycleState,
    string? Owner,
    long Version,
    string? RootCause,
    string? Resolution,
    string? ResolvedBy,
    string? SignedOffBy);

/// <summary>One changed field after a casework decision.</summary>
public sealed record CaseworkChange(string Field, string Before, string After);

/// <summary>
/// The before/after record of one casework decision, comparing the case the operator reviewed with
/// the case the server returned. It reports retained fields only; it does not explain why they changed.
/// </summary>
public static class CaseworkChanges
{
    public const string NotRecorded = "Not recorded";

    public static IReadOnlyList<CaseworkChange> Compare(CaseworkCaseSnapshot before, CaseworkCaseSnapshot after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (!string.Equals(before.BreakId, after.BreakId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The returned case is a different case from the one reviewed.");

        var fields = new (string Field, string? Before, string? After)[]
        {
            ("Status", before.Status, after.Status),
            ("Lifecycle", before.LifecycleState, after.LifecycleState),
            ("Owner", before.Owner, after.Owner),
            ("Root cause", before.RootCause, after.RootCause),
            ("Resolution", before.Resolution, after.Resolution),
            ("Resolved by", before.ResolvedBy, after.ResolvedBy),
            ("Signed off by", before.SignedOffBy, after.SignedOffBy),
            ("Version", before.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                after.Version.ToString(System.Globalization.CultureInfo.InvariantCulture))
        };

        return fields
            .Select(static field => (field.Field, Before: Show(field.Before), After: Show(field.After)))
            .Where(static field => !string.Equals(field.Before, field.After, StringComparison.Ordinal))
            .Select(static field => new CaseworkChange(field.Field, field.Before, field.After))
            .ToArray();
    }

    private static string Show(string? value) => string.IsNullOrWhiteSpace(value) ? NotRecorded : value.Trim();
}
