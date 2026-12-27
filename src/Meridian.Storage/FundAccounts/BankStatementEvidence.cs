using Meridian.Contracts.FundStructure;

namespace Meridian.Storage.FundAccounts;

/// <summary>
/// The bank lines that can decide one question about an account. A statement is always returned whole, with every
/// revision that shares its header date, because a correction outside a window still replaces the line inside it.
/// The shared closing-balance rules choose between them. A store may return more lines than the question needs.
/// </summary>
/// <param name="Lines">The retained lines.</param>
/// <param name="RetainedLineCount">All lines the account retains. Only the latest-evidence question asks for it.</param>
public sealed record BankStatementEvidence(IReadOnlyList<BankStatementLineDto> Lines, int? RetainedLineCount);

/// <summary>Which question a bank evidence read answers.</summary>
public abstract record BankStatementEvidenceScope
{
    private BankStatementEvidenceScope()
    {
    }

    /// <summary>The newest header date, the newest complete statement, and how many lines the account retains.</summary>
    public sealed record Latest : BankStatementEvidenceScope;

    /// <summary>
    /// Complete statements dated <paramref name="ObservedOn"/>, and the newest one up to <paramref name="Through"/> that
    /// holds a line in <paramref name="Currency"/>.
    /// </summary>
    public sealed record Review(DateOnly? ObservedOn, DateOnly Through, string Currency) : BankStatementEvidenceScope;

    /// <summary>Movements booked from <paramref name="From"/> to <paramref name="Through"/>, and the statements that cover those days.</summary>
    public sealed record Booked(DateOnly From, DateOnly Through) : BankStatementEvidenceScope;

    /// <summary>
    /// Movements valued from <paramref name="From"/> to <paramref name="Through"/>, the statements up to
    /// <paramref name="StatementsThrough"/> that hold or cover them, and the newest of those statements.
    /// </summary>
    public sealed record Valued(DateOnly From, DateOnly Through, DateOnly StatementsThrough) : BankStatementEvidenceScope;
}
