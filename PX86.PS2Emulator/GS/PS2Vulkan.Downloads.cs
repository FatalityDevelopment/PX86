using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using PX86.PS2Emulator.Debugger;
using PX86.PS2Emulator.Memory;
using JitEE = PX86.PS2Emulator.EE.JITx86.Instructions.EE;
using MapEntry = PX86.PS2Emulator.Memory.TLB.MapEntry;

namespace PX86.PS2Emulator.GS
{
    // ==================================================================================
    //  Local->host transfers (TRXDIR = 1, drained by the VIF1 DMA) through the front queue.
    //
    //  The TRXDIR write and the drain are ordinary records: the worker reads the picture back
    //  at their place in the stream. It does not wait for the GPU: the drain's record leaves a
    //  plan of the copy out of the readback buffer (DownloadPlan). The emulation thread goes
    //  on too; it keeps the count of quadwords the transfer still holds, which is all the EE can
    //  see of it (VIF1 STAT.FQC), and guards the destination: its pages take the EE's rare
    //  memory path (RAM_TYPE_DOWNLOAD) and every device transfer tests the range
    //  (MemoryWatches.DmaActive). The first access to it, whoever makes it, waits for the
    //  record and the GPU and puts the bytes in RAM before it goes on, so no access sees anything other
    //  than what the transfer leaves there. Guest timing does not depend on any of it.
    //
    //  A drain that is no plain copy of rows, or one still unread when the readback buffer is
    //  wanted for the next transfer, goes through a staging buffer of ours instead.
    //
    //  Everything here but the plans and the staging copy runs on the emulation thread.
    // ==================================================================================
    internal unsafe partial class PS2Vulkan
    {
        private const int DownloadSlots = 4;
        private const int DownloadSlotBytes = 1 << 20;

        private struct QueuedDownload
        {
            public uint Offset, Bytes;       // in EE main RAM
            public long End;                 // the queue position past its record
            public int Slot;                 // its staging buffer
        }

        // Oldest first; their destinations never overlap.
        private static readonly QueuedDownload* queuedDownloads =
            (QueuedDownload*)NativeMemory.AllocZeroed(DownloadSlots, (nuint)sizeof(QueuedDownload));
        private static int queuedDownloadCount;
        private static int nextDownloadSlot;
        private static readonly byte* downloadStaging =
            (byte*)NativeMemory.AlignedAlloc(DownloadSlots * DownloadSlotBytes, 64);
        private static PS2Vulkan downloadOwner;

        // The copy that puts a drain's bytes in place: rows of the readback buffer, then zeros.
        // The worker makes it. Whoever takes it (PlanReady -> PlanTaken) carries it out: the
        // emulation thread into RAM, or the worker into staging before it reuses the buffer.
        private struct DownloadPlan
        {
            public uint* Source;
            public uint RowWords, PitchWords, Rows, ZeroWords;
            public int State;
        }

        private const int PlanNone = 0, PlanReady = 1, PlanTaken = 2;       // None: the bytes are in staging
        private static readonly DownloadPlan* downloadPlans =
            (DownloadPlan*)NativeMemory.AllocZeroed(DownloadSlots, (nuint)sizeof(DownloadPlan));

        // The EE runs compiled code: its accesses all pass the page tables (Program.LoadSettings).
        internal static bool DownloadsMayWait = true;

        // A queued TRXDIR = 1: the quadwords its transfer still holds, and how far the queue is
        // known to hold no other TRXDIR since. Valid until something needs the real state.
        private bool downloadCounted;
        private uint downloadQwordsLeft;
        private long downloadCountedTail;

        internal static bool DownloadsQueued => queuedDownloadCount != 0;

        // ---- the TRXDIR write ----

        // The transfer registers written by a stretch of the queue: the last BITBLTBUF and
        // TRXREG, and whether TRXDIR is among them.
        private struct TransferWrites
        {
            public bool Blt, Reg, Dir;
            public ulong BltValue, RegValue;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Note(uint reg, ulong value)
            {
                switch (reg & 0x7F)
                {
                    case 0x50: Blt = true; BltValue = value; break;
                    case 0x52: Reg = true; RegValue = value; break;
                    case 0x53: Dir = true; break;
                }
            }
        }

