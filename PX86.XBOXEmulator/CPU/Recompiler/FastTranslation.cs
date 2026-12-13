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
            *(uint*)null_ = uint.MaxValue;
            *(int*)(null_ + 8) = 0;
            *(ulong*)(null_ + 16) = (ulong)(nint)s + 14808 - 40;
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
                *(ulong*)(entry + 8) = 1; *(ulong*)(entry + 16) = (ulong)(nint)s + 14808 - 40;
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

        // Page flag bit 3: a GPU result is pending in these physical RAM pages.
        // One fill-log pass covers the whole range, only if a page is new.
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
            if (fresh) FastClearPhysical(first, pages);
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
            if (fresh) FastClearWritePhysical(first, pages);
        }
        internal static void ClearGpuSourcePage(uint page)
        {
            if (codePages != null) AndPageFlags(page, 0xEF);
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
