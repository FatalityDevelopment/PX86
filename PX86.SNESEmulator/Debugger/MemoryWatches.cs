using System.Runtime.InteropServices;
using PX86.SNESEmulator.Memory;
using MainCPU = PX86.SNESEmulator.SCPU.SCPU;
using AudioCPU = PX86.SNESEmulator.SMP.SMP;

namespace PX86.SNESEmulator.Debugger;

// Memory watches (read / write / access), system-wide by backing memory: every mirror of a
// watched byte. The watchable memories are numbered as one span: the RAMs by their offset in the
// console's UnifiedMemory section (WRAM, ARAM, VRAM, CGRAM, OAM), then the cartridge SRAM and the
// cartridge ROM (read watches only). One bit per byte of it marks a watch, read then write.
//   S-CPU: a 4 KiB bus page holding watched bytes has MapEntry.watch set (bit 0 read, bit 1
//   write), so only its accesses reach the watch test; the WRAM port ($2180) and the PPU data
//   ports reach WRAM, VRAM, OAM and CGRAM. Instruction fetches (the FETCH register) never match.
//   SMP: ARAM accesses test AramActive.
// The interpreters cannot re-run an instruction part-way (MVN/MVP, RMW, stack pushes), so a
// CPU hit (S-CPU 0, SMP 1) holds the machine right after that instruction completes (CDP is asked
// about each of its accesses then: Stops); resuming simply continues. DMA/HDMA, the DSP's sample and echo accesses and the Super FX record the
// slice's first hit and the console stops at the end of the slice.
public static unsafe class MemoryWatches
{
    internal const int RamSpan = (MemoryLayout.OAM + RAM.SIZE_OAM + 0xFFF) & ~0xFFF;
    internal const int SramBase = RamSpan, RomBase = SramBase + 0x80000;
    internal const int Span = RomBase + 0x600000;

    internal readonly record struct Range(uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    // Any watch applied; any on ARAM.
    internal static bool Active, AramActive;

    private static byte* readBits, writeBits, pageBits;
    private static Bus? bus;

    // The watches as applied.
    private static Watch[] applied = [];

    // One access to watched bytes: by the watch's own address, what it read or wrote (when known)
    // and the instruction that made it.
    private readonly record struct Access(Watch Watch, ulong Address, int Bytes, bool Write, UInt128 Value, bool Known, int Cpu, uint Pc);
    // Those of the CPUs' last instructions, and the one shown (while hitPending: the console stops).
    private static readonly List<Access> made = new();
    private static Access shown;
    private static bool hitPending, judging;

    internal static bool Add(Watch watch)
    {
        if (watch.Ranges.Length == 0) return false;
        lock (watchLock) { watches.RemoveAll(w => w.Id == watch.Id); watches.Add(watch); }
        dirty = true;
        return true;
    }
    internal static bool Remove(ulong id)
    {
        bool removed;
        lock (watchLock) removed = watches.RemoveAll(w => w.Id == id) != 0;
        if (removed) dirty = true;
        return removed;
    }
    internal static Watch[] Snapshot() { lock (watchLock) return watches.ToArray(); }

    // A boot, restart, map rebuild or loaded state: the map is marked again; no stop is pending.
    internal static void Rebind()
    {
        if (readBits == null)
        {
            readBits = (byte*)NativeMemory.AllocZeroed(Span / 8 + 8);
            writeBits = (byte*)NativeMemory.AllocZeroed(RomBase / 8 + 8);
            pageBits = (byte*)NativeMemory.AllocZeroed((Span >> 12) + 2);
        }
        hitPending = false;
        if (Debugger.scpu != null) Debugger.scpu.WatchHold = false;
        if (Debugger.smp != null) Debugger.smp.WatchHold = false;
        lock (watchLock) if (watches.Count != 0 || Active) dirty = true;
    }

    // Emulation thread, between slices: bitmaps and page marks follow the list.
    internal static void Apply()
    {
        MainCPU? cpu = Debugger.scpu;
        if (!dirty || readBits == null || cpu == null) return;
        dirty = false;
        bus = cpu.bus;
        Watch[] list = Snapshot();
        new System.Span<byte>(readBits, Span / 8).Clear();
        new System.Span<byte>(writeBits, RomBase / 8).Clear();
        new System.Span<byte>(pageBits, (Span >> 12) + 1).Clear();
        bool aram = false;
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                uint end = Math.Min(r.Offset + r.Length, (uint)Span);
                if (r.Offset >= end) continue;
                if (w.Read) SetBits(readBits, r.Offset, end);
                if (w.Write && r.Offset < RomBase) SetBits(writeBits, r.Offset, Math.Min(end, (uint)RomBase));
                for (uint page = r.Offset >> 12; page <= (end - 1) >> 12; page++)
                    pageBits[page] |= (byte)((w.Read ? 1 : 0) | (w.Write ? 2 : 0));
                aram |= r.Offset < MemoryLayout.ARAM + RAM.SIZE_ARAM && end > MemoryLayout.ARAM;
            }
        applied = list;
        Active = list.Length != 0;
        AramActive = aram;
        MarkMap(cpu.bus);
        Trace.Apply();
        hitPending = false;
        cpu.WatchHold = false;
        if (Debugger.smp != null) Debugger.smp.WatchHold = false;
    }
    private static void SetBits(byte* bitmap, uint start, uint end)
    {
        for (; start < end && (start & 7) != 0; start++) bitmap[start >> 3] |= (byte)(1 << (int)(start & 7));
        uint whole = (end - start) >> 3;
        new System.Span<byte>(bitmap + (start >> 3), (int)whole).Fill(0xFF);
        for (start += whole << 3; start < end; start++) bitmap[start >> 3] |= (byte)(1 << (int)(start & 7));
    }