        // The records from..to (not yet overwritten: only this thread writes the queue).
        private void FindTransferWrites(long from, long to, ref TransferWrites found)
        {
            for (long pos = from; pos < to;)
            {
                FrontRecordHeader* h = (FrontRecordHeader*)(frontQueue + (pos & (FrontQueueBytes - 1)));
                ulong* p = (ulong*)(h + 1);
                switch (h->Kind)
                {
                    case FrontRecord.Ad:
                        for (int i = 0; i < h->A; i++)
                            found.Note((uint)p[i * 2 + 1], p[i * 2]);
                        break;
                    case FrontRecord.Packed:
                    {
                        byte* regs = (byte*)p;
                        ulong* payload = p + 2;
                        for (int first = 0; first < h->B; first++)
                            if ((regs[first] & 0xF) == 0xE)
                                for (int i = first - (int)h->C + (first < (int)h->C ? h->B : 0); i < h->A; i += h->B)
                                    found.Note((uint)payload[i * 2 + 1], payload[i * 2]);
                        break;
                    }
                    case FrontRecord.PackedTags:
                        for (int i = 0; i < h->A;)
                        {
                            ulong lo = p[i * 2], descriptors = p[i * 2 + 1];
                            i++;
                            int nloop = (int)(lo & 0x7FFF), nreg = (int)(lo >> 60);
                            if (nreg == 0) nreg = 16;
                            for (int r = 0; r < nreg; r++)
                                if (((descriptors >> (r * 4)) & 0xF) == 0xE)
                                    for (int l = 0; l < nloop; l++)
                                        found.Note((uint)p[(i + l * nreg + r) * 2 + 1], p[(i + l * nreg + r) * 2]);
                            i += nloop * nreg;
                        }
                        break;
                    case FrontRecord.Register:
                        found.Note((uint)h->A, h->C);
                        break;
                    case FrontRecord.Register128:
                        if ((h->A & 0x7F) == 0xE)
                            found.Note((uint)h->D, h->C);
                        else
                            found.Note((uint)h->A, h->C);
                        break;
                }
                pos += h->Bytes;
            }
        }

        // A run of A+D writes whose one guest-visible register is a TRXDIR = 1 that arms a
        // transfer of whole quadwords: it may be queued like any other (true).
        private bool TryCountDownload(ulong* words, int qwords)
        {
            if (!DownloadsMayWait || !vkEnabled || vkRenderer == null)
                return false;
            int at = -1;
            for (int i = 0; i < qwords; i++)
                if (FrontRegisterIsGuestVisible((uint)words[i * 2 + 1], words[i * 2]))
                {
                    if (at >= 0 || ((uint)words[i * 2 + 1] & 0x7F) != 0x53 || (words[i * 2] & 3) != 1)
                        return false;
                    at = i;
                }
            if (at < 0)
                return false;

            // BITBLTBUF and TRXREG as they will be when the worker gets there: the last write
            // still queued (or in this run), else the register, which nothing queued changes.
            if (*FrontPendingTag != 0)
                FlushPendingTag();
            TransferWrites found = default;
            for (int i = 0; i < at; i++)
                found.Note((uint)words[i * 2 + 1], words[i * 2]);
            if (!found.Blt || !found.Reg)
            {
                TransferWrites queued = default;
                long head = Volatile.Read(ref frontQueueIndex[8]);
                long recent = Math.Max(head, frontQueueIndex[FrontCellRecent]);
                FindTransferWrites(recent, frontQueueIndex[0], ref queued);
                if (recent > head && !((found.Blt || queued.Blt) && (found.Reg || queued.Reg)))
                {
                    TransferWrites older = default;
                    FindTransferWrites(head, recent, ref older);
                    if (!queued.Blt) { queued.Blt = older.Blt; queued.BltValue = older.BltValue; }
                    if (!queued.Reg) { queued.Reg = older.Reg; queued.RegValue = older.RegValue; }
                }
                if (!found.Blt) { found.Blt = queued.Blt; found.BltValue = queued.BltValue; }
                if (!found.Reg) { found.Reg = queued.Reg; found.RegValue = queued.RegValue; }
            }
            ulong blt = found.Blt ? found.BltValue : bitbltbuf;
            ulong reg = found.Reg ? found.RegValue : trxreg;

            ulong bits = (reg & 0xFFF) * ((reg >> 32) & 0xFFF) * TransferBitsPerPixel((uint)(blt >> 24) & 0x3F);
            if (bits == 0 || (bits & 127) != 0 || bits > DownloadSlotBytes * 8ul || ((blt >> 16) & 0x3F) == 0)
                return false;
            downloadCounted = true;
            downloadQwordsLeft = (uint)(bits >> 7);
            return true;
        }

        // ---- the drain ----

