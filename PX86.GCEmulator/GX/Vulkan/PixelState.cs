using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.GX
{
    // The registers a pixel needs, decoded once when a draw's state is captured.
    // Every pixel of the draw then reads its TEV stages, constants, alpha test
    // and fog as they are used, in a few wide loads, instead of following order,
    // swap, constant and size registers one after another.
    public sealed unsafe partial class GCVulkan
    {
        // Words of a state slot no shader reads as XF memory: 8 header vectors,
        // then four vectors per TEV stage. DrawFragmentSource mirrors this.
        private const int PixelStateWord = 0x700;
        private const uint StageTextured = 1u << 6, StageAddressed = 1u << 7, StageIndirect = 1u << 27;
        private const uint PixelFogRange = 1u << 15, PixelFogOrthographic = 1u << 16, PixelAlphaTest = 1u << 17,
            PixelConstantAlpha = 1u << 18;

        // TEV input numbers in the order the shader tests them, most used first:
        // zero, texture, raster, previous, constant, then the other registers.
        private static ReadOnlySpan<uint> ColorInputs => [3, 9, 5, 10, 6, 14, 7, 15, 1, 8, 2, 11, 12, 13, 4, 0];
        private static ReadOnlySpan<uint> AlphaInputs => [3, 5, 6, 7, 1, 2, 4, 0];

        private void WritePixelState(uint* slot)
        {
            uint* state = slot + PixelStateWord;
            // The vertex shader's half viewport.
            ((float*)slot)[0x118C] = EfbWidth / (2 * RenderScale);
            ((float*)slot)[0x118D] = EfbHeight / (2 * RenderScale);
            fixed (uint* bp = RAM.GX_BP_REGS)
            fixed (uint* tev = RAM.GX_TEV_REGS)
            {
                uint stages = ((bp[0] >> 10) & 15) + 1;
                uint indirectStages = System.Math.Min((bp[0] >> 16) & 7, 4u);
                uint generators = RAM.GX_XF_REGS[0x103F] & 15;
                uint fog = bp[0xF1], fogRange = bp[0xE8], alphaTest = bp[0xF3], constantAlpha = bp[0x42];

                uint control = stages | (fog >> 21) << 12;
                if ((fogRange & 0x400) != 0) control |= PixelFogRange;
                if ((fog & 0x100000) != 0) control |= PixelFogOrthographic;
                if (!AlphaTestPasses(alphaTest)) control |= PixelAlphaTest;
                if ((constantAlpha & 256) != 0) control |= PixelConstantAlpha;
                state[0] = control;
                state[1] = alphaTest;
                state[2] = bp[0xF2];
                state[3] = constantAlpha & 255;
                state[4] = (bp[0xEE] & 0xFFFFF) << 12;
                state[5] = (fog & 0xFFFFF) << 12;
                state[6] = bp[0xEF];
                state[7] = System.Math.Min(bp[0xF0], 31u);
                // Raster pixels per EFB pixel: fog range adjustment counts EFB columns.
                ((float*)state)[8] = RenderScale;
                state[9] = fogRange & 1023;
                state[10] = bp[0x41];
                for (int i = 0; i < 8; i++) state[12 + i] = tev[i];

                for (uint stage = 0; stage < stages; stage++)
                {
                    uint* words = state + 32 + stage * 16;
                    uint color = bp[0xC0 + stage * 2], alpha = bp[0xC1 + stage * 2];
                    uint order = bp[0x28 + stage / 2] >> (int)((stage & 1) * 12);
                    uint command = bp[0x10 + stage];
                    uint map = order & 7, coordinate = (order >> 3) & 7;
                    if (coordinate >= generators) coordinate = 0;
                    uint rasterSwap = alpha & 3, textureSwap = (alpha >> 2) & 3;
                    uint select = coordinate | map << 3 | ((order >> 7) & 7) << 8 |
                        SwapTable(bp, rasterSwap) << 11 | SwapTable(bp, textureSwap) << 19;
                    if ((order & 64) != 0) select |= StageTextured;
                    // A coordinate nothing reads needs no evaluation: no texture,
                    // no indirect command, and the next stage does not add it.
                    if ((order & 64) != 0 || command != 0 ||
                        (stage + 1 < stages && (bp[0x11 + stage] & (1u << 20)) != 0)) select |= StageAddressed;
                    uint indirect = command & 3, matrix = (command >> 9) & 3;
                    bool usesIndirect = indirect < indirectStages && (matrix != 0 || ((command >> 7) & 3) != 0);
                    if (usesIndirect) select |= StageIndirect;
                    // The combiner's input numbers, renumbered for the shader.
                    words[0] = (color & ~0xFFFFu) | ColorInputs[(int)(color >> 12) & 15] << 12 |
                        ColorInputs[(int)(color >> 8) & 15] << 8 | ColorInputs[(int)(color >> 4) & 15] << 4 |
                        ColorInputs[(int)color & 15];
                    words[1] = (alpha & ~0xFFF0u) | AlphaInputs[(int)(alpha >> 13) & 7] << 13 |
                        AlphaInputs[(int)(alpha >> 10) & 7] << 10 | AlphaInputs[(int)(alpha >> 7) & 7] << 7 |
                        AlphaInputs[(int)(alpha >> 4) & 7] << 4;
                    words[2] = select;
                    words[3] = command;
                    words[4] = CoordinateScale(bp, coordinate);
                    words[5] = TextureSize(bp, map);
                    uint constants = bp[0xF6 + stage / 2] >> (int)(4 + (stage & 1) * 10);
                    KonstColor(tev, constants & 31, out words[6], out uint blue);
                    words[7] = blue | (uint)KonstAlpha(tev, (constants >> 5) & 31) << 16;
                    if (!usesIndirect) continue;
                    uint m = 0x06 + (matrix == 0 ? 0 : matrix - 1) * 3;
                    words[8] = bp[m];
                    words[9] = bp[m + 1];
                    words[10] = bp[m + 2];
                    uint source = bp[0x27] >> (int)(indirect * 6);
                    uint sourceCoordinate = (source >> 3) & 7;
                    if (sourceCoordinate >= generators) sourceCoordinate = 0;
                    uint shifts = bp[0x25 + indirect / 2] >> (int)((indirect & 1) * 8);
                    words[12] = (source & 7) | sourceCoordinate << 3 |
                        System.Math.Min(shifts & 15, 8u) << 8 | System.Math.Min((shifts >> 4) & 15, 8u) << 12;
                    words[13] = CoordinateScale(bp, sourceCoordinate);
                    words[14] = TextureSize(bp, source & 7);
                }
            }
        }

        // Both comparisons and their combination, when no alpha value matters.
        private static bool AlphaTestPasses(uint test)
        {
            uint first = (test >> 16) & 7, second = (test >> 19) & 7;
            bool firstFixed = first is 0 or 7, secondFixed = second is 0 or 7;
            return ((test >> 22) & 3) switch
            {
                0 => first == 7 && second == 7,
                1 => first == 7 || second == 7,
                2 => firstFixed && secondFixed && first != second,
                _ => firstFixed && secondFixed && first == second
            };
        }

        private static uint SwapTable(uint* bp, uint table) =>
            (bp[0xF6 + table * 2] & 15) | (bp[0xF7 + table * 2] & 15) << 4;

        private static uint CoordinateScale(uint* bp, uint coordinate) =>
            (bp[0x30 + coordinate * 2] & 0xFFFF) | bp[0x31 + coordinate * 2] << 16;

        private static uint TextureSize(uint* bp, uint map)
        {
            uint image = bp[0x88 + (map & 3) + (map >> 2) * 32];
            return ((image & 1023) + 1) | (((image >> 10) & 1023) + 1) << 16;
        }

        // Signed 11-bit components: red and alpha share a register, blue and green the other.
        private static int KonstComponent(uint* tev, uint register, uint component)
        {
            uint word = tev[8 + register * 2 + (component is 1 or 2 ? 1u : 0u)];
            return component is 0 or 2 ? (int)(word << 21) >> 21 : (int)(word << 9) >> 21;
        }

        private static void KonstColor(uint* tev, uint selection, out uint redGreen, out uint blue)
        {
            int r = 0, g = 0, b = 0;
            if (selection < 8) r = g = b = selection == 0 ? 255 : (8 - (int)selection) * 32;
            else if (selection >= 16) r = g = b = KonstComponent(tev, selection & 3, (selection - 16) / 4);
            else if (selection >= 12)
            {
                r = KonstComponent(tev, selection - 12, 0);
                g = KonstComponent(tev, selection - 12, 1);
                b = KonstComponent(tev, selection - 12, 2);
            }
            redGreen = (uint)(r & 0xFFFF) | (uint)g << 16;
            blue = (uint)(b & 0xFFFF);
        }

        private static int KonstAlpha(uint* tev, uint selection) =>
            selection < 8 ? selection == 0 ? 255 : (8 - (int)selection) * 32 :
            selection < 16 ? 0 : KonstComponent(tev, selection & 3, (selection - 16) / 4);
    }
}
