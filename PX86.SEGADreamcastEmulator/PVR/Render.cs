using PX86.SEGADreamcastEmulator.HWController;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // One STARTRENDER as the renderer needs it: where the parts of the geometry are, the size,
    // and how the finished frame is written back and shown. The geometry is written once,
    // straight into GPU-visible memory (VideoBatch), as 32-bit words:
    //   vertices (PVR.Vertex), alternates (PVR.VertexAlt), polygons (PolyWords),
    //   corners (vertex, vertex its colors come from, polygon),
    //   translucent volume faces and volume headers.
    public struct RasterFrame
    {
        public const int VertexWords = 13, AlternateWords = 10, CornerWords = 3;
        public const int PolyWords = 8;     // isp tsp tcw list | clip texture (depth, 0) or (uvMin, uvMax)
        // Translucent modifier volumes: faces of 12 floats (x0 y0 z0 x1 | y1 z1 x2 y2 |
        // z2 clip 0 0), then one 8-float header per closed volume (min x, min y, max x, max y |
        // first face, faces, end, 0; end 1 inclusion, 2 exclusion).
        public const int FaceFloats = 12, VolumeFloats = 8;
        // List word bits beside the list type.
        public const uint ListShadow = 0x100, ListOutsideVolumes = 0x200, ListInsideVolumes = 0x400, ListShadowInVolumes = 0x800;
        public const uint ListDepth = 0x1000;       // depth comes from the polygon, not from 1/w
        public const uint ListSecondSet = 0x2000;   // texture coordinates and colors of the second set
        public const int DrawInts = 6;      // first, count, pipeline, depth mode, depth write, stencil mode
        // Pipelines: 0 no blend, 1 + src * 8 + dst blended, 65 color writes off, 66 the depth of
        // opaque pixels alone.
        public const int PipelineNoColor = 65, PipelineOpaqueDepth = 66;
        // Stencil: bit 7 = surface takes modifier volumes, bit 6 = inside a volume, bit 0 = parity.
        public const int StencilOff = 0, StencilAffected = 1, StencilUnaffected = 2, StencilVolumeFace = 3;
        public const int StencilInclusion = 4, StencilExclusion = 5, StencilClearParity = 6, StencilModified = 7;
        public int VertexCount;                             // corners drawn
        public int AlternateStart, PolyStart, CornerStart;  // first words
        public int FaceStart, VolumeStart, VolumeCount;     // translucent volumes: first words, volumes
        public int DrawCount, DecodeCount;
        public int Width, Height;                 // native render extent (tiles)
        public int ClipX0, ClipY0, ClipX1, ClipY1;  // FB_X/Y_CLIP, inclusive
        public bool Halve;                        // SCALER_CTL horizontal 2:1
        public float LineScale, FirstLine;        // SCALER_CTL vertical: rendered lines per written line, and where the first starts
        public bool Field;                        // the frame is written as one field of an interlaced picture
        public readonly int WrittenLines => Math.Min(Height, (int)MathF.Ceiling(Height / LineScale));
        public uint WriteAddress;                 // FB_W_SOF the frame is written to
        public uint WriteControl;                 // FB_W_CTRL: pixel format, K value, alpha threshold
        public uint WriteStride;                  // FB_W_LINESTRIDE in bytes
        public float ClearDepth;
    }

    // STARTRENDER: the TA context becomes a GPU draw list. The ISP/TSP work itself
    // (rasterization, texturing, blending, modifier volumes, framebuffer write) runs
    // on the GPU; the CPU only orders the triangles as the ISP would.
    public sealed unsafe partial class PVR
    {
        private const int MaxRenderWidth = 1280, MaxRenderHeight = 1024;
        private static readonly byte* Vram = (byte*)RAM.PVR_VRAM;
        private int renderWidth, renderHeight;
        public ulong RenderCount { get; private set; }

        // Translucent triangles for per-triangle depth sorting.
        private struct SortedTriangle { public int Poly, A, B, C; }
        private readonly SortedTriangle[] sorted = new SortedTriangle[RenderContext.MaxVertices];
        // Auto-sort: depth above submission number, so equal depths keep their order.
        private readonly ulong[] sortKeys = new ulong[RenderContext.MaxVertices];
        private bool autoSort, opaqueDepth;
        // Per translucent polygon: its record (the next one is its second set's).
        private readonly int[] polyRecord = new int[RenderContext.MaxPolys];

        // The render being written.
        private readonly TextureCache textures = new();
        private VideoBatch batch = null!;
        private uint* geometry, corners, records; // all of it, the next corner, the next record
        private int recordCount, cornerCount, drawCount, extraVertex, volumeRecord;
        private float cullValue;
        private int lastPipeline = -1, lastDepthMode = -1, lastDepthWrite = -1, lastStencil = -1;

        private int StartRender()
        {
            long phase = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            // The context STARTRENDER refers to: the one built for PARAM_BASE.
            uint key = registers[0x020 >> 2] & 0x00F00000u;
            RenderContext c = contexts[0].IspBase == key ? contexts[0]
                : contexts[1].IspBase == key ? contexts[1]
                : contexts[0].Stamp >= contexts[1].Stamp ? contexts[0] : contexts[1];
            if (c.Overflow)
                return hw.Fail("TA context overflow: the frame has more geometry than the render context holds.");

            // Tiles covered by the region array (32x32 each).
            uint region = registers[0x02C >> 2];
            int regionWords = (registers[0x07C >> 2] & 0x00200000u) != 0 ? 6 : 5;
            int maxX = 0, maxY = 0;
            bool terminated = false;
            for (int n = 0; n < 4096 && !terminated; n++)
            {
                uint control = *(uint*)(Vram + (((region & VramMask) >> 20 & 4u) | ((region & 0x3FFFFCu) << 1)));
                maxX = Math.Max(maxX, (int)((control >> 2) & 0x3F));
                maxY = Math.Max(maxY, (int)((control >> 8) & 0x3F));
                terminated = (control & 0x80000000u) != 0;
                region += (uint)regionWords * 4;
            }
            if (!terminated)
                return hw.Fail($"PVR region array at {registers[0x02C >> 2]:X8} is not terminated.");
            renderWidth = Math.Min((maxX + 1) * 32, MaxRenderWidth);
            renderHeight = Math.Min((maxY + 1) * 32, MaxRenderHeight);
            float clearDepth = BitConverter.UInt32BitsToSingle(registers[0x088 >> 2] & 0xFFFFFFF0u);


            uint writeAddress = (registers[0x0F4 >> 2] & 0x40000u) != 0 ? registers[0x064 >> 2] : registers[0x060 >> 2];
            if (Renderer != null)
            {
                VideoBatch? target = Renderer.Acquire();
                if (target != null)
                {
                    int built = BuildRender(c, target, clearDepth, writeAddress);
                    if (built == 0) built = Renderer.Queue(target);
                    if (built < 0) return hw.Fail("Vulkan PVR raster queue failed: " + Renderer.ErrorContext);
                }
            }
            RenderCount++;
            renderedAddress = writeAddress & 0x7FFFFCu;
            // ISP/TSP throughput: about two pixels per 100 MHz clock over the tiles.
            renderDue = hw.sh4.runState->Cycle + 20_000UL + (ulong)(renderWidth * renderHeight) * 4UL;
            if (SystemMetrics.Enabled) SystemMetrics.Mark(ref SystemMetrics.Raster, -1, phase);
            return 0;
        }

        private int BuildRender(RenderContext c, VideoBatch target, float clearDepth, uint writeAddress)
        {
            // Sizes: the most records, vertices and corners this context can produce.
            bool cheapShadow = (registers[0x074 >> 2] & 0x100u) != 0;
            byte affectedFlag = cheapShadow ? PolyShadow : PolyTwoVolume;
            bool anyAffected = false, secondSets = false;
            int triangleCount = 0, volumeEnds = 0;
            for (int i = 0; i < c.PolyCount; i++)
            {
                ref Poly p = ref c.Polys[i];
                triangleCount += p.Sprite ? 2 : Math.Max(0, p.Count - 2);
                secondSets |= (p.Flags & PolyTwoVolume) != 0;
                anyAffected |= p.List != ListTranslucent && (p.Flags & affectedFlag) != 0;
            }
            for (int i = 0; i < c.ModifierCount; i++)
                if (c.Modifiers[i].Isp >> 29 is 1 or 2) volumeEnds++;
            int vertexCount = c.VertexCount + 4 + c.ModifierCount * 3 + volumeEnds * 8;
            RasterFrame frame = new() { AlternateStart = vertexCount * RasterFrame.VertexWords, ClearDepth = clearDepth };
            frame.PolyStart = frame.AlternateStart + (secondSets ? c.VertexCount * RasterFrame.AlternateWords : 0);
            frame.CornerStart = frame.PolyStart + (c.PolyCount * 2 + c.ModifierCount + 2) * RasterFrame.PolyWords;
            long most = frame.CornerStart +
                (triangleCount * 4L + c.ModifierCount + volumeEnds * 4L + 2) * 3 * RasterFrame.CornerWords +
                c.ModifierCount * (long)(RasterFrame.FaceFloats + RasterFrame.VolumeFloats);
            geometry = target.Reserve(most);
            if (geometry == null) return -2;

            batch = target;
            fixed (uint* r = registers)
                batch.ChangedBlocks = changes.Take(batch.ChangeHeaders, batch.ChangeData, Vram, r);
            batch.DecodeCount = 0;
            textures.BeginRender();
            cullValue = BitConverter.UInt32BitsToSingle(registers[0x078 >> 2]);
            records = geometry + frame.PolyStart;
            corners = geometry + frame.CornerStart;
            recordCount = cornerCount = drawCount = 0;
            extraVertex = c.VertexCount + 4;
            lastPipeline = lastDepthMode = lastDepthWrite = lastStencil = -1;
            new ReadOnlySpan<Vertex>(c.Vertices, c.VertexCount).CopyTo(new Span<Vertex>(geometry, c.VertexCount));
            if (secondSets)
                new ReadOnlySpan<VertexAlt>(c.Alternate, c.VertexCount).CopyTo(new Span<VertexAlt>(geometry + frame.AlternateStart, c.VertexCount));
            RasterBackground(clearDepth, c.VertexCount);

            // Opaque and punch-through: surfaces tag the stencil with whether modifier
            // volumes change them (cheap shadow: PCW shadow; else two parameter sets).
            for (int which = ListOpaque; which <= ListPunchThrough; which += ListPunchThrough - ListOpaque)
                for (int i = 0; i < c.PolyCount; i++)
                {
                    ref Poly p = ref c.Polys[i];
                    if (p.List != which) continue;
                    RasterPoly(c, ref p, EmitPoly(p, false, (uint)which, c), p.Tsp,
                        (p.Flags & affectedFlag) != 0 ? RasterFrame.StencilAffected : RasterFrame.StencilUnaffected);
                }

            // Opaque modifier volumes: parity of the volume faces in front of each
            // surface; each closed volume then marks its inside (or outside) pixels.
            if (anyAffected && volumeEnds != 0 && RasterVolumes(c))
            {
                // Inside a volume: the second parameter set, or the shadow intensity.
                for (int which = ListOpaque; which <= ListPunchThrough; which += ListPunchThrough - ListOpaque)
                    for (int i = 0; i < c.PolyCount; i++)
                    {
                        ref Poly p = ref c.Polys[i];
                        if (p.List != which || (p.Flags & affectedFlag) == 0) continue;
                        RasterPoly(c, ref p, EmitPoly(p, !cheapShadow, (uint)which | (cheapShadow ? RasterFrame.ListShadow : 0u), c),
                            cheapShadow ? p.Tsp : p.Tsp2, RasterFrame.StencilModified);
                    }
            }

            // Translucent modifier volumes act per pixel of each translucent surface:
            // the fragment shader counts the volume faces in front of the fragment.
            bool translucentVolumes = false;
            for (int i = 0; i < c.ModifierCount && !translucentVolumes; i++)
                translucentVolumes = c.Modifiers[i].List == ListTranslucentModifier;

            // Translucent: submission order (pre-sort) or back to front by each
            // triangle's nearest 1/w (auto-sort).
            autoSort = (registers[0x098 >> 2] & 1u) == 0;
            int count = 0;
            for (int i = 0; i < c.PolyCount; i++)
            {
                ref Poly p = ref c.Polys[i];
                if (p.List != ListTranslucent) continue;
                if (!translucentVolumes || (p.Flags & affectedFlag) == 0) polyRecord[i] = EmitPoly(p, false, ListTranslucent, c);
                else if (cheapShadow) polyRecord[i] = EmitPoly(p, false, ListTranslucent | RasterFrame.ListShadowInVolumes, c);
                else
                {
                    // Two parameter sets: the first outside every volume, the second inside.
                    polyRecord[i] = EmitPoly(p, false, ListTranslucent | RasterFrame.ListOutsideVolumes, c);
                    EmitPoly(p, true, ListTranslucent | RasterFrame.ListInsideVolumes, c);
                }
                int triangles = p.Sprite ? 2 : Math.Max(0, p.Count - 2);
                for (int k = 0; k < triangles && count < sorted.Length; k++)
                {
                    int a, b, cc;
                    if (p.Sprite) { a = p.First; b = p.First + 1 + k; cc = p.First + 2 + k; }
                    else if ((k & 1) == 0) { a = p.First + k; b = a + 1; cc = a + 2; }
                    else { b = p.First + k; a = b + 1; cc = b + 2; }
                    sorted[count] = new SortedTriangle { Poly = i, A = a, B = b, C = cc };
                    if (autoSort)
                    {
                        // Not drawn anyway unless every 1/w is positive; those order like their bits.
                        float nearest = Math.Max(c.Vertices[a].Z, Math.Max(c.Vertices[b].Z, c.Vertices[cc].Z));
                        sortKeys[count] = (nearest > 0 ? (ulong)BitConverter.SingleToUInt32Bits(nearest) << 32 : 0) | (uint)count;
                    }
                    count++;
                }
            }
            if (autoSort)
            {
                Array.Sort(sortKeys, 0, count);
                // An opaque pixel hides whatever is behind it, which the order of whole triangles
                // cannot tell where they cross: its depth goes first, nearest triangles first.
                opaqueDepth = true;
                for (int n = count - 1; n >= 0; n--)
                {
                    ref SortedTriangle t = ref sorted[(int)(uint)sortKeys[n]];
                    ref Poly p = ref c.Polys[t.Poly];
                    if (MayCover(c, t, p.Tsp, p.Isp))
                        RasterTriangle(c, t.A, t.B, t.C, ref p, polyRecord[t.Poly], p.Tsp, RasterFrame.StencilOff);
                    if (translucentVolumes && !cheapShadow && (p.Flags & affectedFlag) != 0 && ((p.Tsp2 >> 26) & 63) == 0x25)
                        RasterTriangle(c, t.A, t.B, t.C, ref p, polyRecord[t.Poly] + 1, p.Tsp2, RasterFrame.StencilOff);
                }
                opaqueDepth = false;
            }
            for (int n = 0; n < count; n++)
            {
                ref SortedTriangle t = ref sorted[autoSort ? (int)(uint)sortKeys[n] : n];
                ref Poly p = ref c.Polys[t.Poly];
                RasterTriangle(c, t.A, t.B, t.C, ref p, polyRecord[t.Poly], p.Tsp, RasterFrame.StencilOff);
                if (translucentVolumes && !cheapShadow && (p.Flags & affectedFlag) != 0)
                    RasterTriangle(c, t.A, t.B, t.C, ref p, polyRecord[t.Poly] + 1, p.Tsp2, RasterFrame.StencilOff);
            }

            frame.FaceStart = frame.VolumeStart = frame.CornerStart + cornerCount * RasterFrame.CornerWords;
            if (translucentVolumes) TranslucentVolumes(c, ref frame);

            uint clipX = registers[0x068 >> 2], clipY = registers[0x06C >> 2];
            frame.VertexCount = cornerCount;
            frame.DrawCount = drawCount;
            frame.Width = renderWidth;
            frame.Height = renderHeight;
            frame.ClipX0 = (int)(clipX & 0x7FF); frame.ClipX1 = (int)((clipX >> 16) & 0x7FF);
            frame.ClipY0 = (int)(clipY & 0x3FF); frame.ClipY1 = (int)((clipY >> 16) & 0x3FF);
            uint scaler = registers[0x0F4 >> 2];
            frame.Halve = (scaler & 0x10000u) != 0;
            // Vertical factor in 1/1024ths. 1025 is the usual "no scaling" setting.
            uint lines = scaler & 0xFFFFu;
            frame.LineScale = lines <= 1025 ? 1f : lines / 1024f;
            // Interlaced output: each render is one field, the second half a line pair lower.
            frame.Field = (scaler & 0x20000u) != 0 && frame.LineScale > 1f;
            frame.FirstLine = frame.Field && (scaler & 0x40000u) != 0 ? frame.LineScale / 2 : 0f;
            frame.WriteAddress = writeAddress;
            frame.WriteControl = registers[0x048 >> 2];
            frame.WriteStride = (registers[0x04C >> 2] & 0x1FFu) * 8;
            batch.Frame = frame;
            // Textures read from the framebuffer see this frame from the next render on.
            uint first = writeAddress & 0x7FFFFFu;
            changes.Rendered(first, first + (uint)frame.WrittenLines * frame.WriteStride + (uint)frame.Width * 4);
            return 0;
        }

        // Faces of the opaque volumes, and after each closed volume two passes over the area its
        // faces cover. Returns whether any volume closed.
        private bool RasterVolumes(RenderContext c)
        {
            bool volumes = false, faces = false;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            int record = volumeRecord = EmitPoly(default, false, 0);
            uint clip = 0;
            for (int i = 0; i < c.ModifierCount; i++)
            {
                ref ModifierTriangle t = ref c.Modifiers[i];
                if (t.List != ListOpaqueModifier) continue;
                if (t.Z0 > 0 && t.Z1 > 0 && t.Z2 > 0)
                {
                    if (t.Clip != clip)
                    {
                        clip = t.Clip;
                        record = EmitPoly(new Poly { Clip = clip }, false, 0);
                    }
                    Vertex* v = (Vertex*)geometry + extraVertex;
                    v[0] = new Vertex { X = t.X0, Y = t.Y0, Z = t.Z0 };
                    v[1] = new Vertex { X = t.X1, Y = t.Y1, Z = t.Z1 };
                    v[2] = new Vertex { X = t.X2, Y = t.Y2, Z = t.Z2 };
                    DrawState(RasterFrame.PipelineNoColor, 4, 0, RasterFrame.StencilVolumeFace);
                    EmitTriangle(extraVertex, extraVertex + 1, extraVertex + 2, true, record);
                    extraVertex += 3;
                    faces = true;
                    x0 = MathF.Min(x0, MathF.Min(t.X0, MathF.Min(t.X1, t.X2)));
                    y0 = MathF.Min(y0, MathF.Min(t.Y0, MathF.Min(t.Y1, t.Y2)));
                    x1 = MathF.Max(x1, MathF.Max(t.X0, MathF.Max(t.X1, t.X2)));
                    y1 = MathF.Max(y1, MathF.Max(t.Y0, MathF.Max(t.Y1, t.Y2)));
                }
                uint end = t.Isp >> 29;
                if (end is not (1 or 2)) continue;
                volumes = true;
                // Outside its faces' bounds a volume has no parity: an inclusion marks nothing
                // there and an exclusion everything.
                if (end == 2) AreaPass(RasterFrame.StencilExclusion, 0, 0, renderWidth, renderHeight);
                if (faces)
                {
                    float left = MathF.Max(0, x0 - 1), top = MathF.Max(0, y0 - 1);
                    float right = MathF.Min(renderWidth, x1 + 1), bottom = MathF.Min(renderHeight, y1 + 1);
                    // A face with a coordinate that is no number has no bounds.
                    if (float.IsNaN(left + top + right + bottom)) { left = top = 0; right = renderWidth; bottom = renderHeight; }
                    if (right > left && bottom > top)
                    {
                        if (end == 1) AreaPass(RasterFrame.StencilInclusion, left, top, right, bottom);
                        AreaPass(RasterFrame.StencilClearParity, left, top, right, bottom);
                    }
                }
                faces = false;
                x0 = y0 = float.MaxValue;
                x1 = y1 = float.MinValue;
            }
            return volumes;
        }

        // Two triangles for a stencil-only pass.
        private void AreaPass(int stencil, float x0, float y0, float x1, float y1)
        {
            Vertex* v = (Vertex*)geometry + extraVertex;
            v[0] = new Vertex { X = x0, Y = y0, Z = 1 };
            v[1] = new Vertex { X = x1, Y = y0, Z = 1 };
            v[2] = new Vertex { X = x1, Y = y1, Z = 1 };
            v[3] = new Vertex { X = x0, Y = y1, Z = 1 };
            DrawState(RasterFrame.PipelineNoColor, 7, 0, stencil);
            EmitTriangle(extraVertex, extraVertex + 1, extraVertex + 2, true, volumeRecord);
            DrawState(RasterFrame.PipelineNoColor, 7, 0, stencil);
            EmitTriangle(extraVertex, extraVertex + 2, extraVertex + 3, true, volumeRecord);
            extraVertex += 4;
        }

        // Volume faces and per-volume headers for the shader, after the last corner.
        private void TranslucentVolumes(RenderContext c, ref RasterFrame frame)
        {
            float* f = (float*)geometry + frame.FaceStart;
            for (int i = 0; i < c.ModifierCount; i++)
            {
                ref ModifierTriangle t = ref c.Modifiers[i];
                if (t.List != ListTranslucentModifier) continue;
                f[0] = t.X0; f[1] = t.Y0; f[2] = t.Z0; f[3] = t.X1;
                f[4] = t.Y1; f[5] = t.Z1; f[6] = t.X2; f[7] = t.Y2;
                f[8] = t.Z2; ((uint*)f)[9] = t.Clip; f[10] = 0; f[11] = 0;
                f += RasterFrame.FaceFloats;
            }
            frame.VolumeStart = (int)((uint*)f - geometry);
            int face = 0, first = 0;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            for (int i = 0; i < c.ModifierCount; i++)
            {
                ref ModifierTriangle t = ref c.Modifiers[i];
                if (t.List != ListTranslucentModifier) continue;
                face++;
                x0 = MathF.Min(x0, MathF.Min(t.X0, MathF.Min(t.X1, t.X2)));
                y0 = MathF.Min(y0, MathF.Min(t.Y0, MathF.Min(t.Y1, t.Y2)));
                x1 = MathF.Max(x1, MathF.Max(t.X0, MathF.Max(t.X1, t.X2)));
                y1 = MathF.Max(y1, MathF.Max(t.Y0, MathF.Max(t.Y1, t.Y2)));
                uint end = t.Isp >> 29;
                if (end is not (1 or 2)) continue;
                f[0] = x0; f[1] = y0; f[2] = x1; f[3] = y1;
                ((uint*)f)[4] = (uint)first; ((uint*)f)[5] = (uint)(face - first); ((uint*)f)[6] = end; f[7] = 0;
                f += RasterFrame.VolumeFloats;
                frame.VolumeCount++;
                first = face;
                x0 = y0 = float.MaxValue;
                x1 = y1 = float.MinValue;
            }
        }

        // A native pixel maps to one texel on these 2D tiles and atlas glyphs. At
        // higher resolutions the extra samples along an edge can blend with the
        // opposite side of a wrapping texture or the next glyph in the atlas.
        private static void SetQuadBounds(Vertex* vertices, in Poly p, uint* record)
        {
            ref readonly Vertex a = ref vertices[p.First];
            ref readonly Vertex b = ref vertices[p.First + 1];
            // The opposite corner is third in a sprite and fourth in a strip.
            ref readonly Vertex diagonal = ref vertices[p.First + (p.Sprite ? 2 : 3)];
            ref readonly Vertex d = ref vertices[p.First + (p.Sprite ? 3 : 2)];
            if (a.Z != b.Z || a.Z != diagonal.Z || a.Z != d.Z) return;
            ref readonly Vertex horizontal = ref (a.Y == b.Y ? ref b : ref d);
            ref readonly Vertex vertical = ref (a.Y == b.Y ? ref d : ref b);
            if (horizontal.Y != a.Y || horizontal.V != a.V || horizontal.X != diagonal.X || horizontal.U != diagonal.U ||
                vertical.X != a.X || vertical.U != a.U || vertical.Y != diagonal.Y || vertical.V != diagonal.V) return;

            int width = 8 << (int)((p.Tsp >> 3) & 7), height = 8 << (int)(p.Tsp & 7);
            float u0 = MathF.Min(a.U, diagonal.U) * width, u1 = MathF.Max(a.U, diagonal.U) * width;
            float v0 = MathF.Min(a.V, diagonal.V) * height, v1 = MathF.Max(a.V, diagonal.V) * height;
            if (u0 < 0 || v0 < 0 || u1 > width || v1 > height || u0 >= u1 || v0 >= v1 ||
                u0 != MathF.Round(u0) || v0 != MathF.Round(v0) || u1 != MathF.Round(u1) || v1 != MathF.Round(v1)) return;
            // Allow for vertex rounding in the game's screen transform.
            if (MathF.Abs(MathF.Abs(diagonal.X - a.X) - (u1 - u0)) > 0.001f ||
                MathF.Abs(MathF.Abs(diagonal.Y - a.Y) - (v1 - v0)) > 0.001f) return;
            record[6] = (uint)u0 | (uint)v0 << 16;
            record[7] = (uint)u1 | (uint)v1 << 16;
        }

        // A polygon's record. The texture is the cache's, decoded for this render if need be.
        private int EmitPoly(in Poly p, bool secondSet, uint listWord, RenderContext? context = null, float depth = 0)
        {
            uint tsp = secondSet ? p.Tsp2 : p.Tsp, tcw = secondSet ? p.Tcw2 : p.Tcw;
            records[0] = p.Isp;
            records[1] = tsp;
            records[2] = tcw;
            records[3] = listWord | (secondSet ? RasterFrame.ListSecondSet : 0u);
            records[4] = p.Clip;
            records[5] = (p.Isp & 0x02000000u) == 0 ? 0u
                : textures.Lookup(tsp, tcw, registers[0x0E4 >> 2], registers[0x108 >> 2], changes, batch.Decodes, ref batch.DecodeCount);
            ((float*)records)[6] = depth;
            records[7] = 0;
            if (context != null && p.Count == 4 && !secondSet && (p.Isp & 0x02000000u) != 0 && (tsp & 0x6000u) != 0)
                SetQuadBounds(context.Vertices, p, records);
            records += RasterFrame.PolyWords;
            return recordCount++;
        }

        private void EmitTriangle(int a, int b, int c, bool ownColors, int record)
        {
            uint* o = corners;
            o[0] = (uint)a; o[1] = (uint)(ownColors ? a : c); o[2] = (uint)record;
            o[3] = (uint)b; o[4] = (uint)(ownColors ? b : c); o[5] = (uint)record;
            o[6] = (uint)c; o[7] = (uint)c; o[8] = (uint)record;
            corners = o + 9;
            cornerCount += 3;
        }

        // Consecutive triangles with the same state share one draw.
        private void DrawState(int pipeline, int depthMode, int depthWrite, int stencil)
        {
            int[] draws = batch.Draws;
            if (pipeline == lastPipeline && depthMode == lastDepthMode && depthWrite == lastDepthWrite && stencil == lastStencil && drawCount > 0)
            {
                draws[(drawCount - 1) * RasterFrame.DrawInts + 1] += 3;
                return;
            }
            if ((drawCount + 1) * RasterFrame.DrawInts > draws.Length)
            {
                Array.Resize(ref batch.Draws, draws.Length * 2);
                draws = batch.Draws;
            }
            int o = drawCount++ * RasterFrame.DrawInts;
            draws[o] = cornerCount;
            draws[o + 1] = 3;
            draws[o + 2] = pipeline;
            draws[o + 3] = depthMode;
            draws[o + 4] = depthWrite;
            draws[o + 5] = stencil;
            lastPipeline = pipeline; lastDepthMode = depthMode; lastDepthWrite = depthWrite; lastStencil = stencil;
        }

        private void RasterPoly(RenderContext c, ref Poly p, int record, uint tsp, int stencil)
        {
            if (p.Sprite)
            {
                RasterTriangle(c, p.First, p.First + 1, p.First + 2, ref p, record, tsp, stencil);
                RasterTriangle(c, p.First, p.First + 2, p.First + 3, ref p, record, tsp, stencil);
                return;
            }
            // Strips alternate winding; each triangle keeps a consistent orientation.
            for (int k = 0; k < p.Count - 2; k++)
            {
                int a = p.First + k;
                if ((k & 1) == 0) RasterTriangle(c, a, a + 1, a + 2, ref p, record, tsp, stencil);
                else RasterTriangle(c, a + 1, a, a + 2, ref p, record, tsp, stencil);
            }
        }

        // Source alpha blending, where alpha 1 replaces what is behind, and not faded as a whole.
        private static bool MayCover(RenderContext c, in SortedTriangle t, uint tsp, uint isp)
        {
            if (((tsp >> 26) & 63) != 0x25) return false;
            bool vertexAlpha = (tsp & 0x00100000u) != 0 && ((isp & 0x02000000u) == 0 || ((tsp >> 6) & 2) != 0);
            return !vertexAlpha || c.Vertices[t.A].BA >= 1 || c.Vertices[t.B].BA >= 1 || c.Vertices[t.C].BA >= 1;
        }

        // Culling and validity as the ISP applies them. A modified redraw uses the
        // second parameter set (two volumes) or the shadow intensity (cheap shadow)
        // on exactly the surfaces already in the depth buffer.
        private void RasterTriangle(RenderContext c, int a, int b, int third, ref Poly p, int record, uint tsp, int stencil)
        {
            ref Vertex v0 = ref c.Vertices[a];
            ref Vertex v1 = ref c.Vertices[b];
            ref Vertex v2 = ref c.Vertices[third];
            float area = (v1.X - v0.X) * (v2.Y - v0.Y) - (v2.X - v0.X) * (v1.Y - v0.Y);
            if (area == 0 || float.IsNaN(area)) return;
            uint cull = (p.Isp >> 27) & 3;
            if (cull != 0 && MathF.Abs(area) < cullValue * 2) return;
            if (cull == 2 && area < 0) return;
            if (cull == 3 && area > 0) return;
            // The GPU interpolates with w = 1/z; non-positive 1/w has no projection.
            if (!(v0.Z > 0) || !(v1.Z > 0) || !(v2.Z > 0)) return;
            bool modified = stencil == RasterFrame.StencilModified;
            int pipeline = p.List == ListTranslucent ? 1 + (int)((tsp >> 29) & 7) * 8 + (int)((tsp >> 26) & 7) : 0;
            if (autoSort && p.List == ListTranslucent)
                // Auto-sort shows every layer not behind the opaque surface, whatever the
                // polygon's own compare mode and depth write say.
                DrawState(opaqueDepth ? RasterFrame.PipelineOpaqueDepth : pipeline, 6, opaqueDepth ? 1 : 0, stencil);
            else
                // The redraw matches the stored surface exactly (depth equal, no write).
                DrawState(pipeline, modified ? 2 : (int)((p.Isp >> 29) & 7), !modified && (p.Isp & 0x04000000u) == 0 ? 1 : 0, stencil);
            EmitTriangle(a, b, third, (p.Isp & 0x00800000u) != 0, record);
        }

        // Background plane at ISP_BACKGND_T: three vertices define 1/w and attribute/w
        // planes in screen space, evaluated at the corners of the render area.
        private void RasterBackground(float clearDepth, int firstVertex)
        {
            uint tag = registers[0x08C >> 2];
            uint address = (registers[0x020 >> 2] & 0x00F00000u) + ((tag >> 3) & 0x1FFFFFu) * 4;
            int skip = (int)((tag >> 24) & 7);
            // ISP parameter words are read through the 32-bit path.
            uint isp = *(uint*)(Vram + (((address & VramMask) >> 20 & 4u) | ((address & 0x3FFFFCu) << 1)));
            uint tspAddress = address + 4, tcwAddress = address + 8;
            uint tsp = *(uint*)(Vram + (((tspAddress & VramMask) >> 20 & 4u) | ((tspAddress & 0x3FFFFCu) << 1)));
            uint tcw = *(uint*)(Vram + (((tcwAddress & VramMask) >> 20 & 4u) | ((tcwAddress & 0x3FFFFCu) << 1)));
            bool textured = (isp & 0x02000000u) != 0, offset = (isp & 0x01000000u) != 0, uv16 = (isp & 0x00400000u) != 0;
            int stride = 3 + skip;
            Span<Vertex> v = stackalloc Vertex[3];
            // Words of a vertex in order: X Y Z [U V | UV] base [offset].
            Span<uint> words = stackalloc uint[7];
            for (int k = 0; k < 3; k++)
            {
                v[k] = default;
                uint at = address + 12 + (uint)(k * stride * 4);
                for (int w = 0; w < 7; w++)
                {
                    uint word = at + (uint)w * 4;
                    words[w] = *(uint*)(Vram + (((word & VramMask) >> 20 & 4u) | ((word & 0x3FFFFCu) << 1)));
                }
                v[k].X = BitConverter.UInt32BitsToSingle(words[0]);
                v[k].Y = BitConverter.UInt32BitsToSingle(words[1]);
                v[k].Z = BitConverter.UInt32BitsToSingle(words[2]);
                int next = 3;
                if (textured)
                {
                    if (uv16)
                    {
                        v[k].U = BitConverter.UInt32BitsToSingle(words[3] & 0xFFFF0000u);
                        v[k].V = BitConverter.UInt32BitsToSingle(words[3] << 16);
                        next = 4;
                    }
                    else
                    {
                        v[k].U = BitConverter.UInt32BitsToSingle(words[3]);
                        v[k].V = BitConverter.UInt32BitsToSingle(words[4]);
                        next = 5;
                    }
                }
                uint baseColor = words[next];
                v[k].BA = (baseColor >> 24) / 255f; v[k].BR = ((baseColor >> 16) & 0xFF) / 255f;
                v[k].BG = ((baseColor >> 8) & 0xFF) / 255f; v[k].BB = (baseColor & 0xFF) / 255f;
                if (textured && offset)
                {
                    uint offsetColor = words[next + 1];
                    v[k].OA = (offsetColor >> 24) / 255f; v[k].OR = ((offsetColor >> 16) & 0xFF) / 255f;
                    v[k].OG = ((offsetColor >> 8) & 0xFF) / 255f; v[k].OB = (offsetColor & 0xFF) / 255f;
                }
            }
            Poly p = new() { Isp = isp, Tsp = tsp, Tcw = tcw, List = ListOpaque };
            float x0 = v[0].X, y0 = v[0].Y;
            float d = (v[1].X - x0) * (v[2].Y - y0) - (v[2].X - x0) * (v[1].Y - y0);
            if (d == 0 || float.IsNaN(d)) return;
            bool gouraud = (isp & 0x00800000u) != 0;
            Span<Vertex> corner = stackalloc Vertex[4];
            for (int k = 0; k < 4; k++)
            {
                float px = k is 1 or 2 ? renderWidth : 0, py = k >= 2 ? renderHeight : 0;
                float w1 = ((px - x0) * (v[2].Y - y0) - (v[2].X - x0) * (py - y0)) / d;
                float w2 = ((v[1].X - x0) * (py - y0) - (px - x0) * (v[1].Y - y0)) / d;
                float w0 = 1 - w1 - w2;
                float z = w0 * v[0].Z + w1 * v[1].Z + w2 * v[2].Z;
                bool perspective = z > 0 && v[0].Z > 0 && v[1].Z > 0 && v[2].Z > 0;
                // Attribute/w is linear in screen space; divide by the corner's 1/w.
                float q0 = perspective ? w0 * v[0].Z / z : w0, q1 = perspective ? w1 * v[1].Z / z : w1, q2 = perspective ? w2 * v[2].Z / z : w2;
                ref Vertex o = ref corner[k];
                o.X = px; o.Y = py;
                o.Z = perspective ? z : 1f;
                o.U = q0 * v[0].U + q1 * v[1].U + q2 * v[2].U;
                o.V = q0 * v[0].V + q1 * v[1].V + q2 * v[2].V;
                if (gouraud)
                {
                    o.BA = q0 * v[0].BA + q1 * v[1].BA + q2 * v[2].BA; o.BR = q0 * v[0].BR + q1 * v[1].BR + q2 * v[2].BR;
                    o.BG = q0 * v[0].BG + q1 * v[1].BG + q2 * v[2].BG; o.BB = q0 * v[0].BB + q1 * v[1].BB + q2 * v[2].BB;
                    o.OA = q0 * v[0].OA + q1 * v[1].OA + q2 * v[2].OA; o.OR = q0 * v[0].OR + q1 * v[1].OR + q2 * v[2].OR;
                    o.OG = q0 * v[0].OG + q1 * v[1].OG + q2 * v[2].OG; o.OB = q0 * v[0].OB + q1 * v[1].OB + q2 * v[2].OB;
                }
                else
                {
                    o.BA = v[2].BA; o.BR = v[2].BR; o.BG = v[2].BG; o.BB = v[2].BB;
                    o.OA = v[2].OA; o.OR = v[2].OR; o.OG = v[2].OG; o.OB = v[2].OB;
                }
            }
            for (int k = 0; k < 4; k++) ((Vertex*)geometry)[firstVertex + k] = corner[k];
            int record = EmitPoly(p, false, ListOpaque | RasterFrame.ListDepth, depth: clearDepth);
            DrawState(0, 7, 1, RasterFrame.StencilUnaffected);
            EmitTriangle(firstVertex, firstVertex + 1, firstVertex + 2, true, record);
            DrawState(0, 7, 1, RasterFrame.StencilUnaffected);
            EmitTriangle(firstVertex, firstVertex + 2, firstVertex + 3, true, record);
        }
    }
}
