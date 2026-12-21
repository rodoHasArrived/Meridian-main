using System.Diagnostics.CodeAnalysis;

namespace Meridian.Storage;

/// <summary>
/// The single owner of the rule for PostgreSQL schema, table, and column names that are
/// interpolated into SQL text because they cannot be bound as parameters.
/// </summary>
/// <remarks>
/// <para>
/// An identifier is accepted only when it starts with an ASCII letter or underscore and continues
/// with ASCII letters, digits, or underscores. That excludes quotes, whitespace, line breaks,
/// punctuation, and non-ASCII letters, so an accepted value cannot terminate a quoted identifier
/// or change the statement it is placed in.
/// </para>
/// <para>
/// Stores keep their own exception type and message where callers already depend on them and use
/// <see cref="IsValid"/> for the decision; stores with no such history call <see cref="Require"/>.
/// Do not add another copy of this check or a regular expression for it: a <c>$</c> anchor also
/// matches before a trailing line break, which this predicate rejects.
/// </para>
/// </remarks>
public static class PostgresIdentifier
{
    /// <summary>Returns whether <paramref name="value"/> is safe to interpolate as an identifier.</summary>
    public static bool IsValid([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Throws <see cref="ArgumentException"/> unless <paramref name="value"/> is a valid identifier.</summary>
    public static void Require([NotNull] string? value, string parameterName)
    {
        if (!IsValid(value))
        {
            throw new ArgumentException(
                $"PostgreSQL identifier '{value}' is not supported. Use letters, digits, and underscores, and start with a letter or underscore.",
                parameterName);
        }
    }
}
