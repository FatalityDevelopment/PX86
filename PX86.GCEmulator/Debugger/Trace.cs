using System;
using System.Buffers.Binary;
using PX86.Grpc;
using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Debugger;

// Execution traces (the traced CPU runs its interpreter, which reports each instruction beside
// its breakpoint test), the bytes a watched store writes, and address translation read in place.
public sealed unsafe partial class Grpc
{
    public override bool SupportsTrace(int processor) => processor is 0 or 1;
    public override void TraceExecution(int processor, bool on)
    {
        if (processor == 0) backend.gekko?.RequestTrace(on);
        else backend.dsp?.RequestTrace(on);
    }

    // A read's bytes are those in memory. The Gekko stops before its store, whose registers say
    // what it writes; a device's bytes are not known when its transfer is tested.
    public override bool WatchValue(int space, ulong address, bool write, Span<byte> value)
    {
        if (!write) return base.WatchValue(space, address, false, value);
        if (!MemoryWatches.Hit(out _, out _, out _, out _, out int cpu) || cpu != 0) return false;
        Span<byte> stored = stackalloc byte[128];
        int count = AccessBytes(backend.gekko, true, stored, out uint target);
        int from = (int)((uint)address - target & 0xFFF); // pages keep their offsets in every space
        if (from + value.Length > count) return false;
        stored.Slice(from, value.Length).CopyTo(value);
        return true;
    }

