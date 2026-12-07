using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public static unsafe partial class JITx86_Gekko
    {
        // Compiled privileged operations and MMU/cache controls share a narrow
        // hardware boundary. This is not an instruction interpreter: integer,
        // floating-point and memory instructions never dispatch here, and each
        // callsite is a statically decoded instruction compiled into its block.
        // TB/DEC are read and written here: synced on entry, deadline republished after.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int HardwareOperation(int instruction, int reg, int operand, nint pointer)
        {
            Gekko.RuntimeState* state = (Gekko.RuntimeState*)pointer;
            SyncTimeBase(owner!, state);
            int result = HardwareOperationCore(instruction, reg, operand, pointer);
            PublishTimeDeadline(owner!, state);
            return result;
        }
        private static int HardwareOperationCore(int instruction, int reg, int operand, nint pointer)
        {
            Gekko cpu = owner!;
            Gekko.RuntimeState* ctx = (Gekko.RuntimeState*)pointer;
            uint value = cpu.GPr[reg].u32;
            bool privileged = (*cpu.MSR & 0x4000) != 0;
            switch (instruction)
            {
                case Assembly.OpIndexes.ASM_MFMSR:
                    if (privileged) return SupervisorViolation(cpu);
                    cpu.GPr[reg].u32 = *cpu.MSR;
                    return 0;
                case Assembly.OpIndexes.ASM_MFSR:
                    if (privileged) return SupervisorViolation(cpu);
                    cpu.GPr[reg].u32 = cpu.SR[operand & 15];
                    return 0;
                case Assembly.OpIndexes.ASM_MFSRIN:
                    if (privileged) return SupervisorViolation(cpu);
                    cpu.GPr[reg].u32 = cpu.SR[cpu.GPr[operand].u32 >> 28];
                    return 0;
                case Assembly.OpIndexes.ASM_MFSPR:
                    if ((operand & 16) != 0 && privileged) return SupervisorViolation(cpu);
                    cpu.GPr[reg].u32 = operand switch
                    {
                        268 => (uint)cpu.runState->TimeBase,
                        269 => (uint)(cpu.runState->TimeBase >> 32),
                        _ => cpu.SPr[operand]
                    };
                    return 0;
                case Assembly.OpIndexes.ASM_MTMSR:
                {
                    if (privileged) return SupervisorViolation(cpu);
                    uint changed = *cpu.MSR ^ value;
                    *cpu.MSR = value;
                    if ((changed & 0x4010) != 0) cpu.tlb.SelectDataMap();
                    if ((changed & 0x4020) != 0) cpu.runState->MappingValid = false;
                    // Instruction translation, privilege and trace mode may
                    // change. An unchanged MSR write does not reselect a page.
                    if (changed != 0) ctx->CodeValid = false;
                    return 0;
                }
                case Assembly.OpIndexes.ASM_MTSPR:
                {
                    if ((operand & 16) != 0 && privileged) return SupervisorViolation(cpu);
                    switch (operand)
                    {
                        case Gekko.XER: cpu.SPr[operand] = value & 0xE000007F; break;
                        case Gekko.DEC:
                            if ((int)value < 0 && (int)cpu.SPr[Gekko.DEC] >= 0)
                                cpu.runState->DecrementerPending = true;
                            cpu.SPr[Gekko.DEC] = value;
                            break;
                        case 284:
                            cpu.runState->TimeBase = (cpu.runState->TimeBase & 0xFFFFFFFF00000000UL) | value;
                            break;
                        case 285:
                            cpu.runState->TimeBase = (cpu.runState->TimeBase & 0xFFFFFFFFUL) | ((ulong)value << 32);
                            break;
                        case 921:
                            // WPAR: writing the write-gather pipe address resets the
                            // pipe; a partial burst is discarded (GXResetWriteGatherPipe
                            // around display lists). The pipe holds no completed burst
                            // afterwards, so the buffer-not-empty bit reads clear.
                            cpu.SPr[921] = value & ~1u;
                            HWController.CP.GatherCount = 0;
                            break;
                        case 923:
                            cpu.SPr[923] = value;
                            return cpu.ExecuteLockedCacheDMA();
                        case Gekko.SDR1:
                            if (cpu.SPr[operand] != value)
                            {
                                cpu.SPr[operand] = value;
                                cpu.tlb.InvalidateDataTranslations();
                                cpu.tlb.InvalidateInstructionTranslations();
                                cpu.runState->MappingValid = false;
                                ctx->CodeValid = false;
                            }
                            break;
                        case >= 528 and <= 535:
                            if (cpu.SPr[operand] != value)
                            {
                                cpu.SPr[operand] = value;
                                cpu.tlb.InvalidateInstructionTranslations();
                                cpu.runState->MappingValid = false;
                                ctx->CodeValid = false;
                            }
                            break;
                        case >= 536 and <= 543:
                            if (cpu.SPr[operand] != value)
                            {
                                cpu.SPr[operand] = value;
                                cpu.tlb.InvalidateDataTranslations();
                            }
                            break;
                        case 268 or 269 or 287:
                            cpu.runState->ExceptionCause = 0x00080000;
                            return Gekko.EXC_Program;
                        default: cpu.SPr[operand] = value; break;
                    }
                    return 0;
                }
                case Assembly.OpIndexes.ASM_MTSR:
                case Assembly.OpIndexes.ASM_MTSRIN:
                {
                    if (privileged) return SupervisorViolation(cpu);
                    int segment = instruction == Assembly.OpIndexes.ASM_MTSR ? operand & 15 :
                        (int)(cpu.GPr[operand].u32 >> 28);
                    if (cpu.SR[segment] != value)
                    {
                        cpu.SR[segment] = value;
                        cpu.tlb.InvalidateDataTranslations();
                        cpu.tlb.InvalidateInstructionTranslations();
                        cpu.runState->MappingValid = false;
                        ctx->CodeValid = false;
                    }
                    return 0;
                }
                case Assembly.OpIndexes.ASM_RFI:
                {
                    if (privileged) return SupervisorViolation(cpu);
                    *cpu.MSR = (*cpu.MSR & ~0x87C0FFFFu) | (cpu.SPr[Gekko.SRR1] & 0x87C0FFFFu);
                    cpu.tlb.SelectDataMap();
                    cpu.runState->InException = false;
                    cpu.runState->ClearReservation();
                    cpu.runState->MappingValid = false;
                    ctx->CodeValid = false;
                    ctx->PC = cpu.SPr[Gekko.SRR0] & ~3u;
                    return 0;
                }
                case Assembly.OpIndexes.ASM_TLBIE:
                {
                    if (privileged) return SupervisorViolation(cpu);
                    uint page = cpu.GPr[operand].u32 >> 12;
                    cpu.tlb.InvalidateTranslationPage(page);
                    if (((ctx->PC >> 12) & (Memory.TLB.TlbSets - 1)) == (page & (Memory.TLB.TlbSets - 1)))
                    {
                        cpu.runState->MappingValid = false;
                        ctx->CodeValid = false;
                    }
                    return 0;
                }
                case Assembly.OpIndexes.ASM_TLBSYNC:
                case Assembly.OpIndexes.ASM_DCBI:
                    return privileged ? SupervisorViolation(cpu) : 0;
                case Assembly.OpIndexes.ASM_ECIWX:
                case Assembly.OpIndexes.ASM_ECOWX:
                {
                    // External-control transfers are fully decoded and follow
                    // their guest-side enable, address and MMU rules. The
                    // external-control device itself is not part of the GC bus.
                    bool write = instruction == Assembly.OpIndexes.ASM_ECOWX;
                    uint address = (reg == 0 ? 0 : cpu.GPr[reg].u32) + cpu.GPr[operand].u32;
                    if ((cpu.SPr[282] & 0x80000000) == 0)
                    {
                        cpu.SPr[Gekko.DAR] = address;
                        cpu.SPr[Gekko.DSISR] = write ? 0x02100000u : 0x00100000u;
                        return Gekko.EXC_DSI;
                    }
                    if ((address & 3) != 0)
                    {
                        cpu.SPr[Gekko.DAR] = address;
                        cpu.SPr[Gekko.DSISR] = write ? 0x02000000u : 0u;
                        return Gekko.EXC_Alignment;
                    }
                    int translated = cpu.tlb.Translate(address, write, false, out _, out _);
                    if (translated != 0) return translated;
                    cpu.LastError = write ? "ECOWX requires the external-control device bus." :
                        "ECIWX requires the external-control device bus.";
                    return Gekko.HardwareUnavailable;
                }
                case Assembly.OpIndexes.ASM_ICBI:
                {
                    uint address = (reg == 0 ? 0 : cpu.GPr[reg].u32) + cpu.GPr[operand].u32;
                    return cpu.tlb.Translate(address, false, false, out _, out _);
                }
                case Assembly.OpIndexes.ASM_DCBZ:
                case Assembly.OpIndexes.ASM_DCBZ_L:
                {
                    if (instruction == Assembly.OpIndexes.ASM_DCBZ_L && (cpu.SPr[920] & 0x10000000) == 0)
                    {
                        cpu.runState->ExceptionCause = 0x00080000;
                        return Gekko.EXC_Program;
                    }
                    uint address = ((reg == 0 ? 0 : cpu.GPr[reg].u32) + cpu.GPr[operand].u32) & ~31u;
                    return cpu.tlb.TLB_Write_BlockZero(cpu, address);
                }
                default:
                    cpu.LastError = $"Gekko JIT hardware instruction {instruction} unsupported at 0x{ctx->PC:X8}.";
                    return Gekko.HardwareUnavailable;
            }
        }

        private static int SupervisorViolation(Gekko cpu)
        {
            cpu.runState->ExceptionCause = 0x00040000;
            return Gekko.EXC_Program;
        }
    }
}
