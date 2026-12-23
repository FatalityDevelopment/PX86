using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Debugger;

// Memory watches (read / write / access), system-wide over main RAM by guest byte offset. A
// watched page carries TLB.FLAG_SLOW in the Gekko's data views (TLB.RefreshWatchPage, and
// Translate for every translated alias), so no compiled or interpreted access reaches it
// directly: each one goes through TLB.Translate, whose watch test (Cpu) stops the Gekko before
// the access with the earlier instructions retired. Devices (DMA, the CP FIFO, EFB copies, VI,
// GX texture/vertex fetches) test their transfers (Device): the first watched byte of a slice is
// the hit and the console stops at the slice's end. DSP-internal memory is not watched. Resuming
// (or stepping) runs the stopped instruction once in the interpreter with its watches passed.
public static unsafe class MemoryWatches
{
    internal const int PageCount = (int)(RAM.SIZE_MAIN_RAM >> 12);
    internal const byte ReadPage = 1, WritePage = 2;

    // A watch as the debugger set it (Space/Address in its own space) and the main RAM ranges
    // it covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    // A new machine timeline: every watched page's views are set again, changed or not.
    private static bool refreshAll;
    // Any watch applied: the TLB and the devices test their accesses.
    internal static volatile bool Active;

    // Per main RAM page: ReadPage / WritePage watched (the JIT's code-page store path reads it).
    internal static readonly byte* Pages = (byte*)NativeMemory.AllocZeroed(PageCount);
    // One bit per guest byte, read then write (allocated when the first watch is applied).
    private static byte* readBits, writeBits;

    private static bool hitPending, stopped, pass;
    private static volatile bool deviceStop;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static int hitBytes, hitCpu;
    private static bool hitWrite, hitWhole;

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

    // A boot, restart or loaded state: no stop of the old timeline is pending; the page flags
    // are applied again before the next slice.
    internal static void Rebind()
    {
        hitPending = stopped = pass = deviceStop = false;
        refreshAll = dirty = true;
    }

    // Emulation thread, between slices: bitmaps and page flags follow the list.
    internal static void Apply(Processor cpu)
    {
        if (!dirty || cpu.tlb == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        if (list.Length != 0 && readBits == null)
        {
            readBits = (byte*)NativeMemory.AllocZeroed(RAM.SIZE_MAIN_RAM / 8);
            writeBits = (byte*)NativeMemory.AllocZeroed(RAM.SIZE_MAIN_RAM / 8);
        }
        byte[] previous = new ReadOnlySpan<byte>(Pages, PageCount).ToArray();
        new Span<byte>(Pages, PageCount).Clear();
        if (readBits != null)
        {
            new Span<byte>(readBits, (int)(RAM.SIZE_MAIN_RAM / 8)).Clear();
            new Span<byte>(writeBits, (int)(RAM.SIZE_MAIN_RAM / 8)).Clear();
        }
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                if (w.Read) SetBits(readBits, r.Offset, r.Offset + r.Length, ReadPage);
                if (w.Write) SetBits(writeBits, r.Offset, r.Offset + r.Length, WritePage);
            }
        Active = list.Length != 0;
        for (uint page = 0; page < PageCount; page++)
            if (Pages[page] != previous[page] || (refreshAll && Pages[page] != 0)) cpu.tlb.RefreshWatchPage(page);
        refreshAll = false;
        // Translated entries refill through Translate, which marks watched pages; the native
        // FIFO burst budget is recounted against the new page flags.
        cpu.tlb.InvalidateDataTranslations();
        HWController.CP.DisableFastBursts();
        deviceStop = false;
    }
    private static void SetBits(byte* bitmap, uint start, uint end, byte page)
    {
        for (uint at = start; at < end; at++)
        {
            bitmap[at >> 3] |= (byte)(1 << (int)(at & 7));
            Pages[at >> 12] |= page;
        }
    }

