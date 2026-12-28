namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        private struct KelvinDMA
        {
            internal uint Instance;
            internal bool Bound;
        }

        // Texture A/B, state, vertex A/B and report DMA contexts.
        private KelvinDMA kelvinTextureA, kelvinTextureB, kelvinStateDMA;
        private KelvinDMA kelvinVertexA, kelvinVertexB, kelvinReportDMA;
        private readonly uint[] kelvinVertexOffsets = new uint[16];
        private readonly uint[] kelvinVertexFormats = new uint[16];
        private readonly uint[] kelvinLightA = GC.AllocateArray<uint>(26 * 4, pinned: true);
        private readonly uint[] kelvinLightB = GC.AllocateArray<uint>(51 * 4, pinned: true);
        private readonly uint[] kelvinLightRange = GC.AllocateArray<uint>(8, pinned: true);
        private readonly uint[] kelvinLightHalfVector = GC.AllocateArray<uint>(8 * 3, pinned: true);
        private readonly uint[] kelvinLightDirection = GC.AllocateArray<uint>(8 * 3, pinned: true);
        private readonly uint[] kelvinLightFalloff = GC.AllocateArray<uint>(8 * 3, pinned: true);
        private readonly uint[] kelvinLightSpot = GC.AllocateArray<uint>(8 * 4, pinned: true);
        private readonly uint[] kelvinLightPosition = GC.AllocateArray<uint>(8 * 3, pinned: true);
        private readonly uint[] kelvinLightAttenuation = GC.AllocateArray<uint>(8 * 3, pinned: true);
        private readonly uint[] kelvinTextureMatrixEnable = GC.AllocateArray<uint>(4, pinned: true);
        private readonly uint[] kelvinPointParams = GC.AllocateArray<uint>(8, pinned: true);
        private readonly uint[] kelvinSpecular = GC.AllocateArray<uint>(12, pinned: true);
        private readonly uint[] kelvinTransformInput = GC.AllocateArray<uint>(4, pinned: true);
        private bool kelvinProgramWrite, kelvinZPassEnable;
        private uint kelvinPrimitive, kelvinZPassCount;
        private readonly uint[] kelvinPolygonStipple = GC.AllocateArray<uint>(32, pinned: true);
        // Additional vector banks in the Kelvin lighting context.
        private readonly uint[] kelvinLightContext46 = GC.AllocateArray<uint>(3, pinned: true);
        private readonly uint[] kelvinLightContext49 = GC.AllocateArray<uint>(3, pinned: true);

        internal uint KelvinStippleRow(uint row) => kelvinPolygonStipple[row];
        internal uint KelvinLightingContext46(uint component) => kelvinLightContext46[component];
        internal uint KelvinLightingContext49(uint component) => kelvinLightContext49[component];

        private void ResetKelvinState()
        {
            kelvinTextureA = kelvinTextureB = kelvinStateDMA = default;
            kelvinVertexA = kelvinVertexB = kelvinReportDMA = default;
            Array.Clear(kelvinVertexOffsets);
            Array.Clear(kelvinVertexFormats);
            Array.Clear(kelvinLightA);
            Array.Clear(kelvinLightB);
            Array.Clear(kelvinLightRange);
            Array.Clear(kelvinLightHalfVector);
            Array.Clear(kelvinLightDirection);
            Array.Clear(kelvinLightFalloff);
            Array.Clear(kelvinLightSpot);
            Array.Clear(kelvinLightPosition);
            Array.Clear(kelvinLightAttenuation);
            Array.Clear(kelvinTextureMatrixEnable);
            Array.Clear(kelvinPointParams);
            Array.Clear(kelvinSpecular);
            Array.Clear(kelvinTransformInput);
            kelvinProgramWrite = kelvinZPassEnable = false;
            kelvinPrimitive = kelvinZPassCount = 0;
            Array.Clear(kelvinPolygonStipple);
            Array.Clear(kelvinLightContext46);
            Array.Clear(kelvinLightContext49);
            ResetKelvinVertexState();
            ResetKelvinDraw();
        }

        private int BindKelvinDMA(uint method, uint handle, uint channel)
        {
            if (!LookupObject(handle, channel, out uint context) || (context & 0x30000) is not (0 or 0x10000))
                return -2;
            uint instance = (context & 0xFFFF) << 4;
            uint type = pramin[instance / 4] & 0xFFF;
            if (type is not (2 or 3 or 0x3D or 0x30))
                return -2;
            KelvinDMA dma = new KelvinDMA { Instance = instance, Bound = type != 0x30 };
            switch (method)
            {
                case 0x184: kelvinTextureA = dma; break;
                case 0x188: kelvinTextureB = dma; break;
                case 0x190: kelvinStateDMA = dma; break;
                case 0x194:
                    kelvinSurface.ColorDMA = instance;
                    kelvinSurface.ColorBound = dma.Bound;
                    break;
                case 0x198:
                    kelvinSurface.ZetaDMA = instance;
                    kelvinSurface.ZetaBound = dma.Bound;
                    break;
                case 0x19C: kelvinVertexA = dma; break;
                case 0x1A0: kelvinVertexB = dma; break;
                case 0x1A4:
                    graphSemaphoreInstance = instance;
                    graphSemaphoreBound = dma.Bound;
                    break;
                case 0x1A8: kelvinReportDMA = dma; break;
                default: return -2;
            }
            return 0;
        }

        // Resolve the selected vertex DMA context using the real object limit.
        // This is also the address interface for the eventual vertex-fetch pipeline.
        internal int KelvinVertexAddress(uint attribute, uint vertex, uint size, out uint address)
        {
            address = 0;
            if (attribute >= 16 || size == 0 || ((kelvinVertexFormats[attribute] >> 4) & 15) == 0)
                return -2;
            uint offset = kelvinVertexOffsets[attribute];
            KelvinDMA dma = (offset & 0x80000000) == 0 ? kelvinVertexA : kelvinVertexB;
            if (!dma.Bound) return -2;
            ulong start = (offset & 0x0FFFFFFF) + (ulong)vertex * (kelvinVertexFormats[attribute] >> 8);
            if (start > uint.MaxValue) return -2;
            return SurfaceAddress(dma.Instance, (uint)start, size, false, out address);
        }

        internal int KelvinTextureAddress(uint stage, ulong length, out uint address)
        {
            address = 0;
            if (stage >= 4 || length == 0 || length > uint.MaxValue) return -2;
            uint format = graphContext[0x1A04 / 4 + stage];
            KelvinDMA dma = (format & 2) == 0 ? kelvinTextureA : kelvinTextureB;
            if (!dma.Bound) return -2;
            return SurfaceAddress(dma.Instance, graphContext[0x1A24 / 4 + stage], length, false, out address);
        }

        private void KelvinField(uint register, uint mask, int shift, uint value)
        {
            graphContext[register / 4] = (graphContext[register / 4] & ~mask) | ((value << shift) & mask);
        }

        private int KelvinStateMethod(uint method, uint data, uint channel)
        {
            switch (method)
            {
                case >= 0x260 and < 0x280:
                    graphContext[(0x18C0 + method - 0x260) / 4] = data;
                    return 0;
                case 0x288:
                    graphContext[0x1944 / 4] = data;
                    return 0;
                case 0x28C:
                    graphContext[0x1948 / 4] = data;
                    return 0;
                case 0x290:
                    KelvinField(0x194C, 1u << 25, 25, data & 1);
                    KelvinField(0x194C, 1u << 23, 23, data >> 16);
                    KelvinField(0x1990, 1u << 29, 29, data >> 12);
                    return 0;
                case 0x294:
                    KelvinField(0xFB8, 1u << 18, 18, data);
                    KelvinField(0xFB8, 1u << 30, 30, data >> 16);
                    KelvinField(0xFB8, 1u << 17, 17, data >> 17);
                    return 0;
                case 0x298:
                    for (int i = 0; i < 4; i++)
                        KelvinField(0xFB8, 3u << (25 - i * 2), 25 - i * 2, data >> (i * 2));
                    for (int i = 0; i < 4; i++)
                        KelvinField(0xFB8, 3u << (6 - i * 2), 6 - i * 2, data >> (8 + i * 2));
                    return 0;
                case 0x29C:
                    int fog = data switch { 0x2601 => 0, 0x800 => 1, 0x801 => 3, 0x802 => 5, 0x803 => 7, 0x804 => 4, _ => -1 };
                    if (fog < 0) return -2;
                    KelvinField(0x1958, 0x70000, 16, (uint)fog);
                    return 0;
                case 0x2A0:
                    if (data > 3 && data != 6) return -2;
                    KelvinField(0xFB4, 0x1C00000, 22, data == 6 ? 4u : data);
                    return 0;
                case 0x2A4:
                    KelvinField(0x1958, 0x100, 8, data);
                    return 0;
                case 0x2A8:
                    graphContext[0x1980 / 4] = (data & 0xFF00FF00) | ((data & 255) << 16) | ((data >> 16) & 255);
                    return 0;
                case 0x2B4:
                    KelvinField(0x1990, 0x80000000, 31, data);
                    return 0;
                case >= 0x2C0 and < 0x2E0:
                    for (uint offset = method - 0x2C0; offset < 32; offset += 4)
                        graphContext[(0x1A44 + offset) / 4] = data & 0x0FFF0FFF;
                    return 0;
                case >= 0x2E0 and < 0x300:
                    for (uint offset = method - 0x2E0; offset < 32; offset += 4)
                        graphContext[(0x1A64 + offset) / 4] = data & 0x0FFF0FFF;
                    return 0;
                case 0x300:
                    KelvinField(0x194C, 0x1000, 12, data);
                    return 0;
                case 0x304:
                    KelvinField(0x1804, 0x8, 3, data);
                    return 0;
                case 0x308:
                    KelvinField(0x1990, 0x10000000, 28, data);
                    return 0;
                case 0x30C:
                    KelvinField(0x194C, 0x4000, 14, data);
                    return 0;
                case 0x310:
                    KelvinField(0x194C, 0x400000, 22, data);
                    return 0;
                case 0x314:
                    KelvinField(0xFB8, 0x80000000, 31, data);
                    return 0;
                case 0x318:
                    KelvinField(0xFB4, 1u << 25, 25, data);
                    KelvinField(0x1958, 1u << 9, 9, data);
                    return 0;
                case 0x31C:
                    KelvinField(0x1990, 0x200, 9, data);
                    return 0;
                case 0x320:
                    KelvinField(0x1990, 0x400, 10, data);
                    return 0;
                case 0x324:
                    KelvinField(0x1990, 0x800, 11, data);
                    return 0;
                case 0x328:
                    if (data > 6) return -2;
                    KelvinField(0xFB4, 0x1C000000, 26, data);
                    return 0;
                case 0x32C:
                    KelvinField(0x1950, 0x1, 0, data);
                    return 0;
                case 0x330:
                    KelvinField(0x1990, 0x40, 6, data);
                    return 0;
                case 0x334:
                    KelvinField(0x1990, 0x80, 7, data);
                    return 0;
                case 0x338:
                    KelvinField(0x1990, 0x100, 8, data);
                    return 0;
                case 0x33C:
                    if (data < 0x200 || data > 0x207) return -2;
                    KelvinField(0x194C, 0xF00, 8, data & 7);
                    return 0;
                case 0x340:
                    KelvinField(0x194C, 0xFF, 0, data);
                    return 0;
                case 0x344 or 0x348:
                    uint factor = data switch { <= 1 => data, >= 0x300 and <= 0x308 => data - 0x2FE, >= 0x8001 and <= 0x8004 => data - 0x7FF5, _ => uint.MaxValue };
                    if (factor == uint.MaxValue) return -2;
                    int factorShift = method == 0x344 ? 4 : 8;
                    KelvinField(0x1804, 15u << factorShift, factorShift, factor);
                    return 0;
                case 0x34C:
                    graphContext[0x1808 / 4] = data;
                    return 0;
                case 0x350:
                    uint equation = data switch { 0x800A => 0u, 0x800B => 1u, 0x8006 => 2u, 0x8007 => 3u, 0x8008 => 4u, 0xF005 => 5u, 0xF006 => 6u, _ => uint.MaxValue };
                    if (equation == uint.MaxValue) return -2;
                    KelvinField(0x1804, 7, 0, equation);
                    return 0;
                case 0x354:
                    if (data < 0x200 || data > 0x207) return -2;
                    KelvinField(0x194C, 0xF0000, 16, data & 7);
                    return 0;
                case 0x358:
                    for (int i = 0; i < 4; i++)
                        KelvinField(0x194C, 1u << (29 - i), 29 - i, data >> (8 * i));
                    return 0;
                case 0x35C:
                    KelvinField(0x194C, 0x1000000, 24, data);
                    return 0;
                case 0x360:
                    KelvinField(0x1950, 0xFF000000, 24, data);
                    return 0;
                case 0x364:
                    if (data < 0x200 || data > 0x207) return -2;
                    KelvinField(0x1950, 0xF0, 4, data & 7);
                    return 0;
                case 0x368:
                    KelvinField(0x1950, 0xFF00, 8, data);
                    return 0;
                case 0x36C:
                    KelvinField(0x1950, 0xFF0000, 16, data);
                    return 0;
                case 0x370 or 0x374 or 0x378:
                    uint op = data switch { 0x1E00 => 1u, 0 => 2u, 0x1E01 => 3u, 0x1E02 => 4u, 0x1E03 => 5u, 0x150A => 6u, 0x8507 => 7u, 0x8508 => 8u, _ => 0u };
                    if (op == 0) return -2;
                    int opShift = (int)(method - 0x370);
                    KelvinField(0x1954, 15u << opShift, opShift, op);
                    return 0;
                case 0x37C:
                    if (data is not (0x1D00 or 0x1D01)) return -2;
                    KelvinField(0x1958, 0x80, 7, data & 1);
                    return 0;
                case 0x380:
                    if (data > 0x1FF) return -2;
                    KelvinField(0x1990, 0x1FF000, 12, data);
                    return 0;
                case 0x384:
                    graphContext[0x1AA8 / 4] = data;
                    return 0;
                case 0x388:
                    graphContext[0x1AA4 / 4] = data;
                    return 0;
                case 0x38C or 0x390:
                    uint mode = data switch { 0x1B00 => 1u, 0x1B01 => 2u, 0x1B02 => 0u, _ => uint.MaxValue };
                    if (mode == uint.MaxValue) return -2;
                    int polygonShift = method == 0x38C ? 0 : 2;
                    KelvinField(0x1990, 3u << polygonShift, polygonShift, mode);
                    return 0;
                case 0x394:
                    graphContext[0x1A90 / 4] = data;
                    return 0;
                case 0x398:
                    graphContext[0x1A8C / 4] = data;
                    return 0;
                case 0x39C:
                    if (data is not (0x404 or 0x405 or 0x408)) return -2;
                    KelvinField(0x1990, 0x600000, 21, data == 0x408 ? 3u : data - 0x403);
                    return 0;
                case 0x3A0:
                    if (data is not (0x900 or 0x901)) return -2;
                    KelvinField(0x1990, 0x800000, 23, data & 1);
                    return 0;
                case 0x3A4:
                    KelvinField(0xFB8, 0x8000000, 27, data);
                    return 0;
                case >= 0x3A8 and < 0x3B8:
                    kelvinLightA[0x13 * 4 + (method - 0x3A8) / 4] = data;
                    return 0;
                case 0x3B8:
                    KelvinField(0xFB8, 0x10000, 16, data);
                    return 0;
                case 0x3BC:
                    KelvinField(0xFB4, 0xFFFF, 0, data);
                    return 0;
                case >= 0x3C0 and < 0x400:
                    uint texgen = data switch { 0 => 0u, 0x2400 => 1u, 0x2401 => 2u, 0x2402 => 3u, 0x8511 => 4u, 0x8512 => 5u, _ => uint.MaxValue };
                    if (texgen == uint.MaxValue) return -2;
                    uint texgenSlot = (method - 0x3C0) / 16;
                    int texgenShift = 4 + (int)(((method - 0x3C0) & 15) / 4) * 3 + (int)(texgenSlot & 1) * 16;
                    KelvinField(texgenSlot < 2 ? 0xFC0u : 0xFBCu, 7u << texgenShift, texgenShift, texgen);
                    return 0;
                case >= 0x420 and < 0x430:
                    kelvinTextureMatrixEnable[(method - 0x420) / 4] = data & 1;
                    return 0;
                case 0x43C:
                    graphContext[0x198C / 4] = data & 0x1FF;
                    return 0;
                case >= 0x440 and < 0x480:
                    graphConstants[0x4 * 4 + (method - 0x440) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0x480 and < 0x580:
                    uint matrixWord480 = (method - 0x480) / 4;
                    graphConstants[0x8 * 4 + (matrixWord480 / 16) * 32 + matrixWord480 % 16] = data; constantsChanged = true;
                    return 0;
                case >= 0x580 and < 0x680:
                    uint matrixWord580 = (method - 0x580) / 4;
                    graphConstants[0xC * 4 + (matrixWord580 / 16) * 32 + matrixWord580 % 16] = data; constantsChanged = true;
                    return 0;
                case >= 0x680 and < 0x6C0:
                    graphConstants[0x0 * 4 + (method - 0x680) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0x6C0 and < 0x7C0:
                    uint matrixWord6C0 = (method - 0x6C0) / 4;
                    graphConstants[0x44 * 4 + (matrixWord6C0 / 16) * 32 + matrixWord6C0 % 16] = data; constantsChanged = true;
                    return 0;
                case >= 0x840 and < 0x940:
                    uint matrixWord840 = (method - 0x840) / 4;
                    graphConstants[0x40 * 4 + (matrixWord840 / 16) * 32 + matrixWord840 % 16] = data; constantsChanged = true;
                    return 0;
                case >= 0x9C0 and < 0x9CC:
                    uint fogWord = (method - 0x9C0) / 4;
                    kelvinLightA[0x15 * 4 + fogWord] = data;
                    if (fogWord < 2) graphContext[0x1984 / 4 + fogWord] = data;
                    return 0;
                case 0x9CC:
                    KelvinField(0xFB4, 0x100000, 20, data);
                    return 0;
                case >= 0x9D0 and < 0x9E0:
                    graphConstants[0x39 * 4 + (method - 0x9D0) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0x9E0 and < 0x9F8:
                    kelvinSpecular[(method - 0x9E0) / 4] = data;
                    return 0;
                case 0x9F8:
                    if (data > 4 && data != 15) return -2;
                    KelvinField(0x1990, 0x0E000000, 25, data);
                    return 0;
                case 0x9FC:
                    KelvinField(0x1958, 0x1, 0, data);
                    return 0;
                case >= 0xA10 and < 0xA1C:
                    kelvinLightA[0x11 * 4 + (method - 0xA10) / 4] = data;
                    return 0;
                case >= 0xA20 and < 0xA30:
                    graphConstants[0x3B * 4 + (method - 0xA20) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0xA30 and < 0xA50:
                    kelvinPointParams[(method - 0xA30) / 4] = data;
                    return 0;
                case >= 0xA50 and < 0xA60:
                    graphConstants[0x38 * 4 + (method - 0xA50) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0xA60 and < 0xA80:
                    graphContext[(0x1880 + method - 0xA60) / 4] = data;
                    return 0;
                case >= 0xA80 and < 0xAA0:
                    graphContext[(0x18A0 + method - 0xA80) / 4] = data;
                    return 0;
                case >= 0xAA0 and < 0xAC0:
                    graphContext[(0x18E0 + method - 0xAA0) / 4] = data;
                    return 0;
                case >= 0xAC0 and < 0xAE0:
                    graphContext[(0x1900 + method - 0xAC0) / 4] = data;
                    return 0;
                case >= 0xAE0 and < 0xAF0:
                    graphContext[(0x1870 + method - 0xAE0) / 4] = data;
                    return 0;
                case >= 0xAF0 and < 0xB00:
                    graphConstants[0x3A * 4 + (method - 0xAF0) / 4] = data; constantsChanged = true;
                    return 0;
                case >= 0xC00 and < 0xE00:
                    uint lightC00 = (method - 0xC00) / 64;
                    uint lightWordC00 = ((method - 0xC00) % 64) / 4;
                    if (lightWordC00 >= 9) return -2;
                    kelvinLightB[(lightC00 * 6 + 3 + lightWordC00 / 3) * 4 + lightWordC00 % 3] = data;
                    return 0;
                case >= 0x1000 and < 0x1400:
                    uint light1000 = (method - 0x1000) / 128;
                    uint lightWord1000 = ((method - 0x1000) % 128) / 4;
                    switch (lightWord1000)
                    {
                        case < 9:
                            kelvinLightB[(light1000 * 6 + lightWord1000 / 3) * 4 + lightWord1000 % 3] = data;
                            return 0;
                        case 9:
                            kelvinLightRange[light1000] = data;
                            return 0;
                        case >= 10 and <= 12:
                            kelvinLightHalfVector[light1000 * 3 + lightWord1000 - 10] = data;
                            return 0;
                        case >= 13 and <= 15:
                            kelvinLightDirection[light1000 * 3 + lightWord1000 - 13] = data;
                            return 0;
                        case >= 16 and <= 18:
                            kelvinLightFalloff[light1000 * 3 + lightWord1000 - 16] = data;
                            return 0;
                        case >= 19 and <= 22:
                            kelvinLightSpot[light1000 * 4 + lightWord1000 - 19] = data;
                            return 0;
                        case >= 23 and <= 25:
                            kelvinLightPosition[light1000 * 3 + lightWord1000 - 23] = data;
                            return 0;
                        case >= 26 and <= 28:
                            kelvinLightAttenuation[light1000 * 3 + lightWord1000 - 26] = data;
                            return 0;
                        default:
                            return -2;
                    }
                case 0x147C:
                    if (data > 1) return -2;
                    KelvinField(0x1990, 0x10, 4, data);
                    return 0;
                case >= 0x1480 and < 0x1500:
                    kelvinPolygonStipple[(method - 0x1480) / 4] = data;
                    return 0;
                case >= 0x1500 and < 0x1720:
                case >= 0x1880 and < 0x1B00:
                    return KelvinVertexMethod(method, data);
                case >= 0x1720 and < 0x1760:
                    kelvinVertexOffsets[(method - 0x1720) / 4] = data & 0x8FFFFFFF;
                    kelvinIndexStateB &= ~0xFC00u;
                    return 0;
                case >= 0x1760 and < 0x17A0:
                    uint vertexType = data & 15;
                    uint vertexCount = (data >> 4) & 15;
                    if (vertexType is not (0 or 1 or 2 or 4 or 5 or 6) || vertexCount > 4) return -2;
                    if (vertexCount != 0 && ((vertexType == 0 && vertexCount != 4) || (vertexType == 6 && vertexCount != 1))) return -2;
                    uint attribute = (method - 0x1760) / 4;
                    kelvinVertexFormats[attribute] = data;
                    SetKelvinVertexFormat(attribute, vertexCount);
                    return 0;
                case >= 0x17A0 and < 0x17AC:
                    kelvinLightA[0x12 * 4 + (method - 0x17A0) / 4] = data;
                    return 0;
                case 0x17AC:
                    kelvinLightA[0x14 * 4 + 3] = data;
                    return 0;
                case >= 0x17B0 and < 0x17BC:
                    kelvinLightA[0x14 * 4 + (method - 0x17B0) / 4] = data;
                    return 0;
                case 0x17BC:
                    KelvinField(0x1804, 0x10000, 16, data);
                    return 0;
                case 0x17C0:
                    KelvinField(0x1804, 0xF000, 12, data);
                    return 0;
                case 0x17C4:
                    KelvinField(0x1990, 1u << 24, 24, data);
                    KelvinField(0xFB8, 1u << 29, 29, data);
                    return 0;
                case 0x17C8:
                    if (data != 1) return -2;
                    if (!ram.HasVulkanMapping && !SurfaceWorkPending) { kelvinZPassCount = 0; return 0; }
                    if (surfaceTransferCount == surfaceTransfers.Length) return 1;
                    surfaceTransfers[surfaceTransferCount++] = new SurfaceTransfer { Operation = 6 };
                    return 0;
                case 0x17CC:
                    if (data > 1) return -2;
                    kelvinZPassEnable = data != 0;
                    KelvinField(0x1958, 0x100000, 20, data);
                    return 0;
                case 0x17D0:
                    return KelvinReport(data);
                case >= 0x17D4 and < 0x17E0:
                    kelvinLightContext46[(method - 0x17D4) / 4] = data;
                    return 0;
                case >= 0x17E0 and < 0x17EC:
                    kelvinLightA[0x10 * 4 + (method - 0x17E0) / 4] = data;
                    return 0;
                case >= 0x17EC and < 0x17F8:
                    kelvinLightContext49[(method - 0x17EC) / 4] = data;
                    return 0;
                case 0x17F8:
                    if ((data & ~0xFFFFu) != 0) return -2;
                    graphContext[0x1994 / 4] = data;
                    return 0;
                case 0x17FC:
                    kelvinDrawError = string.Empty;
                    return KelvinBeginEnd(data);
                case 0x1800: case 0x1808: case 0x1810: case 0x1818:
                    return KelvinDrawMethod(method, data);
                case >= 0x181C and < 0x1828:
                    graphContext[(0x1AAC + method - 0x181C) / 4] = data;
                    return 0;
                case >= 0x1B00 and < 0x1C00:
                    return KelvinTextureMethod(method, data);
                case 0x1D78:
                    if ((data & ~0x111u) != 0) return -2;
                    KelvinField(0x1990, 0x40000000, 30, data);
                    KelvinField(0x1990, 0x20, 5, data >> 8);
                    KelvinField(0x1A84, 0x10, 4, data >> 4);
                    return 0;
                case 0x1D7C:
                    if ((data & ~0xFFFF0111u) != 0) return -2;
                    graphContext[0x1800 / 4] = data;
                    return 0;
                case 0x1D80:
                    // Z compression is an independent bit of the Z_CONFIG
                    // bundle. The current surface backing is uncompressed.
                    if (data > 1) return -2;
                    KelvinField(0x1A84, 0x1, 0, data);
                    return 0;
                case 0x1D84:
                    if (data > 3) return -2;
                    KelvinField(0x1A84, 0x6, 1, data);
                    return 0;
                case >= 0x1E20 and < 0x1E28:
                    graphContext[(0x19AC + method - 0x1E20) / 4] = data;
                    return 0;
                case >= 0x1E28 and < 0x1E40:
                    kelvinSpecular[6 + (method - 0x1E28) / 4] = data;
                    return 0;
                case >= 0x1E40 and < 0x1E60:
                    graphContext[(0x1920 + method - 0x1E40) / 4] = data;
                    return 0;
                case 0x1E60:
                    graphContext[0x1940 / 4] = data;
                    return 0;
                case 0x1E68:
                    graphContext[0x19A8 / 4] = data;
                    return 0;
                case 0x1E6C:
                    KelvinField(0x19A4, 0x7, 0, data);
                    return 0;
                case 0x1E70:
                    graphContext[0x199C / 4] = data;
                    return 0;
                case 0x1E74:
                    KelvinField(0x1998, 0xFFF, 0, data);
                    return 0;
                case 0x1E78:
                    KelvinField(0x1998, 0xFFFF000, 12, data >> 12);
                    return 0;
                case >= 0x1E80 and < 0x1E90:
                    kelvinTransformInput[(method - 0x1E80) / 4] = data;
                    return 0;
                case 0x1E94:
                    KelvinField(0xFB4, 0xC0000000, 30, data & 3);
                    KelvinField(0xFB4, 1u << 18, 18, data >> 2);
                    return 0;
                case 0x1E98:
                    kelvinProgramWrite = data != 0;
                    return 0;
                default:
                    return KelvinSurfaceMethod(method, data, channel);
            }
        }

        private int KelvinReport(uint data)
        {
            // An ordered DMA report is GPU work, not a host queue drain.
            if ((data >> 24) != 1 || !kelvinReportDMA.Bound) return -2;
            uint offset = data & 0xFFFFFF;
            if ((offset & 3) != 0 || SurfaceAddress(kelvinReportDMA.Instance, offset, 16, true, out uint address) < 0 || (address & 3) != 0)
                return -2;
            ulong timestamp = Volatile.Read(ref timerTicks) << 5;
            if (!ram.HasVulkanMapping && !SurfaceWorkPending)
            { QueueDMAWrite(address, (uint)timestamp, (uint)(timestamp >> 32), kelvinZPassCount, 0); return 0; }
            if (surfaceTransferCount == surfaceTransfers.Length || reportCount == ReportCapacity) return 1;
            surfaceTransfers[surfaceTransferCount++] = new SurfaceTransfer { Operation = 7, Width = 4, Height = 1,
                Mask = (uint)timestamp, Value = (uint)(timestamp >> 32),
                Destination = new Surface { Address = address, Pitch = 16, Bytes = 4 } };
            reportCount++; openReports.Add(address);
            // Console-written at publication, like a release: the guest sees
            // the previous record until the batch completes in guest time.
            TrackGpuResult(address, 16, gpuWritten: false);
            return 0;
        }

        private int KelvinTextureMethod(uint method, uint data)
        {
            uint stage = (method - 0x1B00) / 64;
            uint register;
            switch (method & 63)
            {
                case 0x00: register = 0x1A24; break;
                case 0x04:
                    register = 0x1A04;
                    // Method encodes DMA A/B as 1/2, PGRAPH as a single bit.
                    // Dimensionality also occupies a different field in PGRAPH.
                    data = (data & 0xFFFF7F0C) | ((data & 3) == 2 ? 2u : 0u) | ((data & 0x30) << 2);
                    break;
                case 0x08: register = 0x19BC; break;
                case 0x0C: register = 0x19CC; break;
                case 0x10: register = 0x19DC; break;
                case 0x14: register = 0x19F4; break;
                case 0x1C: register = 0x1A14; data &= 0x1FFF1FFF; break;
                case 0x20: register = 0x1A34; data &= 0xFFFFFFCD; break;
                case 0x24: register = 0x180C; break;
                case 0x28: case 0x2C: case 0x30: case 0x34:
                    // Stage zero has no preceding texture stage to perturb.
                    if (stage == 0) return 0;
                    register = (method & 63) switch
                    {
                        0x28 => 0x181Cu,
                        0x2C => 0x1828u,
                        0x30 => 0x1840u,
                        _ => 0x1834u
                    };
                    graphContext[register / 4 + stage - 1] = data;
                    return 0;
                case 0x38: case 0x3C:
                    if (stage == 0) return 0;
                    register = (method & 63) == 0x38 ? 0x1858u : 0x184Cu;
                    graphContext[register / 4 + stage - 1] = data;
                    return 0;
                default: return -2;
            }
            graphContext[register / 4 + stage] = data;
            return 0;
        }
    }
}
