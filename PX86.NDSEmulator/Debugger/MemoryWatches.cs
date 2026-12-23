using System.Runtime.InteropServices;
using PX86.NDSEmulator.Memory;
using ARM9Processor = PX86.NDSEmulator.ARM9.ARM9;

namespace PX86.NDSEmulator.Debugger;

// Memory watches (read / write / access), system-wide by backing memory: every alias of a watched
// byte. All watchable memories (main RAM, shared WRAM, ARM7 WRAM, the BIOSes, VRAM, palette, OAM,
// ITCM, DTCM) lie in one block from main RAM up to the ARM9 I/O page, so one bit per byte of that
// block marks them, read then write. A page that maps watched bytes is RAM_TYPE_DBGWATCH in the
// CPUs' data maps and the DMA maps (TLB.MarkWatches; instruction fetches never test), so its
// accesses reach the TLB's watch path while every other access keeps its plain path: the CPU
// stops before the access with the earlier instructions retired; a device (DMA, the sound
// channels, display capture) records the slice's first hit and the console stops at the end of
// the slice. Resuming (or stepping) runs the stopped instruction once with its watches passed.
public static unsafe class MemoryWatches
{
    internal const int Span = MemoryLayout.ARM9_HW_REGS;

    // A watch as the debugger set it (Space/Address in its own space) and the block ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    // Any watch applied.
    internal static volatile bool Active;

    // One bit per byte of the block, read then write; per 4 KiB of it, bit 0 read / bit 1 write.
    private static byte* readBits, writeBits, pageBits;

    // The CPU a watch stopped (its instruction not yet run past), or -1; the CPU running the
    // stopped instruction past its watches, or -1.
    internal static int StoppedCpu = -1;
    private static int passCpu = -1;
    // An instruction of several accesses (LDM, STM, SWP) reports each: how many of its watched
    // ones the CDP options let by so far, and how many it has made this time. A resumed one
    // reports no more.
    private static bool passAll;
    private static int reported, made;
    private static bool hitPending;
    private static bool deviceStop;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static int hitBytes, hitCpu;
    private static bool hitWrite;
    // What the access read or wrote; null: a device that does not say.
    private static uint? hitValue;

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

    // A boot, restart or loaded state: the maps are marked again; no stop is pending.
    internal static void Rebind(Program backend)
    {
        if (readBits == null)
        {
            readBits = (byte*)NativeMemory.AllocZeroed(Span / 8 + 8);
            writeBits = (byte*)NativeMemory.AllocZeroed(Span / 8 + 8);
            pageBits = (byte*)NativeMemory.AllocZeroed((Span >> 12) + 2);
        }
        hitPending = deviceStop = false;
        StoppedCpu = passCpu = -1;
        lock (watchLock) if (watches.Count != 0 || Active) dirty = true;
    }

    // Emulation thread, between slices: bitmaps and page types follow the list.
    internal static void Apply(Program backend)
    {
        if (!dirty || readBits == null || backend.arm9 == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        new System.Span<byte>(readBits, Span / 8).Clear();
        new System.Span<byte>(writeBits, Span / 8).Clear();
        new System.Span<byte>(pageBits, (Span >> 12) + 1).Clear();
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                uint end = Math.Min(r.Offset + r.Length, (uint)Span);
                if (r.Offset >= end) continue;
                if (w.Read) SetBits(readBits, r.Offset, end);
                if (w.Write) SetBits(writeBits, r.Offset, end);
                for (uint page = r.Offset >> 12; page <= (end - 1) >> 12; page++)
                    pageBits[page] |= (byte)((w.Read ? 1 : 0) | (w.Write ? 2 : 0));
            }
        Active = list.Length != 0;
        foreach (TLB tlb in new[] { backend.arm9.tlb, backend.arm7.tlb })
        {
            tlb.WatchesMarked = Active;
            tlb.MarkWatches(0, tlb.table.Length, Active);
        }
        hitPending = deviceStop = false;
    }
    private static void SetBits(byte* bitmap, uint start, uint end)
    {
        for (; start < end && (start & 7) != 0; start++) bitmap[start >> 3] |= (byte)(1 << (int)(start & 7));
        uint whole = (end - start) >> 3;
        new System.Span<byte>(bitmap + (start >> 3), (int)whole).Fill(0xFF);
        for (start += whole << 3; start < end; start++) bitmap[start >> 3] |= (byte)(1 << (int)(start & 7));
    }

