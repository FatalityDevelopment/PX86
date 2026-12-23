using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class AI
    {
        public long RunX(long cycles)
        {
            // AI_CONTROL bit 0 gates DMA consumption, including completion IRQs.
            // Queued buffers and their elapsed time must stay unchanged while disabled.
            if (cycles <= 0 || (control & 1) == 0 || (status & 0x40000000) == 0)
                return 0;
            // A zero-length buffer completes at once.
            if (activeLength == 0)
            {
                status &= ~0x40000000u;
                return cycles;
            }

            long remainingCycles = cycles;
            while (remainingCycles > 0 && (status & 0x40000000) != 0)
            {
                long advance = Math.Min(remainingCycles, activeCycles);
                activeCycles -= advance;
                remainingCycles -= advance;

                if (Output != null)
                {
                    // Samples the DAC has taken so far: the elapsed share of the buffer's
                    // duration (fixed at its start), never past its end.
                    uint ready = (uint)((long)(activeLength / 4) * (activeDuration - activeCycles) / activeDuration);
                    if (Debugger.MemoryWatches.Active && ready > activeSamplesOutput)
                        Debugger.MemoryWatches.DeviceAccess(activeAddress + activeSamplesOutput * 4, (ready - activeSamplesOutput) * 4, false);
                    for (uint sample = activeSamplesOutput; sample < ready; sample++)
                    {
                        // The DMA address is 24 bits; past the installed RDRAM it reads
                        // no memory (silence), as the hardware does.
                        uint address = (activeAddress + sample * 4) & 0x00ffffffu;
                        if (address + 4 > RAM.InstalledRDRAMSize)
                        {
                            Output(0, 0);
                            continue;
                        }
                        byte* memory = RAM.RDRAMPtr;
                        short left = (short)((memory[(address + 0) ^ 3] << 8) | memory[(address + 1) ^ 3]);
                        short right = (short)((memory[(address + 2) ^ 3] << 8) | memory[(address + 3) ^ 3]);
                        Output(left, right);
                    }
                    activeSamplesOutput = ready;
                }

                if (activeCycles != 0)
                    break;

                mi.Pending |= MI.AI;
                if ((status & 0x80000000) == 0)
                {
                    status &= ~0x40000000u;
                    activeLength = 0;
                    activeCycles = 0;
                    activeDuration = 0;
                }
                else
                {
                    activeLength = queuedLength;
                    activeAddress = queuedAddress;
                    activeSamplesOutput = 0;
                    activeCycles = queuedCycles;
                    activeDuration = queuedCycles;
                    queuedLength = 0;
                    queuedCycles = 0;
                    status &= ~0x80000000u;
                }
            }
            return cycles;
        }
    }
}
