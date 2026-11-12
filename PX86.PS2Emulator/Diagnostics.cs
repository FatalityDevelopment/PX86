using System;
using System.Linq;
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
        // Register exits by register: A+D/REGLIST register at its number, a PACKED
        // descriptor at 0x80 + descriptor.
        // Counters each written by one thread only, kept off each other's cache lines: the
        // emulation thread's and the GS worker's bumped side by side ping-ponged a line
        // between the cores on every increment. 64 bytes of padding on both sides.
        internal static class Emu
        {
            private static long pad0, pad1, pad2, pad3, pad4, pad5, pad6, pad7;
            internal static long FrontPackedCalls, FrontPackedQwords, FrontPackedFallbackCalls;
            internal static long FrontExitRegister, FrontExitPrepare, FrontExitFull, FrontExitMark;
            internal static long FrontPrimsQueued, FrontBatchesFlushed, FrontRegisterWrites, FrontSetStates, FrontSetTargets;
            internal static long ClutRequestsElided;
            internal static long XgkickPublishes, XgkickPublishQwords, XgkickStagedQueued, XgkickNativeHandovers;
            internal static long XgkickForcedPublishes, XgkickForcedQwords;
            private static long pad8, pad9, pad10, pad11, pad12, pad13, pad14, pad15;
            internal static long Touch() => pad0 + pad1 + pad2 + pad3 + pad4 + pad5 + pad6 + pad7 + pad8 + pad9 + pad10 + pad11 + pad12 + pad13 + pad14 + pad15;
        }
        internal static class Worker
        {
            private static long pad0, pad1, pad2, pad3, pad4, pad5, pad6, pad7;
            internal static long AnalysesClampTwoWay;
            internal static long WaveBatchesClamped, WavesClamped, WaveBatchesAfail, WavesAfail, WaveBatchesFeedback, WavesFeedback;
            internal static long WavePrimsAfail, WaveBatchesAfailOneWave, WavePackedBatches, PackCoverageTests;
            internal static long UploadBarriersWithoutFragmentWait, UploadBarriersElided;
            private static long pad8, pad9, pad10, pad11, pad12, pad13, pad14, pad15;
            internal static long Touch() => pad0 + pad1 + pad2 + pad3 + pad4 + pad5 + pad6 + pad7 + pad8 + pad9 + pad10 + pad11 + pad12 + pad13 + pad14 + pad15;
        }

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

        // smartV2 VU1: the fast copy's assumed FMAC pipe per pair (three words each), kept when
        // a tool asks by allocating it, to compare with the run-time pipe.
        internal static uint[]? SmartV2FastPipes;
        // Per pair: the way in its fast pipe was taken from (-1 none), set with SmartV2FastPipes.
        internal static int[]? SmartV2FastBest;
        // The last present, per circuit (0, 1): what the display registers asked for and
        // which target image answered, with that image's valid rectangle before the
        // present filled what lies outside it from GS memory. Read by F10.
        internal static readonly int[] PresentCircuitInfo = new int[2 * 22];
        internal static int PresentMergeInfo;
        // The same, kept from the last present whose target did not hold the whole
        // scanned rectangle (the rest came from GS memory), and how many such presents.
        internal static readonly int[] PresentUncoveredInfo = new int[2 * 22];
        // Every drawn batch (and each present, Kind 1) into a fixed ring, for F10 to print
        // the last whole frames: target, texture and where its texels came from, blend.
        internal struct DrawRecord
        {
            public int Kind;               // 0 batch, 1 present
            public uint FrameKey, Fbw, FramePsm, FbMask, ZKey, ZPsm, BoundBase;
            public int OffX, OffY, BoundW, BoundH, BoundPhysW, BoundPhysH;
            public uint PrimClass;
            public bool FieldMode;
            public uint Flags;             // 1 ABE, 2 tex, 4 FST, 8 ZTE, 16 Z write, ZTST << 8, ATE << 12, ATST << 13, AFAIL << 16, DATE << 18, DATM << 19, AREF << 24
            public ulong Tex0, Tex1, Clamp, Alpha;
            public int SrcKind;            // 0 none, 1 decoded image, 2 render target, 3 8/4-bit overlay of a target, 4 VRAM in the shader
            public uint SrcBase, SrcFbw, SrcPsm;
            public int SrcW, SrcH, SrcX, SrcY;
            public int NeedX0, NeedY0, NeedX1, NeedY1;
            public int MinX, MinY, MaxX, MaxY, MinU, MinV, MaxU, MaxV;
            public int Vertices, Indices;
            public bool StqUnbounded;
            // The chosen source target's state (1 drawn since resolve, 2 alias pending, 4 dirty),
            // and another resident color target over the sampled pages holding pixels GS memory
            // does not (1 drawn since resolve, 2 alias pending, 8 the bound target); 0xFFFFFFFF none.
            public uint SrcState, LiveBase, LiveFbw, LivePsm, LiveState;
            // F10: effective draw bindings; these may differ from the GS register
            // snapshot when a deferred batch retained an earlier environment.
            public float DrawScale, SpriteSnap;
            public uint DrawMmag, DrawMmin, DrawMxl, DrawTexFlags, DrawWriteMask;
            public uint DrawBlendFlags, DrawFastVariant, DrawCurrentTex1Low;
            public uint TargetContentFlags;
            public int TargetDirtyRects;
            public int Serial;
        }
        internal static DrawRecord[] DrawRing = new DrawRecord[16384];
        // F10 records this many presented frames (draws and the presented images).
        internal const int F10Frames = 16;
        private static int drawRingArmStart = -1;
        internal static void RingEvent(int kind, uint key, uint writeBase, uint fbw, uint psm, int a, int b, int c, int d, uint flags)
        {
            if (DrawRingArmed <= 0) return;
            ref DrawRecord r = ref DrawRing[DrawRingPos & (DrawRing.Length - 1)];
            DrawRingPos++;
            r = default;
            r.Kind = kind; r.FrameKey = key; r.BoundBase = writeBase; r.Fbw = fbw; r.FramePsm = psm;
            r.MinX = a; r.MinY = b; r.MaxX = c; r.MaxY = d; r.Flags = flags;
        }
        internal static int DrawRingPos;
        // Batches go into the ring only after an F10 press: presents left to record (0 =
        // off). At the last one the GS worker writes the frames next to the zip.
        internal static int DrawRingArmed;
        private static string drawRingFile;
        internal static int PresentUncoveredMerge;
        internal static long PresentUncoveredCount;
        // Iterations the PACKED kernel ran through its steady-state strip path.
        internal static readonly long* SteadyStripIterations = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8);
        // Cold code start per pair (fast, live), set with SmartV2LastCodePos.
        internal static int[]? SmartV2LastColdPos;
        internal static IntPtr SmartV2LastImage; internal static int SmartV2LastLength, SmartV2LastPairs; internal static int[]? SmartV2LastCodePos;
        // GPU worker.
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
        // AFAIL two-pass batches, by what decides them. 64 open-addressed slots, no allocation.
        internal struct AfailRow
        {
            public uint Atst, Aref, Afail, Ztst, Channels, Tfx, Tcc, TexPsm;
            public bool ZWrite, Blend, Textured, Used;
            public long Batches, Prims;
        }
        internal static readonly AfailRow[] AfailRows = new AfailRow[64];
        // AFAIL primitives by AlphaOutcome: 0 undecided, 1 all pass, 2 all fail.
        internal static readonly long[] AfailOutcomes = new long[3];
        // Texture decode dispatches by why, then (+8) the texels they cover.
        internal static readonly long[] DecodeReasons = new long[16];
        // "data changed" decodes: [0] content identified by an upload but new to this key, [1] no upload identity.
        internal static readonly long[] ContentDecodes = new long[8];
        private static readonly long[] contentDecodesBefore = new long[8];
        private static readonly string[] ContentDecodeNames = { null, null,
            "parked image of this content+palette brought back and grown (decode of the rest)",
            "CLUT loads named by upload content", "CLUT loads named by VRAM generation",
            "palette-changed decodes of a mip chain (no content path)",
            "palette-changed decodes: no parked image of this content+palette",
            "parked image of this content+palette found, window differs" };
        private static readonly string[] DecodeReasonNames = { "new entry", "palette new to this entry", "palette ping-pong (the one before)",
            "data changed", "grew valid rect", "window replaced", "streaming texture: sampled from VRAM, not decoded (draws)",
            "content seen before: decoded image reused, no decode" };
        internal static void AfailBatch(uint atst, uint aref, uint afail, uint ztst, bool zWrite, uint channels,
            bool blend, bool textured, ulong tex0, int prims)
        {
            uint tfx = (uint)((tex0 >> 35) & 3UL), tcc = (uint)((tex0 >> 34) & 1UL), texPsm = (uint)((tex0 >> 20) & 0x3FUL);
            uint h = atst * 31u ^ aref * 17u ^ afail * 7u ^ ztst * 3u ^ channels * 5u ^ tfx * 11u ^ texPsm * 13u ^ (zWrite ? 19u : 0u) ^ (blend ? 23u : 0u);
            for (int probe = 0; probe < AfailRows.Length; probe++)
            {
                ref AfailRow r = ref AfailRows[(int)((h + (uint)probe) & 63u)];
                if (r.Used && !(r.Atst == atst && r.Aref == aref && r.Afail == afail && r.Ztst == ztst &&
                    r.Channels == channels && r.Tfx == tfx && r.Tcc == tcc && r.TexPsm == texPsm &&
                    r.ZWrite == zWrite && r.Blend == blend && r.Textured == textured))
                    continue;
                r.Used = true;
                r.Atst = atst; r.Aref = aref; r.Afail = afail; r.Ztst = ztst; r.Channels = channels;
                r.Tfx = tfx; r.Tcc = tcc; r.TexPsm = texPsm; r.ZWrite = zWrite; r.Blend = blend; r.Textured = textured;
                r.Batches++; r.Prims += prims;
                return;
            }
        }
        private static void AppendAfailRows(StringBuilder sb, AfailRow[] before, long[] outcomesBefore, long[] decodesBefore, double seconds)
        {
            sb.AppendLine("===== AFAIL primitives per second by alpha outcome, and texture decodes by reason");
            for (int i = 0; i < 3; i++)
                sb.AppendLine($"{(long)((AfailOutcomes[i] - outcomesBefore[i]) / seconds),12:N0}  {new[] { "undecided", "every fragment passes: one pass", "every fragment fails: one pass" }[i]}");
            for (int i = 0; i < DecodeReasonNames.Length; i++)
                sb.AppendLine($"{(long)((DecodeReasons[i] - decodesBefore[i]) / seconds),12:N0} decodes {(long)((DecodeReasons[8 + i] - decodesBefore[8 + i]) / seconds),14:N0} texels  {DecodeReasonNames[i]}");
            sb.AppendLine($"{(long)((ContentDecodes[0] - contentDecodesBefore[0]) / seconds),12:N0}   of the data-changed decodes: upload-hashed content new to its TEX0 key");
            sb.AppendLine($"{(long)((ContentDecodes[1] - contentDecodesBefore[1]) / seconds),12:N0}   of the data-changed decodes: no upload hash covers the texels (format reinterpreted, split or GPU-written)");
            for (int i = 2; i < ContentDecodeNames.Length; i++)
                sb.AppendLine($"{(long)((ContentDecodes[i] - contentDecodesBefore[i]) / seconds),12:N0}   {ContentDecodeNames[i]}");
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine("===== AFAIL two-pass batches per second, by signature (top by primitives)");
            AfailRow[] now = (AfailRow[])AfailRows.Clone();
            for (int i = 0; i < now.Length; i++)
            {
                now[i].Batches -= before[i].Batches;
                now[i].Prims -= before[i].Prims;
            }
            Array.Sort(now, (a, b) => b.Prims.CompareTo(a.Prims));
            for (int i = 0; i < now.Length && i < 16 && now[i].Prims > 0; i++)
            {
                ref AfailRow r = ref now[i];
                sb.AppendLine($"{(long)(r.Prims / seconds),12:N0} prims {(long)(r.Batches / seconds),9:N0} batches  ATST {r.Atst} AREF 0x{r.Aref:X2} AFAIL {r.Afail} ZTST {r.Ztst} zwrite {(r.ZWrite ? 1 : 0)} channels {r.Channels:X} blend {(r.Blend ? 1 : 0)} tex {(r.Textured ? 1 : 0)} psm 0x{r.TexPsm:X2} TFX {r.Tfx} TCC {r.Tcc}");
            }
            sb.AppendLine();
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
        // Draw render-pass breaks by the VkHardwareRenderer.cs line that ended the pass,
        // and pipeline barriers by the line that asked for them.
        internal static readonly long[] RenderBreakByLine = new long[16384];
        // AddTranslatedDirtyBlocks calls and per-block iterations, by caller line (DIAG).
        internal static readonly long[] TranslatedDirtyCalls = new long[16384];
        internal static readonly long[] TranslatedDirtyBlocks = new long[16384];
        // UpdateTargetIfDirty imports (and their dirty rects), by caller line; depth at 16384 + line (DIAG).
        internal static readonly long[] TargetUpdateCalls = new long[32768];
        internal static readonly long[] TargetUpdateRects = new long[32768];
        // Mid-frame rollovers (a new frame slot before present), by caller line (DIAG).
        internal static readonly long[] RolloverByLine = new long[32768];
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
            RingEvent(8, key, (uint)kind, fbw, psm, w, h, line, extra1, (uint)extra2);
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

        // DIAG: the last color-target content events (GPU worker), for F10's present section:
        //   1 alias-pending import (whole deferred-alias rect from GS memory), 2 dirty-rect
        //   import from GS memory (rect count, union), 3 marked alias-pending by another
        //   surface's draw (writer base/psm, write rect), 4 retired, 5 invalidating write.
        private const int TargetRingSize = 512, TargetRingInts = 10;
        private static readonly int[] targetRing = new int[TargetRingSize * TargetRingInts];
        private static int targetRingPos;
        internal static void TargetEvent(int kind, uint targetBase, int x0, int y0, int x1, int y1, int a, int b, int line)
        {
            int o = (targetRingPos & (TargetRingSize - 1)) * TargetRingInts;
            targetRing[o] = kind; targetRing[o + 1] = (int)targetBase; targetRing[o + 2] = x0; targetRing[o + 3] = y0;
            targetRing[o + 4] = x1; targetRing[o + 5] = y1; targetRing[o + 6] = a; targetRing[o + 7] = b;
            targetRing[o + 8] = line; targetRing[o + 9] = PresentCount;
            targetRingPos++;
        }
        internal static int PresentCount;

        private static void AppendTargetRing(StringBuilder sb, uint base1, uint base2)
        {
            string[] names = { "", "alias-pending import", "dirty import", "marked alias-pending", "retired", "invalidating write" };
            sb.AppendLine($"color-target content events for the present targets (last {TargetRingSize}, present #{PresentCount} now):");
            int end = targetRingPos, start = Math.Max(0, end - TargetRingSize), shown = 0;
            for (int i = start; i < end; i++)
            {
                int o = (i & (TargetRingSize - 1)) * TargetRingInts;
                uint tb = (uint)targetRing[o + 1];
                if (tb != base1 && tb != base2)
                    continue;
                int k = targetRing[o];
                string detail = k == 2 ? $"rects={targetRing[o + 6]}" :
                    k == 3 || k == 5 ? $"writer base=0x{(uint)targetRing[o + 6]:X} psm=0x{targetRing[o + 7]:X2}" : "";
                sb.AppendLine($"  present #{targetRing[o + 9]} {names[k]} base=0x{tb:X} [{targetRing[o + 2]},{targetRing[o + 3]})-[{targetRing[o + 4]},{targetRing[o + 5]}) {detail} line {targetRing[o + 8]}");
                if (++shown == 120)
                    break;
            }
        }

        // kind 9: the write (base, width, PSM, W x H), the target it retired, the line of
        // the invalidation rule and of InvalidateVideoMem's caller.
        internal static void SurfaceInvalidation(uint writeBase, uint writeWidthPixels, uint writePsm, int w, int h,
            uint targetBase, int callerLine, [System.Runtime.CompilerServices.CallerLineNumber] int ruleLine = 0) =>
            SurfaceEventWithRing(targetBase, w, h, writeWidthPixels, writePsm, ruleLine, writeBase, callerLine);
        private static void SurfaceEventWithRing(uint targetBase, int w, int h, uint writeWidthPixels, uint writePsm,
            int ruleLine, uint writeBase, int callerLine)
        {
            SurfaceEvent(9, targetBase, w, h, writeWidthPixels, writePsm, ruleLine, (int)writeBase, callerLine);
            RingEvent(3, targetBase, writeBase, writeWidthPixels, writePsm, ruleLine, 0, w, h, 0);
            TargetEvent(5, targetBase, 0, 0, w, h, (int)writeBase, (int)writePsm, ruleLine);
        }

        // Vector route (emulation thread): VIF1 MFIFO walks, the tags they visit and the
        // empty-ring stops among them; VIF chain pauses by [channel | 2 if MFIFO]; DMAC
        // channel resumes; XGKICK publications into PATH1, their qwords, and those that
        // could not drain straight to the GS (queued in the PATH1 ring).
        // The walk's counters are native: the emitted VIF1 MFIFO walk (VIFx86Walk) counts
        // into the same block the managed walk does.
        internal static readonly long* WalkCounters = AllocLines(8 * 64); // cache lines of their own
        internal static ref long Vif1MfifoCalls => ref WalkCounters[0];
        internal static ref long Vif1MfifoTagVisits => ref WalkCounters[1];
        internal static ref long Vif1MfifoEmpty => ref WalkCounters[2];
        internal static readonly long* VifChainPauses = WalkCounters + 4;
        internal static readonly long[] DmaResumes = new long[16];
        // A forced XGKICK drain's publications (E bit, superseding XGKICK, VIF flush) sent
        // through the emitted publish, and their qwords.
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
        internal static readonly long* NativeXgkick = AllocLines(8 * 2); // cache lines of their own

        // Emulation-thread counters bumped millions of times a second: whole 64-byte lines,
        // so no other thread's data shares one.
        private static long* AllocLines(int bytes)
        {
            nuint size = (nuint)((bytes + 63) & ~63);
            long* p = (long*)System.Runtime.InteropServices.NativeMemory.AlignedAlloc(size, 64);
            System.Runtime.InteropServices.NativeMemory.Clear(p, size);
            return p;
        }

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
        private static readonly int[] slotFirstTimed = NewSlotArray();
        private static readonly int[] slotLastOpened = NewSlotArray();
        private static int[] NewSlotArray()
        {
            int[] a = new int[VkGsDevice.FramesInFlight];
            System.Array.Fill(a, -1);
            return a;
        }
        private static readonly int[] slotTimedEnd = new int[VkGsDevice.FramesInFlight];
        private static readonly ulong[] timestampScratch = new ulong[2 * VkGsDevice.MaxSubmitsPerSlot];
        private static ulong gpuBusyEnd;
        // GPU busy: the union of the command buffers' [begin, end] intervals. Timeline: how
        // far the GPU clock moved across them (~1000 ms per second when sane). Readback: the
        // readback's own command buffer, and the GPU idle right before it.
        internal static long GpuExecNs, GpuTimelineNs, GpuIntervalsDropped;
        internal static long ReadbackTailGpuNs, ReadbackGpuIdleNs, ReadbackTimedCount;

        // ---- GPU time by category (marks, only while a profile window is open) -----------
        // The renderer names what it is about to record (GpuCategory); a timestamp is written
        // at every change of category and at each command buffer's start and end. The time
        // between a mark and the next one in the same command buffer belongs to the first
        // mark's category: completion to completion, so overlap is attributed to whatever
        // finished it.
        internal const int GpuCatOther = 0, GpuCatDraw = 1, GpuCatFeedback = 2, GpuCatDecode = 3, GpuCatClut = 4,
            GpuCatResolve = 5, GpuCatImport = 6, GpuCatUpload = 7, GpuCatPresent = 8, GpuCatClamp = 9, GpuCatCount = 10;
        internal static readonly string[] GpuCatNames = { "other", "draws", "feedback-pass draws (self/destination reads)",
            "texture decodes", "CLUT loads", "resolves to GS memory", "imports into targets", "image uploads", "present", "color clamps" };
        internal static readonly long[] GpuCatNs = new long[GpuCatCount];
        private const int MarksPerSlot = 32768;
        private static VkQueryPool markPool;
        private static readonly int[] markCount = new int[VkGsDevice.FramesInFlight];
        private static readonly byte[] markCat = new byte[VkGsDevice.FramesInFlight * MarksPerSlot];
        private static readonly ulong[] markScratch = new ulong[MarksPerSlot];
        private static int currentGpuCat;

        // Per-category GPU time ("GPU ms: draws/imports/..."): a timestamp at every category
        // switch, read back per frame slot. Opt-in: with thousands of switches a frame (Area 51)
        // the readback took ~40% of the GPU worker and the profile measured mostly itself.
        private static readonly bool GpuCategoryMarks = Environment.GetEnvironmentVariable("PX86_PS2_PROFILE_GPUCAT") == "1";

        internal static void GpuCategory(VkGsDevice device, int cat)
        {
            if (!timestampsArmed || !GpuCategoryMarks || markPool == VkQueryPool.Null || cat == currentGpuCat)
                return;
            currentGpuCat = cat;
            WriteMark(device, device.CurrentCommandBuffer, device.CurrentFrameSlot, (byte)cat);
        }

        private static void WriteMark(VkGsDevice device, VkCommandBuffer cmd, int slot, byte cat)
        {
            int n = markCount[slot];
            if (n >= MarksPerSlot)
                return;
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.AllCommands, markPool, (uint)(slot * MarksPerSlot + n));
            markCat[slot * MarksPerSlot + n] = cat;
            markCount[slot] = n + 1;
        }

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
            var markInfo = new VkQueryPoolCreateInfo
            {
                queryType = VkQueryType.Timestamp,
                queryCount = (uint)(VkGsDevice.FramesInFlight * MarksPerSlot),
            };
            if (device.Api.vkCreateQueryPool(in markInfo, out markPool) != VkResult.Success)
                markPool = VkQueryPool.Null;
            timestampNsPerTick = period;
            timestampMask = validBits >= 64 ? ulong.MaxValue : (1UL << (int)validBits) - 1UL;
        }

        internal static void GpuTimestampsDestroy(VkGsDevice device)
        {
            if (timestampPool != VkQueryPool.Null)
                device.Api.vkDestroyQueryPool(timestampPool);
            timestampPool = VkQueryPool.Null;
            if (markPool != VkQueryPool.Null)
                device.Api.vkDestroyQueryPool(markPool);
            markPool = VkQueryPool.Null;
        }

        private static uint TimestampQuery(int slot, int index) => (uint)(2 * (slot * VkGsDevice.MaxSubmitsPerSlot + index));

        // Right after vkBeginCommandBuffer of command buffer `index` of the slot.
        internal static void GpuTimestampOpen(VkGsDevice device, VkCommandBuffer cmd, int slot, int index)
        {
            if (!timestampsArmed || timestampPool == VkQueryPool.Null)
                return;
            if (slotFirstTimed[slot] < 0)
            {
                slotFirstTimed[slot] = index;
                // The slot's marks, reset once by its first timed command buffer (outside any
                // rendering, which a reset may not be inside); its later buffers only write.
                if (markPool != VkQueryPool.Null)
                {
                    device.Api.vkCmdResetQueryPool(cmd, markPool, (uint)(slot * MarksPerSlot), MarksPerSlot);
                    markCount[slot] = 0;
                }
            }
            slotLastOpened[slot] = index;
            uint q = TimestampQuery(slot, index);
            device.Api.vkCmdResetQueryPool(cmd, timestampPool, q, 2);
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.TopOfPipe, timestampPool, q);
            if (markPool != VkQueryPool.Null && GpuCategoryMarks)
                WriteMark(device, cmd, slot, (byte)currentGpuCat);
        }

        // Right before vkEndCommandBuffer of command buffer `index` of the slot.
        internal static void GpuTimestampClose(VkGsDevice device, VkCommandBuffer cmd, int slot, int index)
        {
            if (slotLastOpened[slot] != index || timestampPool == VkQueryPool.Null)
                return;
            device.Api.vkCmdWriteTimestamp2(cmd, VkPipelineStageFlags2.AllCommands, timestampPool, TimestampQuery(slot, index) + 1);
            slotTimedEnd[slot] = index + 1;
            if (markPool != VkQueryPool.Null && GpuCategoryMarks)
                WriteMark(device, cmd, slot, 255);
        }

        // The slot's work has retired. readback: its last pair is the readback's own buffer.
        internal static void GpuTimestampsHarvest(VkGsDevice device, int slot, bool readback)
        {
            int first = slotFirstTimed[slot];
            int n = slotTimedEnd[slot] - first;
            slotFirstTimed[slot] = -1;
            slotLastOpened[slot] = -1;
            slotTimedEnd[slot] = 0;
            int marks = markCount[slot];
            markCount[slot] = 0;
            if (first >= 0 && n > 0 && marks > 1 && markPool != VkQueryPool.Null)
            {
                fixed (ulong* m = markScratch)
                {
                    if (device.Api.vkGetQueryPoolResults(markPool, (uint)(slot * MarksPerSlot), (uint)marks,
                            (nuint)(8 * marks), m, 8, VkQueryResultFlags.Bit64) == VkResult.Success)
                    {
                        for (int i = 0; i + 1 < marks; i++)
                        {
                            byte cat = markCat[slot * MarksPerSlot + i];
                            if (cat == 255)
                                continue;
                            ulong a = m[i] & timestampMask, b = m[i + 1] & timestampMask;
                            if (b >= a && (b - a) * timestampNsPerTick < 1e9)
                                GpuCatNs[cat] += (long)((b - a) * timestampNsPerTick);
                        }
                    }
                }
            }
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
            // The GS draws of the next frames: recorded from the next present on, three whole
            // frames, then written as <zip name>_gs_draws.txt.
            drawRingFile = name.Substring(0, name.Length - 4) + "_gs_draws.txt";
            // Several frames of a busy game overflow the default ring; grow it before arming
            // (nothing is recorded while unarmed).
            if (DrawRing.Length < 262144)
                DrawRing = new DrawRecord[262144];
            drawRingArmStart = DrawRingPos;
            // F10Frames whole frames of draws, and each of those presented images as
            // <zip name>_frame_NN.png (Headless.StartFrameImages).
            Headless.StartFrameImages(System.IO.Path.Combine(System.IO.Path.GetFullPath("dumps"),
                name.Substring(0, name.Length - 4) + "_frame"), F10Frames + 1);
            DrawRingArmed = F10Frames + 1;
        }

        // GS worker, at the present that ends the armed recording.
        internal static void WriteDrawRing()
        {
            string text = BuildDrawRingText();
            string file = drawRingFile;
            new Thread(() =>
            {
                string root = System.IO.Path.GetFullPath("dumps");
                System.IO.Directory.CreateDirectory(root);
                System.IO.File.WriteAllText(System.IO.Path.Combine(root, file), text);
                ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[F10] GS draws -> dumps/{file}");
            }) { IsBackground = true, Name = "F10 draw writer" }.Start();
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
            {
                sb.AppendLine($"GS CSR=0x{gs.CSR:X8} IMR=0x{gs.IMR:X8} frames={gs.FrameCounter} gpuQueue={gs.GpuJobQueueDepth} " +
                    $"gpuParked={gs.GpuWorkerParked} gpuAlive={gs.GpuWorkerAlive}");
                GSState st = gs.state;
                sb.AppendLine($"GS PMODE=0x{st.PMODE:X16} SMODE2=0x{st.SMODE2:X16} BGCOLOR=0x{st.BGCOLOR:X8}");
                for (int c = 0; c < 2; c++)
                {
                    GSState.DisplayCircuit d = st.Display[c];
                    sb.AppendLine($"  circuit {c + 1}: DISPFB=0x{d.DISPFB:X16} DISPLAY=0x{d.DISPLAY:X16} DBP=0x{d.DBP:X} DBW={d.DBW} PSM=0x{d.PSM:X2} DBX={d.DBX} DBY={d.DBY} {d.Width}x{d.Height}");
                }
                for (int which = 0; which < 2; which++)
                {
                int m = which == 0 ? PresentMergeInfo : PresentUncoveredMerge;
                sb.AppendLine(which == 0
                    ? $"last present: slbg={(m & 1)} mmod={((m >> 1) & 1)} alp=0x{((m >> 8) & 0xFF):X2} detached views={((m >> 2) & 1)}"
                    : $"last present whose target did not cover the scan ({PresentUncoveredCount} such presents): slbg={(m & 1)} mmod={((m >> 1) & 1)} alp=0x{((m >> 8) & 0xFF):X2} detached views={((m >> 2) & 1)}");
                for (int c = 0; c < 2; c++)
                {
                    int[] p = which == 0 ? PresentCircuitInfo : PresentUncoveredInfo;
                    int o = c * 22;
                    sb.AppendLine($"  circuit {c + 1}: enabled={p[o]} dispfb=0x{(uint)p[o + 1]:X} width={p[o + 2]} psm=0x{p[o + 3]:X2} dbx={p[o + 4]} dby={p[o + 5]} scan {p[o + 6]}x{p[o + 7]}" +
                        (p[o + 8] == 0 ? " -> no target (background)" :
                        $" -> target base=0x{(uint)p[o + 9]:X} fbw={p[o + 10]} psm=0x{p[o + 11]:X2} {p[o + 12]}x{p[o + 13]} physical={p[o + 20]}x{p[o + 21]} source=({p[o + 14]},{p[o + 15]}) " +
                        $"valid={p[o + 16] >> 16}:[{(short)p[o + 16]},{(short)p[o + 17]})-[{(short)(p[o + 18])},{(short)p[o + 19]}) dirty={(p[o + 17] >> 16) & 0xFFFF}"));
                }
                }
                AppendTargetRing(sb, PresentCircuitInfo[8] != 0 ? (uint)PresentCircuitInfo[9] : uint.MaxValue,
                    PresentCircuitInfo[30] != 0 ? (uint)PresentCircuitInfo[31] : uint.MaxValue);
            }
            return sb.ToString();
        }

        // The draws of the last two whole frames in the ring (present to present).
        private static string BuildDrawRingText()
        {
            var sb = new StringBuilder();
            int end = DrawRingPos;
            int n = DrawRing.Length;
            int presentsSeen = 0, start = end;
            if (drawRingArmStart >= 0 && end - drawRingArmStart <= n)
                start = drawRingArmStart; // everything since F10 (or a harness switch) armed it
            else
                for (int i = end - 1; i >= Math.Max(0, end - n); i--)
                {
                    start = i;
                    if (DrawRing[i & (n - 1)].Kind == 1 && ++presentsSeen == 4)
                        break;
                }
            drawRingArmStart = -1;
            sb.AppendLine($"==== draws of the last frames ({end - start} records; xy in pixels, uv as tracked: texels*16 for STQ, raw for UV; internal scale {GS.Vulkan.VkSurfaceCache.RenderScale})");
            string[] kinds = { "none", "decoded", "target", "overlay", "vram" };
            for (int i = start; i < end; i++)
            {
                DrawRecord r = DrawRing[i & (n - 1)];
                if (r.Kind == 1)
                {
                    sb.AppendLine($"--- present (display base 0x{r.FrameKey:X} width {r.Fbw} psm 0x{r.FramePsm:X2})");
                    continue;
                }
                if (r.Kind == 2)
                {
                    sb.AppendLine($"{i - start,5} UPLOAD 0x{r.FrameKey:X6} fbw {r.Fbw} psm {r.FramePsm:X2} rect ({r.MinX},{r.MinY}) {r.MaxX}x{r.MaxY} skip {r.Flags & 1} direct {(r.Flags >> 1) & 1} pixels {r.BoundBase} from {r.Flags >> 2}");
                    continue;
                }
                if (r.Kind == 3)
                {
                    sb.AppendLine($"{i - start,5} RETIRE color 0x{r.FrameKey:X6} by write 0x{r.BoundBase:X6} fbw {r.Fbw} psm {r.FramePsm:X2} {r.MaxX}x{r.MaxY} line {r.MinX}");
                    continue;
                }
                if (r.Kind == 5)
                {
                    sb.AppendLine($"{i - start,5} RESOLVE 0x{r.FrameKey:X6} fbw {r.Fbw} psm {r.FramePsm:X2} rect ({r.MinX},{r.MinY}) {r.MaxX}x{r.MaxY} channels {r.Flags:X}");
                    continue;
                }
                if (r.Kind == 6)
                {
                    sb.AppendLine($"{i - start,5} IMPORT into 0x{r.FrameKey:X6} fbw {r.Fbw} psm {r.FramePsm & 0xFF:X2} rect ({r.MinX},{r.MinY}) {r.MaxX}x{r.MaxY} from 0x{r.BoundBase:X6} fbw {r.Flags} psm {(r.FramePsm >> 8) & 0xFF:X2} channels {r.FramePsm >> 16:X}");
                    continue;
                }
                if (r.Kind == 7)
                {
                    sb.AppendLine($"{i - start,5} GPUCOPY into 0x{r.FrameKey:X6} psm {r.FramePsm:X2} page ({r.MinX},{r.MinY}) from 0x{r.BoundBase:X6} channels {r.Flags:X}");
                    continue;
                }
                if (r.Kind == 8)
                {
                    string[] sk = { "?", "new color", "pooled color", "new depth", "pooled depth", "color retired", "depth retired", "color destroyed", "depth destroyed", "write-retire", "?", "?" };
                    sb.AppendLine($"{i - start,5} SURFACE {sk[Math.Min(11, (int)r.BoundBase)]} 0x{r.FrameKey:X6} fbw {r.Fbw} psm {r.FramePsm:X2} {r.MinX}x{r.MinY} line {r.MaxX} extra {r.MaxY:X}/{r.Flags:X}");
                    continue;
                }
                if (r.Kind == 10)
                {
                    sb.AppendLine($"{i - start,5} TEXFLUSH");
                    continue;
                }
                if (r.Kind == 9)
                {
                    sb.AppendLine($"{i - start,5} UPDATE 0x{r.FrameKey:X6} fbw {r.Fbw} psm {r.FramePsm:X2} rects {r.MinY} aliasPending {r.MaxX} from line {r.MinX}");
                    continue;
                }
                if (r.Kind == 4)
                {
                    sb.AppendLine($"{i - start,5} DIRTY 0x{r.FrameKey:X6} by write 0x{r.BoundBase:X6} fbw {r.Fbw} psm {r.FramePsm:X2} dirtyBefore {r.MinX} line {r.MaxX}");
                    continue;
                }
                uint f = r.Flags;
                sb.Append($"{i - start,5} s{r.Serial} FB 0x{r.FrameKey:X6} fbw {r.Fbw} psm {r.FramePsm:X2} msk {r.FbMask:X8} -> image 0x{r.BoundBase:X6} {r.BoundW}x{r.BoundH} physical {r.BoundPhysW}x{r.BoundPhysH} off ({r.OffX},{r.OffY})");
                sb.Append($" | Z 0x{r.ZKey:X6} psm {r.ZPsm:X2} zte {(f >> 3) & 1} ztst {(f >> 8) & 3} zw {(f >> 4) & 1}");
                sb.Append($" | xy [{r.MinX >> 4},{r.MinY >> 4}]-[{r.MaxX >> 4},{r.MaxY >> 4}] xy12.4 [{r.MinX},{r.MinY}]-[{r.MaxX},{r.MaxY}] prim {r.PrimClass} field {(r.FieldMode ? 1 : 0)} v {r.Vertices} i {r.Indices}");
                sb.Append($" | abe {f & 1} alpha {r.Alpha:X10} ate {(f >> 12) & 1}/{(f >> 13) & 7}/{f >> 24:X2}/afail {(f >> 16) & 3} date {(f >> 18) & 1}/{(f >> 19) & 1}");
                if ((f & 2) != 0)
                {
                    sb.Append($" | TEX0 {r.Tex0:X16} tbp 0x{(uint)(r.Tex0 & 0x3FFF) << 8:X6} tbw {(r.Tex0 >> 14) & 0x3F} psm {(r.Tex0 >> 20) & 0x3F:X2} {1 << (int)((r.Tex0 >> 26) & 0xF)}x{1 << (int)((r.Tex0 >> 30) & 0xF)} tfx {(r.Tex0 >> 35) & 3} tcc {(r.Tex0 >> 34) & 1}");
                    sb.Append($" TEX1 {r.Tex1:X} CLAMP {r.Clamp:X} {((f & 4) != 0 ? "uv" : "stq")} [{r.MinU},{r.MinV}]-[{r.MaxU},{r.MaxV}]{(r.StqUnbounded ? " unbounded" : "")} need [{r.NeedX0},{r.NeedY0}]-[{r.NeedX1},{r.NeedY1}]");
                    sb.Append($" src {kinds[r.SrcKind]}");
                    if (r.SrcKind != 0 && r.SrcKind != 4)
                        sb.Append($" 0x{r.SrcBase:X6} fbw {r.SrcFbw} psm {r.SrcPsm:X2} {r.SrcW}x{r.SrcH} at ({r.SrcX},{r.SrcY})");
                    if (r.SrcState != 0)
                        sb.Append($" [src state {r.SrcState}]");
                    if (r.LiveBase != 0xFFFFFFFFu)
                        sb.Append($" | LIVE OTHER TARGET 0x{r.LiveBase:X6} fbw {r.LiveFbw} psm {r.LivePsm:X2} state {r.LiveState}");
                }
                sb.Append($" | GPU scale {r.DrawScale:R} snap {r.SpriteSnap:R} MMAG {r.DrawMmag} MMIN {r.DrawMmin} MXL {r.DrawMxl} flags 0x{r.DrawTexFlags:X} mask 0x{r.DrawWriteMask:X8} blend 0x{r.DrawBlendFlags:X} fast {r.DrawFastVariant} currentTex1 0x{r.DrawCurrentTex1Low:X} targetState 0x{r.TargetContentFlags:X} dirtyRects {r.TargetDirtyRects}");
                sb.AppendLine();
            }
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
            long[] tdcBefore = (long[])TranslatedDirtyCalls.Clone();
            long[] tdbBefore = (long[])TranslatedDirtyBlocks.Clone();
            long[] tucBefore = (long[])TargetUpdateCalls.Clone();
            long[] rolBefore = (long[])RolloverByLine.Clone();
            long[] turBefore = (long[])TargetUpdateRects.Clone();
            long[] exitsBefore = (long[])FrontExitByRegister.Clone();
            long[] unpacksBefore = (long[])VifManagedUnpack.Clone();
            long[] stopsBefore = (long[])VifParserStops.Clone();
            long[] feedbackBefore = (long[])FeedbackReasons.Clone();
            SelfSampleRow[] selfBefore = (SelfSampleRow[])SelfSamples.Clone();
            AfailRow[] afailBefore = (AfailRow[])AfailRows.Clone();
            long[] outcomesBefore = (long[])AfailOutcomes.Clone();
            long[] decodesBefore = (long[])DecodeReasons.Clone();
            System.Array.Copy(ContentDecodes, contentDecodesBefore, ContentDecodes.Length);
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
            long[] tdcAfter = (long[])TranslatedDirtyCalls.Clone();
            long[] tdbAfter = (long[])TranslatedDirtyBlocks.Clone();
            long[] tucAfter = (long[])TargetUpdateCalls.Clone();
            long[] rolAfter = (long[])RolloverByLine.Clone();
            long[] turAfter = (long[])TargetUpdateRects.Clone();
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
            AppendByIndex(sb, "mid-frame rollovers (frame slot advanced before present) per second, by caller line",
                rolBefore, rolAfter, seconds, 12, i => $"line {i}");
            AppendByIndex(sb, "UpdateTargetIfDirty imports per second, by caller line (depth: separate)",
                tucBefore, tucAfter, seconds, 16, i => i >= 16384 ? $"line {i - 16384} depth" : $"line {i}");
            AppendByIndex(sb, "UpdateTargetIfDirty dirty rects imported per second, by caller line",
                turBefore, turAfter, seconds, 16, i => i >= 16384 ? $"line {i - 16384} depth" : $"line {i}");
            AppendByIndex(sb, "AddTranslatedDirtyBlocks calls per second, by caller line",
                tdcBefore, tdcAfter, seconds, 12, i => $"line {i}");
            AppendByIndex(sb, "AddTranslatedDirtyBlocks per-block iterations per second, by caller line",
                tdbBefore, tdbAfter, seconds, 12, i => $"line {i}");
            AppendByIndex(sb, "destination-reading batches per second, by why they read the destination",
                feedbackBefore, feedbackAfter, seconds, 24, FeedbackReasonLabel);
            AppendSelfSamples(sb, selfBefore, seconds);
            AppendAfailRows(sb, afailBefore, outcomesBefore, decodesBefore, seconds);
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
            "  their primitives", "  of them drawn as one wave", "  of them packed out of order", "  packer coverage tests (span walks)",
            "batches drawn as destination-reading feedback waves", "  their waves",
            "GS-memory reads over unresolved GPU draws (PX86_PS2_STALEREAD)",
            "alias dirty marks skipped (draw inside a rect the view already took)",
            "resolve-region adds", "  regions scanned",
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
            "GPU ns: other", "GPU ns: draws", "GPU ns: feedback-pass draws (self/destination reads)", "GPU ns: texture decodes",
            "GPU ns: CLUT loads", "GPU ns: resolves to GS memory", "GPU ns: imports into targets", "GPU ns: image uploads",
            "GPU ns: present", "GPU ns: color clamps",
        };

        public static long StaleVramReads; // DIAG
        public static long AliasMarksSkipped; // DIAG
        public static long RegionAdds, RegionScans; // DIAG

        private static long[] ReadCounters() => new long[]
        {
            VkHardwareRenderer.DrawCount, VkGsDevice.CmdRenderPassCount, VkGsDevice.CmdBarrierCount, VkGsDevice.CmdDispatchCount,
            VkGsDevice.SubmitCount, VkGsDevice.ClutLoadCount, VkGsDevice.ClutSnapshotCount, VkGsDevice.DecodeCount, VkGsDevice.UploadCount,
            VkHardwareRenderer.GpuBusyTicks, VkGsDevice.FenceWaitTicks, PS2Vulkan.PrimBatchWaitTicks, VkImageTransferQueue.RentWaitTicks,
            VkGsDevice.ReadbackCount, VkGsDevice.ReadbackWaitTicks,
            DownloadImageHits, DownloadImageOtherSource, DownloadReadOfWrittenPages, DownloadExactStreams,
            DownloadInvalidatedByDraw, DownloadInvalidatedByUpload, DownloadInvalidatedByCopy, DownloadInvalidatedByOther,
            GpuExecNs, ReadbackTailGpuNs, ReadbackGpuIdleNs, ReadbackTimedCount, GpuIntervalsDropped, GpuTimelineNs,
            Worker.UploadBarriersWithoutFragmentWait, Worker.UploadBarriersElided,
            Worker.AnalysesClampTwoWay,
            Worker.WaveBatchesClamped, Worker.WavesClamped, Worker.WaveBatchesAfail, Worker.WavesAfail, Worker.WavePrimsAfail, Worker.WaveBatchesAfailOneWave, Worker.WavePackedBatches, Worker.PackCoverageTests,
            Worker.WaveBatchesFeedback, Worker.WavesFeedback,
            StaleVramReads, AliasMarksSkipped, RegionAdds, RegionScans,
            Emu.FrontPackedCalls, Emu.FrontPackedQwords, Emu.FrontPackedFallbackCalls,
            Emu.FrontExitRegister, Emu.FrontExitPrepare, Emu.FrontExitFull, Emu.FrontExitMark,
            Emu.FrontPrimsQueued, Emu.FrontBatchesFlushed,
            Emu.FrontRegisterWrites, Emu.FrontSetStates, Emu.FrontSetTargets,
            Emu.ClutRequestsElided,
            Vif1MfifoCalls, Vif1MfifoTagVisits, Vif1MfifoEmpty,
            VifChainPauses[0], VifChainPauses[1], VifChainPauses[3],
            DmaResumes[0], DmaResumes[1], DmaResumes[2],
            DmaResumes[3] + DmaResumes[4] + DmaResumes[5] + DmaResumes[6] + DmaResumes[7] + DmaResumes[8] + DmaResumes[9],
            Emu.XgkickPublishes, Emu.XgkickPublishQwords, Emu.XgkickStagedQueued, Emu.XgkickNativeHandovers,
            NativeXgkick[0], NativeXgkick[1],
            VuCatchUps[0], VuCatchUpsFinished[0], VuCatchUps[1], VuCatchUpsFinished[1],
            Vif1Resumes[0], Vif1ResumesIdle[0], Vif1Resumes[1], Vif1ResumesIdle[1], Vif1Resumes[2], Vif1ResumesIdle[2], Vif1Resumes[3], Vif1ResumesIdle[3], Vif1Resumes[4], Vif1ResumesIdle[4], Vif1Resumes[5], Vif1ResumesIdle[5], Vif1Resumes[6], Vif1ResumesIdle[6], Vif1Resumes[7], Vif1ResumesIdle[7], Vif1Resumes[8], Vif1ResumesIdle[8], Vif1Resumes[9], Vif1ResumesIdle[9], Vif1Resumes[10], Vif1ResumesIdle[10], Vif1Resumes[11], Vif1ResumesIdle[11], Vif1Resumes[12], Vif1ResumesIdle[12], Vif1Resumes[13], Vif1ResumesIdle[13], Vif1Resumes[14], Vif1ResumesIdle[14],
            Vif1MfifoPauseSite[0], Vif1MfifoPauseSite[1], Vif1MfifoPauseSite[2], Vif1MfifoPauseSite[3], Vif1MfifoPauseSite[4], Vif1MfifoPauseSite[5],
            Emu.XgkickForcedPublishes, Emu.XgkickForcedQwords,
            WalkNative[WalkRan], WalkNative[WalkDeclined], WalkNative[WalkTagHandover], WalkNative[WalkTransferManaged],
            WalkNative[WalkTransferContinued], WalkNative[WalkTagWordsManaged], WalkNative[WalkTagWordsContinued], WalkNative[WalkMfifoEmpty],
            WalkNative[WalkCatchUpNative], WalkNative[WalkCatchUpNativeFinished], WalkNative[WalkRetained],
            GpuCatNs[0], GpuCatNs[1], GpuCatNs[2], GpuCatNs[3], GpuCatNs[4],
            GpuCatNs[5], GpuCatNs[6], GpuCatNs[7], GpuCatNs[8], GpuCatNs[9],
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
            for (int i = 0; i < hotBlocks.Count && i < 40; i++)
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
            // ---- Headless test harness (env-gated; nothing runs unless a variable is set) ----
        //   PX86_PS2_METRICSLOG  file: one block per second (VBS, FPS, metrics, GPU text)
        //   PX86_PS2_FRAMEDUMP   "v1,v2,...": VBlank counts (since the first VBlank of this
        //                        process) after which the next present's swapchain image is
        //                        written to <PX86_PS2_DUMPPREFIX or dumps/frame>_<v>.ppm
        //   PX86_PS2_PADSCRIPT   "v:button:value,...": PINE pad button index (0 Up .. 15 R3)
        //   PX86_PS2_PROFILE_AT  VBlank count that starts the Ctrl+F10 native profile
        //   PX86_PS2_EXIT_AFTER  VBlank count that ends the process (after pending dumps)
        // DIAG: PX86_PS2_GIFTRACE="from:to" vblanks -- GIF tags by path, TRXDIR (upload start)
        // and MSKPATH3 changes in arrival order, written as <prefix>_giftrace.txt.
        internal static class GifTrace
        {
            private static readonly string? spec = Environment.GetEnvironmentVariable("PX86_PS2_GIFTRACE");
            internal static readonly bool Enabled = spec != null;
            internal static readonly long From = Enabled ? long.Parse(spec!.Split(':')[0]) : 0;
            internal static readonly long To = Enabled ? long.Parse(spec!.Split(':')[1]) : 0;
            private static readonly StringBuilder sb = new();
            internal static bool On => Enabled && Headless.VBlankNow >= From && Headless.VBlankNow <= To;
            internal static unsafe void Add(string s)
            {
                uint count = PX86.PS2Emulator.EE.EE.instance != null ? PX86.PS2Emulator.EE.EE.instance.CPr[9] : 0u;
                lock (sb) sb.Append(Headless.VBlankNow).Append(' ').Append(count).Append(' ').AppendLine(s);
            }
            internal static void Write(string path) { lock (sb) try { System.IO.File.WriteAllText(path, sb.ToString()); } catch { } }
        }

        internal static class Headless
        {
            internal static readonly bool FlushBarrier = Environment.GetEnvironmentVariable("PX86_PS2_FLUSH_BARRIER") == "1";
            internal static readonly bool NoMappedPage = Environment.GetEnvironmentVariable("PX86_PS2_NO_MAPPED_PAGE") == "1";
            internal static readonly bool NoOverlay = Environment.GetEnvironmentVariable("PX86_PS2_NO_OVERLAY") == "1";
            internal static readonly bool OverlayAnyBlocks = Environment.GetEnvironmentVariable("PX86_PS2_OVERLAY_ANY") == "1";
            internal static readonly bool NoVu0Carry = Environment.GetEnvironmentVariable("PX86_PS2_NO_VU0CARRY") == "1";
            internal static readonly bool NoMacroGprKeep = Environment.GetEnvironmentVariable("PX86_PS2_NO_MACROGPR") == "1";
            internal static readonly string? MetricsLog = Environment.GetEnvironmentVariable("PX86_PS2_METRICSLOG");
            private static readonly long[] dumpAt = ParseList(Environment.GetEnvironmentVariable("PX86_PS2_FRAMEDUMP"));
            internal static readonly string DumpPrefix = Environment.GetEnvironmentVariable("PX86_PS2_DUMPPREFIX") ??
                System.IO.Path.Combine(AppContext.BaseDirectory, "dumps", "frame");
            private static readonly (long At, int Button, float Value)[] pad = ParsePad(Environment.GetEnvironmentVariable("PX86_PS2_PADSCRIPT"));
            private static readonly long profileAt = ParseOne(Environment.GetEnvironmentVariable("PX86_PS2_PROFILE_AT"));
            private static readonly long[] drawDumpAt = ParseList(Environment.GetEnvironmentVariable("PX86_PS2_DRAWDUMP_AT"));
            private static readonly long exitAfter = ParseOne(Environment.GetEnvironmentVariable("PX86_PS2_EXIT_AFTER"));
            internal static readonly bool Active = Environment.GetEnvironmentVariable("PX86_PS2_DUMPRANGE") != null || MetricsLog != null || drawDumpAt.Length != 0 || Environment.GetEnvironmentVariable("PX86_PS2_SETSIZE") != null || TargetDump.Active || dumpAt.Length != 0 || pad.Length != 0 || profileAt > 0 || exitAfter > 0;
            private static long vblanks;
            internal static long VBlankNow => vblanks;
            private static int padPos, dumpPos;
            private static readonly long rangeStart = ParseOne(Environment.GetEnvironmentVariable("PX86_PS2_DUMPRANGE")?.Split(':')[0]);
            private static readonly int rangeCount = (int)ParseOne(Environment.GetEnvironmentVariable("PX86_PS2_DUMPRANGE")?.Split(':').ElementAtOrDefault(1));
            private static volatile int rangeLeft;
            private static int rangeSeq;
            private static volatile string? pngPrefix;
            // F10: the next `count` presented images as PNG files <prefix>_NN.png.
            internal static void StartFrameImages(string prefix, int count)
            {
                rangeSeq = 0;
                pngPrefix = prefix;
                rangeLeft = count;
            }
            private static volatile int dumpRequested; // VBlank label of a requested dump, 0 none
            internal static int DumpsPending;
            private static VkBuffer dumpBuffer; private static VkDeviceMemory dumpMemory; private static void* dumpMapped;
            private static int dumpW, dumpH, dumpLabel; private static VkFormat dumpFormat;

            private static long[] ParseList(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return Array.Empty<long>();
                var l = new List<long>();
                foreach (string p in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (long.TryParse(p, out long x)) l.Add(x);
                l.Sort();
                return l.ToArray();
            }
            private static long ParseOne(string? v) => long.TryParse(v, out long x) ? x : 0;
            private static (long, int, float)[] ParsePad(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return Array.Empty<(long, int, float)>();
                var l = new List<(long, int, float)>();
                foreach (string p in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string[] f = p.Split(':');
                    if (f.Length == 3 && long.TryParse(f[0], out long a) && int.TryParse(f[1], out int b) &&
                        float.TryParse(f[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float c))
                        l.Add((a, b, c));
                }
                l.Sort((x, y) => x.Item1.CompareTo(y.Item1));
                return l.ToArray();
            }

            // Emulation thread, at each VBlank start.
            internal static void OnVBlank()
            {
                if (!Active) return;
                long v = ++vblanks;
                while (padPos < pad.Length && pad[padPos].At <= v)
                {
                    var c = HWController.Sio2.instance?.controllers[0, 0];
                    c?.SetInputButton(pad[padPos].Button, pad[padPos].Value);
                    padPos++;
                }
                while (dumpPos < dumpAt.Length && dumpAt[dumpPos] <= v)
                {
                    Interlocked.Increment(ref DumpsPending);
                    dumpRequested = (int)dumpAt[dumpPos];
                    dumpPos++;
                }
                TargetDump.OnVBlank(v);
                if (rangeStart > 0 && v == rangeStart)
                    rangeLeft = rangeCount;
                // PX86_PS2_SETSIZE="vblank=render_size;..." -- a live Render Size change, as
                // committing it in the settings UI does (Program.LoadSettings).
                if (setSize != null)
                    foreach (string part in setSize.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = part.IndexOf('=');
                        if (eq > 0 && long.TryParse(part.AsSpan(0, eq), out long at) && at == v)
                        {
                            string value = part.Substring(eq + 1);
                            if (value.StartsWith("scale:", StringComparison.Ordinal) &&
                                float.TryParse(value.AsSpan(6), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float k))
                            {
                                GS.Vulkan.VkSurfaceCache.RequestedRenderScale = k;
                                GS.Vulkan.VkSurfaceCache.RequestedRenderLines = 0;
                                continue;
                            }
                            GS.Vulkan.VkSurfaceCache.RequestedRenderScale = PX86.Menus.ConsoleSettings.Playstation2.RenderScaleOf(value);
                            GS.Vulkan.VkSurfaceCache.RequestedRenderLines = PX86.Menus.ConsoleSettings.Playstation2.RenderLinesOf(value);
                        }
                    }
                if (profileAt > 0 && v == profileAt)
                    StartProfile();
                if (Array.IndexOf(drawDumpAt, v) >= 0)
                {
                    drawRingFile = System.IO.Path.GetFullPath($"{DumpPrefix}_draws_{v}.txt");
                    if (DrawRing.Length < 262144)
                        DrawRing = new DrawRecord[262144];
                    DrawRingArmed = 3;
                }
                if (GifTrace.Enabled && v == GifTrace.To + 1)
                    GifTrace.Write($"{DumpPrefix}_giftrace.txt");
                if (exitAfter > 0 && v >= exitAfter)
                {
                    for (int i = 0; i < 400 && (Volatile.Read(ref DumpsPending) != 0 || Volatile.Read(ref profiling) != 0); i++)
                        Thread.Sleep(25);
                    if (MetricsLog != null)
                        try { System.IO.File.AppendAllText(MetricsLog, $"EXIT at vblank {v}\n"); } catch { }
                    Environment.Exit(0);
                }
            }

            internal static int ScaleChanges;
            // PX86_PS2_PIPECACHE_DIR: a private pipeline cache / recipe directory for test runs.
            internal static readonly string? PipelineCacheDir = Environment.GetEnvironmentVariable("PX86_PS2_PIPECACHE_DIR");
            internal static long PipelineCompiles, PipelineCompileTicks, PipelineCompileMaxTicks;
            internal static long PipelineFallbacks, SyncPipelineCompiles;
            internal static void PipelineFallback() => Interlocked.Increment(ref PipelineFallbacks);
            internal static void SyncPipelineCompile() => Interlocked.Increment(ref SyncPipelineCompiles);
            internal static void PipelineCompiled(long ticks)
            {
                PipelineCompiles++; PipelineCompileTicks += ticks;
                if (ticks > PipelineCompileMaxTicks) PipelineCompileMaxTicks = ticks;
            }
            internal static readonly bool NoNativeSample = Environment.GetEnvironmentVariable("PX86_PS2_NO_NATIVE_SAMPLE") == "1";
            internal static readonly float PcoExtra = float.TryParse(Environment.GetEnvironmentVariable("PX86_PS2_PCO_EXTRA"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float pco) ? pco : 0f;
            internal static readonly bool LogPasses = Environment.GetEnvironmentVariable("PX86_PS2_LOGPASSES") == "1";
            internal static void Log(string line)
            {
                try { System.IO.File.AppendAllText(DumpPrefix + "_log.txt", $"v{vblanks} {line}{Environment.NewLine}"); } catch { }
            }
            private static readonly string? setSize = Environment.GetEnvironmentVariable("PX86_PS2_SETSIZE");
            // DIAG: event counters incremented by emitted code (null unless the metrics log is on).
            // 0 VU0 sync entries, 1 of them with debt (ran), 2 VU0 run entries, 3 VU0 budget
            // entries (all runs, incl. finish/wait), 4 EE gate sync calls, 5 EE gate finish calls,
            // 6 EE gate wait calls.
            internal static readonly unsafe long* NativeCounters = Environment.GetEnvironmentVariable("PX86_PS2_NATIVECOUNTERS") == "1"
                ? (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16, 8) : null;
            internal static readonly string[] NativeCounterNames =
                { "vu0Sync", "vu0SyncDebt", "vu0Run", "vu0Budget", "eeGateSync", "eeGateFinish", "eeGateWait", "eeGateRunning", "eeGateDebt" };
            internal static unsafe string TakeNativeCounters()
            {
                if (NativeCounters == null) return "";
                var sb = new StringBuilder();
                for (int i = 0; i < NativeCounterNames.Length; i++)
                    sb.Append(' ').Append(NativeCounterNames[i]).Append(' ').Append(Interlocked.Exchange(ref NativeCounters[i], 0));
                return sb.ToString();
            }
            internal static void LogSecond(double vbs, double fps, string metrics, string gpu)
            {
                if (MetricsLog == null) return;
                try
                {
                    System.IO.File.AppendAllText(MetricsLog,
                        $"=== vblank {vblanks} VBS {vbs:0.0} FPS {fps:0.0} scale {GS.Vulkan.VkSurfaceCache.RenderScale:0.0000} scaleChanges {ScaleChanges} pipelines {Interlocked.Exchange(ref PipelineCompiles, 0)} compileMs {Interlocked.Exchange(ref PipelineCompileTicks, 0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} maxCompileMs {Interlocked.Exchange(ref PipelineCompileMaxTicks, 0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} fallbacks {Interlocked.Exchange(ref PipelineFallbacks, 0)} syncCompiles {Interlocked.Exchange(ref SyncPipelineCompiles, 0)}{TakeNativeCounters()} flagFlushes {EE.JITx86.X86BlockEmitter.FlagAdvanceFlushes}\n{metrics}\n{gpu}\n");
                }
                catch { }
            }

            // GS worker, inside PresentDisplay with the swapchain image in ColorAttachmentOptimal.
            internal static void RecordDump(VkGsDevice device, VkCommandBuffer cmd)
            {
                int label = dumpRequested;
                // PX86_PS2_DUMPRANGE="vblank:count": every present from that VBlank on.
                if (label == 0 && rangeLeft > 0 && dumpBuffer == VkBuffer.Null)
                {
                    label = 1000000 + rangeSeq++;
                    rangeLeft--;
                    Interlocked.Increment(ref DumpsPending);
                    dumpRequested = label;
                }
                if (label == 0 || dumpBuffer != VkBuffer.Null) return;
                dumpRequested = 0;
                int w = device.SwapchainWidth, h = device.SwapchainHeight;
                dumpBuffer = device.CreateBuffer((ulong)w * (ulong)h * 4, VkBufferUsageFlags.TransferDst,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out dumpMemory, out dumpMapped);
                dumpW = w; dumpH = h; dumpLabel = label; dumpFormat = device.SwapchainFormat;
                device.ImageBarrier(device.CurrentSwapchainImage, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
                var region = new VkBufferImageCopy
                {
                    bufferRowLength = (uint)w,
                    bufferImageHeight = (uint)h,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageExtent = new VkExtent3D((uint)w, (uint)h, 1),
                };
                device.Api.vkCmdCopyImageToBuffer(cmd, device.CurrentSwapchainImage, VkImageLayout.TransferSrcOptimal, dumpBuffer, 1, &region);
                device.ImageBarrier(device.CurrentSwapchainImage, VkImageLayout.TransferSrcOptimal, VkImageLayout.ColorAttachmentOptimal,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
            }

            // GS worker, after the frame was submitted.
            internal static void WriteDump(VkGsDevice device)
            {
                if (dumpBuffer == VkBuffer.Null) return;
                device.WaitIdle();
                bool bgr = dumpFormat == VkFormat.B8G8R8A8Unorm || dumpFormat == VkFormat.B8G8R8A8Srgb;
                byte[] rgb = new byte[dumpW * dumpH * 3];
                byte* src = (byte*)dumpMapped;
                for (int i = 0, n = dumpW * dumpH; i < n; i++)
                {
                    rgb[i * 3 + 0] = src[i * 4 + (bgr ? 2 : 0)];
                    rgb[i * 3 + 1] = src[i * 4 + 1];
                    rgb[i * 3 + 2] = src[i * 4 + (bgr ? 0 : 2)];
                }
                device.Api.vkDestroyBuffer(dumpBuffer);
                device.Api.vkFreeMemory(dumpMemory);
                dumpBuffer = VkBuffer.Null;
                string? png = pngPrefix;
                if (png != null && dumpLabel >= 1000000)
                {
                    // BGRA for the PNG writer, encoded off the GS worker.
                    int w = dumpW, h = dumpH, index = dumpLabel - 1000000;
                    byte[] bgra = new byte[w * h * 4];
                    for (int i = 0, n = w * h; i < n; i++)
                    {
                        bgra[i * 4 + 0] = rgb[i * 3 + 2];
                        bgra[i * 4 + 1] = rgb[i * 3 + 1];
                        bgra[i * 4 + 2] = rgb[i * 3 + 0];
                        bgra[i * 4 + 3] = 255;
                    }
                    if (rangeLeft == 0)
                        pngPrefix = null;
                    new Thread(() =>
                    {
                        try { GS.GSBitmapWriter.WritePng32($"{png}_{index:D2}.png", w, h, bgra); } catch { }
                    }) { IsBackground = true, Name = "F10 frame writer" }.Start();
                    Interlocked.Decrement(ref DumpsPending);
                    return;
                }
                try
                {
                    string path = $"{DumpPrefix}_{dumpLabel}.ppm";
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    using var f = System.IO.File.Create(path);
                    f.Write(Encoding.ASCII.GetBytes($"P6\n{dumpW} {dumpH}\n255\n"));
                    f.Write(rgb);
                }
                catch { }
                Interlocked.Decrement(ref DumpsPending);
            }
        }
            // ---- Target dumps (PX86_PS2_TGTDUMP="vblank:serial,..."): the bound color target
        // image just before draw #serial (counted from the frame's first draw record) of the
        // frame that follows VBlank `vblank`, written as <prefix>_tgt_<vblank>_<serial>_<base>.ppm
        // (RGB) and .pgm (alpha in GS units, clamped to 255). Arms the draw ring for that frame.
        internal static class TargetDump
        {
            private static readonly (long V, int Serial, uint Base, uint Psm, uint Fbw)[] requests = Parse(Environment.GetEnvironmentVariable("PX86_PS2_TGTDUMP"));
            internal static readonly bool Active = requests.Length != 0;
            internal static volatile int ArmedLabel; // vblank label whose next frame is captured
            private static int frameLabel; // GS worker: label of the frame being captured, 0 none
            internal static int FrameSerial;
            private static readonly List<(VkBuffer Buf, VkDeviceMemory Mem, nint Map, int W, int H, string Name, bool Depth)> pending = new();

            // A depth target's depth aspect (D32 float), written as a 16-bit PGM of depth * 65535.
            internal static void CaptureDepth(VkGsDevice device, VkImage image, int w, int h, uint baseBytes)
            {
                VkBuffer buf = device.CreateBuffer((ulong)w * (ulong)h * 4, VkBufferUsageFlags.TransferDst,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out VkDeviceMemory mem, out void* map);
                device.ImageBarrier(image, VkImageLayout.General, VkImageLayout.General,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead,
                    VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);
                var region = new VkBufferImageCopy
                {
                    bufferRowLength = (uint)w,
                    bufferImageHeight = (uint)h,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                    imageExtent = new VkExtent3D((uint)w, (uint)h, 1),
                };
                device.Api.vkCmdCopyImageToBuffer(device.CurrentCommandBuffer, image, VkImageLayout.General, buf, 1, &region);
                device.ImageBarrier(image, VkImageLayout.General, VkImageLayout.General,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);
                pending.Add((buf, mem, (nint)map, w, h, $"{Headless.DumpPrefix}_tgt_{frameLabel}_{FrameSerial - 1}_{baseBytes:X6}_{pending.Count}_z", true));
            }

            // vblank:serial[:baseHex:psmHex:fbw] -- without a base, the bound color target.
            private static (long, int, uint, uint, uint)[] Parse(string? v)
            {
                if (string.IsNullOrWhiteSpace(v)) return Array.Empty<(long, int, uint, uint, uint)>();
                var l = new List<(long, int, uint, uint, uint)>();
                foreach (string p in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string[] f = p.Split(':');
                    if (f.Length >= 2 && long.TryParse(f[0], out long a) && int.TryParse(f[1], out int b))
                    {
                        uint bs = 0xFFFFFFFFu, ps = 0, fw = 0;
                        if (f.Length >= 5)
                        {
                            bs = Convert.ToUInt32(f[2], 16); ps = Convert.ToUInt32(f[3], 16); fw = uint.Parse(f[4]);
                        }
                        l.Add((a, b, bs, ps, fw));
                    }
                }
                return l.ToArray();
            }

            internal static void OnVBlank(long v)
            {
                foreach (var r in requests)
                    if (r.V == v)
                    {
                        ArmedLabel = (int)v;
                        if (DrawRingArmed <= 0)
                        {
                            drawRingFile = System.IO.Path.GetFullPath($"{Headless.DumpPrefix}_draws_{v}.txt");
                            DrawRingArmed = 3;
                        }
                        Interlocked.Increment(ref Headless.DumpsPending);
                        return;
                    }
            }

            // GS worker, at each present (before it is recorded).
            internal static void OnPresent()
            {
                // A repeated present with no draws does not end the captured frame.
                if (frameLabel != 0 && FrameSerial == 0)
                    return;
                FrameSerial = 0;
                frameLabel = ArmedLabel;
                ArmedLabel = 0;
            }

            // GS worker, before a draw batch is recorded; returns true when this batch's
            // bound target should be copied first.
            // Requests for this batch: (base, psm, fbw), base 0xFFFFFFFF = the bound target.
            internal static readonly List<(uint Base, uint Psm, uint Fbw)> Wanted = new();
            internal static bool Want()
            {
                int serial = FrameSerial++;
                Wanted.Clear();
                if (frameLabel == 0) return false;
                foreach (var r in requests)
                    if (r.V == frameLabel && r.Serial == serial)
                        Wanted.Add((r.Base, r.Psm, r.Fbw));
                return Wanted.Count != 0;
            }

            internal static void Capture(VkGsDevice device, VkImage image, int w, int h, uint baseBytes)
            {
                VkBuffer buf = device.CreateBuffer((ulong)w * (ulong)h * 8, VkBufferUsageFlags.TransferDst,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out VkDeviceMemory mem, out void* map);
                device.ImageBarrier(image, VkImageLayout.General, VkImageLayout.General,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead);
                var region = new VkBufferImageCopy
                {
                    bufferRowLength = (uint)w,
                    bufferImageHeight = (uint)h,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageExtent = new VkExtent3D((uint)w, (uint)h, 1),
                };
                device.Api.vkCmdCopyImageToBuffer(device.CurrentCommandBuffer, image, VkImageLayout.General, buf, 1, &region);
                device.ImageBarrier(image, VkImageLayout.General, VkImageLayout.General,
                    VkPipelineStageFlags2.Transfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
                pending.Add((buf, mem, (nint)map, w, h, $"{Headless.DumpPrefix}_tgt_{frameLabel}_{FrameSerial - 1}_{baseBytes:X6}_{pending.Count}", false));
            }

            // GS worker, after a present was submitted.
            internal static void Flush(VkGsDevice device)
            {
                if (pending.Count == 0) return;
                device.WaitIdle();
                foreach (var p in pending)
                {
                    if (p.Depth)
                    {
                        float* z = (float*)p.Map;
                        byte[] d16 = new byte[p.W * p.H * 2];
                        for (int i = 0; i < p.W * p.H; i++)
                        {
                            int v = Math.Clamp((int)MathF.Round(z[i] * 65535f), 0, 65535);
                            d16[i * 2] = (byte)(v >> 8); d16[i * 2 + 1] = (byte)v;
                        }
                        try
                        {
                            using var f = System.IO.File.Create(p.Name + ".pgm");
                            f.Write(Encoding.ASCII.GetBytes($"P5\n{p.W} {p.H}\n65535\n")); f.Write(d16);
                        }
                        catch { }
                        device.Api.vkDestroyBuffer(p.Buf);
                        device.Api.vkFreeMemory(p.Mem);
                        continue;
                    }
                    Half* src = (Half*)p.Map;
                    byte[] rgb = new byte[p.W * p.H * 3];
                    byte[] a = new byte[p.W * p.H];
                    for (int i = 0; i < p.W * p.H; i++)
                    {
                        for (int c = 0; c < 3; c++)
                            rgb[i * 3 + c] = (byte)Math.Clamp((int)MathF.Round((float)src[i * 4 + c] * 255f), 0, 255);
                        a[i] = (byte)Math.Clamp((int)MathF.Round((float)src[i * 4 + 3] * 128f), 0, 255);
                    }
                    try
                    {
                        using (var f = System.IO.File.Create(p.Name + ".ppm"))
                        { f.Write(Encoding.ASCII.GetBytes($"P6\n{p.W} {p.H}\n255\n")); f.Write(rgb); }
                        using (var f = System.IO.File.Create(p.Name + ".pgm"))
                        { f.Write(Encoding.ASCII.GetBytes($"P5\n{p.W} {p.H}\n255\n")); f.Write(a); }
                    }
                    catch { }
                    device.Api.vkDestroyBuffer(p.Buf);
                    device.Api.vkFreeMemory(p.Mem);
                }
                pending.Clear();
                Interlocked.Decrement(ref Headless.DumpsPending);
            }
        }
    }
}
