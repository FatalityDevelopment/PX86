namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        private struct Surface2D
        {
            internal uint SourceDMA, DestinationDMA, Format, Pitch, SourceOffset, DestinationOffset;
            internal bool SourceBound, DestinationBound;
        }
        private struct ImageBlit
        {
            internal uint Surface, Operation, SourcePoint, DestinationPoint;
            internal bool SurfaceBound;
        }
        private readonly Surface2D[] surfaces2D = new Surface2D[0x10000];
        private readonly ImageBlit[] imageBlits = new ImageBlit[0x10000];
        private readonly uint[] graphBeta = new uint[32];
        // Object bindings belong to the blit object, not its channel or subchannel.
        // Missing entries represent the NULL context.
        private readonly Dictionary<uint, uint> blitContexts = new();
        private readonly Dictionary<uint, uint> patternRegisters = new();

        private static bool PatternRegister(uint method) => (method & 3) == 0 &&
            (method is >= 0x300 and <= 0x31C or >= 0x400 and <= 0x43C or
                >= 0x500 and <= 0x57C or >= 0x600 and <= 0x67C or >= 0x700 and <= 0x7FC);

        private int PatternMethod(uint instance, uint method, uint data)
        {
            if (!PatternRegister(method)) return -2;
            patternRegisters[((instance >> 4) << 9) | (method >> 2)] = data;
            if (method == 0x310) graphContext[0xB10 / 4] = data;
            return 0;
        }

        private void ResetBlit()
        {
            Array.Clear(surfaces2D);
            Array.Clear(imageBlits);
            Array.Clear(graphBeta);
            blitContexts.Clear();
            patternRegisters.Clear();
        }

        private int Surface2DMethod(uint instance, uint method, uint data, uint channel)
        {
            ref Surface2D surface = ref surfaces2D[instance >> 4];
            switch (method)
            {
                case 0x184:
                    if (BindSurfaceDMA(data, channel, out uint source) < 0) return -2;
                    surface.SourceDMA = source; surface.SourceBound = true; return 0;
                case 0x188:
                    if (BindSurfaceDMA(data, channel, out uint destination) < 0) return -2;
                    surface.DestinationDMA = destination; surface.DestinationBound = true; return 0;
                case 0x300: surface.Format = data; return 0;
                case 0x304: surface.Pitch = data; return 0;
                case 0x308: surface.SourceOffset = data & 0x07FFFFFF; return 0;
                case 0x30C: surface.DestinationOffset = data & 0x07FFFFFF; return 0;
                default: return -2;
            }
        }

        private int ImageBlitMethod(uint instance, uint method, uint data, uint channel)
        {
            ref ImageBlit blit = ref imageBlits[instance >> 4];
            switch (method)
            {
                case 0x184: case 0x188: case 0x18C: case 0x190: case 0x194: case 0x198:
                    if (!LookupObject(data, channel, out uint binding) || (binding & 0x30000) != 0x10000) return -2;
                    uint target = (binding & 0xFFFF) << 4;
                    uint type = pramin[target / 4] & 255;
                    uint expected = method switch { 0x184 => 0x57u, 0x188 => 0x19u, 0x18C => 0x44u, 0x190 => 0x43u, 0x194 => 0x12u, _ => 0x72u };
                    uint key = (instance >> 1) + (method - 0x184) / 4;
                    if (type == 0x30) { blitContexts.Remove(key); return 0; }
                    if (type != expected) return -2;
                    blitContexts[key] = target;
                    return 0;
                case 0x19C:
                    if (!LookupObject(data, channel, out uint context) || (context & 0x30000) != 0x10000) return -2;
                    uint surface = (context & 0xFFFF) << 4;
                    if ((pramin[surface / 4] & 255) != 0x62) return -2;
                    blit.Surface = surface; blit.SurfaceBound = true; return 0;
                case 0x2FC: blit.Operation = data; return 0;
                case 0x300: blit.SourcePoint = data; return 0;
                case 0x304: blit.DestinationPoint = data; return 0;
                case 0x308: return Blit(instance, in blit, data, channel);
                default: return -2;
            }
        }

        private int Blit(uint instance, in ImageBlit blit, uint size, uint channel)
        {
            uint width = size & 0xFFFF, height = size >> 16;
            if (width == 0 || height == 0) return 0;
            if (surfaceTransferCount == surfaceTransfers.Length) return 1;
            if (!blit.SurfaceBound || blit.Operation is not (2 or 3)) return -2;
            // SRCCOPY ignores chroma/ROP/pattern; BLEND_AND can use chroma.
            // Do not silently execute an unimplemented clip or chroma operation.
            uint key = instance >> 1;
            if (blitContexts.ContainsKey(key + 1) || (blit.Operation == 2 && blitContexts.ContainsKey(key))) return -2;
            ref Surface2D surface = ref surfaces2D[blit.Surface >> 4];
            if (!surface.SourceBound || !surface.DestinationBound) return -2;
            uint bytes = surface.Format switch { 1 => 1u, 4 => 2u, 6 or 7 or 10 or 11 => 4u, _ => 0u };
            if (bytes == 0 || (blit.Operation == 2 && bytes != 4)) return -2;
            uint sourcePitch = surface.Pitch & 0xFFFF, destinationPitch = surface.Pitch >> 16;
            uint sx = blit.SourcePoint & 0xFFFF, sy = blit.SourcePoint >> 16;
            uint dx = blit.DestinationPoint & 0xFFFF, dy = blit.DestinationPoint >> 16;
            if (sourcePitch == 0 || destinationPitch == 0 || sx >= sourcePitch / bytes || dx >= destinationPitch / bytes) return -2;
            width = Math.Min(width, Math.Min(sourcePitch / bytes - sx, destinationPitch / bytes - dx));
            if (width == 0) return 0;
            if ((ulong)width * height > 0x1000000UL) return -2;
            if (BuildSurface(surface.SourceDMA, surface.SourceOffset, sourcePitch, bytes, 0, 0, sx, sy, width, height, false, out Surface source) < 0 ||
                BuildSurface(surface.DestinationDMA, surface.DestinationOffset, destinationPitch, bytes, 0, 0, dx, dy, width, height, true, out Surface destination) < 0) return -2;
            uint forcedMask = surface.Format is 6 or 7 ? 0xFF000000u : 0;
            uint forcedValue = surface.Format == 7 ? 0xFF000000u : 0;
            EnqueueSurfaceTransfer(new SurfaceTransfer
            {
                Operation = blit.Operation == 2 ? 3u : 1u,
                Width = width, Height = height, Mask = forcedMask, Value = forcedValue,
                Alpha = graphBeta[channel], Source = source, Destination = destination
            });
            return 0;
        }

        private int BetaMethod(uint method, uint data, uint channel)
        {
            if (method != 0x300) return -2;
            graphBeta[channel] = (data & 0x80000000) != 0 ? 0 : (data >> 16) & 0x7F80;
            return 0;
        }
    }
}
