using System.Xml;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>Bound discovery to the document prefix. Parsing and retention still validate the complete document.</summary>
internal static class StatementXmlEnvelope
{
    private const int PrefixBytes = 4096;

    public static StatementSourceDocument Prefix(StatementSourceDocument document) =>
        document with { Content = document.Content[..Math.Min(PrefixBytes, document.Content.Length)] };

    public static bool HasRoot(StatementSourceDocument document, string name)
    {
        var prefix = Prefix(document).Content;
        if (!prefix.Span.Contains((byte)'<'))
            return false;

        try
        {
            using var stream = new MemoryStream(prefix.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true
            });
            return reader.MoveToContent() == XmlNodeType.Element
                && string.Equals(reader.LocalName, name, StringComparison.OrdinalIgnoreCase);
        }
        catch (XmlException)
        {
            // Non-XML or a prefix that ended before a complete root element.
            return false;
        }
    }
}