    // Bus.InitializeMap rebuilt the map (cartridge load, MEMSEL): its page marks follow the bitmaps.
    internal static void MarkMap(Bus map)
    {
        MapEntry[] table = map.table;
        for (int page = 0; page < table.Length; page++)
        {
            ref MapEntry entry = ref table[page];
            entry.watch = 0;
            if (!Active) continue;
            if (entry.mem8 == null || entry.size == 0) continue;
            long first = SpanOf(entry, 0);
            if (first < 0) continue;
            int bits = 0;
            if (entry.size <= 0x1000)
            {
                long origin = first - entry.pBase % entry.size;
                for (long at = origin >> 12; at <= (origin + entry.size - 1) >> 12; at++) bits |= pageBits[at];
            }
            else
            {
                long last = SpanOf(entry, 0xFFF);
                if (last >= first)
                    for (long at = first >> 12; at <= last >> 12; at++) bits |= pageBits[at];
                else bits = pageBits[first >> 12] | pageBits[last >> 12];
            }
            entry.watch = (byte)bits;
        }
    }

    // The span offset of byte `within` of a mapped page, or -1.
    internal static long SpanOf(in MapEntry entry, int within)
    {
        int offset = entry.pBase + within;
        if (offset >= entry.size) offset %= entry.size;
        return entry.ramType switch
        {
            Bus.RAM_TYPE_WRAM => offset,
            Bus.RAM_TYPE_SRAM => SramBase + offset,
            Bus.RAM_TYPE_ROM => RomBase + offset,
            _ => -1
        };
    }

    private static bool Test(long offset, bool write)
    {
        if ((ulong)offset >= (write ? (ulong)RomBase : Span)) return false;
        byte* bits = write ? writeBits : readBits;
        return (bits[offset >> 3] & (1 << (int)(offset & 7))) != 0;
    }

    private static byte Peek(long offset) => offset < RamSpan ? RAM.WRAM[offset]
        : offset < RomBase ? bus!.cartridge.SRAM[offset - SramBase] : bus!.cartridge.ROM[offset - RomBase];

