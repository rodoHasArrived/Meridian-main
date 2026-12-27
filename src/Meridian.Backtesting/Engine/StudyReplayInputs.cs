using System.Collections.Concurrent;
using System.Text;
using Meridian.Domain.Events;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Replay;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// What one study reads from storage, read once and shared by its runs: which symbols have data,
/// and their daily bars. A sweep or walk-forward study otherwise lists the whole data root, and
/// reads, validates and sorts the same files, for every run.
/// </summary>
/// <remarks>
/// <para>
/// Create one per study and let it go with the study; nothing outlives it, so a later study always
/// reads the files as they then are. Every run sees the symbols and bars as the study first read
/// them, even if a file is added or replaced while the study is running.
/// </para>
/// <para>
/// Only daily bars are held, up to a fixed number. Anything else, and any window outside the
/// study's, is read from the files by each run as before. A read that fails is not remembered.
/// </para>
/// </remarks>
internal sealed class StudyReplayInputs(DateOnly from, DateOnly to, int maxBars = StudyReplayInputs.DefaultMaxBars)
{
    /// <summary>Most bars one study holds: about 100 symbols over 20 years.</summary>
    public const int DefaultMaxBars = 500_000;

    // A null capture records a scope that must be read from its files.
    private readonly ConcurrentDictionary<string, (DailyBarCapture? Bars, DateTimeOffset ReadAt)> _captures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _available = new(StringComparer.Ordinal);
    // One read at a time keeps the total under the limit while runs start together.
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    // Keep only the latest coverage snapshot. Never share readiness decisions or security checks.
    private (string Root, DateOnly From, DateOnly To, string[] Symbols, string Culture,
        Dictionary<(string Symbol, DateOnly Month), HashSet<string>> Index)? _coverage;

