using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class EXI
    {
        public static int Advance(ulong cycles)
        {
            RTCCycles += cycles;
            AdvanceCards(cycles);
            RTC = unchecked(RTC + (uint)(RTCCycles / 486000000));
            RTCCycles %= 486000000;
            for (int channel = 0; channel < 3; channel++)
            {
                ref Channel state = ref Channels[channel];
                if (state.RemainingCycles == 0)
                    continue;
                if (cycles < state.RemainingCycles)
                {
                    state.RemainingCycles -= cycles;
                    continue;
                }
                state.RemainingCycles = 0;
                int index = BASE + channel * 5;
                bool dma = (state.Control & 2) != 0;
                uint mode = (state.Control >> 2) & 3;
                if (mode == 3 || (dma && (state.Address >= RAM.SIZE_MAIN_RAM || state.Length > RAM.SIZE_MAIN_RAM - state.Address)))
                {
                    RAM.HW_REGS[index + CONTROL] &= ~1u;
                    LastError = "EXI transfer has an unsupported direction or DMA destination.";
                    return Gekko.Gekko.HardwareUnavailable;
                }
                // DMA writes may be partially visible even if a device reports an error.
                if (dma && mode != 1 && state.Length != 0)
                    RAM.MarkGXMainRamWrite(state.Address, state.Length);
                // A device error can leave DMA partially visible; preserve the reservation check.
                if (dma && mode != 1 && state.Length != 0)
                {
                    if (HWController.Gekko.runState->ReservationValid && HWController.Gekko.runState->ReservationAddress >= state.Address &&
                        HWController.Gekko.runState->ReservationAddress < state.Address + state.Length)
                        HWController.Gekko.runState->ClearReservation();
                }
                uint response = 0;
                if (dma) RAM.ResolveGpuWrites(state.Address, state.Length);
                if (dma && Debugger.MemoryWatches.Active)
                {
                    // Mode 0 reads the device into RAM, 1 writes RAM to it, 2 both.
                    if (mode != 0) Debugger.MemoryWatches.Device(state.Address, state.Length, false);
                    if (mode != 1) Debugger.MemoryWatches.Device(state.Address, state.Length, true);
                }
                for (uint i = 0; i < state.Length; i++)
                {
                    uint address = state.Address + i;
                    int lane = (3 - (int)(address & 3)) * 8;
                    byte output = dma ? (byte)(RAM.MAIN_RAM[address >> 2] >> lane) : (byte)(state.Data >> (24 - (int)i * 8));
                    byte input = 0xFF;
                    if (channel == 0 && state.Device == 0x100)
                    {
                        if (state.CommandBytes < 4)
                        {
                            if (mode != 0)
                            {
                                state.Command = (state.Command << 8) | output;
                                state.CommandBytes++;
                            }
                        }
                        else
                        {
                            uint deviceAddress = ((state.Command & 0x7FFFFFFF) >> 6) + state.Offset;
                            bool write = (state.Command & 0x80000000) != 0 && mode != 0;
                            // Decode the IPL device's serial address, not a Gekko
                            // memory access. ROM, RTC and SRAM have distinct commands.
                            switch (deviceAddress >> 20)
                            {
                                case 0: case 1:
                                    if (!IPLLoaded)
                                    {
                                        RAM.HW_REGS[index + CONTROL] &= ~1u;
                                        LastError = $"EXI IPL ROM read at 0x{deviceAddress:X6} requires an IPL image (including its font data).";
                                        return Gekko.Gekko.HardwareUnavailable;
                                    }
                                    input = (byte)(RAM.IPL[deviceAddress >> 2] >> ((3 - (int)(deviceAddress & 3)) * 8));
                                    break;
                                case 8:
                                    switch (deviceAddress)
                                    {
                                        case 0x800000: case 0x800001: case 0x800002: case 0x800003:
                                        {
                                            int shift = (3 - (int)(deviceAddress & 3)) * 8;
                                            input = (byte)(state.RTC >> shift);
                                            if (write)
                                            {
                                                RTC = (RTC & ~(0xFFu << shift)) | ((uint)output << shift);
                                                state.RTC = RTC;
                                                RTCCycles = 0;
                                            }
                                            break;
                                        }
                                        default:
                                            uint offset = deviceAddress - 0x800004;
                                            if (offset < RAM.SIZE_SRAM)
                                            {
                                                input = RAM.SRAM[offset];
                                                if (write)
                                                {
                                                    RAM.SRAM[offset] = output;
                                                    SRAMDirty = true;
                                                }
                                            }
                                            break;
                                    }
                                    break;
                            }
                            state.Offset++;
                        }
                    }
                    if (channel < 2 && state.Device == 0x80 && memoryCards[channel].Image.Length != 0)
                        input = CardTransferByte(channel, mode == 0 ? (byte)0 : output);
                    if (mode != 1)
                    {
                        if (dma)
                        {
                            ref uint word = ref RAM.MAIN_RAM[address >> 2];
                            word = (word & ~(0xFFu << lane)) | ((uint)input << lane);
                        }
                        else
                            response |= (uint)input << (24 - (int)i * 8);
                    }
                }
                if (!dma && mode != 1)
                    RAM.HW_REGS[index + DATA] = response;
                RAM.HW_REGS[index + CONTROL] &= ~1u;
                RAM.HW_REGS[index + CSR] |= 8;
            }
            bool pending = false;
            for (int channel = 0; channel < 3; channel++)
            {
                uint status = RAM.HW_REGS[BASE + channel * 5];
                pending |= ((status >> 1) & status & 0x405) != 0;
            }
            if (pending) PI.SetInterrupt(PI.IRQ.EXI);
            else PI.ClearInterrupt(PI.IRQ.EXI);
            return 0;
        }
    }
}
