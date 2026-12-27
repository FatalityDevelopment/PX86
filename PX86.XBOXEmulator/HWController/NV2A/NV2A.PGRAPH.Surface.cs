using PX86.XBOXEmulator.Memory;
using System.Runtime.InteropServices;

namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        // The hardware uses byte-addressed UMA DMA objects. Keep the physical
        // address and the layout separately; a surface offset is not a host pointer.
        [StructLayout(LayoutKind.Sequential)]
        internal struct Surface
        {
            internal uint Address, Pitch, Bytes, LogWidth, LogHeight, X, Y;
        }
        [StructLayout(LayoutKind.Sequential)]
        internal struct SurfaceTransfer
        {
            // 0 = masked clear (Alpha = zeta format, or 0x100 | color format); 1 = source-copy; 3 = beta blend; 4 = Kelvin draw.
            // 5 = attachment flush (guest observes render targets); 6 = ZPASS reset; 7 = ZPASS report.
            internal uint Operation, Width, Height, Mask, Value, Alpha;
            internal Surface Source, Destination;
        }
        private struct KelvinSurface
        {
            internal uint ColorDMA, ZetaDMA, ClipHorizontal, ClipVertical, Format, Pitch, ColorOffset, ZetaOffset;
            internal bool ColorBound, ZetaBound;
        }
        private KelvinSurface kelvinSurface;
        // One batch holds about a frame of draws: every batch boundary costs
        // a resolve of the retained attachments to UMA on the GPU.
        internal const int SurfaceTransferCapacity = 1024; // Surface.comp result words
        // Reports per batch: the GPU writes each record to scratch, the host
        // reads it back and the console writes it at publication.
        internal const int ReportCapacity = 256;
        private int reportCount;
        private List<uint> openReports = new(16); // record addresses of the batch being decoded
        private SurfaceTransfer[] surfaceTransfers = new SurfaceTransfer[SurfaceTransferCapacity];
        private int surfaceTransferCount;
        // Decoded batches in flight. Fence-heavy titles end ~14 batches per
        // frame (one per release); with 4 the guest waited on the host GPU at
        // every handoff (up to ~150 ms/s), 6 hides that latency.
        internal const int SurfaceSlots = 6;
        private int submittedSurfaceCount;
        // Keep distinct target rectangles, not one bounding interval covering
        // unrelated UMA allocations. At most two destinations per packet.
        internal const int SurfaceWriteCapacity = SurfaceTransferCapacity * 2;
        internal readonly record struct SurfaceWrite(Surface Target, uint Width, uint Height, uint Start, uint End);
        private readonly SurfaceWrite[] surfaceWrites = new SurfaceWrite[(SurfaceSlots + 1) * SurfaceWriteCapacity];
        private readonly int[] surfaceWriteCounts = new int[SurfaceSlots + 1];
        private readonly uint[] surfaceWriteMin = new uint[SurfaceSlots + 1];
        private readonly uint[] surfaceWriteMax = new uint[SurfaceSlots + 1];
        internal ReadOnlySpan<SurfaceWrite> PendingSurfaceWrites => surfaceWrites.AsSpan(SurfaceSlots * SurfaceWriteCapacity, surfaceWriteCounts[SurfaceSlots]);
        private bool SurfaceWorkPending => surfaceTransferCount != 0 || submittedSurfaceCount != 0 || pendingReleases.Count != 0 ||
            openSegmentsDone < openSegments.Count;
        internal bool SurfaceBlocked { get; private set; }
        internal int SurfaceBarrierMethod { get; private set; }
        private bool WaitForSurfaceWork(int reason)
        {
            if (!SurfaceWorkPending) return false;
            SurfaceBlocked = true;
            SurfaceBarrierMethod = reason;
            return true;
        }
        // The renderer completes and publishes every outstanding batch on the
        // console thread (guest barrier, busy status, pending result access).
        // Argument: the newest batch sequence that must be published
        // (ulong.MaxValue = every decoded batch, including the open one).
        internal Func<ulong, int>? SynchronizeOutstanding;
        // Console: guest access to a page with a pending result. The renderer
        // either lets it proceed (release pages) or completes the GPU work.
        // Arguments: RAM offset, access width in bytes (0 = unknown).
        internal Func<uint, int, int>? ObserveResult;
        // Guest access to a page whose pending results are only console-written
        // releases of the open batch: those are written to RAM at their modeled
        // completion (fence segments, or the batch's handoff), so the access
        // needs no handoff. The guard only learns that a release is watched,
        // which matters for report batches; the open batch here has none.
        internal bool ObserveOpenRelease(uint address)
        {
            lock (fifoLock)
            {
                uint page = (address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12;
                if (gpuResultSequence[page] != HandoffSequence + 1 || gpuResultWritten[page] != 0 || reportCount != 0) return false;
                PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuResultPage(page);
                return true;
            }
        }
        internal bool ReleasePageInOpenBatch(uint address)
        {
            uint page = (address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12;
            return gpuResultSequence[page] > HandoffSequence && gpuResultWritten[page] == 0;
        }
        // The batch whose publication makes this page current (0 = none).
        internal ulong GpuResultSequence(uint address) =>
            gpuResultSequence[(address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12];

        // PGRAPH semaphore releases carry their value in the command stream:
        // the console writes them when their batch is published, after all
        // earlier GPU work of that batch, so the GPU never writes guest RAM
        // for them and no attachment resolve is forced at a release.
        private List<(uint Address, uint Value)> pendingReleases = new(64);
        internal bool ReleasesPending => pendingReleases.Count != 0;
        private void WriteReleases(List<(uint Address, uint Value)> releases)
        {
            if (releases.Count == 0) return;
            fixed (byte* memory = ram.MainRAM)
                foreach (var (address, value) in releases) *(uint*)(memory + address) = value;
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) foreach (var (address, _) in releases) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(address, 4, true);
            foreach (var (address, _) in releases) ram.NotifyDMAWrite(address, 4);
            releases.Clear();
        }
        // The guest sees a release when its batch completes in guest time
        // (PublishDue), never when the host GPU happens to finish: reads
        // before that return the previous value, exactly as on a busy NV2A.
        // The page is guarded only to learn that the guest watches it.
        private void QueueRelease(uint address, uint value)
        {
            pendingReleases.Add((address, value));
            TrackGpuResult(address, gpuWritten: false);
        }

        // Console, guest access to a pending page whose results are all
        // console-written releases: the batches up to its writer become
        // watched (published at their completion time) and the access
        // proceeds with the current RAM contents. Returns false when the
        // page also holds a GPU-written result, which needs a synchronization.
        internal bool ObserveRelease(uint address)
        {
            uint page = (address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12;
            ulong sequence = gpuResultSequence[page];
            if (sequence == 0 || gpuResultWritten[page] != 0) return sequence == 0;
            if (sequence > HandoffSequence) return false; // still in the open batch
            for (int i = 0; i < SurfaceSlots; i++)
                if (Batches[i].State != 0 && Batches[i].Sequence <= sequence) Batches[i].Watched = true;
            releaseScanDue = 0; // a report batch blocking releases may now be observed
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuResultPage(page);
            return true;
        }

        // GPU completion model, in guest CPU cycles: a batch starts when it is
        // handed off or when the previous batch completes, whichever is later.
        private const ulong BatchCycles = 65536, TransferCycles = 4096;
        private ulong lastDue;
        // Guest time of the next batch whose releases are unwritten
        // (MaxValue: none, or blocked behind an unobserved report batch).
        private ulong releaseScanDue = ulong.MaxValue;
        // Everything decoded was completed and published at this guest time:
        // the model's GPU is idle now (as after reset or a state load).
        internal void GpuDrained() { if (lastDue > GuestCycles) lastDue = GuestCycles; }

        // Console, guest-time point (renderer Advance). Releases are written
        // by the console, so a batch's releases become visible at its modeled
        // completion without waiting for the host GPU: every GPU-written page
        // of that batch stays guarded until the batch itself is published
        // (full ring, guest access to such a page, renderer sync), all of which
        // are guest-time points as well. Reports are GPU results too: from the
        // batch's completion on, a guest access to a record waits for the host
        // GPU (DueReport); before it, the access sees the previous record.
        // Returns 0 (nothing due), 1 (releases written) or 2 (publish the
        // oldest batch after the host GPU retired it).
        internal int PublishDue()
        {
            if (notifierCompletion && OldestBatch is { } oldest && oldest.Due <= GuestCycles) return 2;
            if (releaseScanDue > GuestCycles && !fifoAcquireWait) return 0;
            lock (fifoLock)
            {
                bool wrote = false, blocked = false;
                releaseScanDue = ulong.MaxValue;
                for (int i = 0, index = batchPublish; i < SurfaceSlots; i++, index = (index + 1) % SurfaceSlots)
                {
                    DecodedBatch batch = Batches[index];
                    if (Volatile.Read(ref batch.State) == 0) break;
                    if (batch.ReleasesDone) continue;
                    // Fence segments come first in command order.
                    if (WriteDueSegments(batch.Segments, ref batch.SegmentsDone, ref wrote)) { blocked = true; break; }
                    if (batch.Due > GuestCycles) { releaseScanDue = Math.Min(releaseScanDue, batch.Due); blocked = true; break; }
                    foreach (uint address in batch.ReportTargets)
                        for (uint page = address >> 12; page <= (address + 15) >> 12; page++)
                        {
                            dueReportSequence[page] = batch.Sequence;
                            // An earlier access may have withdrawn the guard.
                            PX86.XBOXEmulator.CPU.JITx86_x86ia32.SetGpuResultPages(page, 1);
                        }
                    WriteReleases(batch.Releases);
                    batch.ReleasesDone = true;
                    wrote = true;
                }
                // The open batch's segments follow every handed-off batch.
                if (!blocked) WriteDueSegments(openSegments, ref openSegmentsDone, ref wrote);
                if (!wrote) return 0;
                ScheduleFIFO();
                return 1;
            }
        }

        // Per page: the newest batch that completed in guest time and whose
        // reports there the host GPU has not delivered yet (0 = none).
        private readonly ulong[] dueReportSequence = new ulong[PX86.XBOXEmulator.Memory.RAM.SIZE_RAM >> 12];
        internal ulong DueReport(uint address) =>
            dueReportSequence[(address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12];
        private void ClearDueReports(DecodedBatch batch)
        {
            foreach (uint address in batch.ReportTargets)
                for (uint page = address >> 12; page <= (address + 15) >> 12; page++)
                    if (dueReportSequence[page] <= batch.Sequence) dueReportSequence[page] = 0;
            batch.ReportTargets.Clear();
        }

        // Fence segments: the decoder ran dry with releases pending and more
        // GPU work may follow in the same batch. The releases complete at the
        // time a handoff here would have given them (same completion model),
        // written by the console, while the batch stays open: batches end only
        // at VBlank, capacity, observation or a sync. Every GPU-written page
        // and GPU source stays guarded until the batch itself is published.
        private List<(ulong Due, List<(uint Address, uint Value)> Releases)> openSegments = new(64);
        private int openSegmentsDone, segmentTransferStart;
        // Traps and fence segments keep a batch open only while it is small and
        // reads no vertex array from guest RAM (large arrays are not copied into
        // the batch; a title rewrites them after its fence, and every such store
        // would wait for the host GPU to run the batch). Otherwise they hand off
        // as batch boundaries, as before.
        internal const int OpenBatchTransfers = 256;
        private bool openVertexSources;
        private bool KeepBatchOpen => surfaceTransferCount < OpenBatchTransfers && !openVertexSources;
        private readonly Stack<List<(uint Address, uint Value)>> releaseListPool = new();
        private List<(uint Address, uint Value)> RentReleaseList() => releaseListPool.Count != 0 ? releaseListPool.Pop() : new(16);
        private void RecycleSegments(List<(ulong Due, List<(uint Address, uint Value)> Releases)> segments)
        {
            foreach (var (_, list) in segments) { list.Clear(); releaseListPool.Push(list); }
            segments.Clear();
        }
        // Returns true while a segment is not yet due (releaseScanDue updated).
        private bool WriteDueSegments(List<(ulong Due, List<(uint Address, uint Value)> Releases)> segments, ref int done, ref bool wrote)
        {
            for (; done < segments.Count; done++)
            {
                if (segments[done].Due > GuestCycles) { releaseScanDue = Math.Min(releaseScanDue, segments[done].Due); return true; }
                WriteReleases(segments[done].Releases);
                wrote = true;
            }
            return false;
        }
        private void WriteAllSegments(List<(ulong Due, List<(uint Address, uint Value)> Releases)> segments, ref int done)
        {
            for (; done < segments.Count; done++) WriteReleases(segments[done].Releases);
        }
        // Console, decoder idle with releases pending: close a segment instead
        // of handing the batch off. False: the caller hands off as before
        // (no GPU work yet, a report or a submission notify in the batch).
        internal bool CloseReleaseSegment()
        {
            lock (fifoLock)
            {
                if (pendingReleases.Count == 0 || surfaceTransferCount == 0 || !KeepBatchOpen ||
                    reportCount != 0 || graphNotifySubmissionPending) return false;
                ulong due = lastDue = Math.Max(GuestCycles, lastDue) + BatchCycles + (ulong)(surfaceTransferCount - segmentTransferStart) * TransferCycles;
                openSegments.Add((due, pendingReleases));
                pendingReleases = RentReleaseList();
                segmentTransferStart = surfaceTransferCount;
                if (releaseScanDue > due) releaseScanDue = due;
                return true;
            }
        }

        // A result the GPU writes to UMA in command order (PGRAPH semaphore
        // release, report). Until its batch is published the page is
        // withheld from the CPU fast paths; the first guest access to it
        // completes the GPU work, so the value is seen at that exact guest
        // instruction regardless of host GPU speed.
        // Per physical page: the newest batch writing it (0 = none pending).
        private readonly ulong[] gpuResultSequence = new ulong[PX86.XBOXEmulator.Memory.RAM.SIZE_RAM >> 12];
        private readonly List<(uint First, uint Last, ulong Sequence)> gpuResultRanges = new(256);
        // Per page: a pending result is written by the GPU itself (report,
        // render target), not by the console at publication.
        private readonly byte[] gpuResultWritten = new byte[PX86.XBOXEmulator.Memory.RAM.SIZE_RAM >> 12];
        // Render target writes are deferred results: the worker resolves the
        // retained depth attachment only when it is observed, so publication
        // alone never makes those pages current. A guest access flushes the
        // attachments in command order and synchronizes everything.
        private bool deferredResults;
        internal bool DeferredResultsPending => deferredResults;
        internal bool QueueAttachmentFlush()
        {
            lock (fifoLock)
            {
                if (surfaceTransferCount >= surfaceTransfers.Length) return false;
                surfaceTransfers[surfaceTransferCount++] = new SurfaceTransfer { Operation = 5 };
                return true;
            }
        }
        internal void ClearDeferredResults() { lock (fifoLock) PublishGpuResults(ulong.MaxValue); }
        private void TrackGpuResult(uint address, uint length = 4, bool deferred = false, bool gpuWritten = true)
        {
            if (length == 0) return;
            uint start = address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK;
            ulong end = Math.Min((ulong)start + length, (ulong)PX86.XBOXEmulator.Memory.RAM.SIZE_RAM);
            uint first = start >> 12, last = (uint)((end - 1) >> 12);
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.SetGpuLines(false, start, (uint)end);
            ulong sequence = deferred ? ulong.MaxValue : HandoffSequence + 1; // the batch now being decoded
            deferredResults |= deferred;
            uint page = first;
            while (page <= last && (gpuResultSequence[page] == sequence || gpuResultSequence[page] == ulong.MaxValue) &&
                gpuResultWritten[page] >= (gpuWritten ? 1 : 0)) page++;
            if (page > last) return;
            // A page holding a deferred result keeps it: observing it publishes
            // every batch, this one included.
            for (page = first; page <= last; page++)
            {
                if (gpuResultSequence[page] != ulong.MaxValue) gpuResultSequence[page] = sequence;
                if (gpuWritten) gpuResultWritten[page] = 1;
            }
            gpuResultRanges.Add((first, last, sequence));
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.SetGpuResultPages(first, last - first + 1);
        }
        internal bool GpuResultPending(uint address) =>
            gpuResultSequence[(address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12] != 0;
        private void PublishGpuResults(ulong sequence)
        {
            int kept = 0;
            for (int i = 0; i < gpuResultRanges.Count; i++)
            {
                var range = gpuResultRanges[i];
                if (range.Sequence > sequence) { gpuResultRanges[kept++] = range; continue; }
                for (uint page = range.First; page <= range.Last; page++)
                {
                    ulong pending = gpuResultSequence[page];
                    if (pending == 0 || pending > sequence) continue;
                    gpuResultSequence[page] = 0;
                    gpuResultWritten[page] = 0;
                    PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuResultPage(page);
                    PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuPageLines(false, page);
                }
            }
            gpuResultRanges.RemoveRange(kept, gpuResultRanges.Count - kept);
            if (sequence == ulong.MaxValue) deferredResults = false;
        }
        private void TrackSurfaceWrite(in Surface surface, uint width, uint height)
        {
            int baseIndex = SurfaceSlots * SurfaceWriteCapacity;
            int count = surfaceWriteCounts[SurfaceSlots];
            for (int i = count - 1; i >= 0; i--)
            {
                ref readonly SurfaceWrite old = ref surfaceWrites[baseIndex + i];
                if (old.Width == width && old.Height == height && old.Target.Address == surface.Address &&
                    old.Target.Pitch == surface.Pitch && old.Target.Bytes == surface.Bytes &&
                    old.Target.LogWidth == surface.LogWidth && old.Target.LogHeight == surface.LogHeight &&
                    old.Target.X == surface.X && old.Target.Y == surface.Y) return;
            }
            if (SurfaceRange(in surface, width, height, out uint start, out uint length) != 0) return;
            // The GPU writes this range back to UMA when the batch executes:
            // guest access before publication completes the batch first. A
            // surface the guest has read before is resolved at the end of the
            // batch writing it, so it is that batch's ordinary result (a read
            // waits for the batch only); others stay deferred to an observation.
            if (ObservedSurface(start, length))
            {
                TrackGpuResult(start, length);
                observedWrites.Add((start, start + length));
            }
            else TrackGpuResult(start, length, deferred: true);
            surfaceWrites[baseIndex + count] = new SurfaceWrite(surface, width, height, start, start + length);
            surfaceWriteCounts[SurfaceSlots] = count + 1;
            surfaceWriteMin[SurfaceSlots] = count == 0 ? start : Math.Min(surfaceWriteMin[SurfaceSlots], start);
            surfaceWriteMax[SurfaceSlots] = Math.Max(surfaceWriteMax[SurfaceSlots], start + length);
        }
        private void EnqueueSurfaceTransfer(SurfaceTransfer transfer)
        {
            if (transfer.Operation == 4)
            {
                int at = (int)transfer.Mask;
                if (kelvinDrawData[at + 11] != 0) TrackSurfaceWrite(in transfer.Destination, transfer.Width, transfer.Height);
                if (transfer.Alpha != 0 && (kelvinDrawData[at + 12] != 0 || kelvinDrawData[at + 13] != 0))
                    TrackSurfaceWrite(in transfer.Source, transfer.Width, transfer.Height);
                TrackDrawSources(at);
            }
            else
            {
                TrackSurfaceWrite(in transfer.Destination, transfer.Width, transfer.Height);
                if (transfer.Operation is 1 or 2 or 3 && SurfaceRange(in transfer.Source, transfer.Width, transfer.Height, out uint start, out uint length) == 0)
                    TrackGpuSource(start, length);
            }
            surfaceTransfers[surfaceTransferCount++] = transfer;
        }

        // GPU sources: guest RAM an unpublished batch reads when the host GPU
        // executes it (vertex arrays, textures, palettes, blit sources).
        // Releases appear at the modeled completion, possibly before the host
        // GPU ran the batch, so a guest store to such a page first completes
        // and publishes the batch that reads it. Loads are never held.
        private readonly ulong[] gpuSourceSequence = new ulong[PX86.XBOXEmulator.Memory.RAM.SIZE_RAM >> 12];
        private readonly List<(uint First, uint Last, ulong Sequence)> gpuSourceRanges = new(1024);
        private readonly (uint Address, uint Length, ulong Sequence)[] gpuSourceRecent = new (uint, uint, ulong)[64];
        private void TrackDrawSources(int start)
        {
            uint[] words = kelvinDrawData;
            if (words[start + 1] == 0)
                for (int i = 0; i < 16; i++)
                {
                    int entry = start + 16 + i * 4;
                    // Snapshotted streams (bit 31) are in the draw data.
                    if (words[entry + 3] != 0 && (words[entry + 1] & 0x80000000u) == 0)
                    { TrackGpuSource(words[entry + 1], words[entry + 3]); openVertexSources = true; }
                }
            for (int i = 0; i < 4; i++)
            {
                int entry = start + DrawTextures + i * 16;
                if (words[entry + 5] != 0) TrackGpuSource(words[entry], words[entry + 5]);
                if (words[entry + 9] != 0) TrackGpuSource(words[entry + 8], words[entry + 9] * 4);
            }
        }
        private void TrackGpuSource(uint address, uint length)
        {
            if (length == 0) return;
            ulong sequence = HandoffSequence + 1; // the batch now being decoded
            ref var recent = ref gpuSourceRecent[(address >> 6 ^ length) & 63];
            if (recent.Address == address && recent.Length == length && recent.Sequence == sequence) return;
            recent = (address, length, sequence);
            uint start = address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK;
            ulong end = Math.Min((ulong)start + length, (ulong)PX86.XBOXEmulator.Memory.RAM.SIZE_RAM);
            uint first = start >> 12, last = (uint)((end - 1) >> 12);
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.SetGpuLines(true, start, (uint)end);
            uint page = first;
            while (page <= last && gpuSourceSequence[page] == sequence) page++;
            if (page > last) return;
            for (page = first; page <= last; page++) gpuSourceSequence[page] = sequence;
            gpuSourceRanges.Add((first, last, sequence));
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.SetGpuSourcePages(first, last - first + 1);
        }
        // The newest unpublished batch reading this page (0 = none).
        internal ulong GpuSourceSequence(uint address) =>
            gpuSourceSequence[(address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12];
        private void PublishGpuSources(ulong sequence)
        {
            int kept = 0;
            for (int i = 0; i < gpuSourceRanges.Count; i++)
            {
                var range = gpuSourceRanges[i];
                if (range.Sequence > sequence) { gpuSourceRanges[kept++] = range; continue; }
                for (uint page = range.First; page <= range.Last; page++)
                {
                    if (gpuSourceSequence[page] == 0 || gpuSourceSequence[page] > sequence) continue;
                    gpuSourceSequence[page] = 0;
                    PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuSourcePage(page);
                    PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuPageLines(true, page);
                }
            }
            gpuSourceRanges.RemoveRange(kept, gpuSourceRanges.Count - kept);
        }
        // Console, after synchronizing a store's page: no decoded batch that
        // could still read it remains (a discarded open batch included).
        internal void SettleGpuSource(uint address)
        {
            uint page = (address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12;
            ulong sequence = gpuSourceSequence[page];
            if (sequence == 0 || (sequence <= HandoffSequence && submittedSurfaceCount != 0 && OldestBatch is { } oldest && oldest.Sequence <= sequence)) return;
            if (sequence > HandoffSequence && surfaceTransferCount != 0) return;
            gpuSourceSequence[page] = 0;
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuSourcePage(page);
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.ClearGpuPageLines(true, page);
        }
        // FIFO fetches aligned 32-bit words. Include the whole storage word
        // touched by packed 8/16-bit GPU writes, but not row padding or holes
        // between render targets. Rectangular Morton addressing is reversible.
        internal static bool SurfaceWriteOverlapsWord(in SurfaceWrite write, uint address)
        {
            if (address >= write.End || (ulong)address + 4 <= write.Start) return false;
            Surface surface = write.Target;
            if (surface.Pitch != 0)
            {
                uint first = surface.Address + surface.Y * surface.Pitch + surface.X * surface.Bytes;
                uint rowBytes = write.Width * surface.Bytes;
                if (address < first) return (ulong)address + 4 > first;
                uint offset = address - first;
                uint row = offset / surface.Pitch, column = offset % surface.Pitch;
                return row < write.Height && (column < rowBytes ||
                    (row + 1 < write.Height && (ulong)column + 4 > surface.Pitch));
            }
            for (uint offset = 0; offset < 4; offset += surface.Bytes)
            {
                uint physical = address + offset;
                if (physical < surface.Address) continue;
                uint index = (physical - surface.Address) / surface.Bytes;
                if (index >= (1u << (int)(surface.LogWidth + surface.LogHeight))) continue;
                uint x = 0, y = 0;
                int bit = 0;
                for (int i = 0; i < surface.LogWidth || i < surface.LogHeight; i++)
                {
                    if (i < surface.LogWidth) x |= ((index >> bit++) & 1) << i;
                    if (i < surface.LogHeight) y |= ((index >> bit++) & 1) << i;
                }
                if (x >= surface.X && x - surface.X < write.Width && y >= surface.Y && y - surface.Y < write.Height) return true;
            }
            return false;
        }
        private bool PendingSurfaceWrite(uint address)
        {
            for (int slot = 0; slot <= SurfaceSlots; slot++)
            {
                int count = surfaceWriteCounts[slot];
                if (count == 0 || address >= surfaceWriteMax[slot] || (ulong)address + 4 <= surfaceWriteMin[slot]) continue;
                int start = slot * SurfaceWriteCapacity;
                for (int i = 0; i < count; i++)
                    if (SurfaceWriteOverlapsWord(in surfaceWrites[start + i], address)) return true;
            }
            return false;
        }
        internal uint KelvinZPassCount => kelvinZPassCount;
        internal int SurfaceTransferCount => Volatile.Read(ref surfaceTransferCount);
        internal ReadOnlySpan<SurfaceTransfer> SurfaceTransfers => surfaceTransfers.AsSpan(0, surfaceTransferCount);
        internal RAM SharedRAM => ram;
        internal void SurfaceWriteback(uint address, int length)
        {
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(address, length, true);
            PX86.XBOXEmulator.CPU.JITx86_x86ia32.InvalidateRange(address, length, hostWrite: false);
        }

        private void ResetSurface()
        {
            kelvinSurface = default;
            surfaceTransferCount = submittedSurfaceCount = 0;
            ResetBatches();
            SurfaceBlocked = false;
            SurfaceBarrierMethod = 0;
            Array.Clear(surfaceWriteCounts);
            Array.Clear(surfaceWriteMax);
            kelvinDrawWords = 0;
            drawConstantsOffset = drawProgramOffset = -1;
            ResetBlit();
        }

        private int BindSurfaceDMA(uint handle, uint channel, out uint instance)
        {
            instance = 0;
            if (!LookupObject(handle, channel, out uint context) || (context & 0x30000) is not (0 or 0x10000)) return -2;
            instance = (context & 0xFFFF) << 4;
            return 0;
        }

        // End is exclusive. Check the DMA limit as well as installed guest RAM.
        private int SurfaceAddress(uint instance, uint offset, ulong end, bool write, out uint address)
        {
            address = 0;
            if (instance > 0xFFFF0 || end == 0) return -2;
            uint flags = pramin[instance / 4], limit = pramin[instance / 4 + 1], frame = pramin[instance / 4 + 2];
            uint type = flags & 0xFFF;
            if ((flags & 0x30000) is 0x10000 or 0x30000 || (flags & 0x3000) == 0x1000 ||
                (write ? type is not (3 or 0x3D) : type is not (2 or 0x3D))) return -2;
            ulong start = (frame & 0xFFFFF000) | (flags >> 20);
            if ((ulong)offset + end > (ulong)limit + 1 || start + offset + end > RAM.SIZE_RAM) return -2;
            address = (uint)start + offset;
            return 0;
        }

        internal static uint SurfaceSwizzle(uint x, uint y, uint logWidth, uint logHeight)
        {
            uint address = 0;
            int bit = 0;
            for (int i = 0; i < logWidth || i < logHeight; i++)
            {
                if (i < logWidth) address |= ((x >> i) & 1) << bit++;
                if (i < logHeight) address |= ((y >> i) & 1) << bit++;
            }
            return address;
        }

        internal static int SurfaceRange(in Surface surface, uint width, uint height, out uint start, out uint length)
        {
            start = length = 0;
            if (width == 0 || height == 0 || surface.Bytes is not (1 or 2 or 4) ||
                (surface.Address & (surface.Bytes - 1)) != 0) return -2;
            ulong first, last;
            if (surface.Pitch != 0)
            {
                if ((surface.Pitch & (surface.Bytes - 1)) != 0 || ((ulong)surface.X + width) * surface.Bytes > surface.Pitch) return -2;
                first = (ulong)surface.Address + (ulong)surface.Y * surface.Pitch + (ulong)surface.X * surface.Bytes;
                last = first + (ulong)(height - 1) * surface.Pitch + (ulong)width * surface.Bytes;
            }
            else
            {
                if (surface.LogWidth > 12 || surface.LogHeight > 12 ||
                    (ulong)surface.X + width > (1u << (int)surface.LogWidth) ||
                    (ulong)surface.Y + height > (1u << (int)surface.LogHeight)) return -2;
                first = (ulong)surface.Address + (ulong)SurfaceSwizzle(surface.X, surface.Y, surface.LogWidth, surface.LogHeight) * surface.Bytes;
                last = (ulong)surface.Address + ((ulong)SurfaceSwizzle(surface.X + width - 1, surface.Y + height - 1, surface.LogWidth, surface.LogHeight) + 1) * surface.Bytes;
            }
            if (last > RAM.SIZE_RAM || last <= first) return -2;
            start = (uint)first & ~3u;
            length = (((uint)last + 3) & ~3u) - start;
            return 0;
        }

        private int BuildSurface(uint instance, uint offset, uint pitch, uint bytes, uint logWidth, uint logHeight,
            uint x, uint y, uint width, uint height, bool write, out Surface surface)
        {
            surface = new Surface { Pitch = pitch, Bytes = bytes, LogWidth = logWidth, LogHeight = logHeight, X = x, Y = y };
            if (SurfaceRange(in surface, width, height, out uint start, out uint length) < 0) return -2;
            // The aligned buffer copy may include neighboring bytes, but the
            // DMA limit applies to the actual last pixel, not padding.
            ulong end = pitch == 0
                ? ((ulong)SurfaceSwizzle(x + width - 1, y + height - 1, logWidth, logHeight) + 1) * bytes
                : ((ulong)y + height - 1) * pitch + ((ulong)x + width) * bytes;
            if (SurfaceAddress(instance, offset, end, write, out surface.Address) < 0) return -2;
            return SurfaceRange(in surface, width, height, out start, out length);
        }

        // Formats are encoded in the hardware's native little-endian storage
        // format; clear values are already packed by the guest.
        internal static int ColorClearMask(uint format, uint channels, out uint bytes, out uint mask, out uint forcedMask, out uint forcedValue)
        {
            bytes = mask = forcedMask = forcedValue = 0;
            uint r = 0, g = 0, b = 0, a = 0;
            switch (format)
            {
                case 1: case 2:
                    bytes = 2; r = 0x7C00; g = 0x03E0; b = 0x001F;
                    forcedMask = 0x8000; forcedValue = format == 2 ? 0x8000u : 0; break;
                case 3:
                    bytes = 2; r = 0xF800; g = 0x07E0; b = 0x001F; break;
                case 4: case 5:
                    bytes = 4; r = 0x00FF0000; g = 0x0000FF00; b = 0x000000FF;
                    forcedMask = 0xFF000000; forcedValue = format == 5 ? 0xFF000000u : 0; break;
                case 6: case 7:
                    bytes = 4; r = 0x00FF0000; g = 0x0000FF00; b = 0x000000FF; a = 0x7F000000;
                    forcedMask = 0x80000000; forcedValue = format == 7 ? 0x80000000u : 0; break;
                case 8:
                    bytes = 4; r = 0x00FF0000; g = 0x0000FF00; b = 0x000000FF; a = 0xFF000000; break;
                case 9: bytes = 1; b = 0xFF; break;
                case 10: bytes = 2; g = 0xFF00; b = 0x00FF; break;
                default: return -2;
            }
            if ((channels & 0x10) != 0) mask |= r;
            if ((channels & 0x20) != 0) mask |= g;
            if ((channels & 0x40) != 0) mask |= b;
            if ((channels & 0x80) != 0) mask |= a;
            if (mask == 0) forcedMask = forcedValue = 0;
            return 0;
        }

        private int BuildClear(bool zeta, uint channels, uint x, uint y, uint width, uint height, out SurfaceTransfer transfer)
        {
            transfer = default;
            uint format = kelvinSurface.Format, layout = (format >> 8) & 15, aa = (format >> 12) & 15;
            if (layout is not (1 or 2) || aa > 2) return -2;
            uint logWidth = (format >> 16) & 255, logHeight = format >> 24;
            if (layout == 1) logWidth = logHeight = 0;
            // 2x mode stores two horizontally adjacent samples; 4x mode is 2x2.
            if (aa != 0) { x *= 2; width *= 2; if (layout == 2) logWidth++; }
            if (aa == 2) { y *= 2; height *= 2; if (layout == 2) logHeight++; }
            uint bytes, mask, value;
            if (zeta)
            {
                switch ((format >> 4) & 15)
                {
                    case 1: bytes = 2; mask = (channels & 1) != 0 ? 0xFFFFu : 0; break;
                    case 2: bytes = 4; mask = ((channels & 1) != 0 ? 0xFFFFFF00u : 0) | ((channels & 2) != 0 ? 0xFFu : 0); break;
                    default: return -2;
                }
                value = graphContext[0x1A88 / 4];
            }
            else
            {
                if (ColorClearMask(format & 15, channels, out bytes, out mask, out uint forcedMask, out uint forcedValue) < 0) return -2;
                value = (graphContext[0x186C / 4] & ~forcedMask) | forcedValue;
                mask |= forcedMask;
            }
            if (mask == 0) return 0;
            uint pitch = layout == 1 ? (zeta ? kelvinSurface.Pitch >> 16 : kelvinSurface.Pitch & 0xFFFF) : 0;
            if (layout == 1 && pitch == 0) return -2;
            if (!(zeta ? kelvinSurface.ZetaBound : kelvinSurface.ColorBound)) return -2;
            if (BuildSurface(zeta ? kelvinSurface.ZetaDMA : kelvinSurface.ColorDMA,
                zeta ? kelvinSurface.ZetaOffset : kelvinSurface.ColorOffset,
                pitch, bytes, logWidth, logHeight, x, y, width, height, true, out Surface destination) < 0) return -2;
            transfer = new SurfaceTransfer { Width = width, Height = height, Mask = mask, Value = value,
                Alpha = zeta ? (format >> 4) & 15 : 0x100u | (format & 15), Destination = destination };
            return 0;
        }

        private int ClearSurface(uint channels)
        {
            if ((channels & ~0xF3u) != 0) return -2;
            if (channels == 0) return 0;
            if (surfaceTransferCount > surfaceTransfers.Length - 2) return 1;
            uint horizontal = graphContext[0x1864 / 4], vertical = graphContext[0x1868 / 4];
            uint x = horizontal & 0xFFF, y = vertical & 0xFFF, right = (horizontal >> 16) & 0xFFF, bottom = (vertical >> 16) & 0xFFF;
            uint clipX = kelvinSurface.ClipHorizontal & 0xFFFF, clipY = kelvinSurface.ClipVertical & 0xFFFF;
            uint clipWidth = kelvinSurface.ClipHorizontal >> 16, clipHeight = kelvinSurface.ClipVertical >> 16;
            if (right < x || bottom < y || clipWidth == 0 || clipHeight == 0) return 0;
            x = Math.Max(x, clipX); y = Math.Max(y, clipY);
            right = Math.Min(right, clipX + clipWidth - 1); bottom = Math.Min(bottom, clipY + clipHeight - 1);
            if (right < x || bottom < y) return 0;
            uint width = right - x + 1, height = bottom - y + 1;
            SurfaceTransfer color = default, zeta = default;
            if ((channels & 0xF0) != 0 && BuildClear(false, channels, x, y, width, height, out color) < 0) return -2;
            if ((channels & 3) != 0 && BuildClear(true, channels, x, y, width, height, out zeta) < 0) return -2;
            // Validate both surfaces before enqueuing either. Retrying a full
            // batch must never duplicate one half of a combined clear.
            if (color.Width != 0) EnqueueSurfaceTransfer(color);
            if (zeta.Width != 0) EnqueueSurfaceTransfer(zeta);
            return 0;
        }

        // Decoded batch ring between the console (decode, handoff,
        // publication) and the Vulkan worker (record, submit, retire). Every
        // guest-visible consequence of GPU work (sample counts, notifiers, DMA
        // writes, instruction invalidation) is published only by the console
        // thread at points fixed in guest time: a guest barrier, an ordered
        // semaphore/report, or a full ring. When the GPU is behind, the
        // console waits for it there instead of letting guest time pass, so
        // guest-observable NV2A progress never follows host GPU speed.
        internal sealed class DecodedBatch
        {
            internal SurfaceTransfer[] Transfers;
            internal uint[] Draw;
            internal DecodedBatch(bool storage)
            {
                Transfers = storage ? new SurfaceTransfer[SurfaceTransferCapacity] : [];
                Draw = storage ? NewDrawData() : [];
            }
            // Where the worker starts: an open part may have run the packets before it.
            internal int FirstTransfer, FirstWord;
            internal readonly SurfaceWrite[] Writes = new SurfaceWrite[SurfaceWriteCapacity];
            internal int TransferCount, DrawWords, WriteCount;
            internal uint ZPassCount, Samples;
            internal bool ResetSamples;
            internal ulong Sequence, Due;
            internal bool Watched; // the guest read a page this batch releases
            internal bool ReleasesDone; // releases written at the modeled completion
            internal List<(ulong Due, List<(uint Address, uint Value)> Releases)> Segments = new(64);
            // Observed render targets this batch writes: resolved at its end.
            internal List<(uint Start, uint End)> ObservedWrites = new(16);
            internal int SegmentsDone;
            internal int ReportCount;
            internal List<uint> ReportTargets = new(16);
            // 0 free, 1 decoded (worker owns), 2 submitted, 3 GPU retired, 4 discarded by Stop.
            internal int State;
            internal readonly List<(uint Start, uint End)> Writeback = new(64);
            internal List<(uint Address, uint Value)> Releases = new(64);
            internal readonly List<(uint Address, uint A, uint B, uint C, uint D)> Reports = new(16);
            internal ReadOnlySpan<SurfaceTransfer> TransferSpan => Transfers.AsSpan(FirstTransfer, TransferCount - FirstTransfer);
            internal ReadOnlySpan<uint> DrawSpan => Draw.AsSpan(0, DrawWords);
            internal ReadOnlySpan<SurfaceWrite> WriteSpan => Writes.AsSpan(0, WriteCount);
        }
        internal readonly DecodedBatch[] Batches = CreateBatches();
        private static DecodedBatch[] CreateBatches()
        {
            var batches = new DecodedBatch[SurfaceSlots];
            for (int i = 0; i < batches.Length; i++) batches[i] = new DecodedBatch(storage: true);
            return batches;
        }
        // The front of the open batch, for the worker to run while the host GPU
        // is short of work. Packets are only appended, so it reads them in place.
        // Handoff, completion times and publication belong to the whole batch.
        // Cuts are guest-time points; whether the worker takes one is not guest-visible.
        // State: 0 free, 1 offered, 2 taken by the worker, 5 being changed.
        internal readonly DecodedBatch OpenPart = new(storage: false);
        internal ulong RanSequence; // worker: batch that ran a part, and how far
        internal int RanTransfers, RanWords;
        private const int CutTransfers = 64, CutIdleSlices = 32;
        private int cutTransfers, cutWords, cutWrites, cutSeen, cutIdle;
        private bool cutWaiting;
        private void ClearCuts()
        {
            cutTransfers = cutWords = cutWrites = cutSeen = cutIdle = 0;
            cutWaiting = false;
        }
        // Returns true when the worker has a new part to run.
        internal bool CutOpenBatch()
        {
            int count = surfaceTransferCount;
            if (count == cutTransfers) return cutWaiting && OfferCut();
            if (count != cutSeen) { cutSeen = count; cutIdle = 0; }
            else cutIdle++;
            if (count - cutTransfers < CutTransfers && cutIdle < CutIdleSlices) return cutWaiting && OfferCut();
            // Never inside an occlusion query, nor between a clear and its draw.
            ref readonly SurfaceTransfer last = ref surfaceTransfers[count - 1];
            if (last.Operation == 0 || last.Operation == 4 && kelvinDrawData[(int)last.Mask + 9] != 0) return cutWaiting && OfferCut();
            lock (fifoLock)
            {
                cutTransfers = count;
                cutWords = kelvinDrawWords;
                cutWrites = surfaceWriteCounts[SurfaceSlots];
                // Later draws refer to nothing before the cut.
                drawConstantsOffset = drawProgramOffset = -1;
                Array.Clear(largeSnapshots);
            }
            return OfferCut();
        }
        private bool OfferCut()
        {
            cutWaiting = true;
            DecodedBatch part = OpenPart;
            if (Interlocked.CompareExchange(ref part.State, 5, 1) != 1 &&
                Interlocked.CompareExchange(ref part.State, 5, 0) != 0) return false;
            part.Transfers = surfaceTransfers; part.TransferCount = cutTransfers;
            part.Draw = kelvinDrawData; part.DrawWords = cutWords;
            Array.Copy(surfaceWrites, SurfaceSlots * SurfaceWriteCapacity, part.Writes, 0, cutWrites);
            part.WriteCount = cutWrites;
            part.ZPassCount = kelvinZPassCount;
            part.Sequence = HandoffSequence + 1;
            Volatile.Write(ref part.State, 1);
            cutWaiting = false;
            return true;
        }
        private int batchHandoff, batchPublish;
        internal int BatchExecute; // worker-owned position
        internal ulong HandoffSequence { get; private set; }
        internal bool SurfaceWorkOutstanding { get { lock (fifoLock) return SurfaceWorkPending; } }
        internal bool DMAWritePending => Volatile.Read(ref dmaWords) != 0;
        // Pages of render targets the guest has read (a deferred result it observed).
        private readonly byte[] observedSurfacePages = new byte[PX86.XBOXEmulator.Memory.RAM.SIZE_RAM >> 12];
        private List<(uint Start, uint End)> observedWrites = new(16);
        internal void ObserveSurfacePage(uint address) =>
            observedSurfacePages[(address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12] = 1;
        // A page of the range was observed. Pages it shares with a deferred
        // result of another surface stay deferred (TrackGpuResult).
        private bool ObservedSurface(uint start, uint length)
        {
            uint first = start >> 12, last = (uint)Math.Min(((ulong)start + length - 1) >> 12, (ulong)(observedSurfacePages.Length - 1));
            for (uint page = first; page <= last; page++)
                if (observedSurfacePages[page] != 0) return true;
            return false;
        }
        internal DecodedBatch? OldestBatch => Volatile.Read(ref Batches[batchPublish].State) != 0 ? Batches[batchPublish] : null;

        // Console: pass the decoded packets to the worker by swapping storage.
        // Returns 1 when the ring is full; the caller retires the oldest batch.
        internal int HandOffBatch()
        {
            lock (fifoLock)
            {
                if (surfaceTransferCount == 0)
                {
                    // Releases with no later GPU work belong to the newest
                    // batch; with nothing outstanding they happen now.
                    if (pendingReleases.Count == 0) return 0;
                    if (submittedSurfaceCount == 0)
                    {
                        WriteReleases(pendingReleases);
                        PublishGpuResults(HandoffSequence + 1);
                        ScheduleFIFO();
                        return 0;
                    }
                    DecodedBatch newest = Batches[(batchHandoff + SurfaceSlots - 1) % SurfaceSlots];
                    foreach (var (address, _) in pendingReleases)
                    {
                        uint page = (address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12;
                        if (gpuResultSequence[page] != HandoffSequence + 1) continue;
                        gpuResultSequence[page] = newest.Sequence;
                        gpuResultRanges.Add((page, page, newest.Sequence));
                    }
                    // Its work already completed in guest time: visible now.
                    if (newest.ReleasesDone) WriteReleases(pendingReleases);
                    else { newest.Releases.AddRange(pendingReleases); pendingReleases.Clear(); }
                    return 0;
                }
                int index = batchHandoff;
                DecodedBatch batch = Batches[index];
                if (Volatile.Read(ref batch.State) != 0) return 1;
                batch.Releases.Clear();
                (pendingReleases, batch.Releases) = (batch.Releases, pendingReleases);
                (surfaceTransfers, batch.Transfers) = (batch.Transfers, surfaceTransfers);
                (kelvinDrawData, batch.Draw) = (batch.Draw, kelvinDrawData);
                batch.TransferCount = surfaceTransferCount;
                batch.DrawWords = kelvinDrawWords;
                batch.ZPassCount = kelvinZPassCount;
                int count = surfaceWriteCounts[SurfaceSlots];
                Array.Copy(surfaceWrites, SurfaceSlots * SurfaceWriteCapacity, batch.Writes, 0, count);
                batch.WriteCount = count;
                // The batch keeps its targets in the FIFO overlap check until published.
                Array.Copy(surfaceWrites, SurfaceSlots * SurfaceWriteCapacity, surfaceWrites, index * SurfaceWriteCapacity, count);
                surfaceWriteCounts[index] = count;
                surfaceWriteMin[index] = surfaceWriteMin[SurfaceSlots];
                surfaceWriteMax[index] = surfaceWriteMax[SurfaceSlots];
                submittedSurfaceCount++;
                surfaceTransferCount = 0;
                surfaceWriteCounts[SurfaceSlots] = 0;
                surfaceWriteMax[SurfaceSlots] = 0;
                kelvinDrawWords = 0;
                drawConstantsOffset = drawProgramOffset = -1;
                ClearCuts();
                batch.FirstTransfer = batch.FirstWord = 0;
                batch.Samples = 0; batch.ResetSamples = false; batch.Writeback.Clear(); batch.Watched = false;
                batch.Reports.Clear(); batch.ReportCount = reportCount; reportCount = 0;
                batch.ReportTargets.Clear(); (openReports, batch.ReportTargets) = (batch.ReportTargets, openReports);
                batch.Sequence = ++HandoffSequence;
                // The batch takes its fence segments; their time is already charged.
                RecycleSegments(batch.Segments);
                (openSegments, batch.Segments) = (batch.Segments, openSegments);
                batch.SegmentsDone = openSegmentsDone; openSegmentsDone = 0;
                batch.ObservedWrites.Clear();
                (observedWrites, batch.ObservedWrites) = (batch.ObservedWrites, observedWrites);
                int unsegmented = batch.TransferCount - segmentTransferStart;
                segmentTransferStart = 0; openVertexSources = false;
                batch.Due = lastDue = batch.Segments.Count != 0 && unsegmented == 0 ? Math.Max(GuestCycles, lastDue) :
                    Math.Max(GuestCycles, lastDue) + BatchCycles + (ulong)unsegmented * TransferCycles;
                batch.ReleasesDone = false;
                if (releaseScanDue > batch.Due) releaseScanDue = batch.Due;
                Volatile.Write(ref batch.State, 1);
                batchHandoff = (index + 1) % SurfaceSlots;
                if (graphNotifySubmissionPending) PublishGraphMethodTrap();
                ScheduleFIFO();
                return 0;
            }
        }

        // Console: publish the oldest batch, which the worker has retired
        // (state 3) or Stop discarded (state 4).
        internal void PublishOldestBatch()
        {
            int index = batchPublish;
            DecodedBatch batch = Batches[index];
            if (Volatile.Read(ref batch.State) == 3)
                foreach (var (start, end) in batch.Writeback) SurfaceWriteback(start, (int)(end - start));
            lock (fifoLock)
            {
                if (batch.State == 3)
                {
                    if (batch.ResetSamples) kelvinZPassCount = 0;
                    kelvinZPassCount += batch.Samples;
                }
                if (batch.State == 3 && batch.Reports.Count != 0)
                {
                    fixed (byte* memory = ram.MainRAM)
                        foreach (var (address, a, b, c, d) in batch.Reports)
                        {
                            uint* record = (uint*)(memory + address);
                            record[0] = a; record[1] = b; record[2] = c; record[3] = d;
                        }
                    if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) foreach (var report in batch.Reports) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(report.Address, 16, true);
                    foreach (var report in batch.Reports) ram.NotifyDMAWrite(report.Address, 16);
                }
                batch.Reports.Clear();
                ClearDueReports(batch);
                WriteAllSegments(batch.Segments, ref batch.SegmentsDone);
                RecycleSegments(batch.Segments); batch.SegmentsDone = 0;
                WriteReleases(batch.Releases);
                surfaceWriteCounts[index] = 0;
                submittedSurfaceCount--;
                PublishGpuResults(batch.Sequence);
                PublishGpuSources(batch.Sequence);
                Volatile.Write(ref batch.State, 0);
                batchPublish = (index + 1) % SurfaceSlots;
                releaseScanDue = 0; // a blocking report batch may have been published
                CompleteNotifier();
                ScheduleFIFO();
            }
            PublishDMAWrites();
        }

        // Draw data takes RAM only where a game writes it: zero pages, and pinned, since a
        // compaction that moved the array would write all of them.
        private static uint[] NewDrawData()
        {
            uint[] data = GC.AllocateUninitializedArray<uint>(DrawDataWords, pinned: true);
            ReleaseDrawData(data);
            return data;
        }
        private static void ReleaseDrawData(uint[] data)
        {
            fixed (uint* start = data) PageRelease.Clear(start, (nuint)data.Length * sizeof(uint));
        }

        // The game closed: the pages its draw data filled (up to 112 MB) go.
        internal void ReleaseBatches()
        {
            foreach (DecodedBatch batch in Batches) ReleaseDrawData(batch.Draw);
            ReleaseDrawData(kelvinDrawData);
        }

        private void ResetBatches()
        {
            foreach (DecodedBatch batch in Batches) { batch.State = 0; batch.TransferCount = batch.DrawWords = batch.WriteCount = 0; batch.Writeback.Clear(); batch.Releases.Clear(); batch.Reports.Clear(); ClearDueReports(batch); RecycleSegments(batch.Segments); batch.SegmentsDone = 0; }
            RecycleSegments(openSegments); openSegmentsDone = segmentTransferStart = 0;
            reportCount = 0; openReports.Clear();
            pendingReleases.Clear();
            batchHandoff = batchPublish = BatchExecute = 0;
            HandoffSequence = 0;
            ClearCuts();
            OpenPart.State = 0; RanSequence = 0;
            lastDue = 0; GuestCycles = 0; releaseScanDue = ulong.MaxValue; openVertexSources = false;
            foreach (DecodedBatch batch in Batches) batch.ObservedWrites.Clear();
            observedWrites.Clear();
            PublishGpuResults(ulong.MaxValue);
            PublishGpuSources(ulong.MaxValue);
            Array.Clear(gpuSourceRecent);
            Array.Clear(refilledSourcePages);
        }

        // Console has stopped. No completion, report or notifier is generated
        // for packets that were never submitted to Vulkan.
        internal void DiscardPendingSurfaceTransfers()
        {
            lock (fifoLock)
            {
                surfaceTransferCount = 0; reportCount = 0; openReports.Clear();
                ClearCuts();
                OpenPart.State = 0; RanSequence = 0;
                pendingReleases.Clear();
                RecycleSegments(openSegments); openSegmentsDone = segmentTransferStart = 0;
                surfaceWriteCounts[SurfaceSlots] = 0;
                surfaceWriteMax[SurfaceSlots] = 0;
                kelvinDrawWords = 0;
                drawConstantsOffset = drawProgramOffset = -1;
            }
        }

        // Headless hardware tests consume the staged batch synchronously.
        internal void CompleteSurfaceTransfers()
        {
            lock (fifoLock)
            {
                surfaceTransferCount = 0; reportCount = 0; openReports.Clear();
                ClearCuts();
                WriteAllSegments(openSegments, ref openSegmentsDone);
                RecycleSegments(openSegments); openSegmentsDone = segmentTransferStart = 0;
                WriteReleases(pendingReleases);
                PublishGpuResults(ulong.MaxValue);
                PublishGpuSources(ulong.MaxValue);
                surfaceWriteCounts[SurfaceSlots] = 0;
                surfaceWriteMax[SurfaceSlots] = 0;
                kelvinDrawWords = 0;
                drawConstantsOffset = drawProgramOffset = -1;
                if (graphNotifySubmissionPending) PublishGraphMethodTrap();
                CompleteNotifier();
                ScheduleFIFO();
            }
        }

        private int KelvinSurfaceMethod(uint method, uint data, uint channel)
        {
            switch (method)
            {
                case 0x200: kelvinSurface.ClipHorizontal = data; return 0;
                case 0x204: kelvinSurface.ClipVertical = data; return 0;
                case 0x208: kelvinSurface.Format = data; return 0;
                case 0x20C: kelvinSurface.Pitch = data; return 0;
                case 0x210: kelvinSurface.ColorOffset = data & 0x0FFFFFFF; return 0;
                case 0x214: kelvinSurface.ZetaOffset = data & 0x0FFFFFFF; return 0;
                case 0x1D8C: graphContext[0x1A88 / 4] = data; return 0;
                case 0x1D90: graphContext[0x186C / 4] = data; return 0;
                case 0x1D94: return ClearSurface(data);
                default: return -2;
            }
        }
    }
}
