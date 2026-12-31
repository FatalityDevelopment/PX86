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
        // Native 8x8 tile origin. Only tiles that may touch a draw are dispatched.
        public uint TileStartX, TileStartY;
        // UINT_MAX means that the shader uses its original command scan.
        public uint BinBase, BinStride, BinTiles;
        // Bin word offset of this segment's TMEM event list (GPU.BuildTmemEventLists).
        public uint BinMode;
        // Optional per-enhanced-subtile command lists; native bins remain intact.
        // UINT_MAX selects the existing parent-tile replay path.
        public uint EnhancedBinBase, EnhancedBinTiles;
        // Where a sample is in the enhanced images: log2 of their width, and in bits 5 and up
        // log2 of the samples in a layer.
        public uint EnhancedShifts;
    }

    // Partitions decoded operations into segments, and assigns each draw the
    // TMEM version it samples. Within a segment a pixel belongs to one
    // tile-pass invocation, which needs every image the segment draws to keep
    // one layout wherever the images overlap; and the load pass runs ahead of
    // the tile pass, so a load must not read what its segment draws.
    public static unsafe class RDPSegments
    {
        // The tile pass's tile, in pixels (the shader's TILE_W x TILE_ROWS).
        public const uint TileWidth = 16, TileHeight = 8;

        // Tile pass variants: each compiles out the features no draw of its segments
        // uses (GPUShader.TileVariantDefines), so common segments run a shader that
        // holds far fewer registers. Every variant computes what the full shader does
        // for the draws it is given.
        public const int TileVariantFull = 0, TileVariantNoLod = 1, TileVariantNoDepth = 2,
            TileVariantNoTexture = 3, TileVariantNoTextureDepth = 4, TileVariants = 5;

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

        // Returns the segment count; segments, loads and variants hold one entry per
        // segment (loads: the segment needs the load pass; variants: its tile variant).
        public static int Build(DPC.DrawOperation* ops, int count, RDPSegment* segments, bool* segmentLoads,
            byte* segmentVariants)
        {
            Regions regions = default;
            int segmentCount = 0;
            int first = 0;
            uint firstTileX = uint.MaxValue, firstTileY = uint.MaxValue;
            uint endTileX = 0, endTileY = 0;
            bool loads = false;
            uint versions = 0, version = 0;
            bool newVersion = true;
            // The tile shader's per-draw feature tests (drawOp), over every non-load
            // operation of the segment.
            bool usesTexture = false, usesDepth = false, usesLod = false;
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
                    else if (op.Width != 0 && op.Size is 1 or 2 or 3)
                    {
                        draw = true;
                        bpp = op.Size == 1 ? 1u : op.Size == 2 ? 2u : 4u;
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
                    bool hasTiles = firstTileX != uint.MaxValue && firstTileY != uint.MaxValue;
                    segments[segmentCount] = new RDPSegment
                    {
                        First = (uint)first, End = (uint)i,
                        TileStartX = hasTiles ? firstTileX : 0,
                        TileStartY = hasTiles ? firstTileY : 0,
                        TilesX = hasTiles ? endTileX - firstTileX : 0,
                        TilesY = hasTiles ? endTileY - firstTileY : 0
                    };
                    segmentLoads[segmentCount] = loads;
                    segmentVariants[segmentCount] = (byte)(!usesTexture ?
                        (usesDepth ? TileVariantNoTexture : TileVariantNoTextureDepth) :
                        !usesDepth ? TileVariantNoDepth : !usesLod ? TileVariantNoLod : TileVariantFull);
                    usesTexture = usesDepth = usesLod = false;
                    segmentCount++;
                    first = i;
                    firstTileX = firstTileY = uint.MaxValue;
                    endTileX = endTileY = 0;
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
                bool rectangle = op.Opcode is 0x24 or 0x25 or 0x36;
                usesTexture |= op.Opcode is 0x24 or 0x25 || (!rectangle && (op.Opcode & 2u) != 0);
                usesDepth |= (!rectangle && (op.Opcode & 1u) != 0) || (op.OtherModesLow & 4u) != 0;
                usesLod |= (op.DrawFlags & 10u) != 0;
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
                // The shader checks per-operation bounds, including one extra
                // horizontal sample for native 16-bit framebuffer word ownership.
                // Retain the preceding tile and the odd-width final tile (whose
                // word may straddle rows) so this reduces work, not coverage.
                uint right = Math.Min(Math.Min(op.Right, op.Width), 1024u);
                uint bottomBound = Math.Min(op.Bottom, 1024u);
                if (op.Right > op.Left && bottomBound > op.Top)
                {
                    uint startX = op.Left > TileWidth ? (op.Left - TileWidth) / TileWidth : 0;
                    uint startY = op.Top > TileHeight ? (op.Top - TileHeight) / TileHeight : 0;
                    uint endX = (right + TileWidth - 1) / TileWidth;
                    uint endY = (bottomBound + TileHeight - 1) / TileHeight;
                    if ((op.Width & 1u) != 0 && op.Left == 0)
                        endX = Math.Max(endX, (Math.Min(op.Width, 1024u) + TileWidth - 1) / TileWidth);
                    if (startX < endX && startY < endY)
                    {
                        firstTileX = Math.Min(firstTileX, startX);
                        firstTileY = Math.Min(firstTileY, startY);
                        endTileX = Math.Max(endTileX, endX);
                        endTileY = Math.Max(endTileY, endY);
                    }
                }
            }
            return segmentCount;
        }
    }
}
