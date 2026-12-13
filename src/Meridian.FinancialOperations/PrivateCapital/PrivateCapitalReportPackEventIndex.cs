using Meridian.Contracts.Workstation;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.PrivateCapital;

/// <summary>
/// Links posted private-capital fund events to the governed report packs that cite them.
/// </summary>
/// <remarks>
/// <para>
/// A pack cites a fund event when one of its provenance lines or evidence pointers contains the
/// event's id, its URI-escaped id, or one of its ledger-entry or journal-entry ids in GUID
/// <c>D</c> or <c>N</c> form, ignoring case. A pack's evidence may also cite the event's
/// distribution declaration id when the pack is not scoped to another capital account.
/// </para>
/// <para>
/// Testing every event against every line costs events × lines per pack. Instead each line is
/// scanned once for every id it could contain: an Aho–Corasick automaton finds the event ids,
/// and GUID-shaped windows are looked up directly. The automaton compares a coarser folding of
/// each character than <see cref="StringComparison.OrdinalIgnoreCase"/> (see <see cref="Fold"/>),
/// so it can only report extra candidates, never miss one. Every candidate is then confirmed with
/// the exact containment rule, so the links are the same as the pairwise test.
/// </para>
/// </remarks>
internal sealed class PrivateCapitalReportPackEventIndex
{
    private readonly EventKeys[] _events;
    private readonly FoldedKeyAutomaton _keys;
    private readonly Dictionary<Guid, List<int>> _eventsByGuid = [];
    private readonly int[] _alwaysCandidates;

    private PrivateCapitalReportPackEventIndex(IReadOnlyList<PrivateCapitalFundEventLedgerEvent> events)
    {
        _events = new EventKeys[events.Count];
        var keys = new List<(string Key, int Event, bool IsDeclaration)>(events.Count * 4);
        var alwaysCandidates = new List<int>();
        for (var i = 0; i < events.Count; i++)
        {
            var fundEvent = events[i];
            var keysForEvent = new EventKeys(fundEvent);
            _events[i] = keysForEvent;
            AddKey(keys, alwaysCandidates, keysForEvent.FundEventId, i, isDeclaration: false);
            AddKey(keys, alwaysCandidates, keysForEvent.EscapedFundEventId, i, isDeclaration: false);
            if (keysForEvent.DeclarationId is not null)
            {
                AddKey(keys, alwaysCandidates, keysForEvent.DeclarationId, i, isDeclaration: true);
                AddKey(keys, alwaysCandidates, keysForEvent.EscapedDeclarationId!, i, isDeclaration: true);
            }

            foreach (var id in fundEvent.LedgerEntryIds.Concat(fundEvent.JournalEntryIds))
            {
                if (!_eventsByGuid.TryGetValue(id, out var owners))
                {
                    owners = [];
                    _eventsByGuid[id] = owners;
                }

                if (owners.Count == 0 || owners[^1] != i)
                {
                    owners.Add(i);
                }
            }
        }

        _keys = new FoldedKeyAutomaton(keys);
        _alwaysCandidates = alwaysCandidates.Distinct().ToArray();
    }

    public static PrivateCapitalReportPackEventIndex Create(IReadOnlyList<PrivateCapitalFundEventLedgerEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return new PrivateCapitalReportPackEventIndex(events);
    }

