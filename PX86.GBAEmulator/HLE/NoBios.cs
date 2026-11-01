using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        // BIOS replacement has its own state and dispatch; the ARM instruction set remains shared PX86 code.
        private unsafe sealed partial class NoBios
        {
            private readonly CPU cpu;
            private readonly Func<int>?[] operations = new Func<int>?[0x2B];
            internal ushort WaitMask;
            internal bool IRQActive;
            private uint hleIRQReturn;
            private uint hleIRQStatus;
            private readonly uint[] hleIRQSaved = new uint[5];

            internal NoBios(CPU processor)
            {
                cpu = processor;
                InitializeExecTable();
            }

            internal void Reset()
            {
                WaitMask = 0;
                IRQActive = false;
                hleIRQReturn = 0;
                hleIRQStatus = 0;
                Array.Clear(hleIRQSaved);
            }

            // SWI numbers are ABI service IDs, not ARM instruction indexes or arbitrary BIOS addresses.
            // ARM SWI: immediate bits 23..16. Thumb SWI: immediate bits 7..0.
            internal int Execute(ref ARM7TDMI.ICacheEntry instruction)
            {
                int service = instruction.Mode == 0 ? (int)((instruction.Raw32 >> 16) & 255) : (int)(instruction.Raw32 & 255);
                Func<int>? operation = (uint)service < operations.Length ? operations[service] : null;
                if (operation == null)
                {
                    string name = (uint)service < ServiceNames.Length ? ServiceNames[service] : "Unknown";
                    cpu.LastError = $"GBA BIOS HLE SWI 0x{service:X2} ({name}) is not implemented at PC 0x{cpu.runState->Address:X8}.";
                    return HardwareUnavailable;
                }

                if (service == 0x00 || service == 0x26)
                    return operation();

                // The BIOS SWI wrapper preserves these registers and returns via SPSR.
                // Direct calls to the same firmware entry do not have this wrapper.
                uint status = *cpu.CPSR;
                uint r2 = cpu.GPr[2].u32;
                uint r11 = cpu.GPr[11].u32;
                uint r12 = cpu.GPr[12].u32;
                uint link = cpu.GPr[LR].u32;
                cpu.SetStatus((status & I) | 0x1F);
                int result = operation();
                cpu.SetStatus(status);
                cpu.GPr[2].u32 = r2;
                cpu.GPr[11].u32 = r11;
                cpu.GPr[12].u32 = r12;
                cpu.GPr[LR].u32 = link;
                return result;
            }

            internal bool TryExecuteRedirect(uint address, out int result)
            {
                result = 0;
                if (address >= 0x4000)
                    return false;

                Func<int>? operation = directRedirect[address >> 1];
                if (operation == null)
                    return false;

                result = operation();
                if (result < 0 || address == 0x00B4 || address == 0x008C)
                    return true;

                // The firmware service returns to the caller through LR.
                uint returnAddress = cpu.GPr[LR].u32;
                *cpu.CPSR = (*cpu.CPSR & ~T) | (returnAddress & 1) * T;
                cpu.runState->Address = (returnAddress & 1) != 0 ? returnAddress & ~1u : returnAddress & ~3u;
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                return true;
            }

            internal bool WaitCompleted()
            {
                ushort flags = (ushort)(RAM.IWRAM[0x7ff8] | (RAM.IWRAM[0x7ff9] << 8));
                if ((flags & WaitMask) == 0)
                    return false;

                flags &= (ushort)~WaitMask;
                RAM.IWRAM[0x7ff8] = (byte)flags;
                RAM.IWRAM[0x7ff9] = (byte)(flags >> 8);
                WaitMask = 0;
                return true;
            }

            internal int EnterIRQ()
            {
                uint handler = (uint)(RAM.IWRAM[0x7ffc] | RAM.IWRAM[0x7ffd] << 8
                                | RAM.IWRAM[0x7ffe] << 16 | RAM.IWRAM[0x7fff] << 24);
                if ((handler & ~1u) == 0)
                {
                    cpu.LastError = "GBA HLE IRQ: cartridge has not installed a handler at 0x03007FFC.";
                    return HardwareUnavailable;
                }

                hleIRQReturn = cpu.runState->Address;
                hleIRQStatus = *cpu.CPSR;
                hleIRQSaved[0] = cpu.GPr[0].u32;
                hleIRQSaved[1] = cpu.GPr[1].u32;
                hleIRQSaved[2] = cpu.GPr[2].u32;
                hleIRQSaved[3] = cpu.GPr[3].u32;
                hleIRQSaved[4] = cpu.GPr[12].u32;

                uint oldStatus = *cpu.CPSR;
                cpu.SetStatus((oldStatus & ~(31u | T)) | 0x12u | I);
                *cpu.SPSR = oldStatus;
                cpu.GPr[LR].u32 = cpu.runState->Address + 4;
                cpu.runState->Address = 0x18;
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                IRQActive = true;
                // The BIOS dispatcher supplies the I/O base to the cartridge ISR.
                // R0 was saved above and is restored when that handler returns.
                cpu.GPr[0].u32 = 0x04000000;
                cpu.GPr[LR].u32 = 0x1c;
                *cpu.CPSR = (*cpu.CPSR & ~T) | ((handler & 1) != 0 ? T : 0);
                cpu.runState->Address = (handler) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                return 0;
            }

            internal void FinishIRQ()
            {
                IRQActive = false;
                cpu.GPr[0].u32 = hleIRQSaved[0];
                cpu.GPr[1].u32 = hleIRQSaved[1];
                cpu.GPr[2].u32 = hleIRQSaved[2];
                cpu.GPr[3].u32 = hleIRQSaved[3];
                cpu.GPr[12].u32 = hleIRQSaved[4];
                cpu.SetStatus(hleIRQStatus);
                cpu.runState->Address = (hleIRQReturn) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
            }
        }
    }
}
