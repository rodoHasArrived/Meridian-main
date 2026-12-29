using Meridian.Contracts.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>A retained declaration of the source event types a book recognizes under one policy version.</summary>
public sealed record LedgerBookEventRecognitionDeclarationRecord(
    Guid LedgerBookId,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    IReadOnlyList<string> SourceEventTypes,
    string DeclaredBy,
    string Reason,
    DateTimeOffset RecordedAtUtc)
{
    public LedgerBookEventRecognitionDeclarationDto ToDto()
        => new(LedgerBookId, AccountingPolicyId, AccountingPolicyVersion, SourceEventTypes, DeclaredBy, Reason, RecordedAtUtc);
}

/// <summary>Request to retain a book's event-recognition declaration for one of its policy versions.</summary>
public sealed record LedgerBookEventRecognitionDeclarationRequest(
    Guid LedgerBookId,
    string AccountingPolicyId,
    string AccountingPolicyVersion,
    IReadOnlyList<string> SourceEventTypes,
    string DeclaredBy,
    string Reason);

/// <summary>Stores that retain ledger book event-recognition declarations.</summary>
public interface ILedgerBookEventRecognitionStore
{
    Task<LedgerBookEventRecognitionDeclarationRecord> DeclareEventRecognitionAsync(
        LedgerBookEventRecognitionDeclarationRequest request,
        CancellationToken ct = default);

    Task<IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord>> ListEventRecognitionDeclarationsAsync(
        Guid ledgerBookId,
        CancellationToken ct = default);
}

/// <summary>Whether one book must post an event of one type on one accounting date.</summary>
public enum LedgerEventRequirementDecision
{
    /// <summary>The declaration for the policy in force names the event type.</summary>
    Required = 0,

    /// <summary>The declaration for the policy in force does not name the event type.</summary>
    NotRequired = 1,

    /// <summary>The book has no declaration for the policy in force; its requirement is unknown.</summary>
    Undeclared = 2
}

/// <summary>
/// Decides, from retained declarations, which books must post an event. A book's declaration is
/// looked up for the policy version in force on the event's accounting date
/// (<see cref="LedgerBookPolicyRevisionRules.ResolveInForce"/>), so a revised policy with a different
/// declaration changes the requirement only from its effective date.
/// </summary>
public sealed class LedgerEventRecognitionRequirements
{
    public const string DeclarationInvalidCode = "ledger-book.event-recognition-invalid";
    public const string DeclarationConflictCode = "ledger-book.event-recognition-conflict";
    public const int MaxEventTypeLength = 200;
    public const int MaxEventTypes = 500;

    private readonly IReadOnlyDictionary<Guid, BookRequirements> _books;

