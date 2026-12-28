using System.Buffers.Binary;

namespace PX86.XBOXEmulator.DSP;

// Native byte emitter. All relocations are arena-relative, not managed callbacks.
internal sealed partial class X64DSPEmitter
{
    private byte[] code = new byte[1 << 18];
    private readonly List<(int Site, int Target)> unresolved = new(1024);
    internal int Base { get; private set; }
    internal int Length { get; private set; }
    internal ReadOnlySpan<byte> Code => code.AsSpan(0, Length);
    internal X64DSPEmitter(int origin) => Base = origin;
    // Condition-code use of the instruction being emitted (JITx86_DSP56300
    // flag liveness). Any access to SR ([R12+0xE4]) by an emitter that is not
    // a known condition-code writer, or that only uses mode bits and L,
    // reads every condition code. DeadCCR: codes no later instruction reads;
    // a flag writer whose codes are all dead keeps only saturation and L.
    private static ReadOnlySpan<byte> SRDisplacement => [0x24, 0xE4, 0x00, 0x00, 0x00];
    internal int CCRRead, CCRKill, DeadCCR;
    internal bool DeadFlagsUsed;
    internal bool CCRConditional; // what follows may not run: nothing it writes is certain
    private static readonly Dictionary<string, int> CCRWriters = new()
    {
        ["Flags00"] = 0x3C, ["Flags01"] = 0x3E, ["Flags10"] = 0x3D, ["Flags11"] = 0x3F,
        ["SaturatingFlags11"] = 0x3F, ["SaturatingFlags01"] = 0x3E, ["SaturatingRoundedFlags01"] = 0x3E,
        ["ZNFlags"] = 0x0E, ["MidLogic0"] = 0x0E, ["MidLogic1"] = 0x0E, ["MidLogic2"] = 0x0E, ["MidLogic3"] = 0x0E,
        ["ShiftLogical"] = 0x0F, ["ShiftLogicalReg"] = 0x0F, ["MergeMid"] = 0x0E, ["ExplicitOverflow"] = 0x02,
        ["CarryBit"] = 0x01, ["CompareMaximum"] = 0x01,
    };
    private static readonly HashSet<string> ModeOnly = ["ReadAccWord", "ReadAccLong", "Round", "Guard", "RetireLinked",
        "Tail", "LoopBoundary", "CheckLoop", "Dispatch", "RetireRepeat", "FlagsDead", "CondBit", "CondNV", "CondNNZ", "CondNR"];
    internal void Bytes(ReadOnlySpan<byte> bytes, [System.Runtime.CompilerServices.CallerMemberName] string tag = "")
    {
        if (bytes.IndexOf(SRDisplacement) >= 0)
        {
            if (CCRWriters.TryGetValue(tag, out int kill)) CCRKill |= kill;
            else if (!ModeOnly.Contains(tag)) CCRRead = 0x3F;
        }
        if (Length + bytes.Length > code.Length)
            Array.Resize(ref code, Math.Max(code.Length * 2, Length + bytes.Length));
        bytes.CopyTo(code.AsSpan(Length)); Length += bytes.Length;
    }
    internal void Put8(int at, int value) => code[at] = (byte)value;
    // A state offset patched in afterwards: SR (0xE4) counts as a read.
    internal void Put32(int at, int value, [System.Runtime.CompilerServices.CallerMemberName] string tag = "")
    {
        if (value == 0xE4) CCRRead = 0x3F;
        if (value is >= PX86.DSP56300.A0 * 4 and <= PX86.DSP56300.B * 4 && !AccumulatorSafe.Contains(tag)) InvalidateAccumulators();
        BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at, 4), value);
    }
    internal void Put64(int at, long value) => BinaryPrimitives.WriteInt64LittleEndian(code.AsSpan(at, 8), value);
    internal void Rel32(int at, int target)
    {
        if (target == Base + Length) savedEnd = -1;
        if (target < 0) unresolved.Add((at, target));
        else BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(at, 4), target - (Base + at + 4));
    }
    internal bool Resolve(int target, int offset)
    {
        if (offset == Base + Length) savedEnd = -1;
        bool found=false;
        for (int i = unresolved.Count - 1; i >= 0; i--)
            if (unresolved[i].Target == target)
            { Put32(unresolved[i].Site, offset - (Base + unresolved[i].Site + 4)); unresolved.RemoveAt(i); found=true; }
        return found;
    }
    internal (int Length,int Fixups) Mark() => (Length, unresolved.Count);
    internal void Rollback((int Length,int Fixups) mark) { InvalidateAccumulators(); savedEnd = -1; Length=mark.Length; if(unresolved.Count>mark.Fixups) unresolved.RemoveRange(mark.Fixups,unresolved.Count-mark.Fixups); }
    internal bool Resolved => unresolved.Count == 0;
    internal void Restart(int origin)
    {
        Base = origin;
        Rollback(default);
        CCRRead = CCRKill = DeadCCR = 0;
        DeadFlagsUsed = CCRConditional = false;
    }
    // Reading the position (a label or a recorded jump target) ends the
    // saved-slot reuse of Load.
    internal int Here { get { savedEnd = -1; return Base + Length; } }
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
