namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        // FIFO packets carry either indices into DMA arrays, packed inline data,
        // or complete current-attribute records. No CPU vertex transformation.
        // The draw packet stores only registers actually consumed by Vulkan.
        // Constant/program snapshots are immutable within a submitted batch.
        internal const int DrawHeaderWords = 896;
        internal const int ProgrammableDrawHeaderWords = 384;
        internal const int DrawTransformRegisters = 148;
        internal const int DrawRasterRegisters = 152;
        internal const int DrawTextures = 284;
        private int drawConstantsOffset = -1, drawProgramOffset = -1;
        // Set by every write since the last draw looked.
        private bool constantsChanged = true, programChanged = true;
        internal const int DrawDataWords = 4 * 1024 * 1024;
        // Behind the draws: the combiner programs the renderer adds to a batch.
        internal const int CombinerProgramWords = 8 * 4;
        internal const int DrawDataLimit = DrawDataWords - SurfaceTransferCapacity * CombinerProgramWords;
        private uint[] kelvinDrawData = NewDrawData();
        private readonly uint[] kelvinPendingVertices = new uint[1024 * 1024];
        private int kelvinDrawWords, kelvinPendingWords;
        private uint kelvinDrawMode;
        private string kelvinDrawError = string.Empty;

        private int KelvinDrawFailure(string reason)
        {
            kelvinDrawError = $"{reason}; primitive={kelvinPrimitive} mode={kelvinDrawMode} words={kelvinPendingWords} " +
                $"format={kelvinSurface.Format:X8} pitch={kelvinSurface.Pitch:X8} clip={kelvinSurface.ClipHorizontal:X8}/{kelvinSurface.ClipVertical:X8} " +
                $"color={kelvinSurface.ColorOffset:X8} zeta={kelvinSurface.ZetaOffset:X8} raster={graphContext[0x194C / 4]:X8} " +
                $"stencil={graphContext[0x1950 / 4]:X8} stages={graphContext[0x199C / 4]:X8}";
            return -2;
        }

        internal void CompleteKelvinSamples(uint count)
        {
            lock (fifoLock) kelvinZPassCount += count;
        }

        private void ResetKelvinDraw()
        {
            kelvinPendingWords = 0;
            kelvinDrawMode = 0;
            kelvinDrawError = string.Empty;
        }

        private static uint AttributeBytes(uint format)
        {
            uint count = (format >> 4) & 15;
            if (count == 0) return 0;
            return (format & 15) switch
            {
                0 or 4 => count,
                1 or 5 => count * 2,
                2 => count * 4,
                6 => 4,
                _ => 0
            };
        }

        private int AppendKelvinVertex(uint mode, uint data)
        {
            if (kelvinPrimitive == 0 || (kelvinPendingWords != 0 && kelvinDrawMode != mode) ||
                kelvinPendingWords == kelvinPendingVertices.Length) return -2;
            kelvinDrawMode = mode;
            kelvinPendingVertices[kelvinPendingWords++] = data;
            return 0;
        }

        private int SubmitKelvinImmediate()
        {
            if (kelvinPrimitive == 0 || (kelvinPendingWords != 0 && kelvinDrawMode != 2) ||
                kelvinPendingWords > kelvinPendingVertices.Length - 64) return -2;
            kelvinDrawMode = 2;
            Array.Copy(kelvinVertexAttributes, 0, kelvinPendingVertices, kelvinPendingWords, 64);
            kelvinPendingWords += 64;
            return 0;
        }

        private int KelvinDrawMethod(uint method, uint data)
        {
            if (kelvinPrimitive == 0) return -2;
            switch (method)
            {
                case 0x1800:
                    if (kelvinPendingWords > kelvinPendingVertices.Length - 2 || (kelvinPendingWords != 0 && kelvinDrawMode != 0)) return -2;
                    kelvinDrawMode = 0;
                    kelvinPendingVertices[kelvinPendingWords++] = data & 0xFFFF;
                    kelvinPendingVertices[kelvinPendingWords++] = data >> 16;
                    return 0;
                case 0x1808:
                    return AppendKelvinVertex(0, data);
                case 0x1810:
                    uint first = data & 0xFFFFFF, count = (data >> 24) + 1;
                    if ((kelvinPendingWords != 0 && kelvinDrawMode != 0) || kelvinPendingWords + count > kelvinPendingVertices.Length) return -2;
                    kelvinDrawMode = 0;
                    for (uint i = 0; i < count; i++) kelvinPendingVertices[kelvinPendingWords++] = first + i;
                    return 0;
                case 0x1818:
                    return AppendKelvinVertex(1, data);
                default:
                    return -2;
            }
        }

        private int KelvinBeginEnd(uint primitive)
        {
            if (primitive > 10) return KelvinDrawFailure($"invalid primitive {primitive}");
            // A redundant BEGIN does not terminate or replace the active primitive.
            if (primitive != 0 && kelvinPrimitive != 0) return 0;
            if (primitive != 0)
            {
                kelvinPrimitive = primitive;
                kelvinPendingWords = 0;
                kelvinDrawMode = 0;
                return 0;
            }
            if (kelvinPendingWords != 0)
            {
                int status = QueueKelvinDraw();
                if (status != 0) return status;
            }
            kelvinPrimitive = 0;
            kelvinPendingWords = 0;
            return 0;
        }

        // Smallest and largest index of a draw's index list (SIMD, then the tail).
        private static void IndexRange(ReadOnlySpan<uint> indices, out uint min, out uint max)
        {
            min = uint.MaxValue; max = 0;
            int i = 0, width = System.Numerics.Vector<uint>.Count;
            if (System.Numerics.Vector.IsHardwareAccelerated && indices.Length >= width)
            {
                var low = new System.Numerics.Vector<uint>(uint.MaxValue);
                var high = System.Numerics.Vector<uint>.Zero;
                for (; i <= indices.Length - width; i += width)
                {
                    var value = new System.Numerics.Vector<uint>(indices.Slice(i));
                    low = System.Numerics.Vector.Min(low, value);
                    high = System.Numerics.Vector.Max(high, value);
                }
                for (int lane = 0; lane < width; lane++) { min = Math.Min(min, low[lane]); max = Math.Max(max, high[lane]); }
            }
            for (; i < indices.Length; i++) { min = Math.Min(min, indices[i]); max = Math.Max(max, indices[i]); }
        }

        private int QueueKelvinDraw()
        {
            if (surfaceTransferCount == surfaceTransfers.Length || kelvinDrawWords + DrawHeaderWords + kelvinPendingWords + graphConstants.Length + graphProgram.Length > DrawDataLimit)
                return surfaceTransferCount != 0 ? 1 : KelvinDrawFailure("draw packet exceeds storage capacity");
            uint format = kelvinSurface.Format, colorFormat = format & 15, depthFormat = (format >> 4) & 15;
            uint layout = (format >> 8) & 15, aa = (format >> 12) & 15;
            uint x = kelvinSurface.ClipHorizontal & 0xFFFF, y = kelvinSurface.ClipVertical & 0xFFFF;
            uint w = kelvinSurface.ClipHorizontal >> 16, h = kelvinSurface.ClipVertical >> 16;
            if (w == 0 || h == 0) return 0;
            if (layout is not (1 or 2) || aa > 2)
                return KelvinDrawFailure($"invalid surface layout {layout} or sample mode {aa}");
            // NV2A stores samples in an expanded pixel grid, just as in the clear path.
            // Rasterize the grid on the GPU, retaining each stored sample rather than
            // resolving to one host pixel and duplicating that value into guest memory.
            uint sampleX = aa == 0 ? 1u : 2u, sampleY = aa == 2 ? 2u : 1u;
            x *= sampleX;
            y *= sampleY;
            w *= sampleX;
            h *= sampleY;
            if (w > 4096 || h > 4096 || x + w > 4096 || y + h > 4096 ||
                (ulong)w * h * 4 > PX86.XBOXEmulator.Memory.RAM.SIZE_RAM)
                return KelvinDrawFailure("expanded surface exceeds attachment capacity");
            uint raster = graphContext[0x194C / 4], stencil = graphContext[0x1950 / 4];
            uint channels = ((raster >> 27) & 1) << 4 | ((raster >> 28) & 1) << 5 |
                ((raster >> 29) & 1) << 6 | ((raster >> 26) & 1) << 7;
            uint colorMask = 0;
            uint lx = layout == 2 ? ((format >> 16) & 255) + (aa != 0 ? 1u : 0u) : 0;
            uint ly = layout == 2 ? (format >> 24) + (aa == 2 ? 1u : 0u) : 0;
            // Binding a DMA object does not enable a color, depth or stencil
            // access. Inactive targets can legally have offset zero.
            Surface color = new Surface { X = x, Y = y };
            if (channels != 0)
            {
                if (ColorClearMask(colorFormat, channels, out uint bytes, out uint mask, out uint forcedMask, out _) < 0)
                    return KelvinDrawFailure($"unsupported color format {colorFormat:X}");
                colorMask = mask | forcedMask;
                if (colorMask != 0)
                {
                    uint pitch = layout == 1 ? kelvinSurface.Pitch & 0xFFFF : 0;
                    if (!kelvinSurface.ColorBound || (layout == 1 && pitch == 0) ||
                        BuildSurface(kelvinSurface.ColorDMA, kelvinSurface.ColorOffset, pitch, bytes, lx, ly, x, y, w, h, true, out color) < 0)
                        return KelvinDrawFailure($"invalid color surface DMA={kelvinSurface.ColorDMA:X8} bound={kelvinSurface.ColorBound} bytes={bytes}");
                }
            }
            bool depthTest = (raster & (1u << 14)) != 0;
            bool stencilTest = (stencil & 1) != 0 && depthFormat == 2;
            bool depthWrite = depthTest && (raster & (1u << 24)) != 0;
            uint stencilMask = stencilTest && (raster & (1u << 25)) != 0 ? stencil >> 24 : 0;
            if ((graphContext[0x1954 / 4] & 0xFFF) == 0x111) stencilMask = 0;
            uint activeDepthFormat = 0;
            Surface depth = default;
            if (depthTest || stencilTest)
            {
                uint pitch = layout == 1 ? kelvinSurface.Pitch >> 16 : 0;
                if (!kelvinSurface.ZetaBound || depthFormat is not (1 or 2) || (layout == 1 && pitch == 0) ||
                    BuildSurface(kelvinSurface.ZetaDMA, kelvinSurface.ZetaOffset, pitch, depthFormat == 1 ? 2u : 4u, lx, ly, x, y, w, h,
                        depthWrite || stencilMask != 0, out depth) < 0)
                    return KelvinDrawFailure($"invalid zeta surface DMA={kelvinSurface.ZetaDMA:X8} bound={kelvinSurface.ZetaBound} format={depthFormat}");
                activeDepthFormat = depthFormat;
            }

            int start = kelvinDrawWords;
            uint[] words = kelvinDrawData;
            uint transformMode = graphContext[0xFB4 / 4] >> 30;
            int headerWords = transformMode == 2 ? ProgrammableDrawHeaderWords : DrawHeaderWords;
            // Everything else in the header is written below.
            Array.Clear(words, start, 80);
            Array.Clear(words, start + 144, 4);
            Array.Clear(words, start + DrawTextures, 64);
            if (transformMode != 2) Array.Clear(words, start + 864, DrawHeaderWords - 864);
            uint stride = 0, min = uint.MaxValue, max = 0, count;
            if (kelvinDrawMode == 0)
            {
                count = (uint)kelvinPendingWords;
                IndexRange(kelvinPendingVertices.AsSpan(0, kelvinPendingWords), out min, out max);
            }
            else if (kelvinDrawMode == 1)
            {
                for (int i = 0; i < 16; i++)
                {
                    uint size = AttributeBytes(kelvinVertexFormats[i]);
                    words[start + 16 + i * 4 + 3] = stride;
                    stride += (size + 3) / 4;
                }
                if (stride == 0 || (uint)kelvinPendingWords % stride != 0)
                    return KelvinDrawFailure($"inline vertex word count is not divisible by stride {stride}");
                count = (uint)kelvinPendingWords / stride;
            }
            else count = (uint)kelvinPendingWords / 64;
            uint minimum = kelvinPrimitive switch
            {
                1 => 1u,
                2 or 3 or 4 => 2u,
                5 or 6 or 7 or 10 => 3u,
                8 or 9 => 4u,
                _ => uint.MaxValue
            };
            if (count < minimum) return 0;
            for (int i = 0; i < 16; i++)
            {
                int entry = start + 16 + i * 4;
                uint vertexFormat = kelvinVertexFormats[i];
                words[entry] = vertexFormat;
                uint size = AttributeBytes(vertexFormat);
                if (size == 0 || kelvinDrawMode != 0) continue;
                if (KelvinVertexAddress((uint)i, min, size, out uint first) < 0 ||
                    KelvinVertexAddress((uint)i, max, size, out uint last) < 0 || last < first)
                    return KelvinDrawFailure($"vertex DMA slot={i} format={vertexFormat:X8} offset={kelvinVertexOffsets[i]:X8} first={min} last={max}");
                words[entry + 1] = first;
                words[entry + 2] = vertexFormat >> 8;
                words[entry + 3] = last - first + size;
            }
            words[start] = kelvinPrimitive;
            words[start + 1] = kelvinDrawMode;
            words[start + 2] = count;
            words[start + 3] = stride;
            words[start + 4] = colorFormat;
            words[start + 5] = depthFormat;
            words[start + 6] = transformMode;
            words[start + 7] = (graphContext[0xFB8 / 4] >> 8) & 255;
            words[start + 8] = min;
            words[start + 9] = kelvinZPassEnable ? 1u : 0u;
            words[start + 10] = kelvinProgramWrite ? 1u : 0u;
            words[start + 11] = colorMask;
            words[start + 12] = depthWrite ? 1u : 0u;
            words[start + 13] = stencilMask;
            words[start + 14] = sampleX;
            words[start + 15] = sampleY;
            // Polygon offset scale factor (0x1AA8) and bias (0x1AA4) as two
            // halves; the pixel shader applies them when the primitive's
            // point/line/fill offset enable (0x1990 bits 6-8) is set.
            words[start + 147] = (graphContext[0x1990 / 4] & 0x1C0) == 0 ? 0u :
                (uint)BitConverter.HalfToUInt16Bits((Half)BitConverter.UInt32BitsToSingle(graphContext[0x1AA8 / 4])) |
                (uint)BitConverter.HalfToUInt16Bits((Half)BitConverter.UInt32BitsToSingle(graphContext[0x1AA4 / 4])) << 16;
            Array.Copy(kelvinVertexAttributes, 0, words, start + 80, 64);
            Array.Copy(graphContext, 0xFB4 / 4, words, start + DrawTransformRegisters, 4);
            Array.Copy(graphContext, 0x1800 / 4, words, start + DrawRasterRegisters, 132);
            if (CaptureKelvinTextures(start) < 0) return -2;
            Array.Copy(kelvinPolygonStipple, 0, words, start + 348, 32);
            Array.Copy(kelvinTextureMatrixEnable, 0, words, start + 380, 4);
            if (transformMode != 2)
            {
                // Programmable vertex execution never reads fixed-function lights.
                Array.Copy(kelvinLightA, 0, words, start + 384, kelvinLightA.Length);
                Array.Copy(kelvinLightB, 0, words, start + 488, kelvinLightB.Length);
                Array.Copy(kelvinLightRange, 0, words, start + 692, kelvinLightRange.Length);
                Array.Copy(kelvinLightHalfVector, 0, words, start + 700, kelvinLightHalfVector.Length);
                Array.Copy(kelvinLightDirection, 0, words, start + 724, kelvinLightDirection.Length);
                Array.Copy(kelvinLightFalloff, 0, words, start + 748, kelvinLightFalloff.Length);
                Array.Copy(kelvinLightSpot, 0, words, start + 772, kelvinLightSpot.Length);
                Array.Copy(kelvinLightPosition, 0, words, start + 804, kelvinLightPosition.Length);
                Array.Copy(kelvinLightAttenuation, 0, words, start + 828, kelvinLightAttenuation.Length);
                Array.Copy(kelvinSpecular, 0, words, start + 852, kelvinSpecular.Length);
            }
            words[start + 146] = (uint)headerWords;
            Array.Copy(kelvinPendingVertices, 0, words, start + headerWords, kelvinPendingWords);
            kelvinDrawWords = start + headerWords + kelvinPendingWords;
            // A later FIFO method may change any state. Reuse only an identical
            // snapshot, never a live mutable register array or an earlier batch.
            if (drawConstantsOffset < 0 || constantsChanged && !graphConstants.AsSpan().SequenceEqual(words.AsSpan(drawConstantsOffset, graphConstants.Length)))
            {
                drawConstantsOffset = kelvinDrawWords;
                graphConstants.AsSpan().CopyTo(words.AsSpan(kelvinDrawWords));
                kelvinDrawWords += graphConstants.Length;
            }
            constantsChanged = false;
            words[start + 144] = (uint)drawConstantsOffset;
            if (transformMode == 2)
            {
                if (drawProgramOffset < 0 || programChanged && !graphProgram.AsSpan().SequenceEqual(words.AsSpan(drawProgramOffset, graphProgram.Length)))
                {
                    drawProgramOffset = kelvinDrawWords;
                    graphProgram.AsSpan().CopyTo(words.AsSpan(kelvinDrawWords));
                    kelvinDrawWords += graphProgram.Length;
                }
                programChanged = false;
                words[start + 145] = (uint)drawProgramOffset;
            }
            if (kelvinDrawMode == 0) SnapshotVertexStreams(start);
            EnqueueSurfaceTransfer(new SurfaceTransfer
            {
                Operation = 4, Width = w, Height = h, Mask = (uint)start,
                Value = colorFormat, Alpha = activeDepthFormat, Source = depth, Destination = color
            });
            return 0;
        }

        // Vertex arrays are fetched when the draw is decoded, i.e. when the guest
        // kicked it, and travel in the batch's draw data: the guest may refill
        // the buffer as soon as the batch completes in guest time, before the
        // host GPU executed it. A stream is copied only if it is small and no
        // GPU result is pending on it (render-to-vertex data stays in UMA and
        // is guarded as a GPU source). The address keeps the draw-buffer tag
        // (bit 31) used for staged DMA ranges. A larger stream is copied once the
        // guest has refilled its memory while a batch still had to read it.
        private const uint VertexSnapshotBytes = 16384, RefilledSnapshotBytes = 1024 * 1024;
        private readonly byte[] refilledSourcePages = new byte[PX86.XBOXEmulator.Memory.RAM.SIZE_RAM >> 12];
        internal void SourceRefilled(uint address) =>
            refilledSourcePages[(address & PX86.XBOXEmulator.Memory.RAM.RAM_MASK) >> 12] = 1;
        private bool RefilledSource(uint first, uint end) =>
            refilledSourcePages.AsSpan((int)(first >> 12), (int)(((end - 1) >> 12) - (first >> 12) + 1)).Contains((byte)1);
        // Large copies of the open batch: draws often share one stream.
        private readonly (uint First, uint End, int Offset, ulong Sequence)[] largeSnapshots = new (uint, uint, int, ulong)[8];
        private int nextLargeSnapshot;
        private int FindLargeSnapshot(byte* memory, uint first, uint end)
        {
            foreach (ref readonly var copy in largeSnapshots.AsSpan())
            {
                if (copy.Sequence != HandoffSequence + 1 || first < copy.First || end > copy.End) continue;
                int offset = copy.Offset + (int)((first - copy.First) / 4), words = (int)((end - first) / 4);
                if (offset + words <= kelvinDrawWords && new ReadOnlySpan<uint>(memory + first, words).SequenceEqual(kelvinDrawData.AsSpan(offset, words))) return offset;
            }
            return -1;
        }
        private void SnapshotVertexStreams(int start)
        {
            uint[] words = kelvinDrawData;
            Span<(uint First, uint End)> streams = stackalloc (uint, uint)[16];
            int count = 0;
            for (int i = 0; i < 16; i++)
            {
                int entry = start + 16 + i * 4;
                uint address = words[entry + 1], length = words[entry + 3];
                if (length == 0 || (ulong)address + length > PX86.XBOXEmulator.Memory.RAM.SIZE_RAM) continue;
                uint first = address & ~3u, end = (address + length + 3u) & ~3u;
                int at = count++;
                while (at > 0 && streams[at - 1].First > first) { streams[at] = streams[at - 1]; at--; }
                streams[at] = (first, end);
            }
            fixed (byte* memory = ram.MainRAM)
                for (int i = 0; i < count;)
                {
                    uint first = streams[i].First, end = streams[i++].End;
                    while (i < count && streams[i].First <= end) end = Math.Max(end, streams[i++].End);
                    uint size = end - first;
                    bool large = size > VertexSnapshotBytes;
                    if (large && (size > RefilledSnapshotBytes || !RefilledSource(first, end))) continue;
                    if (kelvinDrawWords + (int)(size / 4) > DrawDataLimit) continue;
                    bool pending = false;
                    for (uint page = first >> 12; page <= (end - 1) >> 12 && !pending; page++)
                    {
                        if (gpuResultSequence[page] == 0 || gpuResultWritten[page] == 0) continue;
                        // Line-precise, as the CPU guards: a vertex buffer may
                        // share its first or last page with a render target.
                        uint from = Math.Max(first, page << 12), to = Math.Min(end, (page + 1) << 12);
                        pending = PX86.XBOXEmulator.CPU.JITx86_x86ia32.GpuLinesMarked(false, from, (int)(to - from));
                    }
                    if (pending) continue;
                    if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess(first, (int)size, false);
                    int offset = large ? FindLargeSnapshot(memory, first, end) : -1;
                    if (offset < 0)
                    {
                        offset = kelvinDrawWords;
                        new ReadOnlySpan<uint>(memory + first, (int)(size / 4)).CopyTo(words.AsSpan(offset));
                        kelvinDrawWords += (int)(size / 4);
                        if (large) largeSnapshots[nextLargeSnapshot++ & 7] = (first, end, offset, HandoffSequence + 1);
                    }
                    for (int attribute = 0; attribute < 16; attribute++)
                    {
                        int entry = start + 16 + attribute * 4;
                        uint address = words[entry + 1], length = words[entry + 3];
                        if (length != 0 && address >= first && (ulong)address + length <= end)
                            words[entry + 1] = 0x80000000u | ((uint)offset * 4 + address - first);
                    }
                }
        }

        private int CaptureKelvinTextures(int start)
        {
            uint programs = graphContext[0x199C / 4];
            for (uint stage = 0; stage < 4; stage++)
            {
                uint mode = (programs >> (int)(stage * 5)) & 31;
                uint control = graphContext[0x19CC / 4 + stage];
                if (mode is 0 or 4 or 5) continue;
                // DOTPRODUCT has an intermediate scalar but no texture DMA or RGBA output.
                // Dependent fetches consume those scalars, including the stage-3 lookahead for diffuse.
                bool dot = mode is 9 or 10 or 11 or 12 or 13 or 14 or 17;
                if (dot)
                {
                    if (stage == 0 || (mode == 17 && stage == 3) || ((mode is 9 or 10) && stage < 2) ||
                        (mode == 11 && stage != 2) || ((mode is 12 or 13 or 14) && stage != 3))
                        return KelvinDrawFailure($"texture stage {stage} invalid dot shader operation {mode}");
                    uint inputs = graphContext[0x1998 / 4];
                    uint prev = stage == 1 ? 0 : (inputs >> (int)(16 + (stage - 2) * 4)) & 15;
                    uint mapping = (inputs >> (int)((stage - 1) * 4)) & 15;
                    if (prev >= stage || mapping > 7)
                        return KelvinDrawFailure($"texture stage {stage} invalid dot mapping/input {mapping}/{prev}");
                    uint priorMode = (programs >> (int)((stage - 1) * 5)) & 31;
                    if ((mode is 9 or 10) && priorMode != 17 || mode == 11 && (priorMode != 17 || ((programs >> 15) & 31) != 12 || ((inputs >> 20) & 15) >= 2) ||
                        (mode is 12 or 13 or 14) && (((programs >> 5) & 31) != 17 || priorMode != 17 && !(mode == 12 && priorMode == 11)))
                        return KelvinDrawFailure($"texture stage {stage} invalid dot shader dependency");
                    if (mode is 10 or 17) continue;
                }
                if ((control & 0x40000000) == 0) continue;
                // Texture operations that fetch memory share a captured DMA layout.
                if (mode is not (1 or 2 or 3 or 6 or 7 or 9 or 11 or 12 or 13 or 14 or 15 or 16) || (stage == 0 && mode is not (1 or 2 or 3)))
                    return KelvinDrawFailure($"texture stage {stage} shader operation {mode} not implemented");
                uint format = graphContext[0x1A04 / 4 + stage];
                uint type = (format >> 8) & 127;
                uint dimensionality = (format >> 6) & 3;
                bool cube = (format & 4) != 0;
                bool volume = dimensionality == 3;
                if (cube && volume) return KelvinDrawFailure($"texture stage {stage} invalid cube volume format={format:X8}");
                uint size = type switch
                {
                    0 or 1 or 0x0B or 0x13 or 0x19 or 0x1B or 0x1F => 1,
                    2 or 3 or 4 or 5 or 0x10 or 0x11 or 0x16 or 0x17 or 0x1A or 0x1C or 0x1D or 0x20 or 0x24 or 0x25 or 0x27 or 0x28 or 0x29 or 0x2C or 0x2D or 0x30 or 0x31 or 0x32 or 0x34 or 0x35 => 2,
                    6 or 7 or 0x12 or 0x1E or 0x2A or 0x2B or 0x2E or 0x2F or 0x33 or 0x36 or 0x3A or 0x3B or 0x3C or 0x3F or 0x40 or 0x41 => 4,
                    0x0C => 8,
                    0x0E or 0x0F => 16,
                    _ => 0
                };
                if (size == 0) return KelvinDrawFailure($"texture stage {stage} format {type:X2} not implemented");
                bool linear = type is 0x10 or 0x11 or 0x12 or 0x13 or 0x16 or 0x17 or 0x1B or 0x1C or 0x1D or 0x1E or 0x1F or 0x20 or 0x24 or 0x25 or 0x2E or 0x2F or 0x30 or 0x31 or 0x34 or 0x35 or 0x36 or 0x3F or 0x40 or 0x41;
                bool packedVideo = type is 0x24 or 0x25 or 0x34;
                uint width, height, depth = 1, pitch = 0;
                ulong rowBytes = 0;
                if (linear && (cube || volume)) return KelvinDrawFailure($"texture stage {stage} invalid pitched cube/volume format={format:X8}");
                if (linear)
                {
                    uint rect = graphContext[0x1A14 / 4 + stage];
                    width = rect >> 16; height = rect & 0xFFFF;
                    pitch = graphContext[0x19DC / 4 + stage] >> 16;
                    rowBytes = packedVideo ? ((ulong)width + 1) / 2 * 4 : (ulong)width * size;
                    if (width == 0 || height == 0 || rowBytes > pitch)
                        return KelvinDrawFailure($"texture stage {stage} invalid linear dimensions {width}x{height}, pitch={pitch}, format={format:X8}");
                }
                else
                {
                    width = 1u << (int)((format >> 20) & 15);
                    height = 1u << (int)((format >> 24) & 15);
                    if (volume) depth = 1u << (int)(format >> 28);
                }
                if (width > 4096 || height > 4096 || depth > 4096 || (cube && width != height))
                    return KelvinDrawFailure($"texture stage {stage} exceeds supported dimensions {width}x{height}");
                uint storageLevels = linear ? 1u : Math.Max(1u, (format >> 16) & 15);
                if (!linear)
                {
                    uint lastMip = Math.Max((format >> 20) & 15, (format >> 24) & 15);
                    if (volume) lastMip = Math.Max(lastMip, format >> 28);
                    storageLevels = Math.Min(storageLevels, lastMip + 1);
                }
                uint levels = Math.Min(storageLevels, (((control >> 6) & 4095) + 255) / 256 + 1);
                // Face stride depends on all stored mip levels, not the LOD clamp.
                // All six faces occupy consecutive 128-byte-aligned regions.
                bool border = !linear && (format & 8) == 0;
                uint physicalWidth = border ? Math.Max(16u, width * 2) : width;
                uint physicalHeight = border ? Math.Max(16u, height * 2) : height;
                uint physicalDepth = border && volume ? Math.Max(16u, depth * 2) : depth;
                ulong length = 0;
                for (uint level = 0; level < storageLevels; level++)
                {
                    uint u = Math.Max(1u, physicalWidth >> (int)level);
                    uint v = Math.Max(1u, physicalHeight >> (int)level);
                    uint p = Math.Max(1u, physicalDepth >> (int)level);
                    length += linear ? (ulong)pitch * (height - 1) + rowBytes :
                        size >= 8 ? (ulong)((u + 3) / 4) * ((v + 3) / 4) * p * size : (ulong)u * v * p * size;
                }
                ulong faceStride = cube ? (length + 127) & ~127ul : 0;
                if (cube) length = faceStride * 5 + length;
                if (KelvinTextureAddress(stage, length, out uint address) < 0)
                    return KelvinDrawFailure($"texture stage {stage} DMA range offset={graphContext[0x1A24 / 4 + stage]:X8} format={format:X8} length={length}");
                int entry = start + DrawTextures + (int)stage * 16;
                kelvinDrawData[entry] = address;
                kelvinDrawData[entry + 1] = width;
                kelvinDrawData[entry + 2] = height;
                kelvinDrawData[entry + 3] = pitch;
                kelvinDrawData[entry + 4] = type;
                kelvinDrawData[entry + 5] = (uint)length;
                kelvinDrawData[entry + 6] = levels;
                kelvinDrawData[entry + 7] = size;
                kelvinDrawData[entry + 10] = depth;
                kelvinDrawData[entry + 11] = (uint)faceStride;
                kelvinDrawData[entry + 12] = physicalWidth;
                kelvinDrawData[entry + 13] = physicalHeight;
                kelvinDrawData[entry + 14] = physicalDepth;
                kelvinDrawData[entry + 15] = border ? 1u : 0u;
                if (type == 0x0B)
                {
                    uint palette = graphContext[0x1A34 / 4 + stage];
                    KelvinDMA dma = (palette & 1) == 0 ? kelvinTextureA : kelvinTextureB;
                    uint entries = 256u >> (int)((palette >> 2) & 3);
                    if (!dma.Bound || SurfaceAddress(dma.Instance, palette & 0xFFFFFFC0, entries * 4, false, out uint pal) < 0)
                        return KelvinDrawFailure($"texture stage {stage} palette DMA={dma.Instance:X8} descriptor={palette:X8}");
                    kelvinDrawData[entry + 8] = pal;
                    kelvinDrawData[entry + 9] = entries;
                }
            }
            return 0;
        }
    }
}
