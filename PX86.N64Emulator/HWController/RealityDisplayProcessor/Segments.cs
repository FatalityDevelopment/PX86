using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    // One run of operations the RDP passes execute with one load-pass and one
    // tile-pass dispatch.
    [StructLayout(LayoutKind.Sequential)]
    public struct RDPSegment
    {
        public uint First, End, TilesX, TilesY;
    }

    // Partitions decoded operations into segments, and assigns each draw the
    // TMEM version it samples. Within a segment a pixel belongs to one
    // tile-pass invocation, which needs every image the segment draws to keep
    // one layout wherever the images overlap; and the load pass runs ahead of
    // the tile pass, so a load must not read what its segment draws.
    public static unsafe class RDPSegments
    {
        // The tile pass's tile, in pixels (the shader's TILE_W x TILE_ROWS).
        public const uint TileWidth = 8, TileHeight = 8;

        // The color and depth images a segment draws, by layout and extent.
        private unsafe struct Regions
        {
            public const int Maximum = 8;
            public fixed uint Base[Maximum], Width[Maximum], Bpp[Maximum], Start[Maximum], End[Maximum];
            public int Count;

            public bool Conflict(uint address, uint stride, uint bpp, uint start, uint end)
            {
                for (int r = 0; r < Count; r++)
                {
                    if (start < End[r] && Start[r] < end &&
                        (Base[r] != address || Width[r] != stride || Bpp[r] != bpp))
                        return true;
                }
                return false;
            }

            public bool Overlap(uint start, uint end)
            {
                for (int r = 0; r < Count; r++)
                {
                    if (start < End[r] && Start[r] < end)
                        return true;
                }
                return false;
            }

            public void Add(uint address, uint stride, uint bpp, uint start, uint end)
            {
                for (int r = 0; r < Count; r++)
                {
                    if (Base[r] != address || Width[r] != stride || Bpp[r] != bpp)
                        continue;
                    Start[r] = Math.Min(Start[r], start);
                    End[r] = Math.Max(End[r], end);
                    return;
                }
                Base[Count] = address;
                Width[Count] = stride;
                Bpp[Count] = bpp;
                Start[Count] = start;
                End[Count] = end;
                Count++;
            }
        }

        // Returns the segment count; segments and loads hold one entry per segment
        // (loads: the segment needs the load pass).
        public static int Build(DPC.DrawOperation* ops, int count, RDPSegment* segments, bool* segmentLoads)
        {
            Regions regions = default;
            int segmentCount = 0;
            int first = 0;
            uint tilesX = 0, tilesY = 0;
            bool loads = false;
            uint versions = 0, version = 0;
            bool newVersion = true;
            for (int i = 0; i <= count; i++)
            {
                bool split = i == count;
                ref DPC.DrawOperation op = ref ops[i == count ? 0 : i];
                uint colorStart = 0, colorEnd = 0, depthStart = 0, depthEnd = 0, bpp = 0;
                bool draw = false, depth = false;
                if (!split)
                {
                    op.TmemWrite = 0;
                    op.TmemVersion = version;
                    if (op.Kind == DPC.OperationLoad)
                    {
                        uint bits = 4u << (int)op.TextureSize;
                        uint stride = (op.TextureWidth * bits + 7) >> 3;
                        uint columns = op.Opcode == 0x33 ? op.Right - op.Left + 1 : ((op.Right - op.Left) >> 2) + 1;
                        uint rows = op.Opcode == 0x34 ? ((op.Bottom - op.Top) >> 2) + 1 : 1;
                        uint sourceT = op.Opcode == 0x33 ? op.Top : op.Top >> 2;
                        uint sourceS = op.Opcode == 0x33 ? op.Left : op.Left >> 2;
                        ulong start = op.TextureAddress + (ulong)sourceT * stride;
                        ulong end = start + (ulong)rows * stride + (((ulong)(sourceS + columns) * Math.Max(bits, 16u)) >> 3) + 16;
                        split = regions.Overlap((uint)Math.Min(start, RAM.RDRAMSize), (uint)Math.Min(end, RAM.RDRAMSize));
                    }
                    else if (op.Width != 0 && (op.Size == 2 || op.Size == 3))
                    {
                        draw = true;
                        bpp = op.Size == 2 ? 2u : 4u;
                        uint bottom = Math.Min(op.Bottom, 1025u);
                        colorStart = op.Address + Math.Min(op.Top, bottom) * op.Width * bpp;
                        colorEnd = op.Address + (bottom * op.Width + 1) * bpp;
                        depth = (op.OtherModesLow & 0x30u) != 0 && op.Depth != 0 && ((op.OtherModesHigh >> 20) & 3u) < 2;
                        depthStart = op.Depth + Math.Min(op.Top, bottom) * op.Width * 2;
                        depthEnd = op.Depth + (bottom * op.Width + 1) * 2;
                        split = regions.Count > Regions.Maximum - 2 ||
                            regions.Conflict(op.Address, op.Width, bpp, colorStart, colorEnd) ||
                            (depth && regions.Conflict(op.Depth, op.Width, 2, depthStart, depthEnd));
                    }
                }
                if (split && i > first)
                {
                    segments[segmentCount] = new RDPSegment { First = (uint)first, End = (uint)i, TilesX = tilesX, TilesY = tilesY };
                    segmentLoads[segmentCount] = loads;
                    segmentCount++;
                    first = i;
                    tilesX = tilesY = 0;
                    loads = false;
                    regions.Count = 0;
                }
                if (i == count)
                    break;
                if (op.Kind == DPC.OperationLoad)
                {
                    loads = true;
                    newVersion = true;
                    continue;
                }
                if (!draw)
                    continue;
                regions.Add(op.Address, op.Width, bpp, colorStart, colorEnd);
                if (depth)
                    regions.Add(op.Depth, op.Width, 2, depthStart, depthEnd);
                // Only textured draws sample TMEM.
                bool textured = op.Opcode is 0x24 or 0x25 || (op.Kind == DPC.OperationTriangle && (op.Opcode & 2u) != 0);
                if (newVersion && textured)
                {
                    // The first textured draw after loads stores the TMEM it samples.
                    version = versions++;
                    op.TmemVersion = version;
                    op.TmemWrite = 1;
                    newVersion = false;
                    loads = true;
                }
                tilesX = Math.Max(tilesX, (Math.Min(op.Width, 1024u) + TileWidth - 1) / TileWidth);
                tilesY = Math.Max(tilesY, (Math.Min(op.Bottom, 1024u) + TileHeight - 1) / TileHeight);
            }
            return segmentCount;
        }
    }
}