    // Bit 0 read / bit 1 write: some byte of [offset, offset+length) of the block is watched.
    internal static int PageBits(long offset, int length)
    {
        if ((ulong)offset >= Span || pageBits == null) return 0;
        long last = Math.Min(offset + length, Span) - 1;
        int bits = 0;
        for (long page = offset >> 12; page <= last >> 12; page++) bits |= pageBits[page];
        return bits;
    }

    // The block offset of the first watched byte of [host, host+bytes), or -1.
    internal static long Test(byte* host, int bytes, bool write)
    {
        long offset = host - RAM.MainRAM;
        if ((ulong)offset >= Span || readBits == null) return -1;
        byte* bits = write ? writeBits : readBits;
        for (long at = offset; at < offset + bytes && at < Span; at++)
            if ((bits[at >> 3] & (1 << (int)(at & 7))) != 0) return at;
        return -1;
    }

    // An access from block offset start, 'offset' its first watched byte, by a CPU (0 ARM9,
    // 1 ARM7) or -1 for a device.
    // A CPU stops before it (BreakPointOperation) unless it is running that instruction past its
    // watches; a device's first hit of the slice is kept and the console stops at the slice's end.
    internal static int Stop(long offset, long start, int bytes, bool write, int accessor, uint? value)
    {
        if (accessor >= 0)
        {
            if (accessor != passCpu) reported = 0;
            else if (passAll || made++ < reported) return 0;
            if (!Record(offset, start, bytes, write, accessor, value)) return 0;
            StoppedCpu = accessor;
            return ARM9Processor.BreakPointOperation;
        }
        if (!hitPending)
        {
            if (!Record(offset, start, bytes, write, -1, value)) return 0;
            // Unless every watch's CDP options (condition, log, hits) let the console run on.
            if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) { hitPending = false; return 0; }
        }
        deviceStop = true;
        return 0;
    }

    // A device's transfer of host bytes [host, host+length) (devices test Active first).
    internal static void DeviceAccess(byte* host, int length, bool write)
    {
        if (hitPending || length <= 0) return;
        long offset = host - RAM.MainRAM;
        if ((PageBits(offset, length) & (write ? 2 : 1)) == 0) return;
        long at = Test(host, length, write);
        if (at >= 0) Stop(at, at, length - (int)(at - offset), write, -1, null);
    }

    // What is reported is where the access begins, not its first watched byte. False: its watch
    // was removed since the bitmaps were made.
    private static bool Record(long offset, long start, int bytes, bool write, int cpu, uint? value)
    {
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (offset >= r.Offset && offset < r.Offset + r.Length)
                {
                    hitWatch = w;
                    hitAddress = r.Address + (ulong)(start - r.Offset);
                    goto found;
                }
        }
        return false;
    found:
        hitBytes = bytes; hitWrite = write; hitCpu = cpu; hitValue = value;
        return hitPending = true;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = hitWatch; address = hitAddress; bytes = hitBytes; write = hitWrite; cpu = hitCpu;
        return hitPending;
    }
    // The bytes of the pending hit's access, guest order.
    internal static bool HitValue(System.Span<byte> value)
    {
        if (!hitPending || hitValue is not uint held || value.Length != hitBytes) return false;
        for (int i = 0; i < value.Length; i++) value[i] = (byte)(held >> (i * 8));
        return true;
    }
    internal static void ClearHit() => hitPending = false;

    // A device's hit is pending: the console stops at the end of this slice (consumed).
    internal static bool TakeDeviceStop()
    {
        if (!deviceStop) return false;
        deviceStop = false;
        return hitPending && hitCpu < 0;
    }

    // The stopped instruction, once, past its watches and any breakpoint on it (resume and
    // debugger step); with one, past the access it stopped before, up to its next watched one.
    internal static long StepPastStop(Program backend, bool one = false)
    {
        passAll = !one;
        reported++;
        made = 0;
        int cpu = StoppedCpu;
        StoppedCpu = -1;
        hitPending = false;
        passCpu = cpu;
        long ran;
        if (cpu == 0)
        {
            backend.arm9.BreakpointResume = backend.arm9.BreakpointAt(backend.arm9.Position);
            backend.arm9.RunsAgain();
            ran = backend.arm9.RunX(1);
            backend.arm9.BreakpointResume = null;
        }
        else
        {
            backend.arm7.BreakpointResume = backend.arm7.BreakpointAt(backend.arm7.Position);
            backend.arm7.RunsAgain();
            ran = backend.arm7.RunX(1);
            backend.arm7.BreakpointResume = null;
        }
        passCpu = -1;
        return ran;
    }
}
