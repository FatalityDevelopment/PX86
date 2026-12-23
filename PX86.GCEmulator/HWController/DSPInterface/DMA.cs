using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DSPInterface
    {
        public static int TransferARAM()
        {
            if (ARAMRemainingCycles != 0)
            {
                HWController.Gekko.LastError = "Restarting an active ARAM DMA is not implemented.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            uint main = RAM.HW_REGS[AR_MAIN_ADDRESS] & 0x03FFFFE0;
            uint aram = RAM.HW_REGS[AR_ARAM_ADDRESS] & 0x03FFFFE0;
            uint count = RAM.HW_REGS[AR_COUNT] & 0x03FFFFE0;
            // Main RAM must back the full transfer. The ARAM bus also exposes
            // the HSP expansion port, which has no device connected.
            if ((ulong)main + count > RAM.SIZE_MAIN_RAM)
            {
                HWController.Gekko.LastError = "ARAM DMA addresses an unimplemented memory bank.";
                return Gekko.Gekko.HardwareUnavailable;
            }

            ARAMMainAddress = main;
            ARAMAddress = aram;
            ARAMCount = count;
            ARAMDirection = RAM.HW_REGS[AR_COUNT] & 0x80000000;
            ARAMMode = RAM.HW_REGS[AR_INFO] & 15;
            if (count != 0)
            {
                // Measured ARAM throughput: 246 Gekko cycles per 32-byte burst.
                // Source data is consumed at the burst deadline, not at setup.
                ARAMRemainingCycles = 246;
                RAM.HW_REGS[CONTROL] |= 0x200;
                return 0;
            }

            RAM.HW_REGS[CONTROL] = (RAM.HW_REGS[CONTROL] & ~0x200u) | 0x20;
            uint control = RAM.HW_REGS[CONTROL];
            if (((control >> 1) & control & 0xA8) != 0)
                PI.SetInterrupt(PI.IRQ.DSP);
            else
                PI.ClearInterrupt(PI.IRQ.DSP);
            return 0;
        }

        public static void Advance(ulong cycles)
        {
            while (ARAMRemainingCycles != 0)
            {
                if (cycles < ARAMRemainingCycles)
                {
                    ARAMRemainingCycles -= cycles;
                    return;
                }
                cycles -= ARAMRemainingCycles;

                switch (ARAMAddress >> 24)
                {
                    case 0:
                        int main = (int)(ARAMMainAddress >> 2);
                        int aram = (int)(ARAMAddress >> 2);
                        RAM.ResolveGpuWrites(ARAMMainAddress, 32);
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(ARAMMainAddress, 32, ARAMDirection != 0);
                        if (ARAMDirection != 0)
                        {
                            new ReadOnlySpan<uint>(RAM.ARAM + aram, 8).CopyTo(new Span<uint>(RAM.MAIN_RAM + main, 8));
                            RAM.MarkGXMainRamWrite(ARAMMainAddress, 32);
                            if (HWController.Gekko.runState->ReservationValid &&
                                HWController.Gekko.runState->ReservationAddress == ARAMMainAddress)
                                HWController.Gekko.runState->ClearReservation();
                        }
                        else
                        {
                            new ReadOnlySpan<uint>(RAM.MAIN_RAM + main, 8).CopyTo(new Span<uint>(RAM.ARAM + aram, 8));
                            // AR_INFO mode 4 mirrors the lower 4 MiB into the
                            // next 4 MiB bank; other addresses stay independent.
                            if (ARAMMode == 4 && ARAMAddress < 0x400000)
                                new ReadOnlySpan<uint>(RAM.MAIN_RAM + main, 8).CopyTo(new Span<uint>(RAM.ARAM + aram + 0x400000 / 4, 8));
                        }
                        break;
                    case 1:
                    case 2:
                    case 3:
                        // Empty HSP: neither direction changes memory. The
                        // burst still advances and completes normally.
                        break;
                }

                ARAMMainAddress += 32;
                ARAMAddress = (ARAMAddress + 32) & 0x03FFFFE0;
                ARAMCount -= 32;
                RAM.HW_REGS[AR_MAIN_ADDRESS] = ARAMMainAddress;
                RAM.HW_REGS[AR_ARAM_ADDRESS] = ARAMAddress;
                RAM.HW_REGS[AR_COUNT] = ARAMDirection | ARAMCount;
                if (ARAMCount != 0)
                {
                    ARAMRemainingCycles = 246;
                    continue;
                }

                ARAMRemainingCycles = 0;
                RAM.HW_REGS[CONTROL] = (RAM.HW_REGS[CONTROL] & ~0x200u) | 0x20;
                uint control = RAM.HW_REGS[CONTROL];
                if (((control >> 1) & control & 0xA8) != 0)
                    PI.SetInterrupt(PI.IRQ.DSP);
                else
                    PI.ClearInterrupt(PI.IRQ.DSP);
            }
        }

        public static int TransferDSP()
        {
            if (RAM.DSP_HW_REGS[AMDM] != 0)
            {
                RAM.DSP_HW_REGS[DSBL] = 0;
                return 0;
            }
            uint main = ((uint)RAM.DSP_HW_REGS[DSMAH] << 16) | RAM.DSP_HW_REGS[DSMAL];
            uint address = RAM.DSP_HW_REGS[DSPA];
            uint count = RAM.DSP_HW_REGS[DSBL] & 0xFFFCu;
            ushort control = RAM.DSP_HW_REGS[DSCR];
            bool instruction = (control & 2) != 0;
            bool toMain = (control & 1) != 0;
            ushort[] backing = instruction ? RAM.DSP_IRAM : RAM.DSP_DRAM;
            if ((ulong)main + count > RAM.SIZE_MAIN_RAM || address + count / 2 > backing.Length)
            {
                HWController.Dsp.LastError = "DSP DMA addresses an unimplemented memory bank.";
                return DSP.DSP.HardwareUnavailable;
            }

            RAM.DSP_HW_REGS[DSCR] |= 4;
            RAM.ResolveGpuWrites(main, count);
            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(main, count, toMain);
            // Instruction-RAM DMA overwrites physical DSP instruction words.
            // Only words whose value changes invalidate their compiled heads:
            // games re-upload the same microcode, and a block compiled from
            // unchanged words still matches instruction RAM exactly. DSP
            // data-RAM transfers never touch the instruction cache.
            int changedFirst = -1, changedLast = -1;
            for (uint offset = 0; offset < count; offset += 2)
            {
                uint byteAddress = main + offset;
                int index = (int)(byteAddress >> 2);
                int shift = (byteAddress & 2) == 0 ? 16 : 0;
                int dspIndex = (int)(address + offset / 2);
                if (toMain)
                {
                    uint mask = 0xFFFFu << shift;
                    RAM.MAIN_RAM[index] = (RAM.MAIN_RAM[index] & ~mask) | ((uint)backing[dspIndex] << shift);
                }
                else
                {
                    ushort value = (ushort)(RAM.MAIN_RAM[index] >> shift);
                    if (instruction)
                    {
                        if (backing[dspIndex] != value)
                        {
                            if (changedFirst < 0) changedFirst = dspIndex;
                            changedLast = dspIndex;
                        }
                        else if (changedFirst >= 0)
                        {
                            DSP.JITx86_DSP.InvalidateInstructionWrite(HWController.Dsp, 0, changedFirst, changedLast - changedFirst + 1);
                            changedFirst = -1;
                        }
                    }
                    backing[dspIndex] = value;
                }
            }
            if (changedFirst >= 0)
                DSP.JITx86_DSP.InvalidateInstructionWrite(HWController.Dsp, 0, changedFirst, changedLast - changedFirst + 1);

            // DSP DMA completes synchronously. Mark its contiguous main-RAM
            // destination once, rather than incrementing the GPU page epoch
            // for every 16-bit word. No guest or GPU buffer snapshot is taken
            // between individual words of this transfer.
            if (toMain && count != 0)
                RAM.MarkGXMainRamWrite(main, count);
            if (toMain && HWController.Gekko.runState->ReservationValid && count != 0 &&
                HWController.Gekko.runState->ReservationAddress + 32 > main &&
                HWController.Gekko.runState->ReservationAddress < main + count)
                HWController.Gekko.runState->ClearReservation();

            RAM.DSP_HW_REGS[DSBL] = 0;
            RAM.DSP_HW_REGS[DSCR] &= 0xFFFB;
            return 0;
        }
    }
}
