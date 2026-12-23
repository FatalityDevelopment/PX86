using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Debugger;

// Memory watches (read / write / access) over RDRAM, system-wide: every alias of a watched byte.
// A page a watch covers carries TLB.ReadWatched / WriteWatched in each of its map entries, which
// the compiled fast path's mode masks test (no extra instruction), so those accesses take the bus
// (Bus.Read_CPU / Write_CPU, as the interpreter's do), which tests the bytes here: the VR4300
// stops before the access, the earlier instructions retired (a delay slot's at its branch). A
// device (PI, SI, SP DMA, AI, the RDP's command fetch) records the slice's first hit and the
// console stops at the end of the slice. Resuming (or stepping) runs the stopped instruction
// once with its watches passed (StepPastStop). The SP memories (DMEM/IMEM) take no watches.
public static unsafe class MemoryWatches
{
    // A watch as the debugger set it (Space/Address in its own space) and the RDRAM ranges it
    // covers (Address: the debugger address of each range's first byte).
    internal readonly record struct Range(uint Offset, uint Length, ulong Address);
    internal readonly record struct Watch(ulong Id, int Space, ulong Address, ulong Length, bool Read, bool Write, Range[] Ranges);
    private static readonly List<Watch> watches = new();
    private static readonly object watchLock = new();
    private static volatile bool dirty;
    internal static bool Dirty => dirty;
    // Any watch applied: the bus and the devices test their RDRAM accesses.
    internal static bool Active;

    // One bit per RDRAM byte, read then write, and the page bytes (MemoryLayout: allocated with
    // the machine, zeroed by every launch).
    private static byte* ReadBits => UnifiedMemory.Base + MemoryLayout.WATCH_READ;
    private static byte* WriteBits => UnifiedMemory.Base + MemoryLayout.WATCH_WRITE;
    private static byte* Pages => UnifiedMemory.Base + MemoryLayout.WATCH_PAGES;

    private static bool hitPending, stopped, pass;
    private static bool deviceStop;
    private static Watch hitWatch;
    private static ulong hitAddress;
    private static int hitBytes, hitCpu;
    private static bool hitWrite;
    // Where in RDRAM the reported access starts, and what the VR4300 stores there.
    private static uint hitOffset;
    private static ulong hitValue;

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

    // A boot, restart or loaded state: the bitmaps and page flags are applied again; no stop is
    // pending.
    internal static void Rebind()
    {
        hitPending = stopped = pass = deviceStop = false;
        dirty = true;
    }

    // Emulation thread, between slices (or a stopped machine): bitmaps and page flags follow the
    // list.
    internal static void Apply(CPU cpu)
    {
        if (!dirty || cpu?.tlb == null) return;
        dirty = false;
        Watch[] list = Snapshot();
        new Span<byte>(ReadBits, (int)(RAM.RDRAMSize >> 3)).Clear();
        new Span<byte>(WriteBits, (int)(RAM.RDRAMSize >> 3)).Clear();
        new Span<byte>(Pages, (int)(RAM.RDRAMSize >> 12)).Clear();
        foreach (Watch w in list)
            foreach (Range r in w.Ranges)
            {
                if (w.Read) Mark(ReadBits, r.Offset, r.Length, 1);
                if (w.Write) Mark(WriteBits, r.Offset, r.Length, 2);
            }
        Active = list.Length != 0;
        cpu.tlb.ApplyWatchFlags(Pages);
        deviceStop = false;
    }

    // Bits [offset, offset + length) of one bitmap, and their pages' bit.
    private static void Mark(byte* bits, uint offset, uint length, byte pageBit)
    {
        uint at = offset, end = offset + length;
        for (; at < end && (at & 7) != 0; at++) bits[at >> 3] |= (byte)(1 << (int)(at & 7));
        if (end - at >= 8)
        {
            new Span<byte>(bits + (at >> 3), (int)((end - at) >> 3)).Fill(0xFF);
            at += (end - at) & ~7u;
        }
        for (; at < end; at++) bits[at >> 3] |= (byte)(1 << (int)(at & 7));
        for (uint page = offset >> 12; page <= (end - 1) >> 12; page++) Pages[page] |= pageBit;
    }

    // The first watched byte of RDRAM [physical, physical + bytes), or -1.
    private static long FirstWatched(uint physical, uint bytes, bool write)
    {
        byte* bits = write ? WriteBits : ReadBits;
        ulong end = Math.Min((ulong)physical + bytes, RAM.RDRAMSize);
        for (ulong at = physical; at < end; at++)
        {
            if ((at & 7) == 0 && end - at >= 8 && bits[at >> 3] == 0) { at += 7; continue; }
            if ((bits[at >> 3] & (1 << (int)(at & 7))) != 0) return (long)at;
        }
        return -1;
    }