    /// <summary>Finds the fund events a report pack cites and, for each, its citing lines in pack order.</summary>
    public PrivateCapitalReportPackEventMatches Match(ReportPackWorkflowRecordDto record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var matchedLines = new Dictionary<int, List<ReportPackLineProvenanceDto>>();
        var candidates = new CandidateSet(_events.Length);
        foreach (var line in record.LineProvenance ?? [])
        {
            var source = Pointer.Create(line.SourceId);
            var evidence = Pointer.Create(line.EvidenceId);
            var approval = Pointer.Create(line.ApprovalId);
            candidates.Clear();
            CollectLineCandidates(candidates, line.SourceId, source);
            CollectLineCandidates(candidates, line.EvidenceId, evidence);
            CollectLineCandidates(candidates, line.ApprovalId, approval);
            CollectLineCandidates(candidates, line.LedgerEntryId, default);
            if (candidates.Count == 0)
            {
                continue;
            }

            foreach (var eventIndex in candidates.Items)
            {
                if (!LineMatches(line, source, evidence, approval, _events[eventIndex]))
                {
                    continue;
                }

                if (!matchedLines.TryGetValue(eventIndex, out var lines))
                {
                    lines = [];
                    matchedLines[eventIndex] = lines;
                }

                lines.Add(line);
            }
        }

        var matchedEvents = new HashSet<int>(matchedLines.Keys);
        var pointers = EnumerateReportPackEvidencePointers(record)
            .Select(static pointer => (Raw: pointer, Forms: Pointer.Create(pointer)))
            .ToArray();
        if (pointers.Length > 0)
        {
            candidates.Clear();
            foreach (var (raw, forms) in pointers)
            {
                CollectPointerCandidates(candidates, raw, forms, includeDeclarations: true);
            }

            foreach (var eventIndex in candidates.Items)
            {
                if (!matchedEvents.Contains(eventIndex) && EvidenceMatches(record, pointers, _events[eventIndex]))
                {
                    matchedEvents.Add(eventIndex);
                }
            }
        }

        return new PrivateCapitalReportPackEventMatches(record, matchedEvents, matchedLines);
    }

    /// <summary>
    /// Folds a character so that any two characters equal under
    /// <see cref="StringComparison.OrdinalIgnoreCase"/> fold to the same value. ASCII letters fold
    /// to upper case and other ASCII characters to themselves. Every non-ASCII character folds to
    /// zero. So do I, K and S: Unicode case mapping relates them to non-ASCII characters (ı, ſ and
    /// the Kelvin sign). Ordinal comparison on .NET 10 does not treat those as equal, but folding
    /// them to zero keeps the automaton safe if it ever does. A test checks every character pair.
    /// </summary>
    internal static char Fold(char value)
    {
        if (value >= 0x80)
        {
            return '\0';
        }

        var upper = value is >= 'a' and <= 'z' ? (char)(value - 0x20) : value;
        return upper is 'I' or 'K' or 'S' ? '\0' : upper;
    }

    private static void AddKey(
        List<(string Key, int Event, bool IsDeclaration)> keys,
        List<int> alwaysCandidates,
        string key,
        int eventIndex,
        bool isDeclaration)
    {
        // An empty id is contained in every pointer.
        if (key.Length == 0)
        {
            alwaysCandidates.Add(eventIndex);
            return;
        }

        keys.Add((key, eventIndex, isDeclaration));
    }

