using PX86;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        //==================================================================== Performance counters
        // COP0 register 25 is three registers, selected by the low bits of the instruction:
        // PCCR (MFPS/MTPS), PCR0 and PCR1 (MFPC/MTPC). PCCR lives in CPr[25]; the counters in
        // the reserved slots 26 and 27. A counter that is running on processor cycles holds
        // PCR - COUNT, so it follows COUNT exactly with nothing to update; a stopped one holds
        // PCR itself. Every write that starts, stops or renumbers COUNT converts between them.
        public const int PCCR = 25;
        public const int PCR0 = 26;
        public const uint PCCR_WRITABLE = 0x800FFBFE;

        // CTE plus the counter's event field, and the value they have when it counts cycles.
        public static uint PerfEventMask(int n) => n == 0 ? 0x800003E0u : 0x800F8000u;
        public static uint PerfCyclesEvent(int n) => n == 0 ? 0x80000020u : 0x80008000u;
        // The counter's EXL/K/S/U enables: with none set it never counts.
        public static uint PerfModeMask(int n) => n == 0 ? 0x0000001Eu : 0x00007800u;

        private bool PerfCountsCycles(int n) =>
            (CPr[PCCR] & PerfEventMask(n)) == PerfCyclesEvent(n) && (CPr[PCCR] & PerfModeMask(n)) != 0;

        //==================================================================== COP0
        public static int _MFC0(EE cpu, ref R5900.ICacheEntry op){
            //mfc0 rt, reg
            //rt, reg, sel
            //3-> rt, reg, sel

            int rt = op.Rt;
            int rd = op.Rd;

            if (rt == 0)
                return 0;

            // Update RANDOM (cycles 8 → 47)

            switch (rd)
            {
                case 1: // Random
                    cpu.CPr[1]--;
                    if (cpu.CPr[1] < 8)
                        cpu.CPr[1] = 47;

                    cpu.GPr[rt].s64_1 = (int)cpu.CPr[1];
                    break;
                case 12: // Status
                    cpu.GPr[rt].s64_1 = (int)(cpu.CPr[12] & 0xF0C79C1Fu);
                    break;

                case 13: // Cause -- bit 23 holds the DMAC's CPCOND0 pin for BC0x, not a Cause bit
                    cpu.GPr[rt].s64_1 = (int)(cpu.CPr[13] & ~0x00800000u);
                    break;

                case 24: // Breakpoint/debug
                    break;

                case PCCR: // Performance counters
                    if ((op.u32 & 1) == 0)
                        cpu.GPr[rt].s64_1 = (int)cpu.CPr[PCCR];
                    else
                    {
                        int n = (int)(op.u32 >> 1) & 1;
                        cpu.GPr[rt].s64_1 = (int)(cpu.CPr[PCR0 + n] + (cpu.PerfCountsCycles(n) ? cpu.CPr[9] : 0));
                    }
                    break;

                case PCR0: // Reserved
                case PCR0 + 1:
                    cpu.GPr[rt].s64_1 = 0;
                    break;

                default:
                    cpu.GPr[rt].s64_1 = (int)cpu.CPr[rd];
                    break;
            }

            return 0;
        } //----------mfc0
        public static int _MTC0(EE cpu, ref R5900.ICacheEntry op){
            //mtc0 rt, reg
            //rt, reg, sel
            //3-> rt, reg, sel

            int rt = op.Rt;
            int rd = op.Rd;

            uint value = cpu.GPr[rt].u32_1;

            switch (rd)
            {
                case 9: // Count
            // The VU clocks are kept AGAINST COUNT, so a guest write moves the reference
            // out from under them. Rebase both by the same jump: what a VU owes the EE must
            // not change just because the EE renumbered its own clock. vuSyncCycles was
            // immune to this -- it was a private tally, not a difference against COUNT --
            // which is why this only started mattering with the clock model.
                    uint countJump = value - cpu.CPr[9];
                    if (cpu.VectorUnit0 != null && cpu.VectorUnit0.runState != null)
                        cpu.VectorUnit0.runState->Count += countJump;
                    if (cpu.VectorUnit1 != null && cpu.VectorUnit1.runState != null)
                        cpu.VectorUnit1.runState->Count += countJump;
                    // The EE timers are owed COUNT - LastEECount: the same jump keeps that unchanged.
                    *(uint*)PX86.PS2Emulator.HWController.EETimers.LastEECountAddress += countJump;
                    // Running performance counters are kept against COUNT too.
                    for (int n = 0; n < 2; n++)
                        if (cpu.PerfCountsCycles(n))
                            cpu.CPr[PCR0 + n] -= countJump;

                    cpu.CPr[9] = value;
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"MTC0 COUNT: {value:X8}");
                    break;
                    
                case 11: // Compare
                    cpu.CPr[11] = value;
                    cpu.CPr[13] &= ~0x00008000u;
                    break;
                    
                case 12: // Status
                    cpu.CPr[12] = value;
                    break;

                case 13: // Cause
                    cpu.CPr[13] = (cpu.CPr[13] & ~0x00000300u) | (value & 0x00000300u);
                    break;

                case 16: // Config
                    cpu.CPr[16] = (value & ~0xFC0u) | 0x440u;
                    break;

                case 24: // Breakpoint/debug
                    break;

                case PCCR: // Performance counters
                    if ((op.u32 & 1) == 0)
                    {
                        for (int n = 0; n < 2; n++)
                            if (cpu.PerfCountsCycles(n))
                                cpu.CPr[PCR0 + n] += cpu.CPr[9];
                        cpu.CPr[PCCR] = value & PCCR_WRITABLE;
                        for (int n = 0; n < 2; n++)
                            if (cpu.PerfCountsCycles(n))
                                cpu.CPr[PCR0 + n] -= cpu.CPr[9];
                    }
                    else
                    {
                        int n = (int)(op.u32 >> 1) & 1;
                        cpu.CPr[PCR0 + n] = value - (cpu.PerfCountsCycles(n) ? cpu.CPr[9] : 0);
                    }
                    break;

                case PCR0: // Reserved
                case PCR0 + 1:
                    break;

                default:
                    cpu.CPr[rd] = value;
                    break;
            }

            return 0;
        } //----------mtc0


        public static int _BC0F(EE cpu, ref R5900.ICacheEntry op){
            //bc0f %i
            //1-> %i
            bool cpcond0 = (cpu.CPr[13] & (1u << 23)) != 0;

            if (!cpcond0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.GlobalIndex + op.Imm + 1;
            }

            return 0;
        } //----------bc0f

        public static int _BC0FL(EE cpu, ref R5900.ICacheEntry op){
            //bc0fl %i
            //1-> %i
            bool cpcond0 = (cpu.CPr[13] & (1u << 23)) != 0;

            if (!cpcond0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.GlobalIndex + op.Imm + 1;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }

            return 0;
        } //----------bc0fl

        public static int _BC0T(EE cpu, ref R5900.ICacheEntry op){
            //bc0t %i
            //1-> %i
            bool cpcond0 = (cpu.CPr[13] & (1u << 23)) != 0;

            if (cpcond0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.GlobalIndex + op.Imm + 1;
            }

            return 0;
        } //----------bc0t

        public static int _BC0TL(EE cpu, ref R5900.ICacheEntry op){
            //bc0tl %i
            //1-> %i
            bool cpcond0 = (cpu.CPr[13] & (1u << 23)) != 0;

            if (cpcond0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.GlobalIndex + op.Imm + 1;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }

            return 0;
        } //----------bc0tl

        public static int _TLBP(EE cpu, ref R5900.ICacheEntry op){
            if (cpu.logTLBEntries) ConsoleOutput.PrintLine(ConsoleColor.Blue, $"TLB Probe: EntryHI [{cpu.CPr[10]:X8}]... ");
            int found = cpu.ProbeTLB(cpu.CPr[10]);
            if (cpu.logTLBEntries) ConsoleOutput.PrintLine(ConsoleColor.Blue, found >= 0 ? $"Hit!" : "Miss!");

            if (found >= 0)
                cpu.CPr[0] = (uint)found;
            else
                cpu.CPr[0] = 0x80000000u;

            return 0;
        }
        public static int _TLBR(EE cpu, ref R5900.ICacheEntry op){
            int index = (int)(cpu.CPr[0] & 0x3F);

            if (index >= 0 && index < cpu.TLB.Length)
            {
                cpu.CPr[5] = cpu.TLB[index].PageMask;
                cpu.CPr[10] = cpu.TLB[index].EntryHi;
                cpu.CPr[2] = cpu.TLB[index].EntryLo0;
                cpu.CPr[3] = cpu.TLB[index].EntryLo1;

                if (cpu.logTLBEntries) ConsoleOutput.PrintLine(ConsoleColor.Blue, $"TLB Read: Entry [{index}]\r\n\tPageMask={cpu.TLB[index].PageMask:X8} EntryHi={cpu.TLB[index].EntryHi:X8} EntryLo0={cpu.TLB[index].EntryLo0:X8} EntryLo1={cpu.TLB[index].EntryLo1:X8}");
            }

            return 0;
        }
        public static int _TLBWI(EE cpu, ref R5900.ICacheEntry op){
            int index = (int)(cpu.CPr[0] & 0x3F); // Index

            if (index < 0 || index >= cpu.TLB.Length)
                return 0;

            cpu.TLB[index].PageMask = cpu.CPr[5]; // PageMask
            cpu.TLB[index].EntryHi = cpu.CPr[10]; // EntryHI
            cpu.TLB[index].EntryLo0 = cpu.CPr[2]; // EntryLO0
            cpu.TLB[index].EntryLo1 = cpu.CPr[3]; // EntryLO1

            if (cpu.logTLBEntries) ConsoleOutput.PrintLine(ConsoleColor.Blue, $"TLB Write Index: Entry [{index}]\r\n\tPageMask={cpu.TLB[index].PageMask:X8} EntryHi={cpu.TLB[index].EntryHi:X8} EntryLo0={cpu.TLB[index].EntryLo0:X8} EntryLo1={cpu.TLB[index].EntryLo1:X8}");

            return 0;
        }
        public static int _TLBWR(EE cpu, ref R5900.ICacheEntry op){
            int index = (int)(cpu.CPr[1] & 0x3F); // Random

            if (index < 0 || index >= cpu.TLB.Length)
                index %= cpu.TLB.Length;

            if (index < 0)
                index = 0;

            cpu.TLB[index].PageMask = cpu.CPr[5];
            cpu.TLB[index].EntryHi = cpu.CPr[10];
            cpu.TLB[index].EntryLo0 = cpu.CPr[2];
            cpu.TLB[index].EntryLo1 = cpu.CPr[3];

            if (cpu.logTLBEntries) ConsoleOutput.PrintLine(ConsoleColor.Blue, $"TLB Write Random: Entry [{index}]\r\n\tPageMask={cpu.TLB[index].PageMask:X8} EntryHi={cpu.TLB[index].EntryHi:X8} EntryLo0={cpu.TLB[index].EntryLo0:X8} EntryLo1={cpu.TLB[index].EntryLo1:X8}");

            return 0;
        }
    }
}
