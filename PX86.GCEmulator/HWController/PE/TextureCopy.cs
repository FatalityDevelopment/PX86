using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class PE
    {
        public static int CopyTexture(uint command)
        {
            uint sourceFormat = RAM.GX_BP_REGS[0x43] & 7;
            uint format = ((command >> 4) & 7) | (command & 8);
            uint destination = (RAM.GX_BP_REGS[0x4B] << 5) & 0x03FFFFFF;
            uint stride = (RAM.GX_BP_REGS[0x4D] & 0x3FF) << 5;
            int left = (int)(RAM.GX_BP_REGS[0x49] & 1023);
            int top = (int)((RAM.GX_BP_REGS[0x49] >> 10) & 1023);
            int width = (int)(RAM.GX_BP_REGS[0x4A] & 1023) + 1;
            int height = (int)((RAM.GX_BP_REGS[0x4A] >> 10) & 1023) + 1;
            int scale = (command & 0x200) != 0 ? 2 : 1;
            int sampleShift = scale == 2 ? 2 : 0;

            // Copy formats describe tile encodings, not texture sampling modes.
            // R4: 8x8/32 bytes; byte formats: 8x4/32; halfword formats: 4x4/32;
            // RGBA8: 4x4/64, with separate 32-byte AR and GB planes per tile.
            int tileWidth, tileHeight, tileWords;
            switch (format)
            {
                case 0:
                    tileWidth = 8; tileHeight = 8; tileWords = 8;
                    break;
                case 1: case 2: case 7: case 8: case 9: case 10:
                    tileWidth = 8; tileHeight = 4; tileWords = 8;
                    break;
                case 3: case 4: case 5: case 11: case 12:
                    tileWidth = 4; tileHeight = 4; tileWords = 8;
                    break;
                case 6:
                    tileWidth = 4; tileHeight = 4; tileWords = 16;
                    break;
                default:
                    LastError = $"Unsupported EFB texture-copy format {format}.";
                    return Gekko.Gekko.HardwareUnavailable;
            }
            // A multisampled (anti-aliased) EFB holds one sample per pixel here.
            if (sourceFormat > 3)
            {
                LastError = "GX texture copy requires a color or depth EFB.";
                return Gekko.Gekko.HardwareUnavailable;
            }

            int columns = ((width - 1) / scale) / tileWidth + 1;
            int rows = ((height - 1) / scale) / tileHeight + 1;
            int rowWords = columns * tileWords;
            if (left + width > RAM.EFB_WIDTH || top + height > RAM.EFB_HEIGHT ||
                (ulong)destination + (ulong)(rows - 1) * stride + (uint)rowWords * 4 > RAM.SIZE_MAIN_RAM)
            {
                LastError = "GX texture copy exceeds its EFB rectangle or main-RAM destination.";
                return Gekko.Gekko.HardwareUnavailable;
            }

            if (HWController.gx == null)
            {
                LastError = "GameCube Vulkan texture copy is unavailable.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            int result = HWController.gx.CopyTexture(command, destination, stride, left, top, width, height,
                (int)format, scale, tileWidth, tileHeight, tileWords, columns, rows);
            if (result < 0)
            {
                LastError = HWController.gx.ErrorContext;
                return result;
            }
            // The GPU wrote completed EFB-copy DMA data to main RAM.
            // Stamp only the RAM rows actually written, not stride padding.
            uint rowBytes = (uint)rowWords * 4;
            if (stride == rowBytes)
            {
                uint bytes = rowBytes * (uint)rows;
                RAM.MarkGXMainRamWrite(destination, bytes);
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(destination, bytes, true);
                if (HWController.Gekko.runState->ReservationValid &&
                    HWController.Gekko.runState->ReservationAddress + 32 > destination &&
                    HWController.Gekko.runState->ReservationAddress < destination + bytes)
                    HWController.Gekko.runState->ClearReservation();
            }
            else
            {
                for (int row = 0; row < rows; row++)
                {
                    uint rowAddress = destination + (uint)row * stride;
                    RAM.MarkGXMainRamWrite(rowAddress, rowBytes);
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(rowAddress, rowBytes, true);
                    if (HWController.Gekko.runState->ReservationValid &&
                        HWController.Gekko.runState->ReservationAddress + 32 > rowAddress &&
                        HWController.Gekko.runState->ReservationAddress < rowAddress + rowBytes)
                        HWController.Gekko.runState->ClearReservation();
                }
            }
            HWController.gx.CompleteCopy();
            return 0;
        }
    }
}