    public LedgerEventRecognitionRequirements(
        IEnumerable<(Guid LedgerBookId, IReadOnlyList<LedgerBookIdentityRevisionRecord> Revisions,
            IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord> Declarations)> books)
    {
        ArgumentNullException.ThrowIfNull(books);
        var map = new Dictionary<Guid, BookRequirements>();
        foreach (var (id, revisions, declarations) in books)
        {
            ArgumentNullException.ThrowIfNull(revisions);
            ArgumentNullException.ThrowIfNull(declarations);
            if (declarations.Any(declaration => declaration.LedgerBookId != id) || revisions.Any(revision => revision.LedgerBookId != id))
                throw new InvalidDataException($"Retained requirement evidence for ledger book '{id:D}' includes another book.");
            var byPolicy = new Dictionary<(string, string), HashSet<string>>();
            foreach (var declaration in declarations)
            {
                var key = PolicyKey(declaration.AccountingPolicyId, declaration.AccountingPolicyVersion);
                if (!byPolicy.TryAdd(key, new HashSet<string>(declaration.SourceEventTypes, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"Ledger book '{id:D}' has two declarations for policy '{key.Item1}/{key.Item2}'.");
            }

            map[id] = new BookRequirements(revisions, byPolicy);
        }

        _books = map;
    }

    /// <summary>Whether <paramref name="book"/> must post an event of <paramref name="eventType"/> dated <paramref name="accountingDate"/>.</summary>
    public LedgerEventRequirementDecision Decide(LedgerBookRecord book, string eventType, DateOnly accountingDate)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        if (!_books.TryGetValue(book.LedgerBookId, out var requirements))
            return LedgerEventRequirementDecision.Undeclared;

        var inForce = LedgerBookPolicyRevisionRules.ResolveInForce(book, requirements.Revisions, accountingDate);
        if (!requirements.ByPolicy.TryGetValue(PolicyKey(inForce.PolicyId, inForce.PolicyVersion), out var types))
            return LedgerEventRequirementDecision.Undeclared;
        return types.Contains(eventType.Trim())
            ? LedgerEventRequirementDecision.Required
            : LedgerEventRequirementDecision.NotRequired;
    }

    /// <summary>
    /// Validates a declaration request against the book and its retained revisions, and returns the
    /// normalized event types (trimmed, de-duplicated ignoring case, sorted).
    /// </summary>
    public static IReadOnlyList<string> ValidateDeclaration(
        LedgerBookEventRecognitionDeclarationRequest request,
        LedgerBookRecord book,
        IReadOnlyList<LedgerBookIdentityRevisionRecord> revisions)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(revisions);
        if (request.LedgerBookId == Guid.Empty || request.LedgerBookId != book.LedgerBookId)
            throw Invalid("the declaration must name the ledger book it describes");
        if (string.IsNullOrWhiteSpace(request.AccountingPolicyId) || string.IsNullOrWhiteSpace(request.AccountingPolicyVersion))
            throw Invalid("an accounting policy id and version are required");
        if (string.IsNullOrWhiteSpace(request.DeclaredBy))
            throw Invalid("the actor making the declaration is required");
        if (string.IsNullOrWhiteSpace(request.Reason))
            throw Invalid("a reason for the declaration is required");
        if (request.SourceEventTypes is null)
            throw Invalid("a list of source event types is required (it may be empty)");

        var key = PolicyKey(request.AccountingPolicyId, request.AccountingPolicyVersion);
        var known = revisions
            .SelectMany(static revision => new[]
            {
                (revision.AccountingPolicyId, revision.AccountingPolicyVersion),
                (revision.PriorAccountingPolicyId, revision.PriorAccountingPolicyVersion)
            })
            .Append((book.AccountingPolicyId, book.AccountingPolicyVersion))
            .Where(static pair => !string.IsNullOrWhiteSpace(pair.Item1) && !string.IsNullOrWhiteSpace(pair.Item2))
            .Select(static pair => PolicyKey(pair.Item1!, pair.Item2!))
            .ToHashSet();
        if (!known.Contains(key))
            throw Invalid($"policy '{key.Item1}/{key.Item2}' has never been a policy of this ledger book");

        var types = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in request.SourceEventTypes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw Invalid("source event types cannot be blank");
            var type = raw.Trim();
            if (type.Length > MaxEventTypeLength)
                throw Invalid($"source event type '{type[..20]}…' is longer than {MaxEventTypeLength} characters");
            types.Add(type);
        }

        if (types.Count > MaxEventTypes)
            throw Invalid($"no more than {MaxEventTypes} source event types may be declared");
        return types.ToArray();
    }

    private static (string, string) PolicyKey(string policyId, string policyVersion)
        => (policyId.Trim().ToUpperInvariant(), policyVersion.Trim());

    private static LedgerBookValidationException Invalid(string what) => new($"{DeclarationInvalidCode}: {what}.");

    private sealed record BookRequirements(
        IReadOnlyList<LedgerBookIdentityRevisionRecord> Revisions,
        IReadOnlyDictionary<(string, string), HashSet<string>> ByPolicy);
}

/// <summary>
/// Stores that can hold off journal appends for one reporting entity while a period close checks the
/// entity's postings, so the check and the period transition see the same posting population.
/// </summary>
public interface ILedgerEntityPostingHoldStore
{
    /// <summary>
    /// Waits for in-flight appends of the entity to finish, then refuses new ones until the returned
    /// hold is disposed. Appends refused meanwhile fail with
    /// <see cref="LedgerEntityPostingHold.CloseInProgressCode"/> and can be retried.
    /// </summary>
    Task<IAsyncDisposable> HoldEntityPostingsAsync(
        string? fundProfileId,
        Guid? fundStructureNodeId,
        CancellationToken ct = default);
}

/// <summary>Codes for the entity posting hold a period close takes.</summary>
public static class LedgerEntityPostingHold
{
    public const string CloseInProgressCode = "ledger-entity.close-in-progress";
}
