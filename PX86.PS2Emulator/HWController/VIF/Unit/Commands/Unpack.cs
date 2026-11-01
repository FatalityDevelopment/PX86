using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;


namespace PX86.PS2Emulator.HWController
{
    internal sealed partial class Vif
    {
        // Below this a V3-32 run is cheaper inline than through the emitted routine:
        // the call and its argument setup cost more than the instructions they save.
        private const int V3NativeVectorThreshold = 16;

        private sealed unsafe partial class VifUnit
        {
            private void DecodeAndWriteUnpack()
            {
                // Where this command's payload actually lives. Normally the staging
                // buffer, but when the whole payload was already sitting contiguously in
                // the retained input the drain points this straight at it and the copy
                // into staging never happens -- see DrainUnpackPayloadNative.
                byte* payloadSource = unpackDecodeSource != null ? unpackDecodeSource : unpackPayload;
                // Vectors a native kernel already wrote; the scalar decoder below starts after them.
                uint scalarStartVector = 0u;

                uint cmd = pendingCommandCode;
                uint vn = (cmd >> 2) & 0x3u;
                uint vl = cmd & 0x3u;
                bool isV45 = cmd == 0x6F || cmd == 0x7F;
                int sourceComponents = (int)vn + 1;
                int bitsPerComponent = vl switch
                {
                    0 => 32,
                    1 => 16,
                    2 => 8,
                    _ => isV45 ? 16 : 32
                };

                uint cl = cycle & 0xFFu;
                uint wl = (cycle >> 8) & 0xFFu;
                if (wl == 0) wl = 256;

                // unpackWordIndex is already a VU data-memory word index.
                // Do not treat it as a vector index and multiply by four again.
                uint baseVector = (unpackWordIndex >> 2) & dataQwordMask;
                bool useMask = (cmd & 0x10u) != 0;
                bool isFill = cl < wl;
                bool zeroV2W = vn == 1u && vl == 0u && (unpackStartAligned & 1) != 0;
                // Fill/skip timing and STMASK selection are independent.  The MASK
                // matrix is consulted only when UNPACK CMD bit 4 is set; fill mode
                // changes source advancement but does not implicitly enable masking.
                bool applyMask = useMask;
                Diagnostics.VifManagedUnpack[(id << 9) | (int)((cmd & 0x1Fu) << 4) | (int)((mode & 3u) << 2) | (cl == wl ? 0 : isFill ? 1 : 2)]++; // DIAG

                // The overwhelmingly common V4-32 / no-mask / mode-0 / 1:1 cycle case
                // is already laid out exactly as VU data memory expects it.  Do not
                // decode sixteen bytes through four component reads and four managed
                // WriteVuDataWord calls per vector.  Move the whole UNPACK payload in
                // one or two native copies (two only when the VU data ring wraps).
                // MODE 3 is dst = src with ROW left holding the last vector written, so
                // it is the same bulk copy as MODE 0 plus one store afterwards.
                if (cmd == 0x6Cu && (mode == 0u || mode == 3u) && !useMask && cl == wl && unpackVectorCount != 0)
                {
                    uint[] targetData = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (targetData != null)
                    {
                        int destinationWord = (int)((baseVector << 2) & dataWordMask);
                        int totalWords = checked((int)unpackVectorCount << 2);
                        int availableWords = Math.Min(totalWords, unpackPayloadOffset >> 2);
                        int copiedWords = 0;

                        while (copiedWords < availableWords)
                        {
                            int dst = (destinationWord + copiedWords) & (int)dataWordMask;
                            // The second Min is a permanent hardening clamp: the native
                            // copy has no destination bounds check of its own, so any
                            // future geometry bug becomes a wrap glitch, never a
                            // silent adjacent-heap overwrite.
                            int chunkWords = Math.Min(availableWords - copiedWords, (int)dataWordCount - dst);
                            chunkWords = Math.Min(chunkWords, targetData.Length - dst);
                            if (chunkWords <= 0)
                                break;
                            fixed (uint* destinationData = targetData)
                                NativeHelpers.Copy(
                                    (nuint)payloadSource,
                                    (uint)(copiedWords << 2),
                                    (nuint)destinationData,
                                    (uint)(dst << 2),
                                    (uint)(chunkWords << 2));
                            /*
                            if (id == 1)
                            */
                            copiedWords += chunkWords;
                        }

                        // MODE 3 ends with ROW holding the last vector it wrote.
                        if (mode == 3u && copiedWords >= 4)
                        {
                            uint* lastVector = (uint*)(payloadSource + ((copiedWords - 4) << 2));
                            row[0] = lastVector[0];
                            row[1] = lastVector[1];
                            row[2] = lastVector[2];
                            row[3] = lastVector[3];
                        }

                        // Preserve the generic decoder's zero-padding semantics if a
                        // malformed/short payload ever reaches this point.  Normal DMA
                        // UNPACK packets take only the native-copy path above.
                        if (availableWords == totalWords)
                            return;
                    }
                }

                // The unmasked, untransformed matrix: S, V2 and V4 at 32/16/8 bits. One
                // emitted routine per format, each a five-instruction loop, because every
                // one of these is a single SSE conversion per vector. This is what the
                // generic decoder below used to do a hundred-plus instructions a vector for
                // -- ReadBits, Extend, a switch per component, WriteLane -- and it is the
                // bulk of what VIF spends its time on.
                if (!useMask && mode == 0u && cl == wl && unpackVectorCount != 0)
                {
                    nint directRoutine = NativeHelpers.GetVifUnpackDirect(
                        cmd, unpackZeroExtend, out int directSourceBytes, zeroV2W);
                    uint[] directTarget = directRoutine == 0 ? null
                        : id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (directTarget != null)
                    {
                        int directVectors = checked((int)unpackVectorCount);
                        int directAvailable = unpackPayloadOffset / directSourceBytes;
                        if (directAvailable < directVectors)
                            directVectors = directAvailable;

                        int directDone = 0;
                        fixed (uint* directBase = directTarget)
                        {
                            while (directDone < directVectors)
                            {
                                int dst = (int)(((baseVector + (uint)directDone) << 2) & dataWordMask);

                                // Only the VU data ring can split a run, and it splits it
                                // once, so this is normally a single call for the whole
                                // UNPACK.
                                int run = directVectors - directDone;
                                int ringVectors = ((int)dataWordCount - dst) >> 2;
                                if (ringVectors < run) run = ringVectors;
                                int arrayVectors = (directTarget.Length - dst) >> 2;
                                if (arrayVectors < run) run = arrayVectors;
                                if (run <= 0)
                                    break;

                                NativeHelpers.VifUnpackDirect(
                                    directRoutine,
                                    payloadSource + (directDone * directSourceBytes),
                                    directBase + dst,
                                    (nuint)run);

                                directDone += run;
                            }
                        }

                        // Anything short of the full count keeps the decoder's zero-padding
                        // semantics by falling through, same rule as the V4-32 copy.
                        if (directDone == (int)unpackVectorCount)
                            return;
                    }
                }

                // Skip mode (CL > WL), unmasked, no transform. Every format here used to
                // reach the generic decoder for one reason only -- CL != WL -- and pay about
                // two hundred managed operations a vector for what is a single SSE convert.
                // Skip mode changes the DESTINATION ADDRESS and nothing else: WL vectors are
                // written contiguously, then the destination advances by CL-WL vectors. So
                // these are the 1:1 routines plus a write-group counter.
                //
                // The run must not wrap the VU data ring: a constant stride cannot express a
                // wrap, so a run that would cross the end falls through to the decoder that
                // handles it. Normal UNPACKs land well inside their buffer.
                if (!useMask && mode == 0u && cl > wl && wl != 0u && unpackVectorCount != 0)
                {
                    nint strideRoutine = NativeHelpers.GetVifUnpackDirectStrided(
                        cmd, unpackZeroExtend, out int strideSourceBytes, zeroV2W);
                    uint[] strideTarget = strideRoutine == 0 || strideSourceBytes == 0 ? null
                        : id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (strideTarget != null)
                    {
                        int strideVectors = checked((int)unpackVectorCount);
                        int strideAvailable = unpackPayloadOffset / strideSourceBytes;
                        if (strideAvailable < strideVectors)
                            strideVectors = strideAvailable;

                        if (strideVectors > 0)
                        {
                            // How far the last write reaches, in destination vectors: one CL
                            // step per completed write group, plus the vectors of a partial
                            // group. A run that ends exactly on a group boundary does not pay
                            // that group's skip, so it spans WL past the last full step.
                            int fullGroups = strideVectors / (int)wl;
                            int remainder = strideVectors % (int)wl;
                            long spanVectors = remainder != 0
                                ? (long)fullGroups * cl + remainder
                                : ((long)fullGroups - 1) * cl + wl;

                            long lastVector = (long)baseVector + spanVectors;
                            if (spanVectors > 0 && lastVector <= dataQwordCount &&
                                lastVector * 4 <= strideTarget.Length)
                            {
                                fixed (uint* strideBase = strideTarget)
                                {
                                    NativeHelpers.VifUnpackDirectStrided(
                                        strideRoutine,
                                        payloadSource,
                                        strideBase + ((baseVector << 2) & dataWordMask),
                                        (nuint)strideVectors,
                                        (nuint)wl,
                                        (nuint)((cl - wl) << 4));
                                }

                                // Short of the declared count keeps the decoder's
                                // zero-padding semantics by falling through, same rule as
                                // the 1:1 paths.
                                if (strideVectors == (int)unpackVectorCount)
                                    return;
                            }
                        }
                    }
                }

                // Fill mode (CL < WL) deliberately stays in the decoder below.
                // Hardware does not broadcast the last consumed source vector into the
                // WL-CL fill slots. Once CL source vectors have been consumed, the input
                // pointer stops advancing, so each fill slot observes the NEXT unread
                // source vector. The old native fill kernel implemented the former
                // behavior and therefore cannot be used here.

                // V3-32, no transform. The highest-volume UNPACK a game issues -- vertex
                // positions and normals -- and until now the one common format with NO fast
                // path at all: every guard above tests vn <= 1 or an explicit V4 command, so
                // vn == 2 always fell through to the generic per-component bit reader.
                //
                // It cannot be a flat bulk copy like V4-32 because of the W lane. V3 consumes
                // only XYZ, but the 128-bit write exposes the NEXT source word as W, except
                // where hardware writes zero -- and for 32-bit components that exception is a
                // plain parity on the vector index against the packet's start alignment,
                // which is exactly what ShouldZeroV3W below computes. Regular enough to loop.
                //
                // The final vector is left to the generic decoder on purpose: its W peeks a
                // word past the payload, and falling through already handles it.
                if (cmd == 0x68u && mode == 0u && !useMask && cl == wl && unpackVectorCount != 0)
                {
                    uint[] targetData = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (targetData != null)
                    {
                        int v3Aligned = unpackStartAligned;
                        if (v3Aligned < 1 || v3Aligned > 4)
                            v3Aligned = 4;
                        int v3WZeroParity = v3Aligned & 1;

                        int v3SourceWords = unpackPayloadOffset >> 2;
                        int v3Vectors = checked((int)unpackVectorCount);
                        uint* v3Source = (uint*)payloadSource;
                        int v3Written = 0;

                        // How many vectors the payload can supply at all: each needs three
                        // words and the last one peeks a fourth. Computed ONCE -- it only
                        // depends on the payload, and a division inside the chunk loop cost
                        // more than the routine saved whenever a run was only a few vectors.
                        int v3PayloadLimit = (v3SourceWords - 1) / 3;
                        if (v3PayloadLimit < v3Vectors)
                            v3Vectors = v3PayloadLimit;

                        // After that clamp the only thing left to chunk on is the VU data
                        // ring wrapping, which happens at most once, so this is normally a
                        // single call for the whole UNPACK.
                        fixed (uint* v3Destination = targetData)
                        {
                            while (v3Written < v3Vectors)
                            {
                                int dst = (int)(((baseVector + (uint)v3Written) << 2) & dataWordMask);

                                int run = v3Vectors - v3Written;
                                int ringVectors = ((int)dataWordCount - dst) >> 2;
                                if (ringVectors < run) run = ringVectors;
                                int arrayVectors = (targetData.Length - dst) >> 2;
                                if (arrayVectors < run) run = arrayVectors;
                                if (run <= 0)
                                    break;

                                // The routine is about five instructions a vector against
                                // eight inline, but a call is twenty-odd cycles, so it only
                                // pays once a run is big enough to amortise it. Short runs --
                                // and a lot of UNPACKs are only a few vectors -- stay inline.
                                if (run >= V3NativeVectorThreshold)
                                {
                                    // The routine counts parity from its own zero, so a run
                                    // starting on an odd vector takes the flipped variant.
                                    NativeHelpers.VifUnpackV3_32(
                                        v3Source + (v3Written * 3), v3Destination + dst,
                                        (nuint)run, v3WZeroParity ^ (v3Written & 1));
                                }
                                else
                                {
                                    uint* s3 = v3Source + (v3Written * 3);
                                    uint* d3 = v3Destination + dst;
                                    for (int i = 0; i < run; i++, s3 += 3, d3 += 4)
                                    {
                                        d3[0] = s3[0];
                                        d3[1] = s3[1];
                                        d3[2] = s3[2];
                                        d3[3] = ((v3Written + i) & 1) != v3WZeroParity ? 0u : s3[3];
                                    }
                                }

                                v3Written += run;
                            }

                            // The tail vector, whose W is the word after the payload: real
                            // only when the payload runs past it, zero otherwise. Written
                            // here rather than entering the scalar decoder for one vector,
                            // which every V3-32 UNPACK used to do.
                            if (v3Written == (int)unpackVectorCount - 1 &&
                                (unpackPayloadOffset & 3) == 0 &&
                                v3Written * 3 + 3 <= v3SourceWords)
                            {
                                int dst = (int)(((baseVector + (uint)v3Written) << 2) & dataWordMask);
                                if (dst + 4 <= targetData.Length)
                                {
                                    uint* s3 = v3Source + (v3Written * 3);
                                    uint* d3 = v3Destination + dst;
                                    d3[0] = s3[0];
                                    d3[1] = s3[1];
                                    d3[2] = s3[2];
                                    d3[3] = (v3Written & 1) != v3WZeroParity || v3Written * 3 + 4 > v3SourceWords
                                        ? 0u : s3[3];
                                    v3Written++;
                                }
                            }
                        }

                        if (v3Written == (int)unpackVectorCount)
                            return;
                        // Only a malformed short payload or an out-of-array write is left.
                        scalarStartVector = (uint)v3Written;
                    }
                }

                // V3-16 and V3-8, no transform. No native kernel exists for them, so every
                // vector went through the scalar decoder's per-component loop, format
                // ternaries, lane loop and mode chain -- around a hundred operations to
                // place four words. With the format fixed here it is three loads, a W rule
                // and four stores. Same W rules as the scalar decoder (ShouldZeroV3W);
                // anything this loop does not reach (a short payload, a write past the
                // array) resumes in the scalar decoder at the vector it stopped on.
                if ((cmd == 0x69u || cmd == 0x6Au) && mode == 0u && !useMask && cl == wl &&
                    unpackVectorCount != 0 && (unpackPayloadOffset & 3) == 0)
                {
                    uint[] v3nTarget = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (v3nTarget != null)
                    {
                        int v3nAligned = unpackStartAligned;
                        if (v3nAligned < 1 || v3nAligned > 4)
                            v3nAligned = 4;
                        int v3nLength = unpackPayloadOffset;
                        int v3nWords = v3nTarget.Length;
                        int v3nDone = 0;

                        fixed (uint* v3nBase = v3nTarget)
                        {
                            if (cmd == 0x69u)
                            {
                                // XYZ in the payload; W is either fully in or fully out,
                                // since the length is a whole number of words.
                                int v3nLimit = v3nLength / 6;
                                if (v3nLimit > (int)unpackVectorCount)
                                    v3nLimit = (int)unpackVectorCount;
                                ushort* s = (ushort*)payloadSource;
                                for (; v3nDone < v3nLimit; v3nDone++, s += 3)
                                {
                                    int dst = (int)(((baseVector + (uint)v3nDone) << 2) & dataWordMask);
                                    if (dst + 4 > v3nWords)
                                        break;
                                    uint* d = v3nBase + dst;
                                    int k = v3nDone + 1;
                                    bool zeroW = ((((k >> 2) + 1 + (4 - v3nAligned)) & 3) == 0 && (k & 1) == 0) ||
                                        v3nDone * 6 + 8 > v3nLength;
                                    if (unpackZeroExtend)
                                    {
                                        d[0] = s[0];
                                        d[1] = s[1];
                                        d[2] = s[2];
                                        d[3] = zeroW ? 0u : s[3];
                                    }
                                    else
                                    {
                                        d[0] = (uint)(int)(short)s[0];
                                        d[1] = (uint)(int)(short)s[1];
                                        d[2] = (uint)(int)(short)s[2];
                                        d[3] = zeroW ? 0u : (uint)(int)(short)s[3];
                                    }
                                }
                            }
                            else
                            {
                                int v3nLimit = v3nLength / 3;
                                if (v3nLimit > (int)unpackVectorCount)
                                    v3nLimit = (int)unpackVectorCount;
                                byte* s = payloadSource;
                                int v3nOddStart = v3nAligned & 1;
                                for (; v3nDone < v3nLimit; v3nDone++, s += 3)
                                {
                                    int dst = (int)(((baseVector + (uint)v3nDone) << 2) & dataWordMask);
                                    if (dst + 4 > v3nWords)
                                        break;
                                    uint* d = v3nBase + dst;
                                    bool zeroW = v3nDone + 1 != v3nOddStart || v3nDone * 3 + 4 > v3nLength;
                                    if (unpackZeroExtend)
                                    {
                                        d[0] = s[0];
                                        d[1] = s[1];
                                        d[2] = s[2];
                                        d[3] = zeroW ? 0u : s[3];
                                    }
                                    else
                                    {
                                        d[0] = (uint)(int)(sbyte)s[0];
                                        d[1] = (uint)(int)(sbyte)s[1];
                                        d[2] = (uint)(int)(sbyte)s[2];
                                        d[3] = zeroW ? 0u : (uint)(int)(sbyte)s[3];
                                    }
                                }
                            }
                        }

                        if (v3nDone == (int)unpackVectorCount)
                            return;
                        scalarStartVector = (uint)v3nDone;
                    }
                }

                // V4-32 under a MODE transform, still unmasked and 1:1. This is what
                // compressed vertex data uses, and it was reaching the generic decoder:
                // ReadBits, Extend, ApplyMode and four WriteLane calls per vector. The
                // whole transform is one lanewise 32-bit add against ROW.
                if (cmd == 0x6Cu && (mode == 1u || mode == 2u) && !useMask && cl == wl && unpackVectorCount != 0)
                {
                    uint[] modeTarget = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (modeTarget != null)
                    {
                        int destinationWord = (int)((baseVector << 2) & dataWordMask);
                        int totalVectors = checked((int)unpackVectorCount);
                        int availableVectors = Math.Min(totalVectors, unpackPayloadOffset >> 4);
                        int processedVectors = 0;

                        while (processedVectors < availableVectors)
                        {
                            int dstWord = (destinationWord + (processedVectors << 2)) & (int)dataWordMask;
                            int chunkVectors = Math.Min(availableVectors - processedVectors,
                                ((int)dataWordCount - dstWord) >> 2);
                            chunkVectors = Math.Min(chunkVectors, (modeTarget.Length - dstWord) >> 2);
                            if (chunkVectors <= 0)
                                break;

                            NativeHelpers.VifUnpackV4_32Mode(
                                (int)mode,
                                payloadSource,
                                checked((uint)(processedVectors << 4)),
                                modeTarget,
                                checked((uint)dstWord),
                                checked((uint)chunkVectors),
                                row);
                            processedVectors += chunkVectors;
                        }

                        if (availableVectors == totalVectors)
                            return;
                    }
                }

                // Masked UNPACK, 1:1 cycles, with MODE 0 or MODE 1 (or MODE suppressed,
                // which V4-5 does). STMASK is constant for the command, so the per-lane
                // decision it encodes resolves once into three lane masks per write cycle
                // and the whole write becomes a blend.
                //
                // MODE 2 and MODE 3 are excluded deliberately: both write ROW back, and
                // only for the lanes STMASK left as unpacked values. A lane-selective side
                // effect is not expressible as a blend, so those stay with the decoder that
                // owns them.
                if (useMask && cl == wl && unpackVectorCount != 0 &&
                    (mode == 0u || mode == 1u) &&
                    (cmd == 0x6Cu || cmd == 0x6Du || cmd == 0x6Eu ||
                     ((vn == 0u || vn == 1u) && vl <= 2u)))
                {
                    uint[] maskTarget = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (maskTarget != null)
                    {
                        int sourceBytes = cmd == 0x6Cu ? 16
                            : cmd == 0x6Du ? 8
                            : cmd == 0x6Eu ? 4
                            : sourceComponents * (bitsPerComponent >> 3);
                        int availableVectors = Math.Min(
                            checked((int)unpackVectorCount),
                            unpackPayloadOffset / sourceBytes);
                        if (availableVectors > UnpackWidenCapacityVectors)
                            availableVectors = UnpackWidenCapacityVectors;

                        if (availableVectors > 0)
                        {
                            // One descriptor per write cycle 0, 1, 2 and 3-or-beyond. The
                            // lane code, the mask row and the COL index are taken with the
                            // same expressions WriteLane uses, including its cap at row 3.
                            // The tables depend only on STMASK, ROW, COL, WL, MODE and V4-5,
                            // which almost never change between UNPACKs: rebuilt only when
                            // one of them did.
                            uint* blend = runState->MaskBlend;
                            bool maskTablesCurrent = maskTablesValid &&
                                maskTablesMask == mask && maskTablesWl == wl && maskTablesMode == mode &&
                                maskTablesV45 == isV45 &&
                                maskTablesRow0 == row[0] && maskTablesRow1 == row[1] &&
                                maskTablesRow2 == row[2] && maskTablesRow3 == row[3] &&
                                maskTablesCol0 == col[0] && maskTablesCol1 == col[1] &&
                                maskTablesCol2 == col[2] && maskTablesCol3 == col[3];
                            if (!maskTablesCurrent)
                            {
                            maskTablesValid = true;
                            maskTablesMask = mask; maskTablesWl = wl; maskTablesMode = mode; maskTablesV45 = isV45;
                            maskTablesRow0 = row[0]; maskTablesRow1 = row[1]; maskTablesRow2 = row[2]; maskTablesRow3 = row[3];
                            maskTablesCol0 = col[0]; maskTablesCol1 = col[1]; maskTablesCol2 = col[2]; maskTablesCol3 = col[3];
                            for (uint maskRow = 0; maskRow < 4u; maskRow++)
                            {
                                uint* descriptor = blend + maskRow * 12u;
                                for (uint lane = 0; lane < 4u; lane++)
                                {
                                    uint laneCode = (mask >> (int)((maskRow * 8u) + (lane * 2u))) & 0x3u;
                                    switch (laneCode)
                                    {
                                        case 1:
                                            descriptor[lane] = 0u;
                                            descriptor[4 + lane] = row[lane];
                                            descriptor[8 + lane] = 0xFFFFFFFFu;
                                            break;
                                        case 2:
                                            descriptor[lane] = 0u;
                                            descriptor[4 + lane] = col[maskRow];
                                            descriptor[8 + lane] = 0xFFFFFFFFu;
                                            break;
                                        case 3:
                                            // The lane is not written at all.
                                            descriptor[lane] = 0u;
                                            descriptor[4 + lane] = 0u;
                                            descriptor[8 + lane] = 0u;
                                            break;
                                        default:
                                            descriptor[lane] = 0xFFFFFFFFu;
                                            descriptor[4 + lane] = 0u;
                                            descriptor[8 + lane] = 0xFFFFFFFFu;
                                            break;
                                    }
                                }
                            }

                            ulong* phaseFill = runState->MaskPhase;
                            for (uint phase = 0; phase < wl && phase < 256u; phase++)
                                phaseFill[phase] = (ulong)(blend + (phase < 3u ? phase : 3u) * 12u);

                            // MODE 1 adds ROW to the lanes that keep their value; MODE 0
                            // and a suppressed MODE add nothing.
                            uint* modeFill = runState->MaskModeAdd;
                            bool addsRow = mode == 1u && !isV45;
                            for (uint lane = 0; lane < 4u; lane++)
                                modeFill[lane] = addsRow ? row[lane] : 0u;
                            }
                            ulong* phaseTable = runState->MaskPhase;
                            uint* modeAdd = runState->MaskModeAdd;

                            uint* widenedSource;
                            if (cmd == 0x6Cu)
                            {
                                // Already four 32-bit lanes per vector.
                                widenedSource = (uint*)payloadSource;
                            }
                            else
                            {
                                widenedSource = runState->UnpackWiden;
                                if (cmd == 0x6Du)
                                    NativeHelpers.VifUnpackV4_16(payloadSource, 0u, widenedSource, 0u,
                                        checked((uint)availableVectors), unpackZeroExtend);
                                else if (cmd == 0x6Eu)
                                    NativeHelpers.VifUnpackV4_8(payloadSource, 0u, widenedSource, 0u,
                                        checked((uint)availableVectors), unpackZeroExtend);
                                else
                                    NativeHelpers.VifUnpackV1V2(sourceComponents, bitsPerComponent,
                                        payloadSource, 0u, widenedSource, 0u,
                                        checked((uint)availableVectors), unpackZeroExtend, zeroV2W);
                            }

                            int processedVectors = 0;
                            int destinationVector = (int)baseVector;
                            uint writeCycle = 0u;
                            while (processedVectors < availableVectors)
                            {
                                int dstVector = (destinationVector + processedVectors) & (int)dataQwordMask;
                                int chunkVectors = Math.Min(availableVectors - processedVectors,
                                    (int)dataQwordCount - dstVector);
                                chunkVectors = Math.Min(chunkVectors, (maskTarget.Length >> 2) - dstVector);
                                if (chunkVectors <= 0)
                                    break;

                                writeCycle = NativeHelpers.VifUnpackMaskedBlend(
                                    widenedSource + (processedVectors << 2),
                                    maskTarget,
                                    checked((uint)(dstVector << 2)),
                                    phaseTable,
                                    modeAdd,
                                    checked((uint)chunkVectors),
                                    wl,
                                    writeCycle);
                                processedVectors += chunkVectors;
                            }

                            if (availableVectors == (int)unpackVectorCount)
                                return;
                        }
                    }
                }

                // A narrow format under MODE, still unmasked and 1:1. Widening and the ROW
                // transform are both native kernels already, so they run back to back
                // through the state block instead of one managed pass per vector. The
                // scratch write and read stay in L1; the generic decoder this replaces
                // cost roughly forty operations for every vector.
                //
                // V3 is excluded on purpose: its widening kernel has never been on a live
                // path, and it carries the W-lane boundary rule the generic decoder owns.
                // V4-5 is excluded because VIF suppresses MODE for it.
                if (mode != 0u && !useMask && cl == wl && unpackVectorCount != 0 &&
                    (((vn == 0u || vn == 1u) && vl <= 2u) || cmd == 0x6Du || cmd == 0x6Eu))
                {
                    uint[] narrowTarget = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (narrowTarget != null)
                    {
                        int sourceBytes = cmd == 0x6Du ? 8
                            : cmd == 0x6Eu ? 4
                            : sourceComponents * (bitsPerComponent >> 3);
                        int availableVectors = Math.Min(
                            checked((int)unpackVectorCount),
                            unpackPayloadOffset / sourceBytes);
                        if (availableVectors > UnpackWidenCapacityVectors)
                            availableVectors = UnpackWidenCapacityVectors;

                        if (availableVectors > 0)
                        {
                            uint* widened = runState->UnpackWiden;

                            if (cmd == 0x6Du)
                                NativeHelpers.VifUnpackV4_16(payloadSource, 0u, widened, 0u,
                                    checked((uint)availableVectors), unpackZeroExtend);
                            else if (cmd == 0x6Eu)
                                NativeHelpers.VifUnpackV4_8(payloadSource, 0u, widened, 0u,
                                    checked((uint)availableVectors), unpackZeroExtend);
                            else
                                NativeHelpers.VifUnpackV1V2(sourceComponents, bitsPerComponent,
                                    payloadSource, 0u, widened, 0u,
                                    checked((uint)availableVectors), unpackZeroExtend, zeroV2W);

                            int processedVectors = 0;
                            int destinationVector = (int)baseVector;
                            while (processedVectors < availableVectors)
                            {
                                int dstVector = (destinationVector + processedVectors) & (int)dataQwordMask;
                                int chunkVectors = Math.Min(availableVectors - processedVectors,
                                    (int)dataQwordCount - dstVector);
                                chunkVectors = Math.Min(chunkVectors, (narrowTarget.Length >> 2) - dstVector);
                                if (chunkVectors <= 0)
                                    break;

                                if (mode == 3u)
                                {
                                    fixed (uint* modeTargetPtr = narrowTarget)
                                        NativeHelpers.Copy(
                                            (nuint)widened, checked((uint)(processedVectors << 4)),
                                            (nuint)modeTargetPtr, checked((uint)(dstVector << 4)),
                                            checked((uint)(chunkVectors << 4)));
                                }
                                else
                                {
                                    NativeHelpers.VifUnpackV4_32Mode(
                                        (int)mode,
                                        (byte*)widened,
                                        checked((uint)(processedVectors << 4)),
                                        narrowTarget,
                                        checked((uint)(dstVector << 2)),
                                        checked((uint)chunkVectors),
                                        row);
                                }
                                processedVectors += chunkVectors;
                            }

                            if (mode == 3u && availableVectors > 0)
                            {
                                uint* lastWidened = widened + ((availableVectors - 1) << 2);
                                row[0] = lastWidened[0];
                                row[1] = lastWidened[1];
                                row[2] = lastWidened[2];
                                row[3] = lastWidened[3];
                            }

                            if (availableVectors == (int)unpackVectorCount)
                                return;
                        }
                    }
                }

                // V1/V2 unmasked mode-0 1:1 formats have fixed output patterns:
                // V1 => XXXX and V2 => XYXY. Process the entire packet in generated
                // native code instead of invoking the generic component decoder and
                // four managed VU writes for every output vector.
                if ((vn == 0u || vn == 1u) && vl <= 2u && mode == 0u && !useMask && cl == wl && unpackVectorCount != 0)
                {
                    uint[] targetData = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (targetData != null)
                    {
                        int sourceBytesPerVector = sourceComponents * (bitsPerComponent >> 3);
                        int availableVectors = Math.Min(
                            checked((int)unpackVectorCount),
                            unpackPayloadOffset / sourceBytesPerVector);
                        int processedVectors = 0;
                        int destinationVector = (int)baseVector;

                        while (processedVectors < availableVectors)
                        {
                            int dstVector = (destinationVector + processedVectors) & (int)dataQwordMask;
                            int chunkVectors = Math.Min(availableVectors - processedVectors, (int)dataQwordCount - dstVector);
                            chunkVectors = Math.Min(chunkVectors, (targetData.Length >> 2) - dstVector);
                            if (chunkVectors <= 0)
                                break;
                            fixed (uint* widenTarget = targetData)
                                NativeHelpers.VifUnpackV1V2(
                                    sourceComponents,
                                    bitsPerComponent,
                                    payloadSource,
                                    checked((uint)(processedVectors * sourceBytesPerVector)),
                                    widenTarget,
                                    checked((uint)(dstVector << 2)),
                                    checked((uint)chunkVectors),
                                    unpackZeroExtend, zeroV2W);
                            /*
                            if (id == 1)
                            */
                            processedVectors += chunkVectors;
                        }

                        if ((uint)availableVectors == unpackVectorCount)
                            return;
                    }
                }

                // V3 uses the same XYZW write shape as V4 while consuming only XYZ.
                // W is the next packed source component when present; the command-local
                // reader below naturally zero-pads only when the payload actually ends.

                // V4-16 and V4-8 are also fixed-width 1:1 layouts when masking and
                // MODE transforms are inactive.  Their only work is lane widening.
                // Execute that in generated SSE4.1 instead of routing every component
                // through ReadBits -> Extend -> WriteLane -> WriteVuDataWord.
                if ((cmd == 0x6Du || cmd == 0x6Eu) && mode == 0u && !useMask && cl == wl && unpackVectorCount != 0)
                {
                    uint[] targetData = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (targetData != null)
                    {
                        int sourceBytesPerVector = cmd == 0x6Du ? 8 : 4;
                        int availableVectors = Math.Min(
                            checked((int)unpackVectorCount),
                            unpackPayloadOffset / sourceBytesPerVector);
                        int processedVectors = 0;
                        int destinationVector = (int)baseVector;

                        while (processedVectors < availableVectors)
                        {
                            int dstVector = (destinationVector + processedVectors) & (int)dataQwordMask;
                            int chunkVectors = Math.Min(availableVectors - processedVectors, (int)dataQwordCount - dstVector);
                            chunkVectors = Math.Min(chunkVectors, (targetData.Length >> 2) - dstVector);
                            if (chunkVectors <= 0)
                                break;
                            uint sourceOffset = checked((uint)(processedVectors * sourceBytesPerVector));
                            uint destinationWord = checked((uint)(dstVector << 2));
                            uint vectorCount = checked((uint)chunkVectors);

                            if (cmd == 0x6Du)
                            {
                                fixed (uint* widenTarget = targetData)
                                    NativeHelpers.VifUnpackV4_16(
                                        payloadSource,
                                        sourceOffset,
                                        widenTarget,
                                        destinationWord,
                                        vectorCount,
                                        unpackZeroExtend);
                            }
                            else
                            {
                                fixed (uint* widenTarget = targetData)
                                    NativeHelpers.VifUnpackV4_8(
                                        payloadSource,
                                        sourceOffset,
                                        widenTarget,
                                        destinationWord,
                                        vectorCount,
                                        unpackZeroExtend);
                            }
                            /*
                            if (id == 1)
                            */
                            processedVectors += chunkVectors;
                        }

                        if ((uint)availableVectors == unpackVectorCount)
                            return;
                    }
                }

                // Unmasked V4-5 is a fixed packed-color expansion. MODE is
                // intentionally suppressed by VIF semantics for this format, so the
                // complete 1:1 transfer can run as one native kernel as well.
                if (cmd == 0x6Fu && !useMask && cl == wl && unpackVectorCount != 0)
                {
                    uint[] targetData = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    if (targetData != null)
                    {
                        int availableVectors = Math.Min(
                            checked((int)unpackVectorCount),
                            unpackPayloadOffset >> 1);
                        int processedVectors = 0;
                        int destinationVector = (int)baseVector;

                        while (processedVectors < availableVectors)
                        {
                            int dstVector = (destinationVector + processedVectors) & (int)dataQwordMask;
                            int chunkVectors = Math.Min(availableVectors - processedVectors, (int)dataQwordCount - dstVector);
                            chunkVectors = Math.Min(chunkVectors, (targetData.Length >> 2) - dstVector);
                            if (chunkVectors <= 0)
                                break;
                            NativeHelpers.VifUnpackV4_5(
                                payloadSource,
                                checked((uint)(processedVectors << 1)),
                                targetData,
                                checked((uint)(dstVector << 2)),
                                checked((uint)chunkVectors));
                            /*
                            if (id == 1)
                            */
                            processedVectors += chunkVectors;
                        }

                        if ((uint)availableVectors == unpackVectorCount)
                            return;
                    }
                }

                // Every format but V4-5, any MASK / MODE / CL / WL: the scalar decoder with the
                // format decided once for the command. Components are direct loads, the lane
                // write is inline, and nothing goes through ReadBits / local functions. Same
                // rules as the generic loop below it: V3's W peek and zero cases, fill-mode
                // reads from the next unread source vector without consuming it, mask codes,
                // MODE 1/2/3 on ROW, and zero padding past the payload.
                if (!isV45)
                {
                    int componentBytes = bitsPerComponent >> 3;
                    bool signExtend = !unpackZeroExtend && componentBytes < 4;
                    int payloadLength = unpackPayloadOffset;
                    int v3AlignedStart = unpackStartAligned;
                    if (v3AlignedStart < 1 || v3AlignedStart > 4)
                        v3AlignedStart = 4;
                    uint* rowRegs = row;
                    uint* colRegs = col;
                    uint* lanes = stackalloc uint[4];
                    uint skipAdvance = !isFill && cl > wl ? cl - wl : 0u;

                    // Resume position after a fast path's prefix: only the V3 1:1 unmasked
                    // paths hand one over, so every vector consumes a whole source vector.
                    uint consumed = scalarStartVector;
                    int sourcePos = (int)scalarStartVector * sourceComponents * componentBytes;
                    uint dstVectorOffset = scalarStartVector;
                    uint cyclePhase = wl != 0 ? scalarStartVector % wl : 0u;

                    uint[] scalarArray = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                    fixed (uint* scalarBase = scalarArray)
                    {
                        uint scalarWords = scalarArray == null ? 0u : (uint)scalarArray.Length;
                        for (uint outputVector = scalarStartVector; outputVector < unpackVectorCount; outputVector++)
                        {
                            uint dstVector = (baseVector + dstVectorOffset) & dataQwordMask;
                            uint maskRow = cyclePhase < 3u ? cyclePhase : 3u;
                            bool consumeSource = !isFill || cyclePhase < cl;
                            int vectorSourcePos = sourcePos;
                            uint x, y, z, w;

                            for (int c = 0; c < sourceComponents; c++)
                            {
                                uint value;
                                if (vectorSourcePos + componentBytes <= payloadLength)
                                {
                                    value = componentBytes == 4 ? *(uint*)(payloadSource + vectorSourcePos)
                                        : componentBytes == 2 ? *(ushort*)(payloadSource + vectorSourcePos)
                                        : payloadSource[vectorSourcePos];
                                }
                                else
                                {
                                    value = 0u;
                                    for (int b = 0; b < componentBytes; b++)
                                        if (vectorSourcePos + b < payloadLength)
                                            value |= (uint)payloadSource[vectorSourcePos + b] << (b * 8);
                                }
                                vectorSourcePos += componentBytes;
                                if (signExtend)
                                    value = componentBytes == 2 ? (uint)(int)(short)value : (uint)(int)(sbyte)value;
                                lanes[c] = value;
                            }

                            x = lanes[0];
                            if (vn == 0)
                            {
                                y = z = w = x;
                            }
                            else if (vn == 1)
                            {
                                y = lanes[1];
                                z = x;
                                w = zeroV2W ? 0u : y;
                            }
                            else if (vn == 2)
                            {
                                y = lanes[1];
                                z = lanes[2];
                                bool zeroW = bitsPerComponent switch
                                {
                                    32 => ((int)(consumed & 1u)) != (v3AlignedStart & 1),
                                    16 => ((((int)(consumed + 1u) / 4) + 1 + (4 - v3AlignedStart)) & 3) == 0 &&
                                          (((int)(consumed + 1u) & 1) == 0),
                                    8 => ((int)(consumed + 1u)) != (v3AlignedStart & 1),
                                    _ => false
                                };
                                if (zeroW)
                                    w = 0u;
                                else
                                {
                                    uint peek;
                                    if (vectorSourcePos + componentBytes <= payloadLength)
                                    {
                                        peek = componentBytes == 4 ? *(uint*)(payloadSource + vectorSourcePos)
                                            : componentBytes == 2 ? *(ushort*)(payloadSource + vectorSourcePos)
                                            : payloadSource[vectorSourcePos];
                                    }
                                    else
                                    {
                                        peek = 0u;
                                        for (int b = 0; b < componentBytes; b++)
                                            if (vectorSourcePos + b < payloadLength)
                                                peek |= (uint)payloadSource[vectorSourcePos + b] << (b * 8);
                                    }
                                    if (signExtend)
                                        peek = componentBytes == 2 ? (uint)(int)(short)peek : (uint)(int)(sbyte)peek;
                                    w = peek;
                                }
                            }
                            else
                            {
                                y = lanes[1];
                                z = lanes[2];
                                w = lanes[3];
                            }

                            // During a fill slot the source vector is decoded but not
                            // consumed. The next output therefore observes this same
                            // next-unread vector until the cycle returns below CL.
                            if (consumeSource)
                            {
                                sourcePos = vectorSourcePos;
                                consumed++;
                            }
                            lanes[0] = x; lanes[1] = y; lanes[2] = z; lanes[3] = w;
                            uint dstWord = dstVector << 2;
                            for (uint lane = 0; lane < 4u; lane++)
                            {
                                uint value = lanes[lane];
                                if (applyMask)
                                {
                                    uint laneCode = (mask >> (int)((maskRow * 8u) + (lane * 2u))) & 0x3u;
                                    if (laneCode == 3u)
                                        continue;
                                    if (laneCode == 1u)
                                        value = rowRegs[lane];
                                    else if (laneCode == 2u)
                                        value = colRegs[maskRow];
                                    else if (mode == 1u)
                                        value += rowRegs[lane];
                                    else if (mode == 2u)
                                        value = rowRegs[lane] = rowRegs[lane] + value;
                                    else if (mode == 3u)
                                        rowRegs[lane] = value;
                                }
                                else if (mode == 1u)
                                    value += rowRegs[lane];
                                else if (mode == 2u)
                                    value = rowRegs[lane] = rowRegs[lane] + value;
                                else if (mode == 3u)
                                    rowRegs[lane] = value;

                                uint wordIndex = (dstWord + lane) & dataWordMask;
                                if (wordIndex < scalarWords)
                                    scalarBase[wordIndex] = value;
                            }

                            dstVectorOffset++;
                            cyclePhase++;
                            if (cyclePhase == wl)
                            {
                                cyclePhase = 0u;
                                dstVectorOffset += skipAdvance;
                            }
                        }
                    }
                    return;
                }

                int bitPos = 0;

                // The destination, resolved ONCE for the whole decode instead of per
                // component. Every write below used to go through parent.WriteVuDataWord:
                // an id branch, two null checks, a length compare and a managed array
                // store carrying its own bounds check -- about twenty instructions to move
                // four bytes, four times per vector. A null DataMem is kept expressible as
                // a zero word count, so the loop still runs and MODE 2/3's ROW side effects
                // still happen exactly as they did when every write was silently dropped.
                uint* genericTarget = null;
                int genericTargetWords = 0;

                uint ReadBits(int bits)
                {
                    // Fast path: every unpack format except V4-5 (the packed 5/5/5/1 color
                    // format) reads whole bytes (8/16/32-bit components) starting from a
                    // byte-aligned bitPos, since bitPos only ever advances by byte-multiple
                    // amounts before reaching here. Read bytes directly instead of looping
                    // bit-by-bit -- up to 4 iterations instead of up to 32, and each iteration
                    // is a plain byte load instead of a single-bit shift+mask. This runs per
                    // vertex component on every VU1 UNPACK (dense 3D meshes call it millions
                    // of times per frame), so cutting the iteration count here is the single
                    // highest-value hot-loop fix in the unpack decoder. Semantically identical
                    // to the bit-by-bit loop: byte i's 8 bits occupy the same output positions
                    // [8i, 8i+7] either way, same per-byte payload-bounds check (zero-pad past
                    // unpackPayloadOffset).
                    if ((bitPos & 7) == 0 && (bits & 7) == 0)
                    {
                        int startByte = bitPos >> 3;
                        int byteCount = bits >> 3;

                        // Normal complete payloads stay entirely in-bounds.  Read the
                        // component with one unaligned load instead of reconstructing it
                        // a byte at a time.  Keep the old zero-padding loop only for a
                        // malformed/truncated tail so behavior is unchanged there.
                        if (startByte + byteCount <= unpackPayloadOffset)
                        {
                            uint fastValue = bits switch
                            {
                                8 => payloadSource[startByte],
                                16 => *(ushort*)(payloadSource + startByte),
                                32 => *(uint*)(payloadSource + startByte),
                                _ => 0u
                            };
                            bitPos += bits;
                            return fastValue;
                        }

                        uint paddedValue = 0;
                        for (int i = 0; i < byteCount; i++)
                        {
                            int byteIndex = startByte + i;
                            if (byteIndex < unpackPayloadOffset)
                                paddedValue |= (uint)payloadSource[byteIndex] << (i * 8);
                        }
                        bitPos += bits;
                        return paddedValue;
                    }

                    uint value = 0;
                    for (int b = 0; b < bits; b++)
                    {
                        int byteIndex = (bitPos + b) >> 3;
                        int bitIndex = (bitPos + b) & 7;
                        if (byteIndex < unpackPayloadOffset)
                            value |= (uint)(((payloadSource[byteIndex] >> bitIndex) & 1) << b);
                    }
                    bitPos += bits;
                    return value;
                }

                uint PeekBits(int bits)
                {
                    int savedBitPos = bitPos;
                    uint value = ReadBits(bits);
                    bitPos = savedBitPos;
                    return value;
                }

                uint Extend(uint value, int bits)
                {
                    if (bits >= 32 || unpackZeroExtend)
                        return value;

                    uint sign = 1u << (bits - 1);
                    uint maskBits = (1u << bits) - 1u;
                    value &= maskBits;

                    if ((value & sign) != 0)
                        value |= ~maskBits;

                    return value;
                }

                uint ApplyMode(uint lane, uint value)
                {
                    return mode switch
                    {
                        1 => value + row[lane],
                        2 => row[lane] = row[lane] + value,
                        3 => row[lane] = value,
                        _ => value
                    };
                }

                // The mask is command-constant. Decode all four cycle rows once instead of
                // doing a variable shift+mask four times for every output vector that reaches
                // the generic fallback. Rows beyond three intentionally reuse row three.
                byte* genericMaskCode = stackalloc byte[16];
                if (applyMask)
                {
                    for (int mr = 0; mr < 4; mr++)
                        for (int ml = 0; ml < 4; ml++)
                            genericMaskCode[(mr << 2) + ml] =
                                (byte)((mask >> ((mr * 8) + (ml * 2))) & 0x3u);
                }

                void WriteLane(uint dstVector, uint lane, uint maskRow, uint value, bool suppressMode = false)
                {
                    if (applyMask)
                    {
                        uint laneMask = genericMaskCode[(maskRow << 2) + lane];
                        switch (laneMask)
                        {
                            case 1:
                                value = row[lane];
                                break;
                            case 2:
                                value = col[maskRow];
                                break;
                            case 3:
                                return;
                            default:
                                if (!suppressMode)
                                    value = ApplyMode(lane, value);
                                break;
                        }
                    }
                    else
                    {
                        if (!suppressMode)
                            value = ApplyMode(lane, value);
                    }

                    uint genericWordIndex = ((dstVector << 2) + lane) & dataWordMask;
                    if (genericWordIndex < (uint)genericTargetWords)
                        genericTarget[genericWordIndex] = value;
                }

                bool ShouldZeroV3W(uint consumedSourceVector)
                {
                    int aligned = unpackStartAligned;
                    if (aligned < 1 || aligned > 4)
                        aligned = 4;

                    return bitsPerComponent switch
                    {
                        32 => ((int)(consumedSourceVector & 1u)) != (aligned & 1),
                        16 => ((((int)(consumedSourceVector + 1u) / 4) + 1 + (4 - aligned)) & 3) == 0 &&
                              (((int)(consumedSourceVector + 1u) & 1) == 0),
                        8 => ((int)(consumedSourceVector + 1u)) != (aligned & 1),
                        _ => false
                    };
                }

                uint consumedSourceVectors = 0;
                // Pinned once around the whole loop. A null DataMem pins to a null
                // pointer and reports zero words, so every store is rejected by the same
                // bounds test the managed writer used -- the loop still runs and MODE 2/3
                // still updates ROW, exactly as when the writes were dropped one by one.
                uint[] genericArray = id == 0 ? linkedVu0?.DataMem : linkedVu1?.DataMem;
                fixed (uint* genericBase = genericArray)
                {
                    genericTarget = genericBase;
                    genericTargetWords = genericArray == null ? 0 : genericArray.Length;

                    // Keep cycle/destination position incrementally. The old generic loop
                    // performed two integer divisions/remainders per vector (and another for
                    // skip-mode addressing), which is particularly expensive on the exact
                    // odd MASK/MODE/cycle combinations that fall through all native kernels.
                    uint cyclePhase = 0u;
                    uint dstVectorOffset = 0u;
                    uint skipAdvance = !isFill && cl > wl ? cl - wl : 0u;

                    for (uint outputVector = 0; outputVector < unpackVectorCount; outputVector++)
                    {
                        uint dstVector = (baseVector + dstVectorOffset) & dataQwordMask;
                        uint maskRow = cyclePhase < 3u ? cyclePhase : 3u;
                        bool consumeSource = !isFill || cyclePhase < cl;
                        int vectorBitPos = bitPos;
                        uint x = 0u, y = 0u, z = 0u, w = 0u;

                        if (isV45)
                        {
                            uint value = ReadBits(16);
                            x = (value & 0x001Fu) << 3;
                            y = (value & 0x03E0u) >> 2;
                            z = (value & 0x7C00u) >> 7;
                            w = (value & 0x8000u) >> 8;
                        }
                        else
                        {
                            for (int c = 0; c < sourceComponents; c++)
                            {
                                uint value = Extend(ReadBits(bitsPerComponent), bitsPerComponent);
                                switch (c)
                                {
                                    case 0: x = value; break;
                                    case 1: y = value; break;
                                    case 2: z = value; break;
                                    case 3: w = value; break;
                                }
                            }

                            if (vn == 0)
                            {
                                y = z = w = x;
                            }
                            else if (vn == 1)
                            {
                                z = x;
                                w = y;
                            }
                            else if (vn == 2)
                            {
                                w = ShouldZeroV3W(consumedSourceVectors)
                                    ? 0u
                                    : Extend(PeekBits(bitsPerComponent), bitsPerComponent);
                            }
                        }

                        // Fill writes observe the current next-unread source vector but
                        // do not advance the stream. Restoring bitPos implements the same
                        // pointer hold used by hardware/reference VIF behavior.
                        if (consumeSource)
                            consumedSourceVectors++;
                        else
                            bitPos = vectorBitPos;
                        WriteLane(dstVector, 0, maskRow, x, isV45);
                        WriteLane(dstVector, 1, maskRow, y, isV45);
                        WriteLane(dstVector, 2, maskRow, z, isV45);
                        WriteLane(dstVector, 3, maskRow, w, isV45);

                        dstVectorOffset++;
                        cyclePhase++;
                        if (cyclePhase == wl)
                        {
                            cyclePhase = 0u;
                            dstVectorOffset += skipAdvance;
                        }
                    }
                }
            }


