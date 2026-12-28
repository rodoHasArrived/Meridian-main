using System.Buffers;
using System.Text;
using System.Text.Json;
using Meridian.Infrastructure.Resilience;
using MessagePack;

namespace Meridian.Infrastructure.Adapters.Alpaca;

/// <summary>Alpaca options use MessagePack for both controls and market observations.</summary>
internal sealed class AlpacaOptionsCodec : IWebSocketBinaryCodec
{
    internal static readonly AlpacaOptionsCodec Instance = new();

    public byte[] Encode(string message)
    {
        try
        {
            // Only adapter-generated authentication and subscription commands enter here.
            return MessagePackSerializer.ConvertFromJson(message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException("Could not encode the Alpaca options command.");
        }
    }

    public string Decode(ReadOnlySpan<byte> payload)
    {
        // Never deserialize a remote type. Keep the provider's field order and any
        // duplicate names so the same control validator governs every transport.
        var reader = new MessagePackReader(payload);
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            WriteValue(ref reader, writer, 0);
            if (!reader.End)
                throw new InvalidDataException();
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A malformed control reply could contain part of an echoed credential.
            throw new InvalidDataException("Invalid Alpaca options WebSocket message.");
        }
        finally
        {
            reader.Dispose();
        }
    }

    private static void WriteValue(ref MessagePackReader reader, Utf8JsonWriter writer, int depth)
    {
        if (depth > 16)
            throw new InvalidDataException();
        switch (reader.NextMessagePackType)
        {
            case MessagePackType.Map:
                var fields = reader.ReadMapHeader();
                writer.WriteStartObject();
                for (var i = 0; i < fields; i++)
                {
                    writer.WritePropertyName(reader.ReadString() ?? throw new InvalidDataException());
                    WriteValue(ref reader, writer, depth + 1);
                }
                writer.WriteEndObject();
                break;
            case MessagePackType.Array:
                var items = reader.ReadArrayHeader();
                writer.WriteStartArray();
                for (var i = 0; i < items; i++)
                    WriteValue(ref reader, writer, depth + 1);
                writer.WriteEndArray();
                break;
            case MessagePackType.Extension:
                writer.WriteStringValue(reader.ReadTimestamp());
                break;
            case MessagePackType.String:
                writer.WriteStringValue(reader.ReadString());
                break;
            case MessagePackType.Integer:
                writer.WriteNumberValue(reader.ReadInt64());
                break;
            case MessagePackType.Float:
                writer.WriteNumberValue(reader.ReadDouble());
                break;
            case MessagePackType.Boolean:
                writer.WriteBooleanValue(reader.ReadBoolean());
                break;
            case MessagePackType.Nil when reader.TryReadNil():
                writer.WriteNullValue();
                break;
            default:
                throw new InvalidDataException();
        }
    }
}
