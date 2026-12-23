using System;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.Debugger;

// Where an address is mapped, and what a watched access reads or writes.
public sealed unsafe partial class Grpc
{
    // The RAMs of Spaces, by index.
    private static byte* RamOf(int space, out uint size)
    {
        (nint memory, size) = space switch
        {
            1 => ((nint)RAM.EE, (uint)RAM.SIZE_EE),
            2 => ((nint)RAM.IOP, (uint)RAM.SIZE_IOP),
            3 => ((nint)RAM.EE_SCRATCHPAD, (uint)RAM.SIZE_EE_SCRATCHPAD),
            _ => ((nint)0, 0u)
        };
        return (byte*)memory;
    }

    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = 0;
        offset = 0;
        var tlb = processor == 0 ? EE.EE.instance?.tlb : processor == 1 ? IOP.IOP.instance?.tlb : null;
        uint start = 0, at = 0;
        uint* memory = null;
        if (tlb == null || tlb.TranslateAddress(address, ref start, ref at, ref memory) != 0) return false;
        for (int i = 1; i <= 3; i++)
            if ((byte*)memory == RamOf(i, out uint size) && at < size)
            {
                space = i;
                offset = at;
                return true;
            }
        return false;
    }

    // Asked before the instruction completes: memory still holds what a read gets, and the
    // stored register what a write leaves. A device's transfer has gone on by then.
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value)
    {
        if (!MemoryWatches.Hit(out _, out _, out _, out _, out int cpu) || cpu < 0) return false;
        if (space == 0 && !Translate(0, (uint)address, write, out space, out address)) return write && Stored(cpu, value, null);
        byte* memory = RamOf(space, out uint size);
        if (memory == null || address + (ulong)value.Length > size) return false;
        if (write) return Stored(cpu, value, memory + address);
        new ReadOnlySpan<byte>(memory + address, value.Length).CopyTo(value);
        return true;
    }

    // The value of the store the CPU is stopped at. memory: what it is written over, for the
    // stores that merge with it.
    private static bool Stored(int cpu, Span<byte> value, byte* memory)
    {
        uint pc = cpu == 0 ? (uint)EE.EE.instance.Position : (uint)IOP.IOP.instance.Position;
        if (!Instruction(cpu, pc, out uint code)) return false;
        // Compiled code stops a delay slot's access at its branch.
        if (Branches(code) && !Instruction(cpu, pc + 4, out code)) return false;
        int source = (int)(code >> 16) & 31, width = (code >> 26) switch
        {
            0x28 => 1, 0x29 => 2, 0x2A or 0x2B or 0x2E => 4,
            0x39 when cpu == 0 => 4,
            0x2C or 0x2D or 0x3F when cpu == 0 => 8,
            0x1F or 0x3E when cpu == 0 => 16,
            _ => 0
        };
        if (width != value.Length) return false;
        byte* register;
        uint address;
        if (cpu == 0)
        {
            var ee = EE.EE.instance;
            register = (code >> 26) switch
            {
                0x39 => (byte*)&ee.FPr[source],
                0x3E => (byte*)&ee.VectorUnit0.v0registers->VF[source],
                _ => (byte*)&ee.GPr[source]
            };
            address = ee.GPr[(code >> 21) & 31].u32_1;
        }
        else
        {
            var iop = IOP.IOP.instance;
            register = (byte*)&iop.GPr[source];
            address = iop.GPr[(code >> 21) & 31].u32;
        }
        if ((code >> 26) is not (0x2A or 0x2C or 0x2D or 0x2E))
        {
            new ReadOnlySpan<byte>(register, width).CopyTo(value);
            return true;
        }
        // SWL/SDL store the register's high end up to the address, SWR/SDR its low end from it.
        if (memory == null) return false;
        new ReadOnlySpan<byte>(memory, width).CopyTo(value);
        int at = (int)(address + (uint)(short)code) & (width - 1);
        if ((code >> 26) is 0x2A or 0x2C) new ReadOnlySpan<byte>(register + width - 1 - at, at + 1).CopyTo(value);
        else new ReadOnlySpan<byte>(register, width - at).CopyTo(value[at..]);
        return true;
    }

    internal static bool Instruction(int cpu, uint pc, out uint code)
    {
        code = 0;
        var tlb = cpu == 0 ? EE.EE.instance.tlb : IOP.IOP.instance.tlb;
        uint start = 0, at = 0;
        uint* memory = null;
        if ((pc & 3) != 0 || tlb.TranslateAddress(pc, ref start, ref at, ref memory) != 0 || at / 4 >= RAM.Words(memory)) return false;
        code = memory[at / 4];
        return true;
    }

    internal static bool Branches(uint code) => (code >> 26) switch
    {
        0 => (code & 0x3F) is 8 or 9,
        1 => (code >> 16 & 31) is < 4 or >= 16 and < 20,
        >= 2 and <= 7 or >= 0x14 and <= 0x17 => true,
        0x10 or 0x11 or 0x12 => (code >> 21 & 31) == 8,
        _ => false
    };
}
