using PX86.PS1Emulator.GPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class GPU
    {
        private struct Vertex
        {
            public int X, Y;
            public uint Color, UV;
        }

        private int Polygon(uint op)
        {
            bool textured = (op & 4) != 0;
            bool shaded = (op & 16) != 0;
            int count = (op & 8) != 0 ? 4 : 3;
            Span<Vertex> vertices = stackalloc Vertex[4];
            int offsetX = (int)(DrawOffset << 21) >> 21;
            int offsetY = (int)(DrawOffset << 10) >> 21;
            int index = 1;
            uint color = packet[0];
            uint clut = 0;
            uint page = Status & 0x1FF;

            for (int i = 0; i < count; i++)
            {
                if (shaded && i != 0)
                    color = packet[index++];
                uint xy = packet[index++];
                ref Vertex v = ref vertices[i];
                v.X = ((int)(xy << 21) >> 21) + offsetX;
                v.Y = ((int)(xy << 5) >> 21) + offsetY;
                v.Color = color;
                v.UV = 0;
                if (textured)
                {
                    uint uv = packet[index++];
                    v.UV = uv & 0xFFFF;
                    if (i == 0)
                        clut = uv >> 16;
                    else if (i == 1)
                        page = (uv >> 16) & 0x1FF;
                }
            }

            if (textured)
            {
                Status = (Status & ~0x1FFu) | page;
                drawMode = (drawMode & ~0x1FFu) | page;
            }
            uint flags = 8u | (shaded ? 128u : 0u);
            if (textured && (Status & 0x8000) == 0)
                flags |= 1;
            if ((op & 1) != 0)
                flags |= 2;
            if ((op & 2) != 0)
                flags |= 4;

            // The PS1 GPU splits quads into two triangles in this order.
            int queued = drawFIFO.Count;
            int result = Triangle(vertices[0], vertices[1], vertices[2], flags, page, clut);
            if (result < 0 || count == 3)
                return result;
            return Triangle(vertices[1], vertices[2], vertices[3], flags | (drawFIFO.Count != queued ? 256u : 0u), page, clut);
        }

        private int Triangle(Vertex a, Vertex b, Vertex c, uint flags, uint page, uint clut)
        {
            int left = Math.Min(a.X, Math.Min(b.X, c.X));
            int top = Math.Min(a.Y, Math.Min(b.Y, c.Y));
            int right = Math.Max(a.X, Math.Max(b.X, c.X));
            int bottom = Math.Max(a.Y, Math.Max(b.Y, c.Y));
            if (right - left >= 1024 || bottom - top >= 512)
                return 0;

            left = Math.Max(left, (int)(DrawAreaStart & 1023));
            top = Math.Max(top, (int)(DrawAreaStart >> 10));
            right = Math.Min(right, (int)(DrawAreaEnd & 1023));
            bottom = Math.Min(bottom, (int)(DrawAreaEnd >> 10));
            if (right < left || bottom < top)
                return 0;

            var draw = new PS1Vulkan.Draw
            {
                Kind = 0,
                Flags = flags,
                Mode = Status,
                Window = TextureWindow,
                Page = page,
                Clut = clut,
                Left = left,
                Top = top,
                Width = right - left + 1,
                Height = bottom - top + 1,
                X0 = a.X,
                Y0 = a.Y,
                X1 = b.X,
                Y1 = b.Y,
                X2 = c.X,
                Y2 = c.Y,
                C0 = a.Color,
                C1 = b.Color,
                C2 = c.Color,
                UV0 = a.UV,
                UV1 = b.UV,
                UV2 = c.UV
            };
            drawFIFO.Enqueue((draw, null));
            return 0;
        }

        private int Rectangle(uint op)
        {
            bool textured = (op & 4) != 0;
            uint xy = packet[1];
            int x = ((int)(xy << 21) >> 21) + ((int)(DrawOffset << 21) >> 21);
            int y = ((int)(xy << 5) >> 21) + ((int)(DrawOffset << 10) >> 21);
            uint uv = textured ? packet[2] : 0;
            int width, height;
            switch ((op >> 3) & 3)
            {
                case 0:
                    uint size = packet[textured ? 3 : 2];
                    width = (int)(size & 1023);
                    height = (int)((size >> 16) & 511);
                    break;
                case 1:
                    width = height = 1;
                    break;
                case 2:
                    width = height = 8;
                    break;
                default:
                    width = height = 16;
                    break;
            }
            if (width == 0 || height == 0)
                return 0;
            int left = Math.Max(x, (int)(DrawAreaStart & 1023));
            int top = Math.Max(y, (int)(DrawAreaStart >> 10));
            int right = Math.Min(x + width - 1, (int)(DrawAreaEnd & 1023));
            int bottom = Math.Min(y + height - 1, (int)(DrawAreaEnd >> 10));
            if (right < left || bottom < top)
                return 0;

            uint flags = 0;
            if (textured && (Status & 0x8000) == 0)
                flags |= 1;
            if ((op & 1) != 0)
                flags |= 2;
            if ((op & 2) != 0)
                flags |= 4;
            if ((drawMode & 0x1000) != 0)
                flags |= 32;
            if ((drawMode & 0x2000) != 0)
                flags |= 64;
            uint page = Status & 0x1FF;
            uint clut = uv >> 16;
            var draw = new PS1Vulkan.Draw
            {
                Kind = 1,
                Flags = flags,
                Mode = Status,
                Window = TextureWindow,
                Page = page,
                Clut = clut,
                Left = left,
                Top = top,
                Width = right - left + 1,
                Height = bottom - top + 1,
                X0 = x,
                Y0 = y,
                C0 = packet[0],
                UV0 = uv & 0xFFFF
            };
            drawFIFO.Enqueue((draw, null));
            return 0;
        }

        private int Line(uint op, uint start, uint end, uint first, uint second)
        {
            int offsetX = (int)(DrawOffset << 21) >> 21;
            int offsetY = (int)(DrawOffset << 10) >> 21;
            int x0 = ((int)(start << 21) >> 21) + offsetX;
            int y0 = ((int)(start << 5) >> 21) + offsetY;
            int x1 = ((int)(end << 21) >> 21) + offsetX;
            int y1 = ((int)(end << 5) >> 21) + offsetY;
            int dx = Math.Abs(x1 - x0);
            int dy = Math.Abs(y1 - y0);
            if (dx >= 1024 || dy >= 512)
                return 0;
            int steps = Math.Max(dx, dy);
            var draw = new PS1Vulkan.Draw
            {
                Kind = 2,
                Flags = 8u | ((op & 2) != 0 ? 4u : 0u) | ((op & 16) != 0 ? 128u : 0u),
                Mode = Status,
                Page = Status & 0x1FF,
                Left = (int)(DrawAreaStart & 1023),
                Top = (int)(DrawAreaStart >> 10),
                Width = steps + 1,
                Height = 1,
                X0 = x0,
                Y0 = y0,
                X1 = x1,
                Y1 = y1,
                X2 = steps,
                Y2 = (int)(DrawAreaEnd & 1023),
                Source = DrawAreaEnd >> 10,
                C0 = first,
                C1 = second
            };
            drawFIFO.Enqueue((draw, null));
            return 0;
        }
    }
}
