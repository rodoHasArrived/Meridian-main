using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Store;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Workflows;

/// <summary>Refusal of an investigation change, carrying a stable code and HTTP status.</summary>
public sealed class InvestigationException(string code, string message, int statusCode, long? currentRevision = null)
    : InvalidOperationException(message)
{
    public string Code { get; } = code;

    public int StatusCode { get; } = statusCode;

    public long? CurrentRevision { get; } = currentRevision;
}

/// <summary>Durable, per-operator investigations: a question, the pages gathered for it, and notes.</summary>
public interface IInvestigationStore
{
    /// <summary>The operator's investigations, most recently changed first.</summary>
    Task<IReadOnlyList<InvestigationDto>> ListAsync(string operatorKey, CancellationToken ct = default);

    Task<InvestigationDto?> GetAsync(string operatorKey, string investigationId, CancellationToken ct = default);

    Task<InvestigationDto> CreateAsync(string operatorKey, string question, InvestigationPageDto? firstPage, CancellationToken ct = default);

    /// <summary>Revises the question or notes; refuses with <c>stale_revision</c> unless the revision is current.</summary>
    Task<InvestigationDto> UpdateAsync(string operatorKey, string investigationId, InvestigationUpdateRequest request, CancellationToken ct = default);

    /// <summary>Adds a page once per route; refuses with <c>already_present</c> or <c>page_limit_reached</c>.</summary>
    Task<InvestigationDto> AddPageAsync(string operatorKey, string investigationId, long expectedRevision, InvestigationPageDto page, CancellationToken ct = default);

    Task<InvestigationDto> RemovePageAsync(string operatorKey, string investigationId, long expectedRevision, string route, CancellationToken ct = default);

    /// <summary>Adds a figure once per source address; refuses with <c>already_present</c> or <c>figure_limit_reached</c>.</summary>
    Task<InvestigationDto> AddFigureAsync(string operatorKey, string investigationId, long expectedRevision, InvestigationFigureDto figure, CancellationToken ct = default);

    Task<InvestigationDto> RemoveFigureAsync(string operatorKey, string investigationId, long expectedRevision, string figureId, CancellationToken ct = default);

    Task DeleteAsync(string operatorKey, string investigationId, long expectedRevision, CancellationToken ct = default);
}

/// <summary>
/// JSON-backed investigation store under Meridian's data root, keyed by tenant, company and user so one
/// operator's investigations never reach another. An investigation is personal working state: it holds
/// routes, labels, notes, the version each recognised record had when its page was added, and the amount
/// and source address of each figure the operator chose to keep. It never holds any other record
/// content, permissions or authority.
/// </summary>
public sealed class FileInvestigationStore : JsonFileSnapshotStore<InvestigationSnapshot>, IInvestigationStore
{
    public const int MaxInvestigationsPerOperator = 12;
    public const int MaxPagesPerInvestigation = 25;
    public const int MaxFiguresPerInvestigation = 10;
    public const int MaxQuestionLength = 200;
    public const int MaxNotesLength = 4000;
    public const int MaxLabelLength = 200;
    public const int MaxRouteLength = 2048;

    private const int SnapshotVersion = 1;

    private readonly ILogger<FileInvestigationStore> _logger;
    private readonly TimeProvider _timeProvider;

    public FileInvestigationStore(string dataRoot, ILogger<FileInvestigationStore> logger, TimeProvider? timeProvider = null)
        : base(ResolveSnapshotPath(dataRoot), InvestigationJsonContext.Default.InvestigationSnapshot)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<InvestigationDto>> ListAsync(string operatorKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        return ReadSnapshotAsync<IReadOnlyList<InvestigationDto>>(
            snapshot => Owned(snapshot, operatorKey).OrderByDescending(static item => item.UpdatedAt).Select(ToDto).ToArray(),
            ct);
    }

    public Task<InvestigationDto?> GetAsync(string operatorKey, string investigationId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(investigationId);
        return ReadSnapshotAsync(
            snapshot => Find(snapshot, operatorKey, investigationId) is { } stored ? ToDto(stored) : null,
            ct);
    }

