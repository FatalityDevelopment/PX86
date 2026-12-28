using System.Buffers.Binary;
using System.Text;

namespace PX86.Grpc;

// The protobuf encoding the generated CDP messages (Generated/ConsoleDebug.Messages.cs) use.
public interface IProtoMessage
{
    void Encode(ProtoWriter w);
}

public sealed class ProtoWriter
{
    private readonly MemoryStream buffer = new();
    public ReadOnlyMemory<byte> Data => buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
    public byte[] ToArray() => buffer.ToArray();
    public void Clear() => buffer.SetLength(0);

    public static byte[] Serialize(IProtoMessage message)
    {
        var w = new ProtoWriter();
        message.Encode(w);
        return w.ToArray();
    }

    private void Varint(ulong value)
    {
        while (value >= 128)
        {
            buffer.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }
        buffer.WriteByte((byte)value);
    }
    private void Tag(int field, int wire) => Varint(((ulong)field << 3) | (uint)wire);

    // Proto3: a field at its default is not written unless it has explicit presence (force).
    public void UInt64(int field, ulong value, bool force = false)
    {
        if (value == 0 && !force) return;
        Tag(field, 0); Varint(value);
    }
    public void UInt32(int field, uint value, bool force = false) => UInt64(field, value, force);
    public void Int64(int field, long value, bool force = false) => UInt64(field, (ulong)value, force);
    public void Int32(int field, int value, bool force = false) => UInt64(field, (ulong)(long)value, force);
    public void Bool(int field, bool value, bool force = false) => UInt64(field, value ? 1UL : 0UL, force);
    public void Double(int field, double value, bool force = false)
    {
        if (value == 0 && !force) return;
        Tag(field, 1);
        Span<byte> data = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(data, value);
        buffer.Write(data);
    }
    public void Float(int field, float value, bool force = false)
    {
        if (value == 0 && !force) return;
        Tag(field, 5);
        Span<byte> data = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(data, value);
        buffer.Write(data);
    }
    public void Bytes(int field, ReadOnlySpan<byte> value, bool force = false)
    {
        if (value.Length == 0 && !force) return;
        if (buffer.Length + value.Length > Array.MaxLength) throw RpcError.BufferSize();
        Tag(field, 2); Varint((ulong)value.Length); buffer.Write(value);
    }
    public void Bytes(int field, byte[]? value, bool force = false) => Bytes(field, (ReadOnlySpan<byte>)(value ?? []), force);
    public void String(int field, string? value, bool force = false) =>
        Bytes(field, Encoding.UTF8.GetBytes(value ?? ""), force);
    public void Message(int field, IProtoMessage? value)
    {
        if (value == null) return;
        var inner = new ProtoWriter();
        value.Encode(inner);
        Bytes(field, inner.Data.Span, true);
    }
    public void Entry(int field, Action<ProtoWriter> write)
    {
        var inner = new ProtoWriter();
        write(inner);
        Bytes(field, inner.Data.Span, true);
    }
    public void Packed<T>(int field, List<T> values, Func<T, ulong> convert)
    {
        if (values.Count == 0) return;
        var inner = new ProtoWriter();
        foreach (T value in values) inner.Varint(convert(value));
        Bytes(field, inner.Data.Span, true);
    }
}

public ref struct ProtoReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly ReadOnlySpan<byte> data;
    private int offset;
    public ProtoReader(ReadOnlySpan<byte> data) { this.data = data; offset = 0; }
    public readonly bool End => offset >= data.Length;

    public bool Next(out int field, out int wire)
    {
        field = wire = 0;
        if (offset >= data.Length) return false;
        ulong tag = Varint();
        if (tag < 8 || tag > uint.MaxValue) throw RpcError.Invalid();
        field = (int)(tag >> 3);
        wire = (int)(tag & 7);
        return true;
    }

    public ulong Varint()
    {
        ulong value = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            if (offset >= data.Length) throw RpcError.Invalid();
            byte b = data[offset++];
            if (shift == 63 && b > 1) throw RpcError.Invalid();
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return value;
        }
        throw RpcError.Invalid();
    }

    private ReadOnlySpan<byte> Take(int length)
    {
        if (length < 0 || length > data.Length - offset) throw RpcError.Invalid();
        var slice = data.Slice(offset, length);
        offset += length;
        return slice;
    }
    private ReadOnlySpan<byte> Delimited()
    {
        ulong length = Varint();
        if (length > int.MaxValue) throw RpcError.Invalid();
        return Take((int)length);
    }

    public double Double() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
    public float Float() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
    public byte[] Bytes() => Delimited().ToArray();
    public string String() => Utf8.GetString(Delimited());
    public ProtoReader Message() => new(Delimited());

    public void Skip(int wire)
    {
        switch (wire)
        {
            case 0: Varint(); break;
            case 1: Take(8); break;
            case 2: Delimited(); break;
            case 5: Take(4); break;
            default: throw RpcError.Invalid();
        }
    }
}