    internal async ValueTask<Dictionary<(string Symbol, DateOnly Month), HashSet<string>>> CoverageAsync(
        string root, DateOnly start, DateOnly end, string[] symbols,
        Func<Dictionary<(string Symbol, DateOnly Month), HashSet<string>>> discover, CancellationToken ct)
    {
        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var culture = System.Globalization.CultureInfo.CurrentCulture.Name;
            if (_coverage is { } found && found.Root == root && found.From == start && found.To == end &&
                found.Culture == culture && symbols.SequenceEqual(found.Symbols))
                return found.Index;

            var index = discover();
            ct.ThrowIfCancellationRequested();
            _coverage = (root, start, end, symbols, culture, index);
            return index;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private int _remaining = maxBars;
    private int _attempts;
    // Set on a substituting view: the study whose bars it reads, so the bar limit covers them once.
    private StudyReplayInputs? _shared;

    /// <summary>Scopes read from storage by this instance, whether or not they could be held.</summary>
    internal int CaptureAttempts => _shared?.CaptureAttempts ?? Volatile.Read(ref _attempts);

    /// <summary>Symbol-days a run given this instance reads from another source; null for an ordinary run.</summary>
    public BarSourceSubstitution? Substitution { get; private init; }

    /// <summary>The same stored bars, for a run that reads some symbol-days from another source.</summary>
    public StudyReplayInputs Substituting(BarSourceSubstitution substitution) =>
        new(from, to, maxBars) { _shared = _shared ?? this, Substitution = substitution };

    /// <summary>Inputs for runs of <paramref name="request"/>, covering its warm-up and window.</summary>
    public static StudyReplayInputs For(BacktestRequest request) =>
        new(request.WarmupFrom is { } warmup && warmup < request.From ? warmup : request.From, request.To);

    /// <summary>The symbols with stored data under <paramref name="dataRoot"/>, found once.</summary>
    public async ValueTask<IReadOnlySet<string>> AvailableSymbolsAsync(
        string dataRoot, Func<CancellationToken, Task<IReadOnlySet<string>>> discover, CancellationToken ct)
    {
        if (_shared is not null)
            return await _shared.AvailableSymbolsAsync(dataRoot, discover, ct).ConfigureAwait(false);
        if (_available.TryGetValue(dataRoot, out var symbols))
            return symbols;

        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_available.TryGetValue(dataRoot, out symbols))
                _available[dataRoot] = symbols = await discover(ct).ConfigureAwait(false);
            return symbols;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    /// <summary>
    /// The shared bars for one source root and symbol order, with the time reading them started. The
    /// bars are null when the run must read the files itself.
    /// </summary>
    public async ValueTask<(DailyBarCapture? Bars, DateTimeOffset ReadAt)> FindAsync(
        string root,
        IReadOnlyDictionary<string, int> symbols,
        DateOnly windowFrom,
        DateOnly windowTo,
        IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions,
        CancellationToken ct)
    {
        if (_shared is not null)
            return await _shared.FindAsync(root, symbols, windowFrom, windowTo, verifiedPartitions, ct).ConfigureAwait(false);
        if (windowFrom < from || windowTo > to)
            return default;

        var key = Key(root, symbols, verifiedPartitions);
        if (_captures.TryGetValue(key, out var capture))
            return capture;

        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_captures.TryGetValue(key, out capture))
                return capture;
            capture.ReadAt = DateTimeOffset.UtcNow;
            if (_remaining > 0)
            {
                Interlocked.Increment(ref _attempts);
                (capture.Bars, var limitReached) = await new JsonlReplayer(root, symbols, from, to)
                {
                    OrderByReceipt = true,
                    VerifiedPartitions = verifiedPartitions
                }.CaptureDailyBarsAsync(_remaining, ct).ConfigureAwait(false);
                // Once the limit is met, stop reading further scopes only to give them up.
                _remaining = limitReached ? 0 : _remaining - (capture.Bars?.Count ?? 0);
            }

            _captures[key] = capture;
            return capture;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    /// <summary>
    /// Everything that decides which bars are read and in what order. A sealed set's partitions are
    /// named with their digests, so runs share bars only when they verified the same content.
    /// </summary>
    private static string Key(
        string root, IReadOnlyDictionary<string, int> symbols, IReadOnlyList<ResearchWorkingSetEntry>? verifiedPartitions)
    {
        var key = new StringBuilder(root);
        foreach (var (symbol, _) in symbols.OrderBy(static pair => pair.Value))
            key.Append('\n').Append(symbol.ToUpperInvariant());
        if (verifiedPartitions is not null)
        {
            key.Append("\nsealed");
            foreach (var entry in verifiedPartitions.OrderBy(static entry => entry.RelativePath, StringComparer.Ordinal))
                key.Append('\n').Append(entry.RelativePath).Append('|').Append(entry.SizeBytes).Append('|').Append(entry.Sha256);
        }

        return key.ToString();
    }
}

/// <summary>
/// Symbol-days a run reads from <paramref name="Source"/> in place of its own source, to measure
/// what those days' prices did to the result.
/// </summary>
/// <param name="Source">The other source, in <see cref="BacktestInputEvidence.SourceLabel"/> form.</param>
/// <param name="Bars">The symbol-days, by upper-case symbol and UTC date.</param>
internal sealed record BarSourceSubstitution(string Source, IReadOnlySet<(string Symbol, DateOnly Day)> Bars)
{
    public bool Covers(string symbol, DateOnly day) => Bars.Contains((symbol.ToUpperInvariant(), day));

    /// <summary>Whether a run reads <paramref name="evt"/>, given its source restriction and any substitution.</summary>
    internal static bool Reads(
        BarSourceSubstitution? substitution, IReadOnlySet<string>? allowedSources, MarketEvent evt, DateOnly date)
    {
        if (allowedSources is null)
        {
            if (substitution is null)
                return true;
            // An unrestricted run already mixes sources, so there is no one source to replace.
            throw new InvalidOperationException("Replacing a day's bars needs a run restricted to one source.");
        }

        var source = BacktestInputEvidence.SourceLabel(evt.Source);
        return substitution?.Covers(evt.EffectiveSymbol, date) == true
            ? string.Equals(source, substitution.Source, StringComparison.Ordinal)
            : allowedSources.Contains(source);
    }
}
