using System.Numerics;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Geometry
    {
        public const int MaxPolygons = 2048, MaxVertices = 6144;
        public const int PolygonWords = 84, TileWords = 64, TileCount = 16 * 12;
        public const int RenderWords = 4 + TileCount * TileWords + MaxPolygons * PolygonWords;
        private readonly uint[][] polygonRAM = [new uint[RenderWords], new uint[RenderWords]];
        private int buildBank, polygonCount, vertexCount, primitiveCount;
        private uint activeAttributes, swapControl, buildSwapControl;
        private short vertexX, vertexY, vertexZ;
        private bool boxVisible, stripPreviousStored;
        private readonly Vertex[] primitive = new Vertex[4];
        private readonly Vertex[] clipA = new Vertex[12], clipB = new Vertex[12];
        private readonly Vector4[] projected = new Vector4[12];
        private struct ClipPosition
        {
            public int X, Y, Z, W;
            public ClipPosition(int x, int y, int z, int w) { X = x; Y = y; Z = z; W = w; }
        }
        private struct Vertex
        {
            public ClipPosition Position;
            public Vector3 Color;
            public Vector2 UV;
            public static Vertex Intersect(Vertex a, Vertex b, long da, long db, int plane)
            {
                long denominator = da - db;
                ClipPosition p = new(
                    Interpolate(a.Position.X, b.Position.X, da, denominator),
                    Interpolate(a.Position.Y, b.Position.Y, da, denominator),
                    Interpolate(a.Position.Z, b.Position.Z, da, denominator),
                    Interpolate(a.Position.W, b.Position.W, da, denominator));
                // A clipped vertex lies exactly on the selected homogeneous plane.
                switch (plane)
                {
                    case 0: p.X = -p.W; break; case 1: p.X = p.W; break;
                    case 2: p.Y = -p.W; break; case 3: p.Y = p.W; break;
                    case 4: p.Z = -p.W; break; case 5: p.Z = p.W; break;
                }
                float t = (float)((double)da / denominator);
                return new Vertex { Position = p, Color = Vector3.Lerp(a.Color, b.Color, t), UV = Vector2.Lerp(a.UV, b.UV, t) };
            }
            private static int Interpolate(int a, int b, long numerator, long denominator)
                => unchecked((int)(a + ((Int128)((long)b - a) * numerator) / denominator));
        }
        public ulong RenderGeneration { get; private set; }
        public uint RAMCount => (uint)polygonCount | ((uint)vertexCount << 16);
        private void ResetPolygons()
        {
            RenderGeneration++;
            buildBank = polygonCount = vertexCount = primitiveCount = 0;
            activeAttributes = swapControl = buildSwapControl = 0;
            vertexX = vertexY = vertexZ = rawS = rawT = currentS = currentT = 0;
            boxVisible = stripPreviousStored = false;
            Array.Clear(transformedLights); Array.Clear(halfLights);
            Array.Clear(polygonRAM[0]); Array.Clear(polygonRAM[1]);
        }
        private void SwapPolygons()
        {
            RenderGeneration++;
            polygonRAM[buildBank][0] = (uint)polygonCount;
            polygonRAM[buildBank][1] = buildSwapControl;
            SortRenderList(polygonRAM[buildBank]);
            buildSwapControl = swapControl;
            buildBank ^= 1;
            polygonCount = vertexCount = primitiveCount = 0;
            Array.Clear(polygonRAM[buildBank], 0, 4 + TileCount * TileWords);
        }
        // The DS orders opaque polygons by bottom Y, then top Y, keeping
        // submission order for equal bounds. Translucent polygons come last
        // and retain submission order when manual sorting is selected.
        // Reorder the completed records in place; no third polygon bank.
        private static void SortRenderList(uint[] ram)
        {
            int count = (int)ram[0];
            const int first = 4 + TileCount * TileWords;
            Span<uint> order = stackalloc uint[count];
            bool manual = (ram[1] & 1) != 0;
            for (int i = 0; i < count; i++)
            {
                int record = first + i * PolygonWords;
                uint attr = ram[record + 1], tex = ram[record + 2];
                uint alpha = (attr >> 16) & 31, format = (tex >> 26) & 7;
                bool translucent = format is 1 or 6 || (alpha > 0 && alpha < 31);
                int top = 192, bottom = 0;
                if (!translucent || !manual)
                    for (int v = 0; v < (int)ram[record]; v++)
                    {
                        int y = Math.Clamp((int)BitConverter.UInt32BitsToSingle(ram[record + 5 + v * 8]), 0, 192);
                        top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                    }
                uint key = translucent && manual ? 0x10000u : (uint)((bottom << 8) | top) | (translucent ? 0x10000u : 0u);
                order[i] = (key << 11) | (uint)i;
            }
            order.Sort();
            Span<uint> recordCopy = stackalloc uint[PolygonWords];
            for (int i = 0; i < count; i++)
            {
                int source = (int)(order[i] & 2047);
                if (source == i) continue;
                ram.AsSpan(first + i * PolygonWords, PolygonWords).CopyTo(recordCopy);
                int dst = i;
                while (source != i)
                {
                    ram.AsSpan(first + source * PolygonWords, PolygonWords).CopyTo(ram.AsSpan(first + dst * PolygonWords, PolygonWords));
                    order[dst] = (uint)dst;
                    dst = source;
                    source = (int)(order[dst] & 2047);
                }
                recordCopy.CopyTo(ram.AsSpan(first + dst * PolygonWords, PolygonWords));
                order[dst] = (uint)dst;
            }
            Array.Clear(ram, 4, TileCount * TileWords);
            for (int i = 0; i < count; i++)
            {
                int record = first + i * PolygonWords;
                float minX = 256, minY = 192, maxX = 0, maxY = 0;
                for (int v = 0; v < (int)ram[record]; v++)
                {
                    float x = BitConverter.UInt32BitsToSingle(ram[record + 4 + v * 8]);
                    float y = BitConverter.UInt32BitsToSingle(ram[record + 5 + v * 8]);
                    minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                }
                for (int y = Math.Clamp((int)minY / 16, 0, 11); y <= Math.Clamp((int)maxY / 16, 0, 11); y++)
                    for (int x = Math.Clamp((int)minX / 16, 0, 15); x <= Math.Clamp((int)maxX / 16, 0, 15); x++)
                        ram[4 + (y * 16 + x) * TileWords + (i >> 5)] |= 1u << (i & 31);
            }
        }
        public void CopyRenderList(uint* destination)
        {
            uint[] source = polygonRAM[buildBank ^ 1];
            int words = 4 + TileCount * TileWords + (int)source[0] * PolygonWords;
            // Header words 2-3 belong to the PPU (render-start texture banks).
            fixed (uint* data = source)
            {
                Buffer.MemoryCopy(data, destination, 8, 8);
                Buffer.MemoryCopy(data + 4, destination + 4, (RenderWords - 4) * 4L, (words - 4) * 4L);
            }
        }
        private ClipPosition TransformPosition(int x, int y, int z) => new(
            TransformComponent(x, y, z, 0), TransformComponent(x, y, z, 1), TransformComponent(x, y, z, 2), TransformComponent(x, y, z, 3));
        private int TransformComponent(int x, int y, int z, int n) => unchecked((int)(((long)x * clip[n] + (long)y * clip[n + 4] + (long)z * clip[n + 8] + (long)4096 * clip[n + 12]) >> 12));
        private void Begin(uint mode)
        {
            PrimitiveMode = mode & 3;
            PrimitiveOpen = true;
            activeAttributes = PolygonAttributes;
            primitiveCount = 0;
            stripPreviousStored = false;
        }
        private void SubmitVertex()
        {
            if (!PrimitiveOpen) return;
            Vertex v = new() { Position = TransformPosition(vertexX, vertexY, vertexZ), Color = ColorVector(VertexColor), UV = VertexTextureCoordinates() };
            switch (PrimitiveMode)
            {
                case 0:
                    primitive[primitiveCount++] = v;
                    if (primitiveCount == 3) { SubmitPolygon(3, false); primitiveCount = 0; }
                    break;
                case 1:
                    primitive[primitiveCount++] = v;
                    if (primitiveCount == 4) { SubmitPolygon(4, false); primitiveCount = 0; }
                    break;
                case 2:
                    if (primitiveCount < 2) { primitive[primitiveCount++] = v; break; }
                    primitive[2] = v;
                    SubmitPolygon(3, (primitiveCount & 1) != 0);
                    primitive[0] = primitive[1]; primitive[1] = v; primitiveCount++;
                    break;
                case 3:
                    primitive[primitiveCount++] = v;
                    if (primitiveCount == 4)
                    {
                        (primitive[2], primitive[3]) = (primitive[3], primitive[2]);
                        SubmitPolygon(4, false);
                        primitive[0] = primitive[3]; primitive[1] = primitive[2]; primitiveCount = 2;
                    }
                    break;
            }
        }
        private static long Plane(ClipPosition p, int plane) => plane switch
        {
            0 => (long)p.W + p.X, 1 => (long)p.W - p.X, 2 => (long)p.W + p.Y, 3 => (long)p.W - p.Y,
            4 => (long)p.W + p.Z, _ => (long)p.W - p.Z
        };
        private int ClipPolygon(int count)
        {
            Vertex[] input = clipA, output = clipB;
            for (int plane = 0; plane < 6 && count != 0; plane++)
            {
                int n = 0;
                Vertex a = input[count - 1]; long da = Plane(a.Position, plane);
                for (int i = 0; i < count; i++)
                {
                    Vertex b = input[i]; long db = Plane(b.Position, plane);
                    if ((da < 0 && db > 0) || (da > 0 && db < 0)) output[n++] = Vertex.Intersect(a, b, da, db, plane);
                    if (db >= 0) output[n++] = b;
                    a = b; da = db;
                }
                count = n; (input, output) = (output, input);
            }
            // Six planes always return to clipA unless an early rejection occurred.
            return count;
        }
        private void SubmitPolygon(int count, bool reverse)
        {
            bool reuse = PrimitiveMode >= 2 && stripPreviousStored;
            stripPreviousStored = false;
            if (polygonCount >= MaxPolygons || vertexCount >= MaxVertices) { SetOverflow(); return; }
            for (int i = 0; i < count; i++) clipA[i] = primitive[reverse && i < 2 ? 1 - i : i];
            if ((activeAttributes & 0x1000) == 0)
                for (int i = 0; i < count; i++) if (Plane(clipA[i].Position, 5) < 0) return;
            bool clipped = false;
            for (int i = 0; i < count && !clipped; i++)
                for (int plane = 0; plane < 6; plane++)
                    if (Plane(clipA[i].Position, plane) < 0) { clipped = true; break; }
            count = ClipPolygon(count);
            if (count < 3 || count > 10) return;
            int addedVertices = count - (reuse && !clipped ? 2 : 0);
            if (vertexCount + addedVertices > MaxVertices) { SetOverflow(); return; }
            int left = (int)(Viewport & 255), bottom = (int)((Viewport >> 8) & 255);
            int width = (int)((Viewport >> 16) & 255) - left + 1, height = (int)(Viewport >> 24) - bottom + 1;
            if (width <= 0 || height <= 0) return;
            float minX = 256, minY = 192, maxX = 0, maxY = 0, area = 0;
            for (int i = 0; i < count; i++)
            {
                ClipPosition v = clipA[i].Position;
                if (v.W <= 0) return;
                double invW = 1.0 / v.W;
                long depth = Math.Clamp(((long)v.Z * 0x4000 / v.W + 0x3FFF) * 0x200, 0, 0xFFFFFF);
                Vector4 screen = new((float)(left + (v.X * invW + 1) * width * 0.5),
                    (float)(192 - bottom - (v.Y * invW + 1) * height * 0.5), (float)(depth / 16777215.0), (float)(invW * 4096));
                projected[i] = screen;
                minX = Math.Min(minX, screen.X); maxX = Math.Max(maxX, screen.X);
                minY = Math.Min(minY, screen.Y); maxY = Math.Max(maxY, screen.Y);
            }
            for (int i = 0; i < count; i++) { Vector4 a = projected[i], b = projected[(i + 1) % count]; area += a.X * b.Y - b.X * a.Y; }
            if (area == 0 || (activeAttributes & (area < 0 ? 0x80u : 0x40u)) == 0) return;
            if (maxX <= 0 || maxY <= 0 || minX >= 256 || minY >= 192) return;
            uint[] ram = polygonRAM[buildBank];
            int index = 4 + TileCount * TileWords + polygonCount * PolygonWords;
            ram[index] = (uint)count; ram[index + 1] = activeAttributes; ram[index + 2] = TextureParameters; ram[index + 3] = PaletteBase;
            for (int i = 0; i < count; i++)
            {
                Vertex v = clipA[i]; Vector4 screen = projected[i]; int j = index + 4 + i * 8;
                ram[j] = BitConverter.SingleToUInt32Bits(screen.X); ram[j + 1] = BitConverter.SingleToUInt32Bits(screen.Y);
                ram[j + 2] = BitConverter.SingleToUInt32Bits(screen.Z); ram[j + 3] = BitConverter.SingleToUInt32Bits(screen.W);
                ram[j + 4] = BitConverter.SingleToUInt32Bits(v.UV.X); ram[j + 5] = BitConverter.SingleToUInt32Bits(v.UV.Y);
                ram[j + 6] = (uint)Math.Clamp((int)v.Color.X, 0, 31) | ((uint)Math.Clamp((int)v.Color.Y, 0, 31) << 5) | ((uint)Math.Clamp((int)v.Color.Z, 0, 31) << 10);
            }
            polygonCount++; vertexCount += addedVertices;
            stripPreviousStored = PrimitiveMode >= 2 && !clipped;
        }
        private static void SetOverflow()
        {
            *(ushort*)(RAM.ARM9_HW_REGS + 0x60) |= 0x2000;
        }
        private void BoxTest()
        {
            int x = (short)parameters[0], y = (short)(parameters[0] >> 16), z = (short)parameters[1];
            int w = (short)(parameters[1] >> 16), h = (short)parameters[2], d = (short)(parameters[2] >> 16);
            Span<ClipPosition> corners = stackalloc ClipPosition[8];
            for (int i = 0; i < 8; i++) corners[i] = TransformPosition(unchecked((short)(x + ((i & 1) != 0 ? w : 0))), unchecked((short)(y + ((i & 2) != 0 ? h : 0))), unchecked((short)(z + ((i & 4) != 0 ? d : 0))));
            boxVisible = false;
            // Test each of the six box faces against the homogeneous view volume.
            for (int axis = 0; axis < 3; axis++)
            {
                int u = 1 << ((axis + 1) % 3), v = 1 << ((axis + 2) % 3);
                for (int side = 0; side < 2; side++)
                {
                    int a = side << axis;
                    clipA[0].Position = corners[a]; clipA[1].Position = corners[a | u];
                    clipA[2].Position = corners[a | u | v]; clipA[3].Position = corners[a | v];
                    if (ClipPolygon(4) != 0) { boxVisible = true; return; }
                }
            }
        }
    }
}
