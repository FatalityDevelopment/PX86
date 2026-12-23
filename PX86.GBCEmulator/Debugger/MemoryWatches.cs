using System.Runtime.InteropServices;
using PX86.GBCEmulator.Memory;

namespace PX86.GBCEmulator.Debugger;

// Memory watches (read / write / access), system-wide over every memory the CPU can reach: the
// cartridge ROM (reads) and save RAM, work RAM, video RAM, OAM and HRAM, by backing offset, so
// every alias of a watched byte (echo RAM, banks, the bus and the physical spaces) matches. The
// CPU's data accesses (Bus.Read_CPU / Write_CPU; opcode fetches are not data) test Active only;
// a hit is recorded in the access and the CPU holds right AFTER that instruction (RunX returns
// BreakPointOperation), PC at the next one: an SM83 instruction is several timed bus cycles and
// has no clean point to stop before them (CDP is asked about each access of the instruction then:
// Stops). Resuming runs on from there. OAM DMA and HDMA/GDMA
// (the bus masters) record their hit and the console stops at the end of the slice.
public static unsafe class MemoryWatches
{
    internal const int Rom = 0, Save = 1, Wram = 2, Vram = 3, Oam = 4, Hram = 5;
    private static readonly int[] Sizes = [0x800000, 0x20000, RAM.SIZE_WRAM, RAM.SIZE_VRAM, RAM.SIZE_OAM, RAM.SIZE_HRAM];

    // A watch as the debugger set it (Space/Address in its own space) and the backing ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(int Backing, uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;

    // Any watch applied: the bus's only test.
    internal static bool Active;

    // One bit per byte of each backing, read then write (allocated with the machine).
    private static byte*[]? readBits, writeBits;

    // The watches as applied.
    private static Watch[] applied = [];

    // One access to a watched byte: by the watch's own address, what it read or wrote, and the
    // instruction that made it.
    private readonly record struct Access(Watch Watch, ulong Address, bool Write, byte Value, int Cpu, uint Pc);
    // Those of the CPU's last instruction, and the one shown (while hitPending).
    private static readonly List<Access> made = new();
    private static Access shown;
    private static bool hitPending, judging, cpuStop, deviceStop;

    internal static void Init()
    {
        if (readBits != null) return;
        readBits = new byte*[Sizes.Length]; writeBits = new byte*[Sizes.Length];
        for (int b = 0; b < Sizes.Length; b++)
        {
            readBits[b] = (byte*)NativeMemory.AllocZeroed((nuint)(Sizes[b] / 8 + 8));
            writeBits[b] = (byte*)NativeMemory.AllocZeroed((nuint)(Sizes[b] / 8 + 8));
        }
    }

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

    // Emulation thread, before each slice (and a debugger step): the bitmaps follow the list; the
    // last stop's hit is spent.
    internal static void Slice()
    {
        if (dirty) Apply();
        hitPending = cpuStop = deviceStop = false;
    }

