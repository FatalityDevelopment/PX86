using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;
using SH4P = PX86.SEGADreamcastEmulator.SH4.SH4;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;

namespace PX86.SEGADreamcastEmulator.Debugger;

// Memory watches (read / write / access), system-wide over main RAM and wave memory: every
// alias of a watched byte. A page a watch covers is RAM_TYPE_DBGWATCH in the SH4's and the
// ARM7's page tables and leaves the SH4 JIT's fast tables (SH4.JITx86.RefreshWatchTables), so
// each access to it reaches the TLB, which tests its bytes here first: the SH4 stops before the
// access; a bus master (DMA, Maple, store queues) and the sound CPU record the hit and the
// console stops at the end of the slice. Resuming (or stepping) runs the stopped instruction
// once with its watches passed (StepPastStop).
public static unsafe class MemoryWatches
{
    internal const int Main = 0, Wave = 1;
    private static readonly uint[] Sizes = [RAM.SIZE_MAIN_RAM, RAM.SIZE_AICA_RAM];
    private static readonly byte*[] watchedPages = [SharedJIT.MainWatched, SharedJIT.WaveWatched];

    // A watch as the debugger set it (Space/Address in its own space) and the RAM ranges it covers
    // (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(int Backing, uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    // Any watch applied (the TLB's bus transfers then copy no more than a page at a time).
    internal static volatile bool Active;
    // A watch covers wave memory: the sound CPU runs in its interpreter, whose accesses all
    // reach the TLB (its JIT reads wave memory directly). Its hits hold the machine right
    // after the opcode (ArmHit, consumed by the interpreter).
    internal static bool WaveActive;
    internal static bool ArmHit;

    // One bit per byte of each backing, read then write (allocated at the first machine).
    private static byte*[]? readBits, writeBits;
    private static long[] bases = new long[2];

    private static bool hitPending, stopped, pass;
    private static volatile bool deviceStop;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static int hitBytes, hitCpu;
    private static bool hitWrite;
    // What the access read or wrote, as the bytes lie in memory.
    private static uint hitValue;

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

    // A boot, restart or loaded state: the tables are applied again; no stop is pending.
    internal static void Rebind(Program backend)
    {
        hitPending = stopped = pass = deviceStop = ArmHit = false;
        if (readBits == null)
        {
            readBits = new byte*[2]; writeBits = new byte*[2];
            for (int b = 0; b < 2; b++)
            {
                readBits[b] = (byte*)NativeMemory.AllocZeroed(Sizes[b] / 8 + 8);
                writeBits[b] = (byte*)NativeMemory.AllocZeroed(Sizes[b] / 8 + 8);
            }
        }
        dirty = true;
    }

