using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.GS.Vulkan;
using Vortice.Vulkan;

namespace PX86.PS2Emulator
{
    // ==================================================================================
    //  ALL diagnostics of PX86.PS2Emulator live in this one file. Deleting it strips them:
    //  every line elsewhere that reaches into it ends in `// DIAG`, so the build errors
    //  a deletion produces point exactly at the lines to delete with it.
    //
    //  Ctrl+F10: five seconds of RIP samples (about one per millisecond) of the emulation
    //  thread and the GS/GPU worker, ranked by emitted block, managed method or host
    //  module, plus the GS workload counters over the same window, written to
    //  dumps/native_profile_<time>.txt. Nothing samples until the key is pressed; the
    //  counters are plain increments on the threads that own them.
    // ==================================================================================
    internal static unsafe class Diagnostics
    {
        // ---- GS counters (owner thread only, plain increments) --------------------------

        // Front end (emulation thread).
        internal static long FrontPackedCalls, FrontPackedQwords, FrontPackedFallbackCalls;
        internal static long FrontExitRegister, FrontExitPrepare, FrontExitFull, FrontExitMark;
        internal static long FrontPrimsQueued, FrontBatchesFlushed, FrontRegisterWrites, FrontSetStates, FrontSetTargets;
        internal static long ClutRequestsElided;
        // Register exits by register: A+D/REGLIST register at its number, a PACKED
        // descriptor at 0x80 + descriptor.
        internal static readonly long[] FrontExitByRegister = new long[256];
        // UNPACKs decoded by the managed DecodeAndWriteUnpack (the emitted parser did not
        // own them): unit << 9 | CMD & 0x1F << 4 | MODE << 2 | cycle (0 CL=WL, 1 fill, 2 skip).
        internal static readonly long[] VifManagedUnpack = new long[1024];
        // Commands the emitted VIF parser left to the managed one in a direct DMA parse:
        // CMD & 0x7F, | 0x80 for an UNPACK whose payload runs past the end of the transfer.
        internal static readonly long[] VifParserStops = new long[256];
        internal static void VifParserStop(uint word, int wordsAfter)
        {
            uint cmd = (word >> 24) & 0x7Fu;
            bool crosses = false;
            if ((cmd & 0x60u) == 0x60u)
            {
                uint num = (word >> 16) & 0xFFu;
                if (num == 0) num = 256;
                int bits = (int)(((cmd >> 2) & 3u) + 1u) * ((cmd & 3u) == 3u ? 4 : 32 >> (int)(cmd & 3u));
                crosses = (num * bits + 31) / 32 > wordsAfter;
            }
            VifParserStops[cmd | (crosses ? 0x80u : 0u)]++;
        }

        // GPU worker.
        internal static long AnalysesClampTwoWay;
        internal static long WaveBatchesClamped, WavesClamped, WaveBatchesAfail, WavesAfail, WaveBatchesFeedback, WavesFeedback;
        internal static long WavePrimsAfail, WaveBatchesAfailOneWave;
        // Destination-reading (feedback) batches by why they read the destination. Index:
        // reason bits << 8 | the ALPHA register's A/B/C/D byte. Reasons: 1 DATE, 2 partial
        // FBMSK, 4 a blend the hardware blender cannot do, 8 the high-vertex-alpha blend
        // variant, 16 sampling its own target, 32 AFAIL two-pass.
        internal static readonly long[] FeedbackReasons = new long[1 << 14];
        internal static void FeedbackBatch(bool date, bool fbMask, bool blend, bool highAlpha, bool self, bool afail, ulong alpha)
        {
            int reasons = (date ? 1 : 0) | (fbMask ? 2 : 0) | (blend ? 4 : 0) | (highAlpha ? 8 : 0) |
                (self ? 16 : 0) | (afail ? 32 : 0);
            FeedbackReasons[(reasons << 8) | (int)(alpha & 0xFFUL)]++;
        }
        // Self-sampling batches (texture resolved to the bound target), by signature: the
        // target and the texture, where the texture sits in the target, and the last batch's
        // sampled texels, draw rect and read rect. 64 open-addressed slots, no allocation.
        internal struct SelfSampleRow
        {
            public uint TargetBase, TargetFbw, TargetPsm, TexBase, TexPsm, TexTbw, TexWh;
            public int TargetW, TargetH, SrcX, SrcY;
            public int NeedX0, NeedY0, NeedX1, NeedY1, DrawX0, DrawY0, DrawX1, DrawY1, ReadX0, ReadY0, ReadX1, ReadY1;
            public long Batches, Prims;
            public bool Used;
        }
        internal static readonly SelfSampleRow[] SelfSamples = new SelfSampleRow[64];
        internal static void SelfSampleBatch(uint targetBase, uint targetFbw, uint targetPsm, int targetW, int targetH,
            uint texBase, uint texPsm, uint texTbw, uint texWh, int srcX, int srcY,
            int needX0, int needY0, int needX1, int needY1, int drawX0, int drawY0, int drawX1, int drawY1,
            int readX0, int readY0, int readX1, int readY1, int prims)
        {
            uint h = targetBase * 31u ^ texBase * 17u ^ texPsm * 7u ^ texWh ^ (uint)srcX * 3u ^ (uint)srcY * 5u;
            for (int probe = 0; probe < SelfSamples.Length; probe++)
            {
                ref SelfSampleRow r = ref SelfSamples[(int)((h + (uint)probe) & 63u)];
                if (r.Used && !(r.TargetBase == targetBase && r.TexBase == texBase && r.TexPsm == texPsm &&
                    r.TexWh == texWh && r.SrcX == srcX && r.SrcY == srcY))
                    continue;
                r.Used = true;
                r.TargetBase = targetBase; r.TargetFbw = targetFbw; r.TargetPsm = targetPsm; r.TargetW = targetW; r.TargetH = targetH;
                r.TexBase = texBase; r.TexPsm = texPsm; r.TexTbw = texTbw; r.TexWh = texWh; r.SrcX = srcX; r.SrcY = srcY;
                r.NeedX0 = needX0; r.NeedY0 = needY0; r.NeedX1 = needX1; r.NeedY1 = needY1;
                r.DrawX0 = drawX0; r.DrawY0 = drawY0; r.DrawX1 = drawX1; r.DrawY1 = drawY1;
                r.ReadX0 = readX0; r.ReadY0 = readY0; r.ReadX1 = readX1; r.ReadY1 = readY1;
                r.Batches++; r.Prims += prims;
                return;
            }
        }
        private static void AppendSelfSamples(StringBuilder sb, SelfSampleRow[] before, double seconds)
        {
            var rows = new List<(long Delta, int Index)>();
            for (int i = 0; i < SelfSamples.Length; i++)
            {
                long d = SelfSamples[i].Batches - (before[i].Used && before[i].TexBase == SelfSamples[i].TexBase ? before[i].Batches : 0);
                if (SelfSamples[i].Used && d > 0) rows.Add((d, i));
            }
            rows.Sort((a, b) => b.Delta.CompareTo(a.Delta));
            sb.AppendLine();
            sb.AppendLine("===== self-sampling batches per second (texture resolved to the bound target), by signature");
            for (int k = 0; k < rows.Count && k < 12; k++)
            {
                SelfSampleRow r = SelfSamples[rows[k].Index];
                sb.AppendLine($"{rows[k].Delta / Math.Max(0.001, seconds),10:N0}  target base 0x{r.TargetBase:X6} fbw {r.TargetFbw} psm 0x{r.TargetPsm:X2} {r.TargetW}x{r.TargetH}" +
                    $" | tex base 0x{r.TexBase:X6} psm 0x{r.TexPsm:X2} tbw {r.TexTbw} {r.TexWh & 0xFFFF}x{r.TexWh >> 16} at ({r.SrcX},{r.SrcY})" +
                    $" | need [{r.NeedX0},{r.NeedY0})-[{r.NeedX1},{r.NeedY1}) draw [{r.DrawX0},{r.DrawY0})-[{r.DrawX1},{r.DrawY1})" +
                    $" read [{r.ReadX0},{r.ReadY0})-[{r.ReadX1},{r.ReadY1}) prims/batch {(double)r.Prims / Math.Max(1, r.Batches):0.0}");
            }
        }
        private static string FeedbackReasonLabel(int index)
        {
            int r = index >> 8, abcd = index & 0xFF;
            string[] names = { "DATE", "FBMSK", "blend", "high-alpha", "self", "AFAIL" };
            var parts = new List<string>();
            for (int b = 0; b < names.Length; b++)
                if ((r & (1 << b)) != 0) parts.Add(names[b]);
            string[] ab = { "Cs", "Cd", "0", "?" }, c = { "As", "Ad", "FIX", "?" };
            return $"{string.Join("+", parts),-28} ALPHA ({ab[abcd & 3]} - {ab[(abcd >> 2) & 3]}) * {c[(abcd >> 4) & 3]} + {ab[(abcd >> 6) & 3]}";
        }
        internal static long UploadBarriersWithoutFragmentWait, UploadBarriersElided;
        // Draw render-pass breaks by the VkHardwareRenderer.cs line that ended the pass,
        // and pipeline barriers by the line that asked for them.
        internal static readonly long[] RenderBreakByLine = new long[16384];
        internal static readonly long[] BarrierByLine = new long[32768];

        // GS local->host readbacks (enqueuing thread): reads served from the cached
        // linear image, reads of a source it does not hold, reads of a page rewritten
        // since, exact-rect serializations, and what made pages of a valid image stale.
        internal static long DownloadImageHits, DownloadImageOtherSource, DownloadReadOfWrittenPages, DownloadExactStreams;
        internal static long DownloadInvalidatedByDraw, DownloadInvalidatedByUpload, DownloadInvalidatedByCopy, DownloadInvalidatedByOther;