    // TLB.Translate's test of a Gekko access in main RAM: guest offset 'offset'; watch > 0 the
    // bytes from it, < 0 the -watch bytes ending at it, each clamped to its page. 0 goes on;
    // BreakPointOperation stops the Gekko before the instruction.
    internal static int Cpu(uint offset, int watch, bool write)
    {
        if (pass || offset >= RAM.SIZE_MAIN_RAM || (Pages[offset >> 12] & (write ? WritePage : ReadPage)) == 0) return 0;
        uint start = offset, end;
        if (watch > 0) end = Math.Min(offset + (uint)watch, (offset | 0xFFF) + 1);
        else
        {
            end = offset + 1;
            start = Math.Max(end - (uint)(-watch), offset & ~0xFFFu);
        }
        byte* bits = write ? writeBits : readBits;
        for (uint at = start; at < end; at++)
        {
            if ((bits[at >> 3] & (1 << (int)(at & 7))) == 0) continue;
            // A removed watch's bits stay until Apply: they stop nothing.
            if (!Record(at, start, (int)(end - start), write, 0)) continue;
            stopped = true;
            return Processor.BreakPointOperation;
        }
        return 0;
    }

    // A device's transfer of [address, address+length) of main RAM (physical; callers test
    // Active first). The first watched byte of the slice is the hit; the console stops at the
    // slice's end (the transfer itself completes).
    internal static void Device(uint address, uint length, bool write)
    {
        if (hitPending || length == 0 || readBits == null) return;
        address &= 0x03FFFFFF;
        if (address >= RAM.SIZE_MAIN_RAM) return;
        uint end = (uint)Math.Min((ulong)address + length, RAM.SIZE_MAIN_RAM);
        byte page = write ? WritePage : ReadPage;
        byte* bits = write ? writeBits : readBits;
        for (uint at = address; at < end;)
        {
            uint next = Math.Min((at | 0xFFF) + 1, end);
            if ((Pages[at >> 12] & page) != 0)
                for (uint b = at; b < next; b++)
                {
                    if ((bits[b >> 3] & (1 << (int)(b & 7))) == 0) continue;
                    if (!Record(b, b, (int)(end - b), write, -1)) continue;
                    // Unless every watch's CDP options (condition, log, hits) let the console run on.
                    if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true || Removed) hitPending = false;
                    else deviceStop = true;
                    return;
                }
            at = next;
        }
    }

    // offset: the watched byte found; the hit is the whole access, from start.
    private static bool Record(uint offset, uint start, int bytes, bool write, int cpu)
    {
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (offset >= r.Offset && offset < r.Offset + r.Length)
                {
                    hitWatch = w;
                    hitAddress = r.Address + start - r.Offset;
                    hitBytes = bytes; hitWrite = write; hitCpu = cpu;
                    hitWhole = cpu < 0;
                    hitPending = true;
                    return true;
                }
        }
        return false;
    }

    // The watch hit went (its trace ended) before the stop was answered.
    internal static bool Removed
    {
        get
        {
            if (!hitPending) return false;
            lock (watchLock) return !watches.Exists(w => w.Id == hitWatch.Id);
        }
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = hitWatch; address = hitAddress; bytes = hitBytes; write = hitWrite; cpu = hitCpu;
        return hitPending;
    }
    // An instruction of several accesses (lmw, psq_st, strings) stops at its first: the hit becomes
    // all of them, count bytes from target, once its registers are known. Within the hit's page.
    internal static bool Whole => hitWhole;
    internal static void MakeWhole(uint target, int count)
    {
        hitWhole = true;
        uint page = (uint)hitAddress & 0xFFF, before = page - target & 0xFFF;
        if (before >= (uint)count) return;
        before = Math.Min(before, page);
        int bytes = (int)Math.Min((uint)count - (page - target & 0xFFF) + before, 0x1000 - page + before);
        if (bytes <= hitBytes) return;
        (hitAddress, hitBytes) = (hitAddress - before, bytes);
    }
    internal static void ClearHit() => hitPending = false;
    internal static bool Stopped => stopped;

    // A device's hit is pending: the console stops at the end of this slice (consumed).
    internal static bool TakeDeviceStop()
    {
        if (!deviceStop) return false;
        deviceStop = false;
        return hitPending && hitCpu < 0;
    }

    // The stopped instruction, once, in the interpreter, past its watches (resume and debugger
    // step); a code breakpoint on it does not stop it again. The interpreter's result.
    internal static long StepPastStop(Processor cpu)
    {
        stopped = hitPending = false;
        pass = true;
        int index = cpu.BreakpointIndex(cpu.runState->BaseAddress + (cpu.runState->GlobalIndex << 2));
        cpu.BreakpointResume = index >= 0 ? cpu.Breakpoints + index : null;
        cpu.runState->MappingValid = false;
        long ran = cpu.RunX(1);
        cpu.BreakpointResume = null;
        pass = false;
        return ran;
    }
}
