// SPDX-License-Identifier: AGPL-3.0-or-later
// JSON-shaped subset of Erlang External Term Format used by the pinned gateway's harmony-erlpack.
using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

internal static class GatewayEtf
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static byte[] Encode(JsonElement json)
    {
        using var output = new MemoryStream();
        output.WriteByte(131);
        WriteValue(output, json);
        return output.ToArray();
    }

    private static void WriteValue(Stream output, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.WriteByte(116);
                WriteInt(output, value.GetPropertyCount());
                foreach (var item in value.EnumerateObject())
                {
                    WriteString(output, item.Name);
                    WriteValue(output, item.Value);
                }
                break;
            case JsonValueKind.Array:
                output.WriteByte(108);
                WriteInt(output, value.GetArrayLength());
                foreach (var item in value.EnumerateArray()) WriteValue(output, item);
                output.WriteByte(106);
                break;
            case JsonValueKind.String: WriteString(output, value.GetString()!); break;
            case JsonValueKind.Number when value.TryGetInt32(out var n):
                if (n is >= 0 and <= 255) { output.WriteByte(97); output.WriteByte((byte)n); }
                else { output.WriteByte(98); WriteInt(output, n); }
                break;
            case JsonValueKind.Number when value.TryGetInt64(out var wide):
                var magnitude = BigInteger.Abs(new BigInteger(wide)).ToByteArray(isUnsigned: true);
                output.WriteByte(110);
                output.WriteByte((byte)magnitude.Length);
                output.WriteByte((byte)(wide < 0 ? 1 : 0));
                output.Write(magnitude);
                break;
            case JsonValueKind.Number:
                Span<byte> bytes = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(bytes, value.GetDouble());
                output.WriteByte(70);
                output.Write(bytes);
                break;
            default:
                var atom = value.ValueKind switch { JsonValueKind.True => "true"u8, JsonValueKind.False => "false"u8, _ => "nil"u8 };
                output.WriteByte(115);
                output.WriteByte((byte)atom.Length);
                output.Write(atom);
                break;
        }
    }

    private static void WriteString(Stream output, string text)
    {
        var bytes = Utf8.GetBytes(text);
        output.WriteByte(109);
        WriteInt(output, bytes.Length);
        output.Write(bytes);
    }

    private static void WriteInt(Stream output, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        output.Write(bytes);
    }

    public static JsonElement Decode(byte[] frame)
    {
        var reader = new TermReader(frame);
        using var json = new MemoryStream();
        using (var writer = new Utf8JsonWriter(json)) reader.Decode(writer);
        return JsonSerializer.Deserialize<JsonElement>(json.GetBuffer().AsSpan(0, checked((int)json.Length)));
    }

    private ref struct TermReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        private ReadOnlySpan<byte> Take(int size)
        {
            if ((uint)size > remaining.Length) throw new InvalidDataException();
            var value = remaining[..size];
            remaining = remaining[size..];
            return value;
        }
        private byte Byte() => Take(1)[0];
        private int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
        private string String(byte tag) => Utf8.GetString(tag switch
        {
            109 => Take(Int()),
            115 or 119 => Take(Byte()),
            100 or 118 or 107 => Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))),
            _ => throw new InvalidDataException()
        });

        public void Decode(Utf8JsonWriter writer)
        {
            if (Byte() != 131) throw new InvalidDataException();
            ReadValue(writer, 0);
            if (!remaining.IsEmpty) throw new InvalidDataException();
        }

        private void ReadValue(Utf8JsonWriter writer, int depth)
        {
            if (depth > 60) throw new InvalidDataException();
            byte tag = Byte();
            switch (tag)
            {
                case 97: writer.WriteNumberValue(Byte()); break;
                case 98: writer.WriteNumberValue(Int()); break;
                case 70:
                    double number = BinaryPrimitives.ReadDoubleBigEndian(Take(8));
                    if (!double.IsFinite(number)) throw new InvalidDataException();
                    writer.WriteNumberValue(number);
                    break;
                case 110: case 111:
                    int size = tag == 110 ? Byte() : Int();
                    if ((uint)size > 32) throw new InvalidDataException();
                    byte sign = Byte();
                    if (sign > 1) throw new InvalidDataException();
                    var big = new BigInteger(Take(size), isUnsigned: true) * (sign == 0 ? 1 : -1);
                    if (big >= long.MinValue && big <= long.MaxValue) writer.WriteNumberValue((long)big);
                    else writer.WriteStringValue(big.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case 109: case 107: writer.WriteStringValue(String(tag)); break;
                case 100: case 115: case 118: case 119:
                    switch (String(tag))
                    {
                        case "nil": case "null": writer.WriteNullValue(); break;
                        case "false": writer.WriteBooleanValue(false); break;
                        case "true": writer.WriteBooleanValue(true); break;
                        default: throw new InvalidDataException();
                    }
                    break;
                case 106: writer.WriteStartArray(); writer.WriteEndArray(); break;
                case 108: case 116:
                    bool map = tag == 116;
                    int count = Int();
                    if ((uint)count > remaining.Length) throw new InvalidDataException();
                    if (map) writer.WriteStartObject(); else writer.WriteStartArray();
                    for (int i = 0; i < count; i++)
                    {
                        if (map) writer.WritePropertyName(String(Byte()));
                        ReadValue(writer, depth + 1);
                    }
                    if (map) writer.WriteEndObject();
                    else if (Byte() == 106) writer.WriteEndArray();
                    else throw new InvalidDataException();
                    break;
                default: throw new InvalidDataException();
            }
        }
    }
}
