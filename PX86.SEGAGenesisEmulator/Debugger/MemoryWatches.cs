using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.Debugger;

// Memory watches (read / write / access), system-wide: main RAM, Z80 RAM, the cartridge ROM and
// the VDP's VRAM / CRAM / VSRAM, every alias of a watched byte. A RAM or ROM page a watch covers
// is RAM_TYPE_DBGWATCH in the 68000's and the Z80's page tables (the type it stands for kept in
// TLB.watchType), so only its accesses reach the test here; the VDP tests its memories while a
// video watch is set. The interpreters change address registers before their accesses, so a CPU
// hit holds the machine right after the instruction (both CPUs look for it before their next one,
// through BreakpointCount, which Trace adds to while any watch is set; CDP is asked about each of
// its accesses then: Stops); the VDP's DMA records its hit and the console stops at the end of the
// slice.
public static unsafe class MemoryWatches
{
    internal const int Main = 0, Z80 = 1, ROM = 2, VRAM = 3, CRAM = 4, VSRAM = 5;
    private const int Backings = 6;
    private static readonly uint[] sizes = [RAM.SIZE_MAIN_RAM, RAM.SIZE_Z80_RAM, 0, RAM.SIZE_VRAM, RAM.SIZE_CRAM, RAM.SIZE_VSRAM];

    // A watch as the debugger set it (Space/Address in its own space) and the memory ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(int Backing, uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    // Something for the start of the next slice: the list changed, or a hit is shown.
    internal static volatile bool Pending;

    // The accessor of what runs now: 0 the 68000, 1 the Z80, -1 the VDP / hardware.
    internal static int Cpu;
    // A CPU's last instruction made watched accesses: its interpreter asks Stops before the next.
    internal static bool Hold68000, HoldZ80;
    // The Z80 runs inside a 68000 access (its catch-up): a hold waits for the slice's own run.
    internal static bool Z80CatchUp;
    // The instruction each CPU fetches (its count and address): its fetch reads go unwatched.
    internal static long FetchCount68000 = -1, FetchCountZ80 = -1;
    internal static uint FetchAt68000, FetchAtZ80;
    internal static bool Active, VideoActive;

    // One bit per byte of each backing, read then write (allocated at a launch).
    private static readonly byte*[] readBits = new byte*[Backings], writeBits = new byte*[Backings];
    private static readonly byte*[] watchedPages = new byte*[Backings];
    private static uint romBits;
    private static Program? machine;

    // The watches as applied.
    private static Watch[] applied = [];

    // One access to watched bytes: by the watch's own address, what it read or wrote (as it lies in
    // memory, the first byte lowest) and the instruction that made it.
    private readonly record struct Access(Watch Watch, ulong Address, int Bytes, bool Write, ulong Value, int Cpu, uint Pc);
    // Those of the CPUs' last instructions, and the one shown (while hitPending: the console stops).
    private static readonly List<Access> made = new();
    private static Access shown;
    private static bool hitPending, judging;

    internal static bool Add(Watch watch)
    {
        if (watch.Ranges.Length == 0) return false;
        lock (watchLock) { watches.RemoveAll(w => w.Id == watch.Id); watches.Add(watch); }
        dirty = Pending = true;
        return true;
    }
    internal static bool Remove(ulong id)
    {
        bool removed;
        lock (watchLock) removed = watches.RemoveAll(w => w.Id == id) != 0;
        if (removed) dirty = Pending = true;
        return removed;
    }
    internal static Watch[] Snapshot() { lock (watchLock) return watches.ToArray(); }

    // A launch or a loaded state: the tables are applied again before the next slice; no stop is
    // pending.
    internal static void Rebind(Program backend)
    {
        machine = backend;
        ClearHit();
        FetchCount68000 = FetchCountZ80 = -1;
        sizes[ROM] = (uint)backend.hw.cartridge.ROMSize;
        for (int b = 0; b < Backings; b++)
        {
            // The ROM's grow with a bigger cartridge; the others are allocated once.
            if (readBits[b] != null && (b != ROM || sizes[ROM] <= romBits)) continue;
            if (readBits[b] != null)
            {
                NativeMemory.Free(readBits[b]); NativeMemory.Free(writeBits[b]); NativeMemory.Free(watchedPages[b]);
            }
            uint size = b == ROM ? Math.Max(sizes[ROM], 0x400000u) : sizes[b];
            readBits[b] = (byte*)NativeMemory.AllocZeroed(size / 8 + 8);
            writeBits[b] = (byte*)NativeMemory.AllocZeroed(size / 8 + 8);
            watchedPages[b] = (byte*)NativeMemory.AllocZeroed((size >> 12) + 1);
            if (b == ROM) romBits = size;
        }
        dirty = Pending = true;
    }

    // Emulation thread, at the start of a slice or a debugger step: the list applied, the shown
    // hit dropped.
    internal static void BeginSlice(Program backend)
    {
        Pending = false;
        ClearHit();
        if (dirty) Apply(backend);
    }

