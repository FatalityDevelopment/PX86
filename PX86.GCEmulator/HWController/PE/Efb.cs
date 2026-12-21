using System.Numerics;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class PE
    {
        public static int ReadEfb(uint address, int bits, out uint value)
        {
            value = 0;
            uint x = (address >> 2) & 1023;
            uint y = (address >> 12) & 1023;
            uint pixelFormat = RAM.GX_BP_REGS[0x43] & 7;
            if (bits != 32 || (address & 0x800003) != 0 || x >= RAM.EFB_WIDTH || y >= RAM.EFB_HEIGHT || pixelFormat > 3)
            {
                LastError = $"Unsupported EFB read at 0x{address:X8}, {bits} bits.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            bool depth = (address & 0x400000) != 0;
            if (EfbReadReady && EfbReadAddress == address)
            {
                EfbReadReady = false;
                value = EfbReadValue;
            }
            else if (HWController.gx != null && (HWController.gx.EfbReadRequired ||
                ((RAM.HW_REGS[CP.STATUS_CONTROL] & 1) != 0 &&
                 (CP.ReadPosition != 32 || CP.ListRemaining != 0 ||
                  (RAM.HW_REGS[CP.FIFO_DISTANCE] != 0 &&
                   ((RAM.HW_REGS[CP.STATUS_CONTROL] & 2) == 0 ||
                    RAM.HW_REGS[CP.FIFO_READ] != RAM.HW_REGS[CP.FIFO_BREAKPOINT]))))))
            {
                EfbReadPending = true;
                EfbReadReady = false;
                EfbReadAddress = address;
                return Gekko.Gekko.HardwarePending;
            }
            else
                value = depth ? RAM.EFB_DEPTH[y * RAM.EFB_WIDTH + x] : RAM.EFB_COLOR[y * RAM.EFB_WIDTH + x];
            if (depth)
            {
                if (pixelFormat == 2)
                {
                    uint format = (RAM.GX_BP_REGS[0x43] >> 3) & 3;
                    if (format == 0)
                        value >>= 8;
                    else
                    {
                        // ZNEAR/ZMID/ZFAR store a leading-one exponent and
                        // 14/13/12 mantissa bits. The saturated exponent keeps
                        // the next bit rather than dropping an implicit zero.
                        int mantissaBits = 15 - (int)format;
                        int maximum = format == 1 ? 3 : format == 2 ? 7 : 12;
                        int exponent = BitOperations.LeadingZeroCount(~(value << 8));
                        bool saturated = exponent >= maximum;
                        exponent = Math.Min(exponent, maximum);
                        int shift = Math.Max(24 - exponent, mantissaBits) - mantissaBits - (saturated ? 0 : 1);
                        value = ((uint)exponent << mantissaBits) | ((value >> shift) & ((1u << mantissaBits) - 1));
                    }
                }
                return 0;
            }
            switch (pixelFormat)
            {
                case 0: case 3:
                    value |= 0xFF000000;
                    break;
                case 1:
                {
                    uint r = (value >> 18) & 63;
                    uint g = (value >> 12) & 63;
                    uint b = (value >> 6) & 63;
                    uint a = value & 63;
                    value = (a << 26) | (r << 18) | (g << 10) | (b << 2) |
                        ((a >> 4) << 24) | ((r >> 4) << 16) | ((g >> 4) << 8) | (b >> 4);
                    break;
                }
                case 2:
                {
                    uint r = (value >> 11) & 31;
                    uint g = (value >> 5) & 63;
                    uint b = value & 31;
                    value = 0xFF000000 | (r << 19) | (g << 10) | (b << 3) |
                        ((r >> 2) << 16) | ((g >> 4) << 8) | (b >> 2);
                    break;
                }
            }
            switch (RAM.HW_REGS[CONTROL] >> 16 & 3)
            {
                case 0: case 3: value &= 0x00FFFFFF; break;
                case 1: value |= 0xFF000000; break;
            }
            return 0;
        }

        public static int WriteEfb(uint address, int bits, uint value)
        {
            uint x = (address >> 2) & 1023;
            uint y = (address >> 12) & 1023;
            uint format = RAM.GX_BP_REGS[0x43] & 7;
            if (bits != 32 || (address & 0x800003) != 0 || x >= RAM.EFB_WIDTH || y >= RAM.EFB_HEIGHT || format > 3)
            {
                LastError = $"Unsupported EFB write at 0x{address:X8}, {bits} bits, format {format}.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            EfbReadReady = false;
            if (HWController.gx != null)
            {
                HWController.gx.QueueEfbWrite(CP.IssuedFifoBursts, (int)x, (int)y,
                    (address & 0x400000) != 0, format, value);
                return 0;
            }
            uint index = y * RAM.EFB_WIDTH + x;
            if ((address & 0x400000) != 0)
            {
                RAM.EFB_DEPTH[index] = value & 0xFFFFFF;
                return 0;
            }
            switch (format)
            {
                case 0: case 3:
                    value &= 0xFFFFFF;
                    break;
                case 1:
                    value = (value & 0xFC0000) | ((value & 0xFC00) << 2) | ((value & 0xFC) << 4) | (value >> 26);
                    break;
                case 2:
                    value = ((value >> 8) & 0xF800) | ((value >> 5) & 0x7E0) | ((value >> 3) & 31);
                    break;
            }
            RAM.EFB_COLOR[index] = value;
            return 0;
        }
    }
}