    // An S-CPU bus byte on a marked page (Bus.Read_SCPU / Write_SCPU; value: what it writes). DMA
    // and HDMA are devices.
    internal static void CpuByte(MainCPU cpu, in MapEntry entry, uint address, bool write, int register, byte value)
    {
        if (register == MainCPU.FETCH || hitPending) return;
        if (write && entry.ramType == Bus.RAM_TYPE_ROM) return;
        long offset = SpanOf(entry, (int)(address & 0xFFF));
        if (offset < 0 || !Test(offset, write)) return;
        // The Super FX running keeps the cartridge from the S-CPU, which then reads something else.
        bool known = write || entry.ramType == Bus.RAM_TYPE_WRAM || !cpu.bus.cartridge.SuperFX || !cpu.bus.gsu.Running;
        if (!write) value = Peek(offset);
        if (cpu.bus.DMAAccessDepth != 0) Device(offset, 1, write, value, known);
        else { Made(Record(offset, 1, write, value, known, 0)); cpu.WatchHold = true; }
    }

    // A RAM byte reached through a port (WRAM $2180, the PPU's VRAM/OAM/CGRAM data ports), by the
    // S-CPU or DMA; callers test Active first (value: what is written).
    internal static void Port(byte* host, int bytes, bool write, int value)
    {
        Bus? map = bus;
        if (hitPending || map == null) return;
        long offset = host - RAM.WRAM;
        for (int i = 0; i < bytes; i++)
        {
            if (!Test(offset + i, write)) continue;
            if (!write) value = Peek(offset + i);
            else value >>= i * 8;
            if (map.DMAAccessDepth != 0 || Debugger.scpu == null) Device(offset + i, bytes - i, write, (uint)value, true);
            else { Made(Record(offset + i, bytes - i, write, (uint)value, true, 0)); Debugger.scpu.WatchHold = true; }
            return;
        }
    }

    // An SMP ARAM access (callers test AramActive). Fetches never match.
    internal static void SmpByte(AudioCPU cpu, ushort address, bool write, int register, byte value)
    {
        if (register == AudioCPU.FETCH || hitPending) return;
        long offset = MemoryLayout.ARAM + address;
        if (!Test(offset, write)) return;
        Made(Record(offset, 1, write, value, true, 1));
        cpu.WatchHold = true;
    }

    // The DSP's ARAM accesses, wrapping at 64 KiB (callers test AramActive; value: what is written).
    internal static void Dsp(int address, int bytes, bool write, uint value)
    {
        if (hitPending) return;
        for (int i = 0; i < bytes; i++)
        {
            long offset = MemoryLayout.ARAM + ((address + i) & 0xFFFF);
            if (!Test(offset, write)) continue;
            UInt128 rest = value >> (i * 8);
            if (!write)
                for (int at = bytes - 1; at >= i; at--) rest = rest << 8 | RAM.ARAM[(address + at) & 0xFFFF];
            Device(offset, bytes - i, write, rest, true);
            return;
        }
    }

    // The Super FX's data accesses of the cartridge ROM / RAM by index (callers test Active;
    // value: what it writes). A word's other byte is at index ^ 1. Its opcodes are no data.
    internal static void Gsu(int register, bool rom, int index, int bits, bool write, int value)
    {
        if (register == GSU.GSUProcessor.OPCODE) return;
        long offset = (rom ? RomBase : SramBase) + index;
        for (int i = 0; i < bits; i += 8, offset ^= 1)
            if (!hitPending && Test(offset, write)) Device(offset, 1, write, write ? (byte)(value >> i) : Peek(offset), true);
    }