    private static void ClearHit()
    {
        hitPending = Hold68000 = HoldZ80 = false;
        made.Clear();
    }

    private static void Apply(Program backend)
    {
        if (machine == null || backend.m68000 == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        for (int b = 0; b < Backings; b++)
        {
            uint size = sizes[b];
            new Span<byte>(readBits[b], (int)(size / 8 + 1)).Clear();
            new Span<byte>(writeBits[b], (int)(size / 8 + 1)).Clear();
            new Span<byte>(watchedPages[b], (int)((size >> 12) + 1)).Clear();
        }
        bool any = false, video = false;
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                if (r.Offset + r.Length > sizes[r.Backing]) continue;
                for (uint at = r.Offset; at < r.Offset + r.Length; at++)
                {
                    if (w.Read) readBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                    if (w.Write) writeBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                }
                for (uint page = r.Offset >> 12; page <= (r.Offset + r.Length - 1) >> 12; page++)
                    watchedPages[r.Backing][page] = 1;
                any = true;
                video |= r.Backing >= VRAM;
            }
        bool rom = any && new ReadOnlySpan<byte>(watchedPages[ROM], (int)((sizes[ROM] >> 12) + 1)).IndexOfAnyExcept((byte)0) >= 0;
        foreach (TLB tlb in new[] { backend.m68000.tlb, backend.z80.tlb })
            for (int page = 0; page < tlb.table.Length; page++)
            {
                ref TLB.MapEntry e = ref tlb.table[page];
                if (e.ramType == TLB.RAM_TYPE_DBGWATCH) e.ramType = tlb.watchType[page];
                bool watched = false;
                uint offset = ((uint)page << 12) - e.vBase;
                switch (e.ramType)
                {
                    case TLB.RAM_TYPE_RAM:
                        int backing = e.region == TLB.Z80_RAM ? Z80 : Main;
                        watched = offset < sizes[backing] && watchedPages[backing][offset >> 12] != 0;
                        break;
                    case TLB.RAM_TYPE_ROM:
                        watched = offset < sizes[ROM] && watchedPages[ROM][offset >> 12] != 0;
                        break;
                    case TLB.RAM_TYPE_CARTRIDGE:
                        // Banked: any ROM watch covers every window (the banks move).
                        watched = rom;
                        break;
                }
                if (!watched) continue;
                tlb.watchType[page] = e.ramType;
                e.ramType = TLB.RAM_TYPE_DBGWATCH;
            }
        applied = list;
        Active = any;
        VideoActive = video;
        Trace.Apply();
    }

    // The TLB's test of an access to a watched page: bytes [address, address+bytes) of that CPU's
    // bus, resolved byte by byte (every alias, the cartridge by its banking); value: what it writes.
    internal static void Check(TLB tlb, uint address, int bytes, bool write, uint value)
    {
        if (!Active || machine == null) return;
        // An instruction's own fetch.
        if (!write && Cpu >= 0)
        {
            if (Cpu == 0 ? machine.m68000.runState->Count == FetchCount68000 && machine.m68000.runState->Address == FetchAt68000
                : machine.z80.runState->Count == FetchCountZ80 && machine.z80.runState->Address == FetchAtZ80)
                return;
        }
        // A long across two pages reaches the second as an access of its own.
        int here = (int)Math.Min((uint)bytes, 0x1000 - (address & 0xFFF));
        for (int i = 0; i < here; i++)
        {
            uint at = (address + (uint)i) & (tlb.cpu == 0 ? 0xFFFFFFu : 0xFFFFu);
            int page = (int)(at >> 12);
            ref TLB.MapEntry e = ref tlb.table[page];
            if (e.ramType != TLB.RAM_TYPE_DBGWATCH) continue;
            int backing;
            uint offset;
            switch (tlb.watchType[page])
            {
                case TLB.RAM_TYPE_CARTRIDGE:
                {
                    var cartridge = tlb.cartridge;
                    if ((cartridge.SRAMControl & 1) != 0 && cartridge.SRAMSize != 0 && at >= cartridge.SRAMStart && at <= cartridge.SRAMEnd) continue;
                    int rom = cartridge.RomOffset(at);
                    if (rom < 0) continue;
                    backing = ROM;
                    offset = (uint)rom;
                    break;
                }
                case TLB.RAM_TYPE_ROM:
                    backing = ROM;
                    offset = at - e.vBase;
                    break;
                default:
                    backing = e.region == TLB.Z80_RAM ? Z80 : Main;
                    offset = at - e.vBase;
                    break;
            }
            if (offset >= sizes[backing]) continue;
            byte* bits = write ? writeBits[backing] : readBits[backing];
            if ((bits[offset >> 3] & (1 << (int)(offset & 7))) == 0) continue;
            Hit(backing, offset, here - i, write, write ? InMemory(value, bytes, i) : 0);
            return;
        }
    }

    // A big-endian value of `bytes` bytes as it lies in memory from its byte `first` on.
    private static ulong InMemory(uint value, int bytes, int first)
    {
        ulong memory = 0;
        for (int i = first; i < bytes; i++) memory |= (ulong)(byte)(value >> ((bytes - 1 - i) * 8)) << ((i - first) * 8);
        return memory;
    }

