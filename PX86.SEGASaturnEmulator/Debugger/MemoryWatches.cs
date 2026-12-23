using System.Runtime.InteropServices;
using PX86.SEGASaturnEmulator.Memory;
using SH2Processor = PX86.SEGASaturnEmulator.SH2.SH2;

namespace PX86.SEGASaturnEmulator.Debugger;

// Memory watches (read / write / access), system-wide: the BIOS, low and high work RAM, sound
// RAM, VDP1 VRAM, VDP2 VRAM and color RAM, every alias of a watched byte (the cache and
// cache-through areas and the bus mirrors are the same bytes). A memory page a watch covers is
// RAM_TYPE_DBGWATCH in both SH-2s' page tables (the type it stands for kept in TLB.watchType),
// so only its accesses reach the test here; sound RAM (the 68000's bus, SCSP DMA) and the VDP
// memories test a flag. An SH-2 stops before the access (its handlers change registers only
// after their accesses); resuming or stepping runs that instruction once with its watches
// passed (StepPastStop). The sound 68000 changes address registers first: it holds right after
// the instruction. Exception entry, DMA (SCU, SCU DSP, SH-2 DMAC, SCSP) record the hit and the
// console stops at the end of the slice.
public static unsafe class MemoryWatches
{
    internal const int BIOS = 0, Low = 1, High = 2, Sound = 3, VDP1 = 4, VDP2 = 5, CRAM = 6;
    private const int Backings = 7;
    private static readonly uint[] sizes = [RAM.SIZE_BIOS, RAM.SIZE_LOW_RAM, RAM.SIZE_HIGH_RAM, RAM.SIZE_SCSP_RAM,
        RAM.SIZE_VDP1_VRAM, RAM.SIZE_VDP2_VRAM, RAM.SIZE_VDP2_CRAM];

    // A watch as the debugger set it (Space/Address in its own space) and the memory ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(int Backing, uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    // Something for the start of the next slice: the list changed, or a hit is shown.
    internal static volatile bool Pending;

    // The accessor of what runs now: 0 master SH-2, 1 slave SH-2, 2 sound 68000, -1 a device.
    internal static int Cpu;
    // An SH-2's exception entry (not re-run): its hits stop at the end of the slice.
    internal static bool Entry;
    // The sound 68000's hit: it stops right after the instruction (its interpreter takes it).
    internal static bool HoldSound;
    internal static bool Active, SoundActive, VideoActive;
    // The watches count in the sound CPU's BreakpointCount.
    internal static bool Counted;

    private static readonly byte*[] readBits = new byte*[Backings], writeBits = new byte*[Backings];
    // One byte per 64 KiB of each backing (the SH-2 page size): any watch there.
    private static readonly byte*[] watchedPages = new byte*[Backings];

    // The SH-2 stopped before an access (-1 none) and the one running it once past its watches.
    private static int stoppedCpu = -1, passCpu = -1;
    private static bool hitPending, deviceStop;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static int hitBytes, hitCpu;
    private static bool hitWrite;
    private static uint hitValue;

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

    // A launch or a loaded state: the tables are applied again before the next slice; no stop
    // is pending.
    internal static void Rebind(Program backend)
    {
        hitPending = deviceStop = HoldSound = Entry = false;
        stoppedCpu = passCpu = -1;
        if (readBits[0] == null)
            for (int b = 0; b < Backings; b++)
            {
                readBits[b] = (byte*)NativeMemory.AllocZeroed(sizes[b] / 8 + 8);
                writeBits[b] = (byte*)NativeMemory.AllocZeroed(sizes[b] / 8 + 8);
                watchedPages[b] = (byte*)NativeMemory.AllocZeroed((sizes[b] >> 16) + 1);
            }
        dirty = Pending = true;
    }

    // Emulation thread, at the start of a slice: the list applied, the shown hit dropped.
    internal static void BeginSlice(Program backend)
    {
        Pending = false;
        hitPending = false;
        if (dirty) Apply(backend);
        Debugger.SelectTrace(backend);
    }

    private static void Apply(Program backend)
    {
        if (readBits[0] == null || backend.sh2Master == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        for (int b = 0; b < Backings; b++)
        {
            new Span<byte>(readBits[b], (int)(sizes[b] / 8 + 1)).Clear();
            new Span<byte>(writeBits[b], (int)(sizes[b] / 8 + 1)).Clear();
            new Span<byte>(watchedPages[b], (int)((sizes[b] >> 16) + 1)).Clear();
        }
        bool any = false, sound = false, video = false;
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                if (r.Offset + r.Length > sizes[r.Backing]) continue;
                for (uint at = r.Offset; at < r.Offset + r.Length; at++)
                {
                    if (w.Read) readBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                    if (w.Write) writeBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                }
                for (uint page = r.Offset >> 16; page <= (r.Offset + r.Length - 1) >> 16; page++)
                    watchedPages[r.Backing][page] = 1;
                any = true;
                sound |= r.Backing == Sound;
                video |= r.Backing >= VDP1;
            }
        foreach (TLB tlb in new[] { backend.sh2Master.tlb, backend.sh2Slave.tlb })
            for (int page = 0; page < tlb.table.Length; page++)
            {
                ref TLB.MapEntry e = ref tlb.table[page];
                if (e.ramType == TLB.RAM_TYPE_DBGWATCH) e.ramType = tlb.watchType[page];
                if (e.ramType is not (TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_ROM)) continue;
                int backing = e.region - 1;
                if ((uint)backing > Sound) continue;
                uint offset = ((uint)page << 16) - e.vBase;
                if (offset >= sizes[backing] || watchedPages[backing][offset >> 16] == 0) continue;
                tlb.watchType[page] = e.ramType;
                e.ramType = TLB.RAM_TYPE_DBGWATCH;
            }
        Active = any;
        SoundActive = sound;
        VideoActive = video;
        // While any watch is set the sound CPU looks at its hold before each instruction.
        if (Active != Counted)
        {
            backend.m68000.BreakpointCount += Active ? 1 : -1;
            Counted = Active;
        }
        deviceStop = HoldSound = false;
    }

