using System.Runtime.InteropServices;
using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Debugger;

// Memory watches (read / write / access), system-wide over main RAM, the scratchpad and the BIOS
// ROM (reads): every alias of a watched byte. The CPU's loads and stores (GTE ones too) test
// here while any watch exists (TLB_Read / TLB_Write) and stop BEFORE the access; resuming or
// stepping runs that instruction once with its watches passed (a delay slot keeps its branch:
// the interpreter holds the branch state). DMA transfers record their first watched byte and
// the console stops at the end of the slice.
public static unsafe class MemoryWatches
{
    internal const int Main = 0, Scratchpad = 1, Bios = 2;
    private static readonly uint[] Sizes = [RAM.SIZE_RAM, RAM.SIZE_SCRATCHPAD, RAM.SIZE_ROM0];
    private static readonly long[] Bases = [(long)RAM.MainRAM, (long)RAM.SCRATCHPAD, (long)RAM.ROM0];

    // A watch as the debugger set it (Space/Address in its own space) and the backing ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(int Backing, uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    // Any watch applied: the accesses test.
    internal static bool Active;

    // One bit per byte of each backing, read then write.
    private static readonly byte*[] readBits = new byte*[3], writeBits = new byte*[3];

    private static bool hitPending, stopped, pass, deviceStop;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static int hitBytes, hitCpu;
    private static bool hitWrite;
    private static ulong hitValue;

    static MemoryWatches()
    {
        for (int b = 0; b < 3; b++)
        {
            readBits[b] = (byte*)NativeMemory.AllocZeroed(Sizes[b] / 8 + 8);
            writeBits[b] = (byte*)NativeMemory.AllocZeroed(Sizes[b] / 8 + 8);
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

    // A boot, restart or loaded state: no stop of the old timeline is pending.
    internal static void Rebind()
    {
        hitPending = stopped = pass = deviceStop = false;
        dirty = true;
    }

    // Emulation thread, between slices: the bitmaps follow the list.
    internal static void Apply()
    {
        if (!dirty) return;
        dirty = false;
        Watch[] list = Snapshot();
        for (int b = 0; b < 3; b++)
        {
            new Span<byte>(readBits[b], (int)(Sizes[b] / 8)).Clear();
            new Span<byte>(writeBits[b], (int)(Sizes[b] / 8)).Clear();
        }
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
                for (uint at = r.Offset; at < r.Offset + r.Length; at++)
                {
                    if (w.Read) readBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                    if (w.Write) writeBits[r.Backing][at >> 3] |= (byte)(1 << (int)(at & 7));
                }
        Active = list.Length != 0;
        deviceStop = false;
    }

    // The CPU's access of host bytes [host, host+bytes): 0 goes on, BreakPointOperation stops
    // before it. value: what a write leaves there.
    internal static int Check(byte* host, int bytes, bool write, uint value = 0)
    {
        if (pass) return 0;
        for (int b = 0; b < 3; b++)
        {
            long offset = (long)host - Bases[b];
            if ((ulong)offset >= Sizes[b]) continue;
            if (Hits(b, (uint)offset, bytes, write, out uint at))
            {
                if (!Record(b, at, (uint)offset, bytes, write, 0, write ? value : Peek(host, bytes))) return 0;
                stopped = true;
                return Processor.BreakPointOperation;
            }
            return 0;
        }
        return 0;
    }

    // A DMA transfer of main RAM bytes [offset, offset+bytes): the first watched byte is the hit;
    // the console stops at the end of the slice (the transfer completes).
    internal static void DeviceAccess(uint offset, int bytes, bool write, uint value = 0)
    {
        if (hitPending || !Hits(Main, offset, bytes, write, out uint at)) return;
        if (!Record(Main, at, offset, bytes, write, -1, write ? value : Peek((byte*)RAM.MainRAM + offset, bytes))) return;
        // Unless every watch's CDP options (condition, log, hits) let the console run on.
        if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) hitPending = false;
        else deviceStop = true;
    }

    private static bool Hits(int backing, uint offset, int bytes, bool write, out uint at)
    {
        byte* bits = write ? writeBits[backing] : readBits[backing];
        for (at = offset; at < offset + (uint)bytes && at < Sizes[backing]; at++)
            if ((bits[at >> 3] & (1 << (int)(at & 7))) != 0) return true;
        return false;
    }
    private static uint Peek(byte* host, int bytes) => bytes == 1 ? *host : bytes == 2 ? *(ushort*)host : *(uint*)host;
    // offset: the first watched byte; start: where the access begins, which is what is reported.
    // False: its watch was removed since the bitmaps were made.
    private static bool Record(int backing, uint offset, uint start, int bytes, bool write, int cpu, uint value)
    {
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (r.Backing == backing && offset >= r.Offset && offset < r.Offset + r.Length)
                { hitWatch = w; hitAddress = r.Address + start - r.Offset; goto found; }
        }
        return false;
    found:
        hitValue = value;
        hitBytes = bytes; hitWrite = write; hitCpu = cpu;
        return hitPending = true;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = hitWatch; address = hitAddress; bytes = hitBytes; write = hitWrite; cpu = hitCpu;
        return hitPending;
    }
    internal static bool HitValue(System.Span<byte> value)
    {
        if (!hitPending || value.Length != hitBytes) return false;
        for (int i = 0; i < value.Length; i++) value[i] = (byte)(hitValue >> (i * 8));
        return true;
    }
    internal static void ClearHit() => hitPending = false;
    internal static bool Stopped => stopped;

    // A DMA hit is pending: the console stops at the end of this slice (consumed).
    internal static bool TakeDeviceStop()
    {
        if (!deviceStop) return false;
        deviceStop = false;
        return hitPending && hitCpu < 0;
    }

    // The stopped instruction, once, past its watches (resume and debugger step).
    internal static long StepPastStop(Processor cpu)
    {
        stopped = false;
        pass = true;
        cpu.BreakpointResume = cpu.Breakpoints + cpu.runState->GlobalIndex;
        cpu.RunsAgain();
        long ran = cpu.RunX(1);
        cpu.BreakpointResume = null;
        pass = false;
        return ran;
    }
}
