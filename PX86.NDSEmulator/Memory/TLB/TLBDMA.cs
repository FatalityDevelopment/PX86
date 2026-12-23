using PX86.NDSEmulator.HWController;
using System;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        // DMA uses the physical bus mapping, never the ARM9 private TCM overlays.
        public int DMA_Transfer(uint source, uint destination, int bytes, int sourceStep, int destinationStep, int count)
        {
            ref MapEntry src = ref dmaTable[source >> 12];
            ref MapEntry dst = ref dmaTable[destination >> 12];
            uint srcOffset = source - src.vBase;
            uint dstOffset = destination - dst.vBase;
            bool srcRAM = src.ramType == RAM_TYPE_CACHED || src.ramType == RAM_TYPE_ROM;
            bool dstRAM = dst.ramType == RAM_TYPE_CACHED;
            // Native bulk copy is confined to one mapped page on each side.
            if (srcRAM && dstRAM && sourceStep == bytes && destinationStep == bytes)
            {
                int units = Math.Min(count, Math.Min((int)(0x1000 - (source & 0xFFF)) / bytes, (int)(0x1000 - (destination & 0xFFF)) / bytes));
                int length = units * bytes;
                byte* s = src.mem8 + srcOffset;
                byte* d = dst.mem8 + dstOffset;
                // A forward overlapping transfer must not be converted into memmove.
                if (d <= s || d >= s + length)
                {
                    Buffer.MemoryCopy(s, d, length, length);
                    InvalidateDMARange(dst.region, dstOffset, length);
                    return units;
                }
            }
            // Non-contiguous addressing and device transfers are actual bus beats,
            // not a byte-copy loop. Device reads/writes retain their side effects.
            // Device sources can consume data on a read. Do not perform that
            // read until a GX write is guaranteed to have space.
            if (dst.ramType == RAM_TYPE_ARM9_HW && bytes == 4 &&
                (dstOffset is >= 0x400 and <= 0x470 or >= 0x480 and <= 0x4AC or
                    >= 0x4C0 and <= 0x4D0 or 0x500 or 0x504 or 0x540 or 0x580 or 0x5C0 or 0x5C4 or 0x5C8) &&
                (src.ramType is RAM_TYPE_ARM9_HW or RAM_TYPE_ARM7_HW) &&
                !ppu.geometry.DMAWriteReady(dstOffset)) return 0;
            uint value;
            int result;
            switch (src.ramType)
            {
                case RAM_TYPE_VIDEO: case RAM_TYPE_VIDEO_OVERLAP: case RAM_TYPE_VIDEO_FIXED:
                    value = ReadVideo(ref src, srcOffset, bytes * 8);
                    break;
                case RAM_TYPE_UNCONNECTED:
                    // No device responds. Use a zero bus value for undefined reads;
                    // do not read CPU-private TCM or treat this as an unsupported device.
                case RAM_TYPE_SLOT2_LOW:
                    value = 0;
                    break;
                case RAM_TYPE_SLOT2_HIGH:
                    value = bytes == 4 ? uint.MaxValue : 0xFFFFu;
                    break;
                case RAM_TYPE_SLOT2_ROM: case RAM_TYPE_SLOT2_ROM_SLOW:
                    value = ReadSlot2ROM(source, bytes * 8, src.ramType == RAM_TYPE_SLOT2_ROM_SLOW);
                    break;
                case RAM_TYPE_DBGWATCH:
                    value = WatchedDMARead(ref src, source, srcOffset, bytes);
                    break;
                case RAM_TYPE_CACHED: case RAM_TYPE_ROM:
                    value = bytes == 4 ? *(uint*)(src.mem8 + srcOffset) : *(ushort*)(src.mem8 + srcOffset);
                    break;
                case RAM_TYPE_ARM9_HW:
                    result = HW_Read_ARM9(srcOffset, src.mem8, bytes * 8, out value);
                    if (result < 0)
                    {
                        LastAccessAddress = source;
                        LastAccessWidth = bytes * 8;
                        LastAccessWrite = false;
                        LastAccessType = src.ramType;
                        return result;
                    }
                    break;
                case RAM_TYPE_ARM7_HW:
                    result = HW_Read_ARM7(srcOffset, src.mem8, bytes * 8, out value);
                    if (result < 0)
                    {
                        LastAccessAddress = source;
                        LastAccessWidth = bytes * 8;
                        LastAccessWrite = false;
                        LastAccessType = src.ramType;
                        return result;
                    }
                    break;
                default:
                    LastAccessAddress = source;
                    LastAccessWidth = bytes * 8;
                    LastAccessWrite = false;
                    LastAccessType = src.ramType;
                    return -2;
            }
            switch (dst.ramType)
            {
                case RAM_TYPE_ROM: case RAM_TYPE_UNCONNECTED:
                case RAM_TYPE_SLOT2_LOW: case RAM_TYPE_SLOT2_HIGH:
                case RAM_TYPE_SLOT2_ROM: case RAM_TYPE_SLOT2_ROM_SLOW:
                    break;
                case RAM_TYPE_VIDEO: case RAM_TYPE_VIDEO_OVERLAP: case RAM_TYPE_VIDEO_FIXED:
                    WriteVideo(ref dst, dstOffset, bytes * 8, value);
                    break;
                case RAM_TYPE_CACHED:
                    if (bytes == 4) *(uint*)(dst.mem8 + dstOffset) = value;
                    else *(ushort*)(dst.mem8 + dstOffset) = (ushort)value;
                    InvalidateDMARange(dst.region, dstOffset, bytes);
                    break;
                case RAM_TYPE_DBGWATCH:
                    WatchedDMAWrite(ref dst, destination, dstOffset, bytes, value);
                    break;
                case RAM_TYPE_ARM9_HW:
                    result = HW_Write_ARM9(dstOffset, dst.mem8, bytes * 8, value, true);
                    if (result == Geometry.BusWait) return 0;
                    if (result < 0)
                    {
                        LastAccessAddress = destination;
                        LastAccessWidth = bytes * 8;
                        LastAccessWrite = true;
                        LastAccessType = dst.ramType;
                        return result;
                    }
                    break;
                case RAM_TYPE_ARM7_HW:
                    result = HW_Write_ARM7(dstOffset, dst.mem8, bytes * 8, value);
                    if (result < 0)
                    {
                        LastAccessAddress = destination;
                        LastAccessWidth = bytes * 8;
                        LastAccessWrite = true;
                        LastAccessType = dst.ramType;
                        return result;
                    }
                    break;
                default:
                    LastAccessAddress = destination;
                    LastAccessWidth = bytes * 8;
                    LastAccessWrite = true;
                    LastAccessType = dst.ramType;
                    return -2;
            }
            return 1;
        }

        private void InvalidateDMARange(int region, uint offset, int length)
        {
            int first = (int)(offset & ~3u) >> 1;
            int entries = (((int)offset + length + 3) & ~3) / 2 - first;
            switch (region)
            {
                case MAIN_RAM: case SHARED_WRAM:
                    if (arm9.DecodedPages[region][offset >> 12])
                    {
                        new Span<ARM946ES.ICacheEntry>(arm9.RegionCaches[region] + first, entries).Clear();
                        new Span<ARM9.ARM9.XCacheEntry>(arm9.RegionXCaches[region] + first, entries).Clear();
                    }
                    if (arm7.DecodedPages[region][offset >> 12])
                    {
                        new Span<ARM7TDMI.ICacheEntry>(arm7.RegionCaches[region] + first, entries).Clear();
                        new Span<ARM7.ARM7.XCacheEntry>(arm7.RegionXCaches[region] + first, entries).Clear();
                    }
                    break;
                case ARM7_WRAM: case VRAM:
                    if (arm7.DecodedPages[region][offset >> 12])
                    {
                        new Span<ARM7TDMI.ICacheEntry>(arm7.RegionCaches[region] + first, entries).Clear();
                        new Span<ARM7.ARM7.XCacheEntry>(arm7.RegionXCaches[region] + first, entries).Clear();
                    }
                    break;
            }
        }
    }
}