    // An SH-2 page table's test of an access to a watched page: bytes [address, address+bytes).
    // BreakPointOperation stops the SH-2 before the access. value: what a write is about to store.
    internal static int Check(TLB tlb, uint address, int bytes, bool write, uint value = 0)
    {
        if (!Active) return 0;
        for (int i = 0; i < bytes; i++)
        {
            uint at = address + (uint)i;
            ref TLB.MapEntry e = ref tlb.table[at >> 16];
            if (e.ramType != TLB.RAM_TYPE_DBGWATCH) continue;
            int backing = e.region - 1;
            uint offset = at - e.vBase;
            if ((uint)backing > Sound || offset >= sizes[backing]) continue;
            byte* bits = write ? writeBits[backing] : readBits[backing];
            if ((bits[offset >> 3] & (1 << (int)(offset & 7))) == 0) continue;
            return Hit(backing, offset - (uint)i, bytes, write, value);
        }
        return 0;
    }

    // Bytes [offset, offset+bytes) of a backing (sound RAM, a VDP memory).
    internal static int Test(int backing, uint offset, int bytes, bool write, uint value = 0)
    {
        byte* bits = write ? writeBits[backing] : readBits[backing];
        if (bits == null) return 0;
        for (uint at = offset; at < offset + (uint)bytes && at < sizes[backing]; at++)
            if ((bits[at >> 3] & (1 << (int)(at & 7))) != 0)
                return Hit(backing, offset, bytes, write, value);
        return 0;
    }

    private static int Hit(int backing, uint offset, int bytes, bool write, uint value)
    {
        int cpu = Cpu;
        if (cpu is 0 or 1 && !Entry)
        {
            if (passCpu == cpu) return 0;
            Record(backing, offset, bytes, write, cpu, value);
            Pending = true;
            stoppedCpu = cpu;
            return SH2Processor.BreakPointOperation;
        }
        if (!hitPending)
        {
            Record(backing, offset, bytes, write, cpu, value);
            // Unless every watch's CDP options (condition, log, hits) let the console run on.
            if (cpu < 0 && GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) { hitPending = false; return 0; }
        }
        Pending = true;
        if (cpu == 2) HoldSound = true;
        else deviceStop = true;
        return 0;
    }

    private static void Record(int backing, uint offset, int bytes, bool write, int cpu, uint value)
    {
        if (!write)
        {
            byte* memory = Program.DebugRegion(backing, out int size);
            for (int i = 0; i < bytes; i++) value = value << 8 | memory[(offset + (uint)i) % (uint)size];
        }
        hitValue = value;
        hitWatch = default; hitAddress = offset;
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (r.Backing == backing && offset + (uint)bytes > r.Offset && offset < r.Offset + r.Length)
                {
                    hitWatch = w;
                    // Where the access itself began: a wide one may do so before the watch.
                    hitAddress = r.Address + offset - r.Offset;
                    goto found;
                }
        }
    found:
        hitBytes = bytes; hitWrite = write; hitCpu = cpu;
        hitPending = true;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = hitWatch; address = hitAddress; bytes = hitBytes; write = hitWrite; cpu = hitCpu;
        return hitPending;
    }

    // What the access read or wrote, in the consoles' byte order.
    internal static bool HitValue(Span<byte> value)
    {
        if (!hitPending || value.Length != hitBytes) return false;
        for (int i = 0; i < hitBytes; i++) value[i] = (byte)(hitValue >> (hitBytes - 1 - i) * 8);
        return true;
    }

    // The end of a slice: a device's (or an exception entry's, or the sound CPU's not yet taken)
    // hit stops the console here.
    internal static bool TakeStop()
    {
        if (!deviceStop && !HoldSound) return false;
        deviceStop = HoldSound = false;
        return hitPending;
    }

    internal static bool StoppedOn(int cpu) => stoppedCpu == cpu;

    // The SH-2 instruction a watch stopped before, once, past its watches (resume and the
    // debugger's step): its clocks; 0 when that CPU did not stop on a watch.
    internal static long StepPastStop(SH2Processor sh2, int cpu)
    {
        if (stoppedCpu != cpu) return 0;
        stoppedCpu = -1;
        passCpu = cpu;
        sh2.BreakpointResume = sh2.BreakpointAt(sh2.Position);
        long ran = sh2.RunX(1);
        sh2.BreakpointResume = null;
        passCpu = -1;
        return ran > 0 ? ran : 0;
    }

    // A debugger step starts (the hit shown is the one it makes, if any) and ends (the sound
    // CPU's hit is shown, not held for later).
    internal static void BeginStep() => hitPending = false;
    internal static void EndStep() => HoldSound = deviceStop = false;
}
