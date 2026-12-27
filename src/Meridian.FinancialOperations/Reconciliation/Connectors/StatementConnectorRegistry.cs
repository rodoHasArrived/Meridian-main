namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>Explicit IDs never fall back. Auto-detection requires a unique strongest match.</summary>
public sealed class StatementConnectorRegistry
{
    private readonly Dictionary<string, IStatementConnector> _connectors = new(StringComparer.OrdinalIgnoreCase);
    private readonly StatementIngressLimits _limits;

    public StatementConnectorRegistry(IEnumerable<IStatementConnector> connectors, StatementIngressLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(connectors);
        _limits = limits ?? StatementIngressLimits.Default;
        foreach (var connector in connectors)
        {
            ArgumentNullException.ThrowIfNull(connector);
            var id = connector.Descriptor.ConnectorId;
            if (string.IsNullOrWhiteSpace(id) || id != id.Trim())
                throw new ArgumentException("A statement connector requires a nonempty ID without surrounding whitespace.", nameof(connectors));
            if (!_connectors.TryAdd(id, connector))
                throw new InvalidOperationException($"Duplicate statement connector ID '{id}'. Register each ID only once.");
        }
    }

    // Existing clients use the first fetch-capable item as their default. Keep
    // presentation order independent of detection, with the mapped CSV fallback last.
    public IReadOnlyList<StatementConnectorDescriptor> List() =>
        _connectors.Values.Select(static connector => connector.Descriptor)
            .OrderBy(static descriptor => string.Equals(descriptor.ConnectorId, CsvStatementConnector.ConnectorId,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();

    public IStatementConnector Resolve(string connectorId) =>
        !string.IsNullOrWhiteSpace(connectorId) && _connectors.TryGetValue(connectorId.Trim(), out var connector)
            ? connector
            : throw new NotSupportedException($"Statement connector '{connectorId}' is not registered.");

    public IStatementConnector? Detect(StatementSourceDocument document) => Detect(document, out _);

    public IStatementConnector? Detect(StatementSourceDocument document, out StatementParseIssue? issue)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Content.Length > _limits.MaxDocumentBytes)
        {
            issue = _limits.DocumentTooLarge(document.Content.Length);
            return null;
        }

        var best = StatementDocumentMatch.None;
        var candidates = new List<IStatementConnector>();
        foreach (var connector in _connectors.Values)
        {
            if (!connector.Descriptor.SupportsFileImport)
                continue;
            var match = connector.Match(document);
            if (!Enum.IsDefined(match))
                throw new InvalidOperationException($"Connector '{connector.Descriptor.ConnectorId}' returned an unknown match strength.");
            if (match == StatementDocumentMatch.None || match < best)
                continue;
            if (match > best)
                candidates.Clear();
            candidates.Add(connector);
            best = match;
        }

        if (candidates.Count == 1)
        {
            issue = null;
            return candidates[0];
        }

        var ids = candidates.Select(static c => c.Descriptor.ConnectorId).Order(StringComparer.OrdinalIgnoreCase);
        issue = candidates.Count == 0
            ? StatementParseIssue.Error("CONNECTOR_NOT_DETECTED",
                $"No statement connector recognizes '{document.FileName}'. Choose a connector explicitly or check the file format.")
            : StatementParseIssue.Error("CONNECTOR_AMBIGUOUS",
                $"Several statement connectors match ({string.Join(", ", ids)}). Choose a connector explicitly.");
        return null;
    }
}
