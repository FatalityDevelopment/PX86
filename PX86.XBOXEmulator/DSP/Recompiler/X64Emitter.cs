using System.Buffers.Binary;

namespace PX86.XBOXEmulator.DSP;

// Native byte emitter. All relocations are arena-relative, not managed callbacks.
internal sealed partial class X64DSPEmitter
{
    private byte[] code = new byte[16384];
    private readonly List<(int Site, int Target)> unresolved = new();
    internal readonly int Base;
    internal int Length { get; private set; }
    internal ReadOnlySpan<byte> Code => code.AsSpan(0, Length);
    internal X64DSPEmitter(int origin) => Base = origin;
    internal void Bytes(ReadOnlySpan<byte> bytes)
    {
        if (Length + bytes.Length > code.Length)
            Array.Resize(ref code, Math.Max(code.Length * 2, Length + bytes.Length));
        bytes.CopyTo(code.AsSpan(Length)); Length += bytes.Length;
    }
    internal void Put8(int at, int value) => code[at] = (byte)value;
    internal void Put32(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at, 4), value);
    internal void Put64(int at, long value) => BinaryPrimitives.WriteInt64LittleEndian(code.AsSpan(at, 8), value);
    internal void Rel32(int at, int target)
    {
        if (target < 0) unresolved.Add((at, target));
        else Put32(at, target - (Base + at + 4));
    }
    internal bool Resolve(int target, int offset)
    {
        bool found=false;
        for (int i = unresolved.Count - 1; i >= 0; i--)
            if (unresolved[i].Target == target)
            { Put32(unresolved[i].Site, offset - (Base + unresolved[i].Site + 4)); unresolved.RemoveAt(i); found=true; }
        return found;
    }
    internal (int Length,int Fixups) Mark() => (Length, unresolved.Count);
    internal void Rollback((int Length,int Fixups) mark) { Length=mark.Length; if(unresolved.Count>mark.Fixups) unresolved.RemoveRange(mark.Fixups,unresolved.Count-mark.Fixups); }
    internal bool Resolved => unresolved.Count == 0;
    internal int Here => Base + Length;
    internal int Jcc(int condition)
    {
        Bytes([0x0F, (byte)(0x80 | condition), 0, 0, 0, 0]);
        return Length - 4;
    }
    internal int Jmp()
    {
        Bytes([0xE9, 0, 0, 0, 0]); return Length - 4;
    }
    internal void Patch(int at) => Rel32(at, Here);
    internal void Patch(int at, int target) => Rel32(at, target);
}
