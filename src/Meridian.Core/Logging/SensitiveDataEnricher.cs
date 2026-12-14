using Meridian.Core.Config;
using Meridian.Core.Diagnostics;
using Serilog.Core;
using Serilog.Events;

namespace Meridian.Core.Logging;

/// <summary>
/// Redacts event properties after Serilog has bound the message template and log context,
/// before either the rendered message or the structured event reaches a sink.
/// </summary>
public sealed class SensitiveDataEnricher : ILogEventEnricher
{
    private static readonly ScalarValue Redacted = new("[REDACTED]");

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var (name, value) in logEvent.Properties)
        {
            var sanitized = Sanitize(name, value);
            if (!ReferenceEquals(sanitized, value))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, sanitized));
            }
        }
    }

    private static LogEventPropertyValue Sanitize(string? name, LogEventPropertyValue value)
    {
        if (SensitiveKeyRegistry.IsSensitive(name))
        {
            return Redacted;
        }

        return value switch
        {
            ScalarValue { Value: string text } => SanitizeString(text, value),
            StructureValue structure => new StructureValue(
                structure.Properties.Select(p => new LogEventProperty(p.Name, Sanitize(p.Name, p.Value))),
                structure.TypeTag),
            SequenceValue sequence => new SequenceValue(sequence.Elements.Select(item => Sanitize(null, item))),
            DictionaryValue dictionary => new DictionaryValue(dictionary.Elements.Select(pair =>
                KeyValuePair.Create(pair.Key, Sanitize(pair.Key.Value as string, pair.Value)))),
            _ => value
        };
    }

    private static LogEventPropertyValue SanitizeString(string text, LogEventPropertyValue original)
    {
        var sanitized = RuntimeDiagnosticRedactor.SanitizeText(text);
        return sanitized == text ? original : new ScalarValue(sanitized);
    }
}
