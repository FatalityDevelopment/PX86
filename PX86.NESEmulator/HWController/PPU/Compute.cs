namespace PX86.NESEmulator.HWController
{
    internal static partial class GPUShader
    {
        // Pattern/nametable/palette/OAM data stay on the Vulkan device. The PPU
        // queues memory writes and scanline state; only this shader produces pixels.
        private const string PPUCompute = """
#version 450
layout(local_size_x = 16, local_size_y = 1) in;
layout(std430, binding = 0) readonly buffer State { uint words[]; } state;
layout(rgba8, binding = 1) uniform writeonly image2D outputImage;
layout(push_constant) uniform Scanline { uint line; uint startX; uint endX; } scanline;

int readByte(int address)
{
    return int((state.words[address >> 2] >> ((address & 3) * 8)) & 255u);
}

int tileIndex(int tileAddress, int x)
{
    int bit = 7 - x;
    return ((readByte(tileAddress) >> bit) & 1) | (((readByte(tileAddress + 8) >> bit) & 1) << 1);
}

vec3 nesColor(int index)
{
    const vec3 palette[64] = vec3[64](
        vec3(0.329,0.329,0.329),vec3(0.000,0.118,0.463),vec3(0.031,0.063,0.553),vec3(0.235,0.000,0.541),
        vec3(0.361,0.000,0.427),vec3(0.435,0.000,0.255),vec3(0.416,0.039,0.071),vec3(0.322,0.110,0.000),
        vec3(0.196,0.188,0.000),vec3(0.071,0.255,0.000),vec3(0.000,0.290,0.000),vec3(0.000,0.278,0.071),
        vec3(0.000,0.243,0.263),vec3(0.000,0.000,0.000),vec3(0.000,0.000,0.000),vec3(0.000,0.000,0.000),
        vec3(0.588,0.588,0.588),vec3(0.020,0.310,0.769),vec3(0.188,0.196,0.953),vec3(0.416,0.118,0.906),
        vec3(0.659,0.071,0.729),vec3(0.765,0.086,0.478),vec3(0.749,0.165,0.251),vec3(0.616,0.278,0.000),
        vec3(0.451,0.388,0.000),vec3(0.275,0.502,0.000),vec3(0.086,0.557,0.000),vec3(0.000,0.533,0.251),
        vec3(0.000,0.471,0.565),vec3(0.000,0.000,0.000),vec3(0.000,0.000,0.000),vec3(0.000,0.000,0.000),
        vec3(0.922,0.922,0.922),vec3(0.294,0.612,0.957),vec3(0.463,0.486,1.000),vec3(0.659,0.392,1.000),
        vec3(0.898,0.345,0.937),vec3(0.992,0.365,0.745),vec3(0.992,0.467,0.541),vec3(0.922,0.596,0.322),
        vec3(0.741,0.710,0.145),vec3(0.537,0.820,0.176),vec3(0.353,0.867,0.353),vec3(0.239,0.835,0.561),
        vec3(0.227,0.784,0.804),vec3(0.329,0.329,0.329),vec3(0.000,0.000,0.000),vec3(0.000,0.000,0.000),
        vec3(1.000,1.000,1.000),vec3(0.663,0.824,1.000),vec3(0.776,0.749,1.000),vec3(0.875,0.710,1.000),
        vec3(0.980,0.686,0.969),vec3(1.000,0.698,0.878),vec3(1.000,0.741,0.804),vec3(0.980,0.816,0.690),
        vec3(0.910,0.886,0.600),vec3(0.784,0.929,0.608),vec3(0.686,0.949,0.690),vec3(0.639,0.937,0.800),
        vec3(0.624,0.922,0.914),vec3(0.706,0.706,0.706),vec3(0.000,0.000,0.000),vec3(0.000,0.000,0.000));
    return palette[index & 63];
}

void main()
{
    int x = int(gl_GlobalInvocationID.x + scanline.startX);
    int y = int(scanline.line);
    if (x >= int(scanline.endX) || x >= 256 || y >= 240) return;
    int ctrl = readByte(0x3120);
    int mask = readByte(0x3121);
    int backgroundIndex = 0;
    int backgroundPalette = 0;
    if ((mask & 8) != 0 && (x >= 8 || (mask & 2) != 0))
    {
        int lineV = readByte(0x3122) | (readByte(0x3123) << 8);
        int px = (lineV & 31) * 8 + readByte(0x3124) + x - readByte(0x3125);
        int table = ((lineV >> 10) & 3) ^ ((px >> 8) & 1);
        int tx = (px >> 3) & 31;
        int ty = (lineV >> 5) & 31;
        int base = 0x2000 + table * 1024;
        int tile = readByte(base + ty * 32 + tx);
        int attributeByte = readByte(base + 0x3C0 + (ty >> 2) * 8 + (tx >> 2));
        int attributeShift = ((ty & 2) << 1) | (tx & 2);
        backgroundPalette = (attributeByte >> attributeShift) & 3;
        backgroundIndex = tileIndex(((ctrl & 0x10) != 0 ? 0x1000 : 0) + tile * 16 + ((lineV >> 12) & 7), px & 7);
    }
    int paletteAddress = backgroundIndex == 0 ? 0x3000 : 0x3000 + backgroundPalette * 4 + backgroundIndex;
    int chosenColor = readByte(paletteAddress) & 63;
    if ((mask & 0x10) != 0 && (x >= 8 || (mask & 4) != 0))
    {
        int objectHeight = (ctrl & 0x20) != 0 ? 16 : 8;
        int selected = 0;
        for (int n = 0; n < 64; n++)
        {
            int offset = 0x3020 + 4 * n;
            int sy = readByte(offset) + 1;
            if (y < sy || y >= sy + objectHeight) continue;
            if (selected++ >= 8) break;
            int sx = readByte(offset + 3);
            if (x < sx || x >= sx + 8) continue;
            int tile = readByte(offset + 1);
            int attr = readByte(offset + 2);
            int row = y - sy;
            int col = x - sx;
            if ((attr & 128) != 0) row = objectHeight - 1 - row;
            if ((attr & 64) != 0) col = 7 - col;
            int pattern;
            if (objectHeight == 16)
                pattern = (tile & 1) * 0x1000 + (tile & 0xFE) * 16 + (row >= 8 ? 16 : 0) + (row & 7);
            else
                pattern = ((ctrl & 8) != 0 ? 0x1000 : 0) + tile * 16 + row;
            int pixel = tileIndex(pattern, col);
            if (pixel == 0) continue;
            if ((attr & 0x20) == 0 || backgroundIndex == 0)
                chosenColor = readByte(0x3010 + (attr & 3) * 4 + pixel) & 63;
            break;
        }
    }
    if ((mask & 1) != 0) chosenColor &= 0x30;
    vec3 color = nesColor(chosenColor);
    imageStore(outputImage, ivec2(x, y), vec4(color, 1.0));
}
""";
    }
}
