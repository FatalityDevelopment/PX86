using System.Runtime.InteropServices;
using PX86.GBAEmulator.Memory;
using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator.Debugger;

// Memory watches (read / write / access), system-wide by backing memory: every mirror of a
// watched byte. The watchable memories are numbered as one span: the RAMs by their offset in the
// console's UnifiedMemory section (EWRAM, IWRAM, palette, VRAM, OAM), then the BIOS, the cartridge
// save memory and the cartridge ROM (read watches only). One bit per byte of it marks a watch,
// read then write. A bus page that maps watched bytes is Bus.Watched with its own type kept in
// MapEntry.watchType, so only its data accesses reach the watch test (instruction fetches never
// match). The interpreter cannot re-run an instruction part-way (LDM/STM/SWP, the firmware's
// copies and decompressors acting for the CPU), so a CPU hit holds the machine right after that
// instruction completes (CDP is asked about each of its accesses then: Stops); resuming simply
// continues. DMA (sound FIFO DMA included) records the
// slice's first hit and the console stops at the end of the slice.
public static unsafe class MemoryWatches
{
    internal const int RamSpan = (MemoryLayout.OAM + RAM.SIZE_OAM + 0xFFF) & ~0xFFF;
    internal const int BiosBase = RamSpan, SaveBase = BiosBase + 0x4000, RomBase = SaveBase + 0x20000;
    internal const int Span = RomBase + 0x2000000;

    // A watch as the debugger set it (Space/Address in its own space) and the span ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    internal static volatile bool Active;

    // One bit per byte of the span (the write map stops at the ROM); per 4 KiB of it, bit 0 read / bit 1 write.
    private static byte* readBits, writeBits, pageBits;

    // The watches as applied.
    private static Watch[] applied = [];

    // One access to watched bytes: by the watch's own address, what it read or wrote (when known)
    // and the instruction that made it.
    private readonly record struct Access(Watch Watch, ulong Address, int Bytes, bool Write, ulong Value, bool Known, int Cpu, uint Pc);
    // Those of the CPU's last instruction, and the one shown (while hitPending).
    private static readonly List<Access> made = new();
    private static Access shown;
    private static bool hitPending, judging, deviceStop;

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

    // A boot, restart or loaded state: the bus map is marked again; no stop is pending.
    internal static void Rebind()
    {
        if (readBits == null)
        {
            readBits = (byte*)NativeMemory.AllocZeroed(Span / 8 + 8);
            writeBits = (byte*)NativeMemory.AllocZeroed(RomBase / 8 + 8);
            pageBits = (byte*)NativeMemory.AllocZeroed((Span >> 12) + 2);
        }
        hitPending = deviceStop = false;
        if (Debugger.cpu != null) Debugger.cpu.WatchHold = false;
        lock (watchLock) if (watches.Count != 0 || Active) dirty = true;
    }

    // Emulation thread, between slices: bitmaps and page types follow the list.
    internal static void Apply()
    {
        MainCPU? cpu = Debugger.cpu;
        if (!dirty || readBits == null || cpu == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        new System.Span<byte>(readBits, Span / 8).Clear();
        new System.Span<byte>(writeBits, RomBase / 8).Clear();
        new System.Span<byte>(pageBits, (Span >> 12) + 1).Clear();
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                uint end = Math.Min(r.Offset + r.Length, (uint)Span);
                if (r.Offset >= end) continue;
                if (w.Read) SetBits(readBits, r.Offset, end);
                if (w.Write && r.Offset < RomBase) SetBits(writeBits, r.Offset, Math.Min(end, (uint)RomBase));
                for (uint page = r.Offset >> 12; page <= (end - 1) >> 12; page++)
                    pageBits[page] |= (byte)((w.Read ? 1 : 0) | (w.Write ? 2 : 0));
            }
        applied = list;
        Active = list.Length != 0;
        Trace.Apply();
        MapEntry[] table = cpu.bus.table;
        for (int page = 0; page < table.Length; page++)
        {
            ref MapEntry entry = ref table[page];
            byte own = entry.ramType == Bus.Watched ? entry.watchType : entry.ramType;
            bool watched = Active && PageBits(cpu.bus, (uint)page << 12, own) != 0;
            entry.watchType = own;
            entry.ramType = watched ? Bus.Watched : own;
        }
        hitPending = deviceStop = false;
        cpu.WatchHold = false;
    }
    private static void SetBits(byte* bitmap, uint start, uint end)
    {
        for (; start < end && (start & 7) != 0; start++) bitmap[start >> 3] |= (byte)(1 << (int)(start & 7));
        uint whole = (end - start) >> 3;
        new System.Span<byte>(bitmap + (start >> 3), (int)whole).Fill(0xFF);
        for (start += whole << 3; start < end; start++) bitmap[start >> 3] |= (byte)(1 << (int)(start & 7));
    }

