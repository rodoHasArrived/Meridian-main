using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Meridian.Core.IO;

/// <summary>Parses untrusted XML without resolving external references or expanding DTDs.</summary>
public static class BoundedXml
{
    public const int MaxPartBytes = 64 * 1024 * 1024;

    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MaxPartBytes
    };

    public static XDocument LoadPart(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxPartBytes)
            throw new InvalidDataException($"Workbook part '{entry.FullName}' declares {entry.Length} decompressed bytes, over the limit.");

        using var source = entry.Open();
        using var bounded = new PartStream(source);
        try
        {
            using var reader = XmlReader.Create(bounded, Settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Workbook part '{entry.FullName}' contains invalid or prohibited XML.", ex);
        }
    }

    public static XDocument Parse(string text)
    {
        using var input = new StringReader(text);
        using var reader = XmlReader.Create(input, Settings);
        return XDocument.Load(reader);
    }

    // The central directory is untrusted. Enforce the limit as the inflater produces bytes.
    private sealed class PartStream(Stream source) : Stream
    {
        private int _remaining = MaxPartBytes;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = source.Read(buffer, offset, Math.Min(count, _remaining + 1));
            _remaining -= read;
            if (_remaining < 0)
                throw new InvalidDataException("Workbook part exceeds the decompression limit.");
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => MaxPartBytes - _remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