    public Task<InvestigationDto> CreateAsync(string operatorKey, string question, InvestigationPageDto? firstPage, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        var normalizedQuestion = NormalizeQuestion(question);
        var page = firstPage is null ? null : NormalizePage(firstPage);
        var now = _timeProvider.GetUtcNow();
        return UpdateSnapshotAsync(
            snapshot =>
            {
                if (Owned(snapshot, operatorKey).Count() >= MaxInvestigationsPerOperator)
                {
                    throw new InvestigationException("limit_reached",
                        $"You can keep at most {MaxInvestigationsPerOperator} investigations. Close one first.", 409);
                }

                var stored = new StoredInvestigation(operatorKey, $"inv-{Guid.NewGuid():N}"[..16], normalizedQuestion, string.Empty,
                    Revision: 1, now, now, page is null ? [] : [page with { AddedAt = now }]);
                return (snapshot with { Investigations = [.. snapshot.Investigations ?? [], stored] }, ToDto(stored));
            },
            ct);
    }

    public Task<InvestigationDto> UpdateAsync(string operatorKey, string investigationId, InvestigationUpdateRequest request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentNullException.ThrowIfNull(request);
        var question = request.Question is null ? null : NormalizeQuestion(request.Question);
        var notes = request.Notes is null ? null : Truncate(request.Notes, MaxNotesLength);
        return Revise(operatorKey, investigationId, request.ExpectedRevision,
            current => current with { Question = question ?? current.Question, Notes = notes ?? current.Notes }, ct);
    }

    public Task<InvestigationDto> AddPageAsync(string operatorKey, string investigationId, long expectedRevision, InvestigationPageDto page, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        var normalized = NormalizePage(page);
        var now = _timeProvider.GetUtcNow();
        return Revise(operatorKey, investigationId, expectedRevision, current =>
        {
            var pages = current.Pages ?? [];
            if (pages.Any(existing => string.Equals(existing.Route, normalized.Route, StringComparison.Ordinal)))
            {
                throw new InvestigationException("already_present", "This page is already in the investigation.", 409, current.Revision);
            }

            if (pages.Count >= MaxPagesPerInvestigation)
            {
                throw new InvestigationException("page_limit_reached",
                    $"An investigation holds at most {MaxPagesPerInvestigation} pages. Remove one first.", 409, current.Revision);
            }

            return current with { Pages = [.. pages, normalized with { AddedAt = now }] };
        }, ct);
    }

    public Task<InvestigationDto> RemovePageAsync(string operatorKey, string investigationId, long expectedRevision, string route, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        return Revise(operatorKey, investigationId, expectedRevision,
            current => current with
            {
                Pages = (current.Pages ?? []).Where(page => !string.Equals(page.Route, route, StringComparison.Ordinal)).ToArray()
            },
            ct);
    }

    public Task<InvestigationDto> AddFigureAsync(string operatorKey, string investigationId, long expectedRevision, InvestigationFigureDto figure, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentNullException.ThrowIfNull(figure);
        var now = _timeProvider.GetUtcNow();
        return Revise(operatorKey, investigationId, expectedRevision, current =>
        {
            var figures = current.Figures ?? [];
            if (figures.Any(existing => string.Equals(existing.FigureId, figure.FigureId, StringComparison.Ordinal)))
            {
                throw new InvestigationException("already_present", "This figure is already in the investigation.", 409, current.Revision);
            }

            if (figures.Count >= MaxFiguresPerInvestigation)
            {
                throw new InvestigationException("figure_limit_reached",
                    $"An investigation holds at most {MaxFiguresPerInvestigation} figures. Remove one first.", 409, current.Revision);
            }

            return current with { Figures = [.. figures, figure with { Label = Truncate(figure.Label, MaxLabelLength), AddedAt = now }] };
        }, ct);
    }

    public Task<InvestigationDto> RemoveFigureAsync(string operatorKey, string investigationId, long expectedRevision, string figureId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(figureId);
        return Revise(operatorKey, investigationId, expectedRevision,
            current => current with
            {
                Figures = (current.Figures ?? []).Where(figure => !string.Equals(figure.FigureId, figureId, StringComparison.Ordinal)).ToArray()
            },
            ct);
    }

    public Task DeleteAsync(string operatorKey, string investigationId, long expectedRevision, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operatorKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(investigationId);
        return UpdateSnapshotAsync(
            snapshot =>
            {
                var current = RequireCurrent(snapshot, operatorKey, investigationId, expectedRevision);
                var remaining = (snapshot.Investigations ?? []).Where(item => !ReferenceEquals(item, current)).ToArray();
                return (snapshot with { Investigations = remaining }, true);
            },
            ct);
    }

    protected override InvestigationSnapshot CreateEmptySnapshot() => new(SnapshotVersion, []);