    // The span bytes one 4 KiB bus page reaches: [offset, offset + length) and, for flash save
    // memory, the same bytes of its second bank. Length 0: none (I/O, unmapped).
    internal static int PageSpan(Bus bus, uint page, byte type, out long offset, out bool flashBanks)
    {
        flashBanks = false;
        offset = 0;
        ref MapEntry entry = ref bus.table[(page >> 12) & 0xffff];
        switch (type)
        {
            case Bus.WorkRAM: case Bus.InternalRAM: case Bus.VideoRAM:
                offset = entry.mem8 + entry.pBase - RAM.EWRAM;
                return 0x1000;
            case Bus.PaletteRAM: case Bus.ObjectRAM:
                offset = entry.mem8 - RAM.EWRAM;
                return 0x400;
            case Bus.Bios:
                offset = BiosBase + (page & 0x3fff);
                return 0x1000;
            case Bus.ROM:
                offset = RomBase + (page & 0x1ffffff);
                return 0x1000;
            case Bus.SaveRAM:
                flashBanks = bus.cartridge.IsFlash;
                offset = SaveBase + (flashBanks ? page & 0xffff : page & 0x7fff);
                return 0x1000;
            default:
                return 0;
        }
    }

    private static int PageBits(Bus bus, uint page, byte type)
    {
        int length = PageSpan(bus, page, type, out long offset, out bool flashBanks);
        if (length == 0) return 0;
        int bits = 0;
        for (long at = offset >> 12; at <= (offset + length - 1) >> 12; at++) bits |= pageBits[at];
        if (flashBanks) bits |= pageBits[(offset + 0x10000) >> 12];
        return bits;
    }

    // The span offset of the first watched byte of [offset, offset+bytes), or -1.
    private static long Test(long offset, int bytes, bool write)
    {
        if (write && offset + bytes > RomBase) return -1;
        byte* bits = write ? writeBits : readBits;
        for (long at = offset; at < offset + bytes; at++)
            if ((bits[at >> 3] & (1 << (int)(at & 7))) != 0) return at;
        return -1;
    }

    // A data read on a Watched page (Bus.Read_CPU): tests it and returns the page's own type.
    internal static byte Read(MainCPU cpu, ref MapEntry entry, uint address, uint aligned, int bits, int register, bool instruction)
    {
        byte type = entry.watchType;
        if (instruction) return type;
        long offset;
        int bytes = bits >> 3;
        switch (type)
        {
            case Bus.WorkRAM: case Bus.InternalRAM: case Bus.VideoRAM:
                offset = entry.mem8 + entry.pBase + (aligned & 0xfff) - RAM.EWRAM; break;
            case Bus.PaletteRAM: case Bus.ObjectRAM:
                offset = entry.mem8 + (aligned & 0x3ff) - RAM.EWRAM; break;
            case Bus.Bios:
                offset = BiosBase + (aligned & 0x3fff); break;
            case Bus.ROM:
                if (bits == 16 && cpu.bus.cartridge.IsEEPROM(address)) return type;
                offset = RomBase + (aligned & 0x1ffffff); break;
            case Bus.SaveRAM:
                offset = SaveBase + cpu.bus.cartridge.SaveOffset(address); bytes = 1; break;
            default:
                return type;
        }
        long at = Test(offset, bytes, false);
        if (at < 0) return type;
        ulong value = 0;
        bool known = true;
        switch (type)
        {
            // Read from outside, the BIOS answers with what it last fetched.
            case Bus.Bios:
                value = (cpu.runState->Address < 0x4000 ? *(uint*)(entry.mem8 + (aligned & ~3u)) : cpu.bus.BIOSLatch) >> ((int)(aligned & 3) * 8); break;
            case Bus.ROM:
                known = offset - RomBase + bytes <= cpu.bus.cartridge.ROMSize;
                if (known) cpu.bus.cartridge.ROM.AsSpan((int)(offset - RomBase), bytes).CopyTo(new System.Span<byte>(&value, 8));
                break;
            case Bus.SaveRAM:
                value = cpu.bus.cartridge.ReadSave(address); break;
            default:
                new System.Span<byte>(RAM.EWRAM + offset, bytes).CopyTo(new System.Span<byte>(&value, 8)); break;
        }
        Hit(cpu, offset, at, bytes, false, value, known, register);
        return type;
    }

