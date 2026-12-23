using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        // DMAU (SPR 922) and DMAL (SPR 923) transfer between the lockable
        // 16 KiB data cache and main memory. A DMAL write with DMA_T set
        // starts the transfer; DMAL.DMA_LD selects the direction.
        public int ExecuteLockedCacheDMA()
        {
            uint lower = SPr[923];
            // A flush cancels any queued commands even when T is clear.
            // Transfers retire synchronously, so no old command remains.
            if ((lower & 1) != 0)
            {
                SPr[923] &= ~3u;
                return 0;
            }
            if ((lower & 2) == 0)
                return 0;
            if ((SPr[920] & 0x10000000) == 0)
            {
                SPr[923] &= ~2u;
                return 0;
            }

            uint upper = SPr[922];
            uint memoryAddress = upper & ~31u;
            uint cacheAddress = lower & ~31u;
            uint blocks = ((upper & 31) << 2) | ((lower >> 2) & 3);
            if (blocks == 0) blocks = 128;
            uint bytes = blocks * 32;
            bool load = (lower & 16) != 0;

            if ((ulong)memoryAddress + bytes > RAM.SIZE_MAIN_RAM)
            {
                LastError = $"Locked-cache DMA targets unavailable physical memory 0x{memoryAddress:X8} ({bytes} bytes).";
                return HardwareUnavailable;
            }

            uint cacheMask = RAM.SIZE_LOCKED_CACHE - 1;
            RAM.ResolveGpuWrites(memoryAddress, bytes);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(memoryAddress, bytes, !load);
            for (uint offset = 0; offset < bytes; offset += 4)
            {
                int mainIndex = (int)((memoryAddress + offset) >> 2);
                int cacheIndex = (int)(((cacheAddress + offset) & cacheMask) >> 2);
                if (load)
                {
                    RAM.LOCKED_CACHE[cacheIndex] = RAM.MAIN_RAM[mainIndex];
                }
                else
                {
                    RAM.MAIN_RAM[mainIndex] = RAM.LOCKED_CACHE[cacheIndex];
                }
            }

            if (load)
            {
                // DMA can overwrite executable locked-cache instructions,
                // including a range wrapped around the 16 KiB bank boundary.
                uint start = cacheAddress & cacheMask;
                uint first = System.Math.Min(bytes, RAM.SIZE_LOCKED_CACHE - start);
                JITx86_Gekko.InvalidateCodeWrite(4, start, first);
                if (first < bytes)
                    JITx86_Gekko.InvalidateCodeWrite(4, 0, bytes - first);
            }
            else RAM.MarkGXMainRamWrite(memoryAddress, bytes);
            if (!load && runState->ReservationValid &&
                runState->ReservationAddress >= memoryAddress &&
                (ulong)runState->ReservationAddress < (ulong)memoryAddress + bytes)
                runState->ClearReservation();

            // DMA is complete before the instruction retires; no host worker
            // or fabricated guest interrupt is involved in this transfer.
            SPr[923] &= ~2u;
            return 0;
        }
    }
}