        // The drain of qwords into EE main RAM as a record, its destination guarded. False when
        // it has to run now.
        internal bool TryQueueDownload(uint offset, uint qwords)
        {
            uint bytes = qwords << 4;
            if (!QueueFront || !downloadCounted || !DownloadsMayWait || MemoryWatches.Watching ||
                bytes == 0 || bytes > DownloadSlotBytes || offset + bytes > RAM.SIZE_EE || eeCpu?.tlb?.table == null)
                return false;
            for (int i = 0; i < queuedDownloadCount; i++)
                if (offset < queuedDownloads[i].Offset + queuedDownloads[i].Bytes && queuedDownloads[i].Offset < offset + bytes)
                {
                    FinishDownloads(i + 1);
                    break;
                }
            if (queuedDownloadCount == DownloadSlots)
                FinishDownloads(1);

            downloadOwner = this;
            int slot = nextDownloadSlot;
            nextDownloadSlot = (slot + 1) % DownloadSlots;
            QueueSimple(FrontRecord.Download, (int)qwords, (ulong)(downloadStaging + slot * DownloadSlotBytes));
            downloadQwordsLeft -= Math.Min(downloadQwordsLeft, qwords);
            queuedDownloads[queuedDownloadCount++] = new QueuedDownload
            {
                Offset = offset, Bytes = bytes, End = frontQueueIndex[0], Slot = slot
            };
            GuardDownloads();
            return true;
        }

        // the drain, on the worker

        // The whole transfer in one drain, its rows whole words of the readback: a plan, and
        // the transfer is over. False when the drain has to be read out here.
        private bool TryPlanDownload(uint* dest, uint words)
        {
            DownloadPlan* plan = downloadPlans + ((byte*)dest - downloadStaging) / DownloadSlotBytes;
            if (trxDownloadStream != null)
            {
                uint take = Math.Min(words, trxDownloadWords - trxDownloadPos);
                plan->Source = trxDownloadStream + trxDownloadPos;
                plan->RowWords = plan->PitchWords = take;
                plan->Rows = 1;
                plan->ZeroWords = words - take;
                trxDownloadPos += take;
                if (trxDownloadPos >= trxDownloadWords)
                {
                    trxDownloadStream = null;
                    trxReadActive = false;
                    trxReadBitCount = 0;
                    trxdir = 3;
                }
            }
            else
            {
                uint bits = TransferBitsPerPixel(trxSrcPsm);
                uint firstBit = trxSrcX * bits, rowBits = trxWidth * bits, pitchBits = trxDownloadImageWidth * bits;
                if (trxDownloadImage == null || !trxReadActive || trxReadBitCount != 0 ||
                    trxReadX != trxSrcX || trxReadY != trxSrcY || bits == 24 ||
                    ((firstBit | rowBits | pitchBits) & 31) != 0 ||
                    trxSrcX + trxWidth > 2048 || trxSrcY + trxHeight > 2048 ||
                    (ulong)(rowBits >> 5) * trxHeight != words ||
                    (ulong)(trxSrcY + trxHeight - 1) * (pitchBits >> 5) + ((firstBit + rowBits) >> 5) > trxDownloadWords)
                    return false;
                plan->Source = trxDownloadImage + trxSrcY * (pitchBits >> 5) + (firstBit >> 5);
                plan->RowWords = rowBits >> 5;
                plan->PitchWords = pitchBits >> 5;
                plan->Rows = trxHeight;
                plan->ZeroWords = 0;
                trxReadY = trxSrcY + trxHeight;
                trxReadActive = false;
                trxDownloadImage = null;
                trxdir = 3;
            }
            Volatile.Write(ref plan->State, PlanReady);
            return true;
        }

        private static void CopyPlanned(Vulkan.VkHardwareRenderer renderer, DownloadPlan* plan, byte* dest)
        {
            renderer.WaitForDownload();
            uint rowBytes = plan->RowWords * 4;
            uint* source = plan->Source;
            for (uint row = 0; row < plan->Rows; row++)
            {
                Buffer.MemoryCopy(source, dest, rowBytes, rowBytes);
                source += plan->PitchWords;
                dest += rowBytes;
            }
            NativeMemory.Clear(dest, plan->ZeroWords * 4);
        }

        // On the worker, before it writes the readback buffer again: the drains still to be
        // copied out of it go to staging.
        internal static void StageDownloads(Vulkan.VkHardwareRenderer renderer)
        {
            for (int slot = 0; slot < DownloadSlots; slot++)
            {
                DownloadPlan* plan = downloadPlans + slot;
                if (Interlocked.CompareExchange(ref plan->State, PlanTaken, PlanReady) == PlanReady)
                {
                    CopyPlanned(renderer, plan, downloadStaging + slot * DownloadSlotBytes);
                    Volatile.Write(ref plan->State, PlanNone);
                }
                else
                    while (Volatile.Read(ref plan->State) == PlanTaken)
                        Thread.SpinWait(10);            // the emulation thread is copying it out
            }
        }

