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

            int gammaComponent(int component)
            {
                int clamped = min((component >> 6) & 511, 255);
                if (pc.gamma == 0 || clamped == 0) return clamped;
                // No tables: a driver may build them again for every pixel. The added parts lie in the
                // middle of what rounds all 256 inputs right.
                float base = float(clamped) / 255.0;
                return pc.gamma == 1 ? int(pow(base, 1.0 / 1.7) * 255.0 + 0.4977) : int(pow(base, 1.0 / 2.2) * 255.0 + 0.5048);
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
