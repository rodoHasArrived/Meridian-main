namespace Meridian.FinancialOperations.Banking;

/// <summary>
/// Thrown by <see cref="IBankingService"/> implementations when a business-rule
/// violation is detected (e.g. invalid amount, state-transition error).
/// </summary>
public class BankingException : Exception
{
    public BankingException(string message) : base(message) { }
    public BankingException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// The command needs a different operator: the payment's initiator cannot approve it.
/// Callers should surface this as forbidden rather than as invalid input.
/// </summary>
public sealed class BankingSeparationException : BankingException
{
    public BankingSeparationException(string message) : base(message) { }
}

/// <summary>
/// A banking command conflicted with a terminal state or a retained idempotency record.
/// Callers should surface this as a conflict rather than retrying the command with new input.
/// </summary>
public sealed class BankingConflictException : BankingException
{
    public BankingConflictException(string message) : base(message) { }
}