        // A drain whose record has run: its bytes into RAM.
        private static void TakeDownload(PS2Vulkan owner, QueuedDownload* d)
        {
            DownloadPlan* plan = downloadPlans + d->Slot;
            byte* dest = (byte*)RAM.EE + d->Offset;
            if (Interlocked.CompareExchange(ref plan->State, PlanTaken, PlanReady) == PlanReady)
            {
                CopyPlanned(owner.vkRenderer, plan, dest);
                Volatile.Write(ref plan->State, PlanNone);
                return;
            }
            while (Volatile.Read(ref plan->State) == PlanTaken)
                Thread.SpinWait(10);                    // the worker is staging it
            Buffer.MemoryCopy(downloadStaging + d->Slot * DownloadSlotBytes, dest, d->Bytes, d->Bytes);
        }

        // The quadwords left, while they are known here: until another TRXDIR is written over a
        // transfer still holding some, or the queue that would show it has gone round.
        private bool DownloadQwordsKnown(out uint qwords)
        {
            qwords = downloadQwordsLeft;
            if (!QueueFront || !downloadCounted)
                return false;
            if (downloadQwordsLeft == 0)
                return true;
            long tail = frontQueueIndex[0];
            if (tail != downloadCountedTail)
            {
                TransferWrites since = default;
                if (tail - downloadCountedTail < FrontQueueBytes)
                    FindTransferWrites(downloadCountedTail, tail, ref since);
                else
                    since.Dir = true;
                if (since.Dir)
                {
                    downloadCounted = false;
                    return false;
                }
                downloadCountedTail = tail;
            }
            return true;
        }

        // ---- the first access ----

        // Puts the bytes of every queued download in RAM (any access to guest memory that does
        // not go by the page tables or the device test calls this first).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void FinishDownloads()
        {
            if (queuedDownloadCount != 0)
                FinishDownloads(queuedDownloadCount);
        }

        // An access of `bytes` at a host address: the downloads up to the one it falls in.
        internal static void TouchDownloads(byte* host, ulong bytes)
        {
            long at = host - (byte*)RAM.EE;
            for (int i = queuedDownloadCount - 1; i >= 0; i--)
                if (at < (long)queuedDownloads[i].Offset + queuedDownloads[i].Bytes && at + (long)bytes > queuedDownloads[i].Offset)
                {
                    FinishDownloads(i + 1);
                    return;
                }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void FinishDownloads(int count)
        {
            PS2Vulkan owner = downloadOwner;
            long end = queuedDownloads[count - 1].End;
            long* head = FrontQueuePositions + 8;
            if (Volatile.Read(ref *head) < end)
            {
                owner.vkRenderer.WakeGpuWorker();
                int spins = 0;
                while (Volatile.Read(ref *head) < end)
                {
                    if (++spins < 64)
                        Thread.SpinWait(20);
                    else
                    {
                        owner.vkRenderer.WakeGpuWorker();
                        Thread.SpinWait(20);
                    }
                }
            }
            MapEntry[] table = owner.eeCpu.tlb.table;
            for (int i = 0; i < count; i++)
            {
                QueuedDownload* d = queuedDownloads + i;
                TakeDownload(owner, d);
                for (uint page = d->Offset >> 12; page <= (d->Offset + d->Bytes - 1) >> 12; page++)
                    foreach (uint mirror in EeRamMirrors)
                    {
                        int entry = (int)(mirror + page);
                        table[entry].ramType = TLB.RAM_TYPE_CACHED;
                        JitEE.FastLoadTable[entry] = JitEE.FastLoadEntryFor(table, entry);
                        JitEE.FastStoreTable[entry] = JitEE.FastStoreEntryFor(table, entry);
                    }
            }
            queuedDownloadCount -= count;
            for (int i = 0; i < queuedDownloadCount; i++)
                queuedDownloads[i] = queuedDownloads[i + count];
            GuardDownloads();
        }

        // The pages main RAM starts at in the EE's address space.
        private static ReadOnlySpan<uint> EeRamMirrors => [0x00000, 0x20000, 0x30000, 0x80000, 0xA0000];

        private static void GuardDownloads()
        {
            uint low = uint.MaxValue, high = 0;
            MapEntry[] table = downloadOwner.eeCpu.tlb.table;
            for (int i = 0; i < queuedDownloadCount; i++)
            {
                QueuedDownload* d = queuedDownloads + i;
                low = Math.Min(low, d->Offset);
                high = Math.Max(high, d->Offset + d->Bytes);
                for (uint page = d->Offset >> 12; page <= (d->Offset + d->Bytes - 1) >> 12; page++)
                    foreach (uint mirror in EeRamMirrors)
                    {
                        int entry = (int)(mirror + page);
                        table[entry].ramType = TLB.RAM_TYPE_DOWNLOAD;
                        JitEE.FastLoadTable[entry] = 0;
                        JitEE.FastStoreTable[entry] = 0;
                    }
            }
            if (queuedDownloadCount == 0)
                MemoryWatches.GuardTransfers(null, null);
            else
                MemoryWatches.GuardTransfers((byte*)RAM.EE + low, (byte*)RAM.EE + high);
        }
    }
}