    private static void Apply()
    {
        if (readBits == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        for (int b = 0; b < Sizes.Length; b++)
        {
            new Span<byte>(readBits[b], Sizes[b] / 8 + 8).Clear();
            new Span<byte>(writeBits![b], Sizes[b] / 8 + 8).Clear();
        }
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
                for (uint at = r.Offset; at < r.Offset + r.Length; at++)
                {
                    if (w.Read) readBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                    if (w.Write) writeBits![r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                }
        applied = list;
        Active = list.Length != 0;
        Trace.Apply();
    }

    // The backing byte a CPU address reaches now (as Bus.Read / Bus.Write do), -1 for none:
    // the boot ROM, registers, a mapper write, disabled save RAM, video memory the PPU holds.
    internal static int Locate(Bus bus, ushort address, bool write, bool dma, out int offset)
    {
        offset = 0;
        if (address < 0x8000)
        {
            if (write || bus.cartridge.ROMSize == 0) return -1;
            if (bus.BIOSMapped && (address < 0x100 || (bus.ColorHardware && address >= 0x200 && address < 0x900)) &&
                address < bus.ram.BIOS.Length)
                return -1;
            offset = bus.cartridge.RomOffset(address);
            return Rom;
        }
        if (address < 0xA000)
        {
            if (!dma && bus.ppu.Mode == 3) return -1;
            offset = (address & 0x1FFF) | (bus.ColorMode ? (bus.Registers[0x4F] & 1) << 13 : 0);
            return Vram;
        }
        if (address < 0xC000)
        {
            offset = bus.cartridge.SaveOffset(address);
            return offset < 0 ? -1 : Save;
        }
        if (address < 0xFE00)
        {
            int bank = bus.ColorMode ? Math.Max(1, bus.Registers[0x70] & 7) : 1;
            int at = address & 0x1FFF;
            offset = at < 0x1000 ? at : bank * 0x1000 + (at & 0xFFF);
            return Wram;
        }
        if (address < 0xFEA0)
        {
            if (!dma && (bus.ppu.Mode >= 2 || bus.dmac.OAMActive)) return -1;
            offset = address - 0xFE00;
            return Oam;
        }
        if (address >= 0xFF80 && address < 0xFFFF)
        {
            offset = address - 0xFF80;
            return Hram;
        }
        return -1;
    }

    private static bool Watched(int backing, int offset, bool write)
    {
        byte* bits = write ? writeBits![backing] : readBits![backing];
        return (uint)offset < (uint)Sizes[backing] && (bits[offset >> 3] & (1 << (offset & 7))) != 0;
    }

    // A CPU data access (the bus tests Active first; value: what it writes): the CPU stops after
    // this instruction.
    internal static void Cpu(Bus bus, ushort address, bool write, byte value)
    {
        int backing = Locate(bus, address, write, false, out int offset);
        if (backing < 0 || !Watched(backing, offset, write)) return;
        // What Locate finds is memory: reading it has no effect.
        made.Add(Record(backing, (uint)offset, write, write ? value : bus.Read(address), 0));
        cpuStop = true;
    }

    // A DMA unit's transfer of one byte: its source read by CPU address (-1: none) and the byte
    // (value) it writes. The console stops at the end of the slice.
    internal static void Device(Bus bus, int source, int backing, int offset, byte value)
    {
        if (source >= 0)
        {
            int from = Locate(bus, (ushort)source, false, true, out int at);
            if (from >= 0 && Watched(from, at, false))
            {
                DeviceHit(from, (uint)at, false, value);
            }
        }
        if (Watched(backing, offset, true))
        {
            DeviceHit(backing, (uint)offset, true, value);
        }
    }

    private static void DeviceHit(int backing, uint offset, bool write, byte value)
    {
        if (deviceStop) return;
        shown = Record(backing, offset, write, value, -1);
        hitPending = true;
        // Unless every watch's CDP options (condition, log, hits) let the console run on.
        if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) hitPending = false;
        else deviceStop = true;
    }

    private static Access Record(int backing, uint offset, bool write, byte value, int cpu)
    {
        foreach (Watch w in applied)
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (r.Backing == backing && offset >= r.Offset && offset < r.Offset + r.Length)
                    return new(w, r.Address + (offset - r.Offset), write, value, cpu, Trace.At[0]);
        }
        return new(default, offset, write, value, cpu, Trace.At[0]);
    }

    // Between instructions, with the console held: whether an access made since the last call stops
    // it (the hit shown then) or every watch's CDP options (condition, log, hits) let it run on.
    internal static bool Stops()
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
        cpuStop = deviceStop = false;
        return hitPending;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = shown.Watch; address = shown.Address; bytes = 1; write = shown.Write; cpu = shown.Cpu;
        return hitPending;
    }
    internal static byte Value => shown.Value;
    // While CDP is asked about an access: the CPU is at the instruction that made it.
    internal static bool Asking(out uint pc)
    {
        pc = shown.Pc;
        return judging;
    }

    // The CPU made one, after its instruction (RunX).
    internal static bool TakeCpuStop()
    {
        if (!cpuStop) return false;
        cpuStop = false;
        return true;
    }

    // The end of a slice: something of it to ask CDP about, or to stop on.
    internal static bool Touched => deviceStop || made.Count != 0;
}
