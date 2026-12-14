using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Meridian.ProviderSdk.Declarative;

/// <summary>
/// Reads a CSV response page for a declarative connector and presents its mapped columns as a JSON
/// array of row objects, so CSV rows pass through exactly the same admission rules as JSON rows.
/// </summary>
/// <remarks>
/// The reader is deliberately strict (RFC 4180 with a header row): text must be UTF-8, quoted
/// fields may contain delimiters, doubled quotes and line breaks, and blank lines are skipped. A
/// page is refused as a whole when a mapped column is absent or appears twice in the header, when
/// a quote is unterminated or followed by stray text, or when a record has a different number of
/// fields from the header — a ragged table cannot be attributed column by column. Every mapped
/// cell is presented as a JSON string after trimming; an empty cell is presented as JSON
/// <c>null</c>, so admission reports it as a missing value and never as zero. Unmapped columns are
/// ignored and never retained.
/// </remarks>
public static class DeclarativeCsv
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Converts one CSV page. Returns false with an operator-safe reason when the page cannot be
    /// read under the declared columns.
    /// </summary>
    /// <param name="body">Response bytes.</param>
    /// <param name="delimiter">Field delimiter.</param>
    /// <param name="columns">Field name to header column name, as compiled into the spec.</param>
    /// <param name="maxRecords">Largest number of data records accepted; more is refused.</param>
    /// <param name="json">UTF-8 JSON array of row objects keyed by field name.</param>
    /// <param name="error">Why the page was refused.</param>
    public static bool TryConvert(
        ReadOnlySpan<byte> body,
        char delimiter,
        IReadOnlyList<KeyValuePair<string, string>> columns,
        int maxRecords,
        out byte[] json,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(columns);
        json = [];
        error = null;
        string text;
        try
        {
            text = StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException)
        {
            error = "The CSV response is not valid UTF-8.";
            return false;
        }

        if (text.Length > 0 && text[0] == '﻿')
            text = text[1..];

        var reader = new RecordReader(text, delimiter);
        List<string>? header = null;
        while (header is null)
        {
            if (!reader.TryRead(out var record, out error))
                return false;
            if (record is null)
            {
                error = "The CSV response has no header row.";
                return false;
            }

            if (!IsBlank(record))
                header = record;
        }

        var indexes = new int[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var wanted = columns[i].Value;
            var found = -1;
            for (var c = 0; c < header.Count; c++)
            {
                if (!string.Equals(header[c].Trim(), wanted, StringComparison.Ordinal))
                    continue;
                if (found >= 0)
                {
                    error = $"The CSV header lists column '{wanted}' more than once; the {columns[i].Key} field cannot be attributed.";
                    return false;
                }

                found = c;
            }

            if (found < 0)
            {
                error = $"The CSV header has no column '{wanted}' for the {columns[i].Key} field. The provider's response shape no longer matches the definition.";
                return false;
            }

            indexes[i] = found;
        }

        var buffer = new ArrayBufferWriter<byte>(Math.Max(256, body.Length));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            var recordNumber = 1;
            var records = 0;
            while (true)
            {
                if (!reader.TryRead(out var record, out error))
                    return false;
                if (record is null)
                    break;
                recordNumber++;
                if (IsBlank(record))
                    continue;
                if (record.Count != header.Count)
                {
                    error = $"CSV record {recordNumber} has {record.Count} fields; the header has {header.Count}. A ragged table is not admitted.";
                    return false;
                }

                if (++records > maxRecords)
                {
                    error = $"The CSV response has more than {maxRecords} records.";
                    return false;
                }

                writer.WriteStartObject();
                for (var i = 0; i < columns.Count; i++)
                {
                    var cell = record[indexes[i]].Trim();
                    if (cell.Length == 0)
                        writer.WriteNull(columns[i].Key);
                    else
                        writer.WriteString(columns[i].Key, cell);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        json = buffer.WrittenSpan.ToArray();
        return true;
    }

    private static bool IsBlank(List<string> record) => record.Count == 1 && record[0].Trim().Length == 0;

    /// <summary>Reads one RFC 4180 record at a time.</summary>
    private sealed class RecordReader(string text, char delimiter)
    {
        private int _position;

        public bool TryRead(out List<string>? record, out string? error)
        {
            record = null;
            error = null;
            if (_position >= text.Length)
                return true;

            record = [];
            var field = new StringBuilder();
            while (true)
            {
                if (_position < text.Length && text[_position] == '"')
                {
                    // A quoted field must start at the beginning of the field.
                    if (field.Length > 0)
                    {
                        error = "A CSV field has a quote inside unquoted text.";
                        return false;
                    }

                    _position++;
                    var closed = false;
                    while (_position < text.Length)
                    {
                        var c = text[_position++];
                        if (c != '"')
                        {
                            field.Append(c);
                            continue;
                        }

                        if (_position < text.Length && text[_position] == '"')
                        {
                            field.Append('"');
                            _position++;
                            continue;
                        }

                        closed = true;
                        break;
                    }

                    if (!closed)
                    {
                        error = "A quoted CSV field is not terminated.";
                        return false;
                    }

                    if (_position < text.Length && text[_position] != delimiter && text[_position] != '\r' && text[_position] != '\n')
                    {
                        error = "A quoted CSV field is followed by text before the next delimiter.";
                        return false;
                    }
                }

                while (_position < text.Length && text[_position] != delimiter && text[_position] != '\r' && text[_position] != '\n')
                {
                    if (text[_position] == '"')
                    {
                        error = "A CSV field has a quote inside unquoted text.";
                        return false;
                    }

                    field.Append(text[_position++]);
                }

                record.Add(field.ToString());
                field.Clear();
                if (_position >= text.Length)
                    return true;

                var separator = text[_position++];
                if (separator == delimiter)
                    continue;
                if (separator == '\r' && _position < text.Length && text[_position] == '\n')
                    _position++;
                return true;
            }
        }
    }
}
