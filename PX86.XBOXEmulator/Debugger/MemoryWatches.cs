using System.Runtime.InteropServices;
using PX86.XBOXEmulator.CPU;
using PX86.XBOXEmulator.Memory;
using Processor = PX86.XBOXEmulator.CPU.CPU;

namespace PX86.XBOXEmulator.Debugger;

// Memory watches (read / write / access), system-wide by physical RAM. A watched page carries
// page flag bit 5 (read) / 6 (write), so the fast translation tables never map it: every CPU
// access to it takes the checked path, whose out-of-line watch test (X64Emitter.EmitWatchTest)
// tests the operand's bytes in the page's slot -- one bit per byte, the read bitmap then the
// write bitmap -- and leaves the chain before the instruction (CPU.MemoryWatch) on a watched
// byte. Pages a watch covers whole share slots 0-2 (all bits set: read, write, both), so a
// watch of any size takes at most its two edge pages' private slots.
// Resuming (or stepping) runs the stopped instruction once with a pass armed for its PC
// (CPU.WatchPassOffset), so all its accesses go through, then the pass is cleared.
public static unsafe class MemoryWatches
{
    internal const int SlotCount = 256, SharedSlots = 3, SlotBytes = 1024, WriteBitmap = 512;

    // A watch as the debugger set it (Space/Address in its own space) and the physical ranges
    // it covers (Linear: the debugger address of each range's first byte).
    internal readonly record struct Range(uint Physical, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;

    // Applied state (emulation thread only): each watched page, its slot.
    private static readonly Dictionary<uint, int> units = new();
    private static readonly Stack<int> freeSlots = new();
    private static byte* pool;

    // The last stop: pending for the debugger; the stopped instruction not yet run past; a
    // device's hit, which stops the console at the end of its slice.
    private static bool hitPending, stopped;
    private static volatile bool deviceStop;
    private static int hitCpu;
    // Any watch applied: devices (DMA, the GPU, the audio engines) test their transfers.
    internal static volatile bool DeviceActive;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static uint hitPhysical;
    internal static uint HitPhysical => hitPhysical;
    internal static bool HitByCpu => hitCpu == 0;
    private static int hitBytes;
    private static bool hitWrite;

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

    // A new machine (or launch): the pool's address in its state, nothing applied yet.
    private static Processor? boundCpu;
    internal static void Rebind(Processor cpu)
    {
        boundCpu = cpu;
        if (pool == null) pool = (byte*)NativeMemory.AlignedAlloc(SlotCount * SlotBytes, 64);
        for (int shared = 0; shared < SharedSlots; shared++)
        {
            byte* slot = pool + shared * SlotBytes;
            new Span<byte>(slot, WriteBitmap).Fill(shared != 1 ? (byte)0xFF : (byte)0);
            new Span<byte>(slot + WriteBitmap, WriteBitmap).Fill(shared != 0 ? (byte)0xFF : (byte)0);
        }
        foreach (uint page in units.Keys) JITx86_x86ia32.SetWatchPage(page, false, false);
        units.Clear();
        freeSlots.Clear();
        for (int i = SlotCount - 1; i >= SharedSlots; i--) freeSlots.Push(i);
        byte* state = (byte*)cpu.runState;
        if (state == null) return;
        new Span<int>(state + Processor.WatchDirectoryOffset, RAM.SIZE_RAM >> 12).Clear();
        *(ulong*)(state + Processor.WatchPoolOffset) = (ulong)pool;
        ResetStop(cpu);
        lock (watchLock) if (watches.Count != 0) dirty = true;
    }

    // A loaded state: no stop of the old timeline is pending.
    internal static void ResetStop(Processor cpu)
    {
        hitPending = stopped = deviceStop = false;
        if (cpu.runState != null) *(ulong*)((byte*)cpu.runState + Processor.WatchPassOffset) = 0;
    }

    // Emulation thread, between slices: page flags, directory and bitmaps follow the list.
    internal static void Apply(Processor cpu)
    {
        if (!dirty || pool == null || cpu.runState == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        byte* state = (byte*)cpu.runState;
        int* directory = (int*)(state + Processor.WatchDirectoryOffset);

        // The pages the list covers, each with the bytes it reads and writes.
        Dictionary<uint, (List<(uint, uint)> Read, List<(uint, uint)> Write)> covered = new();
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
                for (uint page = r.Physical >> 12; page <= (r.Physical + r.Length - 1) >> 12; page++)
                {
                    if (!covered.TryGetValue(page, out var ranges)) covered[page] = ranges = (new(), new());
                    uint pageStart = page << 12;
                    var span = (Math.Max(r.Physical, pageStart) - pageStart, Math.Min(r.Physical + r.Length, pageStart + 4096) - pageStart);
                    if (w.Read) ranges.Read.Add(span);
                    if (w.Write) ranges.Write.Add(span);
                }
        Dictionary<uint, int> wanted = new();                    // shared slot 0-2, or -1
        foreach (var (page, ranges) in covered)
        {
            int read = Coverage(ranges.Read), write = Coverage(ranges.Write);
            wanted[page] = read == 1 || write == 1 ? -1 : read == 2 && write == 2 ? 2 : read == 2 ? 0 : 1;
        }
        foreach (uint page in units.Keys.Where(p => !wanted.TryGetValue(p, out int kind)
            || (kind >= 0) != (units[p] < SharedSlots) || (kind >= 0 && kind != units[p])).ToList())
        {
            if (units[page] >= SharedSlots) freeSlots.Push(units[page]);
            units.Remove(page);
            directory[page] = 0;
            if (!wanted.ContainsKey(page)) JitPage(page, false, false);
        }
        int unplaced = 0;
        foreach (var (page, kind) in wanted)
        {
            if (!units.ContainsKey(page))
            {
                if (kind < 0 && freeSlots.Count == 0) { unplaced++; continue; }
                units[page] = kind >= 0 ? kind : freeSlots.Pop();
                directory[page] = units[page] * SlotBytes;
            }
            JitPage(page, covered[page].Read.Count != 0, covered[page].Write.Count != 0);
        }
        DeviceActive = list.Length != 0;
        if (unplaced != 0)
            Console.WriteLine($"[Debugger] Memory watches: {unplaced} partly watched pages over the {SlotCount - SharedSlots} slots are not watched.");
        foreach (var (page, slotIndex) in units)
        {
            if (slotIndex < SharedSlots) continue;
            byte* slot = pool + slotIndex * SlotBytes;
            new Span<byte>(slot, SlotBytes).Clear();
            var (read, write) = covered[page];
            foreach (var (start, end) in read) SetBits(slot, start, end);
            foreach (var (start, end) in write) SetBits(slot + WriteBitmap, start, end);
        }
        ResetStop(cpu);
    }
    private static void JitPage(uint page, bool read, bool write) => JITx86_x86ia32.SetWatchPage(page, read, write);
    private static void SetBits(byte* bitmap, uint start, uint end)
    {
        for (uint at = start; at < end; at++) bitmap[at >> 3] |= (byte)(1 << (int)(at & 7));
    }
    // 0 none of the page, 2 all of it, 1 part of it.
    private static int Coverage(List<(uint Start, uint End)> ranges)
    {
        if (ranges.Count == 0) return 0;
        ranges.Sort();
        uint total = 0, reach = 0;
        foreach (var (start, end) in ranges)
        {
            uint from = Math.Max(start, reach);
            if (end > from) { total += end - from; reach = end; }
        }
        return total == 4096 ? 2 : total == 0 ? 0 : 1;
    }

    // CPU.MemoryWatch (the bus service): the chain left before an instruction whose access
    // touches a watched byte (BusAddress physical, BusWidth bits, BusValue 1 for a store).
    // The console stops there.
    internal static int Service(Processor cpu)
    {
        Processor.RuntimeState* s = cpu.runState;
        uint physical = s->BusAddress;
        int bytes = Math.Max(1, s->BusWidth / 8);
        bool write = s->BusValue == 1;
        hitWatch = default; hitAddress = hitPhysical = physical;
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (physical + (uint)bytes > r.Physical && physical < r.Physical + r.Length)
                {
                    hitWatch = w;
                    hitAddress = physical >= r.Physical ? r.Address + (physical - r.Physical) : r.Address;
                    goto found;
                }
        }
    found:
        hitBytes = bytes; hitWrite = write; hitCpu = 0;
        hitPending = stopped = true;
        return Processor.BreakPointOperation;
    }

    // A device's transfer of [physical, physical+length) in RAM (devices test DeviceActive
    // first). The first watched byte of the slice is the hit; the console stops at the
    // slice's end (the transfer itself completes).
    internal static void DeviceAccess(uint physical, int length, bool write)
    {
        if (pool == null || hitPending || length <= 0) return;
        ulong end = Math.Min((ulong)physical + (uint)length, RAM.SIZE_RAM);
        byte bit = write ? (byte)0x40 : (byte)0x20;
        Processor? cpu = boundCpu;
        if (cpu == null || cpu.runState == null) return;
        int* directory = (int*)((byte*)cpu.runState + Processor.WatchDirectoryOffset);
        for (ulong at = physical; at < end;)
        {
            uint page = (uint)(at >> 12);
            ulong next = Math.Min(((ulong)page + 1) << 12, end);
            if ((JITx86_x86ia32.WatchBits(page) & bit) != 0)
            {
                byte* bitmap = pool + directory[page] + (write ? WriteBitmap : 0);
                for (ulong b = at; b < next; b++)
                {
                    uint offset = (uint)b & 4095;
                    if ((bitmap[offset >> 3] & (1 << (int)(offset & 7))) == 0) continue;
                    Record((uint)b, (int)(end - b), write, -1);
                    // Unless every watch's CDP options (condition, log, hits) let the console run on.
                    if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true || Removed) hitPending = false;
                    else deviceStop = true;
                    return;
                }
            }
            at = next;
        }
    }
    private static void Record(uint physical, int bytes, bool write, int cpu)
    {
        hitWatch = default; hitAddress = physical;
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (physical >= r.Physical && physical < r.Physical + r.Length)
                { hitWatch = w; hitAddress = r.Address + (physical - r.Physical); goto found; }
        }
    found:
        hitBytes = bytes; hitWrite = write; hitCpu = cpu;
        hitPending = true;
    }
    // A device hit is pending: the console stops at the end of this slice (consumed).
    internal static bool TakeDeviceStop()
    {
        if (!deviceStop) return false;
        deviceStop = false;
        return hitPending && hitCpu < 0;
    }

    internal static bool Hit(out Watch watch, out ulong address, out int bytes, out bool write, out int cpu)
    {
        watch = hitWatch; address = hitAddress; bytes = hitBytes; write = hitWrite; cpu = hitCpu;
        return hitPending;
    }
    internal static void ClearHit() => hitPending = false;
    internal static bool Stopped => stopped;
    // The watch hit went (its trace ended) before the stop was answered.
    internal static bool Removed
    {
        get
        {
            if (!hitPending) return false;
            lock (watchLock) return !watches.Exists(w => w.Id == hitWatch.Id);
        }
    }

    // The stopped instruction, once, past its watches (resume and debugger step).
    internal static int StepPastStop(Processor cpu, HWController.HWController hw)
    {
        stopped = false;
        ulong* pass = (ulong*)((byte*)cpu.runState + Processor.WatchPassOffset);
        *pass = cpu.runState->PC | 1UL << 32;
        int ran = cpu.StepInstruction(hw);
        *pass = 0;
        return ran;
    }
}
