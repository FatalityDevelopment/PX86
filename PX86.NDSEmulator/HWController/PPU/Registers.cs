using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public static int ReadRegister(uint address, byte* registers, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0x60: value = *(ushort*)(registers + 0x60); return 0;
                case 0x64: value = *(uint*)(registers + 0x64); return 0;
                case 0x68: return 0; // Write-only FIFO port.
                case >= 0x330 and <= 0x340:
                case >= 0x350 and <= 0x3BC:
                case 0x610: return 0; // Rendering parameters are write-only.
            }
            switch (address & 0xFFF)
            {
                case 0x00: case 0x08: case 0x0C:
                case 0x48: case 0x50: case 0x54: case 0x6C:
                    value = *(uint*)(registers + address);
                    return 0;
                // Scroll, affine, window bounds and mosaic are write-only.
                case >= 0x10 and <= 0x44: case 0x4C:
                    return 0;
                default: return -2;
            }
        }

        public int WriteRegister(uint address, byte* registers, uint data, uint mask)
        {
            uint writable;
            switch (address)
            {
                case 0x60:
                    // Bits 12/13 are sticky error flags, acknowledged by writing one.
                    uint old = *(ushort*)(registers + 0x60);
                    uint control = mask & 0x4FFF;
                    *(ushort*)(registers + 0x60) = (ushort)(((old & ~control) | (data & control)) & ~(data & mask & 0x3000));
                    return 0;
                case 0x64:
                    uint captureMask = mask & 0xEF3F1F1F;
                    uint capture = (*(uint*)(registers + 0x64) & ~captureMask) | (data & captureMask);
                    *(uint*)(registers + 0x64) = capture;
                    return 0;
                case >= 0x330 and <= 0x33C: writable = 0x7FFF7FFF; break;
                case 0x340: writable = 0x1F; break;
                case 0x350: writable = 0x3F1FFFFF; break;
                case 0x354: writable = 0xFFFF7FFF; break;
                case 0x358: writable = 0x001F7FFF; break;
                case 0x35C: writable = 0x7FFF; break;
                case >= 0x360 and <= 0x37C: writable = 0x7F7F7F7F; break;
                case >= 0x380 and <= 0x3BC: writable = 0x7FFF7FFF; break;
                case 0x610: writable = 0x7FFF; break;
                default: writable = 0; break;
            }
            if (writable != 0)
            {
                mask &= writable;
                uint* target = (uint*)(registers + address);
                *target = (*target & ~mask) | (data & mask);
                return 0;
            }
            switch (address & 0xFFF)
            {
                case 0x00: writable = address < 0x1000 ? 0xFFFFFFFFu : 0xC0F1FFF7u; break;
                case 0x08: case 0x0C: writable = 0xFFFFFFFFu; break;
                case 0x10: case 0x14: case 0x18: case 0x1C: writable = 0x01FF01FF; break;
                case 0x20: case 0x24: case 0x30: case 0x34: writable = 0xFFFFFFFFu; break;
                case 0x28: case 0x2C: case 0x38: case 0x3C: writable = 0x0FFFFFFF; break;
                case 0x40: case 0x44: writable = 0xFFFFFFFFu; break;
                case 0x48: writable = 0x3F3F3F3F; break;
                case 0x4C: writable = 0xFFFF; break;
                case 0x50: writable = 0x1F1F3FFF; break;
                case 0x54: writable = 0x1F; break;
                case 0x6C: writable = 0xC01F; break;
                default: return -2;
            }
            mask &= writable;
            uint* register = (uint*)(registers + address);
            *register = (*register & ~mask) | (data & mask);
            // Each write to BG2/3X/Y immediately reloads the internal reference.
            // Even a write of the same value reloads the running scanline origin.
            int offset = (int)(address & 0xFFF);
            if (mask != 0 && offset is 0x28 or 0x2C or 0x38 or 0x3C)
            {
                int index = (int)(address >> 12) * 4 + ((offset - 0x28) >> 4) * 2 + ((offset >> 2) & 1);
                affineMosaicReference[index] = affineReference[index] = Sign28((int)*register);
            }
            return 0;
        }
    }
}