    // The bus's test of a VR4300 access to RDRAM (the interpreter's and the compiled slow
    // path's): 0 goes on; CPU.BreakPointOperation stops before the access. value: what a store
    // writes, the bytes in mask when it is not 0 (the others stay).
    internal static int CpuCheck(uint physical, int bytes, bool write, ulong value, ulong mask)
    {
        if (pass || FirstWatched(physical, (uint)bytes, write) < 0) return 0;
        Record(physical, bytes, write, 0);
        if (mask != 0)
        {
            ulong held = *(uint*)(RAM.RDRAMPtr + physical);
            if (bytes == 8) held = held << 32 | *(uint*)(RAM.RDRAMPtr + physical + 4);
            value = value & mask | held & ~mask;
        }
        hitValue = value;
        stopped = true;
        return CPU.BreakPointOperation;
    }

    // A device's access to RDRAM [dram, dram + bytes) (24-bit DMA addresses wrap): the slice's
    // first hit is recorded and the console stops at the slice's end.
    internal static void DeviceAccess(uint dram, uint bytes, bool write)
    {
        dram &= 0x00ffffff;
        uint first = Math.Min(bytes, 0x01000000u - dram);
        long at = dram < RAM.RDRAMSize ? FirstWatched(dram, first, write) : -1;
        if (at < 0 && bytes > first) at = FirstWatched(0, bytes - first, write);
        if (at < 0) return;
        if (!hitPending)
        {
            Record((uint)at, (int)bytes, write, -1);
            // Unless every watch's CDP options (condition, log, hits) let the console run on.
            if (GameConsole.ActiveConsole?.Grpc?.DeviceWatchPasses() == true) { hitPending = false; return; }
        }
        deviceStop = true;
    }

    private static void Record(uint offset, int bytes, bool write, int cpu)
    {
        hitWatch = default; hitAddress = hitOffset = offset;
        foreach (Watch w in Snapshot())
        {
            if (write ? !w.Write : !w.Read) continue;
            foreach (Range r in w.Ranges)
                if (offset + (uint)bytes > r.Offset && offset < r.Offset + r.Length)
                {
                    hitWatch = w;
                    // An access may start before the range: the VR4300's in its page, a device's
                    // anywhere, which only an RDRAM address can say.
                    uint before = offset < r.Offset ? r.Offset - offset : 0;
                    if (before == 0) hitAddress = r.Address + (offset - r.Offset);
                    else if (cpu >= 0 || w.Space == 2) hitAddress = r.Address - before;
                    else (hitAddress, hitOffset, bytes) = (r.Address, r.Offset, bytes - (int)before);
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
    internal static void ClearHit() => hitPending = false;

    // The bytes of the access, guest order: a read's are what RDRAM holds, a store's its value; a
    // device's are written after its hit is recorded, so not known.
    internal static bool HitValue(Span<byte> value)
    {
        if (!hitPending || value.Length != hitBytes || hitWrite && hitCpu < 0 || (ulong)hitOffset + (uint)hitBytes > RAM.RDRAMSize) return false;
        for (int i = 0; i < value.Length; i++)
            value[i] = hitWrite ? (byte)(hitValue >> (value.Length - 1 - i) * 8) : RAM.RDRAMPtr[(hitOffset + (uint)i) ^ 3];
        return true;
    }
    internal static bool Stopped => stopped;

    // A device's hit is pending: the console stops at the end of the slice.
    internal static bool TakeDeviceStop()
    {
        if (!deviceStop) return false;
        deviceStop = false;
        return hitPending && hitCpu != 0;
    }

    // The interpreter's instruction at 'index' was stopped (Exec1 had already cleared the
    // branch state): the machine holds before it, or, in a delay slot, at its branch, which
    // gives back its tick.
    internal static void HoldAt(CPU cpu, ulong index, byte delaySlot, ulong branchTarget)
    {
        if (!stopped) return;
        CPU.RuntimeState* state = cpu.runState;
        state->BranchPending = 0;
        state->BranchIndex = branchTarget;
        state->GlobalIndex = delaySlot != 0 ? index - 1 : index;
        if (delaySlot != 0)
        {
            if (state->CountPhase != 0) state->CountPhase = 0;
            else { state->CountPhase = 1; cpu.CPr[CPU.Count] = unchecked((uint)(cpu.CPr[CPU.Count] - 1)); }
        }
        state->ExecRAM = null;
    }

    // The stopped instruction, once, past its watches -- a branch with its delay slot (resume
    // and debugger step). 0, or the interpreter's failure.
    internal static int StepPastStop(CPU cpu)
    {
        stopped = false;
        pass = true;
        int result = cpu.Exec1();
        if (result == 0 && cpu.runState->BranchPending != 0) result = cpu.Exec1();
        pass = false;
        return result;
    }
}