    // A write on a Watched page (Bus.Write_CPU): tests the bytes it changes and returns the
    // page's own type.
    internal static byte Write(MainCPU cpu, ref MapEntry entry, uint address, uint aligned, int bits, int register)
    {
        byte type = entry.watchType;
        long offset;
        int bytes = bits >> 3;
        switch (type)
        {
            case Bus.WorkRAM: case Bus.InternalRAM:
                offset = entry.mem8 + entry.pBase + (aligned & 0xfff) - RAM.EWRAM; break;
            case Bus.VideoRAM:
                if (bits == 8)
                {
                    // Byte writes reach BG VRAM as both bytes of the halfword; OBJ VRAM ignores them.
                    if (entry.pBase + (aligned & 0xFFF) >= ((cpu.bus.Registers[0] & 7) >= 3 ? 0x14000 : 0x10000)) return type;
                    aligned &= ~1u; bytes = 2;
                }
                offset = entry.mem8 + entry.pBase + (aligned & 0xfff) - RAM.EWRAM; break;
            case Bus.PaletteRAM:
                if (bits == 8) { aligned &= ~1u; bytes = 2; }
                offset = entry.mem8 + (aligned & 0x3ff) - RAM.EWRAM; break;
            case Bus.ObjectRAM:
                if (bits == 8) return type;
                offset = entry.mem8 + (aligned & 0x3ff) - RAM.EWRAM; break;
            case Bus.SaveRAM:
                offset = SaveBase + cpu.bus.cartridge.SaveOffset(address); bytes = 1; break;
            default:
                return type;
        }
        long at = Test(offset, bytes, true);
        if (at < 0) return type;
        ulong value = cpu.GPr[register].u32;
        // As the bus drives it: a byte on both halves of the 16-bit video memories, the save
        // memory's lane of a wider write.
        if (type == Bus.SaveRAM) value >>= (int)(address & (uint)(bits / 8 - 1)) * 8;
        else if (bits == 8 && bytes == 2) value = (value & 255) * 0x101;
        Hit(cpu, offset, at, bytes, true, value, true, register);
        return type;
    }

    // The CPU (or the firmware acting for it) holds after its instruction; DMA's first hit of
    // the slice is kept and the console stops at the slice's end.
    // The access is of `bytes` from `offset` (their value), its first watched byte `at`.
    private static void Hit(MainCPU cpu, long offset, long at, int bytes, bool write, ulong value, bool known, int register)
    {
        bool device = register == MainCPU.DMA;
        if (device && deviceStop) return;
        Access access = Record(at, bytes - (int)(at - offset), write, value >> ((int)(at - offset) * 8), known, device ? -1 : 0);
        if (!device)
        {
            made.Add(access);
            cpu.WatchHold = true;
            return;
        }
        shown = access;
        hitPending = true;
        // Unless every watch's CDP options (condition, log, hits) let the console run on.
        if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) hitPending = false;
        else deviceStop = true;
    }

    private static Access Record(long offset, int bytes, bool write, ulong value, bool known, int cpu)
    {
        foreach (Watch w in applied)
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (offset >= r.Offset && offset < r.Offset + r.Length)
                    return new(w, r.Address + (ulong)(offset - r.Offset), bytes, write, value, known, cpu, Trace.At[0]);
        }
        return new(default, (ulong)offset, bytes, write, value, known, cpu, Trace.At[0]);
    }

    // Between instructions, with the console held: whether an access made since the last call stops
    // it (the hit shown then) or every watch's CDP options (condition, log, hits) let it run on.
    internal static bool Stops(MainCPU cpu)
    {
        if (!deviceStop)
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
        deviceStop = cpu.WatchHold = false;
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
        ulong value = shown.Value;
        new System.Span<byte>(&value, bytes.Length).CopyTo(bytes);
        return true;
    }
    // While CDP is asked about an access: the CPU is at the instruction that made it.
    internal static bool Asking(out uint pc)
    {
        pc = shown.Pc;
        return judging;
    }

    // Top of a slice: the stop (if any) was resumed from.
    internal static void ClearHit(MainCPU cpu)
    {
        hitPending = false;
        cpu.WatchHold = false;
    }

    // The end of a slice: something of it to ask CDP about, or to stop on.
    internal static bool Touched => deviceStop || made.Count != 0;

    // Span ranges of a CPU bus range, each page by the map as it stands (flash: both banks).
    internal static bool BusRanges(Bus bus, uint address, ulong length, List<Range> ranges)
    {
        for (ulong at = address, end = address + length; at < end;)
        {
            uint page = (uint)at & ~0xfffu;
            ulong next = Math.Min(end, (ulong)page + 0x1000);
            if (at < 0x10000000)
            {
                ref MapEntry entry = ref bus.table[(page >> 12) & 0xffff];
                byte type = entry.ramType == Bus.Watched ? entry.watchType : entry.ramType;
                int size = PageSpan(bus, page, type, out long offset, out bool flashBanks);
                if (size != 0)
                {
                    uint within = (uint)at & 0xfff, count = (uint)(next - at);
                    if (size == 0x400)
                    {
                        // Palette / OAM: 1 KiB mirrored four times in the page.
                        for (uint b = within; b < within + count;)
                        {
                            uint run = Math.Min(within + count, (b | 0x3ff) + 1) - b;
                            AddRange(ranges, offset + (b & 0x3ff), run, page + b);
                            b += run;
                        }
                    }
                    else if (type != Bus.Bios || page < 0x4000)
                    {
                        AddRange(ranges, offset + within, count, at);
                        if (flashBanks) AddRange(ranges, offset + 0x10000 + within, count, at);
                    }
                }
            }
            at = next;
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
