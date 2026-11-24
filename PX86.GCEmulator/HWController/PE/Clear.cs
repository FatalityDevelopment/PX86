using System;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class PE
    {
        public static int ClearEfb()
        {
            uint format = RAM.GX_BP_REGS[0x43] & 7;
            if (format > 3)
            {
                LastError = $"Unsupported EFB clear format {format}.";
                return Gekko.Gekko.HardwareUnavailable;
            }

            int left = (int)(RAM.GX_BP_REGS[0x49] & 1023);
            int top = (int)((RAM.GX_BP_REGS[0x49] >> 10) & 1023);
            int right = Math.Min(left + (int)(RAM.GX_BP_REGS[0x4A] & 1023) + 1, RAM.EFB_WIDTH);
            int bottom = Math.Min(top + (int)((RAM.GX_BP_REGS[0x4A] >> 10) & 1023) + 1, RAM.EFB_HEIGHT);
            uint color = ((RAM.GX_BP_REGS[0x4F] & 0xFFFF) << 16) | (RAM.GX_BP_REGS[0x50] & 0xFFFF);
            uint depth = RAM.GX_BP_REGS[0x51] & 0xFFFFFF;
            uint mask = (RAM.GX_BP_REGS[0x41] & 8) != 0 ? 0xFFFFFFu : 0;
            bool writeDepth = (RAM.GX_BP_REGS[0x40] & 16) != 0;
            bool writeRgb = mask != 0;
            bool writeAlpha = format == 1 && (RAM.GX_BP_REGS[0x41] & 16) != 0;

            if (HWController.gx == null)
            {
                LastError = "GameCube Vulkan EFB clear is unavailable.";
                return Gekko.Gekko.HardwareUnavailable;
            }

            int result = HWController.gx.ClearEfb(format, color, depth, writeRgb, writeAlpha,
                writeDepth, left, top, right, bottom);
            if (result < 0)
            {
                LastError = HWController.gx.ErrorContext;
                return result;
            }
            return 0;
        }
    }
}
