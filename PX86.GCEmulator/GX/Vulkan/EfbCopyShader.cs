namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // GPU writes the guest-visible XFB / texture-copy encoding. The CPU only
        // transfers the completed bytes into its main-RAM backing on DMA completion.
        private const string EfbCopySource = EfbSampleSource + """

            layout(std430, binding = 1) writeonly buffer Destination { uint words[]; } outputWords;

            void main()
            {
                ivec2 p = ivec2(gl_GlobalInvocationID.xy);
                if (pc.mode == 0)
                {
                    if (p.x * 2 >= pc.width || p.y >= pc.height) return;
                    ivec4 a = filteredPixel(pc.left + 2 * p.x, pc.top + p.y, false);
                    ivec4 b = filteredPixel(pc.left + 2 * p.x + 1, pc.top + p.y, false);
                    int y0 = ((66 * a.r + 129 * a.g + 25 * a.b + 128) >> 8) + 16;
                    int y1 = ((66 * b.r + 129 * b.g + 25 * b.b + 128) >> 8) + 16;
                    ivec3 chroma = a.rgb + b.rgb;
                    int u = ((-38 * chroma.r - 74 * chroma.g + 112 * chroma.b + 256) >> 9) + 128;
                    int v = ((112 * chroma.r - 94 * chroma.g - 18 * chroma.b + 256) >> 9) + 128;
                    outputWords.words[p.y * (pc.width / 2) + p.x] =
                        (uint(y0 & 255) << 24) | (uint(u & 255) << 16) | (uint(y1 & 255) << 8) | uint(v & 255);
                    return;
                }

                // Eight invocations encode the eight words of each tile.
                // RGBA8 writes matching AR/GB words from the same samples.
                // Each invocation owns its output words; no shared array,
                // atomics, or serial whole-tile packing is needed.
                int tileX = p.x >> 3;
                int word = p.x & 7;
                if (tileX >= pc.columns || p.y >= pc.rows) return;
                int pixelsPerWord = pc.tileWidth * pc.tileHeight / 8;
                uint encoded = 0u, greenBlue = 0u;
                for (int part = 0; part < pixelsPerWord; ++part)
                {
                    int pixel = word * pixelsPerWord + part;
                    int x = pc.left + (tileX * pc.tileWidth + pixel % pc.tileWidth) * pc.scale;
                    int y = pc.top + (p.y * pc.tileHeight + pixel / pc.tileWidth) * pc.scale;
                    ivec4 c = filteredPixel(x, y, true);
                    int red = c.r, green = c.g, blue = c.b, alpha = c.a;
                    if (pc.intensity != 0)
                    {
                        red = ((66 * c.r + 129 * c.g + 25 * c.b + 128) >> 8) + 16;
                        green = ((-38 * c.r - 74 * c.g + 112 * c.b + 128) >> 8) + 128;
                        blue = ((112 * c.r - 94 * c.g - 18 * c.b + 128) >> 8) + 128;
                    }
                    uint value = 0u;
                    int halfShift = (1 - (pixel & 1)) * 16;
                    switch (pc.destinationFormat)
                    {
                        case 0:
                            encoded |= uint(red >> 4) << ((7 - (pixel & 7)) * 4);
                            break;
                        case 1: case 2: case 7: case 8: case 9: case 10:
                            if (pc.destinationFormat == 2) value = uint((alpha & 240) | (red >> 4));
                            else if (pc.destinationFormat == 7) value = uint(alpha);
                            else if (pc.destinationFormat == 9) value = uint(green);
                            else if (pc.destinationFormat == 10) value = uint(blue);
                            else value = uint(red);
                            encoded |= value << ((3 - (pixel & 3)) * 8);
                            break;
                        case 3: case 4: case 5: case 11: case 12:
                            if (pc.destinationFormat == 3) value = uint((alpha << 8) | red);
                            else if (pc.destinationFormat == 4)
                                value = uint(((red & 248) << 8) | ((green & 252) << 3) | (blue >> 3));
                            else if (pc.destinationFormat == 5)
                                value = alpha >= 224
                                    ? uint(0x8000 | ((red & 248) << 7) | ((green & 248) << 2) | (blue >> 3))
                                    : uint(((alpha & 224) << 7) | ((red & 240) << 4) | (green & 240) | (blue >> 4));
                            else if (pc.destinationFormat == 11) value = uint((green << 8) | red);
                            else value = uint((blue << 8) | green);
                            encoded |= value << halfShift;
                            break;
                        case 6:
                            encoded |= uint((alpha << 8) | red) << halfShift;
                            greenBlue |= uint((green << 8) | blue) << halfShift;
                            break;
                    }
                }
                int offset = (p.y * pc.columns + tileX) * pc.tileWords + word;
                outputWords.words[offset] = encoded;
                if (pc.destinationFormat == 6) outputWords.words[offset + 8] = greenBlue;
            }
            """;

        // The same copy at the internal resolution (EnhancedCopies.cs): positions
        // and rows are raster pixels, columns and rows end the source, and the
        // channels are those a texture of the stored words decodes to.
        private const string EnhancedCopySource = EfbSampleSource + """

            layout(rgba8, binding = 1) writeonly uniform image2D enhanced;

            int expand(int value, int bits)
            {
                value >>= 8 - bits;
                return bits == 3 ? (value << 5) | (value << 2) | (value >> 1) : (value << (8 - bits)) | (value >> (2 * bits - 8));
            }

            void main()
            {
                ivec2 p = ivec2(gl_GlobalInvocationID.xy);
                if (p.x >= pc.width || p.y >= pc.height) return;
                int x = min(pc.left + p.x * pc.scale, pc.columns - 1);
                int y = min(pc.top + p.y * pc.scale, pc.rows - 1);
                ivec4 c = filteredPixel(x, y, pc.mode != 0);
                if (pc.mode == 0) c.a = 255;
                else
                {
                    if (pc.intensity != 0)
                        c.rgb = ivec3(((66 * c.r + 129 * c.g + 25 * c.b + 128) >> 8) + 16,
                            ((-38 * c.r - 74 * c.g + 112 * c.b + 128) >> 8) + 128,
                            ((112 * c.r - 94 * c.g - 18 * c.b + 128) >> 8) + 128);
                    switch (pc.destinationFormat)
                    {
                        case 0: c = ivec4(expand(c.r, 4)); break;
                        case 1: case 8: c = c.rrrr; break;
                        case 2: c = ivec4(ivec3(expand(c.r, 4)), expand(c.a, 4)); break;
                        case 3: c = c.rrra; break;
                        case 4: c = ivec4(expand(c.r, 5), expand(c.g, 6), expand(c.b, 5), 255); break;
                        case 5:
                            c = c.a >= 224 ? ivec4(expand(c.r, 5), expand(c.g, 5), expand(c.b, 5), 255)
                                : ivec4(expand(c.r, 4), expand(c.g, 4), expand(c.b, 4), expand(c.a, 3));
                            break;
                        case 7: c = c.aaaa; break;
                        case 9: c = c.gggg; break;
                        case 10: c = c.bbbb; break;
                        case 11: c = c.rrrg; break;
                        case 12: c = c.gggb; break;
                    }
                }
                imageStore(enhanced, p, vec4(c) / 255.0);
            }
            """;

        // What both share: the copy's parameters, EFB pixels, filter and gamma.
        private const string EfbSampleSource = """
            #version 450
            layout(local_size_x = 8, local_size_y = 8) in;
            // The EFB plane the copy reads: depth for source format 3, else color.
            layout(binding = 0) uniform sampler2D efb;
            layout(push_constant) uniform Copy
            {
                int mode;
                int left;
                int top;
                int width;
                int height;
                int firstRow;
                int lastRow;
                int sourceFormat;
                int destinationFormat;
                int scale;
                int tileWidth;
                int tileHeight;
                int tileWords;
                int filter0;
                int filter1;
                int gamma;
                int intensity;
                int columns;
                int rows;
                int clampTop;
                int clampBottom;
                int band;
                float renderScale;
            } pc;

            ivec4 sampleEfb(int x, int y)
            {
                // The raster pixel at the center of pixel (x, y).
                ivec2 address = min(ivec2((vec2(max(x, 0), max(y, 0)) + 0.5) * pc.renderScale), textureSize(efb, 0) - 1);
                if (pc.sourceFormat == 3)
                {
                    uint depth = uint(clamp(texelFetch(efb, address, 0).r * 16777216.0, 0.0, 16777215.0));
                    return ivec4(int((depth >> 16) & 255u), int((depth >> 8) & 255u), int(depth & 255u), 255);
                }
                vec4 pixel = texelFetch(efb, address, 0);
                ivec4 result = ivec4(round(pixel * 255.0));
                if (pc.sourceFormat == 1)
                {
                    ivec4 six = result >> 2;
                    result = (six << 2) | (six >> 4);
                }
                else if (pc.sourceFormat == 2)
                {
                    result.r = ((result.r >> 3) << 3) | (result.r >> 5);
                    result.g = ((result.g >> 2) << 2) | (result.g >> 6);
                    result.b = ((result.b >> 3) << 3) | (result.b >> 5);
                    result.a = 255;
                }
                else result.a = 255;
                return result;
            }

            int weight(int tap)
            {
                if (tap == 0) return (pc.filter0 & 63) + ((pc.filter0 >> 6) & 63);
                if (tap == 1) return ((pc.filter0 >> 12) & 63) + ((pc.filter0 >> 18) & 63) + (pc.filter1 & 63);
                return ((pc.filter1 >> 6) & 63) + ((pc.filter1 >> 12) & 63);
            }

            // The display and texture copy filters produce 8-bit gamma inputs.
            // Use the exact fixed transfer-function tables instead of three
            // transcendental pow() operations per output pixel on the GPU.
            // Both tables match the float32 shader equation at all 256 inputs.
            const int gamma17[256] = int[256](
                0, 10, 15, 19, 22, 25, 28, 31, 33, 36, 38, 40, 42, 44, 46, 48,
                50, 52, 54, 55, 57, 59, 60, 62, 64, 65, 67, 68, 70, 71, 72, 74,
                75, 77, 78, 79, 81, 82, 83, 84, 86, 87, 88, 89, 91, 92, 93, 94,
                95, 97, 98, 99, 100, 101, 102, 103, 105, 106, 107, 108, 109, 110, 111, 112,
                113, 114, 115, 116, 117, 118, 119, 120, 121, 122, 123, 124, 125, 126, 127, 128,
                129, 130, 131, 132, 133, 134, 135, 135, 136, 137, 138, 139, 140, 141, 142, 143,
                144, 144, 145, 146, 147, 148, 149, 150, 150, 151, 152, 153, 154, 155, 156, 156,
                157, 158, 159, 160, 160, 161, 162, 163, 164, 164, 165, 166, 167, 168, 168, 169,
                170, 171, 172, 172, 173, 174, 175, 175, 176, 177, 178, 178, 179, 180, 181, 181,
                182, 183, 184, 184, 185, 186, 187, 187, 188, 189, 190, 190, 191, 192, 192, 193,
                194, 195, 195, 196, 197, 197, 198, 199, 199, 200, 201, 202, 202, 203, 204, 204,
                205, 206, 206, 207, 208, 208, 209, 210, 210, 211, 212, 212, 213, 214, 214, 215,
                216, 216, 217, 218, 218, 219, 220, 220, 221, 222, 222, 223, 224, 224, 225, 226,
                226, 227, 227, 228, 229, 229, 230, 231, 231, 232, 233, 233, 234, 234, 235, 236,
                236, 237, 238, 238, 239, 239, 240, 241, 241, 242, 242, 243, 244, 244, 245, 245,
                246, 247, 247, 248, 248, 249, 250, 250, 251, 251, 252, 253, 253, 254, 254, 255
            );
            const int gamma22[256] = int[256](
                0, 21, 28, 34, 39, 43, 46, 50, 53, 56, 59, 61, 64, 66, 68, 70,
                72, 74, 76, 78, 80, 82, 84, 85, 87, 89, 90, 92, 93, 95, 96, 98,
                99, 101, 102, 103, 105, 106, 107, 109, 110, 111, 112, 114, 115, 116, 117, 118,
                119, 120, 122, 123, 124, 125, 126, 127, 128, 129, 130, 131, 132, 133, 134, 135,
                136, 137, 138, 139, 140, 141, 142, 143, 144, 144, 145, 146, 147, 148, 149, 150,
                151, 151, 152, 153, 154, 155, 156, 156, 157, 158, 159, 160, 160, 161, 162, 163,
                164, 164, 165, 166, 167, 167, 168, 169, 170, 170, 171, 172, 173, 173, 174, 175,
                175, 176, 177, 178, 178, 179, 180, 180, 181, 182, 182, 183, 184, 184, 185, 186,
                186, 187, 188, 188, 189, 190, 190, 191, 192, 192, 193, 194, 194, 195, 195, 196,
                197, 197, 198, 199, 199, 200, 200, 201, 202, 202, 203, 203, 204, 205, 205, 206,
                206, 207, 207, 208, 209, 209, 210, 210, 211, 212, 212, 213, 213, 214, 214, 215,
                215, 216, 217, 217, 218, 218, 219, 219, 220, 220, 221, 221, 222, 223, 223, 224,
                224, 225, 225, 226, 226, 227, 227, 228, 228, 229, 229, 230, 230, 231, 231, 232,
                232, 233, 233, 234, 234, 235, 235, 236, 236, 237, 237, 238, 238, 239, 239, 240,
                240, 241, 241, 242, 242, 243, 243, 244, 244, 245, 245, 246, 246, 247, 247, 248,
                248, 249, 249, 249, 250, 250, 251, 251, 252, 252, 253, 253, 254, 254, 255, 255
            );
            int gammaComponent(int component)
            {
                int clamped = min((component >> 6) & 511, 255);
                if (pc.gamma == 0) return clamped;
                return pc.gamma == 1 ? gamma17[clamped] : gamma22[clamped];
            }

            ivec4 filteredPixel(int x, int y, bool textureCopy)
            {
                int factor = textureCopy ? pc.scale : 1;
                int sampleShift = factor == 2 ? 2 : 0;
                int firstRow = pc.firstRow, lastRow = pc.lastRow;
                if (pc.band != 0)
                {
                    // The band's own copy: its clamp bits apply at its rows.
                    int bandTop = pc.top + (y - pc.top) / pc.band * pc.band;
                    firstRow = pc.clampTop != 0 ? bandTop : 0;
                    lastRow = pc.clampBottom != 0 ? bandTop + pc.band - 1 : 527;
                }
                ivec3 rgb = ivec3(0);
                int alpha = 255;
                for (int tap = 0; tap < 3; ++tap)
                {
                    int tapWeight = weight(tap);
                    if (tapWeight == 0 && (!textureCopy || tap != 1)) continue;
                    ivec4 sum = ivec4(0);
                    for (int dy = 0; dy < factor; ++dy)
                    {
                        int row = clamp(y + (tap - 1) * factor + dy, firstRow, lastRow);
                        for (int dx = 0; dx < factor; ++dx)
                            sum += sampleEfb(x + dx, row);
                    }
                    rgb += (sum.rgb >> sampleShift) * tapWeight;
                    if (textureCopy && tap == 1) alpha = sum.a >> sampleShift;
                }
                return ivec4(gammaComponent(rgb.r), gammaComponent(rgb.g), gammaComponent(rgb.b), alpha);
            }

            """;
    }
}
