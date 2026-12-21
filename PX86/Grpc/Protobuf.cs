using System.Buffers.Binary;
using System.Text;

namespace PX86.Grpc;

internal sealed class RpcError(int status, string message) : Exception(message)
{
    public int Status => status;
    public static RpcError Invalid(string message = "Invalid protobuf request") => new(3, message);
    public static RpcError Unsupported() => new(12, "Operation not implemented for this target");
    public static RpcError Unavailable(string message = "No game running") => new(9, message);
    public static RpcError BufferSize() => new(8, "Message does not fit in a .NET buffer");
}

// The CDP v1 subset uses varints, fixed doubles and length-delimited fields.
// Keep submessages as slices until the handler selects their schema.
internal sealed class Request
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly record struct Field(int Number, int Wire, ulong Value, ReadOnlyMemory<byte> Data);
    private readonly List<Field> fields = new();

    public Request(ReadOnlyMemory<byte> message)
    {
        var bytes = message.Span;
        int offset = 0;
        while (offset < bytes.Length)
        {
            ulong tag = Varint(bytes, ref offset);
            if (tag < 8 || tag > uint.MaxValue) throw RpcError.Invalid();
            int wire = (int)(tag & 7);
            ulong number = 0;
            ReadOnlyMemory<byte> data = default;
            if (wire == 0) number = Varint(bytes, ref offset);
            else
            {
                ulong length = wire switch
                {
                    1 => 8, 2 => Varint(bytes, ref offset), 5 => 4,
                    _ => throw RpcError.Invalid()
                };
                if (length > (ulong)(bytes.Length - offset)) throw RpcError.Invalid();
                data = message.Slice(offset, (int)length);
                offset += (int)length;
            }
            fields.Add(new((int)(tag >> 3), wire, number, data));
        }
    }

    private static ulong Varint(ReadOnlySpan<byte> bytes, ref int offset)
    {
        ulong value = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            if (offset >= bytes.Length) throw RpcError.Invalid();
            byte b = bytes[offset++];
            if (shift == 63 && b > 1) throw RpcError.Invalid();
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw RpcError.Invalid();
    }

    private Field Get(int id, int wire)
    {
        var field = fields.FindLast(f => f.Number == id);
        if (field.Number != 0 && field.Wire != wire) throw RpcError.Invalid();
        return field;
    }

    public bool Has(int id) => fields.Exists(f => f.Number == id);
    public ulong Number(int id) => Get(id, 0).Value;
    public bool Flag(int id) => Number(id) != 0;
    public ReadOnlyMemory<byte> Bytes(int id) => Get(id, 2).Data;
    public string Text(int id) => Utf8.GetString(Bytes(id).Span);
    public double Double(int id) => Has(id) ? BinaryPrimitives.ReadDoubleLittleEndian(Get(id, 1).Data.Span) : 0;
    public Request Message(int id) => Has(id) ? new(Bytes(id)) : throw RpcError.Invalid("Missing message");
    private IEnumerable<ReadOnlyMemory<byte>> Repeated(int id)
    {
        foreach (var field in fields)
            if (field.Number == id)
                yield return field.Wire == 2 ? field.Data : throw RpcError.Invalid();
    }
    public IEnumerable<Request> Messages(int id) => Repeated(id).Select(data => new Request(data));
    public IEnumerable<string> Strings(int id) => Repeated(id).Select(data => Utf8.GetString(data.Span));
}

internal sealed class Reply
{
    private readonly MemoryStream buffer = new();
    public ReadOnlyMemory<byte> Data => buffer.GetBuffer().AsMemory(0, (int)buffer.Length);

    private void Varint(ulong value)
    {
        while (value >= 128)
        {
            buffer.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }
        buffer.WriteByte((byte)value);
    }

    public Reply Number(int id, ulong value)
    {
        Varint((ulong)id << 3);
        Varint(value);
        return this;
    }
    public Reply Flag(int id, bool value) => Number(id, value ? 1UL : 0UL);
    public Reply Double(int id, double value)
    {
        Varint(((ulong)id << 3) | 1);
        Span<byte> data = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(data, value);
        buffer.Write(data);
        return this;
    }
    public Reply Bytes(int id, ReadOnlySpan<byte> value)
    {
        if (buffer.Length + value.Length > Array.MaxLength) throw RpcError.BufferSize();
        Varint(((ulong)id << 3) | 2);
        Varint((ulong)value.Length);
        buffer.Write(value);
        return this;
    }
    public Reply Text(int id, string value) => Bytes(id, Encoding.UTF8.GetBytes(value));
    public Reply Message(int id, Reply value) => Bytes(id, value.Data.Span);
}