    private void CollectLineCandidates(CandidateSet candidates, string? raw, Pointer forms)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        CollectPointerCandidates(candidates, raw, forms, includeDeclarations: false);
    }

    private void CollectPointerCandidates(CandidateSet candidates, string raw, Pointer forms, bool includeDeclarations)
    {
        foreach (var eventIndex in _alwaysCandidates)
        {
            candidates.Add(eventIndex);
        }

        Scan(candidates, raw, includeDeclarations);
        if (forms.Unescaped is not null)
        {
            Scan(candidates, forms.Unescaped, includeDeclarations);
        }
    }

    private void Scan(CandidateSet candidates, string text, bool includeDeclarations)
    {
        _keys.Search(text, candidates, includeDeclarations);
        CollectGuidCandidates(candidates, text);
    }

    private void CollectGuidCandidates(CandidateSet candidates, string text)
    {
        const int NLength = 32;
        const int DLength = 36;
        if (text.Length < NLength || _eventsByGuid.Count == 0)
        {
            return;
        }

        // hexRun[i] is the number of consecutive hex digits starting at i.
        Span<int> hexRun = text.Length <= 512 ? stackalloc int[text.Length + 1] : new int[text.Length + 1];
        hexRun[text.Length] = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            hexRun[i] = char.IsAsciiHexDigit(text[i]) ? hexRun[i + 1] + 1 : 0;
        }

        for (var i = 0; i + NLength <= text.Length; i++)
        {
            if (hexRun[i] >= NLength && Guid.TryParseExact(text.AsSpan(i, NLength), "N", out var nForm))
            {
                AddGuidOwners(candidates, nForm);
            }

            if (i + DLength <= text.Length &&
                hexRun[i] >= 8 && text[i + 8] == '-' &&
                hexRun[i + 9] >= 4 && text[i + 13] == '-' &&
                hexRun[i + 14] >= 4 && text[i + 18] == '-' &&
                hexRun[i + 19] >= 4 && text[i + 23] == '-' &&
                hexRun[i + 24] >= 12 &&
                Guid.TryParseExact(text.AsSpan(i, DLength), "D", out var dForm))
            {
                AddGuidOwners(candidates, dForm);
            }
        }
    }

    private void AddGuidOwners(CandidateSet candidates, Guid id)
    {
        if (_eventsByGuid.TryGetValue(id, out var owners))
        {
            foreach (var eventIndex in owners)
            {
                candidates.Add(eventIndex);
            }
        }
    }

    private static bool LineMatches(
        ReportPackLineProvenanceDto line,
        Pointer source,
        Pointer evidence,
        Pointer approval,
        EventKeys fundEvent)
    {
        if (PointerMatches(source, fundEvent) ||
            PointerMatches(evidence, fundEvent) ||
            PointerMatches(approval, fundEvent))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(line.LedgerEntryId) &&
            ContainsAnyGuid(line.LedgerEntryId, fundEvent.LedgerEntryForms))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(line.SourceId) &&
            (ContainsAnyGuid(line.SourceId, fundEvent.LedgerEntryForms) ||
             ContainsAnyGuid(line.SourceId, fundEvent.JournalEntryForms));
    }

    private static bool EvidenceMatches(
        ReportPackWorkflowRecordDto record,
        (string Raw, Pointer Forms)[] pointers,
        EventKeys fundEvent)
    {
        var canUseDeclarationEvidence = fundEvent.DeclarationId is not null &&
            (string.IsNullOrWhiteSpace(record.FundAccountId) ||
             string.Equals(record.FundAccountId.Trim(), fundEvent.CapitalAccountId, StringComparison.OrdinalIgnoreCase));
        foreach (var (raw, forms) in pointers)
        {
            if (PointerMatches(forms, fundEvent) ||
                (canUseDeclarationEvidence &&
                 ContainsId(raw, fundEvent.DeclarationId!, fundEvent.EscapedDeclarationId!)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PointerMatches(Pointer pointer, EventKeys fundEvent)
    {
        if (pointer.Trimmed is null)
        {
            return false;
        }

        if (ContainsId(pointer.Trimmed, fundEvent.FundEventId, fundEvent.EscapedFundEventId) ||
            ContainsAnyGuid(pointer.Trimmed, fundEvent.LedgerEntryForms) ||
            ContainsAnyGuid(pointer.Trimmed, fundEvent.JournalEntryForms))
        {
            return true;
        }

        return pointer.Unescaped is not null &&
            (ContainsId(pointer.Unescaped, fundEvent.FundEventId, fundEvent.EscapedFundEventId) ||
             ContainsAnyGuid(pointer.Unescaped, fundEvent.LedgerEntryForms) ||
             ContainsAnyGuid(pointer.Unescaped, fundEvent.JournalEntryForms));
    }

    private static bool ContainsId(string pointer, string id, string escapedId) =>
        pointer.Contains(id, StringComparison.OrdinalIgnoreCase) ||
        pointer.Contains(escapedId, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAnyGuid(string value, string[] forms)
    {
        if (forms.Length == 0 || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var form in forms)
        {
            if (value.Contains(form, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<string> EnumerateReportPackEvidencePointers(ReportPackWorkflowRecordDto record)
    {
        foreach (var pointer in EnumerateReportPackEvidenceLinks(record.Publication?.EvidenceLinks))
        {
            yield return pointer;
        }

        foreach (var pointer in EnumerateReportPackEvidenceLinks(record.Restatement?.EvidenceLinks))
        {
            yield return pointer;
        }

        foreach (var pointer in EnumerateReportPackEvidenceLinks(record.Rejection?.EvidenceLinks))
        {
            yield return pointer;
        }

        if (!string.IsNullOrWhiteSpace(record.Publication?.ManifestId))
        {
            yield return record.Publication.ManifestId;
        }

        if (!string.IsNullOrWhiteSpace(record.Publication?.RetainedManifestPath))
        {
            yield return record.Publication.RetainedManifestPath;
        }
    }

    private static IEnumerable<string> EnumerateReportPackEvidenceLinks(
        IReadOnlyList<ReportPackEvidenceLinkDto>? evidenceLinks)
    {
        foreach (var link in evidenceLinks ?? [])
        {
            if (!string.IsNullOrWhiteSpace(link.EvidenceId))
            {
                yield return link.EvidenceId;
            }

            if (!string.IsNullOrWhiteSpace(link.Label))
            {
                yield return link.Label;
            }

            if (!string.IsNullOrWhiteSpace(link.Route))
            {
                yield return link.Route;
            }

            if (!string.IsNullOrWhiteSpace(link.Source))
            {
                yield return link.Source;
            }
        }
    }

    /// <summary>A pointer trimmed, plus its URI-unescaped form when that differs.</summary>
    private readonly record struct Pointer(string? Trimmed, string? Unescaped)
    {
        public static Pointer Create(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return default;
            }

            var trimmed = value.Trim();
            try
            {
                var unescaped = Uri.UnescapeDataString(trimmed);
                return new Pointer(trimmed, string.Equals(unescaped, trimmed, StringComparison.Ordinal) ? null : unescaped);
            }
            catch (UriFormatException)
            {
                return new Pointer(trimmed, null);
            }
        }
    }

    private sealed class EventKeys
    {
        public EventKeys(PrivateCapitalFundEventLedgerEvent fundEvent)
        {
            FundEventId = fundEvent.FundEventId;
            EscapedFundEventId = Uri.EscapeDataString(fundEvent.FundEventId);
            DeclarationId = fundEvent.DeclarationFundEventId;
            EscapedDeclarationId = DeclarationId is null ? null : Uri.EscapeDataString(DeclarationId);
            CapitalAccountId = fundEvent.CapitalAccountId;
            LedgerEntryForms = GuidForms(fundEvent.LedgerEntryIds);
            JournalEntryForms = GuidForms(fundEvent.JournalEntryIds);
        }

        public string FundEventId { get; }

        public string EscapedFundEventId { get; }

        public string? DeclarationId { get; }

        public string? EscapedDeclarationId { get; }

        public string? CapitalAccountId { get; }

        public string[] LedgerEntryForms { get; }

        public string[] JournalEntryForms { get; }

        private static string[] GuidForms(IReadOnlyList<Guid> ids)
        {
            var forms = new string[ids.Count * 2];
            for (var i = 0; i < ids.Count; i++)
            {
                forms[i * 2] = ids[i].ToString("D");
                forms[i * 2 + 1] = ids[i].ToString("N");
            }

            return forms;
        }
    }

    /// <summary>Event indices seen since the last <see cref="Clear"/>, each once.</summary>
    private sealed class CandidateSet(int eventCount)
    {
        private readonly int[] _stamps = new int[eventCount];
        private int _stamp = 1;

        public List<int> Items { get; } = [];

        public int Count => Items.Count;

        public void Clear()
        {
            Items.Clear();
            _stamp++;
        }

        public void Add(int eventIndex)
        {
            if (_stamps[eventIndex] != _stamp)
            {
                _stamps[eventIndex] = _stamp;
                Items.Add(eventIndex);
            }
        }
    }

    /// <summary>Aho–Corasick automaton over <see cref="Fold"/>ed keys.</summary>
    private sealed class FoldedKeyAutomaton
    {
        private const int Root = 0;
        private readonly Dictionary<long, int> _goto = [];
        private readonly List<int> _fail = [0];
        private readonly List<int> _outputLink = [-1];
        private readonly List<List<int>?> _outputs = [null];
        private readonly (int Event, bool IsDeclaration)[] _keys;

        public FoldedKeyAutomaton(IReadOnlyList<(string Key, int Event, bool IsDeclaration)> keys)
        {
            _keys = new (int, bool)[keys.Count];
            var children = new List<List<int>?> { null };
            for (var k = 0; k < keys.Count; k++)
            {
                _keys[k] = (keys[k].Event, keys[k].IsDeclaration);
                var node = Root;
                foreach (var character in keys[k].Key)
                {
                    var edge = Edge(node, Fold(character));
                    if (!_goto.TryGetValue(edge, out var next))
                    {
                        next = _fail.Count;
                        _fail.Add(Root);
                        _outputLink.Add(-1);
                        _outputs.Add(null);
                        children.Add(null);
                        (children[node] ??= []).Add(next);
                        _goto[edge] = next;
                    }

                    node = next;
                }

                (_outputs[node] ??= []).Add(k);
            }

            var characters = new char[_fail.Count];
            foreach (var (edge, child) in _goto)
            {
                characters[child] = (char)(edge & 0xFFFF);
            }

            var queue = new Queue<int>();
            foreach (var child in children[Root] ?? [])
            {
                queue.Enqueue(child);
            }

            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                foreach (var child in children[node] ?? [])
                {
                    var character = characters[child];
                    var fallback = _fail[node];
                    int target;
                    while (!_goto.TryGetValue(Edge(fallback, character), out target) && fallback != Root)
                    {
                        fallback = _fail[fallback];
                    }

                    _fail[child] = _goto.TryGetValue(Edge(fallback, character), out target) ? target : Root;
                    var failTarget = _fail[child];
                    _outputLink[child] = _outputs[failTarget] is not null ? failTarget : _outputLink[failTarget];
                    queue.Enqueue(child);
                }
            }
        }

        public void Search(string text, CandidateSet candidates, bool includeDeclarations)
        {
            if (_keys.Length == 0)
            {
                return;
            }

            var node = Root;
            foreach (var character in text)
            {
                var folded = Fold(character);
                int next;
                while (!_goto.TryGetValue(Edge(node, folded), out next) && node != Root)
                {
                    node = _fail[node];
                }

                node = _goto.TryGetValue(Edge(node, folded), out next) ? next : Root;
                for (var match = _outputs[node] is not null ? node : _outputLink[node]; match >= 0; match = _outputLink[match])
                {
                    foreach (var key in _outputs[match]!)
                    {
                        var (eventIndex, isDeclaration) = _keys[key];
                        if (!isDeclaration || includeDeclarations)
                        {
                            candidates.Add(eventIndex);
                        }
                    }
                }
            }
        }

        private static long Edge(int node, char character) => ((long)node << 16) | character;
    }
}

/// <summary>The fund events one report pack cites, by index into the posted events.</summary>
internal sealed class PrivateCapitalReportPackEventMatches
{
    private readonly HashSet<int> _events;
    private readonly Dictionary<int, List<ReportPackLineProvenanceDto>> _lines;

    internal PrivateCapitalReportPackEventMatches(
        ReportPackWorkflowRecordDto record,
        HashSet<int> events,
        Dictionary<int, List<ReportPackLineProvenanceDto>> lines)
    {
        Record = record;
        _events = events;
        _lines = lines;
    }

    public ReportPackWorkflowRecordDto Record { get; }

    public IReadOnlyCollection<int> EventIndices => _events;

    public bool Cites(int eventIndex) => _events.Contains(eventIndex);

    /// <summary>The provenance lines that cite the event, in pack order; empty when only evidence cites it.</summary>
    public IReadOnlyList<ReportPackLineProvenanceDto> LinesFor(int eventIndex) =>
        _lines.TryGetValue(eventIndex, out var lines) ? lines : [];
}