    // Emulation thread, between slices: bitmaps, page types and the JIT's tables follow the list.
    internal static void Apply(Program backend)
    {
        if (!dirty || readBits == null || backend.sh4?.tlb == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        TLB.MapEntry[] sh4Table = backend.sh4.tlb.physical;
        bases[Main] = (long)sh4Table[0x0C000].mem8;
        bases[Wave] = (long)sh4Table[0x00800].mem8;
        for (int b = 0; b < 2; b++)
        {
            new Span<byte>(readBits[b], (int)(Sizes[b] / 8)).Clear();
            new Span<byte>(writeBits![b], (int)(Sizes[b] / 8)).Clear();
            new Span<byte>(watchedPages[b], (int)(Sizes[b] >> 12)).Clear();
        }
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
                for (uint at = r.Offset; at < r.Offset + r.Length; at++)
                {
                    if (w.Read) { readBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7)); watchedPages[r.Backing][at >> 12] |= 1; }
                    if (w.Write) { writeBits![r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7)); watchedPages[r.Backing][at >> 12] |= 2; }
                }
        Active = list.Length != 0;
        WaveActive = new ReadOnlySpan<byte>(watchedPages[Wave], (int)(Sizes[Wave] >> 12)).IndexOfAnyExcept((byte)0) >= 0;
        // Every alias of a watched page, in both CPUs' layouts.
        foreach (TLB.MapEntry[] table in new[] { sh4Table, backend.arm7.tlb.physical })
            for (int i = 0; i < table.Length; i++)
            {
                ref TLB.MapEntry e = ref table[i];
                if (e.ramType is not (TLB.RAM_TYPE_RAM or TLB.RAM_TYPE_DBGWATCH)) continue;
                long host = (long)e.mem8 + (((long)i << 12) - e.vBase);
                bool watched = false;
                for (int b = 0; b < 2; b++)
                {
                    long offset = host - bases[b];
                    if ((ulong)offset < Sizes[b]) watched = watchedPages[b][offset >> 12] != 0;
                }
                e.ramType = watched ? TLB.RAM_TYPE_DBGWATCH : TLB.RAM_TYPE_RAM;
            }
        SharedJIT.RefreshWatchTables(backend.sh4);
        deviceStop = false;
    }

    // The TLB's test of an access to a watched page: host bytes [host, host+bytes), the CPU
    // (0 SH4, 1 ARM7) or -1 for a bus master. 0 goes on; BreakPointOperation stops the SH4
    // before the access. value: what a write is about to store.
    internal static int Check(byte* host, int bytes, bool write, int accessor, uint value)
    {
        if (!Active || readBits == null) return 0;
        for (int b = 0; b < 2; b++)
        {
            long offset = (long)host - bases[b];
            if ((ulong)offset >= Sizes[b]) continue;
            byte* bits = write ? writeBits![b] : readBits[b];
            for (long at = offset; at < offset + bytes && at < Sizes[b]; at++)
            {
                if ((bits[at >> 3] & (1 << (int)(at & 7))) == 0) continue;
                if (!write) value = bytes == 1 ? *host : bytes == 2 ? *(ushort*)host : *(uint*)host;
                if (accessor == 0)
                {
                    if (pass) return 0;
                    Record(b, (uint)offset, bytes, write, 0, value);
                    stopped = true;
                    return SH4P.BreakPointOperation;
                }
                if (!hitPending)
                {
                    Record(b, (uint)offset, bytes, write, accessor, value);
                    // Unless every watch's CDP options (condition, log, hits) let the console run on.
                    if (accessor < 0 && GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) { hitPending = false; return 0; }
                }
                if (accessor == 1) ArmHit = true;
                else deviceStop = true;
                return 0;
            }
            return 0;
        }
        return 0;
    }
    private static void Record(int backing, uint offset, int bytes, bool write, int cpu, uint value)
    {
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
        hitBytes = bytes; hitWrite = write; hitCpu = cpu; hitValue = value;
        hitPending = true;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = hitWatch; address = hitAddress; bytes = hitBytes; write = hitWrite; cpu = hitCpu;
        return hitPending;
    }
    internal static bool HitValue(Span<byte> value)
    {
        if (!hitPending || value.Length != hitBytes) return false;
        fixed (uint* bytes = &hitValue) new ReadOnlySpan<byte>(bytes, hitBytes).CopyTo(value);
        return true;
    }
    internal static void ClearHit() => hitPending = false;
    internal static bool Stopped => stopped;

    // A device's (or the sound CPU's) hit is pending: the console stops at the end of the slice.
    internal static bool TakeDeviceStop()
    {
        if (!deviceStop) return false;
        deviceStop = false;
        return hitPending && hitCpu != 0;
    }

    // The stopped SH4 instruction, once, past its watches -- a branch with its delay slot (resume
    // and debugger step).
    internal static int StepPastStop(SH4P sh4)
    {
        stopped = false;
        pass = true;
        int result = sh4.Exec1();
        if (result >= 0 && sh4.runState->InDelay != 0) result = sh4.Exec1();
        pass = false;
        return result;
    }
}