        // Render-target lifetime (GPU worker): every target allocation, pool rent,
        // retirement and pool-full destroy, with the call-site line behind it.
        //   kind 1 new color image, 2 pooled color, 3 new depth image, 4 pooled depth,
        //   5 color retired, 6 depth retired, 7 color destroyed (pool full), 8 depth destroyed,
        //   9 the GS-memory write that made InvalidateVideoMem retire a target
        private const int SurfaceEventMax = 4096, SurfaceEventInts = 9;
        private static readonly int[] surfaceEvents = new int[SurfaceEventMax * SurfaceEventInts];
        private static int surfaceEventCount;
        private static readonly long[] surfaceEventKinds = new long[10];

        internal static void SurfaceEvent(int kind, uint key, int w, int h, uint fbw, uint psm, int line, int extra1 = 0, int extra2 = 0)
        {
            surfaceEventKinds[kind]++;
            int n = surfaceEventCount;
            if (n >= SurfaceEventMax)
                return;
            int o = n * SurfaceEventInts;
            surfaceEvents[o] = kind; surfaceEvents[o + 1] = (int)key; surfaceEvents[o + 2] = w;
            surfaceEvents[o + 3] = h; surfaceEvents[o + 4] = (int)fbw; surfaceEvents[o + 5] = (int)psm;
            surfaceEvents[o + 6] = line; surfaceEvents[o + 7] = extra1; surfaceEvents[o + 8] = extra2;
            surfaceEventCount = n + 1;
        }

        // kind 9: the write (base, width, PSM, W x H), the target it retired, the line of
        // the invalidation rule and of InvalidateVideoMem's caller.
        internal static void SurfaceInvalidation(uint writeBase, uint writeWidthPixels, uint writePsm, int w, int h,
            uint targetBase, int callerLine, [System.Runtime.CompilerServices.CallerLineNumber] int ruleLine = 0) =>
            SurfaceEvent(9, targetBase, w, h, writeWidthPixels, writePsm, ruleLine, (int)writeBase, callerLine);

