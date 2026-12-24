using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class PE
    {
        public static int CopyDisplay(uint command)
        {
            uint format = RAM.GX_BP_REGS[0x43] & 7;
            uint destination = (RAM.GX_BP_REGS[0x4B] << 5) & 0x03FFFFFF;
            uint stride = (RAM.GX_BP_REGS[0x4D] & 0x3FF) << 5;
            int left = (int)(RAM.GX_BP_REGS[0x49] & 1023);
            int top = (int)((RAM.GX_BP_REGS[0x49] >> 10) & 1023);
            int width = (int)(RAM.GX_BP_REGS[0x4A] & 1023) + 1;
            int height = (int)((RAM.GX_BP_REGS[0x4A] >> 10) & 1023) + 1;

            if ((command & 0x4000) == 0)
            {
                LastError = "GX EFB-to-texture transfer is not implemented.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            // A multisampled (anti-aliased) EFB holds one sample per pixel here.
            if (format > 2 || (command & 0x3000) != 0 || RAM.GX_BP_REGS[0x4E] != 256)
            {
                LastError = "GX scaled, interlaced or depth display copy is not implemented.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            if ((width & 15) != 0 || left + width > RAM.EFB_WIDTH || top + height > RAM.EFB_HEIGHT ||
                (ulong)destination + (ulong)(height - 1) * stride + (uint)width * 2 > RAM.SIZE_MAIN_RAM)
            {
                LastError = "GX display copy has an unsupported rectangle or main-RAM destination.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            if (HWController.gx == null)
            {
                LastError = "GameCube Vulkan display copy is unavailable.";
                return Gekko.Gekko.HardwareUnavailable;
            }

            int result = HWController.gx.CopyDisplay(command, destination, stride, left, top, width, height);
            if (result < 0)
            {
                LastError = HWController.gx.ErrorContext;
                return result;
            }
            uint rowBytes = (uint)width * 2;
            if (stride == rowBytes)
            {
                // One contiguous DMA write, one exact physical-code invalidation.
                // It does not cover padding or any unrelated RAM words.
                uint bytes = rowBytes * (uint)height;
                RAM.MarkGXMainRamWrite(destination, bytes);
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(destination, bytes, true);
                if (HWController.Gekko.runState->ReservationValid &&
                    HWController.Gekko.runState->ReservationAddress + 32 > destination &&
                    HWController.Gekko.runState->ReservationAddress < destination + bytes)
                    HWController.Gekko.runState->ClearReservation();
            }
            else
            {
                for (int row = 0; row < height; row++)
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
            TextureSourceRevision++;
            BoundingBoxEnabled = 0;
            return 0;
        }
    }
}
