namespace PX86.SEGAGenesisEmulator.HWController
{
    internal static partial class GPUShader
    {
        private const string VDPCompute = """
#version 450
layout(local_size_x = 16, local_size_y = 1) in;
layout(std430, binding = 0) readonly buffer State { uint words[]; } state;
layout(rgba8, binding = 1) uniform writeonly image2D outputImage;
layout(push_constant) uniform Scanline { uint line; uint startX; uint endX; } scanline;

int readByte(int address)
{
    return int((state.words[address >> 2] >> ((address & 3) * 8)) & 255u);
}

int vramWord(int address)
{
    return (readByte(address & 65535) << 8) | readByte((address + 1) & 65535);
}

int reg(int number)
{
    return readByte(0x100D0 + number);
}

int vsram(int index)
{
    int address = 0x10080 + index * 2;
    return (readByte(address) << 8) | readByte(address + 1);
}

int tilePixel(int attr, int x, int y, bool interlace)
{
    int tileHeight = interlace ? 16 : 8;
    int tileMask = interlace ? 1023 : 2047;
    if ((attr & 0x0800) != 0) x = 7 - x;
    if ((attr & 0x1000) != 0) y = tileHeight - 1 - y;
    int address = ((attr & tileMask) * tileHeight * 4 + y * 4 + x / 2) & 65535;
    int bits = readByte(address);
    int color = (bits >> ((1 - (x & 1)) * 4)) & 15;
    return (color == 0 ? 0 : color | ((attr >> 9) & 48)) | ((attr >> 9) & 64);
}

int planePixel(int plane, int x, int y, bool window, bool h40, bool interlace)
{
    int tileHeight = interlace ? 16 : 8;
    int size = reg(16);
    int cols = ((size & 3) + 1) * 32;
    int rows = (((size >> 4) & 3) + 1) * 32;
    if ((size & 3) == 2) cols = 32;
    if (((size >> 4) & 3) == 2) rows = 32;
    int base = plane == 0 ? ((reg(2) & 0x38) << 10) : ((reg(4) & 7) << 13);
    if (window)
    {
        base = (reg(3) & (h40 ? 0x3C : 0x3E)) << 10;
        cols = h40 ? 64 : 32;
        rows = 32;
    }
    else
    {
        int scroll = 0x10234 + plane * 2;
        int horizontal = ((readByte(scroll) << 8) | readByte(scroll + 1)) & 1023;
        int vertical = (readByte(scroll + 4) << 8) | readByte(scroll + 5);
        if ((reg(11) & 4) != 0)
        {
            // Column scroll follows the fine horizontal displacement of each plane.
            int column = (x - (horizontal & 15)) >> 4;
            // The partial column preceding column zero has no VSRAM entry.
            vertical = column < 0 ? (h40 ? (vsram(38) & vsram(39)) : 0)
                                  : vsram(column * 2 + plane);
        }
        x -= horizontal;
        y += vertical & (interlace ? 2047 : 1023);
    }
    x &= cols * 8 - 1;
    y &= rows * tileHeight - 1;
    int attr = vramWord(base + ((y / tileHeight) * cols + (x >> 3)) * 2);
    return tilePixel(attr, x & 7, y & (tileHeight - 1), interlace);
}

int spritePixel(int x, int y, bool h40, bool interlace)
{
    int tileHeight = interlace ? 16 : 8;
    int tileMask = interlace ? 1023 : 2047;
    int base = (reg(5) & (h40 ? 0x7E : 0x7F)) << 9;
    int link = 0;
    int count = 0;
    int pixels = 0;
    int limit = h40 ? 80 : 64;
    bool nonzeroX = false;
    for (int i = 0; i < limit; i++)
    {
        int address = base + link * 8;
        int cached = 0x100F4 + link * 4;
        int sy = (((readByte(cached) << 8) | readByte(cached + 1)) & (interlace ? 1023 : 511)) - (interlace ? 256 : 128);
        int size = (readByte(cached + 2) << 8) | readByte(cached + 3);
        int sw = ((size >> 10) & 3) + 1;
        int sh = ((size >> 8) & 3) + 1;
        int attr = vramWord(address + 4);
        int sx = (vramWord(address + 6) & 511) - 128;
        int dy = y - sy;
        int dx = x - sx;
        if (dy >= 0 && dy < sh * tileHeight)
        {
            count++;
            int available = min(sw * 8, (h40 ? 320 : 256) - pixels);
            if (count > (h40 ? 20 : 16) || available <= 0) break;
            if (sx == -128 && nonzeroX) break;
            nonzeroX = nonzeroX || sx != -128;
            pixels += sw * 8;
            if (dx >= 0 && dx < available)
            {
                if ((attr & 0x0800) != 0) dx = sw * 8 - 1 - dx;
                if ((attr & 0x1000) != 0) dy = sh * tileHeight - 1 - dy;
                int tile = ((attr & tileMask) + (dx >> 3) * sh + dy / tileHeight) & tileMask;
                int pixel = tilePixel((attr & 0xE000) | tile, dx & 7, dy & (tileHeight - 1), interlace);
                if ((pixel & 15) != 0) return pixel;
            }
        }
        link = size & 127;
        if (link == 0 || link >= limit) break;
    }
    return 0;
}

void main()
{
    int x = int(scanline.startX + gl_GlobalInvocationID.x);
    int line = int(scanline.line);
    if (x >= int(scanline.endX) || x >= 320 || line >= 240) return;
    bool interlace = (reg(12) & 6) == 6;
    int firstY = interlace ? line * 2 : line;
    int endY = firstY + (interlace ? 2 : 1);
    bool h40 = (reg(12) & 1) != 0;
    int visible = readByte(0x100F0) != 0 && (reg(1) & 8) != 0 ? 240 : 224;
    if (line >= visible || (reg(1) & 64) == 0)
    {
        int rgb = 0;
        if (line < visible)
        {
            int address = 0x10000 + (reg(7) & 63) * 2;
            rgb = (readByte(address) << 8) | readByte(address + 1);
        }
        vec3 pixel = vec3(float((rgb >> 1) & 7), float((rgb >> 5) & 7), float((rgb >> 9) & 7)) / 7.0;
        for (int y = firstY; y < endY; y++)
            imageStore(outputImage, ivec2(x, y), vec4(pixel, 1));
        return;
    }
    int screenX = x * (h40 ? 320 : 256) / int(scanline.endX);
    int wx = (reg(17) & 31) * 16;
    int wy = (reg(18) & 31) * 8;
    bool window = ((reg(17) & 128) != 0 ? screenX >= wx : screenX < wx) ||
                  ((reg(18) & 128) != 0 ? line >= wy : line < wy);
    // Reconstruct both pattern rows from this scanline's VDP state.
    // The emulated field flag still advances normally; presentation neither
    // repeats a texture row nor combines pixels from different frames.
    for (int y = firstY; y < endY; y++)
    {
        int a = planePixel(0, screenX, y, window, h40, interlace);
        int b = planePixel(1, screenX, y, false, h40, interlace);
        int s = spritePixel(screenX, y, h40, interlace);
        int color = reg(7) & 63;
        bool opaqueA = (a & 15) != 0;
        bool opaqueB = (b & 15) != 0;
        if (opaqueB) color = b;
        if (opaqueA && (!opaqueB || a >= 64 || b < 64)) color = a;
        bool shadowHighlight = (reg(12) & 8) != 0;
        int intensity = shadowHighlight && ((a | b) & 64) == 0 ? 0 : 1;
        if (s != 0 && (s >= 64 || color < 64))
        {
            int spriteColor = s & 63;
            if (shadowHighlight && spriteColor == 0x3E)
                intensity = min(2, intensity + 1);
            else if (shadowHighlight && spriteColor == 0x3F)
                intensity = 0;
            else
            {
                color = s;
                if (s >= 64 || (spriteColor & 15) == 14) intensity = 1;
            }
        }
        if ((reg(0) & 0x20) != 0 && screenX < 8)
        {
            color = reg(7) & 63;
            intensity = 1;
        }
        int address = 0x10000 + (color & 63) * 2;
        int rgb = (readByte(address) << 8) | readByte(address + 1);
        vec3 pixel = vec3(float((rgb >> 1) & 7), float((rgb >> 5) & 7), float((rgb >> 9) & 7)) / 7.0;
        if (intensity == 0) pixel *= 0.5;
        else if (intensity == 2) pixel = pixel * 0.5 + vec3(0.5);
        imageStore(outputImage, ivec2(x, y), vec4(pixel, 1));
    }
}
""";
    }
}
