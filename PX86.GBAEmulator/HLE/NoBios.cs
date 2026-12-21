using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        // BIOS replacement has its own state and dispatch; the ARM instruction set remains shared PX86 code.
        private unsafe sealed partial class NoBios
        {
            // Firmware addresses that own the control transfer instead of returning through LR.
            private const uint ResetVector = 0x0000;
            private const uint LegacyIRQReturn = 0x001C;
            private const uint HardResetEntry = 0x008C;
            private const uint SoftResetEntry = 0x00B4;
            // BIOS IRQ dispatcher: 0018 branches to 0128 (stmfd sp!,{r0-r3,r12,lr}; mov r0,#04000000;
            // add lr,pc,#0; ldr pc,[r0,#-4]) and the cartridge ISR returns to 0138
            // (ldmfd sp!,{r0-r3,r12,lr}; subs pc,lr,#4).
            private const uint IRQDispatch = 0x0128;
            internal const uint IRQReturn = 0x0138;
            internal const uint NotWaiting = uint.MaxValue;

            // Last BIOS opcode fetched before control leaves the firmware: what BIOS-region
            // reads return while PC is outside the BIOS.
            internal const uint LatchBoot = 0xE129F000;
            private const uint LatchInIRQ = 0xE25EF004;
            private const uint LatchAfterIRQ = 0xE55EC002;
            private const uint LatchAfterSWI = 0xE3A02004;

            private readonly CPU cpu;
            private readonly Func<int>?[] operations = new Func<int>?[0x2B];
            // IntrWait state: the caller's return address is the BIOS halt loop.
            // Execution there waits until a masked flag appears in the BIOS IF copy (03007FF8).
            internal ushort WaitMask;
            internal uint WaitAddress = NotWaiting;

            internal NoBios(CPU processor)
            {
                cpu = processor;
                InitializeExecTable();
            }

            internal void Reset()
            {
                WaitMask = 0;
                WaitAddress = NotWaiting;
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
                cpu.bus.BIOSLatch = LatchAfterSWI;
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
                if (result < 0 || address is ResetVector or LegacyIRQReturn or HardResetEntry or SoftResetEntry or IRQReturn)
                    return true;

                // The firmware service returns to the caller through LR.
                uint returnAddress = cpu.GPr[LR].u32;
                *cpu.CPSR = (*cpu.CPSR & ~T) | (returnAddress & 1) * T;
                cpu.runState->Address = (returnAddress & 1) != 0 ? returnAddress & ~1u : returnAddress & ~3u;
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                // A directly called IntrWait halts at its caller's return address.
                if (WaitAddress == address)
                    WaitAddress = cpu.runState->Address;
                return true;
            }

            // Arms the BIOS halt loop shared by IntrWait and VBlankIntrWait.
            private int BeginIntrWait(uint mask, bool discardOld)
            {
                ushort flags = (ushort)(RAM.IWRAM[0x7ff8] | (RAM.IWRAM[0x7ff9] << 8));
                if (discardOld)
                {
                    flags &= (ushort)~mask;
                    RAM.IWRAM[0x7ff8] = (byte)flags;
                    RAM.IWRAM[0x7ff9] = (byte)(flags >> 8);
                }

                cpu.bus.cpuio.IME = true;
                // A mask with no reachable flag keeps the firmware halted, as on hardware.
                WaitMask = (ushort)mask;
                WaitAddress = cpu.runState->Address;
                WaitCompleted();
                return 0;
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
                WaitAddress = NotWaiting;
                return true;
            }

            // Exception entry plus the BIOS dispatcher at 0128. The frame lives on the IRQ stack
            // exactly as the firmware stores it, so nested interrupts and ISRs that inspect or
            // rewrite the stacked registers behave as on hardware.
            internal int EnterIRQ()
            {
                uint oldStatus = *cpu.CPSR;
                cpu.SetStatus((oldStatus & ~(31u | T)) | 0x12u | I);
                *cpu.SPSR = oldStatus;
                cpu.GPr[LR].u32 = cpu.runState->Address + 4;
                cpu.runState->Address = 0x18;
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(0x18, 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(0x18, 32, true);
                cpu.runState->Count += cpu.bus.AccessCycles(IRQDispatch, 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(IRQDispatch, 32, true);

                uint stack = cpu.GPr[SP].u32 - 24;
                cpu.bus.Write_CPU(cpu, stack, 0, 32);
                cpu.bus.Write_CPU(cpu, stack + 4, 1, 32, true);
                cpu.bus.Write_CPU(cpu, stack + 8, 2, 32, true);
                cpu.bus.Write_CPU(cpu, stack + 12, 3, 32, true);
                cpu.bus.Write_CPU(cpu, stack + 16, 12, 32, true);
                cpu.bus.Write_CPU(cpu, stack + 20, LR, 32, true);
                cpu.GPr[SP].u32 = stack;

                cpu.GPr[0].u32 = 0x04000000;
                cpu.GPr[LR].u32 = IRQReturn;
                // LDR PC does not interwork on ARMv4T: the handler always starts in ARM state.
                cpu.bus.Read_CPU(cpu, 0x03FFFFFC, DATA, 32);
                uint handler = cpu.GPr[DATA].u32 & ~3u;
                cpu.bus.BIOSLatch = LatchInIRQ;
                cpu.runState->Address = handler;
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(handler, 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(handler, 32, true);
                if (handler < 0x4000)
                {
                    // An ISR pointer into the firmware (00000000 when none is installed: the reset vector).
                    if (!TryExecuteRedirect(handler, out int result))
                    {
                        cpu.LastError = $"GBA BIOS HLE: IRQ handler 0x{handler:X8} at 0x03007FFC is an unmapped firmware address.";
                        return HardwareUnavailable;
                    }

                    return result;
                }

                return 0;
            }

            // BIOS 0138: ldmfd sp!,{r0-r3,r12,lr}; subs pc,lr,#4.
            private int IRQReturnService()
            {
                uint stack = cpu.GPr[SP].u32;
                cpu.bus.Read_CPU(cpu, stack, 0, 32);
                cpu.bus.Read_CPU(cpu, stack + 4, 1, 32, true);
                cpu.bus.Read_CPU(cpu, stack + 8, 2, 32, true);
                cpu.bus.Read_CPU(cpu, stack + 12, 3, 32, true);
                cpu.bus.Read_CPU(cpu, stack + 16, 12, 32, true);
                cpu.bus.Read_CPU(cpu, stack + 20, LR, 32, true);
                cpu.GPr[SP].u32 = stack + 24;

                uint target = cpu.GPr[LR].u32 - 4;
                if (cpu.SPSR != null)
                    cpu.SetStatus(*cpu.SPSR);
                cpu.bus.BIOSLatch = LatchAfterIRQ;
                cpu.runState->Address = target & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                return 0;
            }

            // Save states written before the IRQ frame moved onto the IRQ stack kept it here.
            // Rebuild the firmware frame so the in-flight ISR returns through 001C as it expects.
            internal void ConvertLegacyIRQ(uint returnAddress, uint status, ReadOnlySpan<uint> saved)
            {
                uint current = *cpu.CPSR;
                long count = cpu.runState->Count;
                cpu.SetStatus((current & ~31u) | 0x12u);
                uint stack = cpu.GPr[SP].u32 - 24;
                *cpu.SPSR = status;
                uint* frame = stackalloc uint[6] { saved[0], saved[1], saved[2], saved[3], saved[4], returnAddress + 4 };
                for (uint i = 0; i < 6; i++)
                {
                    cpu.GPr[DATA].u32 = frame[i];
                    cpu.bus.Write_CPU(cpu, stack + i * 4, DATA, 32);
                }

                cpu.GPr[SP].u32 = stack;
                cpu.SetStatus(current);
                cpu.runState->Count = count;
            }
        }
    }
}
