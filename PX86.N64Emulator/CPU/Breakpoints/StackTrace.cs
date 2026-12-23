using PX86;
using PX86.N64Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics.Contracts;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        public string StackTrace(List<(uint Entry, uint PC, uint SP, uint Size)>? frames = null)
        {
            if (runState == null || GPr == null)
                return string.Empty;
            return StackTrace((uint)(runState->GlobalIndex << 2), GPr[29].u32, GPr[31].u32, frames);
        }

        // The walk from any context: the CPU's, or one an OS saved for a thread.
        internal string StackTrace(uint pc, uint sp, uint returnAddress, List<(uint Entry, uint PC, uint SP, uint Size)>? frames)
        {
            // The RDRAM word a virtual address holds now, for the walk below; false where none.
            bool Word(uint address, out uint word)
            {
                word = 0;
                if (!tlb.Peek(unchecked((ulong)(long)(int)address), out uint physical) || physical + 4 > RAM.InstalledRDRAMSize || (physical & 3) != 0)
                    return false;
                word = *(uint*)((byte*)RAM.RDRAMPtr + physical);
                return true;
            }

            StringBuilder trace = new();
            HashSet<(uint PC, uint SP)> visited = new();
            int remainingInstructions = 65536;

            for (int depth = 0; depth < 1024 && visited.Add((pc, sp)); depth++)
            {
                uint framePC = pc, frameSP = sp, entry = 0, frameSize = 0;
                bool foundAllocation = false;
                uint scan = pc;

                // Only inspect instructions before PC: the current instruction has not executed.
                while (scan >= 4 && remainingInstructions-- > 0)
                {
                    scan -= 4;
                    if (!Word(scan, out uint instruction))
                        break;
                    uint operation = instruction >> 16;
                    short displacement = (short)instruction;

                    // ADDIU SP, SP, immediate: unwind the frame allocation.
                    if (operation == 0x27BD)
                    {
                        if (displacement < 0)
                        {
                            frameSize = (uint)-displacement;
                            entry = scan;
                            foundAllocation = true;
                            break;
                        }
                        // PC may already be in an epilogue after its SP adjustment.
                        if (sp < (uint)displacement)
                            break;
                        sp -= (uint)displacement;
                    }

                    // The return address saved by this frame is the caller's continuation.
                    if (operation == 0xAFBF)
                    {
                        long savedAddress = (long)sp + displacement;
                        if (savedAddress < 0 || savedAddress > uint.MaxValue || !Word((uint)savedAddress, out uint saved))
                            break;
                        returnAddress = saved;
                    }

                    // Do not search back into the previous function.
                    if (instruction == 0x03E00008)
                        break;
                }

                frames?.Add((entry, framePC, frameSP, frameSize));
                trace.Append($"Addr={framePC:X8} -> Call({entry:X8})\n");
                if (returnAddress < 8 || (returnAddress & 3) != 0 || remainingInstructions <= 0)
                    break;
                if (foundAllocation)
                {
                    if ((ulong)sp + frameSize > uint.MaxValue)
                        break;
                    sp += frameSize;
                }
                else if (depth != 0)
                {
                    break;
                }

                pc = returnAddress - 8;
                // Only the innermost frame can use the live RA register.
                returnAddress = 0;
            }

            return trace.ToString();
        }
    }
}
