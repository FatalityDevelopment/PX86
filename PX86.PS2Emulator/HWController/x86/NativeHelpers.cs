using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController.X86
{
    internal static unsafe class NativeHelpers
    {
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> copy;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> move;
        // EE RAM DMA destination: native copy chained into the native code-cache InvalidateRange.
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, nuint, void> copyToEe;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, int, int, void> invalidateEeRange;
        // The two copiers as native entry points, for emitted callers (SprKickX86).
        internal static long CopyRoutine => (long)copy;
        internal static long CopyToEeRoutine => (long)copyToEe;
        internal static long MoveRoutine => (long)move;
        internal static long InvalidateEeRangeRoutine => (long)invalidateEeRange;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, ulong, nuint, ulong> fillSequence;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, void> zeroFill;
        private static readonly nint[] vifUnpackV1 = new nint[6];
        private static readonly nint[] vifUnpackV2 = new nint[6];
        private static readonly nint[] vifUnpackV3 = new nint[6];
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> vifUnpackV4_16S;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> vifUnpackV4_16U;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> vifUnpackV4_8S;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> vifUnpackV4_8U;
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void> vifUnpackV4_5;
        // Indexed by MODE (1..3); slot 0 is unused because MODE 0 is a plain copy.
        private static readonly nint[] vifUnpackV4_32Mode = new nint[4];
        // [0] and [1] differ only in which alternating vectors get W zeroed.
        private static readonly nint[] vifUnpackV3_32 = new nint[2];
        internal static readonly nint VifUnpackV2_32ZeroW;
        internal static readonly nint VifUnpackV2_32ZeroWStrided;
        private static readonly nint[] vifSlotPattern = new nint[4];
        // [cmd & 0x1F, zeroExtend] -> routine, and the source bytes each vector reads.
        private static readonly nint[,] vifUnpackDirect = new nint[32, 2];
        private static readonly int[] vifUnpackDirectSourceBytes = new int[32];
        // The skip-mode (CL > WL) twin of the table above, same indexing.
        private static readonly nint[,] vifUnpackDirectStrided = new nint[32, 2];
        // The fill-mode (CL < WL) twin, same indexing again.
        private static readonly nint[,] vifUnpackDirectFill = new nint[32, 2];
        private static readonly delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, nuint, nuint, nuint> vifUnpackMaskedBlend;

        internal static readonly nuint EeRamPtr;
        internal static readonly nuint EeScratchpadPtr;
        internal static readonly nuint IopRamPtr;

        static NativeHelpers()
        {
            EeRamPtr = (nuint)RAM.EE;
            EeScratchpadPtr = (nuint)RAM.EE_SCRATCHPAD;
            IopRamPtr = (nuint)RAM.IOP;

            // Each transfer primitive is reached through its memory-watch test
            // (Debugger.MemoryWatches.Hook): a flag load and branch while no watch exists.
            copy = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                PX86.PS2Emulator.Debugger.MemoryWatches.Hook(NativeBuilder.BuildMemoryCopy(), PX86.PS2Emulator.Debugger.MemoryWatches.DmaRoutine.Copy);
            nint invalidate = NativeBuilder.InstallCode(PX86.PS2Emulator.EE.JITx86.EmitNativeInvalidateRange(), "native EE invalidate range");
            invalidateEeRange = (delegate* unmanaged[SuppressGCTransition]<nuint, int, int, void>)invalidate;
            copyToEe = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, nuint, void>)
                PX86.PS2Emulator.Debugger.MemoryWatches.Hook(NativeBuilder.BuildMemoryCopyToEe(invalidate), PX86.PS2Emulator.Debugger.MemoryWatches.DmaRoutine.Copy);
            move = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                PX86.PS2Emulator.Debugger.MemoryWatches.Hook(NativeBuilder.BuildMemoryMove(), PX86.PS2Emulator.Debugger.MemoryWatches.DmaRoutine.Copy);
            fillSequence = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, ulong, nuint, ulong>)
                PX86.PS2Emulator.Debugger.MemoryWatches.Hook(NativeBuilder.BuildSequenceFill(), PX86.PS2Emulator.Debugger.MemoryWatches.DmaRoutine.SequenceFill);
            zeroFill = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, void>)
                PX86.PS2Emulator.Debugger.MemoryWatches.Hook(NativeBuilder.BuildZeroFill(), PX86.PS2Emulator.Debugger.MemoryWatches.DmaRoutine.ZeroFill);
            // Index = width slot (32/16/8 => 0/1/2) + (zeroExtend ? 3 : 0).
            for (int widthSlot = 0; widthSlot < 3; widthSlot++)
            {
                int bits = widthSlot == 0 ? 32 : widthSlot == 1 ? 16 : 8;
                vifUnpackV1[widthSlot] = NativeBuilder.BuildVifUnpackV1(bits, false);
                vifUnpackV1[widthSlot + 3] = NativeBuilder.BuildVifUnpackV1(bits, true);
                vifUnpackV2[widthSlot] = NativeBuilder.BuildVifUnpackV2(bits, false);
                vifUnpackV2[widthSlot + 3] = NativeBuilder.BuildVifUnpackV2(bits, true);
                vifUnpackV3[widthSlot] = NativeBuilder.BuildVifUnpackV3(bits, false);
                vifUnpackV3[widthSlot + 3] = NativeBuilder.BuildVifUnpackV3(bits, true);
            }

            vifUnpackV4_16S = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                NativeBuilder.BuildVifUnpackV4_16(false);
            vifUnpackV4_16U = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                NativeBuilder.BuildVifUnpackV4_16(true);
            vifUnpackV4_8S = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                NativeBuilder.BuildVifUnpackV4_8(false);
            vifUnpackV4_8U = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                NativeBuilder.BuildVifUnpackV4_8(true);
            vifUnpackV4_5 = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)
                NativeBuilder.BuildVifUnpackV4_5();
            // MODE 1 has an AVX2 form that folds two vectors into one add; MODE 2 is
            // dependency-bound and has only the one. MODE 3 needs no kernel.
            bool hasAvx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported;
            foreach ((uint cmd, int srcBytes) in new[]
            {
                (0x60u, 4),
                (0x61u, 2),
                (0x62u, 1),
                (0x64u, 8),
                (0x65u, 4),
                (0x66u, 2),
                (0x6Du, 8),
                (0x6Eu, 4),
            })
            {
                vifUnpackDirect[cmd & 0x1F, 1] = NativeBuilder.BuildVifUnpackDirect(cmd, true);
                vifUnpackDirect[cmd & 0x1F, 0] = NativeBuilder.BuildVifUnpackDirect(cmd, false);
                vifUnpackDirectSourceBytes[cmd & 0x1F] = srcBytes;
                vifUnpackDirectStrided[cmd & 0x1F, 1] = NativeBuilder.BuildVifUnpackDirectStrided(cmd, true);
                vifUnpackDirectStrided[cmd & 0x1F, 0] = NativeBuilder.BuildVifUnpackDirectStrided(cmd, false);
                vifUnpackDirectFill[cmd & 0x1F, 1] = NativeBuilder.BuildVifUnpackDirectFill(cmd, true);
                vifUnpackDirectFill[cmd & 0x1F, 0] = NativeBuilder.BuildVifUnpackDirectFill(cmd, false);
            }
            // V4-32 has no 1:1 routine -- that case is a bulk memcpy -- but it does have a
            // strided one, so it needs its source-byte entry and its two routines here.
            vifUnpackDirectSourceBytes[0x6C & 0x1F] = 16;
            vifUnpackDirectStrided[0x6C & 0x1F, 1] = NativeBuilder.BuildVifUnpackDirectStrided(0x6Cu, true);
            vifUnpackDirectStrided[0x6C & 0x1F, 0] = NativeBuilder.BuildVifUnpackDirectStrided(0x6Cu, false);
            vifUnpackDirectFill[0x6C & 0x1F, 1] = NativeBuilder.BuildVifUnpackDirectFill(0x6Cu, true);
            vifUnpackDirectFill[0x6C & 0x1F, 0] = NativeBuilder.BuildVifUnpackDirectFill(0x6Cu, false);

            for (int phase = 0; phase < 4; phase++)
                vifSlotPattern[phase] = NativeBuilder.BuildVifSlotPattern(phase);
            vifUnpackV3_32[0] = NativeBuilder.BuildVifUnpackV3_32(0);
            vifUnpackV3_32[1] = NativeBuilder.BuildVifUnpackV3_32(1);
            VifUnpackV2_32ZeroW = NativeBuilder.BuildVifUnpackV2_32ZeroW(false);
            VifUnpackV2_32ZeroWStrided = NativeBuilder.BuildVifUnpackV2_32ZeroW(true);
            vifUnpackV4_32Mode[1] = NativeBuilder.BuildVifUnpackV4_32Mode(1, hasAvx2);
            vifUnpackV4_32Mode[2] = NativeBuilder.BuildVifUnpackV4_32Mode(2, false);
            vifUnpackMaskedBlend = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, nuint, nuint, nuint>)
                NativeBuilder.BuildVifUnpackMaskedBlend();
        }

        /// <summary>
        /// The emitted routine for an unmasked, untransformed UNPACK of this format, or
        /// zero when the format has none and the decoder still owns it.
        /// </summary>
        internal static nint GetVifUnpackDirect(uint cmd, bool zeroExtend, out int sourceBytes, bool zeroV2W = false)
        {
            int slot = (int)(cmd & 0x1Fu);
            sourceBytes = vifUnpackDirectSourceBytes[slot];
            return zeroV2W && slot == 4 ? VifUnpackV2_32ZeroW : vifUnpackDirect[slot, zeroExtend ? 1 : 0];
        }

        /// <summary>
        /// The emitted skip-mode routine for an unmasked, untransformed UNPACK of this
        /// format, or zero when the format has none.
        /// </summary>
        internal static nint GetVifUnpackDirectStrided(uint cmd, bool zeroExtend, out int sourceBytes, bool zeroV2W = false)
        {
            int slot = (int)(cmd & 0x1Fu);
            sourceBytes = vifUnpackDirectSourceBytes[slot];
            return zeroV2W && slot == 4 ? VifUnpackV2_32ZeroWStrided : vifUnpackDirectStrided[slot, zeroExtend ? 1 : 0];
        }

        /// <summary>
        /// The emitted fill-mode routine for an unmasked, untransformed UNPACK of this
        /// format, or zero when the format has none.
        /// </summary>
        internal static nint GetVifUnpackDirectFill(uint cmd, bool zeroExtend, out int sourceBytes)
        {
            int slot = (int)(cmd & 0x1Fu);
            sourceBytes = vifUnpackDirectSourceBytes[slot];
            return vifUnpackDirectFill[slot, zeroExtend ? 1 : 0];
        }

        /// <summary>
        /// Runs a fill-mode UNPACK: cl vectors converted per group, then the last one
        /// repeated to fill out wl destination slots.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackDirectFill(nint routine, byte* source, uint* destination,
            nuint outVectors, nuint cl, nuint wl)
        {
            ((delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)routine)(
                (nuint)source, (nuint)destination, outVectors, cl, wl);
        }

        /// <summary>
        /// Runs a skip-mode UNPACK: groupVectors written contiguously, then the
        /// destination advances by skipBytes, repeating for the whole run.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackDirectStrided(nint routine, byte* source, uint* destination,
            nuint vectors, nuint groupVectors, nuint skipBytes)
        {
            ((delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)routine)(
                (nuint)source, (nuint)destination, vectors, groupVectors, skipBytes);
        }

        /// <summary>Runs one of the direct UNPACK routines over a contiguous run.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackDirect(nint routine, byte* source, uint* destination,
            nuint vectors)
        {
            ((delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, void>)routine)(
                (nuint)source, (nuint)destination, vectors);
        }

        /// <summary>
        /// Writes the 4-periodic qword-slot index for <paramref name="count"/> words
        /// starting at <paramref name="phase"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void FillVifSlotPattern(byte* destination, nuint count, int phase)
        {
            var routine = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, void>)
                vifSlotPattern[phase & 3];
            routine((nuint)destination, count);
        }

        /// <summary>
        /// V3-32 UNPACK: <paramref name="vectors"/> vectors of three source words each,
        /// written as four. <paramref name="startParity"/> is the W-zero parity the run
        /// begins on, so a run starting at an odd vector index passes the flipped value.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackV3_32(uint* source, uint* destination, nuint vectors,
            int startParity)
        {
            var routine = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, void>)
                vifUnpackV3_32[startParity & 1];
            routine((nuint)source, (nuint)destination, vectors);
        }

        // A range a queued GS download has yet to fill (PS2Vulkan.Downloads) is filled before a
        // transfer meets it: here, as the routines themselves run without a GC transition.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Touch(nuint memPtr, uint addr, uint size)
        {
            if (PX86.PS2Emulator.GS.PS2Vulkan.DownloadsQueued)
                PX86.PS2Emulator.GS.PS2Vulkan.TouchDownloads((byte*)memPtr + addr, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void TouchCopy(nuint srcMemPtr, uint srcAddr, nuint dstMemPtr, uint dstAddr, uint size)
        {
            if (PX86.PS2Emulator.GS.PS2Vulkan.DownloadsQueued)
            {
                PX86.PS2Emulator.GS.PS2Vulkan.TouchDownloads((byte*)srcMemPtr + srcAddr, size);
                PX86.PS2Emulator.GS.PS2Vulkan.TouchDownloads((byte*)dstMemPtr + dstAddr, size);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // Every primitive with an EE RAM destination records into DmaTrace. The caller
        // file/line are compile-time constants at each call site (no runtime cost).
        private static byte SourceKind(nuint srcMemPtr)
        {
            if (srcMemPtr == EeRamPtr) return DmaTrace.SrcEe;
            if (srcMemPtr == EeScratchpadPtr) return DmaTrace.SrcSpr;
            if (srcMemPtr == IopRamPtr) return DmaTrace.SrcIop;
            return DmaTrace.SrcHost;
        }

        // JitICacheEntry* of the EE main-RAM code cache (pinned for the process lifetime).
        private static nuint EeRamCodeCache => (nuint)PX86.PS2Emulator.HWController.HWController.instance.ee.EE_RAM_JitCache;

        // DMA copy into EE main RAM: native copy, then native->native InvalidateRange over
        // exactly the words written -- one bulk range per copy.
        internal static void CopyToEeRam(
            nuint srcMemPtr,
            uint srcAddr,
            uint dstAddr,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
        {
            TouchCopy(srcMemPtr, srcAddr, EeRamPtr, dstAddr, size);
            copyToEe(srcMemPtr, srcAddr, EeRamPtr, dstAddr, size, EeRamCodeCache);
            DmaTrace.Record(dstAddr, size, srcAddr, SourceKind(srcMemPtr), file, line);
            if (DmaTrace.WatchesPtr(EeRamPtr))
                DmaTrace.WatchWrite(dstAddr, size, srcAddr, SourceKind(srcMemPtr), file, line);
        }

        // Same for a managed-array source (SIF FIFO).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyUnmanagedToEeRam<TSource>(
            TSource[] source,
            uint sourceByteOffset,
            uint dstAddr,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
            where TSource : unmanaged
        {
            fixed (TSource* sourcePtr = source)
            {
                TouchCopy((nuint)sourcePtr, sourceByteOffset, EeRamPtr, dstAddr, size);
                copyToEe((nuint)sourcePtr, sourceByteOffset, EeRamPtr, dstAddr, size, EeRamCodeCache);
            }
            DmaTrace.Record(dstAddr, size, sourceByteOffset, DmaTrace.SrcHost, file, line);
            if (DmaTrace.WatchesPtr(EeRamPtr))
                DmaTrace.WatchWrite(dstAddr, size, sourceByteOffset, DmaTrace.SrcHost, file, line);
        }

        // Native InvalidateRange over EE main-RAM words written by a native producer that
        // is not one of the copiers above (IPU output, routed SPR runs, SIF word writers).
        internal static void InvalidateEeRam(uint firstWord, uint wordCount)
        {
            const uint ramWords = 0x02000000u / 4u;
            if (wordCount == 0 || firstWord >= ramWords)
                return;
            if (wordCount > ramWords - firstWord)
                wordCount = ramWords - firstWord;
            invalidateEeRange(EeRamCodeCache, (int)firstWord, (int)wordCount);
        }

        internal static void Copy(
            nuint srcMemPtr,
            uint srcAddr,
            nuint dstMemPtr,
            uint dstAddr,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
        {
            TouchCopy(srcMemPtr, srcAddr, dstMemPtr, dstAddr, size);
            copy(srcMemPtr, srcAddr, dstMemPtr, dstAddr, size);
            if (dstMemPtr == EeRamPtr)
                DmaTrace.Record(dstAddr, size, srcAddr, SourceKind(srcMemPtr), file, line);
            if (DmaTrace.WatchesPtr(dstMemPtr))
                DmaTrace.WatchWrite(dstAddr, size, srcAddr, SourceKind(srcMemPtr), file, line);
        }

        // Between a RAM region and a managed array.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyUnmanaged<TDestination>(
            uint* source,
            uint sourceByteOffset,
            TDestination[] destination,
            uint destinationByteOffset,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
            where TDestination : unmanaged
        {
            fixed (TDestination* destinationPtr = destination)
                Copy((nuint)source, sourceByteOffset, (nuint)destinationPtr, destinationByteOffset, size, file, line);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyUnmanaged<TSource>(
            TSource[] source,
            uint sourceByteOffset,
            uint* destination,
            uint destinationByteOffset,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
            where TSource : unmanaged
        {
            fixed (TSource* sourcePtr = source)
                Copy((nuint)sourcePtr, sourceByteOffset, (nuint)destination, destinationByteOffset, size, file, line);
        }

        // Between managed arrays, neither of them emulated RAM.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyUnmanaged<TSource, TDestination>(
            TSource[] source,
            uint sourceByteOffset,
            TDestination[] destination,
            uint destinationByteOffset,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
            where TSource : unmanaged
            where TDestination : unmanaged
        {
            fixed (TSource* sourcePtr = source)
            fixed (TDestination* destinationPtr = destination)
            {
                TouchCopy((nuint)sourcePtr, sourceByteOffset, (nuint)destinationPtr, destinationByteOffset, size);
                copy((nuint)sourcePtr, sourceByteOffset, (nuint)destinationPtr, destinationByteOffset, size);
            }

        }



        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyWrapped(
            nuint sourceBase,
            uint sourceSize,
            uint sourceByteOffset,
            nuint destinationBase,
            uint destinationSize,
            uint destinationByteOffset,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
        {
            if (size == 0 || sourceSize == 0 || destinationSize == 0)
                return;

            uint src = sourceByteOffset % sourceSize;
            uint dst = destinationByteOffset % destinationSize;
            uint remaining = size;

            // Ring-to-ring transfers split only at a source or destination wrap.
            // The generated native copier handles each contiguous span.
            while (remaining != 0)
            {
                uint chunk = Math.Min(remaining, Math.Min(sourceSize - src, destinationSize - dst));
                TouchCopy(sourceBase, src, destinationBase, dst, chunk);
                copy(sourceBase, src, destinationBase, dst, chunk);
                if (destinationBase == EeRamPtr)
                    DmaTrace.Record(dst, chunk, src, SourceKind(sourceBase), file, line);
                if (DmaTrace.WatchesPtr(destinationBase))
                    DmaTrace.WatchWrite(dst, chunk, src, SourceKind(sourceBase), file, line);
                remaining -= chunk;
                src += chunk;
                dst += chunk;
                if (src == sourceSize) src = 0;
                if (dst == destinationSize) dst = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyWrappedWords(
            uint[] source,
            int sourceWordOffset,
            uint[] destination,
            int destinationWordOffset,
            int wordCount)
        {
            if (wordCount <= 0)
                return;

            int sourceLength = source.Length;
            int destinationLength = destination.Length;

            fixed (uint* sourcePtr = source)
            fixed (uint* destinationPtr = destination)
            {
                int copied = 0;
                while (copied < wordCount)
                {
                    int src = (sourceWordOffset + copied) % sourceLength;
                    int dst = (destinationWordOffset + copied) % destinationLength;
                    int chunkWords = Math.Min(
                        wordCount - copied,
                        Math.Min(sourceLength - src, destinationLength - dst));

                    TouchCopy((nuint)sourcePtr, (uint)(src << 2), (nuint)destinationPtr, (uint)(dst << 2), (uint)(chunkWords << 2));
                    copy(
                        (nuint)sourcePtr,
                        (uint)(src << 2),
                        (nuint)destinationPtr,
                        (uint)(dst << 2),
                        (uint)(chunkWords << 2));
                    copied += chunkWords;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ZeroFill(
            nuint destinationBase,
            uint destinationByteOffset,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
        {
            if (size != 0)
            {
                Touch(destinationBase, destinationByteOffset, size);
                zeroFill(destinationBase, destinationByteOffset, size);
                if (destinationBase == EeRamPtr)
                    DmaTrace.Record(destinationByteOffset, size, 0, DmaTrace.SrcZero, file, line);
                if (DmaTrace.WatchesPtr(destinationBase))
                    DmaTrace.WatchWrite(destinationByteOffset, size, 0, DmaTrace.SrcZero, file, line);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ZeroFillWrapped(
            nuint destinationBase,
            uint destinationSize,
            uint destinationByteOffset,
            uint size,
            [CallerFilePath] string file = "",
            [CallerLineNumber] int line = 0)
        {
            if (size == 0 || destinationSize == 0)
                return;

            uint offset = destinationByteOffset % destinationSize;
            uint remaining = size;
            while (remaining != 0)
            {
                uint chunk = Math.Min(remaining, destinationSize - offset);
                Touch(destinationBase, offset, chunk);
                zeroFill(destinationBase, offset, chunk);
                if (destinationBase == EeRamPtr)
                    DmaTrace.Record(offset, chunk, 0, DmaTrace.SrcZero, file, line);
                if (DmaTrace.WatchesPtr(destinationBase))
                    DmaTrace.WatchWrite(offset, chunk, 0, DmaTrace.SrcZero, file, line);
                remaining -= chunk;
                offset = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong FillSequence(ulong* destination, int elementOffset, ulong firstValue, int elementCount)
        {
            if (elementCount <= 0)
                return firstValue;
            return fillSequence((nuint)destination, (nuint)(elementOffset * sizeof(ulong)), firstValue, (nuint)elementCount);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong FillSequence(
            ulong[] destination,
            int elementOffset,
            ulong firstValue,
            int elementCount)
        {
            if (elementCount <= 0)
                return firstValue;

            fixed (ulong* destinationPtr = destination)
            {
                return fillSequence(
                    (nuint)destinationPtr,
                    (nuint)(elementOffset * sizeof(ulong)),
                    firstValue,
                    (nuint)elementCount);
            }
        }


        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackV1V2(
            int sourceComponents,
            int bitsPerComponent,
            byte* source,
            uint sourceByteOffset,
            uint* destination,
            uint destinationWordOffset,
            uint vectorCount,
            bool zeroExtend,
            bool zeroV2W = false)
        {
            if (vectorCount == 0)
                return;

            if (zeroV2W && sourceComponents == 2 && bitsPerComponent == 32)
            {
                VifUnpackDirect(VifUnpackV2_32ZeroW, source + sourceByteOffset,
                    destination + destinationWordOffset, vectorCount);
                return;
            }

            int widthSlot = bitsPerComponent == 32 ? 0 : bitsPerComponent == 16 ? 1 : 2;
            int routineIndex = widthSlot + (zeroExtend ? 3 : 0);

            {
                var routine = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)(
                    sourceComponents == 1 ? vifUnpackV1[routineIndex] : vifUnpackV2[routineIndex]);
                routine(
                    (nuint)source,
                    sourceByteOffset,
                    (nuint)destination,
                    (nuint)(destinationWordOffset << 2),
                    vectorCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackV3(
            int bitsPerComponent,
            byte* source,
            uint sourceByteOffset,
            uint[] destination,
            uint destinationWordOffset,
            uint vectorCount,
            bool zeroExtend)
        {
            if (vectorCount == 0)
                return;

            int widthSlot = bitsPerComponent == 32 ? 0 : bitsPerComponent == 16 ? 1 : 2;
            int routineIndex = widthSlot + (zeroExtend ? 3 : 0);

            fixed (uint* destinationPtr = destination)
            {
                var routine = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, void>)vifUnpackV3[routineIndex];
                routine(
                    (nuint)source,
                    sourceByteOffset,
                    (nuint)destinationPtr,
                    (nuint)(destinationWordOffset << 2),
                    vectorCount);
            }
        }


        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackV4_16(
            byte* source,
            uint sourceByteOffset,
            uint* destination,
            uint destinationWordOffset,
            uint vectorCount,
            bool zeroExtend)
        {
            if (vectorCount == 0)
                return;

            {
                var routine = zeroExtend ? vifUnpackV4_16U : vifUnpackV4_16S;
                routine(
                    (nuint)source,
                    sourceByteOffset,
                    (nuint)destination,
                    (nuint)(destinationWordOffset << 2),
                    vectorCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void VifUnpackV4_8(
            byte* source,
            uint sourceByteOffset,
            uint* destination,
            uint destinationWordOffset,
            uint vectorCount,
            bool zeroExtend)
        {
            if (vectorCount == 0)
                return;

            {
                var routine = zeroExtend ? vifUnpackV4_8U : vifUnpackV4_8S;
                routine(
                    (nuint)source,
                    sourceByteOffset,
                    (nuint)destination,
                    (nuint)(destinationWordOffset << 2),
                    vectorCount);
            }
        }


        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // V4-32 under a MODE transform, unmasked and 1:1. The destination is VU data
        // memory and row is the unit ROW register, which MODE 2 and MODE 3 update.
        internal static void VifUnpackV4_32Mode(
            int mode,
            byte* source,
            uint sourceByteOffset,
            uint[] destination,
            uint destinationWordOffset,
            uint vectorCount,
            uint* row)
        {
            if (vectorCount == 0)
                return;

            fixed (uint* destinationPtr = destination)
            {
                var routine = (delegate* unmanaged[SuppressGCTransition]<nuint, nuint, nuint, nuint, nuint, nuint, void>)
                    vifUnpackV4_32Mode[mode];
                routine(
                    (nuint)source,
                    sourceByteOffset,
                    (nuint)destinationPtr,
                    (nuint)(destinationWordOffset << 2),
                    vectorCount,
                    (nuint)row);
            }
        }

        // Blends widened UNPACK vectors into VU data memory under STMASK. Returns the
        // write cycle to resume at, so a run split by the VU ring wrap keeps its place.
        internal static uint VifUnpackMaskedBlend(
            uint* widenedSource,
            uint[] destination,
            uint destinationWordOffset,
            ulong* phaseTable,
            uint* modeAdd,
            uint vectorCount,
            uint writeCycleLength,
            uint startCycle)
        {
            if (vectorCount == 0)
                return startCycle;

            fixed (uint* destinationPtr = destination)
            {
                return (uint)vifUnpackMaskedBlend(
                    (nuint)widenedSource,
                    (nuint)(destinationPtr + destinationWordOffset),
                    (nuint)phaseTable,
                    (nuint)modeAdd,
                    vectorCount,
                    writeCycleLength,
                    startCycle);
            }
        }

        internal static void VifUnpackV4_5(
            byte* source,
            uint sourceByteOffset,
            uint[] destination,
            uint destinationWordOffset,
            uint vectorCount)
        {
            if (vectorCount == 0)
                return;

            fixed (uint* destinationPtr = destination)
            {
                vifUnpackV4_5(
                    (nuint)source,
                    sourceByteOffset,
                    (nuint)destinationPtr,
                    (nuint)(destinationWordOffset << 2),
                    vectorCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Move(
            nuint srcMemPtr,
            uint srcAddr,
            nuint dstMemPtr,
            uint dstAddr,
            uint size)
        {
            TouchCopy(srcMemPtr, srcAddr, dstMemPtr, dstAddr, size);
            move(srcMemPtr, srcAddr, dstMemPtr, dstAddr, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void MoveUnmanaged<T>(
            T[] source,
            uint sourceByteOffset,
            T[] destination,
            uint destinationByteOffset,
            uint size)
            where T : unmanaged
        {
            fixed (T* sourcePtr = source)
            fixed (T* destinationPtr = destination)
            {
                TouchCopy((nuint)sourcePtr, sourceByteOffset, (nuint)destinationPtr, destinationByteOffset, size);
                move((nuint)sourcePtr, sourceByteOffset, (nuint)destinationPtr, destinationByteOffset, size);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CopyWrappedBytes(
            byte[] source,
            uint sourceOffset,
            byte[] destination,
            uint destinationOffset,
            uint size)
        {
            if (size == 0)
                return;

            uint sourceLength = (uint)source.Length;
            uint destinationLength = (uint)destination.Length;

            fixed (byte* sourcePtr = source)
            fixed (byte* destinationPtr = destination)
            {
                uint copied = 0;
                while (copied != size)
                {
                    uint src = (sourceOffset + copied) % sourceLength;
                    uint dst = (destinationOffset + copied) % destinationLength;
                    uint chunk = Math.Min(
                        size - copied,
                        Math.Min(sourceLength - src, destinationLength - dst));

                    TouchCopy((nuint)sourcePtr, src, (nuint)destinationPtr, dst, chunk);
                    copy((nuint)sourcePtr, src, (nuint)destinationPtr, dst, chunk);
                    copied += chunk;
                }
            }
        }

    }
}