    // A VDP access to its memories: the data port (by its code and address; value: the word
    // written) ...
    internal static void TestPort(int code, uint address, bool write, ushort value)
    {
        switch (code & 0x0F)
        {
            case 0: if (!write) Test(VRAM, address & 0xFFFE, 2, false); break;
            case 0x0C: if (!write) Test(VRAM, address ^ 1, 1, false); break;
            // An odd VRAM address swaps the word's bytes.
            case 1: if (write) Test(VRAM, address & 0xFFFE, 2, true, (address & 1) == 0 ? value : (uint)(value >> 8 | (value & 0xFF) << 8)); break;
            case 3: if (write) Test(CRAM, address & 0x7E, 2, true, value & 0x0EEEu); break;
            case 8: if (!write) Test(CRAM, address & 0x7E, 2, false); break;
            case 4:
            case 5:
                if (write == ((code & 0x0F) == 5) && (address & 0x7E) < RAM.SIZE_VSRAM) Test(VSRAM, address & 0x7E, 2, write, value & 0x07FFu);
                break;
        }
    }

    // ... or bytes [offset, offset+bytes) of a backing.
    internal static void Test(int backing, uint offset, int bytes, bool write, uint value = 0)
    {
        byte* bits = write ? writeBits[backing] : readBits[backing];
        if (bits == null) return;
        for (uint at = offset; at < offset + (uint)bytes && at < sizes[backing]; at++)
            if ((bits[at >> 3] & (1 << (int)(at & 7))) != 0)
            {
                int first = (int)(at - offset);
                Hit(backing, at, bytes - first, write, write ? InMemory(value, bytes, first) : 0);
                return;
            }
    }

    // A CPU's access waits for the end of its instruction; a device's is settled here, and stops
    // the console at the end of the slice.
    private static void Hit(int backing, uint offset, int bytes, bool write, ulong value)
    {
        if (hitPending) return;
        if (!write)
        {
            byte* memory = backing == ROM ? machine!.hw.cartridge.ROMPointer : Program.DebugRegion(backing + 1, out _);
            for (int i = 0; i < bytes && offset + (uint)i < sizes[backing]; i++) value |= (ulong)memory[offset + (uint)i] << (i * 8);
        }
        Access access = Record(backing, offset, bytes, write, value);
        if (Cpu >= 0)
        {
            made.Add(access);
            if (Cpu == 0) Hold68000 = true;
            else HoldZ80 = true;
            return;
        }
        shown = access;
        // Unless every watch's CDP options (condition, log, hits) let the console run on.
        hitPending = true;
        hitPending = GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() != true;
        if (hitPending) Pending = true;
    }

    private static Access Record(int backing, uint offset, int bytes, bool write, ulong value)
    {
        uint pc = Cpu < 0 ? 0 : Trace.At[Cpu];
        foreach (Watch w in applied)
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (r.Backing == backing && offset >= r.Offset && offset < r.Offset + r.Length)
                    return new(w, r.Address + (offset - r.Offset), bytes, write, value, Cpu, pc);
        }
        return new(default, offset, bytes, write, value, Cpu, pc);
    }

    // Between two instructions of a CPU (-1: at the end of a slice or a step, for all): whether an
    // access it made stops the console (the hit shown then) or every watch's CDP options
    // (condition, log, hits) let it run on.
    internal static bool Stops(int cpu)
    {
        int kept = 0;
        for (int i = 0; i < made.Count; i++)
        {
            Access access = made[i];
            if (cpu >= 0 && access.Cpu != cpu) { made[kept++] = access; continue; }
            if (hitPending) continue;
            shown = access;
            hitPending = judging = true;
            hitPending = GameConsole.ActiveConsole?.Grpc?.WatchPasses() != true;
            judging = false;
            if (hitPending) Pending = true;
        }
        made.RemoveRange(kept, made.Count - kept);
        bool stop = hitPending && (cpu < 0 || shown.Cpu == cpu);
        if (cpu != 1) Hold68000 = false;
        // Stopped in a catch-up, the Z80 is held until the slice's own run takes the stop.
        if (cpu != 0) HoldZ80 = stop && cpu == 1 && Z80CatchUp;
        return stop;
    }

    // In a slice: something of it to ask CDP about, or to stop on.
    internal static bool Touched => hitPending || made.Count != 0;

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = shown.Watch; address = shown.Address; bytes = shown.Bytes; write = shown.Write; cpu = shown.Cpu;
        return hitPending;
    }
    internal static bool Value(System.Span<byte> bytes)
    {
        if (bytes.Length > shown.Bytes) return false;
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(shown.Value >> (i * 8));
        return true;
    }
    // While CDP is asked about an access: the CPU is at the instruction that made it.
    internal static bool Asking(int cpu, out uint pc)
    {
        pc = shown.Pc;
        return judging && cpu == shown.Cpu;
    }
}