        // Vector route (emulation thread): VIF1 MFIFO walks, the tags they visit and the
        // empty-ring stops among them; VIF chain pauses by [channel | 2 if MFIFO]; DMAC
        // channel resumes; XGKICK publications into PATH1, their qwords, and those that
        // could not drain straight to the GS (queued in the PATH1 ring).
        // The walk's counters are native: the emitted VIF1 MFIFO walk (VIFx86Walk) counts
        // into the same block the managed walk does.
        internal static readonly long* WalkCounters = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8 * 64);
        internal static ref long Vif1MfifoCalls => ref WalkCounters[0];
        internal static ref long Vif1MfifoTagVisits => ref WalkCounters[1];
        internal static ref long Vif1MfifoEmpty => ref WalkCounters[2];
        internal static readonly long* VifChainPauses = WalkCounters + 4;
        internal static readonly long[] DmaResumes = new long[16];
        internal static long XgkickPublishes, XgkickPublishQwords, XgkickStagedQueued, XgkickNativeHandovers;
        // A forced XGKICK drain's publications (E bit, superseding XGKICK, VIF flush) sent
        // through the emitted publish, and their qwords.
        internal static long XgkickForcedPublishes, XgkickForcedQwords;
        // VU1 run inline at a VIF launch (ExecuteQueuedVu): [0] under CheckQueue, [1] in the
        // VIF1 DMA handler's walk; and how many of each stopped inside the slice.
        internal static readonly long* VuCatchUps = WalkCounters + 16;
        // VIF1 DMA resumes by the call site that asked (Vif1ResumeSource, set just before
        // it), and those whose walk moved no qword at all; MFIFO walk pauses by site.
        internal static int Vif1ResumeSource;
        internal static readonly long[] Vif1Resumes = new long[16];
        internal static readonly long[] Vif1ResumesIdle = new long[16];
        internal static readonly long* Vif1MfifoPauseSite = WalkCounters + 8;
        internal static void Vif1Resume(int source, bool moved)
        {
            Vif1Resumes[source & 15]++;
            if (!moved) Vif1ResumesIdle[source & 15]++;
        }
        internal static readonly long* VuCatchUpsFinished = WalkCounters + 18;
        // The emitted walk itself, by WalkNative index (VIFx86Walk): walks it ran, walks it
        // declined before any write, and each place it handed work to managed code.
        internal static readonly long* WalkNative = WalkCounters + 32;
        internal const int WalkRan = 0, WalkDeclined = 1, WalkTagHandover = 2, WalkTransferManaged = 3,
            WalkTransferContinued = 4, WalkTagWordsManaged = 5, WalkTagWordsContinued = 6, WalkMfifoEmpty = 7,
            WalkCatchUpNative = 8, WalkCatchUpNativeFinished = 9, WalkRetained = 10, WalkCount = 11;
        // Counted by the emitted PATH1 publish (GIFx86Path1): [0] batches it took whole,
        // [1] their qwords.
        internal static readonly long* NativeXgkick = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8 * 2);

        // ---- GPU execution time (timestamps, only while a profile window is open) -------

        // A timestamp opens and closes every command buffer recorded while armed; a slot's
        // pairs are summed once its work has retired. Query pair of slot s, command buffer
        // i: 2 * (s * MaxSubmitsPerSlot + i). Only the contiguous range of command buffers
        // opened while armed is read back, so arming or disarming mid-slot never reads a
        // query that was not written.
        private static volatile bool timestampsArmed;
        private static VkQueryPool timestampPool;
        private static double timestampNsPerTick;
        private static ulong timestampMask;
        private static readonly int[] slotFirstTimed = { -1, -1 };
        private static readonly int[] slotLastOpened = { -1, -1 };
        private static readonly int[] slotTimedEnd = new int[VkGsDevice.FramesInFlight];
        private static readonly ulong[] timestampScratch = new ulong[2 * VkGsDevice.MaxSubmitsPerSlot];
        private static ulong gpuBusyEnd;
        // GPU busy: the union of the command buffers' [begin, end] intervals. Timeline: how
        // far the GPU clock moved across them (~1000 ms per second when sane). Readback: the
        // readback's own command buffer, and the GPU idle right before it.
        internal static long GpuExecNs, GpuTimelineNs, GpuIntervalsDropped;
        internal static long ReadbackTailGpuNs, ReadbackGpuIdleNs, ReadbackTimedCount;

        internal static void GpuTimestampsCreate(VkGsDevice device)
        {
            device.InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device.PhysicalDevice, out uint familyCount);
            var families = new VkQueueFamilyProperties[familyCount];
            device.InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(device.PhysicalDevice, families);
            uint validBits = device.QueueFamily < familyCount ? families[device.QueueFamily].timestampValidBits : 0u;
            float period = device.InstanceApi.vkGetPhysicalDeviceProperties(device.PhysicalDevice).limits.timestampPeriod;
            if (validBits == 0 || period <= 0f)
                return;
            var info = new VkQueryPoolCreateInfo
            {
                queryType = VkQueryType.Timestamp,
                queryCount = (uint)(2 * VkGsDevice.FramesInFlight * VkGsDevice.MaxSubmitsPerSlot),
            };
            if (device.Api.vkCreateQueryPool(in info, out timestampPool) != VkResult.Success)
            {
                timestampPool = VkQueryPool.Null;
                return;
            }
            timestampNsPerTick = period;
            timestampMask = validBits >= 64 ? ulong.MaxValue : (1UL << (int)validBits) - 1UL;
        }

        internal static void GpuTimestampsDestroy(VkGsDevice device)
        {
            if (timestampPool != VkQueryPool.Null)
                device.Api.vkDestroyQueryPool(timestampPool);
            timestampPool = VkQueryPool.Null;
        }

        private static uint TimestampQuery(int slot, int index) => (uint)(2 * (slot * VkGsDevice.MaxSubmitsPerSlot + index));

        // Right after vkBeginCommandBuffer of command buffer `index` of the slot.
        internal static void GpuTimestampOpen(VkGsDevice device, VkCommandBuffer cmd, int slot, int index)
        {
            if (!timestampsArmed || timestampPool == VkQueryPool.Null)
                return;
            if (slotFirstTimed[slot] < 0)
                slotFirstTimed[slot] = index;
            slotLastOpened[slot] = index;
            uint q = TimestampQuery(slot, index);
            device.Api.vkCmdResetQueryPool(cmd, timestampPool, q, 2);
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.TopOfPipe, timestampPool, q);
        }

        // Right before vkEndCommandBuffer of command buffer `index` of the slot.
        internal static void GpuTimestampClose(VkGsDevice device, VkCommandBuffer cmd, int slot, int index)
        {
            if (slotLastOpened[slot] != index || timestampPool == VkQueryPool.Null)
                return;
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.AllCommands, timestampPool, TimestampQuery(slot, index) + 1);
            slotTimedEnd[slot] = index + 1;
        }

        // The slot's work has retired. readback: its last pair is the readback's own buffer.
        internal static void GpuTimestampsHarvest(VkGsDevice device, int slot, bool readback)
        {
            int first = slotFirstTimed[slot];
            int n = slotTimedEnd[slot] - first;
            slotFirstTimed[slot] = -1;
            slotLastOpened[slot] = -1;
            slotTimedEnd[slot] = 0;
            if (first < 0 || n <= 0 || timestampPool == VkQueryPool.Null)
                return;
            fixed (ulong* data = timestampScratch)
            {
                if (device.Api.vkGetQueryPoolResults(timestampPool, TimestampQuery(slot, first), (uint)(2 * n),
                        (nuint)(16 * n), data, 8, VkQueryResultFlags.Bit64) != VkResult.Success)
                    return;
                ulong busyTicks = 0;
                for (int i = 0; i < n; i++)
                {
                    ulong begin = data[2 * i] & timestampMask, end = data[2 * i + 1] & timestampMask;
                    // Over a second long, or ending before it began: not a real interval.
                    if (end < begin || (end - begin) * timestampNsPerTick > 1e9)
                    {
                        GpuIntervalsDropped++;
                        continue;
                    }
                    ulong from = Math.Max(begin, gpuBusyEnd);
                    if (end > from)
                        busyTicks += end - from;
                    if (end > gpuBusyEnd)
                    {
                        if (gpuBusyEnd != 0)
                            GpuTimelineNs += (long)((end - gpuBusyEnd) * timestampNsPerTick);
                        gpuBusyEnd = end;
                    }
                }
                GpuExecNs += (long)(busyTicks * timestampNsPerTick);
                if (readback)
                {
                    int last = n - 1;
                    long idle = 0;
                    if (last > 0)
                    {
                        ulong gap = (data[2 * last] - data[2 * last - 1]) & timestampMask;
                        // A start before the previous end wraps to a huge value: no gap.
                        if (gap < (timestampMask >> 1))
                            idle = (long)(gap * timestampNsPerTick);
                    }
                    ReadbackTailGpuNs += (long)(((data[2 * last + 1] - data[2 * last]) & timestampMask) * timestampNsPerTick);
                    ReadbackGpuIdleNs += idle;
                    ReadbackTimedCount++;
                }
            }
        }

        // ---- Subsystem debuggers (each behind its own debug boolean) ---------------------

        // SPU2: STATX transitions around the core DMA modes.
        internal static bool SpuDebug;

        internal static void Spu2StatAttr(int coreId, ushort oldAttr, ushort newAttr, bool oldDma, bool newDma, ushort stat) =>
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[SPU STATX] core{coreId} ATTR old=0x{oldAttr:X4} new=0x{newAttr:X4} oldDma={oldDma} newDma={newDma} -> STAT=0x{stat:X4}");

        internal static void Spu2StatDma(int coreId, string what, ushort attr, ushort stat) =>
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, $"[SPU STATX] core{coreId} {what} attr=0x{attr:X4} -> STAT=0x{stat:X4}");

        // Memory card: the first 0x12000 bytes of a directory-mode card's image after a
        // rebuild, to <card folder>/../fs/<card>_fs.bin.
        internal static bool MemoryCardDebugMode;

        internal static void MemoryCardFsSnapshot(string backingDirectoryPath, byte[] card, int cardIndex)
        {
            if (string.IsNullOrWhiteSpace(backingDirectoryPath))
                return;
            string cardName = System.IO.Path.GetFileName(backingDirectoryPath);
            string? parentPath = System.IO.Path.GetDirectoryName(backingDirectoryPath);
            if (string.IsNullOrWhiteSpace(cardName) || string.IsNullOrWhiteSpace(parentPath))
                return;
            string fsDirectory = System.IO.Path.Combine(parentPath, "fs");
            System.IO.Directory.CreateDirectory(fsDirectory);
            using var stream = new System.IO.FileStream(System.IO.Path.Combine(fsDirectory, $"{cardName}_fs.bin"),
                System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read);
            stream.Write(card, 0, Math.Min(card.Length, 0x12000));
        }

        // IPU: every qword the IPU's output DMA writes into EE memory, one record per run
        // contiguous within its backing block.
        internal static bool IpuTraceDmaWrites;
        private static ulong ipuTraceSequence;
        private static uint[]? ipuRunMemory;
        private static uint ipuRunOffset, ipuRunAddress, ipuRunQwc, ipuRunRemaining;

        internal static void IpuDmaQword(uint[] memory, uint offset, uint address, uint remaining, uint chcr, uint pendingCommand, bool native)
        {
            if (!ReferenceEquals(memory, ipuRunMemory) || offset != ipuRunOffset + (ipuRunQwc << 4))
            {
                IpuDmaFlush(chcr, pendingCommand, native);
                ipuRunMemory = memory;
                ipuRunOffset = offset;
                ipuRunAddress = address;
                ipuRunRemaining = remaining;
            }
            ipuRunQwc++;
        }

        internal static void IpuDmaFlush(uint chcr, uint pendingCommand, bool native)
        {
            if (ipuRunQwc != 0 && ipuRunMemory != null)
                IpuDmaWrite(ipuRunMemory, ipuRunOffset, ipuRunQwc, ipuRunAddress, ipuRunRemaining, chcr, pendingCommand, native);
            ipuRunQwc = 0;
            ipuRunMemory = null;
        }

        internal static void IpuDmaWrite(uint[] memory, uint offset, uint qwords, uint madr, uint qwc, uint chcr, uint pendingCommand, bool native)
        {
            ulong sequence = ++ipuTraceSequence;
            uint bytes = qwords << 4;
            string block = ReferenceEquals(memory, Memory.RAM.EE) ? "EE" : "SPR";
            uint pc = ee != null ? (uint)ee.Position : 0;
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[IPU-WRITE #{sequence}] {block}[0x{offset:X8}..0x{offset + bytes - 1:X8}] bytes={bytes} qwords={qwords} " +
                $"MADR=0x{madr:X8} QWC={qwc} CHCR=0x{chcr:X8} EEPC=0x{pc:X8} CMD=0x{pendingCommand:X8} " +
                $"backend={(native ? "native" : "managed")} values=u32(+0,+4,+8,+C)");
            // Every value, collapsing only consecutive identical qwords.
            for (uint q = 0; q < qwords;)
            {
                uint word = (offset >> 2) + (q << 2);
                uint a = memory[word], b = memory[word + 1], c = memory[word + 2], d = memory[word + 3];
                uint end = q + 1;
                while (end < qwords)
                {
                    uint next = (offset >> 2) + (end << 2);
                    if (memory[next] != a || memory[next + 1] != b || memory[next + 2] != c || memory[next + 3] != d)
                        break;
                    end++;
                }
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                    $"[IPU-DATA #{sequence}] {block}[0x{offset + (q << 4):X8}..0x{offset + (end << 4) - 1:X8}] " +
                    $"repeat={end - q}: {a:X8} {b:X8} {c:X8} {d:X8}");
                q = end;
            }
        }

        // CDVD: DNAS/CDVD MMIO accesses at byte level (16/32-bit accesses decompose
        // through the byte path, so wider ones are not logged twice).
        internal static bool DumpCdvdReads, DumpCdvdWrites;

        internal static void CdvdRead(HWController.Cdvd cdvd, uint offset, int size, uint value)
        {
            if (size != 0)
                return;
            offset &= 0xFF;
            if (offset == HWController.Cdvd.SDATAOUT)
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                    $"[CDVD MMIO S:R] cmd=0x{cdvd.CDVD_REGS8[HWController.Cdvd.SCOMMAND]:X2} reg=0x{offset:X2} data=0x{(byte)value:X2} remain={cdvd.sResult.Count}");
            else if (cdvd.IsKeyRegister(offset, out int keyIndex))
                ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                    $"[CDVD MMIO KEY:R] reg=0x{offset:X2} key[{keyIndex}]=0x{(byte)value:X2} valid=0x{cdvd.key[15]:X2} xor=0x{cdvd.keyXor:X2}");
            else if (offset == 0x39)
                ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                    $"[CDVD MMIO KEY:R] reg=0x39 xor=0x{(byte)value:X2} valid=0x{cdvd.key[15]:X2}");
        }

        internal static void CdvdWrite(HWController.Cdvd cdvd, uint offset, int size, uint value)
        {
            if (size != 0)
                return;
            offset &= 0xFF;
            if (offset == HWController.Cdvd.NCOMMAND)
                ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                    $"[CDVD MMIO N:W] cmd=0x{(byte)value:X2} params=[{(cdvd.nParam.Count == 0 ? string.Empty : Convert.ToHexString(cdvd.nParam.ToArray()))}]");
            else if (offset == HWController.Cdvd.SCOMMAND)
                ConsoleOutput.PrintLine(ConsoleColor.Cyan,
                    $"[CDVD MMIO S:W] cmd=0x{(byte)value:X2} params=[{(cdvd.sParam.Count == 0 ? string.Empty : Convert.ToHexString(cdvd.sParam.ToArray()))}]");
            else if (cdvd.IsKeyRegister(offset, out int keyIndex))
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[CDVD MMIO KEY:W] reg=0x{offset:X2} key[{keyIndex}]=0x{(byte)value:X2}");
            else if (offset == 0x39)
                ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"[CDVD MMIO KEY:W] reg=0x39 xor=0x{(byte)value:X2}");
        }

        // ---- Host key ----------------------------------------------------------------

        /// <summary>Ctrl+F10 starts a profile, F10 writes a dump. True when the key was consumed.</summary>
        internal static bool HandleKey(int key, bool control)
        {
            if (key != 0x79)
                return false;
            if (control)
                StartProfile();
            else
                Dump();
            return true;
        }

        // ---- F10 dump ------------------------------------------------------------------

        // The basics, taken at the key press, written to dumps/F10_<time>.zip: the CPU, VU,
        // DMAC/INTC and GS state as text, the raw VU register files and micro memories, and
        // EE/IOP RAM with their register pages.
        // A read of live state from the window thread: a consistent snapshot is not the
        // point, the zip is. Add what a bug needs when it needs it.
        private static EE.EE? ee;
        private static IOP.IOP? iop;
        private static VU.VU0.VU0? vu0;
        private static VU.VU1.VU1? vu1;

        private static void Dump()
        {
            if (ee == null || iop == null || vu0 == null || vu1 == null)
                return;
            var entries = new List<(string Name, byte[] Data)>();
            entries.Add(("state.txt", Encoding.UTF8.GetBytes(BuildState())));
            entries.Add(("vu0_regs.bin", Bytes(vu0.v0registers, sizeof(VU.VU0.VectorUnit_Registers))));
            entries.Add(("vu1_regs.bin", Bytes(vu1.v1registers, sizeof(VU.VU1.VectorUnit_Registers))));
            entries.Add(("vu0_code.bin", Bytes(Memory.RAM.VU0_CODE)));
            entries.Add(("vu0_data.bin", Bytes(Memory.RAM.VU0_DATA)));
            entries.Add(("vu1_code.bin", Bytes(Memory.RAM.VU1_CODE)));
            entries.Add(("vu1_data.bin", Bytes(Memory.RAM.VU1_DATA)));
            // The memories and register pages a stalled boot is read from: which thread
            // waits on what (kernel and game structures in EE RAM, the IOP's modules and
            // RPC state, SIF/DMAC/IPU/CDVD registers).
            entries.Add(("ee_ram.bin", Bytes(Memory.RAM.EE)));
            entries.Add(("ee_scratchpad.bin", Bytes(Memory.RAM.EE_SCRATCHPAD)));
            entries.Add(("ee_hw_regs.bin", Bytes(Memory.RAM.HW_REGS)));
            entries.Add(("iop_ram.bin", Bytes(Memory.RAM.IOP)));
            entries.Add(("iop_hw_regs.bin", Bytes(Memory.RAM.IOP_HW_REGS)));
            entries.Add(("cdvd_regs.bin", Bytes(Memory.RAM.CDVD_REGS)));
            if (HWController.IPU.instance != null)
                entries.Add(("ipu_state.bin", Bytes(HWController.IPU.instance.state, sizeof(HWController.IPUState))));
            string name = $"F10_{DateTime.Now:yyyyMMdd_HHmmss_fff}.zip";
            new Thread(() => WriteZip(name, entries)) { IsBackground = true, Name = "F10 zip writer" }.Start();
        }

        private static byte[] Bytes(void* source, int length)
        {
            byte[] data = new byte[length];
            new ReadOnlySpan<byte>(source, length).CopyTo(data);
            return data;
        }

        private static byte[] Bytes(uint[] source)
        {
            byte[] data = new byte[source.Length * 4];
            MemoryMarshal.AsBytes(source.AsSpan()).CopyTo(data);
            return data;
        }

        private static string BuildState()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"==== F10 {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
            sb.AppendLine($"EE pc=0x{ee!.Position:X8} polling={ee.runState->PollingMode}");
            for (int i = 0; i < 32; i++)
            {
                ulong* r = (ulong*)(ee.GPr + i);
                sb.Append($"  r{i,-2}={r[1]:X16}{r[0]:X16}");
                if ((i & 1) == 1) sb.AppendLine();
            }
            sb.AppendLine($"  Status=0x{ee.CPr[12]:X8} Cause=0x{ee.CPr[13]:X8} EPC=0x{ee.CPr[14]:X8} Count=0x{ee.CPr[9]:X8} Compare=0x{ee.CPr[11]:X8}");
            sb.AppendLine($"IOP pc=0x{iop!.Position:X8} polling={iop.runState->PollingMode} parked={iop.runState->isParked}");
            for (int i = 0; i < 32; i++)
            {
                sb.Append($"  r{i,-2}={iop.GPr[i].u32:X8}");
                if ((i & 3) == 3) sb.AppendLine();
            }
            sb.AppendLine($"  Status=0x{iop.CPr[12]:X8} Cause=0x{iop.CPr[13]:X8} EPC=0x{iop.CPr[14]:X8}");
            sb.AppendLine($"VU0 running={vu0!.Running} pc=0x{vu0.v0registers->position << 3:X4} tpc=0x{vu0.v0registers->TPC << 3:X4}");
            sb.AppendLine($"VU1 running={vu1!.Running} pc=0x{vu1.v1registers->position << 3:X4} tpc=0x{vu1.v1registers->TPC << 3:X4}");
            uint[] hw = Memory.RAM.HW_REGS;
            sb.AppendLine($"INTC STAT=0x{hw[0xF000 >> 2]:X8} MASK=0x{hw[0xF010 >> 2]:X8}  DMAC CTRL=0x{hw[0xE000 >> 2]:X8} STAT=0x{hw[0xE010 >> 2]:X8} PCR=0x{hw[0xE020 >> 2]:X8}");
            string[] channels = { "VIF0", "VIF1", "GIF", "IPU_FROM", "IPU_TO", "SIF0", "SIF1", "SIF2", "SPR_FROM", "SPR_TO" };
            uint[] bases = { 0x8000, 0x9000, 0xA000, 0xB000, 0xB400, 0xC000, 0xC400, 0xC800, 0xD000, 0xD400 };
            for (int c = 0; c < channels.Length; c++)
            {
                uint b = bases[c] >> 2;
                sb.AppendLine($"  {channels[c],-8} CHCR=0x{hw[b]:X8} MADR=0x{hw[b + 4]:X8} QWC=0x{hw[b + 8]:X8} TADR=0x{hw[b + 12]:X8}");
            }
            uint[] iopHw = Memory.RAM.IOP_HW_REGS;
            sb.AppendLine($"IOP INTC STAT=0x{iopHw[0x070 >> 2]:X8} MASK=0x{iopHw[0x074 >> 2]:X8} CTRL=0x{iopHw[0x078 >> 2]:X8}");
            PS2Vulkan? gs = PS2Vulkan.instance;
            if (gs != null)
                sb.AppendLine($"GS CSR=0x{gs.CSR:X8} IMR=0x{gs.IMR:X8} frames={gs.FrameCounter} gpuQueue={gs.GpuJobQueueDepth} " +
                    $"gpuParked={gs.GpuWorkerParked} gpuAlive={gs.GpuWorkerAlive}");
            return sb.ToString();
        }

        private static void WriteZip(string name, List<(string Name, byte[] Data)> entries)
        {
            string root = System.IO.Path.GetFullPath("dumps");
            System.IO.Directory.CreateDirectory(root);
            string path = System.IO.Path.Combine(root, name);
            using (var stream = new System.IO.FileStream(path, System.IO.FileMode.CreateNew, System.IO.FileAccess.Write))
            using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var (entryName, data) in entries)
                {
                    using System.IO.Stream target = zip.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Fastest).Open();
                    target.Write(data, 0, data.Length);
                }
            }
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[F10] {entries.Count} entries -> dumps/{name}");
        }

        // ---- Thread sampler ------------------------------------------------------------

        private const uint THREAD_SUSPEND_RESUME = 0x0002;
        private const uint THREAD_GET_CONTEXT = 0x0008;
        private const uint THREAD_QUERY_INFORMATION = 0x0040;
        private const int ContextSize = 1232;
        private const int ContextFlagsOffset = 0x30;
        private const int ContextRspOffset = 0x98;
        private const int ContextRipOffset = 0xF8;
        // CONTEXT_AMD64 | CONTROL | INTEGER | FLOATING_POINT: everything RtlVirtualUnwind restores.
        private const uint CONTEXT_AMD64_FULL = 0x0010000B;
        // Frames kept per sample: the leaf, then return addresses up to the first one in our
        // own code (managed or emitted), which is the caller the report names.
        private const int MaxFrames = 12;

        [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32")] private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
        [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
        [DllImport("kernel32", CharSet = CharSet.Unicode)]
        private static extern uint GetModuleFileNameW(IntPtr module, char* name, uint size);

        // Everything SampleThread calls while its target is suspended is a raw function
        // pointer resolved before any thread is ever suspended: a first-call P/Invoke stub
        // is built by the JIT, under the JIT's lock, and a thread suspended while holding
        // that lock never releases it. No GC transition either: the sampler stays in
        // cooperative mode for the few microseconds the target is held.
        private static delegate* unmanaged[SuppressGCTransition]<IntPtr, uint> suspendThread;
        private static delegate* unmanaged[SuppressGCTransition]<IntPtr, uint> resumeThread;
        private static delegate* unmanaged[SuppressGCTransition]<IntPtr, void*, int> getThreadContext;
        private static delegate* unmanaged[SuppressGCTransition]<uint, ulong, ulong, IntPtr, void*, IntPtr*, ulong*, IntPtr, IntPtr> rtlVirtualUnwind;

        private static IntPtr emulationThread;
        private static IntPtr gpuWorkerThread;
        private static int profiling;

        /// <summary>The emulation thread calls this when it starts. Only the first call samples it.</summary>
        internal static void RegisterEmulationThread(EE.EE eeCpu, IOP.IOP iopCpu, VU.VU0.VU0 unit0, VU.VU1.VU1 unit1)
        {
            ee = eeCpu;
            iop = iopCpu;
            vu0 = unit0;
            vu1 = unit1;
            if (emulationThread != IntPtr.Zero || !OperatingSystem.IsWindows())
                return;
            emulationThread = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION,
                false, GetCurrentThreadId());
            if (emulationThread == IntPtr.Zero)
                return;
            IntPtr kernel32 = NativeLibrary.Load("kernel32.dll");
            IntPtr ntdll = NativeLibrary.Load("ntdll.dll");
            suspendThread = (delegate* unmanaged[SuppressGCTransition]<IntPtr, uint>)NativeLibrary.GetExport(kernel32, "SuspendThread");
            resumeThread = (delegate* unmanaged[SuppressGCTransition]<IntPtr, uint>)NativeLibrary.GetExport(kernel32, "ResumeThread");
            getThreadContext = (delegate* unmanaged[SuppressGCTransition]<IntPtr, void*, int>)NativeLibrary.GetExport(kernel32, "GetThreadContext");
            rtlVirtualUnwind = (delegate* unmanaged[SuppressGCTransition]<uint, ulong, ulong, IntPtr, void*, IntPtr*, ulong*, IntPtr, IntPtr>)
                NativeLibrary.GetExport(ntdll, "RtlVirtualUnwind");
            // Compiled now, fully optimized, so the first sample never enters the JIT.
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(
                typeof(Diagnostics).GetMethod(nameof(SampleThread),
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MethodHandle);
            ManagedCodeMap.Start();
        }

        /// <summary>The GS/GPU worker calls this from its own thread when it starts.</summary>
        internal static void RegisterGpuWorker()
        {
            if (!OperatingSystem.IsWindows())
                return;
            IntPtr handle = OpenThread(THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT | THREAD_QUERY_INFORMATION,
                false, GetCurrentThreadId());
            IntPtr old = Interlocked.Exchange(ref gpuWorkerThread, handle);
            if (old != IntPtr.Zero)
                CloseHandle(old);
        }

        internal static void StartProfile()
        {
            if (emulationThread == IntPtr.Zero || Interlocked.Exchange(ref profiling, 1) != 0)
                return;
            new Thread(Profile) { IsBackground = true, Name = "Native profile" }.Start();
        }

        // Native (non-.NET) modules loaded at profile time: only these are unwound. Managed
        // and emitted code have no unwind data the OS can use without calling back into the
        // runtime, so the walk stops at the first frame outside them. Each module's own
        // RUNTIME_FUNCTION table (.pdata) is searched directly while a thread is suspended --
        // never RtlLookupFunctionEntry, which takes the loader's function-table lock.
        private static long[] nativeModuleBase = Array.Empty<long>();
        private static long[] nativeModuleEnd = Array.Empty<long>();
        private static string[] nativeModuleName = Array.Empty<string>();
        private static long[] nativeModulePdata = Array.Empty<long>();
        private static int[] nativeModulePdataCount = Array.Empty<int>();

        private static void SnapshotNativeModules()
        {
            var bases = new List<long>();
            var ends = new List<long>();
            var names = new List<string>();
            var pdata = new List<long>();
            var pdataCount = new List<int>();
            foreach (System.Diagnostics.ProcessModule m in System.Diagnostics.Process.GetCurrentProcess().Modules)
            {
                byte* b = (byte*)m.BaseAddress;
                byte* opt = b + *(int*)(b + 0x3C) + 0x18;
                // PE32+ only; the COM descriptor (data directory 14) marks a .NET image.
                if (*(ushort*)opt != 0x20B || *(uint*)(opt + 0x70 + 14 * 8) != 0)
                    continue;
                bases.Add((long)m.BaseAddress);
                ends.Add((long)m.BaseAddress + m.ModuleMemorySize);
                names.Add(m.ModuleName);
                // Data directory 3: the exception table.
                uint pdataRva = *(uint*)(opt + 0x70 + 3 * 8);
                uint pdataSize = *(uint*)(opt + 0x70 + 3 * 8 + 4);
                pdata.Add(pdataRva == 0 ? 0 : (long)(b + pdataRva));
                pdataCount.Add((int)(pdataSize / 12));
            }
            nativeModuleBase = bases.ToArray();
            nativeModuleEnd = ends.ToArray();
            nativeModuleName = names.ToArray();
            nativeModulePdata = pdata.ToArray();
            nativeModulePdataCount = pdataCount.ToArray();
        }

        private static int NativeModuleIndex(long address)
        {
            for (int i = 0; i < nativeModuleBase.Length; i++)
                if (address >= nativeModuleBase[i] && address < nativeModuleEnd[i])
                    return i;
            return -1;
        }

        // Suspends the thread, records its RIP and -- when that is inside a native module --
        // the return addresses out to the first frame in our own code, and resumes it.
        // Nothing between the suspend and the resume may need the runtime: no call into a
        // method that might not be compiled yet, no P/Invoke stub, no allocation.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int SampleThread(IntPtr thread, void* context, long* frames)
        {
            if (suspendThread(thread) == 0xFFFFFFFFu)
                return -1;
            *(uint*)((byte*)context + ContextFlagsOffset) = CONTEXT_AMD64_FULL;
            if (getThreadContext(thread, context) == 0)
            {
                resumeThread(thread);
                return 0;
            }

            long[] moduleBase = nativeModuleBase, moduleEnd = nativeModuleEnd;
            long rip = *(long*)((byte*)context + ContextRipOffset);
            frames[0] = rip;
            int n = 1;
            while (n < MaxFrames)
            {
                int module = -1;
                for (int i = 0; i < moduleBase.Length; i++)
                    if (rip >= moduleBase[i] && rip < moduleEnd[i]) { module = i; break; }
                if (module < 0)
                    break;
                ulong imageBase = (ulong)nativeModuleBase[module];
                uint rva = (uint)((ulong)rip - imageBase);
                uint* table = (uint*)nativeModulePdata[module];
                IntPtr entry = IntPtr.Zero;
                int lo = 0, hi = nativeModulePdataCount[module] - 1;
                while (table != null && lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    uint* f = table + mid * 3;
                    if (rva < f[0]) hi = mid - 1;
                    else if (rva >= f[1]) lo = mid + 1;
                    else { entry = (IntPtr)f; break; }
                }
                if (entry == IntPtr.Zero)
                {
                    // A leaf function: the return address is on top of the stack.
                    long rsp = *(long*)((byte*)context + ContextRspOffset);
                    rip = *(long*)rsp;
                    *(long*)((byte*)context + ContextRspOffset) = rsp + 8;
                    *(long*)((byte*)context + ContextRipOffset) = rip;
                }
                else
                {
                    IntPtr handlerData;
                    ulong establisher;
                    rtlVirtualUnwind(0, imageBase, (ulong)rip, entry, context, &handlerData, &establisher, IntPtr.Zero);
                    rip = *(long*)((byte*)context + ContextRipOffset);
                }
                if (rip == 0)
                    break;
                frames[n++] = rip;
            }
            // Frame 0 outside every module (runtime stubs) has no unwind data; as a leaf its
            // return address is on top of the stack.
            if (n == 1)
                frames[n++] = *(long*)*(long*)((byte*)context + ContextRspOffset);
            resumeThread(thread);
            return n;
        }

        private static void Profile()
        {
            IntPtr gpuThread = Volatile.Read(ref gpuWorkerThread);
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, gpuThread != IntPtr.Zero
                ? "[PROFILE] sampling the emulation thread and the GPU worker for 5 s..."
                : "[PROFILE] sampling the emulation thread for 5 s...");
            SnapshotNativeModules();
            timestampsArmed = true;
            long[] countersBefore = ReadCounters();
            long[] breaksBefore = (long[])RenderBreakByLine.Clone();
            long[] barriersBefore = (long[])BarrierByLine.Clone();
            long[] exitsBefore = (long[])FrontExitByRegister.Clone();
            long[] unpacksBefore = (long[])VifManagedUnpack.Clone();
            long[] stopsBefore = (long[])VifParserStops.Clone();
            long[] feedbackBefore = (long[])FeedbackReasons.Clone();
            SelfSampleRow[] selfBefore = (SelfSampleRow[])SelfSamples.Clone();
            long[] surfaceKindsBefore = (long[])surfaceEventKinds.Clone();
            surfaceEventCount = 0;
            long windowStart = System.Diagnostics.Stopwatch.GetTimestamp();
            void* context = NativeMemory.AlignedAlloc(ContextSize, 16);
            const int MaxSamples = 8000;
            long[] emuFrames = new long[MaxSamples * MaxFrames];
            long[] gpuFrames = new long[MaxSamples * MaxFrames];
            int[] emuDepth = new int[MaxSamples];
            int[] gpuDepth = new int[MaxSamples];
            int emuTaken = 0, gpuTaken = 0;
            long end = windowStart + System.Diagnostics.Stopwatch.Frequency * 5;
            fixed (long* emu = emuFrames)
            fixed (long* gpu = gpuFrames)
            {
                while (emuTaken < MaxSamples && System.Diagnostics.Stopwatch.GetTimestamp() < end)
                {
                    int depth = SampleThread(emulationThread, context, emu + emuTaken * MaxFrames);
                    if (depth < 0)
                        break;
                    if (depth > 0)
                        emuDepth[emuTaken++] = depth;
                    if (gpuThread != IntPtr.Zero && gpuTaken < MaxSamples)
                    {
                        depth = SampleThread(gpuThread, context, gpu + gpuTaken * MaxFrames);
                        if (depth > 0)
                            gpuDepth[gpuTaken++] = depth;
                    }
                    Thread.Sleep(1);
                }
            }
            NativeMemory.AlignedFree(context);
            long[] countersAfter = ReadCounters();
            long[] breaksAfter = (long[])RenderBreakByLine.Clone();
            long[] barriersAfter = (long[])BarrierByLine.Clone();
            long[] exitsAfter = (long[])FrontExitByRegister.Clone();
            long[] unpacksAfter = (long[])VifManagedUnpack.Clone();
            long[] stopsAfter = (long[])VifParserStops.Clone();
            long[] feedbackAfter = (long[])FeedbackReasons.Clone();
            timestampsArmed = false;
            double seconds = (System.Diagnostics.Stopwatch.GetTimestamp() - windowStart) /
                (double)System.Diagnostics.Stopwatch.Frequency;

            ManagedCodeMap.Snapshot();
            var sb = new StringBuilder();
            sb.AppendLine($"native profile over {seconds:0.00} s; managed methods known: {ManagedCodeMap.SnapshotCount}");
            AppendCounters(sb, countersBefore, countersAfter, seconds);
            AppendByIndex(sb, "draw render-pass breaks per second, by EndRenderingIfOpen call site (VkHardwareRenderer.cs line)",
                breaksBefore, breaksAfter, seconds, 30, i => $"line {i}");
            AppendByIndex(sb, "pipeline barriers per second, by the line that asked for them (VkHardwareRenderer.cs, nearly all)",
                barriersBefore, barriersAfter, seconds, 30, i => $"line {i}");
            AppendByIndex(sb, "destination-reading batches per second, by why they read the destination",
                feedbackBefore, feedbackAfter, seconds, 24, FeedbackReasonLabel);
            AppendSelfSamples(sb, selfBefore, seconds);
            AppendByIndex(sb, "GS front-end register exits to managed per second (A+D register, or PACKED descriptor)",
                exitsBefore, exitsAfter, seconds, 16, i => i >= 0x80 ? $"PACKED descriptor 0x{i & 0x7F:X1}" : $"A+D register 0x{i:X2}");
            AppendByIndex(sb, "VIF UNPACKs decoded by managed DecodeAndWriteUnpack per second",
                unpacksBefore, unpacksAfter, seconds, 24, i =>
                    $"VIF{i >> 9} UNPACK {(((i >> 4) & 0x1F) | 0x60):X2} ({new[] { "S", "V2", "V3", "V4" }[((i >> 6) & 3)]}-{new[] { "32", "16", "8", "5" }[(i >> 4) & 3]}{(((i >> 8) & 1) != 0 ? " masked" : "")}) mode {(i >> 2) & 3} {new[] { "CL=WL", "fill", "skip", "?" }[i & 3]}");
            AppendByIndex(sb, "VIF commands the emitted parser left to managed ProcessWord in a direct DMA parse, per second",
                stopsBefore, stopsAfter, seconds, 24, i => $"CMD 0x{i & 0x7F:X2}{((i & 0x80) != 0 ? " (UNPACK payload runs past the transfer)" : "")}");
            AppendSurfaceEvents(sb, surfaceKindsBefore, seconds);
            AppendThreadProfile(sb, "emulation thread", emuFrames, emuDepth, emuTaken);
            if (gpuThread != IntPtr.Zero)
                AppendThreadProfile(sb, "GS/GPU worker", gpuFrames, gpuDepth, gpuTaken);
            // Timestamped, so consecutive captures (early vs late in a scene) never overwrite.
            System.IO.Directory.CreateDirectory("dumps");
            string path = $"dumps/native_profile_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            System.IO.File.WriteAllText(path, sb.ToString());
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[PROFILE] written to {path}");
            Volatile.Write(ref profiling, 0);
        }

        // ---- Report ------------------------------------------------------------------

        // Sampled at both ends of the window; a name ending " ms" is Stopwatch ticks, " ns"
        // nanoseconds, both reported as ms per second.
        private static readonly string[] CounterNames =
        {
            "draws", "render passes", "pipeline barriers", "compute dispatches", "submits",
            "CLUT loads", "CLUT snapshots", "texture decodes", "image uploads",
            "GPU worker busy ms", "worker blocked on GPU fences ms",
            "emu waiting for prim batches ms", "emu waiting for upload queues ms",
            "GS readbacks synced with the GPU", "GS readback wait ms",
            "readbacks served from the cached image", "readbacks of a source the cached image does not hold",
            "readbacks synced because a page they read was rewritten", "readbacks serialized as an exact rect (no target image)",
            "cached image pages rewritten by a draw", "cached image pages rewritten by an upload",
            "cached image pages rewritten by a local copy", "cached image retired by other GPU work",
            "GPU executing ns", "GPU executing readback command buffers ns", "GPU idle right before a readback's command buffer ns",
            "readbacks timed on the GPU", "GPU timestamp intervals dropped (invalid)", "GPU clock advance ns (sanity: ~1000)",
            "IMAGE upload barriers that did not wait on fragment work", "IMAGE upload runs that needed no barrier",
            "draw states with a two-way clamp",
            "batches drawn as two-way clamped waves", "  their waves", "batches drawn as AFAIL two-pass waves", "  their waves",
            "  their primitives", "  of them drawn as one wave",
            "batches drawn as destination-reading feedback waves", "  their waves",
            "GS front end: PACKED calls (native kernel)", "GS front end: PACKED qwords (native kernel)", "GS front end: PACKED calls on the old paths",
            "GS front end: kernel exits for a register", "GS front end: kernel exits to prepare", "GS front end: kernel exits for a full batch",
            "GS front end: kernel exits to mark an A+D frame",
            "GS front end: primitives queued", "GS front end: primitive batches handed to the worker",
            "GS front end: REGLIST register writes", "GS front end: draw states enqueued", "GS front end: render targets enqueued",
            "GS front end: CLUT load requests elided (repeat of the last, palette unwritten)",
            "VIF1 MFIFO walks", "  tags visited", "  stopped at an empty ring",
            "VIF0 chain pauses", "VIF1 chain pauses", "VIF1 MFIFO chain pauses",
            "DMAC resumes: VIF0", "DMAC resumes: VIF1", "DMAC resumes: GIF", "DMAC resumes: other channels",
            "XGKICK publications into PATH1 through managed code", "  their qwords", "  queued in the PATH1 ring (not drained straight)",
            "  handed back by the native publish at a run boundary",
            "XGKICK publications the native publish took whole", "  their qwords",
            "VU1 run at a VIF launch under CheckQueue", "  stopped inside the slice",
            "VU1 run at a VIF launch in the VIF1 DMA walk", "  stopped inside the slice",
            "VIF1 DMA resumes from 00: unknown", "  that moved no qword", "VIF1 DMA resumes from 01: GIF drain wake (ResumeDrainedDma)", "  that moved no qword", "VIF1 DMA resumes from 02: GIF staged PATH1 finish", "  that moved no qword", "VIF1 DMA resumes from 03: GIF ReleaseSignalStall", "  that moved no qword", "VIF1 DMA resumes from 04: GIF SetVifPath3Masked unmask", "  that moved no qword", "VIF1 DMA resumes from 05: GIF EndPath1XgkickTransfer", "  that moved no qword", "VIF1 DMA resumes from 06: VIF refused during queue", "  that moved no qword", "VIF1 DMA resumes from 07: VIF CheckQueueCore end (completeDma)", "  that moved no qword", "VIF1 DMA resumes from 08: VIF queue end A", "  that moved no qword", "VIF1 DMA resumes from 09: VIF queue end B", "  that moved no qword", "VIF1 DMA resumes from 10: VIF register write (FBRST)", "  that moved no qword", "VIF1 DMA resumes from 11: VIF register write B", "  that moved no qword", "VIF1 DMA resumes from 12: DMAC scheduled resume A", "  that moved no qword", "VIF1 DMA resumes from 13: DMAC scheduled resume B", "  that moved no qword", "VIF1 DMA resumes from 14: DMAC atomic resume", "  that moved no qword",
            "MFIFO pause: payload remainder not drained", "MFIFO pause: TTE tag words not taken", "MFIFO pause: interrupt stall after the tag words", "MFIFO pause: payload not drained", "MFIFO pause: interrupt stall after the payload", "MFIFO pause: walk limit",
            "forced XGKICK drain publications through the emitted publish", "  their qwords",
            "VIF1 MFIFO walks run by the emitted walk", "  declined to managed before any write", "  handed back to the managed walk at a tag boundary",
            "  transfers handed to managed DmaTransfer whole", "  transfers continued in managed DirectLoop", "  TTE words handed to managed DmaTransferWords whole",
            "  TTE words continued in managed CheckQueueCore", "  MFIFO-empty interrupts raised through managed code",
            "  VU1 catch-up runs at a launch by the emitted parser", "    stopped inside the slice", "  launches that retained the rest of the transfer",
        };

        private static long[] ReadCounters() => new long[]
        {
            VkHardwareRenderer.DrawCount, VkGsDevice.CmdRenderPassCount, VkGsDevice.CmdBarrierCount, VkGsDevice.CmdDispatchCount,
            VkGsDevice.SubmitCount, VkGsDevice.ClutLoadCount, VkGsDevice.ClutSnapshotCount, VkGsDevice.DecodeCount, VkGsDevice.UploadCount,
            VkHardwareRenderer.GpuBusyTicks, VkGsDevice.FenceWaitTicks, PS2Vulkan.PrimBatchWaitTicks, VkImageTransferQueue.RentWaitTicks,
            VkGsDevice.ReadbackCount, VkGsDevice.ReadbackWaitTicks,
            DownloadImageHits, DownloadImageOtherSource, DownloadReadOfWrittenPages, DownloadExactStreams,
            DownloadInvalidatedByDraw, DownloadInvalidatedByUpload, DownloadInvalidatedByCopy, DownloadInvalidatedByOther,
            GpuExecNs, ReadbackTailGpuNs, ReadbackGpuIdleNs, ReadbackTimedCount, GpuIntervalsDropped, GpuTimelineNs,
            UploadBarriersWithoutFragmentWait, UploadBarriersElided,
            AnalysesClampTwoWay,
            WaveBatchesClamped, WavesClamped, WaveBatchesAfail, WavesAfail, WavePrimsAfail, WaveBatchesAfailOneWave,
            WaveBatchesFeedback, WavesFeedback,
            FrontPackedCalls, FrontPackedQwords, FrontPackedFallbackCalls,
            FrontExitRegister, FrontExitPrepare, FrontExitFull, FrontExitMark,
            FrontPrimsQueued, FrontBatchesFlushed,
            FrontRegisterWrites, FrontSetStates, FrontSetTargets,
            ClutRequestsElided,
            Vif1MfifoCalls, Vif1MfifoTagVisits, Vif1MfifoEmpty,
            VifChainPauses[0], VifChainPauses[1], VifChainPauses[3],
            DmaResumes[0], DmaResumes[1], DmaResumes[2],
            DmaResumes[3] + DmaResumes[4] + DmaResumes[5] + DmaResumes[6] + DmaResumes[7] + DmaResumes[8] + DmaResumes[9],
            XgkickPublishes, XgkickPublishQwords, XgkickStagedQueued, XgkickNativeHandovers,
            NativeXgkick[0], NativeXgkick[1],
            VuCatchUps[0], VuCatchUpsFinished[0], VuCatchUps[1], VuCatchUpsFinished[1],
            Vif1Resumes[0], Vif1ResumesIdle[0], Vif1Resumes[1], Vif1ResumesIdle[1], Vif1Resumes[2], Vif1ResumesIdle[2], Vif1Resumes[3], Vif1ResumesIdle[3], Vif1Resumes[4], Vif1ResumesIdle[4], Vif1Resumes[5], Vif1ResumesIdle[5], Vif1Resumes[6], Vif1ResumesIdle[6], Vif1Resumes[7], Vif1ResumesIdle[7], Vif1Resumes[8], Vif1ResumesIdle[8], Vif1Resumes[9], Vif1ResumesIdle[9], Vif1Resumes[10], Vif1ResumesIdle[10], Vif1Resumes[11], Vif1ResumesIdle[11], Vif1Resumes[12], Vif1ResumesIdle[12], Vif1Resumes[13], Vif1ResumesIdle[13], Vif1Resumes[14], Vif1ResumesIdle[14],
            Vif1MfifoPauseSite[0], Vif1MfifoPauseSite[1], Vif1MfifoPauseSite[2], Vif1MfifoPauseSite[3], Vif1MfifoPauseSite[4], Vif1MfifoPauseSite[5],
            XgkickForcedPublishes, XgkickForcedQwords,
            WalkNative[WalkRan], WalkNative[WalkDeclined], WalkNative[WalkTagHandover], WalkNative[WalkTransferManaged],
            WalkNative[WalkTransferContinued], WalkNative[WalkTagWordsManaged], WalkNative[WalkTagWordsContinued], WalkNative[WalkMfifoEmpty],
            WalkNative[WalkCatchUpNative], WalkNative[WalkCatchUpNativeFinished], WalkNative[WalkRetained],
        };

        private static void AppendCounters(StringBuilder sb, long[] before, long[] after, double seconds)
        {
            sb.AppendLine();
            sb.AppendLine($"===== GS workload over the window ({seconds:0.00} s), per second");
            double tickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            for (int i = 0; i < CounterNames.Length; i++)
            {
                double delta = after[i] - before[i];
                string name = CounterNames[i];
                if (name.Contains(" ms", StringComparison.Ordinal))
                    delta *= tickMs;
                else if (name.Contains(" ns", StringComparison.Ordinal))
                    delta /= 1e6;
                sb.AppendLine($"{delta / Math.Max(0.001, seconds),14:N0}  {name.Replace(" ns", " ms")}");
            }
        }

        private static void AppendByIndex(StringBuilder sb, string title, long[] before, long[] after, double seconds,
            int maxLines, Func<int, string> label)
        {
            var rows = new List<(long Delta, int Index)>();
            for (int i = 0; i < after.Length; i++)
                if (after[i] != before[i])
                    rows.Add((after[i] - before[i], i));
            rows.Sort((a, b) => b.Delta.CompareTo(a.Delta));
            sb.AppendLine();
            sb.AppendLine("===== " + title);
            for (int i = 0; i < rows.Count && i < maxLines; i++)
                sb.AppendLine($"{rows[i].Delta / Math.Max(0.001, seconds),12:N0}  {label(rows[i].Index)}");
        }

        private static void AppendSurfaceEvents(StringBuilder sb, long[] kindsBefore, double seconds)
        {
            string[] names = { "", "new color image", "pooled color", "new depth image", "pooled depth",
                "color retired", "depth retired", "color destroyed (pool full)", "depth destroyed (pool full)",
                "invalidating GS write" };
            sb.AppendLine();
            sb.AppendLine("===== render-target lifetime per second (VkSurfaceCache)");
            for (int k = 1; k < names.Length; k++)
                sb.AppendLine($"  {(surfaceEventKinds[k] - kindsBefore[k]) / seconds,10:F1}  {names[k]}");
            int n = Math.Min(surfaceEventCount, SurfaceEventMax);
            int[] e = surfaceEvents;
            var map = new Dictionary<string, int>();
            for (int i = 0; i < n; i++)
            {
                int o = i * SurfaceEventInts;
                Count(map, e[o] == 9
                    ? $"{names[9]} (rule line {e[o + 6]}, InvalidateVideoMem caller line {e[o + 8]}): write base=0x{(uint)e[o + 7]:X} width={e[o + 4]} psm=0x{e[o + 5]:X} {e[o + 2]}x{e[o + 3]} -> target base=0x{(uint)e[o + 1]:X}"
                    : $"{names[e[o]]} line {e[o + 6]} {e[o + 2]}x{e[o + 3]} fbw={e[o + 4]} psm=0x{e[o + 5]:X} base=0x{(uint)e[o + 1]:X}");
            }
            AppendRanked(sb, $"--- first {n} events by kind/line/size (VkSurfaceCache.cs line for create, caller line for retire)", map, n, 60);
        }

        private static void Count(Dictionary<string, int> map, string key) =>
            map[key] = map.GetValueOrDefault(key) + 1;

        private static void AppendRanked(StringBuilder sb, string title, Dictionary<string, int> map, int taken, int maxLines)
        {
            if (map.Count == 0)
                return;
            sb.AppendLine(title);
            int lines = 0;
            foreach (var kv in System.Linq.Enumerable.OrderByDescending(map, e => e.Value))
            {
                sb.AppendLine($"{100.0 * kv.Value / Math.Max(1, taken),6:0.0}%  {kv.Value,6}  {kv.Key}");
                if (++lines == maxLines)
                    break;
            }
        }

        private static void AppendThreadProfile(StringBuilder sb, string thread, long[] frames, int[] depths, int taken)
        {
            // Views: the leaf's block / method / module; inside a labelled block (pairs,
            // routines), the label; for a native leaf, who in our code called it.
            var byRegion = new Dictionary<string, int>();
            var byLabel = new Dictionary<string, int>();
            var byNativeCaller = new Dictionary<string, int>();
            var byNativeChain = new Dictionary<string, int>();
            var byUnknownCaller = new Dictionary<string, int>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                string d = Describe(leaf);
                int cut = d.IndexOf(" +0x", StringComparison.Ordinal);
                string region = cut > 0 ? d.Substring(0, cut) : d;
                Count(byRegion, region);
                int label = d.IndexOf("(pair ", StringComparison.Ordinal);
                if (label < 0)
                    label = d.IndexOf("(at ", StringComparison.Ordinal);
                if (label > 0)
                {
                    int labelEnd = d.IndexOf(" +0x", label, StringComparison.Ordinal);
                    Count(byLabel, region + " " + (labelEnd > 0 ? d.Substring(label + 1, labelEnd - label - 1) : d.Substring(label + 1)));
                }

                // Code with no JIT load event (stubs, precode, code compiled before the
                // listener): charge it to the first frame that has a name.
                if (region.StartsWith("unknown", StringComparison.Ordinal))
                {
                    string owner = "(walk ended in unnamed code)";
                    for (int f = 1; f < depths[i]; f++)
                    {
                        string c = Describe(frames[i * MaxFrames + f]);
                        if (c.StartsWith("unknown", StringComparison.Ordinal))
                            continue;
                        int cc = c.IndexOf(" +0x", StringComparison.Ordinal);
                        owner = cc > 0 ? c.Substring(0, cc) : c;
                        break;
                    }
                    Count(byUnknownCaller, $"unknown  <=  {owner}");
                    continue;
                }

                if (NativeModuleIndex(leaf) < 0)
                    continue;
                var chain = new StringBuilder();
                string caller = "(walk ended inside native code)";
                for (int f = 0; f < depths[i]; f++)
                {
                    long address = frames[i * MaxFrames + f];
                    if (NativeModuleIndex(address) < 0)
                    {
                        string c = Describe(address);
                        int cc = c.IndexOf(" +0x", StringComparison.Ordinal);
                        caller = cc > 0 ? c.Substring(0, cc) : c;
                        break;
                    }
                    if (chain.Length != 0)
                        chain.Append(" < ");
                    chain.Append(NativeName(address));
                }
                Count(byNativeCaller, $"{NativeName(leaf)}  <=  {caller}");
                Count(byNativeChain, $"{chain}  <=  {caller}");
            }

            sb.AppendLine();
            sb.AppendLine($"===== {thread}: {taken} samples");
            AppendRanked(sb, "--- by block / managed method / module", byRegion, taken, 300);
            AppendRanked(sb, "--- by pair / routine inside labelled blocks", byLabel, taken, 200);
            AppendRanked(sb, "--- native leaf (export) <= first caller in our code", byNativeCaller, taken, 60);
            AppendRanked(sb, "--- full native chains (leaf first) <= first caller in our code", byNativeChain, taken, 60);
            AppendRanked(sb, "--- unnamed managed code <= first named caller", byUnknownCaller, taken, 40);

            // The hottest instructions of emitted code: per labelled routine, the sampled
            // offsets from its label and the code bytes from the label to just past the last
            // hot one, to disassemble offline (a sample's RIP is the instruction about to run).
            var routineHits = new Dictionary<string, Dictionary<long, int>>();
            var routineBase = new Dictionary<string, long>();
            var routineTotal = new Dictionary<string, int>();
            for (int i = 0; i < taken; i++)
            {
                long leaf = frames[i * MaxFrames];
                string? emitted = EE.JITx86.JITx86ExecutableMemory.DescribeAddress(leaf);
                if (emitted == null)
                    continue;
                int at = emitted.LastIndexOf(" +0x", StringComparison.Ordinal);
                if (at < 0)
                    continue;
                long off = 0;
                for (int c = at + 4; c < emitted.Length; c++)
                {
                    int v = HexDigit(emitted[c]);
                    if (v < 0)
                        break;
                    off = (off << 4) | (uint)v;
                }
                string routine = emitted.Substring(0, at);
                if (!routineHits.ContainsKey(routine))
                {
                    routineHits[routine] = new Dictionary<long, int>();
                    routineBase[routine] = leaf - off;
                    routineTotal[routine] = 0;
                }
                Dictionary<long, int> hits = routineHits[routine];
                hits[off] = hits.ContainsKey(off) ? hits[off] + 1 : 1;
                routineTotal[routine]++;
            }
            var hotRoutines = new List<KeyValuePair<string, int>>(routineTotal);
            hotRoutines.Sort((a, b) => b.Value.CompareTo(a.Value));
            if (hotRoutines.Count != 0)
                sb.AppendLine("--- hottest emitted routines: sampled offsets (+off x samples) and code bytes from the label");
            for (int r = 0; r < hotRoutines.Count && r < 16; r++)
            {
                string routine = hotRoutines[r].Key;
                var hits = new List<KeyValuePair<long, int>>(routineHits[routine]);
                hits.Sort((a, b) => b.Value.CompareTo(a.Value));
                long maxOff = 0;
                var line = new StringBuilder();
                for (int k = 0; k < hits.Count && k < 24; k++)
                {
                    line.Append($" +0x{hits[k].Key:X}x{hits[k].Value}");
                    if (hits[k].Key > maxOff) maxOff = hits[k].Key;
                }
                sb.AppendLine($"  {routine}: {hotRoutines[r].Value} samples;{line}");
                int length = (int)Math.Min(1024, maxOff + 16);
                byte* code = (byte*)routineBase[routine];
                var hex = new StringBuilder(length * 2);
                for (int b = 0; b < length; b++)
                    hex.Append(code[b].ToString("X2"));
                sb.AppendLine($"    bytes {hex}");
            }

            // The guest code of the hottest EE blocks, so they can be compiled offline.
            var hotBlocks = new List<KeyValuePair<string, int>>();
            foreach (var kv in byRegion)
                if (kv.Key.StartsWith("EE block 0x", StringComparison.Ordinal))
                    hotBlocks.Add(kv);
            hotBlocks.Sort((a, b) => b.Value.CompareTo(a.Value));
            if (hotBlocks.Count != 0)
                sb.AppendLine("--- guest words of the hottest EE blocks (PC  word  x64 offset)");
            for (int i = 0; i < hotBlocks.Count && i < 5; i++)
                EE.JITx86.JITx86ExecutableMemory.AppendEeBlockWords(sb, hotBlocks[i].Key);
        }

        private static int HexDigit(char c) =>
            c >= '0' && c <= '9' ? c - '0' : c >= 'A' && c <= 'F' ? c - 'A' + 10 : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;

        // module!export for native frames: the nearest named export at or below the address
        // when it is close enough to be the containing function, else module+offset.
        private static readonly Dictionary<long, (uint[] Rvas, string[] Names)> exportTables = new();

        private static string NativeName(long address)
        {
            int m = NativeModuleIndex(address);
            if (m < 0)
                return "?";
            long moduleBase = nativeModuleBase[m];
            if (!exportTables.TryGetValue(moduleBase, out var table))
            {
                table = ReadExports((byte*)moduleBase);
                exportTables[moduleBase] = table;
            }
            uint rva = (uint)(address - moduleBase);
            int lo = 0, hi = table.Rvas.Length - 1, found = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (table.Rvas[mid] <= rva) { found = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (found >= 0 && rva - table.Rvas[found] < 0x800)
                return $"{nativeModuleName[m]}!{table.Names[found]}";
            return $"{nativeModuleName[m]}+0x{rva:X}";
        }

        private static (uint[] Rvas, string[] Names) ReadExports(byte* b)
        {
            byte* opt = b + *(int*)(b + 0x3C) + 0x18;
            uint dirRva = *(uint*)(opt + 0x70);
            uint dirSize = *(uint*)(opt + 0x74);
            if (dirRva == 0)
                return (Array.Empty<uint>(), Array.Empty<string>());
            byte* dir = b + dirRva;
            uint nameCount = *(uint*)(dir + 0x18);
            uint* functions = (uint*)(b + *(uint*)(dir + 0x1C));
            uint* nameRvas = (uint*)(b + *(uint*)(dir + 0x20));
            ushort* ordinals = (ushort*)(b + *(uint*)(dir + 0x24));
            var rvas = new List<uint>((int)nameCount);
            var names = new List<string>((int)nameCount);
            for (uint i = 0; i < nameCount; i++)
            {
                uint fn = functions[ordinals[i]];
                if (fn >= dirRva && fn < dirRva + dirSize)
                    continue; // forwarder string, not code
                rvas.Add(fn);
                names.Add(Marshal.PtrToStringAnsi((IntPtr)(b + nameRvas[i])) ?? "?");
            }
            uint[] r = rvas.ToArray();
            string[] n = names.ToArray();
            Array.Sort(r, n);
            return (r, n);
        }

        private static string Describe(long rip)
        {
            string? emitted = EE.JITx86.JITx86ExecutableMemory.DescribeAddress(rip);
            if (emitted != null)
                return emitted;
            string? managed = ManagedCodeMap.Describe(rip);
            if (managed != null)
                return managed;
            // GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | UNCHANGED_REFCOUNT
            if (GetModuleHandleExW(0x4 | 0x2, (IntPtr)rip, out IntPtr module) && module != IntPtr.Zero)
            {
                char* name = stackalloc char[260];
                uint length = GetModuleFileNameW(module, name, 260);
                string path = new string(name, 0, (int)length);
                return $"{System.IO.Path.GetFileName(path)} +0x{rip - module.ToInt64():X} (managed or runtime code if this is the .NET host)";
            }
            return "unknown (not in the JIT arena or a loaded module: managed JIT code)";
        }

        // ---- Managed code ranges ---------------------------------------------------------

        // The runtime reports every method it compiles (start, size, name) as a JIT event;
        // this keeps those ranges so a sampled RIP in managed code names its method. Each
        // tier of a method is its own range. The cost is one event per compiled method.
        private sealed class ManagedCodeMap : System.Diagnostics.Tracing.EventListener
        {
            private const int MethodLoadVerboseEventId = 143;
            private const long JitKeyword = 0x10;

            private static ManagedCodeMap? listener;
            private static readonly object gate = new();
            private static readonly List<long> starts = new(65536);
            private static readonly List<int> sizes = new(65536);
            private static readonly List<string> names = new(65536);

            // Sorted copy taken when a profile is written.
            private static long[] snapStarts = Array.Empty<long>();
            private static int[] snapSizes = Array.Empty<int>();
            private static string[] snapNames = Array.Empty<string>();

            internal static int SnapshotCount => snapStarts.Length;

            internal static void Start() => listener ??= new ManagedCodeMap();

            protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource eventSource)
            {
                if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
                    EnableEvents(eventSource, System.Diagnostics.Tracing.EventLevel.Verbose,
                        (System.Diagnostics.Tracing.EventKeywords)JitKeyword);
            }

            protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
            {
                if (e.EventId != MethodLoadVerboseEventId || e.Payload == null || e.PayloadNames == null)
                    return;
                int startIndex = e.PayloadNames.IndexOf("MethodStartAddress");
                int sizeIndex = e.PayloadNames.IndexOf("MethodSize");
                int nsIndex = e.PayloadNames.IndexOf("MethodNamespace");
                int nameIndex = e.PayloadNames.IndexOf("MethodName");
                if (startIndex < 0 || sizeIndex < 0 || nameIndex < 0)
                    return;
                long start = (long)Convert.ToUInt64(e.Payload[startIndex]);
                int size = (int)Convert.ToUInt32(e.Payload[sizeIndex]);
                string? ns = nsIndex >= 0 ? e.Payload[nsIndex] as string : null;
                string? method = e.Payload[nameIndex] as string;
                if (start == 0 || size <= 0)
                    return;
                // "PX86.PS2Emulator.HWController.Gif" -> "Gif"; nested types keep "+Outer".
                if (ns != null)
                {
                    int dot = ns.LastIndexOf('.');
                    if (dot >= 0)
                        ns = ns.Substring(dot + 1);
                }
                string name = ns != null ? ns + "." + method : method ?? "?";
                lock (gate)
                {
                    starts.Add(start);
                    sizes.Add(size);
                    names.Add(name);
                }
            }

            internal static void Snapshot()
            {
                lock (gate)
                {
                    int n = starts.Count;
                    long[] s = starts.ToArray();
                    int[] z = sizes.ToArray();
                    string[] m = names.ToArray();
                    // Later entries win on equal starts (a recompiled tier reusing the address).
                    int[] order = new int[n];
                    for (int i = 0; i < n; i++)
                        order[i] = i;
                    Array.Sort(order, (a, b) => s[a] != s[b] ? s[a].CompareTo(s[b]) : a.CompareTo(b));
                    snapStarts = new long[n];
                    snapSizes = new int[n];
                    snapNames = new string[n];
                    for (int i = 0; i < n; i++)
                    {
                        snapStarts[i] = s[order[i]];
                        snapSizes[i] = z[order[i]];
                        snapNames[i] = m[order[i]];
                    }
                }
            }

            internal static string? Describe(long rip)
            {
                long[] s = snapStarts;
                int lo = 0, hi = s.Length - 1, found = -1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (s[mid] <= rip) { found = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                // The nearest start at or below the RIP, walking back over shorter ranges
                // that ended before it (a method's tiers can sit side by side).
                for (int i = found; i >= 0 && i > found - 8; i--)
                    if (rip < s[i] + snapSizes[i])
                        return $"{snapNames[i]} +0x{rip - s[i]:X}";
                return null;
            }
        }
    }
}
