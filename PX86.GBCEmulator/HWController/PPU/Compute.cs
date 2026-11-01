namespace PX86.GBCEmulator.HWController
{
    internal static partial class GPUShader
    {
        private const string PPUCompute = """
#version 450
layout(local_size_x = 16, local_size_y = 1) in;
layout(std430, binding = 0) readonly buffer State { uint words[]; } state;
layout(rgba8, binding = 1) uniform writeonly image2D outputImage;
layout(push_constant) uniform Scanline { uint line; } scanline;

int readByte(int address)
{
    return int((state.words[address >> 2] >> ((address & 3) * 8)) & 255u);
}

int tilePixel(int address, int x)
{
    int shift = 7 - x;
    return ((readByte(address) >> shift) & 1) | (((readByte(address + 1) >> shift) & 1) << 1);
}

vec4 paletteColor(int palette, int index, bool colorMode, bool object)
{
    if (!colorMode)
    {
        int mapping = readByte(0x4127 + (object ? 1 + palette : 0));
        int shade = (mapping >> (index * 2)) & 3;
        float intensity = float(3 - shade) / 3.0;
        return vec4(vec3(intensity), 1.0);
    }
    int address = 0x40A0 + (object ? 64 : 0) + palette * 8 + index * 2;
    int color = readByte(address) | (readByte(address + 1) << 8);
    return vec4(vec3(color & 31, (color >> 5) & 31, (color >> 10) & 31) / 31.0, 1.0);
}

void main()
{
    int begin = int((scanline.line >> 8) & 255u);
    int end = int((scanline.line >> 16) & 255u);
    if (end == 0) end = 160;
    int x = begin + int(gl_GlobalInvocationID.x);
    if (x >= end) return;
    int y = int(scanline.line & 255u);
    if (x >= 160 || y >= 144) return;
    if (readByte(0x4130) != 0)
    {
        imageStore(outputImage, ivec2(x, y), vec4(0.0, 0.0, 0.0, 1.0));
        return;
    }
    int control = readByte(0x4120);
    if ((control & 128) == 0)
    {
        imageStore(outputImage, ivec2(x, y), vec4(1.0));
        return;
    }

    bool colorMode = readByte(0x412C) != 0;
    int backgroundIndex = 0;
    int backgroundPalette = 0;
    bool backgroundPriority = false;
    if (colorMode || (control & 1) != 0)
    {
        int scrollX = readByte(0x4123);
        int scrollY = readByte(0x4122);
        int windowX = readByte(0x412B) - 7;
        bool window = (control & 32) != 0 && readByte(0x412E) != 0
            && x >= windowX && windowX < 160;
        int pixelX = window ? x - windowX : (x + scrollX) & 255;
        int pixelY = window ? readByte(0x412D) : (y + scrollY) & 255;
        int mapBase = window ? ((control & 64) != 0 ? 0x1C00 : 0x1800)
            : ((control & 8) != 0 ? 0x1C00 : 0x1800);
        int mapAddress = mapBase + ((pixelY >> 3) & 31) * 32 + ((pixelX >> 3) & 31);
        int tile = readByte(mapAddress);
        int attributes = colorMode ? readByte(mapAddress + 0x2000) : 0;
        int row = pixelY & 7;
        int column = pixelX & 7;
        if ((attributes & 64) != 0) row = 7 - row;
        if ((attributes & 32) != 0) column = 7 - column;
        int tileAddress = (control & 16) != 0 ? tile * 16 : 0x1000 + (tile < 128 ? tile : tile - 256) * 16;
        tileAddress += ((attributes & 8) != 0 ? 0x2000 : 0) + row * 2;
        backgroundIndex = tilePixel(tileAddress, column);
        backgroundPalette = attributes & 7;
        backgroundPriority = (attributes & 128) != 0;
    }
    vec4 outputColor = paletteColor(backgroundPalette, backgroundIndex, colorMode, false);

    if ((control & 2) != 0)
    {
        int objectHeight = (control & 4) != 0 ? 16 : 8;
        int selected = 0;
        int winnerX = 256;
        int winnerIndex = 0;
        int winnerAttributes = 0;
        bool winner = false;
        bool coordinatePriority = !colorMode || (readByte(0x412F) & 1) != 0;
        for (int object = 0; object < 40; object++)
        {
            int address = 0x4000 + object * 4;
            int objectY = readByte(address) - 16;
            if (y < objectY || y >= objectY + objectHeight) continue;
            if (selected++ == 10) break;
            int objectX = readByte(address + 1) - 8;
            if (x < objectX || x >= objectX + 8) continue;
            if (winner && (!coordinatePriority || objectX >= winnerX)) continue;
            int tile = readByte(address + 2);
            int attributes = readByte(address + 3);
            int row = y - objectY;
            int column = x - objectX;
            if ((attributes & 64) != 0) row = objectHeight - 1 - row;
            if ((attributes & 32) != 0) column = 7 - column;
            if (objectHeight == 16) tile &= 254;
            int tileAddress = tile * 16 + row * 2;
            if (colorMode && (attributes & 8) != 0) tileAddress += 0x2000;
            int index = tilePixel(tileAddress, column);
            if (index == 0) continue;
            winner = true;
            winnerX = objectX;
            winnerIndex = index;
            winnerAttributes = attributes;
        }
        bool hidden = backgroundIndex != 0 && ((winnerAttributes & 128) != 0 || (colorMode && backgroundPriority));
        if (colorMode && (control & 1) == 0) hidden = false;
        if (winner && !hidden)
        {
            int palette = colorMode ? winnerAttributes & 7 : (winnerAttributes >> 4) & 1;
            outputColor = paletteColor(palette, winnerIndex, colorMode, true);
        }
    }
    imageStore(outputImage, ivec2(x, y), outputColor);
}
""";
    }
}