    protected override InvestigationSnapshot HandleCorruptSnapshot(JsonException exception)
    {
        _logger.LogWarning(exception, "Investigation snapshot is not valid JSON: {Path}", SnapshotPath);
        throw new InvalidOperationException($"Investigation snapshot is invalid: {SnapshotPath}", exception);
    }

    protected override InvestigationSnapshot OnSnapshotLoaded(InvestigationSnapshot snapshot)
    {
        if (snapshot.Version != SnapshotVersion)
        {
            // Refuse rather than rewrite: a newer host's file must not be overwritten by this one.
            throw new InvalidOperationException(
                $"Investigation snapshot version {snapshot.Version} is not supported. Expected version {SnapshotVersion}: {SnapshotPath}");
        }

        return snapshot;
    }

    private Task<InvestigationDto> Revise(
        string operatorKey,
        string investigationId,
        long expectedRevision,
        Func<StoredInvestigation, StoredInvestigation> change,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(investigationId);
        var now = _timeProvider.GetUtcNow();
        return UpdateSnapshotAsync(
            snapshot =>
            {
                var current = RequireCurrent(snapshot, operatorKey, investigationId, expectedRevision);
                var revised = change(current) with { Revision = current.Revision + 1, UpdatedAt = now };
                var items = (snapshot.Investigations ?? []).Select(item => ReferenceEquals(item, current) ? revised : item).ToArray();
                return (snapshot with { Investigations = items }, ToDto(revised));
            },
            ct);
    }

    private static IEnumerable<StoredInvestigation> Owned(InvestigationSnapshot snapshot, string operatorKey) =>
        (snapshot.Investigations ?? []).Where(item => string.Equals(item.OperatorKey, operatorKey, StringComparison.Ordinal));

    private static StoredInvestigation? Find(InvestigationSnapshot snapshot, string operatorKey, string investigationId) =>
        Owned(snapshot, operatorKey).FirstOrDefault(item => string.Equals(item.InvestigationId, investigationId, StringComparison.Ordinal));

    private static StoredInvestigation RequireCurrent(InvestigationSnapshot snapshot, string operatorKey, string investigationId, long expectedRevision)
    {
        var current = Find(snapshot, operatorKey, investigationId)
            ?? throw new InvestigationException("not_found", "This investigation no longer exists.", 404);
        if (current.Revision != expectedRevision)
        {
            throw new InvestigationException("stale_revision",
                $"This investigation changed to revision {current.Revision} since you loaded it. Reload and try again.", 409, current.Revision);
        }

        return current;
    }

    internal static string NormalizeQuestion(string? question)
    {
        var trimmed = question?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new InvestigationException("invalid_question", "Enter the question you are investigating.", 400);
        }

        return Truncate(trimmed, MaxQuestionLength);
    }

    /// <summary>A page route must be an in-app path; anything else (absolute URLs, protocol-relative paths) is refused.</summary>
    internal static InvestigationPageDto NormalizePage(InvestigationPageDto page)
    {
        ArgumentNullException.ThrowIfNull(page);
        var route = page.Route?.Trim() ?? string.Empty;
        var label = page.Label?.Trim() ?? string.Empty;
        if (route.Length is 0 or > MaxRouteLength || route[0] != '/' || route.StartsWith("//", StringComparison.Ordinal)
            || route.Contains('\\') || label.Length == 0)
        {
            throw new InvestigationException("invalid_page", "This page cannot be added.", 400);
        }

        return page with { Route = route, Label = Truncate(label, MaxLabelLength) };
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static InvestigationDto ToDto(StoredInvestigation stored) => new(
        stored.InvestigationId,
        stored.Question,
        stored.Notes ?? string.Empty,
        stored.Revision,
        stored.CreatedAt,
        stored.UpdatedAt,
        stored.Pages ?? [],
        stored.Figures ?? []);

    private static string ResolveSnapshotPath(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "workstation", "operators");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "investigations.json");
    }
}

/// <summary>One retained investigation.</summary>
public sealed record StoredInvestigation(
    string OperatorKey,
    string InvestigationId,
    string Question,
    string? Notes,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<InvestigationPageDto>? Pages,
    IReadOnlyList<InvestigationFigureDto>? Figures = null);

public sealed record InvestigationSnapshot(int Version, IReadOnlyList<StoredInvestigation> Investigations);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(InvestigationSnapshot))]
internal sealed partial class InvestigationJsonContext : JsonSerializerContext;