    // Where the load or store at the PC goes, and its bytes (a store's: what it writes); 0 when it
    // is not one this knows.
    private static int AccessBytes(Processor cpu, bool store, Span<byte> bytes, out uint address)
    {
        address = 0;
        int index = cpu.BreakpointIndex(cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2));
        if (index < 0) return 0;
        uint at = (uint)index << 2;
        uint op = at < RAM.SIZE_MAIN_RAM ? RAM.MAIN_RAM[at >> 2]
            : at < RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL ? RAM.IPL[(at - RAM.SIZE_MAIN_RAM) >> 2]
            : RAM.LOCKED_CACHE[(at - RAM.SIZE_MAIN_RAM - RAM.SIZE_IPL) >> 2];
        int source = (int)(op >> 21) & 31, a = (int)(op >> 16) & 31, b = (int)(op >> 11) & 31;
        uint first = a == 0 ? 0 : cpu.GPr[a].u32;
        uint register = cpu.GPr[source].u32;
        ulong number = cpu.FPr[source].u64;
        address = first + (uint)(short)op;
        if (!store) return LoadBytes(cpu, op, first, ref address);
        switch (op >> 26)
        {
            case 36: case 37: return Word(register, bytes);
            case 38: case 39: bytes[0] = (byte)register; return 1;
            case 44: case 45: BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)register); return 2;
            case 47:
                for (int i = source; i < 32; i++) Word(cpu.GPr[i].u32, bytes[((i - source) * 4)..]);
                return (32 - source) * 4;
            case 52: case 53: return Word(Single(number), bytes);
            case 54: case 55: BinaryPrimitives.WriteUInt64BigEndian(bytes, number); return 8;
            case 60: case 61:
                address = first + (uint)((int)(op << 20) >> 20);
                return Quantized(cpu, source, cpu.SPr[912 + (op >> 12 & 7)], (op & 0x8000) != 0, bytes);
            case 4:
                address = first + cpu.GPr[b].u32;
                if ((op >> 1 & 0x3FF) == 1014) goto zero;
                return (op >> 1 & 0x3F) is 7 or 39
                    ? Quantized(cpu, source, cpu.SPr[912 + (op >> 7 & 7)], (op & 0x400) != 0, bytes) : 0;
            case 31:
                address = first + cpu.GPr[b].u32;
                switch (op >> 1 & 0x3FF)
                {
                    case 150: case 151: case 183: return Word(register, bytes);
                    case 662: return Word(BinaryPrimitives.ReverseEndianness(register), bytes);
                    case 215: case 247: bytes[0] = (byte)register; return 1;
                    case 407: case 439: BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)register); return 2;
                    case 918: BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)register); return 2;
                    case 663: case 695: return Word(Single(number), bytes);
                    case 727: case 759: BinaryPrimitives.WriteUInt64BigEndian(bytes, number); return 8;
                    case 983: return Word((uint)number, bytes);
                    case 661: case 725:
                        int count = b == 0 ? 32 : b;
                        if ((op >> 1 & 0x3FF) == 661) count = (int)(cpu.SPr[Processor.XER] & 127);
                        else address = first;
                        for (int i = 0; i < count; i++) bytes[i] = (byte)(cpu.GPr[source + (i >> 2) & 31].u32 >> 24 - (i & 3) * 8);
                        return count;
                    case 1014: goto zero;
                }
                return 0;
            default: return 0;
        }
    zero: // dcbz: a cache line
        address &= ~31u;
        bytes[..32].Clear();
        return 32;
    }

    private static int LoadBytes(Processor cpu, uint op, uint first, ref uint address)
    {
        int target = (int)(op >> 21) & 31, b = (int)(op >> 11) & 31;
        switch (op >> 26)
        {
            case 34: case 35: return 1;
            case 40: case 41: case 42: case 43: return 2;
            case 32: case 33: case 48: case 49: return 4;
            case 50: case 51: return 8;
            case 46: return (32 - target) * 4;
            case 56: case 57:
                address = first + (uint)((int)(op << 20) >> 20);
                return Elements(cpu.SPr[912 + (op >> 12 & 7)] >> 16, (op & 0x8000) != 0);
            case 4:
                address = first + cpu.GPr[b].u32;
                return (op >> 1 & 0x3F) is 6 or 38 ? Elements(cpu.SPr[912 + (op >> 7 & 7)] >> 16, (op & 0x400) != 0) : 0;
            case 31:
                address = first + cpu.GPr[b].u32;
                switch (op >> 1 & 0x3FF)
                {
                    case 87: case 119: return 1;
                    case 279: case 311: case 343: case 375: case 790: return 2;
                    case 20: case 23: case 55: case 534: case 535: case 567: return 4;
                    case 599: case 631: return 8;
                    case 533: return (int)(cpu.SPr[Processor.XER] & 127);
                    case 597: address = first; return b == 0 ? 32 : b;
                }
                return 0;
            default: return 0;
        }

        static int Elements(uint quantization, bool one) =>
            ((quantization & 7) switch { 0 => 4, 4 or 6 => 1, 5 or 7 => 2, _ => 0 }) * (one ? 1 : 2);
    }

    private static int Word(uint value, Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return 4;
    }

    // stfs's conversion (TLB_Write_FPU).
    private static uint Single(ulong value)
    {
        int exponent = (int)(value >> 52) & 0x7FF;
        uint sign = (uint)(value >> 32) & 0x80000000;
        if (exponent > 896 || value << 1 == 0) return (uint)(value >> 32) & 0xC0000000 | (uint)(value >> 29) & 0x3FFFFFFF;
        return exponent < 874 ? sign : sign | (0x80000000 | (uint)((value & 0x000FFFFFFFFFFFFF) >> 21)) >> 905 - exponent;
    }

    // psq_st's conversion (TLB_Write_PSQ).
    private static int Quantized(Processor cpu, int source, uint quantization, bool one, Span<byte> bytes)
    {
        int type = (int)quantization & 7, done = 0;
        if (type is >= 1 and <= 3) return 0;
        double factor = Math.ScaleB(1.0, (int)(quantization << 18) >> 26);
        (int low, int high) = type switch { 4 => (0, 255), 5 => (0, 65535), 6 => (-128, 127), _ => (-32768, 32767) };
        for (int i = 0; i < (one ? 1 : 2); i++)
        {
            double number = i == 0 ? cpu.FPr[source].ps0 : cpu.FPr[source].ps1;
            if (type == 0) { done += Word(BitConverter.SingleToUInt32Bits((float)number), bytes[done..]); continue; }
            number *= factor;
            int value = (int)Math.Clamp(double.IsNaN(number) ? low : number, low, high);
            if ((type & 1) != 0) bytes[done++] = (byte)(value >> 8);
            bytes[done++] = (byte)value;
        }
        return done;
    }

    // The data translation as the Gekko would do it now (BATs, then segments and the page table),
    // filling nothing and marking no page used. The DSP's addresses are its instructions'.
    public override bool Translate(int processor, uint address, bool write, out int space, out ulong offset)
    {
        space = -1;
        offset = 0;
        var cpu = backend.gekko;
        if (processor != 0) return processor == 1 && base.Translate(1, address, write, out space, out offset) && !(write && space == 5);
        if (cpu?.tlb == null || !DataAddress(cpu, address, write, out uint physical)) return false;
        ref TLB.MapEntry entry = ref cpu.tlb.physicalTable[physical >> 12];
        if (entry.mem32 == null || write && (entry.flags & 4) != 0) return false;
        space = entry.backingIndex switch { 0 => 1, 1 => 2, 4 => 3, _ => -1 };
        offset = physical - entry.vBase;
        return space >= 0 && offset < Spaces[space].Size;
    }

    private static bool DataAddress(Processor cpu, uint address, bool write, out uint physical)
    {
        physical = address;
        uint msr = *cpu.MSR;
        if ((msr & 0x10) == 0) return true;
        bool user = (msr & 0x4000) != 0;
        for (int slot = 536; slot < 544; slot += 2)
        {
            uint upper = cpu.SPr[slot], lower = cpu.SPr[slot + 1];
            uint mask = ~((upper & 0x1FFC) << 15 | 0x1FFFFu);
            if ((upper & (user ? 1u : 2u)) == 0 || (address & mask) != (upper & mask)) continue;
            physical = lower & mask | address & ~mask;
            return (lower & 3) == 2 || !write && (lower & 3) != 0;
        }
        uint segment = cpu.SR[address >> 28];
        if ((segment & 0x80000000) != 0) return false;
        uint vsid = segment & 0x00FFFFFF, page = address >> 12 & 0xFFFF, table = cpu.SPr[Processor.SDR1];
        bool key = (segment & (user ? 0x20000000u : 0x40000000u)) != 0;
        for (uint secondary = 0; secondary < 2; secondary++)
        {
            uint hash = secondary == 0 ? vsid ^ page : ~(vsid ^ page);
            uint group = table & 0xFFFF0000 | hash << 6 & ((table & 0x1FF) << 16 | 0xFFC0);
            if (group > RAM.SIZE_MAIN_RAM - 64) continue;
            uint match = 0x80000000 | vsid << 7 | secondary << 6 | page >> 10;
            for (uint i = 0; i < 8; i++)
            {
                if (RAM.MAIN_RAM[(group >> 2) + i * 2] != match) continue;
                uint lower = RAM.MAIN_RAM[(group >> 2) + i * 2 + 1], protection = lower & 3;
                physical = lower & 0xFFFFF000 | address & 0xFFF;
                return write ? (key ? protection == 2 : protection != 3) : !key || protection != 0;
            }
        }
        return false;
    }
}
