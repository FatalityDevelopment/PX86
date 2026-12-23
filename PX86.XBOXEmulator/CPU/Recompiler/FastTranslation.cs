using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    // Fast translation tables: one 64-bit host bias per linear page for reads
    // and one for writes (host address = bias + linear). Zero sends the access
    // through the full checked path, which also refills the entry. A write
    // entry exists only for plain RAM pages holding neither compiled code nor
    // a watched surface, so a fast store needs no separate code-page probe.
    // Invariant: a nonzero entry has a valid TLB entry with the same frame.
    internal static unsafe partial class JITx86_x86ia32
    {
        private static readonly object fastLogGate = new();
        private static readonly ulong[] fastLogSeen = new ulong[(1 << 20) / 64];

        private static ulong* FastRead => (ulong*)((byte*)state + CPU.FastReadOffset);
        private static ulong* FastWrite => (ulong*)((byte*)state + CPU.FastWriteOffset);
        private static uint* FastLog => (uint*)((byte*)state + CPU.FastLogOffset);

        // Every filled page is in the log, so clearing the logged pages clears
        // both tables completely.
        // Predicted returns assume the caller's translation; any translation
        // change, code reset or CPU reset empties the prediction ring.
        internal static void ClearReturnStack(CPU.RuntimeState* s)
        {
            byte* null_ = (byte*)s + CPU.NullReturnOffset;
            *(uint*)null_ = uint.MaxValue; *(uint*)(null_ + 4) = uint.MaxValue;
            *(int*)(null_ + 8) = 0;
            *(ulong*)(null_ + 16) = (ulong)(nint)s + CPU.NullHeadOffset;
            *(ulong*)(null_ + 24) = 1;
            for (int i = 0; i <= CPU.ReturnMask; i++) s->ReturnStack[i] = (ulong)(nint)null_;
            s->ReturnIndex = 0;
        }

        // Code reset or CPU reset only: cached heads would be freed. An empty
        // entry's head reads the always-zero LinkNull, so it never matches.
        internal static void ClearTargetCache(CPU.RuntimeState* s)
        {
            byte* entry = (byte*)s + CPU.TargetCacheOffset;
            for (int i = 0; i < CPU.TargetCacheEntries; i++, entry += 32)
            {
                *(uint*)entry = uint.MaxValue; *(uint*)(entry + 4) = 0;
                *(ulong*)(entry + 8) = 1; *(ulong*)(entry + 16) = (ulong)(nint)s + CPU.NullHeadOffset;
                *(uint*)(entry + 24) = uint.MaxValue; // generation: never current
            }
        }

        internal static void FastClearAll()
        {
            if (state == null) return;
            ClearReturnStack(state);
            uint count = Math.Min(state->FastLogCount, (uint)CPU.FastLogCapacity);
            ulong* read = FastRead, write = FastWrite;
            uint* log = FastLog;
            for (uint i = 0; i < count; i++) { read[log[i]] = 0; write[log[i]] = 0; }
            state->FastLogCount = 0;
        }

        internal static void FastClearPages(uint first, uint count)
        {
            if (state == null) return;
            ClearReturnStack(state);
            ulong* read = FastRead, write = FastWrite;
            for (uint page = first; page < first + count && page < 1u << 20; page++) { read[page] = 0; write[page] = 0; }
        }

        // Called when a physical RAM page gains compiled code (console thread)
        // or a surface watch (renderer thread). The page flag is set first; a
        // concurrent fill rechecks the flag after publishing, so either side
        // removes the entry. Clearing an entry is always safe.
        internal static void FastClearWritePhysical(uint physicalPage, uint pages = 1)
        {
            if (state == null) return;
            ulong first = (ulong)state->MainRAM + ((ulong)physicalPage << 12), span = (ulong)pages << 12;
            ulong* write = FastWrite;
            uint* log = FastLog;
            lock (fastLogGate)
            {
                uint count = Math.Min(Volatile.Read(ref state->FastLogCount), (uint)CPU.FastLogCapacity);
                for (uint i = 0; i < count; i++)
                {
                    uint page = log[i];
                    ulong bias = Volatile.Read(ref write[page]);
                    if (bias != 0 && bias + ((ulong)page << 12) - first < span) Volatile.Write(ref write[page], 0);
                }
            }
        }

        // Console thread: drop both entries of every linear page mapping this
        // physical RAM page (a pending GPU result may be neither read nor written).
        internal static void FastClearPhysical(uint physicalPage, uint pages = 1)
        {
            if (state == null) return;
            ulong first = (ulong)state->MainRAM + ((ulong)physicalPage << 12), span = (ulong)pages << 12;
            ulong* read = FastRead, write = FastWrite;
            uint* log = FastLog;
            lock (fastLogGate)
            {
                uint count = Math.Min(state->FastLogCount, (uint)CPU.FastLogCapacity);
                for (uint i = 0; i < count; i++)
                {
                    uint page = log[i];
                    ulong frame = (ulong)page << 12;
                    if (read[page] != 0 && read[page] + frame - first < span) read[page] = 0;
                    if (write[page] != 0 && write[page] + frame - first < span) write[page] = 0;
                }
            }
        }

        // Console thread: GPU result/source tracking marks pages during decode,
        // between CPU slices. Their fast entries are dropped in one fill-log
        // pass before the guest CPU runs again (CPU.RunSlice), not one pass per
        // tracked range. The page flags are set at once, so no fill re-adds them.
        private static readonly ulong[] pendingClearBoth = new ulong[RAM.SIZE_RAM >> 18], pendingClearWrite = new ulong[RAM.SIZE_RAM >> 18];
        private static bool fastClearsPending;
        private static void QueueFastClear(uint first, uint pages, bool both)
        {
            ulong[] map = both ? pendingClearBoth : pendingClearWrite;
            for (uint page = first; page < first + pages && page < RAM.SIZE_RAM >> 12; page++) map[page >> 6] |= 1UL << (int)(page & 63);
            fastClearsPending = true;
        }
        internal static void FlushFastClears()
        {
            if (!fastClearsPending || state == null) return;
            fastClearsPending = false;
            ulong ram = (ulong)state->MainRAM;
            ulong* read = FastRead, write = FastWrite;
            uint* log = FastLog;
            // The same pass compacts the log (as CompactFastLog): one record per
            // page that still has an entry, so later passes stay short.
            lock (fastLogGate)
            {
                uint count = Math.Min(Volatile.Read(ref state->FastLogCount), (uint)CPU.FastLogCapacity), kept = 0;
                for (uint i = 0; i < count; i++)
                {
                    uint page = log[i];
                    ulong frame = (ulong)page << 12;
                    ulong w = Volatile.Read(ref write[page]);
                    if (w != 0)
                    {
                        ulong physical = (w + frame - ram) >> 12;
                        if (physical < RAM.SIZE_RAM >> 12 && ((pendingClearBoth[physical >> 6] | pendingClearWrite[physical >> 6]) >> (int)(physical & 63) & 1) != 0)
                        { Volatile.Write(ref write[page], 0); w = 0; }
                    }
                    ulong r = read[page];
                    if (r != 0)
                    {
                        ulong physical = (r + frame - ram) >> 12;
                        if (physical < RAM.SIZE_RAM >> 12 && (pendingClearBoth[physical >> 6] >> (int)(physical & 63) & 1) != 0) { read[page] = 0; r = 0; }
                    }
                    ref ulong seen = ref fastLogSeen[page >> 6];
                    ulong bit = 1UL << (int)(page & 63);
                    if ((r | w) == 0 || (seen & bit) != 0) continue;
                    seen |= bit;
                    log[kept++] = page;
                }
                for (uint i = 0; i < kept; i++) fastLogSeen[log[i] >> 6] = 0;
                state->FastLogCount = kept;
            }
            Array.Clear(pendingClearBoth); Array.Clear(pendingClearWrite);
        }

        // Page flag bit 3: a GPU result is pending in these physical RAM pages.
        // Fast entries of new pages are dropped before the CPU runs (FlushFastClears).
        internal static void SetGpuResultPages(uint first, uint pages)
        {
            if (codePages == null) return;
            bool fresh = false;
            for (uint page = first; page < first + pages; page++)
            {
                if ((Volatile.Read(ref codePages[page]) & 8) != 0) continue;
                OrPageFlags(page, 8);
                fresh = true;
            }
            if (fresh) QueueFastClear(first, pages, both: true);
        }
        internal static void ClearGpuResultPage(uint page)
        {
            if (codePages != null) AndPageFlags(page, 0xF7);
        }
        // Guard lines (CPU.GpuResultLinesOffset): set every 64-byte line of
        // [start, end); a page's lines are cleared only once nothing is pending
        // on it, so stale bits can only cost an extra synchronization.
        internal static void SetGpuLines(bool source, uint start, uint end) =>
            SetLines(source ? CPU.GpuSourceLinesOffset : CPU.GpuResultLinesOffset, start, end);
        private static void SetLines(int offset, uint start, uint end)
        {
            if (state == null || end <= start) return;
            byte* lines = (byte*)state + offset;
            uint first = (start & RAM.RAM_MASK) >> 6, last = (uint)Math.Min(((ulong)(start & RAM.RAM_MASK) + (end - start) - 1) >> 6, (ulong)RAM.SIZE_RAM / 64 - 1);
            for (uint line = first; line <= last; line++)
            {
                if ((line & 7) == 0 && last - line >= 7) { lines[line >> 3] = 0xFF; line += 7; continue; }
                lines[line >> 3] |= (byte)(1 << (int)(line & 7));
            }
        }
        // Any GPU result (or source) line marked within [address, address+width).
        internal static bool GpuLinesMarked(bool source, uint address, int width)
        {
            if (state == null) return true;
            byte* lines = (byte*)state + (source ? CPU.GpuSourceLinesOffset : CPU.GpuResultLinesOffset);
            uint start = address & RAM.RAM_MASK;
            uint last = (uint)Math.Min(((ulong)start + (uint)Math.Max(width, 1) - 1) >> 6, (ulong)RAM.SIZE_RAM / 64 - 1);
            for (uint line = start >> 6; line <= last; line++)
                if ((lines[line >> 3] & (1 << (int)(line & 7))) != 0) return true;
            return false;
        }
        internal static void ClearGpuPageLines(bool source, uint page)
        {
            if (state == null) return;
            *(ulong*)((byte*)state + (source ? CPU.GpuSourceLinesOffset : CPU.GpuResultLinesOffset) + page * 8) = 0;
        }

        // Page flag bit 4: an unpublished GPU batch reads these pages. Stores
        // leave the chain (write entries withdrawn); loads keep their entries.
        internal static void SetGpuSourcePages(uint first, uint pages)
        {
            if (codePages == null) return;
            bool fresh = false;
            for (uint page = first; page < first + pages; page++)
            {
                if ((Volatile.Read(ref codePages[page]) & 0x10) != 0) continue;
                OrPageFlags(page, 0x10);
                fresh = true;
            }
            if (fresh) QueueFastClear(first, pages, both: false);
        }
        internal static void ClearGpuSourcePage(uint page)
        {
            if (codePages != null) AndPageFlags(page, 0xEF);
        }

        // Page flag bits 5/6: a memory watch reads / writes bytes of this physical RAM page
        // (Debugger.MemoryWatches; console thread, between slices). Its fast entries go
        // (both for a read watch, the write one for a write watch), so every access to it
        // takes the checked path and its watch test.
        internal static byte WatchBits(uint page) => codePages == null || page >= RAM.SIZE_RAM >> 12 ? (byte)0 : (byte)(Volatile.Read(ref codePages[page]) & 0x60);
        internal static void SetWatchPage(uint page, bool read, bool write)
        {
            if (codePages == null || page >= RAM.SIZE_RAM >> 12) return;
            byte want = (byte)((read ? 0x20 : 0) | (write ? 0x40 : 0));
            if ((Volatile.Read(ref codePages[page]) & 0x60) == want) return;
            AndPageFlags(page, 0x9F);
            if (want == 0) return;
            OrPageFlags(page, want);
            QueueFastClear(page, 1, both: read);
        }

        // Console thread, at a slice boundary, only when the log is full:
        // keep one record per page that still has an entry.
        internal static void CompactFastLog()
        {
            ulong* read = FastRead, write = FastWrite;
            uint* log = FastLog;
            lock (fastLogGate)
            {
                uint count = Math.Min(state->FastLogCount, (uint)CPU.FastLogCapacity), kept = 0;
                for (uint i = 0; i < count; i++)
                {
                    uint page = log[i];
                    ref ulong seen = ref fastLogSeen[page >> 6];
                    ulong bit = 1UL << (int)(page & 63);
                    if ((read[page] | write[page]) == 0 || (seen & bit) != 0) continue;
                    seen |= bit;
                    log[kept++] = page;
                }
                for (uint i = 0; i < kept; i++) fastLogSeen[log[i] >> 6] = 0;
                state->FastLogCount = kept;
            }
        }
    }
}