            private static uint ReadBits(byte[] data, int bitOffset, int bitCount)
            {
                uint value = 0;

                for (int i = 0; i < bitCount; i++)
                {
                    int bit = bitOffset + i;
                    int byteIndex = bit >> 3;
                    if ((uint)byteIndex >= (uint)data.Length)
                        break;

                    if (((data[byteIndex] >> (bit & 7)) & 1) != 0)
                        value |= 1u << i;
                }

                return value;
            }

            private static uint EstimateUnpackSourceVectors(uint num, uint cycle)
            {
                uint cl = cycle & 0xFFu;
                uint wl = (cycle >> 8) & 0xFFu;
                if (wl == 0) wl = 256;

                if (wl <= cl)
                    return num;

                uint mod = num % wl;
                    return cl * (num / wl) + (mod < cl ? mod : cl);
            }

            private static bool IsValidUnpackCommand(uint cmd)
            {
                return cmd >= 0x60u && cmd <= 0x7Fu &&
                       cmd != 0x67u && cmd != 0x77u && cmd != 0x7Bu;
            }

            private static int EstimateUnpackWords(uint cmd, uint num)
            {
                uint vn = (cmd >> 2) & 0x3u;
                uint vl = cmd & 0x3u;

                int components = vn switch
                {
                    0 => 1,
                    1 => 2,
                    2 => 3,
                    _ => 4
                };

                bool isV45 = cmd == 0x6F || cmd == 0x7F;
                int bitsPerComponent = vl switch
                {
                    0 => 32,
                    1 => 16,
                    2 => 8,
                    _ => isV45 ? 16 : 32
                };

                uint totalBits = isV45 ? num * 16u : num * (uint)components * (uint)bitsPerComponent;
                return (int)((totalBits + 31u) / 32u);
            }
        }
    }
}