    private static void Device(long offset, int bytes, bool write, UInt128 value, bool known)
    {
        shown = Record(offset, bytes, write, value, known, -1);
        hitPending = true;
        // Unless every watch's CDP options (condition, log, hits) let the console run on.
        if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) hitPending = false;
    }

    // The buses hand a CPU's wider access over byte by byte: it is one again. (A word reaching into
    // the registers is started over, its first byte handed over twice.)
    private static void Made(in Access access)
    {
        if (made.Count != 0)
        {
            Access last = made[^1];
            if (last.Watch.Id == access.Watch.Id && last.Write == access.Write && last.Cpu == access.Cpu && last.Pc == access.Pc)
            {
                if (last.Address == access.Address && last.Bytes == access.Bytes) return;
                if (last.Address + (ulong)last.Bytes == access.Address && last.Bytes + access.Bytes <= 4)
                {
                    made[^1] = last with
                    {
                        Bytes = last.Bytes + access.Bytes, Known = last.Known && access.Known,
                        Value = last.Value | access.Value << (last.Bytes * 8)
                    };
                    return;
                }
            }
        }
        made.Add(access);
    }

    private static Access Record(long offset, int bytes, bool write, UInt128 value, bool known, int cpu)
    {
        uint pc = cpu < 0 ? 0 : Trace.At[cpu];
        foreach (Watch w in applied)
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (offset >= r.Offset && offset < r.Offset + r.Length)
                    return new(w, r.Address + (ulong)(offset - r.Offset), bytes, write, value, known, cpu, pc);
        }
        return new(default, (ulong)offset, bytes, write, value, known, cpu, pc);
    }

    // Between instructions, with the console held: whether an access made since the last call stops
    // it (the hit shown then) or every watch's CDP options (condition, log, hits) let it run on.
    internal static bool Stops()
    {
        if (!hitPending)
            foreach (Access access in made)
            {
                shown = access;
                hitPending = judging = true;
                bool passes = GameConsole.ActiveConsole?.Grpc?.WatchPasses() == true;
                judging = false;
                if (!passes) break;
                hitPending = false;
            }
        made.Clear();
        if (Debugger.scpu != null) Debugger.scpu.WatchHold = false;
        if (Debugger.smp != null) Debugger.smp.WatchHold = false;
        return hitPending;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = shown.Watch; address = shown.Address; bytes = shown.Bytes; write = shown.Write; cpu = shown.Cpu;
        return hitPending;
    }
    internal static bool Value(System.Span<byte> bytes)
    {
        if (!shown.Known || bytes.Length > shown.Bytes) return false;
        UInt128 value = shown.Value;
        new System.Span<byte>(&value, bytes.Length).CopyTo(bytes);
        return true;
    }
    // While CDP is asked about an access: the CPU is at the instruction that made it.
    internal static bool Asking(int cpu, out uint pc)
    {
        pc = shown.Pc;
        return judging && cpu == shown.Cpu;
    }

    // Top of a slice (or a debugger step): the stop, if any, was resumed from.
    internal static void ClearHit()
    {
        hitPending = false;
        if (Debugger.scpu != null) Debugger.scpu.WatchHold = false;
        if (Debugger.smp != null) Debugger.smp.WatchHold = false;
    }

    // In a slice: something of it to ask CDP about, or to stop on.
    internal static bool Touched => hitPending || made.Count != 0;

    // Span ranges of an S-CPU bus range, each page by the map as it stands.
    internal static bool BusRanges(Bus map, uint address, ulong length, List<Range> ranges)
    {
        for (ulong at = address, end = address + length; at < end; at++)
        {
            ref MapEntry entry = ref map.table[(at >> 12) & 0xFFF];
            if (entry.mem8 == null || entry.size == 0) continue;
            long offset = SpanOf(entry, (int)(at & 0xFFF));
            if (offset >= 0) AddRange(ranges, offset, 1, at);
        }
        return ranges.Count != 0;
    }
    internal static void AddRange(List<Range> ranges, long offset, uint bytes, ulong at)
    {
        if (ranges.Count != 0 && ranges[^1].Offset + ranges[^1].Length == offset && ranges[^1].Address + ranges[^1].Length == at)
            ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + bytes };
        else ranges.Add(new((uint)offset, bytes, at));
    }
}
